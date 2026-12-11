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
            _previous = force ? null : LoadPrevious(path);
        }

        // The launcher checks on every Play click, and a player logging in a
        // second account clicks it again minutes later. Re-parsing the ~7 MB
        // cache each time cost more than the check itself, so the last copy read
        // or written by this process is kept, keyed by the file's size and write
        // time: if anything else rewrote the file, it is read again.
        private static readonly object MemoryGate = new object();
        private static string _memoryPath;
        private static long _memoryLength = -1;
        private static DateTime _memoryWriteUtc;
        private static Dictionary<string, Verification> _memory;

        private static Dictionary<string, Verification> LoadPrevious(string path)
        {
            if (path == null) return null;
            lock (MemoryGate)
            {
                var file = new FileInfo(path);
                if (_memory != null && file.Exists && string.Equals(_memoryPath, path, StringComparison.OrdinalIgnoreCase) &&
                    file.Length == _memoryLength && file.LastWriteTimeUtc == _memoryWriteUtc)
                    return _memory;

                Dictionary<string, Verification> read = PatchLocalState.Read<Dictionary<string, Verification>>(path);
                Remember(path, read);
                return read;
            }
        }

        private static void Remember(string path, Dictionary<string, Verification> content)
        {
            // Called right after content was read from or written to path.
            lock (MemoryGate)
            {
                var file = new FileInfo(path);
                if (content == null || !file.Exists)
                {
                    _memory = null;
                    _memoryPath = null;
                    return;
                }

                _memory = content;
                _memoryPath = path;
                _memoryLength = file.Length;
                _memoryWriteUtc = file.LastWriteTimeUtc;
            }
        }

        private void WriteState(Dictionary<string, Verification> content)
        {
            PatchLocalState.Write(_path, content);
            // A deep copy: _current keeps changing after a save while files
            // install, and the memory must hold exactly what the disk holds.
            var copy = new Dictionary<string, Verification>(content.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, Verification> pair in content)
                copy[pair.Key] = pair.Value?.Clone();
            Remember(_path, copy);
        }

        public FileStamp Capture(SafeFileHandle handle)
        {
            return _path == null ? null : FileStamp.TryRead(handle);
        }

        public bool CanReuse
        {
            get { return _path != null && _previous != null; }
        }

        /// <summary>
        /// Cache hit without touching the file's data: the stamp and size come
        /// from an attribute-only handle. Thread-safe. False sends the caller
        /// to the full check, which opens for read and re-stamps that handle.
        /// </summary>
        public bool TryReuse(string fullPath, ManifestFile entry)
        {
            if (_path == null) return false;
            FileStamp stamp = FileStamp.TryReadPath(fullPath, out long size);
            return stamp != null && size == entry.Size && Reuse(entry, stamp);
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

            WriteState(merged);
        }

        public void Save()
        {
            lock (_gate)
            {
                if (!_newVerification && _previous != null && _current.Count == _previous.Count) return;

                _uncheckpointed = false;
                _sinceCheckpoint.Restart();
                if (_current.Count > 0)
                    WriteState(_current);
                else
                {
                    PatchLocalState.Delete(_path);
                    Remember(_path, null);
                }
            }
        }

        private sealed class Verification
        {
            public string Sha256 { get; set; }
            public long Size { get; set; }
            public FileStamp Stamp { get; set; }
            public long VerifiedUtcTicks { get; set; }

            public Verification Clone()
            {
                var copy = (Verification)MemberwiseClone();
                copy.Stamp = Stamp?.Clone();
                return copy;
            }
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

        public FileStamp Clone()
        {
            return (FileStamp)MemberwiseClone();
        }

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

        /// <summary>
        /// The same stamp from a FILE_READ_ATTRIBUTES handle. Requesting no data
        /// access is the point: antivirus filters scan on a data open, and that
        /// scan was most of the cost of a launch where nothing had changed.
        /// </summary>
        public static FileStamp TryReadPath(string fullPath, out long size)
        {
            size = -1;
            using (SafeFileHandle handle = CreateFile(fullPath, FileReadAttributes,
                FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid ||
                    !GetStandardInfo(handle, 1, out StandardInfo standard, Marshal.SizeOf<StandardInfo>()) ||
                    standard.Directory != 0 || standard.DeletePending != 0)
                    return null;

                size = standard.EndOfFile;
                return TryRead(handle);
            }
        }

        private const uint FileReadAttributes = 0x80;
        private const uint FileShareRead = 1, FileShareWrite = 2, FileShareDelete = 4;
        private const uint OpenExisting = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct StandardInfo
        {
            public long AllocationSize;
            public long EndOfFile;
            public uint NumberOfLinks;
            public byte DeletePending;
            public byte Directory;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetStandardInfo(SafeFileHandle file, int informationClass, out StandardInfo info, int size);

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
