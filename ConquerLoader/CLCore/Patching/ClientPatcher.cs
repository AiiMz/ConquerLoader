using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CLCore.Patching
{
    /// <summary>
    /// What the patch attempt decided, in the two terms the caller needs: may
    /// the game start, and what does the player get told.
    /// </summary>
    public sealed class PatchOutcome
    {
        /// <summary>Whether the loader should go on and start the client.</summary>
        public bool CanLaunch = true;

        /// <summary>
        /// Shown to the player when <see cref="CanLaunch"/> is false. Written to
        /// be read by somebody who wanted to play a game, not by a developer.
        /// </summary>
        public string Message;

        /// <summary>One line for conquerloader.log, always set.</summary>
        public string Summary;

        /// <summary>True when at least one file was actually written.</summary>
        public bool ChangedAnything;

        /// <summary>
        /// The loader replaced itself and the caller must start
        /// <see cref="RelaunchImagePath"/> and stop being this process. Issue #53.
        ///
        /// NOTHING ELSE WAS PATCHED in a run that sets this. The content check is
        /// left to the restarted process, so the files are compared by the loader
        /// version that shipped with the manifest describing them rather than by
        /// the one that is about to be replaced.
        /// </summary>
        public bool RelaunchRequired;

        /// <summary>Where the replacement loader now is. Set with <see cref="RelaunchRequired"/> or <see cref="PluginReloadRequired"/>.</summary>
        public string RelaunchImagePath;

        /// <summary>
        /// The patch replaced a plugin DLL, and the plugins this process loaded
        /// when its window opened are the old ones. The caller must restart the
        /// loader at <see cref="RelaunchImagePath"/> instead of launching the
        /// game, so the client never starts with plugins that do not match it.
        /// Only set on a run where every file was patched successfully.
        /// </summary>
        public bool PluginReloadRequired;
    }

    /// <summary>
    /// Brings an installed client into line with the server's patch layer, then
    /// says whether it is safe to launch. Runs from the loader's launch path,
    /// before the client process is started.
    ///
    /// FAILURE HAS TO BE VISIBLE, AND THE DEFAULT DIFFERS BY FAILURE. The patch
    /// site being unreachable has nothing to do with whether the game server is
    /// up, so "I could not check for updates" must not become "you cannot play".
    /// But a file that could not be written IS a broken install, and a client
    /// missing art it expects fails in ways that look like a server bug. So:
    ///
    ///   * The manifest could not be fetched  -> LAUNCH. Nothing is known to be
    ///     wrong with the install; only the update check failed.
    ///   * Files could not be updated         -> DO NOT LAUNCH. Something IS
    ///     known to be wrong with the install.
    ///
    /// Everything it decides is written to the loader's log through
    /// <c>log</c>, because the alternative - a launcher that silently does or
    /// does not update - is the failure this whole feature exists to remove.
    /// </summary>
    public static class ClientPatcher
    {
        /// <summary>
        /// Long enough for a large file on a domestic line, short enough that a
        /// black-holed connection does not look like a hung launcher.
        /// </summary>
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
        public const string FullCheckVariable = "CONQUERLOADER_FULL_PATCH_CHECK";
        private const int DownloadWorkers = 4;

        private static readonly ConcurrentDictionary<string, HashSet<string>> PendingPluginReloads
            = new ConcurrentDictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Checks <paramref name="clientRoot"/> against the patch layer at
        /// <paramref name="baseUrl"/> and repairs what differs.
        ///
        /// <paramref name="log"/> receives one line per decision.
        /// <paramref name="progress"/> receives (done, total) as files are
        /// written, so a caller with a progress bar can move it; both may be
        /// null.
        /// </summary>
        public static PatchOutcome Run(string clientRoot, Uri baseUrl, TimeSpan timeout, Action<string> log, Action<int, int> progress)
        {
            return Run(clientRoot, baseUrl, timeout, log, progress, null);
        }

        /// <summary>
        /// As above, and additionally keeps the loader itself in step.
        ///
        /// <paramref name="runningImagePath"/> is the executable this process is
        /// running from, or null to disable self-update entirely. Null is what
        /// every test and every caller that is not the launch path passes, and it
        /// is the behaviour this method had before issue #53.
        /// </summary>
        public static PatchOutcome Run(string clientRoot, Uri baseUrl, TimeSpan timeout, Action<string> log, Action<int, int> progress, string runningImagePath)
        {
            return Run(clientRoot, baseUrl, timeout, log, progress, runningImagePath, null);
        }

        /// <summary>Reports player-facing patch activity independently of the log and percentage.</summary>
        public static PatchOutcome Run(string clientRoot, Uri baseUrl, TimeSpan timeout, Action<string> log, Action<int, int> progress, string runningImagePath, Action<string> status)
        {
            return Run(clientRoot, baseUrl, timeout, log, progress, runningImagePath, status, stateDirectory: null);
        }

        /// <summary>Also reports the target release number when the manifest supplies one.</summary>
        public static PatchOutcome Run(string clientRoot, Uri baseUrl, TimeSpan timeout, Action<string> log,
            Action<int, int> progress, string runningImagePath, Action<string> status, Action<string> reportPatchTarget)
        {
            return Run(clientRoot, baseUrl, timeout, log, progress, runningImagePath, status, null, reportPatchTarget);
        }

        internal static PatchOutcome Run(string clientRoot, Uri baseUrl, TimeSpan timeout, Action<string> log,
            Action<int, int> progress, string runningImagePath, Action<string> status, string stateDirectory,
            Action<string> reportPatchTarget = null)
        {
            if (clientRoot == null) throw new ArgumentNullException(nameof(clientRoot));
            if (baseUrl == null) throw new ArgumentNullException(nameof(baseUrl));

            PatchOutcome outcome = new PatchOutcome();
            Action<string> write = log ?? delegate { };

            write("Patch check: " + clientRoot + " against " + baseUrl);

            if (!Directory.Exists(clientRoot))
            {
                // Not fatal to the launch: the loader is about to fail on its own
                // terms if the client really is not there, and it says so better.
                outcome.Summary = "Patch check skipped: no such client directory " + clientRoot + ".";
                write(outcome.Summary);
                status?.Invoke("Update check skipped: client folder not found.");
                return outcome;
            }

            clientRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(clientRoot));
            FileStream installLock;
            try
            {
                installLock = new FileStream(Path.Combine(clientRoot, ClientPaths.InstallLockName),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                outcome.CanLaunch = false;
                outcome.Summary = "Could not lock the client folder for updates: " + ex.Message;
                outcome.Message = "Close other launchers using this client folder, then try again. "
                    + "Make sure the launcher can write to the folder.";
                write(outcome.Summary);
                status?.Invoke("Could not lock the client folder for updates.");
                return outcome;
            }

            using (installLock)
                return RunLocked(clientRoot, baseUrl, timeout, outcome, write, progress, runningImagePath, status,
                    stateDirectory, reportPatchTarget);
        }

        private static PatchOutcome RunLocked(string clientRoot, Uri baseUrl, TimeSpan timeout, PatchOutcome outcome,
            Action<string> write, Action<int, int> progress, string runningImagePath, Action<string> status,
            string stateDirectory, Action<string> reportPatchTarget)
        {
            // Before the fetch, so an image left by the previous launch is cleared
            // even on a run where the patch site turns out to be unreachable. It
            // could not have been deleted by the process that replaced it - that
            // process was still running from it.
            int swept = SelfUpdate.SweepSuperseded(runningImagePath, write);
            if (swept > 0)
                write("Removed " + swept + " superseded loader image(s) from the previous update.");

            // Set the moment the first byte is written anywhere. It is what
            // separates "we never touched the install" from "we touched it and
            // then something went wrong", and those two want opposite defaults.
            bool touchedTheInstall = false;

            try
            {
                using (PatchServer server = new PatchServer(baseUrl, timeout))
                {
                    Manifest manifest;
                    string state = stateDirectory ?? PatchLocalState.DirectoryFor(clientRoot);

                    try
                    {
                        status?.Invoke("Checking for updates: downloading the file list...");
                        manifest = server.GetValidatedManifest(state == null ? null : Path.Combine(state, "manifest.json"), write);
                    }
                    catch (Exception ex) when (ex is IOException || ex is HttpRequestException || ex is InvalidDataException || ex is OperationCanceledException)
                    {
                        // Default LAUNCH. This says nothing about whether the game
                        // server is up - it usually means the website is
                        // mid-deploy, or this machine is offline.
                        outcome.Summary = "Could not check for updates, launching anyway: " + ex.Message;
                        write(outcome.Summary);
                        status?.Invoke("Could not check for updates. Continuing to launch...");
                        ReportPendingPluginReload(clientRoot, outcome, runningImagePath, write);
                        return outcome;
                    }

                    string clientVersion = manifest.ClientVersion;
                    if (reportPatchTarget != null && clientVersion != null && Regex.IsMatch(clientVersion, @"\Av[1-9][0-9]{3}\z"))
                        reportPatchTarget(clientVersion);

                    bool fullCheck = Environment.GetEnvironmentVariable(FullCheckVariable) == "1";
                    var scanTime = Stopwatch.StartNew();
                    var verified = new VerifiedPatchFiles(state == null ? null : Path.Combine(state, "verified-files.json"),
                        DateTime.UtcNow, fullCheck);
                    write("Manifest " + manifest.Version + ", " + manifest.FileCount + " files. Checking local files...");

                    // ---------------------------------------------------------
                    // The loader itself, before anything else. Issue #53.
                    // ---------------------------------------------------------
                    // FIRST, and alone in its run. A newer loader may read a
                    // manifest this one cannot, so the content comparison belongs
                    // to the version that shipped with the document describing it.
                    ManifestFile loaderEntry = FindRunningImage(manifest, clientRoot, runningImagePath);
                    var scanCounts = new PatchPlan();

                    status?.Invoke("Checking the launcher for updates...");
                    if (loaderEntry != null && PatchPlanner.CheckFile(runningImagePath, loaderEntry, verified, scanCounts) != PatchReason.UpToDate)
                    {
                        if (SelfUpdate.GuardIsSet())
                        {
                            // Already restarted once this launch and STILL out of
                            // date. Almost certainly the published bytes do not
                            // match the hash published for them - and the wrong
                            // answer here is to try again, which is a launcher
                            // that never launches on every machine at once. Say
                            // so, patch the content, and let the player play.
                            write("The loader is still out of date after restarting once. "
                                + "Leaving it alone - the patch layer is publishing a loader that does not match its own hash.");
                        }
                        else
                        {
                            write("Loader out of date (" + loaderEntry.Path + ", " + Megabytes(loaderEntry.Size) + "). Updating it first.");

                            string staged = null;

                            try
                            {
                                staged = server.DownloadStaged(loaderEntry, clientRoot, status);

                                status?.Invoke("Installing launcher update...");
                                string superseded = SelfUpdate.Replace(runningImagePath, staged);
                                staged = null;

                                outcome.ChangedAnything = true;
                                outcome.RelaunchRequired = true;
                                outcome.RelaunchImagePath = runningImagePath;
                                outcome.Summary = "Loader updated; restarting it before checking the client files.";

                                write("Replaced " + Path.GetFileName(runningImagePath)
                                    + "; the previous one is " + Path.GetFileName(superseded) + " and is removed on the next launch.");
                                write(outcome.Summary);
                                status?.Invoke("Launcher updated. Restarting...");

                                return outcome;
                            }
                            catch (LoaderNotRestoredException ex)
                            {
                                // The only failure here that costs the player
                                // anything: there is no loader at its own name any
                                // more. Said now, while there is still a running
                                // one to say it with, because the alternative is a
                                // shortcut that stops working tomorrow.
                                outcome.CanLaunch = false;
                                outcome.Summary = ex.Message;
                                outcome.Message =
                                    "The loader could not finish updating itself, and could not be put back."
                                    + Environment.NewLine + Environment.NewLine
                                    + "Your working loader is now called:" + Environment.NewLine
                                    + "    " + Path.GetFileName(ex.SupersededPath) + Environment.NewLine + Environment.NewLine
                                    + "Rename it back to " + Path.GetFileName(ex.ExpectedPath) + " and start it again."
                                    + Environment.NewLine
                                    + "Nothing else about your install was changed.";

                                write(outcome.Summary + Environment.NewLine + ex);
                                return outcome;
                            }
                            catch (Exception ex) when (ex is IOException || ex is HttpRequestException || ex is UnauthorizedAccessException)
                            {
                                // EVERY OTHER FAILURE LEAVES THE INSTALL AS IT WAS,
                                // so it must not stop the launch. A locked file
                                // during the rename - a scanner reading a 47 MB exe
                                // is the routine cause - would otherwise mean a
                                // player cannot play because an update they did not
                                // ask for could not be applied. The old loader is
                                // still the one running, and it still works.
                                write("Could not update the loader, carrying on with the one that is running: " + ex.Message);
                            }
                            finally
                            {
                                FileInstaller.Discard(staged);
                            }
                        }
                    }

                    status?.Invoke("Checking client files...");
                    Stopwatch checking = Stopwatch.StartNew();
                    bool firstChecked = true;
                    PatchPlan plan = PatchPlanner.Create(clientRoot, manifest, (index, totalFiles, path) =>
                    {
                        if (firstChecked || index == totalFiles || checking.ElapsedMilliseconds >= 100)
                        {
                            status?.Invoke("Checking file " + index + " of " + totalFiles + ": " + path);
                            checking.Restart();
                            firstChecked = false;
                        }
                    }, verified, scanCounts);
                    verified.Save();
                    write("Local check in " + scanTime.ElapsedMilliseconds + " ms" + (fullCheck ? " (forced)" : "") +
                        ": hashed " + plan.HashChecks + " file(s), " + Megabytes(plan.HashedBytes) +
                        " and reused " + plan.ReusedHashes + " verified hash(es).");

                    write("up to date " + plan.UpToDateCount
                        + ", missing " + plan.MissingCount
                        + ", wrong size " + plan.WrongSizeCount
                        + ", changed " + plan.WrongContentCount);

                    // BELT AND BRACES, and the one that stops a bricked launcher.
                    // Reaching FileInstaller with the running image means
                    // File.Delete on it, which is a sharing violation, which is
                    // counted as a file that could not be updated, which means DO
                    // NOT LAUNCH - forever, because the next run does exactly the
                    // same thing. The step above has already replaced the loader
                    // or deliberately declined to; either way this loop never
                    // touches it.
                    //
                    // Filtered out of the counts rather than skipped inside the
                    // loop, so the file count and the byte total describe what
                    // this loop will actually do.
                    List<PlannedFile> downloads = new List<PlannedFile>();
                    long bytesToDownload = 0;

                    foreach (PlannedFile file in plan.Downloads)
                    {
                        if (ReferenceEquals(file.Entry, loaderEntry)) continue;

                        downloads.Add(file);
                        bytesToDownload += file.Entry.Size;
                    }

                    // Otherwise the two lines read as a contradiction - "changed 1"
                    // followed by "up to date" - which is exactly the kind of log
                    // a support conversation gets stuck on.
                    if (loaderEntry != null && downloads.Count != plan.DownloadCount)
                        write("The loader is not counted above; it is updated by its own path and never by this loop.");

                    if (downloads.Count == 0)
                    {
                        outcome.Summary = "Client is up to date (manifest " + manifest.Version + ").";
                        write(outcome.Summary);
                        status?.Invoke("Client is up to date. Preparing to launch...");
                        ReportPendingPluginReload(clientRoot, outcome, runningImagePath, write);
                        return outcome;
                    }

                    int total = downloads.Count;
                    touchedTheInstall = true;
                    List<string> failures;
                    try
                    {
                        failures = DownloadContent(server, clientRoot, downloads, bytesToDownload,
                            outcome, write, progress, status, verified);
                    }
                    finally
                    {
                        // Also on failure: what did install was verified, and the
                        // retry the player is told to run should not re-hash it.
                        verified.Save();
                    }

                    if (failures.Count > 0)
                    {
                        outcome.CanLaunch = false;
                        outcome.Summary = failures.Count + " of " + total + " file(s) could not be updated.";
                        outcome.Message =
                            failures.Count + " file(s) could not be updated, so the client is out of step with the server."
                            + Environment.NewLine + Environment.NewLine
                            + First(failures, 5)
                            + Environment.NewLine
                            + "Your install was left as it was for those files. Starting the loader again is"
                            + Environment.NewLine
                            + "safe and will retry only what is still wrong.";

                        write(outcome.Summary);
                        status?.Invoke(outcome.Summary + " Please try again.");
                        return outcome;
                    }

                    outcome.Summary = "Client updated to " + manifest.Version + " (" + total + " file(s)).";
                    write(outcome.Summary);

                    ReportPendingPluginReload(clientRoot, outcome, runningImagePath, write);

                    status?.Invoke(outcome.PluginReloadRequired
                        ? "Updates installed. Restarting the launcher to reload plugins..."
                        : !outcome.CanLaunch
                            ? "Updates installed. Close the launcher and start it again."
                            : "Updated " + total + " file(s). Preparing to launch...");
                    return outcome;
                }
            }
            catch (Exception ex)
            {
                // An unexpected failure, which is a different question from the
                // handled ones above: we do not know what state the install is
                // in. If nothing had been written yet, nothing is known to be
                // wrong and the player should get to play. If files had already
                // been replaced, the install is half-patched and starting the
                // client would produce exactly the confusing, cosmetic, unreported
                // breakage this feature exists to prevent.
                outcome.CanLaunch = !touchedTheInstall;
                outcome.Summary = "Unexpected error while patching (" + ex.GetType().Name + "): " + ex.Message;
                write(outcome.Summary + Environment.NewLine + ex);
                status?.Invoke(outcome.CanLaunch ? "Update check failed. Continuing to launch..." : "Update stopped. Please try again.");

                if (!outcome.CanLaunch)
                {
                    outcome.Message =
                        "The update stopped part-way through and the client may be out of step with the server."
                        + Environment.NewLine + Environment.NewLine
                        + ex.Message
                        + Environment.NewLine + Environment.NewLine
                        + "Starting the loader again is safe and will retry only what is still wrong.";
                }

                return outcome;
            }
        }

        private static List<string> DownloadContent(PatchServer server, string clientRoot, List<PlannedFile> downloads,
            long bytesToDownload, PatchOutcome outcome, Action<string> write,
            Action<int, int> progress, Action<string> status, VerifiedPatchFiles verified)
        {
            int total = downloads.Count;
            int workers = Math.Min(DownloadWorkers, total);
            int done = 0;
            long activeBytes = 0;
            long installedBytes = 0;
            var failures = new List<string>();
            var gate = new object();
            var batchClock = Stopwatch.StartNew();
            var reporting = Stopwatch.StartNew();
            var totals = new DownloadMetrics();
            write("Updating " + total + " file(s), " + Megabytes(bytesToDownload) + " with " + workers + " download worker(s)...");
            status?.Invoke("Downloading " + total + " file(s), " + Megabytes(bytesToDownload) + "...");

            void ReportStatus(string activity)
            {
                if (status == null || (done != total && reporting.ElapsedMilliseconds < 100)) return;

                status(activity + " (" + done + " of " + total + " processed, "
                    + Megabytes(installedBytes + activeBytes) + " / " + Megabytes(bytesToDownload) + ")");
                reporting.Restart();
            }

            Parallel.ForEach(downloads, new ParallelOptions { MaxDegreeOfParallelism = workers, TaskScheduler = TaskScheduler.Default }, file =>
            {
                var entry = file.Entry;
                var metrics = new DownloadMetrics();
                long fileBytes = 0;
                Action<long> fileProgress = status == null ? (Action<long>)null : received =>
                {
                    lock (gate)
                    {
                        // An interrupted attempt can restart at zero. Count each
                        // file's byte positions once until the final outcome.
                        long currentBytes = Math.Max(fileBytes, received);
                        activeBytes += currentBytes - fileBytes;
                        fileBytes = currentBytes;
                        ReportStatus("Downloading: " + entry.Path);
                    }
                };
                Action<string> fileStatus = status == null ? (Action<string>)null : activity =>
                {
                    lock (gate) ReportStatus(activity);
                };

                Exception failure = null;
                try
                {
                    server.Download(entry, clientRoot, fileProgress, fileStatus, metrics);
                    verified?.RememberInstalled(entry, ClientPaths.Resolve(clientRoot, entry.Path));
                }
                catch (Exception ex) when (ex is IOException || ex is HttpRequestException
                    || ex is UnauthorizedAccessException || ex is InvalidDataException)
                {
                    failure = ex;
                }

                lock (gate)
                {
                    activeBytes -= fileBytes;
                    if (failure == null)
                    {
                        installedBytes += entry.Size;
                        outcome.ChangedAnything = true;
                        if (IsPluginAssembly(entry.Path))
                        {
                            // If another file fails, this process still has the old
                            // plugin loaded on a subsequent Play.
                            PendingPluginReloads.GetOrAdd(clientRoot,
                                _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(entry.Path);
                        }
                        write("  " + Describe(file.Reason) + " " + entry.Path);
                    }
                    else
                    {
                        failures.Add(entry.Path);
                        write("  FAILED " + entry.Path + ": " + failure.Message);
                    }

                    totals.Attempts += metrics.Attempts;
                    totals.Http11Responses += metrics.Http11Responses;
                    totals.Http2Responses += metrics.Http2Responses;
                    totals.Headers += metrics.Headers;
                    totals.TransferAndVerify += metrics.TransferAndVerify;
                    totals.Install += metrics.Install;
                    totals.RetryWait += metrics.RetryWait;
                    done++;
                    progress?.Invoke(done, total);
                    ReportStatus(failure == null ? "Installed: " + entry.Path : "Could not update: " + entry.Path);
                }
            });

            failures.Sort(StringComparer.Ordinal);
            write($"Patch downloads: {total - failures.Count}/{total} installed, {installedBytes} decoded bytes installed in {batchClock.Elapsed.TotalSeconds:F2}s; "
                + $"{totals.Attempts} request attempts ({totals.Http11Responses} HTTP/1.1, {totals.Http2Responses} HTTP/2 successful headers).");
            write($"Combined worker time: {totals.Headers.TotalSeconds:F2}s headers, {totals.TransferAndVerify.TotalSeconds:F2}s transfer/verification, "
                + $"{totals.Install.TotalSeconds:F2}s install, {totals.RetryWait.TotalSeconds:F2}s retry waits.");
            return failures;
        }

        private static void ReportPendingPluginReload(string clientRoot, PatchOutcome outcome, string runningImagePath, Action<string> write)
        {
            if (PendingPluginReloads.TryGetValue(clientRoot, out HashSet<string> plugins))
            {
                var paths = new List<string>(plugins);
                paths.Sort(StringComparer.OrdinalIgnoreCase);
                RequirePluginReload(outcome, paths, runningImagePath, write);
            }
        }

        /// <summary>
        /// Set on a loader restarted to reload its plugins, and what bounds that
        /// restart to one hop. Separate from <see cref="SelfUpdate.GuardVariable"/>
        /// so a release changing both the loader and a plugin restarts once for
        /// each, rather than having the second restart mistaken for a loop.
        /// </summary>
        public const string PluginReloadGuardVariable = "CONQUERLOADER_PLUGINSRELOADED";

        /// <summary>
        /// Whether <paramref name="manifestPath"/> is an assembly the loader loads
        /// as a plugin: any .dll under Plugins\, at any depth, matching what
        /// PluginLoader.LoadPlugins scans.
        /// </summary>
        public static bool IsPluginAssembly(string manifestPath)
        {
            if (string.IsNullOrEmpty(manifestPath)) return false;

            string path = manifestPath.Replace('\\', '/').TrimStart('/');
            string prefix = Constants.PluginsFolderName + "/";

            return (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(Constants.RuntimePluginsFolderName + "/", StringComparison.OrdinalIgnoreCase))
                && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Turns "plugins were replaced" into the instruction the caller acts on.
        ///
        /// NEVER "LAUNCH ANYWAY". The plugins in memory were loaded when the
        /// window opened, from the files this run has just replaced; a client
        /// started now gets hooks that do not match the data beside it. So the
        /// answer is a restart, and where a restart is not possible - no known
        /// image to start, or this process IS the restart and plugins changed
        /// again - it is a refusal that tells the player to start it themselves.
        /// </summary>
        private static void RequirePluginReload(PatchOutcome outcome, List<string> pluginsWritten, string runningImagePath, Action<string> write)
        {
            write("Plugin(s) updated: " + string.Join(", ", pluginsWritten.ToArray())
                + ". The loaded copies are stale; the loader has to restart before the game can start.");

            if (PluginReloadGuardIsSet())
            {
                // Already restarted once for this and the plugins changed AGAIN.
                // Restarting a second time is how a bad publish becomes a loop.
                outcome.CanLaunch = false;
                outcome.Summary = "Plugins changed again after the loader restarted to reload them; not restarting twice.";
                outcome.Message =
                    "The launcher's plugins were updated, but it could not reload them by itself."
                    + Environment.NewLine + Environment.NewLine
                    + "Close the launcher and start it again.";
                write(outcome.Summary);
                return;
            }

            if (string.IsNullOrEmpty(runningImagePath))
            {
                outcome.CanLaunch = false;
                outcome.Summary = "Plugins were updated and the loader cannot restart itself (running image unknown).";
                outcome.Message =
                    "The launcher's plugins were updated and it needs to restart."
                    + Environment.NewLine + Environment.NewLine
                    + "Close the launcher and start it again.";
                write(outcome.Summary);
                return;
            }

            outcome.PluginReloadRequired = true;
            outcome.RelaunchImagePath = runningImagePath;
            outcome.Summary += " Restarting the loader to reload its plugins.";
        }

        /// <summary>True on a process already restarted once to reload plugins.</summary>
        public static bool PluginReloadGuardIsSet()
        {
            try
            {
                return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PluginReloadGuardVariable));
            }
            catch (Exception)
            {
                // A denied environment block is not a reason to risk a loop.
                return true;
            }
        }

        /// <summary>
        /// The manifest entry that names the executable this process is running
        /// from, or null if the layer carries no loader, if self-update is off,
        /// or if this process is running from outside the client root.
        ///
        /// The last of those is the developer case and it matters: a loader run
        /// from bin\Release against a client tree elsewhere must not rename
        /// itself into that tree. <see cref="SelfUpdate.IsRunningImage"/> gets it
        /// from resolving both sides to absolute paths rather than by any special
        /// case here.
        /// </summary>
        private static ManifestFile FindRunningImage(Manifest manifest, string clientRoot, string runningImagePath)
        {
            if (string.IsNullOrEmpty(runningImagePath)) return null;
            if (manifest == null || manifest.Files == null) return null;

            foreach (ManifestFile entry in manifest.Files)
                if (SelfUpdate.IsRunningImage(clientRoot, entry.Path, runningImagePath))
                    return entry;

            return null;
        }

        private static string Describe(PatchReason reason)
        {
            switch (reason)
            {
                case PatchReason.Missing: return "restored";
                case PatchReason.WrongSize: return "repaired";
                case PatchReason.WrongContent: return "updated ";
                default: return "ok      ";
            }
        }

        private static string First(List<string> paths, int count)
        {
            List<string> lines = new List<string>();
            for (int i = 0; i < paths.Count && i < count; i++)
                lines.Add("    " + paths[i]);

            if (paths.Count > count)
                lines.Add("    ... and " + (paths.Count - count) + " more");

            return string.Join(Environment.NewLine, lines.ToArray());
        }

        private static string Megabytes(long bytes)
        {
            if (bytes < 1024 * 1024)
                return bytes < 1024 ? bytes + " B" : bytes / 1024 + " KB";

            return (bytes / 1024.0 / 1024.0).ToString("F1") + " MB";
        }
    }
}
