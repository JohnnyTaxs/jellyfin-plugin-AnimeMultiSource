using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.AnimeMultiSource.Configuration;
using Xunit;

namespace Jellyfin.Plugin.AnimeMultiSource.Tests
{
    public sealed class PluginFilesTests : IDisposable
    {
        private const string Dll = "Plugin.dll";
        private static readonly Guid Own = Guid.NewGuid();
        private readonly string _root = Directory.CreateTempSubdirectory("ams-tests").FullName;

        public void Dispose() => Directory.Delete(_root, recursive: true);

        [Fact]
        public void OnlyOlderVersionsOfThisPluginAreStale()
        {
            var own = Folder("Anime Multi Source_1.3.0.0", Own, "1.3.0.0");
            var older = Folder("Anime Multi Source_1.2.0.0", Own, "1.2.0.0");
            var olderWithoutMeta = Folder("AnimeMultiSource_1.1.0.0", null, null);
            Folder("Anime Multi Source_1.4.0.0", Own, "1.4.0.0");
            Folder("Copy", Own, "1.3.0.0");
            Folder("Anime Multi Source_1.0.0.0", Guid.NewGuid(), "1.0.0.0");
            Folder("AnimeMultiSource", null, null);
            Folder("Other_1.0.0.0", null, null);
            File.Delete(Path.Combine(Folder("Anime Multi Source_0.9.0.0", Own, "0.9.0.0"), Dll));

            var stale = StalePluginFolders.Find(_root, own, Dll, Own, new Version(1, 3, 0, 0));

            Assert.Equal(new[] { older, olderWithoutMeta }.Order(), stale.Order());
            Assert.Empty(StalePluginFolders.Find(Path.Combine(_root, "missing"), own, Dll, Own, new Version(1, 3)));
        }

        [Fact]
        public void DisablingAFolderChangesOnlyItsStatus()
        {
            var folder = Folder("Old", Own, "1.0.0.0");

            Assert.True(StalePluginFolders.TryDisable(folder));
            Assert.Contains("\"status\": \"Disabled\"", File.ReadAllText(Path.Combine(folder, "meta.json")), StringComparison.Ordinal);
            Assert.Contains("1.0.0.0", File.ReadAllText(Path.Combine(folder, "meta.json")), StringComparison.Ordinal);
            Assert.False(StalePluginFolders.TryDisable(Folder("NoMeta", null, null)));
        }

        [Fact]
        public void SettingsSurviveARoundTrip()
        {
            var path = Path.Combine(_root, "new", "settings.xml");
            var config = new PluginConfiguration { PersonalApiKey = "key & <value>" };

            PluginSettingsStore.Write(config, path);
            var read = PluginSettingsStore.Read(path);

            Assert.True(PluginSettingsStore.AreEqual(config, read));
            Assert.False(PluginSettingsStore.IsDefault(read!));
            Assert.True(PluginSettingsStore.IsDefault(new PluginConfiguration()));
            Assert.Equal(new[] { path }, Directory.GetFiles(Path.GetDirectoryName(path)!));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("<PluginConfiguration><Pers")]
        public void UnreadableSettingsAreNull(string? content)
        {
            var path = Path.Combine(_root, "settings.xml");
            if (content != null)
            {
                File.WriteAllText(path, content);
            }

            Assert.Null(PluginSettingsStore.Read(path));
        }

        private string Folder(string name, Guid? guid, string? version)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
            File.WriteAllText(Path.Combine(folder, Dll), string.Empty);
            if (guid.HasValue)
            {
                File.WriteAllText(Path.Combine(folder, "meta.json"), $$"""{"guid":"{{guid}}","version":"{{version}}","status":"Active"}""");
            }

            return folder;
        }
    }
}
