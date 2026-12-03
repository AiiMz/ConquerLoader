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
