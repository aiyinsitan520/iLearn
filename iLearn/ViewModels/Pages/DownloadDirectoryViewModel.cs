using Avalonia.Controls;
using Avalonia.Platform.Storage;
using iLearn.Models;
using iLearn.Notifications;

namespace iLearn.ViewModels.Pages;

public sealed partial class DownloadDirectoryViewModel : ObservableObject
{
    private readonly AppConfig _config;
    private readonly INotificationService _notifications;

    public DownloadDirectoryViewModel(AppConfig config, INotificationService notifications)
    {
        _config = config;
        _notifications = notifications;
        _pathInput = config.DownloadPath;
    }

    public string CurrentPath => _config.DownloadPath;

    [ObservableProperty]
    private string _pathInput;

    [ObservableProperty]
    private bool _isBusy;

    [RelayCommand]
    private async Task ApplyAsync() => await SetPathAsync(PathInput);

    [RelayCommand]
    private async Task ChooseAsync(Control owner)
    {
        try
        {
            var storage = TopLevel.GetTopLevel(owner)?.StorageProvider;
            if (storage?.CanPickFolder != true)
                throw new InvalidOperationException("请在设置中手动输入下载目录并点击应用。");

            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                AllowMultiple = false,
                Title = "选择下载目录"
            });
            using var folder = folders.FirstOrDefault();
            if (folder is null)
                return;

            var path = folder.TryGetLocalPath() ?? throw new InvalidOperationException("请选择本地文件夹。");
            await SetPathAsync(path);
        }
        catch (Exception ex)
        {
            _notifications.Show("选择下载目录失败", ex.Message, AppNotificationKind.Error);
        }
    }

    public async Task<bool> SetPathAsync(string path, bool resetSettings = false)
    {
        if (IsBusy)
            return false;

        IsBusy = true;
        try
        {
            var fullPath = await CheckWritableAsync(path);
            if (fullPath is null)
                return false;

            _config.SaveDownloadPath(fullPath, resetSettings);
            OnPropertyChanged(nameof(CurrentPath));
            _notifications.Show(resetSettings ? "下载设置已恢复" : "下载目录已更新",
                "新目录仅用于之后添加的下载，已有文件不会移动。", AppNotificationKind.Success);
            return true;
        }
        catch (Exception ex)
        {
            _notifications.Show("保存下载设置失败", ex.Message, AppNotificationKind.Error);
            return false;
        }
        finally
        {
            PathInput = CurrentPath;
            IsBusy = false;
        }
    }

    public async Task<string?> CheckWritableAsync(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path.Trim()))
                throw new ArgumentException("请输入完整的文件夹路径，或点击“选择文件夹”。");

            var fullPath = Path.GetFullPath(path.Trim());
            await Task.Run(() =>
            {
                Directory.CreateDirectory(fullPath);
                var probe = Path.Combine(fullPath, $".ilearn-{Guid.NewGuid():N}.tmp");
                using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
                file.WriteByte(0);
            });
            return fullPath;
        }
        catch (Exception ex)
        {
            _notifications.Show("下载目录不可用", ex.Message, AppNotificationKind.Error);
            return null;
        }
    }
}
