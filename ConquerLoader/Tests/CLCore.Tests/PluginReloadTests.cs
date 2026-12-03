using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using CLCore.Patching;
using Xunit;

namespace CLCore.Tests.Patching
{
    /// <summary>
    /// A patch that replaces a plugin DLL must restart the loader rather than
    /// launch the game: the plugins in memory were loaded when the window opened,
    /// from the files the patch has just replaced.
    ///
    /// End to end through <see cref="ClientPatcher.Run(string, Uri, TimeSpan, Action{string}, Action{int, int}, string)"/>
    /// against a throwaway localhost server. One class, so the tests that set the
    /// process-wide guard variable never run beside each other.
    /// </summary>
    public sealed class PluginReloadTests : IDisposable
    {
        private readonly string _root;
        private readonly TinyServer _server;

        public PluginReloadTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "clpatch-reload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _server = new TinyServer();
            Environment.SetEnvironmentVariable(ClientPatcher.PluginReloadGuardVariable, null);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(ClientPatcher.PluginReloadGuardVariable, null);
            _server.Dispose();
            try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private string Image { get { return Path.Combine(_root, "EternalAbyss.exe"); } }
        private string StateDirectory { get { return Path.Combine(_root, "patch-state"); } }

        private readonly List<string> _log = new List<string>();

        /// <summary>The patch log, for assertion messages.</summary>
        private string Log { get { return string.Join(Environment.NewLine, _log.ToArray()); } }

        private PatchOutcome Run(Action<string> status = null)
        {
            return ClientPatcher.Run(_root, _server.BaseUrl, TimeSpan.FromSeconds(10), _log.Add, null, Image, status, StateDirectory);
        }

        [Fact]
        public void A_revalidated_manifest_still_repairs_an_edited_file()
        {
            _server.ManifestCachePolicy = "private, no-cache";
            _server.Publish("ini/a.dat", "AAAA");
            WriteLocal("ini/a.dat", "AAAA");
            Assert.True(Run().CanLaunch);
            Assert.Equal(0, _server.ConditionalManifestRequests);

            string asset = Path.Combine(_root, "ini", "a.dat");
            DateTime writeTime = File.GetLastWriteTimeUtc(asset);
            WriteLocal("ini/a.dat", "BBBB");
            File.SetLastWriteTimeUtc(asset, writeTime);

            Assert.True(Run().CanLaunch);
            Assert.Equal(1, _server.ConditionalManifestRequests);
            Assert.Contains("Manifest revalidated (HTTP 304)", Log);
            Assert.Equal("AAAA", ReadLocal("ini/a.dat"));
        }

        [Fact]
        public void No_store_evicts_a_prior_manifest_and_disables_revalidation()
        {
            string cache = Path.Combine(_root, "manifest-cache.json");
            using (var patchServer = new PatchServer(_server.BaseUrl, TimeSpan.FromSeconds(10)))
            {
                _server.ManifestCachePolicy = "private, no-cache";
                patchServer.GetValidatedManifest(cache, _log.Add);
                Assert.True(File.Exists(cache));

                _server.ManifestCachePolicy = "no-store";
                patchServer.GetValidatedManifest(cache, _log.Add);
                Assert.False(File.Exists(cache));
                patchServer.GetValidatedManifest(cache, _log.Add);
                Assert.Equal(1, _server.ConditionalManifestRequests);
                Assert.Equal(4, _server.ManifestRequests);
            }
        }

        [Fact]
        public void A_corrupted_manifest_cache_is_replaced_by_an_unconditional_fetch()
        {
            string cache = Path.Combine(_root, "manifest-cache.json");
            _server.ManifestCachePolicy = "private, no-cache";
            using (var patchServer = new PatchServer(_server.BaseUrl, TimeSpan.FromSeconds(10)))
            {
                patchServer.GetValidatedManifest(cache, _log.Add);
                var cached = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(cache));
                cached["Json"] = "{invalid manifest}";
                File.WriteAllText(cache, cached.ToString());

                Assert.Equal("test", patchServer.GetValidatedManifest(cache, _log.Add).Version);
                Assert.Equal(1, _server.ConditionalManifestRequests);
                Assert.Equal(3, _server.ManifestRequests);
            }
        }

