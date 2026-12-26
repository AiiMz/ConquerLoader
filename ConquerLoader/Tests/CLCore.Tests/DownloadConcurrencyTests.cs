using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CLCore.Patching;
using Xunit;

namespace CLCore.Tests.Patching
{
    public sealed class DownloadConcurrencyTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "clpatch-download-" + Guid.NewGuid().ToString("N"));

        public DownloadConcurrencyTests()
        {
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
        }

        [Theory]
        [InlineData("v1001", "v1001")]
        [InlineData(null, null)]
        [InlineData("v1001\nextra text", null)]
        [InlineData(1001, null)]
        public void Reports_the_target_version_before_downloading_when_available(object clientVersion, string expected)
        {
            const string path = "ini/Cn_Res.ini";
            var assets = new Dictionary<string, string> { [path] = "fixture" };
            using var origin = new Origin(assets, clientVersion: clientVersion);
            var targets = new List<string>();

            PatchOutcome patch = Run(origin, reportPatchTarget: version =>
            {
                Assert.Empty(origin.Requests);
                targets.Add(version);
            });

            Assert.True(patch.CanLaunch, patch.Summary);
            Assert.Equal(assets[path], File.ReadAllText(Path.Combine(_root, path)));
            if (expected == null)
                Assert.Empty(targets);
            else
                Assert.Equal(expected, Assert.Single(targets));
        }

        [Fact]
        public async Task Http11_files_download_with_four_workers_and_ordered_progress()
        {
            var assets = Enumerable.Range(0, 12).ToDictionary(
                index => "ani/" + index + ".ani", index => "fixture " + index);
            var progress = new List<int>();
            var statuses = new List<string>();
            var log = new List<string>();
            var firstWave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int active = 0;
            int peak = 0;
            using var origin = new Origin(assets, async (_, _, cancellation) =>
            {
                int inFlight = Interlocked.Increment(ref active);
                int observed = Volatile.Read(ref peak);
                while (inFlight > observed)
                {
                    int previous = Interlocked.CompareExchange(ref peak, inFlight, observed);
                    if (previous == observed) break;
                    observed = previous;
                }
                if (inFlight == 4) firstWave.TrySetResult(true);
                try
                {
                    await release.Task.WaitAsync(cancellation);
                    await Task.Delay(20, cancellation);
                    return null;
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            });

            Task<PatchOutcome> patch = Task.Run(() => Run(origin, log.Add, (done, _) => progress.Add(done), statuses.Add));
            try
            {
                await firstWave.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(4, Volatile.Read(ref peak));

                PatchOutcome overlapping = Run(origin);
                Assert.False(overlapping.CanLaunch);
                Assert.Contains("lock the client folder", overlapping.Summary);
            }
            finally
            {
                release.TrySetResult(true);
                await patch;
            }

            Assert.True((await patch).CanLaunch, string.Join(Environment.NewLine, log));
            Assert.Equal(4, peak);
            Assert.Equal(Enumerable.Range(1, assets.Count), progress);
            Assert.Contains(log, line => line.Contains("12 HTTP/1.1"));
            Assert.Equal("Updated 12 file(s). Preparing to launch...", statuses.Last());
            foreach (var asset in assets)
                Assert.Equal(asset.Value, File.ReadAllText(Path.Combine(_root, asset.Key)));
        }

        [Fact]
        public void Permanent_and_invalid_responses_leave_old_files_and_other_files_finish()
        {
            var assets = new Dictionary<string, string>
            {
                ["ani/missing.ani"] = "new missing",
                ["ani/invalid.ani"] = "valid",
                ["ani/working.ani"] = "verified",
                ["ani/oversized.ani"] = "tiny",
            };
            Directory.CreateDirectory(Path.Combine(_root, "ani"));
            File.WriteAllText(Path.Combine(_root, "ani/missing.ani"), "original missing");
            File.WriteAllText(Path.Combine(_root, "ani/invalid.ani"), "stale");
            using var origin = new Origin(assets, (path, _, _) =>
            {
                var reply = path switch
                {
                    "ani/missing.ani" => new Reply("404 Not Found", ""),
                    "ani/invalid.ani" => new Reply("200 OK", "wrong"),
                    "ani/oversized.ani" => new Reply("200 OK", "more than tiny"),
                    _ => null,
                };
                return Task.FromResult(reply);
            });

            PatchOutcome patch = Run(origin);
            Assert.False(patch.CanLaunch);
            Assert.False(patch.PluginReloadRequired);
            Assert.True(patch.ChangedAnything);
            Assert.Equal("original missing", File.ReadAllText(Path.Combine(_root, "ani/missing.ani")));
            Assert.Equal("stale", File.ReadAllText(Path.Combine(_root, "ani/invalid.ani")));
            Assert.Equal("verified", File.ReadAllText(Path.Combine(_root, "ani/working.ani")));
            Assert.Equal(1, origin.Requests["ani/missing.ani"]);
            Assert.Equal(1, origin.Requests["ani/invalid.ani"]);
            Assert.Equal(1, origin.Requests["ani/oversized.ani"]);
            Assert.Empty(Directory.EnumerateFiles(_root, "*" + FileInstaller.PartialSuffix, SearchOption.AllDirectories));
            Assert.False(File.Exists(Path.Combine(_root, ".eapatch-lock")));
        }

        [Fact]
        public void An_interrupted_body_is_retried_without_counting_bytes_twice()
        {
            const string path = "ani/large.ani";
            string payload = new string('x', 1000);
            var assets = new Dictionary<string, string> { [path] = payload };
            using var origin = new Origin(assets, (_, attempt, _) => Task.FromResult(
                attempt == 1 ? new Reply("200 OK", payload[..200], payload.Length) : null));
            var log = new List<string>();

            PatchOutcome patch = Run(origin, log.Add);

            Assert.True(patch.CanLaunch, string.Join(Environment.NewLine, log));
            Assert.Equal(payload, File.ReadAllText(Path.Combine(_root, path)));
            Assert.Equal(2, origin.Requests[path]);
            Assert.Contains(log, line => line.Contains("1000 decoded bytes installed") && line.Contains("2 request attempts"));
            Assert.False(Run(origin).ChangedAnything);
            Assert.Equal(2, origin.Requests[path]);
        }

        [Fact]
        public void Files_just_downloaded_are_not_hashed_again_on_the_next_launch()
        {
            string probe = Path.Combine(_root, "probe");
            File.WriteAllText(probe, "x");
            using (var handle = File.OpenRead(probe))
                if (FileStamp.TryRead(handle.SafeFileHandle) == null)
                    return; // The verified-hash cache is the optional Windows NTFS fast path.

            var assets = Enumerable.Range(0, 3).ToDictionary(index => "ani/" + index + ".ani", index => "fixture " + index);
            using var origin = new Origin(assets);

            PatchOutcome first = Run(origin);
            Assert.True(first.CanLaunch, first.Summary);
            Assert.True(first.ChangedAnything);

            var log = new List<string>();
            PatchOutcome second = Run(origin, log.Add);

            Assert.True(second.CanLaunch, second.Summary);
            Assert.False(second.ChangedAnything);
            Assert.Contains(log, line => line.Contains("hashed 0 file(s)") && line.Contains("reused 3 verified hash(es)"));
        }

        [Fact]
        public void Colliding_windows_destinations_do_not_start_downloads()
        {
            var assets = new Dictionary<string, string>
            {
                ["ani/item.ani"] = "lower",
                ["ani/Item.ani"] = "upper",
            };
            using var origin = new Origin(assets);

            PatchOutcome patch = Run(origin);

            Assert.False(patch.ChangedAnything);
            Assert.Contains("destinations overlap", patch.Summary);
            Assert.Empty(origin.Requests);
        }

        private PatchOutcome Run(Origin origin, Action<string> log = null, Action<int, int> progress = null,
            Action<string> status = null, Action<string> reportPatchTarget = null)
        {
            return ClientPatcher.Run(_root, origin.Url, TimeSpan.FromSeconds(10), log, progress, null, status,
                Path.Combine(_root, "patch-state"), reportPatchTarget);
        }

        private sealed record Reply(string Status, string Body, int? ExpectedLength = null);

        private sealed class Origin : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private readonly ConcurrentBag<Task> _connections = new ConcurrentBag<Task>();
            private readonly Dictionary<string, string> _assets;
            private readonly Func<string, int, CancellationToken, Task<Reply>> _reply;
            private readonly string _manifest;
            private readonly Task _accept;

            public ConcurrentDictionary<string, int> Requests { get; } = new ConcurrentDictionary<string, int>();
            public Uri Url { get; }

            public Origin(Dictionary<string, string> assets, Func<string, int, CancellationToken, Task<Reply>> reply = null,
                object clientVersion = null)
            {
                _assets = assets;
                _reply = reply;
                var entries = assets.Select(asset => new
                {
                    path = asset.Key,
                    size = Encoding.UTF8.GetByteCount(asset.Value),
                    sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(asset.Value))),
                }).ToArray();
                _manifest = JsonSerializer.Serialize(new
                {
                    schemaVersion = Manifest.SupportedSchemaVersion,
                    version = "download-tests",
                    clientVersion,
                    fileCount = entries.Length,
                    totalBytes = entries.Sum(entry => entry.size),
                    files = entries,
                }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

                _listener.Start();
                Url = new Uri("http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/");
                _accept = AcceptAsync();
            }

            private async Task AcceptAsync()
            {
                CancellationToken cancellation = _stop.Token;
                try
                {
                    while (!cancellation.IsCancellationRequested)
                    {
                        TcpClient client = await _listener.AcceptTcpClientAsync(cancellation);
                        _connections.Add(ServeAsync(client, cancellation));
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (SocketException) when (cancellation.IsCancellationRequested) { }
            }

            private async Task ServeAsync(TcpClient client, CancellationToken cancellation)
            {
                using (client)
                using (NetworkStream stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true))
                {
                    try
                    {
                        string request = await reader.ReadLineAsync(cancellation);
                        string line;
                        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(cancellation))) { }
                        string target = request?.Split(' ')[1] ?? string.Empty;
                        Reply reply = new Reply("404 Not Found", "");
                        if (target == "/manifest.json")
                        {
                            reply = new Reply("200 OK", _manifest);
                        }
                        else if (target.StartsWith("/files/", StringComparison.Ordinal))
                        {
                            string path = Uri.UnescapeDataString(target["/files/".Length..]);
                            if (_assets.TryGetValue(path, out string payload))
                            {
                                int count = Requests.AddOrUpdate(path, 1, (_, previous) => previous + 1);
                                reply = (_reply == null ? null : await _reply(path, count, cancellation))
                                    ?? new Reply("200 OK", payload);
                            }
                        }

                        byte[] body = Encoding.UTF8.GetBytes(reply.Body);
                        byte[] headers = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 {reply.Status}\r\nContent-Length: {reply.ExpectedLength ?? body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(headers, cancellation);
                        await stream.WriteAsync(body, cancellation);
                    }
                    catch (IOException) { }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                }
            }

            public void Dispose()
            {
                _stop.Cancel();
                _listener.Stop();
                _accept.GetAwaiter().GetResult();
                Task.WhenAll(_connections).GetAwaiter().GetResult();
                _stop.Dispose();
            }
        }
    }
}
