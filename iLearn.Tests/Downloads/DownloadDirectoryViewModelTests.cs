using iLearn.Models;
using iLearn.Notifications;
using iLearn.ViewModels.Pages;
using Xunit;

namespace iLearn.Tests.Downloads;

public sealed class DownloadDirectoryViewModelTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ilearn-path-tests-");
    private readonly NotificationService _notifications = new(TimeSpan.Zero);

    [Fact]
    public async Task ManualInput_ChangesConfigOnlyAfterApply_AndLeavesNoProbeFile()
    {
        var configFile = Path.Combine(_root.FullName, "config.json");
        var config = new AppConfig(configFile);
        var original = config.DownloadPath;
        var directory = new DownloadDirectoryViewModel(config, _notifications);
        var target = Path.Combine(_root.FullName, "课程 视频");
        var updates = new List<string>();
        directory.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(directory.CurrentPath))
                updates.Add(directory.CurrentPath);
        };

        directory.PathInput = target;
        Assert.Equal(original, config.DownloadPath);
        Assert.False(Directory.Exists(target));
        await directory.ApplyCommand.ExecuteAsync(null);

        Assert.Equal(target, Assert.Single(updates));
        Assert.Equal(target, new AppConfig(configFile).DownloadPath);
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    [Theory]
    [InlineData("")]
    [InlineData("course/relative")]
    public async Task InvalidPath_LeavesPreviousDirectoryAndReportsError(string input)
    {
        var config = new AppConfig { DownloadPath = _root.FullName };
        var directory = new DownloadDirectoryViewModel(config, _notifications) { PathInput = input };
        await directory.ApplyCommand.ExecuteAsync(null);

        Assert.Equal(_root.FullName, directory.PathInput);
        Assert.Equal(_root.FullName, config.DownloadPath);
        Assert.Equal(AppNotificationKind.Error, Assert.Single(_notifications.Items).Kind);
    }

    [Fact]
    public async Task ExistingFile_CannotReplaceDownloadDirectory()
    {
        var file = Path.Combine(_root.FullName, "file");
        File.WriteAllText(file, "existing data");
        var config = new AppConfig { DownloadPath = _root.FullName };
        var directory = new DownloadDirectoryViewModel(config, _notifications);

        Assert.False(await directory.SetPathAsync(file));
        Assert.Equal(_root.FullName, config.DownloadPath);
        Assert.Equal("existing data", File.ReadAllText(file));
    }

    [Fact]
    public async Task ConfigWriteFailure_RetainsPathAndOtherSettings()
    {
        var blocked = Path.Combine(_root.FullName, "not-a-folder");
        File.WriteAllText(blocked, string.Empty);
        var config = new AppConfig(Path.Combine(blocked, "config.json"))
        {
            DownloadPath = _root.FullName,
            MaxConcurrentDownloads = 6
        };
        var directory = new DownloadDirectoryViewModel(config, _notifications);

        Assert.False(await directory.SetPathAsync(Path.Combine(_root.FullName, "next"), resetSettings: true));
        Assert.Equal(_root.FullName, config.DownloadPath);
        Assert.Equal(6, config.MaxConcurrentDownloads);
        Assert.False(directory.IsBusy);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
