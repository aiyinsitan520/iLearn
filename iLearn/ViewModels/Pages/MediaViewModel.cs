using Avalonia.Platform;
using iLearn.Models;
using iLearn.Navigation;
using iLearn.Notifications;
using iLearn.Platform;
using iLearn.Services;
using iLearn.ViewModels;

namespace iLearn.ViewModels.Pages;

public sealed partial class MediaViewModel : AppViewModelBase
{
    private readonly ILearnApiService _ilearnApiService;
    private readonly INotificationService _notifications;
    private readonly IPlatformLauncher _launcher;
    private readonly NavigationService _navigation;

    public VideoDownloadListViewModel CourseVideos { get; }

    public MediaViewModel(
        ILearnApiService ilearnApiService,
        NavigationService navigationService,
        INotificationService notifications,
        IPlatformLauncher launcher,
        VideoDownloadListViewModel courseVideos)
    {
        _ilearnApiService = ilearnApiService;
        _notifications = notifications;
        _launcher = launcher;
        _navigation = navigationService;
        CourseVideos = courseVideos;
    }

    [RelayCommand]
    private void OpenDownloads()
    {
        if (CourseVideos.HasVideos)
            _navigation.NavigateTo(AppRoute.DownloadSelection);
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (CourseVideos.CurrentCourse is { } course && !CourseVideos.IsLoadingVideos)
            await CourseVideos.LoadCourseAsync(course);
    }

    [RelayCommand]
    private async Task OpenMediaAsync(LiveAndRecordInfo? media)
    {
        if (media is null || string.IsNullOrWhiteSpace(media.ResourceId))
        {
            _notifications.Show("无法播放", "该资源没有视频可供播放", AppNotificationKind.Warning);
            return;
        }

        BeginBusy("正在获取视频地址和字幕...");
        _notifications.Show("正在加载视频", "正在获取视频地址和字幕", AppNotificationKind.Info);

        try
        {
            var videoInfo = await _ilearnApiService.GetVideoInfoAsync(media.ResourceId);
            var content = await ReadPlayerTemplateAsync();
            content = content
                .Replace("_LEFTVIDEO_", videoInfo.VideoList.ElementAtOrDefault(0)?.VideoPath ?? string.Empty)
                .Replace("_RIGHTVIDEO_", videoInfo.VideoList.ElementAtOrDefault(1)?.VideoPath ?? string.Empty)
                .Replace("_SUBTITLE_", videoInfo.PhaseUrl ?? string.Empty)
                .Replace("_SUBTITLE_DATA_", string.Empty);

            var tempFile = Path.Combine(Path.GetTempPath(), $"video_preview_{Guid.NewGuid():N}.html");
            await File.WriteAllTextAsync(tempFile, content);
            await _launcher.OpenFileAsync(tempFile);
            _notifications.Show("播放器已打开", media.LiveRecordName, AppNotificationKind.Success);
        }
        catch (Exception ex)
        {
            _notifications.Show("播放失败", ex.Message, AppNotificationKind.Error);
            StatusText = "播放失败";
        }
        finally
        {
            EndBusy();
        }
    }

    private static async Task<string> ReadPlayerTemplateAsync()
    {
        await using var stream = AssetLoader.Open(new Uri("avares://iLearn/Assets/VideoPlayer.html"));
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}
