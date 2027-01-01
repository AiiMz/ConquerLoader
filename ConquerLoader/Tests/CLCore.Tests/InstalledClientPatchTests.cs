using System;
using System.Diagnostics;
using System.IO;
using CLCore.Models;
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
        [InlineData("Eternal Abyss Patch v1001", "v1001\nEternalAbyss")]
        [InlineData("Eternal Abyss Patch v1.0.0", null)]
        [InlineData("Current Client Version:%d", null)]
        [InlineData(null, null)]
        public void OnlyInstalledNumberedReleasesAreReportedAtLogin(string label, string expected)
        {
            if (label != null)
                File.WriteAllText(Path.Combine(_root, "ini", "Cn_Res.ini"), "STR_CUR_VERSION=" + label + "\r\n");

            var server = CreateServer("EternalAbyss", "https://example.test/client/");
            var client = new ProcessStartInfo();
            client.Environment[InstalledClientPatch.LoginPatchEnvironment] = "v9999\nInherited";
            InstalledClientPatch.ConfigureLogin(client, _root, server, new[] { server });

            client.Environment.TryGetValue(InstalledClientPatch.LoginPatchEnvironment, out string actual);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void LoginVersionIsPassedToEachClientForItsSelectedPatchChannel()
        {
            const string liveChannel = "https://example.test/client/";
            ServerConfiguration live = CreateServer("EternalAbyss", liveChannel);
            ServerConfiguration local = CreateServer("Local", "https://example.test/local/");
            ServerConfiguration mirror = CreateServer("Mirror", liveChannel);
            ServerConfiguration unpatched = CreateServer("Unpatched", null);
            ServerConfiguration otherClient = CreateServer("EarlierClient", liveChannel, 6299);
            var servers = new[] { live, local, mirror, unpatched, otherClient };
            string resource = Path.Combine(_root, "ini", "Cn_Res.ini");

            var firstClient = new ProcessStartInfo();
            File.WriteAllText(resource, "STR_CUR_VERSION=Eternal Abyss Patch v1001\n");
            InstalledClientPatch.ConfigureLogin(firstClient, _root, live, servers);
            var secondClient = new ProcessStartInfo();
            File.WriteAllText(resource, "STR_CUR_VERSION=Eternal Abyss Patch v1021\n");
            InstalledClientPatch.ConfigureLogin(secondClient, _root, local, servers);

            Assert.Equal("v1001\nEternalAbyss\nMirror", firstClient.Environment[InstalledClientPatch.LoginPatchEnvironment]);
            Assert.Equal("v1021\nLocal", secondClient.Environment[InstalledClientPatch.LoginPatchEnvironment]);
            Assert.Equal("EternalAbyss", live.ServerName);
            Assert.Equal("Local", local.ServerName);

            InstalledClientPatch.ConfigureLogin(secondClient, _root, unpatched, servers);
            Assert.False(secondClient.Environment.ContainsKey(InstalledClientPatch.LoginPatchEnvironment));
            InstalledClientPatch.ConfigureLogin(secondClient, _root, otherClient, servers);
            Assert.False(secondClient.Environment.ContainsKey(InstalledClientPatch.LoginPatchEnvironment));
        }

        private static ServerConfiguration CreateServer(string name, string patchManifestUrl, uint serverVersion = 6300)
        {
            return new ServerConfiguration
            {
                ServerName = name,
                ServerVersion = serverVersion,
                PatchManifestUrl = patchManifestUrl
            };
        }
    }
}
