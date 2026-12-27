using System;
using System.IO;
using CLCore.Patching;
using Xunit;

namespace CLCore.Tests.Patching
{
    public class InstalledClientPatchTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "clpatch-label-" + Guid.NewGuid().ToString("N"));

        public InstalledClientPatchTests() { Directory.CreateDirectory(Path.Combine(_root, "ini")); }
        public void Dispose() { Directory.Delete(_root, recursive: true); }

        [Theory]
        [InlineData("Eternal Abyss Patch v1001", "EA-v1001-EternalAbyss")]
        [InlineData("Eternal Abyss Patch v1.0.0", "EternalAbyss")]
        [InlineData("Current Client Version:%d", "EternalAbyss")]
        [InlineData(null, "EternalAbyss")]
        public void OnlyInstalledNumberedReleasesAreReportedAtLogin(string label, string expected)
        {
            if (label != null)
                File.WriteAllText(Path.Combine(_root, "ini", "Cn_Res.ini"), "STR_CUR_VERSION=" + label + "\r\n");

            Assert.Equal(expected, InstalledClientPatch.LoginServerName("EternalAbyss", InstalledClientPatch.ReadLabel(_root)));
        }

        [Fact]
        public void ThePatchNumberFitsInTheSixteenByteLoginField()
        {
            string loginName = InstalledClientPatch.LoginServerName("EternalAbyss", "Eternal Abyss Patch v1001");
            Assert.StartsWith("EA-v1001-", loginName.Substring(0, 16));
        }

    }
}
