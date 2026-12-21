using iLearn.Downloads;
using iLearn.Models;
using iLearn.Notifications;
using iLearn.Platform;
using iLearn.ViewModels.Pages;
using Xunit;

namespace iLearn.Tests.Downloads;

public sealed class DownloadManageViewModelTests
{
    private readonly NotificationService _notifications = new(TimeSpan.Zero);
    private readonly DownloadManageViewModel _viewModel;

    public DownloadManageViewModelTests()
    {
        var queue = new DownloadQueueService(new UnusedEngine());
        _viewModel = new DownloadManageViewModel(queue, _notifications, new FailingLauncher(), new AppConfig());
    }

    [Fact]
    public async Task OpenDownloadsFolder_LauncherThrows_ShowsError()
    {
        await _viewModel.OpenDownloadsFolderCommand.ExecuteAsync(null);

        var error = Assert.Single(_notifications.Items);
        Assert.Equal("打开下载目录失败", error.Title);
        Assert.Equal(AppNotificationKind.Error, error.Kind);
    }

    [Fact]
    public async Task OpenDownloadFile_MissingFile_ShowsWarning()
    {
        var request = new DownloadRequest("id", "https://example.test", "video.mp4", Path.GetTempPath(), "test", "HDMI");
        var missing = DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Completed);

        await _viewModel.OpenDownloadFileCommand.ExecuteAsync(missing);

        Assert.Equal(AppNotificationKind.Warning, Assert.Single(_notifications.Items).Kind);
    }

    private sealed class FailingLauncher : IPlatformLauncher
    {
        public Task OpenFileAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromException(new FileNotFoundException());

        public Task OpenFolderAsync(string path, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Could not launch folder.");

        public Task OpenUrlAsync(string url, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedEngine : IDownloadEngine
    {
        public Task DownloadAsync(DownloadRequest request, string outputPath,
            IProgress<DownloadTaskSnapshot> progress, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
