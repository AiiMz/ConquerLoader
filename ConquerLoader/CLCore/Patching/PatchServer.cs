using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;

namespace CLCore.Patching
{
    internal sealed class DownloadMetrics
    {
        public int Attempts;
        public int Http11Responses;
        public int Http2Responses;
        public TimeSpan Headers;
        public TimeSpan TransferAndVerify;
        public TimeSpan Install;
        public TimeSpan RetryWait;
    }

    /// <summary>
    /// The network half of the patcher.
    ///
    /// The launch worker waits for patching to finish, while bounded content
    /// workers share this HTTP client's pooled connections and stream verified
    /// files to disk.
    /// </summary>
    public sealed class PatchServer : IDisposable
    {
        private const int Attempts = 3;

        private readonly HttpClient _http;
        private readonly Uri _baseUrl;
        private readonly TimeSpan _timeout;

        public PatchServer(Uri baseUrl, TimeSpan timeout)
        {
            _baseUrl = baseUrl;
            _timeout = timeout;

            // .NET 10 negotiates TLS through the OS defaults. ServicePointManager
            // does not control HttpClient's TLS policy on the supported runtime.
            HttpClientHandler handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,

                // The patcher writes files to disk from whatever it is handed, so
                // it follows redirects to nowhere. A redirect here would mean the
                // site is misconfigured, and quietly fetching from the new
                // location is how a captive portal serves a few hundred copies of
                // a login page over a working install.
                AllowAutoRedirect = false,
            };

            _http = new HttpClient(handler)
            {
                Timeout = timeout,
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            _http.DefaultRequestHeaders.Add("User-Agent", "ConquerLoader-Patcher/1.0");
        }

        public Uri BaseUrl
        {
            get { return _baseUrl; }
        }

        public string GetManifestJson()
        {
            Uri url = new Uri(_baseUrl, "manifest.json");

            using (HttpResponseMessage response = Send(url, NotFoundIsMissingManifest))
                return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }

        internal Manifest GetValidatedManifest(string cachePath, Action<string> log)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            Uri url = new Uri(_baseUrl, "manifest.json");
            string key = PatchLocalState.Key(url.AbsoluteUri);
            SavedManifest saved = PatchLocalState.Read<SavedManifest>(cachePath);
            EntityTagHeaderValue tag;
            if (saved != null && saved.UrlKey == key && !string.IsNullOrEmpty(saved.Json) &&
                EntityTagHeaderValue.TryParse(saved.ETag, out tag) && tag != EntityTagHeaderValue.Any)
            {
                using (HttpResponseMessage response = Send(url, NotFoundIsMissingManifest, tag))
                {
                    if (response.StatusCode != HttpStatusCode.NotModified)
                        return AcceptManifest(response, cachePath, key, log, timer);

                    if (MayUseSavedManifest(response, tag) &&
                        string.Equals(PatchLocalState.Key(saved.Json), saved.JsonHash, StringComparison.Ordinal))
                    {
                        long fetchMs = timer.ElapsedMilliseconds;
                        try
                        {
                            Manifest unchanged = ManifestReader.Parse(saved.Json);
                            ClientPaths.ValidateInstallPaths(unchanged);
                            log("Manifest revalidated (HTTP 304) in " + fetchMs + " ms and parsed in " +
                                (timer.ElapsedMilliseconds - fetchMs) + " ms.");
                            return unchanged;
                        }
                        catch (InvalidDataException)
                        {
                            // A bad cache is repaired with an unconditional request.
                        }
                    }
                }

                PatchLocalState.Delete(cachePath);
            }

            using (HttpResponseMessage response = Send(url, NotFoundIsMissingManifest))
                return AcceptManifest(response, cachePath, key, log, timer);
        }

        private static bool MayUseSavedManifest(HttpResponseMessage response, EntityTagHeaderValue requested)
        {
            var tag = response.Headers.ETag;
            return response.Headers.CacheControl?.NoStore != true && HasSupportedVary(response) &&
                (tag == null || string.Equals(tag.Tag, requested.Tag, StringComparison.Ordinal));
        }