        [Fact]
        public void A_different_manifest_url_does_not_send_the_previous_servers_etag()
        {
            string cache = Path.Combine(_root, "manifest-cache.json");
            _server.ManifestCachePolicy = "private, no-cache";
            using (var other = new TinyServer { ManifestCachePolicy = "private, no-cache" })
            using (var first = new PatchServer(_server.BaseUrl, TimeSpan.FromSeconds(10)))
            using (var second = new PatchServer(other.BaseUrl, TimeSpan.FromSeconds(10)))
            {
                first.GetValidatedManifest(cache, _log.Add);
                other.Publish("ini/other.dat", "different server");
                Assert.Equal("ini/other.dat", Assert.Single(second.GetValidatedManifest(cache, _log.Add).Files).Path);
                Assert.Equal(0, other.ConditionalManifestRequests);
            }
        }

        [Fact]
        public void A_server_can_stop_immediately_without_receiving_a_request()
        {
            // The path-only tests also start this fixture, then tear it down
            // without a request. Exercise that startup/shutdown race repeatedly.
            for (int i = 0; i < 100; i++)
                using (var server = new TinyServer()) { }
        }

        [Theory]
        [InlineData("Plugins/GarmentMotionPlugin.dll", true)]
        [InlineData("Runtime10/GarmentMotionPlugin.dll", true)]
        [InlineData("runtime10/Nested/Plugin.DLL", true)]
        [InlineData("plugins/Remote/Thing.DLL", true)]
        [InlineData("Plugins\\Nested\\A.dll", true)]
        [InlineData("Plugins/plugin-state.json", false)]
        [InlineData("GarmentMotionHook.dll", false)]
        [InlineData("ini/Plugins/x.dll", false)]
        [InlineData("PluginsX/a.dll", false)]
        [InlineData("Runtime100/a.dll", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Recognises_plugin_assemblies_by_path(string path, bool expected)
        {
            Assert.Equal(expected, ClientPatcher.IsPluginAssembly(path));
        }

        [Fact]
        public void Runtime_plugin_replaces_only_its_legacy_counterpart_in_discovery()
        {
            WriteLocal("Plugins/GarmentMotionPlugin.dll", "old plugin");
            WriteLocal("Plugins/OtherPlugin.dll", "another plugin");
            WriteLocal("Runtime10/GarmentMotionPlugin.dll", "runtime plugin");
            string[] paths = PluginLoader.FindInstalledPluginAssemblies(_root);
            Assert.Contains(Path.Combine(_root, "Runtime10", "GarmentMotionPlugin.dll"), paths);
            Assert.Contains(Path.Combine(_root, "Plugins", "OtherPlugin.dll"), paths);
            Assert.DoesNotContain(Path.Combine(_root, "Plugins", "GarmentMotionPlugin.dll"), paths);
        }

        [Fact]
        public void Runtime_plugin_is_untouched_until_the_launcher_has_been_replaced()
        {
            WriteLocal("EternalAbyss.exe", "old launcher");
            WriteLocal("Plugins/GarmentMotionPlugin.dll", "old plugin");
            _server.Publish("EternalAbyss.exe", "new launcher");
            _server.Publish("Runtime10/GarmentMotionPlugin.dll", "new runtime plugin");
            PatchOutcome outcome = Run();
            Assert.True(outcome.RelaunchRequired, Log);
            Assert.False(outcome.PluginReloadRequired, Log);
            Assert.Equal("old plugin", ReadLocal("Plugins/GarmentMotionPlugin.dll"));
            Assert.False(File.Exists(Path.Combine(_root, "Runtime10", "GarmentMotionPlugin.dll")));
        }

        [Fact]
        public void An_updated_plugin_asks_for_a_restart_and_not_a_launch()
        {
            WriteLocal("Plugins/GarmentMotionPlugin.dll", "old plugin");
            _server.Publish("Plugins/GarmentMotionPlugin.dll", "new plugin");

            PatchOutcome outcome = Run();

            Assert.True(outcome.PluginReloadRequired, Log);
            Assert.Equal(Image, outcome.RelaunchImagePath);
            Assert.Equal("new plugin", ReadLocal("Plugins/GarmentMotionPlugin.dll"));
        }

        [Fact]
        public void An_updated_plugin_reports_the_required_restart_in_live_status()
        {
            WriteLocal("Plugins/GarmentMotionPlugin.dll", "old plugin");
            _server.Publish("Plugins/GarmentMotionPlugin.dll", "new plugin");
            var statuses = new List<string>();

            PatchOutcome outcome = Run(statuses.Add);

            Assert.True(outcome.PluginReloadRequired, Log);
            Assert.Equal("Updates installed. Restarting the launcher to reload plugins...",
                statuses[statuses.Count - 1]);
        }

        [Fact]
        public void A_missing_plugin_restored_also_asks_for_a_restart()
        {
            _server.Publish("Plugins/GarmentMotionPlugin.dll", "plugin");

            Assert.True(Run().PluginReloadRequired, Log);
        }

        [Fact]
        public void Other_files_do_not_restart_the_loader()
        {
            WriteLocal("GarmentMotionHook.dll", "old hook");
            _server.Publish("GarmentMotionHook.dll", "new hook");
            _server.Publish("Plugins/plugin-state.json", "{}");

            PatchOutcome outcome = Run();

            Assert.True(outcome.CanLaunch, Log);
            Assert.True(outcome.ChangedAnything, Log);
            Assert.False(outcome.PluginReloadRequired);
        }

        [Fact]
        public void An_up_to_date_plugin_does_not_restart_the_loader()
        {
            // The restarted loader runs the patch again and must find nothing to
            // do, or it would restart forever.
            WriteLocal("Plugins/GarmentMotionPlugin.dll", "plugin");
            _server.Publish("Plugins/GarmentMotionPlugin.dll", "plugin");

            PatchOutcome outcome = Run();

            Assert.True(outcome.CanLaunch);
            Assert.False(outcome.PluginReloadRequired);
        }

        [Fact]
        public void A_second_reload_in_a_row_refuses_rather_than_restarting_again()
        {
            Environment.SetEnvironmentVariable(ClientPatcher.PluginReloadGuardVariable, "1");
            _server.Publish("Plugins/GarmentMotionPlugin.dll", "plugin");

            PatchOutcome outcome = Run();

            Assert.False(outcome.PluginReloadRequired);
            Assert.False(outcome.CanLaunch);
            Assert.False(string.IsNullOrEmpty(outcome.Message));
        }

        [Fact]
        public void A_self_update_restart_does_not_count_against_the_plugin_reload()
        {
            // A release changing the loader AND a plugin restarts once for each.
            Assert.NotEqual(SelfUpdate.GuardVariable, ClientPatcher.PluginReloadGuardVariable);
        }

        [Fact]
        public void Without_a_known_image_it_refuses_instead_of_launching_stale_plugins()
        {
            _server.Publish("Plugins/GarmentMotionPlugin.dll", "plugin");

            PatchOutcome outcome = ClientPatcher.Run(_root, _server.BaseUrl, TimeSpan.FromSeconds(10),
                null, null, null, null, StateDirectory);

            Assert.False(outcome.PluginReloadRequired);
            Assert.False(outcome.CanLaunch);
        }

        [Fact]
        public void A_failed_file_reports_the_failure_rather_than_a_restart()
        {
            _server.Publish("Plugins/GarmentMotionPlugin.dll", "plugin");
            _server.Publish("ini/broken.dat", "promised", "delivered");

            PatchOutcome outcome = Run();

            Assert.False(outcome.CanLaunch);
            Assert.False(outcome.PluginReloadRequired);
        }

        [Fact]
        public void Retrying_in_the_same_launcher_still_reloads_a_plugin_installed_during_a_failed_run()
        {
            _server.Publish("Plugins/GarmentMotionPlugin.dll", "new plugin");
            _server.Publish("ini/broken.dat", "promised", "delivered");

            PatchOutcome failed = Run();
            Assert.False(failed.CanLaunch, Log);
            Assert.False(failed.PluginReloadRequired, Log);
            Assert.Equal("new plugin", ReadLocal("Plugins/GarmentMotionPlugin.dll"));

            _server.SetServedFile("ini/broken.dat", "promised");
            PatchOutcome retried = Run();
            Assert.True(retried.PluginReloadRequired, Log);
            Assert.Equal("promised", ReadLocal("ini/broken.dat"));
        }

        private void WriteLocal(string relative, string content)
        {
            string path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
        }

        private string ReadLocal(string relative)
        {
            return File.ReadAllText(Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar)));
        }

