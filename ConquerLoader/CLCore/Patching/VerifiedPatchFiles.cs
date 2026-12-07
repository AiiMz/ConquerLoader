using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CLCore.Patching
{
    internal sealed class VerifiedPatchFiles
    {
        private static readonly long MaxAge = TimeSpan.FromDays(7).Ticks;
        internal static TimeSpan CheckpointInterval = TimeSpan.FromSeconds(10);

        private readonly string _path;
        private readonly long _now;
        private readonly object _gate = new object();
        private readonly System.Diagnostics.Stopwatch _sinceCheckpoint = System.Diagnostics.Stopwatch.StartNew();
        private bool _newVerification;
        private bool _uncheckpointed;
        private readonly Dictionary<string, Verification> _previous;
        private readonly Dictionary<string, Verification> _current =
            new Dictionary<string, Verification>(StringComparer.Ordinal);

        public VerifiedPatchFiles(string path, DateTime utcNow, bool force)
        {
            _path = path;
            _now = utcNow.Ticks;
            _previous = force ? null : PatchLocalState.Read<Dictionary<string, Verification>>(path);
        }

        public FileStamp Capture(SafeFileHandle handle)
        {
            return _path == null ? null : FileStamp.TryRead(handle);
        }

        public bool Reuse(ManifestFile entry, FileStamp stamp)
        {
            lock (_gate) return ReuseLocked(entry, stamp);
        }

        private bool ReuseLocked(ManifestFile entry, FileStamp stamp)
        {
            Verification previous;
            if (stamp == null ||
                (!_current.TryGetValue(entry.Path, out previous) &&
                    (_previous == null || !_previous.TryGetValue(entry.Path, out previous))) ||
                previous == null || previous.Stamp == null ||
                previous.VerifiedUtcTicks <= 0 || previous.VerifiedUtcTicks > _now ||
                _now - previous.VerifiedUtcTicks >= MaxAge ||
                previous.Size != entry.Size ||
                !string.Equals(previous.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase) ||
                !stamp.Matches(previous.Stamp))
                return false;

            // Keep the original verification date so regular play cannot extend it.
            _current[entry.Path] = previous;
            return true;
        }

        public void Remember(ManifestFile entry, FileStamp stamp)
        {
            if (stamp == null) return;
            lock (_gate)
            {
                _newVerification = true;
                _uncheckpointed = true;
                _current[entry.Path] = new Verification
                {
                    Sha256 = entry.Sha256,
                    Size = entry.Size,
                    Stamp = stamp,
                    VerifiedUtcTicks = _now,
                };

                if (_sinceCheckpoint.Elapsed >= CheckpointInterval)
                    CheckpointLocked();
            }
        }

        /// <summary>
        /// Records a file the patcher has just installed. Its bytes were hashed
        /// against the manifest while they were written, so without this the
        /// next launch reads every freshly downloaded file a second time - after
        /// a large patch, hundreds of megabytes for nothing.
        ///
        /// The stamp is read after the move into place, because the move itself
        /// changes the NTFS change time.
        /// </summary>
        public void RememberInstalled(ManifestFile entry, string fullPath)
        {
            if (_path == null) return;

            try
            {
                using (FileStream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1))
                {
                    if (stream.Length != entry.Size) return;
                    Remember(entry, FileStamp.TryRead(stream.SafeFileHandle));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Not remembering only costs the next launch a hash.
            }
        }

        /// <summary>
        /// Writes what has been verified so far without dropping the previous
        /// run's entries that this run has not reached yet. A full check of the
        /// client is minutes on a slow disk; a player who closes the launcher
        /// partway through used to lose all of it and start again from zero on
        /// the next launch, which on that disk meant every launch was the slow one.
        /// </summary>
        public void Checkpoint()
        {
            lock (_gate) CheckpointLocked();
        }

        private void CheckpointLocked()
        {
            _sinceCheckpoint.Restart();
            if (!_uncheckpointed) return;
            _uncheckpointed = false;

            var merged = _previous == null
                ? new Dictionary<string, Verification>(StringComparer.Ordinal)
                : new Dictionary<string, Verification>(_previous, StringComparer.Ordinal);
            foreach (KeyValuePair<string, Verification> pair in _current)
                merged[pair.Key] = pair.Value;

            PatchLocalState.Write(_path, merged);
        }

        public void Save()
        {
            lock (_gate)
            {
                if (!_newVerification && _previous != null && _current.Count == _previous.Count) return;

                _uncheckpointed = false;
                _sinceCheckpoint.Restart();
                if (_current.Count > 0)
                    PatchLocalState.Write(_path, _current);
                else
                    PatchLocalState.Delete(_path);
            }
        }

        private sealed class Verification
        {
            public string Sha256 { get; set; }
            public long Size { get; set; }
            public FileStamp Stamp { get; set; }
            public long VerifiedUtcTicks { get; set; }
        }
    }

    internal sealed class FileStamp
    {
        public ulong VolumeSerial { get; set; }
        public ulong FileIdLow { get; set; }
        public ulong FileIdHigh { get; set; }
        public long Created { get; set; }
        public long LastWrite { get; set; }
        public long Changed { get; set; }

        public bool Matches(FileStamp other)
        {
            return VolumeSerial == other.VolumeSerial && FileIdLow == other.FileIdLow &&
                FileIdHigh == other.FileIdHigh && Created == other.Created &&
                LastWrite == other.LastWrite && Changed == other.Changed;
        }

        public static FileStamp TryRead(SafeFileHandle handle)
        {
            // Query the opened file's actual volume. A drive letter can contain
            // mounted volumes or junctions, and the SMB API lacks this query.
            var filesystem = new StringBuilder(16);
            if (!GetVolumeInformationByHandle(handle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, filesystem, filesystem.Capacity) ||
                !string.Equals(filesystem.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase) ||
                !GetBasicInfo(handle, 0, out BasicInfo basic, Marshal.SizeOf<BasicInfo>()) ||
                !GetFileId(handle, 18, out FileId fileId, Marshal.SizeOf<FileId>()) ||
                basic.CreationTime <= 0 || basic.LastWriteTime <= 0 || basic.ChangeTime <= 0 ||
                (fileId.Low == 0 && fileId.High == 0))
                return null;

            return new FileStamp
            {
                VolumeSerial = fileId.VolumeSerialNumber,
                FileIdLow = fileId.Low,
                FileIdHigh = fileId.High,
                Created = basic.CreationTime,
                LastWrite = basic.LastWriteTime,
                Changed = basic.ChangeTime,
            };
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public long ChangeTime;
            public uint FileAttributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileId
        {
            public ulong VolumeSerialNumber;
            public ulong Low;
            public ulong High;
        }

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationByHandle(SafeFileHandle file, IntPtr volumeName,
            int volumeNameSize, IntPtr serial, IntPtr maximumComponentLength, IntPtr flags,
            StringBuilder fileSystemName, int fileSystemNameSize);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetBasicInfo(SafeFileHandle file, int informationClass, out BasicInfo info, int size);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileId(SafeFileHandle file, int informationClass, out FileId info, int size);
    }
}
