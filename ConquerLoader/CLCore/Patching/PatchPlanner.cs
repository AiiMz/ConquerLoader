using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace CLCore.Patching
{
    public enum PatchReason
    {
        UpToDate,
        Missing,
        WrongSize,
        WrongContent,
    }

    public sealed class PlannedFile
    {
        public ManifestFile Entry;
        public PatchReason Reason;

        public bool NeedsDownload
        {
            get { return Reason != PatchReason.UpToDate; }
        }
    }

    public sealed class PatchPlan
    {
        public List<PlannedFile> Files = new List<PlannedFile>();

        public int UpToDateCount;
        public int MissingCount;
        public int WrongSizeCount;
        public int WrongContentCount;

        public long BytesToDownload;
        internal int HashChecks;
        internal long HashedBytes;
        internal int ReusedHashes;

        public bool IsUpToDate
        {
            get { return MissingCount == 0 && WrongSizeCount == 0 && WrongContentCount == 0; }
        }

        public int DownloadCount
        {
            get { return MissingCount + WrongSizeCount + WrongContentCount; }
        }

        public IEnumerable<PlannedFile> Downloads
        {
            get
            {
                foreach (PlannedFile f in Files)
                    if (f.NeedsDownload)
                        yield return f;
            }
        }
    }

    /// <summary>
    /// Decides what has to be downloaded.
    ///
    /// HASHES, NOT VERSIONS. A version stamp records what SHOULD be true. A file
    /// half-written by a crashed download, or hand-edited by a curious player, is
    /// exactly the case where the stamp is right and the file is wrong - and it
    /// is a case that will happen. A verified file can reuse its hash only when
    /// its disk identity and change metadata match.
    ///
    /// SIZE FIRST, THEN HASH. Size is a stat rather than a read, so the common
    /// damage - a truncated download - is caught without hashing a 7.6 MB file,
    /// and a full hash verifies matching-size files without a reusable result.
    ///
    /// WRONG CONTENT AND MISSING ARE THE SAME ACTION AND DIFFERENT NEWS. Both
    /// download the file; only one of them means something on this machine
    /// changed a file the server owns. They are counted separately so the
    /// summary can say which happened, because "3 files repaired" and "3 files
    /// updated" send a player to very different conclusions.
    /// </summary>
    public static class PatchPlanner
    {
        public static PatchPlan Create(string clientRoot, Manifest manifest)
        {
            return Create(clientRoot, manifest, null);
        }

        public static PatchPlan Create(string clientRoot, Manifest manifest, Action<int, int, string> checking)
        {
            return Create(clientRoot, manifest, checking, null);
        }

        internal static PatchPlan Create(string clientRoot, Manifest manifest, Action<int, int, string> checking,
            VerifiedPatchFiles verified, PatchPlan plan = null)
        {
            if (clientRoot == null) throw new ArgumentNullException(nameof(clientRoot));
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));

            if (plan == null) plan = new PatchPlan();

            List<ManifestFile> entries = manifest.Files;
            var fullPaths = new string[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                // Throws on anything unsafe. Validate() has already run over the
                // whole document, so reaching this is a bug rather than input.
                fullPaths[i] = ClientPaths.Resolve(clientRoot, entries[i].Path);
            }

            // THE COMMON LAUNCH IS ALL CACHE HITS, so it should cost only metadata.
            // Opening 20k files to read their data, one at a time, cost ~3 s even
            // with nothing hashed: a data-access open is what an antivirus
            // filter scans. An attribute-only open is not, and on 8 threads the
            // same 20k stamps take ~0.2 s. Anything this pass cannot vouch for
            // goes through CheckFile below exactly as before.
            bool[] reused = new bool[entries.Count];
            if (verified != null && verified.CanReuse && entries.Count > 0)
            {
                Parallel.For(0, entries.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
                    i => reused[i] = verified.TryReuse(fullPaths[i], entries[i]));
            }

            for (int i = 0; i < entries.Count; i++)
            {
                ManifestFile entry = entries[i];

                PatchReason reason;
                if (reused[i])
                {
                    plan.ReusedHashes++;
                    reason = PatchReason.UpToDate;
                }
                else
                {
                    // Reported only for files that are actually read, so a
                    // launch where nothing changed does not count to 20,000.
                    checking?.Invoke(plan.Files.Count + 1, manifest.FileCount, entry.Path);
                    reason = CheckFile(fullPaths[i], entry, verified, plan);
                }

                plan.Files.Add(new PlannedFile { Entry = entry, Reason = reason });

                switch (reason)
                {
                    case PatchReason.UpToDate: plan.UpToDateCount++; break;
                    case PatchReason.Missing: plan.MissingCount++; break;
                    case PatchReason.WrongSize: plan.WrongSizeCount++; break;
                    case PatchReason.WrongContent: plan.WrongContentCount++; break;
                }

                if (reason != PatchReason.UpToDate)
                    plan.BytesToDownload += entry.Size;
            }

            return plan;
        }

        internal static PatchReason CheckFile(string fullPath, ManifestFile entry, VerifiedPatchFiles verified, PatchPlan plan = null)
        {
            var file = new FileInfo(fullPath);
            if (!file.Exists) return PatchReason.Missing;
            if (file.Length != entry.Size) return PatchReason.WrongSize;

            using (FileStream stream = file.OpenRead())
            {
                // Use the open file for both the cache key and the hash. An
                // earlier metadata lookup could have seen a different file.
                if (stream.Length != entry.Size) return PatchReason.WrongSize;
                FileStamp stamp = verified?.Capture(stream.SafeFileHandle);
                if (stamp != null && verified.Reuse(entry, stamp))
                {
                    if (plan != null) plan.ReusedHashes++;
                    return PatchReason.UpToDate;
                }

                string digest = ToHex(SHA256.HashData(stream));
                if (plan != null)
                {
                    plan.HashChecks++;
                    plan.HashedBytes += entry.Size;
                }
                if (!string.Equals(digest, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    return PatchReason.WrongContent;

                verified?.Remember(entry, stamp);
                return PatchReason.UpToDate;
            }
        }

        /// <summary>
        /// NOTHING HERE DELETES ANYTHING, and the omission is deliberate. The
        /// client root holds tens of thousands of files this manifest says
        /// nothing about - Conquer.exe, the .wdf archives, the player's own
        /// screenshots and their config.json. A patcher that removed what it did
        /// not recognise would eat all of it.
        ///
        /// The cost is that a file dropped from the patch layer stays on disk
        /// forever. That is the right trade at this size: a stale file is inert,
        /// and the alternative failure deletes a player's install.
        /// </summary>
        public static string HashFile(string fullPath)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(fullPath))
                return ToHex(sha.ComputeHash(stream));
        }

        /// <summary>
        /// Lowercase hex. Hand-rolled because Convert.ToHexString is .NET 5+ and
        /// this assembly targets .NET Framework; BitConverter.ToString would
        /// produce "AB-CD-EF" and need two more string allocations to undo.
        /// </summary>
        public static string ToHex(byte[] bytes)
        {
            StringBuilder text = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
                text.Append(b.ToString("x2"));

            return text.ToString();
        }
    }
}