        /// <summary>
        /// Just enough HTTP/1.1 to serve a manifest and its files. TcpListener
        /// rather than HttpListener, which needs a URL ACL without admin rights.
        /// </summary>
        private sealed class TinyServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly Thread _thread;
            private readonly Dictionary<string, byte[]> _files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            private readonly List<ManifestFile> _entries = new List<ManifestFile>();
            private volatile bool _stopped;
            public volatile string ManifestCachePolicy;
            public int ManifestRequests;
            public int ConditionalManifestRequests;
            private const string ManifestTag = "\"test-manifest\"";

            public TinyServer()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                BaseUrl = new Uri("http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/");
                _thread = new Thread(Serve) { IsBackground = true };
                _thread.Start();
            }

            public Uri BaseUrl { get; private set; }

            public void Publish(string path, string content)
            {
                Publish(path, content, content);
            }

            /// <summary>Lists <paramref name="promised"/> in the manifest and serves <paramref name="served"/>.</summary>
            public void Publish(string path, string promised, string served)
            {
                byte[] promisedBytes = Encoding.UTF8.GetBytes(promised);
                using (SHA256 sha = SHA256.Create())
                    _entries.Add(new ManifestFile { Path = path, Size = promisedBytes.Length, Sha256 = PatchPlanner.ToHex(sha.ComputeHash(promisedBytes)) });

                lock (_files) _files[path] = Encoding.UTF8.GetBytes(served);
            }

            public void SetServedFile(string path, string content)
            {
                lock (_files) _files[path] = Encoding.UTF8.GetBytes(content);
            }

            private byte[] Manifest()
            {
                long total = 0;
                foreach (ManifestFile e in _entries) total += e.Size;

                var json = new StringBuilder();
                json.Append("{\"schemaVersion\":").Append(CLCore.Patching.Manifest.SupportedSchemaVersion)
                    .Append(",\"version\":\"test\",\"fileCount\":").Append(_entries.Count)
                    .Append(",\"totalBytes\":").Append(total).Append(",\"files\":[");

                for (int i = 0; i < _entries.Count; i++)
                {
                    if (i > 0) json.Append(',');
                    json.Append("{\"path\":\"").Append(_entries[i].Path.Replace("\\", "\\\\"))
                        .Append("\",\"size\":").Append(_entries[i].Size)
                        .Append(",\"sha256\":\"").Append(_entries[i].Sha256).Append("\"}");
                }

                json.Append("]}");
                return Encoding.UTF8.GetBytes(json.ToString());
            }

            private void Serve()
            {
                while (!_stopped)
                {
                    TcpClient client;
                    try { client = _listener.AcceptTcpClient(); }
                    catch (SocketException) { return; }
                    catch (ObjectDisposedException) { return; }
                    // Stop can run after the loop check but before Accept starts.
                    // TcpListener then reports "not listening" rather than a socket error.
                    catch (InvalidOperationException) when (_stopped) { return; }

                    try
                    {
                        using (client)
                        using (NetworkStream stream = client.GetStream())
                        {
                            var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                            string requestLine = reader.ReadLine() ?? string.Empty;
                            string line;
                            bool conditional = false;
                            while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                                if (line.StartsWith("If-None-Match:", StringComparison.OrdinalIgnoreCase))
                                    conditional = string.Equals(line.Substring("If-None-Match:".Length).Trim(),
                                        ManifestTag, StringComparison.Ordinal);

                            string[] parts = requestLine.Split(' ');
                            string path = parts.Length > 1 ? Uri.UnescapeDataString(parts[1].TrimStart('/')) : string.Empty;

                            byte[] body = null;
                            string extraHeaders = string.Empty;
                            bool notModified = false;
                            if (path == "manifest.json")
                            {
                                Interlocked.Increment(ref ManifestRequests);
                                string policy = ManifestCachePolicy;
                                if (policy != null)
                                {
                                    extraHeaders = "ETag: " + ManifestTag + "\r\nCache-Control: " + policy + "\r\n";
                                    notModified = conditional;
                                    if (conditional) Interlocked.Increment(ref ConditionalManifestRequests);
                                }
                                body = notModified ? Array.Empty<byte>() : Manifest();
                            }
                            else if (path.StartsWith("files/", StringComparison.Ordinal))
                                lock (_files) _files.TryGetValue(path.Substring("files/".Length), out body);

                            string status = notModified ? "304 Not Modified" : body == null ? "404 Not Found" : "200 OK";
                            body = body ?? Array.Empty<byte>();

                            byte[] head = Encoding.ASCII.GetBytes(
                                "HTTP/1.1 " + status + "\r\nContent-Length: " + body.Length
                                + "\r\n" + extraHeaders + "Content-Type: application/octet-stream\r\nConnection: close\r\n\r\n");
                            stream.Write(head, 0, head.Length);
                            stream.Write(body, 0, body.Length);
                        }
                    }
                    catch (IOException) { }
                }
            }

            public void Dispose()
            {
                _stopped = true;
                _listener.Stop();
                if (!_thread.Join(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("The patch test server did not stop.");
            }
        }
    }
}