        private static Manifest AcceptManifest(HttpResponseMessage response, string cachePath, string urlKey,
            Action<string> log, System.Diagnostics.Stopwatch timer)
        {
            var cacheControl = response.Headers.CacheControl;
            var tag = response.Headers.ETag;
            bool explicitlyCacheable = cachePath != null && response.StatusCode == HttpStatusCode.OK &&
                tag != null && tag != EntityTagHeaderValue.Any && HasSupportedVary(response) &&
                cacheControl != null && !cacheControl.NoStore &&
                (cacheControl.NoCache || cacheControl.Private || cacheControl.Public || cacheControl.MaxAge.HasValue);
            if (!explicitlyCacheable) PatchLocalState.Delete(cachePath);

            long headersMs = timer.ElapsedMilliseconds;
            string json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            long fetchMs = timer.ElapsedMilliseconds;
            Manifest manifest = ManifestReader.Parse(json);
            ClientPaths.ValidateInstallPaths(manifest);
            log("Manifest fetched in " + fetchMs + " ms (headers at " + headersMs +
                " ms) and parsed in " + (timer.ElapsedMilliseconds - fetchMs) + " ms.");

            if (explicitlyCacheable)
                PatchLocalState.Write(cachePath, new SavedManifest
                {
                    UrlKey = urlKey,
                    ETag = tag.ToString(),
                    Json = json,
                    JsonHash = PatchLocalState.Key(json),
                });
            return manifest;
        }

