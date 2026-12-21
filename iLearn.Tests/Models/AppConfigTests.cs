using iLearn.Models;
using Xunit;

namespace iLearn.Tests.Models;

public sealed class AppConfigTests
{
    [Fact]
    public void Startup_PreservesUnavailableDownloadDirectory()
    {
        var root = Directory.CreateTempSubdirectory("ilearn-disconnected-");
        try
        {
            var path = Path.Combine(root.FullName, "config.json");
            var blocked = Path.Combine(root.FullName, "not-a-folder");
            File.WriteAllText(blocked, string.Empty);
            var selected = Path.Combine(blocked, "videos");
            new AppConfig(path) { DownloadPath = selected }.Save();

            var config = new AppConfig(path);
            config.Save();
            Assert.Equal(selected, new AppConfig(path).DownloadPath);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void CorruptConfigFile_FallsBackToDefaultsAndBacksUpOriginal()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ilearn-config-tests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "config.json");
        Directory.CreateDirectory(directory);
        File.WriteAllText(path, "{ this is not valid json");

        try
        {
            var config = new AppConfig(path);

            Assert.False(string.IsNullOrWhiteSpace(config.DownloadPath));
            Assert.Equal(3, config.MaxConcurrentDownloads);
            Assert.Equal(8, config.ChunkCount);
            Assert.NotEmpty(Directory.GetFiles(directory, "config.json.corrupt-*.json"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Save_UsesAtomicReplacementAndCanBeReadBack()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ilearn-config-tests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "config.json");

        try
        {
            var config = new AppConfig(path)
            {
                MaxConcurrentDownloads = 6,
                DownloadPath = Path.Combine(directory, "videos")
            };
            config.Save();

            var reloaded = new AppConfig(path);
            Assert.Equal(6, reloaded.MaxConcurrentDownloads);
            Assert.Equal(Path.Combine(directory, "videos"), reloaded.DownloadPath);
            Assert.Empty(Directory.GetFiles(directory, "config.json.*.tmp"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
