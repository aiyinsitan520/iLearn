using iLearn.Downloads;
using iLearn.Models;
using iLearn.Notifications;
using iLearn.Platform;
using iLearn.Updates;

namespace iLearn.ViewModels.Pages;

public partial class SettingViewModel : ObservableObject
{
    private readonly AppConfig _appConfig;
    private readonly IPlatformLauncher _launcher;
    private readonly INotificationService _notifications;
    private readonly IUpdateService _updateService;
    private readonly DownloadQueueService _downloadQueue;
    private bool _suppressSave;

    [ObservableProperty]
    private string _appDescription = "学在吉大桌面客户端";

    [ObservableProperty]
    private string _appVersion = GetAppVersion();

    [ObservableProperty]
    private string _lastChecked = "从未检查";

    [ObservableProperty]
    private int _maxConcurrentDownloads;

    [ObservableProperty]
    private int _chunkCount;

    [ObservableProperty]
    private double _speedLimitMBps;

    public DownloadDirectoryViewModel DownloadDirectory { get; }

    public SettingViewModel(
        AppConfig appConfig,
        IPlatformLauncher launcher,
        INotificationService notifications,
        IUpdateService updateService,
        DownloadQueueService downloadQueue,
        DownloadDirectoryViewModel downloadDirectory)
    {
        _appConfig = appConfig;
        _launcher = launcher;
        _notifications = notifications;
        _updateService = updateService;
        _downloadQueue = downloadQueue;
        DownloadDirectory = downloadDirectory;

        RefreshDownloadSettings();
    }

    private void RefreshDownloadSettings()
    {
        _suppressSave = true;
        MaxConcurrentDownloads = _appConfig.MaxConcurrentDownloads;
        ChunkCount = _appConfig.ChunkCount;
        SpeedLimitMBps = _appConfig.SpeedLimitBytesPerSecond / (1024.0 * 1024.0);
        _suppressSave = false;
    }

    partial void OnMaxConcurrentDownloadsChanged(int value)
    {
        if (_suppressSave || value is < 1 or > 10)
            return;

        _appConfig.MaxConcurrentDownloads = value;
        _downloadQueue.UpdateMaxConcurrentDownloads(value);
        SaveDownloadSettings("同时下载数已更新");
    }

    partial void OnChunkCountChanged(int value)
    {
        if (_suppressSave || value is < 1 or > 32)
            return;

        _appConfig.ChunkCount = value;
        SaveDownloadSettings("分块数已更新");
    }

    partial void OnSpeedLimitMBpsChanged(double value)
    {
        if (_suppressSave || value < 0)
            return;

        _appConfig.SpeedLimitBytesPerSecond = (long)(value * 1024 * 1024);
        SaveDownloadSettings("下载限速已更新");
    }

    [RelayCommand]
    private async Task OpenDownloadPath()
    {
        try
        {
            await _launcher.OpenFolderAsync(DownloadDirectory.CurrentPath);
        }
        catch (Exception ex)
        {
            _notifications.Show("打开下载目录失败", ex.Message, AppNotificationKind.Error);
        }
    }

    [RelayCommand]
    private async Task ResetDownloadSettings()
    {
        if (await DownloadDirectory.SetPathAsync(AppConfig.GetDefaultDownloadPath(), resetSettings: true))
        {
            RefreshDownloadSettings();
            _downloadQueue.UpdateMaxConcurrentDownloads(MaxConcurrentDownloads);
        }
    }

    [RelayCommand]
    private async Task CheckForUpdates()
    {
        LastChecked = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        try
        {
            var result = await _updateService.CheckAsync();
            if (!result.IsUpdateAvailable)
            {
                _notifications.Show("已是最新版本", $"当前版本 {AppVersion}", AppNotificationKind.Success);
                return;
            }

            _notifications.Show(
                "发现新版本",
                result.DownloadUrl is null
                    ? $"最新版本 {result.LatestVersion}，但当前平台暂无下载包"
                    : $"最新版本 {result.LatestVersion}，正在打开下载链接",
                AppNotificationKind.Info);

            if (result.DownloadUrl is not null)
                await _launcher.OpenUrlAsync(result.DownloadUrl);
        }
        catch (Exception ex)
        {
            _notifications.Show("检查更新失败", ex.Message, AppNotificationKind.Error);
        }
    }

    private void SaveDownloadSettings(string message)
    {
        try
        {
            _appConfig.Save();
            _notifications.Show("设置已保存", message, AppNotificationKind.Success);
        }
        catch (Exception ex)
        {
            _notifications.Show("设置保存失败", ex.Message, AppNotificationKind.Error);
        }
    }

    private static string GetAppVersion()
    {
        var version = typeof(SettingViewModel).Assembly.GetName().Version;
        return version is null ? "1.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }
}