        private static bool HasSupportedVary(HttpResponseMessage response)
        {
            foreach (string header in response.Headers.Vary)
                if (!string.Equals(header, "Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                    return false;
            return true;
        }

        private sealed class SavedManifest
        {
            public string UrlKey { get; set; }
            public string ETag { get; set; }
            public string Json { get; set; }
            public string JsonHash { get; set; }
        }

        /// <summary>Fetches one file and installs it, verified.</summary>
        public void Download(ManifestFile entry, string clientRoot)
        {
            Download(entry, clientRoot, null);
        }

        public void Download(ManifestFile entry, string clientRoot, Action<string> status)
        {
            Download(entry, clientRoot, DownloadProgress(entry, status), status, null);
        }

        internal void Download(ManifestFile entry, string clientRoot, Action<long> progress, Action<string> status, DownloadMetrics metrics)
        {
            string partial = Fetch(entry, clientRoot, progress, status, metrics);
            long started = Stopwatch.GetTimestamp();
            try
            {
                FileInstaller.InstallStaged(clientRoot, entry, partial, status);
            }
            finally
            {
                if (metrics != null) metrics.Install += Stopwatch.GetElapsedTime(started);
            }
        }

        /// <summary>
        /// The same fetch, stopping one step short: the verified bytes are left
        /// in the sibling .part file and its path is returned.
        ///
        /// For the loader updating itself, which cannot go through
        /// <see cref="FileInstaller.Install"/> because a running image cannot be
        /// deleted. See <see cref="SelfUpdate"/>.
        /// </summary>
        public string DownloadStaged(ManifestFile entry, string clientRoot)
        {
            return DownloadStaged(entry, clientRoot, null);
        }

        public string DownloadStaged(ManifestFile entry, string clientRoot, Action<string> status)
        {
            return Fetch(entry, clientRoot, DownloadProgress(entry, status), status, null);
        }

        private static Action<long> DownloadProgress(ManifestFile entry, Action<string> status)
        {
            if (status == null) return null;
            return received => status("Downloading: " + entry.Path + " ("
                + FormatBytes(received) + " / " + FormatBytes(entry.Size) + ")");
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            return (bytes / 1024.0 / 1024.0).ToString("F1") + " MB";
        }

        private string Fetch(ManifestFile entry, string clientRoot, Action<long> progress, Action<string> status, DownloadMetrics metrics)
        {
            Uri url = ClientPaths.FileUrl(_baseUrl, entry.Path);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (metrics != null) metrics.Attempts++;
                    status?.Invoke("Connecting to download: " + entry.Path + " (attempt " + attempt + " of " + Attempts + ")");
                    using (HttpResponseMessage response = SendFile(url, metrics))
                    using (Stream body = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    using (var readTimeout = new CancellationTokenSource())
                    {
                        long started = Stopwatch.GetTimestamp();
                        try
                        {
                            return FileInstaller.Stage(clientRoot, entry,
                                (buffer, offset, count) => ReadBody(body, readTimeout, buffer, offset, count),
                                progress, status);
                        }
                        finally
                        {
                            if (metrics != null) metrics.TransferAndVerify += Stopwatch.GetElapsedTime(started);
                        }
                    }
                }
                catch (Exception ex) when (IsTransient(ex))
                {
                    if (attempt == Attempts)
                        throw new IOException(entry.Path + ": " + ex.Message, ex);

                    status?.Invoke("Download interrupted. Retrying: " + entry.Path + " in " + attempt + " second(s)...");
                    long waiting = Stopwatch.GetTimestamp();
                    Thread.Sleep(TimeSpan.FromSeconds(attempt));
                    if (metrics != null) metrics.RetryWait += Stopwatch.GetElapsedTime(waiting);
                }
            }
        }

        private HttpResponseMessage SendFile(Uri url, DownloadMetrics metrics)
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                HttpResponseMessage response = Send(url, NotFoundIsMissingFile);
                if (metrics != null)
                {
                    if (response.Version.Major == 2) metrics.Http2Responses++;
                    else if (response.Version == HttpVersion.Version11) metrics.Http11Responses++;
                }
                return response;
            }
            finally
            {
                if (metrics != null) metrics.Headers += Stopwatch.GetElapsedTime(started);
            }
        }

        private int ReadBody(Stream body, CancellationTokenSource readTimeout, byte[] buffer, int offset, int count)
        {
            // HttpClient.Timeout ends at the response headers when streaming.
            // Bound an idle read so a stalled transfer eventually frees its worker.
            readTimeout.CancelAfter(_timeout);
            try
            {
                return body.ReadAsync(buffer, offset, count, readTimeout.Token).GetAwaiter().GetResult();
            }
            catch (IOException ex)
            {
                // Only network I/O reaches the retry policy. Disk errors and
                // rejected hashes or sizes are already actionable.
                throw new HttpRequestException("Connection interrupted while receiving the file: " + ex.Message, ex);
            }
            catch (OperationCanceledException ex) when (readTimeout.IsCancellationRequested)
            {
                throw new HttpRequestException("Timed out waiting for patch data.", ex);
            }
            finally
            {
                readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }

        private static bool IsTransient(Exception ex)
        {
            if (ex is OperationCanceledException) return true;
            if (!(ex is HttpRequestException request)) return false;
            if (!request.StatusCode.HasValue) return true;

            switch ((int)request.StatusCode.Value)
            {
                case 408: // Request Timeout
                case 429: // Too Many Requests
                case 500: // Internal Server Error
                case 502: // Bad Gateway
                case 503: // Service Unavailable
                case 504: // Gateway Timeout
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The two 404s mean opposite things and the hint has to say which.
        /// Sending the file hint for a missing manifest tells a player their
        /// deploy is in progress when what actually happened is that the server
        /// entry points at the wrong URL - which is how a wrong PatchManifestUrl
        /// survives a support conversation.
        /// </summary>
        private const string NotFoundIsMissingManifest =
            " There is no patch server at that address, or the site is not serving one yet.";

        private const string NotFoundIsMissingFile =
            " The server has the manifest but not this file, which usually means a deploy is still in progress.";

        private HttpResponseMessage Send(Uri url, string notFoundHint, EntityTagHeaderValue cachedTag = null)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = _http.DefaultRequestVersion,
                VersionPolicy = _http.DefaultVersionPolicy,
            })
            {
                // Belt and braces against an intermediate cache. The patch layer is
                // normally served no-store, but this runs on networks nobody here
                // owns.
                request.Headers.Add("Cache-Control", "no-cache");
                request.Headers.Add("Pragma", "no-cache");
                if (cachedTag != null) request.Headers.IfNoneMatch.Add(cachedTag);

                HttpResponseMessage response = _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                    .GetAwaiter()
                    .GetResult();

                if (!response.IsSuccessStatusCode && (cachedTag == null || response.StatusCode != HttpStatusCode.NotModified))
                {
                    int status = (int)response.StatusCode;
                    response.Dispose();

                    // A 404 is worth its own sentence either way: on a file it is the
                    // signature of a manifest and a patch layer published out of
                    // step, or of a case-sensitivity mismatch between the generator
                    // and the web server.
                    string detail = status == 404 ? notFoundHint : string.Empty;

                    throw new HttpRequestException("HTTP " + status + " for " + url + "." + detail, null, (HttpStatusCode)status);
                }

                return response;
            }
        }

        public void Dispose()
        {
            _http.Dispose();
        }
    }
}
