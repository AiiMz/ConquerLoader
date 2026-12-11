using System;
using System.Collections.Generic;
using System.IO;
using CLCore.Patching;
using Xunit;

namespace CLCore.Tests.Patching
{
    public sealed class VerifiedPatchFilesTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "patch-verification-" + Guid.NewGuid().ToString("N"));
        private string Cache => Path.Combine(_root, "cache.json");
        private string Asset => Path.Combine(_root, "asset.dat");
        private static readonly DateTime Now = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);

        public VerifiedPatchFilesTests()
        {
            Directory.CreateDirectory(_root);
        }

        [Fact]
        public void A_verified_hash_is_bound_to_its_file_stamp_size_and_expected_hash()
        {
            var entry = new ManifestFile { Path = "asset.dat", Size = 4, Sha256 = new string('a', 64) };
            var stamp = new FileStamp { VolumeSerial = 3, FileIdLow = 4, Created = 5, LastWrite = 6, Changed = 7 };
            var first = new VerifiedPatchFiles(Cache, Now, force: false);
            Assert.False(first.Reuse(entry, stamp));
            first.Remember(entry, stamp);
            first.Save();

            var next = new VerifiedPatchFiles(Cache, Now.AddDays(1), force: false);
            Assert.True(next.Reuse(entry, stamp));
            stamp.Changed++;
            Assert.False(next.Reuse(entry, stamp));
            stamp.Changed--;
            entry.Size++;
            Assert.False(next.Reuse(entry, stamp));
            entry.Size--;
            entry.Sha256 = new string('b', 64);
            Assert.False(next.Reuse(entry, stamp));
        }

        [Fact]
        public void Reuse_does_not_extend_seven_day_revalidation_or_rewrite_an_unchanged_cache()
        {
            var entry = new ManifestFile { Path = "asset.dat", Size = 4, Sha256 = new string('a', 64) };
            var stamp = new FileStamp { VolumeSerial = 1, FileIdLow = 2, Created = 3, LastWrite = 4, Changed = 5 };
            var first = new VerifiedPatchFiles(Cache, Now, force: false);
            first.Remember(entry, stamp);
            first.Save();
            File.SetLastWriteTimeUtc(Cache, Now);
            DateTime writeTime = File.GetLastWriteTimeUtc(Cache);

            var weekLater = new VerifiedPatchFiles(Cache, Now.AddDays(6), force: false);
            Assert.True(weekLater.Reuse(entry, stamp));
            weekLater.Save();
            Assert.Equal(writeTime, File.GetLastWriteTimeUtc(Cache));
            Assert.False(new VerifiedPatchFiles(Cache, Now.AddDays(7), force: false).Reuse(entry, stamp));
            Assert.False(new VerifiedPatchFiles(Cache, Now.AddDays(-1), force: false).Reuse(entry, stamp));
            Assert.False(new VerifiedPatchFiles(Cache, Now.AddDays(1), force: true).Reuse(entry, stamp));
        }

        [Fact]
        public void An_edited_or_replaced_file_is_rechecked_on_ntfs_even_if_the_write_time_is_restored()
        {
            File.WriteAllText(Asset, "aaaa");
            using (var handle = File.OpenRead(Asset))
                if (FileStamp.TryRead(handle.SafeFileHandle) == null)
                    return; // This test exercises the optional Windows NTFS fast path.

            var entry = new ManifestFile { Path = "asset.dat", Size = 4, Sha256 = PatchPlanner.HashFile(Asset) };
            DateTime beforeEdit = File.GetLastWriteTimeUtc(Asset);
            var first = new VerifiedPatchFiles(Cache, Now, force: false);
            Assert.Equal(PatchReason.UpToDate, PatchPlanner.CheckFile(Asset, entry, first));
            first.Save();

            var repeat = Plan(entry);
            Assert.True(repeat.IsUpToDate);
            Assert.Equal(1, repeat.ReusedHashes);
            Assert.Equal(0, repeat.HashChecks);

            File.WriteAllText(Asset, "bbbb");
            File.SetLastWriteTimeUtc(Asset, beforeEdit);
            Assert.Equal(PatchReason.WrongContent, Assert.Single(Plan(entry).Downloads).Reason);

            string replacement = Path.Combine(_root, "replacement");
            File.WriteAllText(replacement, "cccc");
            File.SetLastWriteTimeUtc(replacement, beforeEdit);
            File.Move(replacement, Asset, overwrite: true);
            Assert.Equal(PatchReason.WrongContent, Assert.Single(Plan(entry).Downloads).Reason);
        }

        [Fact]
        public void The_attribute_only_stamp_is_the_stamp_a_read_handle_records()
        {
            File.WriteAllText(Asset, "aaaa");
            FileStamp recorded;
            using (var handle = File.OpenRead(Asset))
                recorded = FileStamp.TryRead(handle.SafeFileHandle);
            if (recorded == null) return; // NTFS-only fast path.

            FileStamp probed = FileStamp.TryReadPath(Asset, out long size);
            Assert.NotNull(probed);
            Assert.Equal(4, size);
            Assert.True(probed.Matches(recorded));

            Assert.Null(FileStamp.TryReadPath(Path.Combine(_root, "missing.dat"), out _));
            Assert.Null(FileStamp.TryReadPath(_root, out _));

            // A truncated file is never a cache hit, whatever its stamp says.
            var entry = new ManifestFile { Path = "asset.dat", Size = 4, Sha256 = PatchPlanner.HashFile(Asset) };
            var first = new VerifiedPatchFiles(Cache, Now, force: false);
            Assert.Equal(PatchReason.UpToDate, PatchPlanner.CheckFile(Asset, entry, first));
            first.Save();
            Assert.True(new VerifiedPatchFiles(Cache, Now.AddDays(1), force: false).TryReuse(Asset, entry));
            Assert.False(new VerifiedPatchFiles(Cache, Now.AddDays(1), force: false)
                .TryReuse(Asset, new ManifestFile { Path = entry.Path, Size = 5, Sha256 = entry.Sha256 }));
        }

        [Fact]
        public void The_in_memory_copy_never_outlives_a_cache_file_changed_on_disk()
        {
            var entry = new ManifestFile { Path = "asset.dat", Size = 4, Sha256 = new string('a', 64) };
            var stamp = new FileStamp { VolumeSerial = 1, FileIdLow = 2, Created = 3, LastWrite = 4, Changed = 5 };
            var first = new VerifiedPatchFiles(Cache, Now, force: false);
            first.Remember(entry, stamp);
            first.Save();
            Assert.True(new VerifiedPatchFiles(Cache, Now.AddDays(1), force: false).Reuse(entry, stamp));

            File.WriteAllText(Cache, "not JSON");
            Assert.False(new VerifiedPatchFiles(Cache, Now.AddDays(1), force: false).Reuse(entry, stamp));

            var again = new VerifiedPatchFiles(Cache, Now, force: false);
            again.Remember(entry, stamp);
            again.Save();
            File.Delete(Cache);
            Assert.False(new VerifiedPatchFiles(Cache, Now.AddDays(1), force: false).Reuse(entry, stamp));
        }

        [Fact]
        public void A_check_closed_partway_keeps_both_its_progress_and_the_entries_it_had_not_reached()
        {
            var reached = new ManifestFile { Path = "a.dat", Size = 4, Sha256 = new string('a', 64) };
            var notReached = new ManifestFile { Path = "b.dat", Size = 4, Sha256 = new string('b', 64) };
            var fresh = new ManifestFile { Path = "c.dat", Size = 4, Sha256 = new string('c', 64) };
            var stampA = new FileStamp { VolumeSerial = 1, FileIdLow = 1, Created = 1, LastWrite = 1, Changed = 1 };
            var stampB = new FileStamp { VolumeSerial = 1, FileIdLow = 2, Created = 1, LastWrite = 1, Changed = 1 };
            var stampC = new FileStamp { VolumeSerial = 1, FileIdLow = 3, Created = 1, LastWrite = 1, Changed = 1 };

            var earlier = new VerifiedPatchFiles(Cache, Now, force: false);
            earlier.Remember(reached, stampA);
            earlier.Remember(notReached, stampB);
            earlier.Save();

            // The next launch reuses one entry, hashes a new file, checkpoints,
            // and is then closed: no Save().
            var interrupted = new VerifiedPatchFiles(Cache, Now.AddDays(1), force: false);
            Assert.True(interrupted.Reuse(reached, stampA));
            interrupted.Remember(fresh, stampC);
            interrupted.Checkpoint();

            var after = new VerifiedPatchFiles(Cache, Now.AddDays(2), force: false);
            Assert.True(after.Reuse(reached, stampA));
            Assert.True(after.Reuse(notReached, stampB));
            Assert.True(after.Reuse(fresh, stampC));
        }

        [Fact]
        public void A_long_check_checkpoints_on_its_own_without_waiting_for_save()
        {
            TimeSpan interval = VerifiedPatchFiles.CheckpointInterval;
            VerifiedPatchFiles.CheckpointInterval = TimeSpan.Zero;
            try
            {
                var entry = new ManifestFile { Path = "asset.dat", Size = 4, Sha256 = new string('a', 64) };
                var stamp = new FileStamp { VolumeSerial = 1, FileIdLow = 2, Created = 3, LastWrite = 4, Changed = 5 };
                new VerifiedPatchFiles(Cache, Now, force: false).Remember(entry, stamp);

                Assert.True(new VerifiedPatchFiles(Cache, Now.AddDays(1), force: false).Reuse(entry, stamp));
            }
            finally
            {
                VerifiedPatchFiles.CheckpointInterval = interval;
            }
        }

        [Fact]
        public void A_corrupt_or_unavailable_cache_falls_back_to_full_verification()
        {
            File.WriteAllText(Asset, "aaaa");
            var entry = new ManifestFile { Path = "asset.dat", Size = 4, Sha256 = PatchPlanner.HashFile(Asset) };
            File.WriteAllText(Asset, "bbbb");
            File.WriteAllText(Cache, "not JSON");
            Assert.Equal(PatchReason.WrongContent, Assert.Single(Plan(entry).Downloads).Reason);
            Assert.Equal(PatchReason.WrongContent, PatchPlanner.CheckFile(Asset, entry, new VerifiedPatchFiles(null, Now, false)));
        }

        private PatchPlan Plan(ManifestFile entry)
        {
            var manifest = new Manifest { FileCount = 1, Files = new List<ManifestFile> { entry } };
            return PatchPlanner.Create(_root, manifest, null, new VerifiedPatchFiles(Cache, Now.AddDays(1), force: false));
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
