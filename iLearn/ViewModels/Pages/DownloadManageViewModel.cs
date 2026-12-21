using iLearn.Downloads;
using iLearn.Models;
using iLearn.Notifications;
using iLearn.Platform;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace iLearn.ViewModels.Pages;

public partial class DownloadManageViewModel : ObservableObject
{
    private readonly DownloadQueueService _downloadQueue;
    private readonly INotificationService _notifications;
    private readonly IPlatformLauncher _launcher;
    private readonly AppConfig _appConfig;
    private int _lastFailedDownloadsCount;

    public DownloadManageViewModel(
        DownloadQueueService downloadQueue,
        INotificationService notifications,
        IPlatformLauncher launcher,
        AppConfig appConfig)
    {
        _downloadQueue = downloadQueue;
        _notifications = notifications;
        _launcher = launcher;
        _appConfig = appConfig;
        Downloads = _downloadQueue.Tasks;

        if (Downloads is INotifyCollectionChanged collectionChanged)
            collectionChanged.CollectionChanged += (_, _) => RaiseSummaryChanged();
    }

    public ReadOnlyObservableCollection<DownloadTaskSnapshot> Downloads { get; }

    public int ActiveDownloadsCount => Downloads.Count(download => download.Status == DownloadTaskStatus.Downloading);

    public int CompletedDownloadsCount => Downloads.Count(download => download.Status == DownloadTaskStatus.Completed);

    public int QueuedDownloadsCount => Downloads.Count(download => download.Status is DownloadTaskStatus.Queued or DownloadTaskStatus.Waiting);

    public int FailedDownloadsCount => Downloads.Count(download => download.Status == DownloadTaskStatus.Failed);

    public bool HasDownloads => Downloads.Count > 0;

    public bool HasNoDownloads => !HasDownloads;

    public bool HasDownloadingItems => Downloads.Any(download => download.Status == DownloadTaskStatus.Downloading);

    public bool HasPausedItems => Downloads.Any(download => download.Status == DownloadTaskStatus.Paused);

    public string TotalDownloadSpeed => FormatBytesPerSecond(
        Downloads.Where(download => download.Status == DownloadTaskStatus.Downloading).Sum(download => download.BytesPerSecond));

    [RelayCommand]
    private Task CancelAllDownload() =>
        RunCommandAsync("取消下载失败", () => _downloadQueue.CancelAllAsync());

    [RelayCommand]
    private void ClearCompleted()
    {
        _downloadQueue.ClearCompleted();
        _notifications.Show("已清理", "已移除完成的下载记录", AppNotificationKind.Success);
    }

    [RelayCommand]
    private Task RetryFailed() =>
        RunCommandAsync("重试失败", async () =>
        {
            await _downloadQueue.RetryFailedAsync();
            _notifications.Show("正在重试", "失败任务已重新加入队列", AppNotificationKind.Info);
        });

    [RelayCommand]
    private Task PauseDownload(DownloadTaskSnapshot item) =>
        RunCommandAsync("暂停下载失败", async () =>
        {
            await _downloadQueue.PauseAsync(item.Id);
            _notifications.Show("下载已暂停", item.FileName, AppNotificationKind.Info);
        });

    [RelayCommand]
    private Task RetryDownload(DownloadTaskSnapshot item) =>
        RunCommandAsync("重试失败", async () =>
        {
            await _downloadQueue.RetryAsync(item.Id);
            _notifications.Show("重试开始", item.FileName, AppNotificationKind.Info);
        });

    [RelayCommand]
    private Task CancelDownload(DownloadTaskSnapshot item) =>
        RunCommandAsync("取消下载失败", async () =>
        {
            await _downloadQueue.CancelAsync(item.Id);
            _notifications.Show("下载已取消", item.FileName, AppNotificationKind.Warning);
        });

    [RelayCommand]
    private Task OpenDownloadFile(DownloadTaskSnapshot item) =>
        RunCommandAsync("打开文件失败", () => _launcher.OpenFileAsync(item.OutputPath));

    [RelayCommand]
    private Task OpenDownloadsFolder() =>
        RunCommandAsync("打开下载目录失败", () => _launcher.OpenFolderAsync(_appConfig.DownloadPath));

    private async Task RunCommandAsync(string errorTitle, Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (FileNotFoundException)
        {
            _notifications.Show(errorTitle, "文件已被移动或删除，请检查下载目录。", AppNotificationKind.Warning);
        }
        catch (Exception ex)
        {
            _notifications.Show(errorTitle, ex.Message, AppNotificationKind.Error);
        }
    }

    private void RaiseSummaryChanged()
    {
        var failedCount = FailedDownloadsCount;
        if (failedCount > _lastFailedDownloadsCount)
            _notifications.Show("下载失败", "有任务下载失败，可在下载管理中重试", AppNotificationKind.Error);
        _lastFailedDownloadsCount = failedCount;

        OnPropertyChanged(nameof(ActiveDownloadsCount));
        OnPropertyChanged(nameof(CompletedDownloadsCount));
        OnPropertyChanged(nameof(QueuedDownloadsCount));
        OnPropertyChanged(nameof(FailedDownloadsCount));
        OnPropertyChanged(nameof(HasDownloads));
        OnPropertyChanged(nameof(HasNoDownloads));
        OnPropertyChanged(nameof(HasDownloadingItems));
        OnPropertyChanged(nameof(HasPausedItems));
        OnPropertyChanged(nameof(TotalDownloadSpeed));
    }

    private static string FormatBytesPerSecond(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024 * 1024)
            return $"{bytesPerSecond / 1024 / 1024:0.##} MB/s";
        if (bytesPerSecond >= 1024)
            return $"{bytesPerSecond / 1024:0.##} KB/s";
        return $"{bytesPerSecond:0} B/s";
    }
}
