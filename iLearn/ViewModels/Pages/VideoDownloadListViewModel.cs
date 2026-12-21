using iLearn.Downloads;
using iLearn.Models;
using iLearn.Notifications;
using iLearn.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;

namespace iLearn.ViewModels.Pages;

public partial class VideoDownloadListViewModel : ObservableObject
{
    private readonly DownloadQueueService _downloadQueue;
    private readonly ILearnApiService _iLearnApiService;
    private readonly INotificationService _notifications;
    private bool _isUpdatingAllSelected;
    private int _loadVersion;

    public DownloadDirectoryViewModel DownloadDirectory { get; }

    [ObservableProperty]
    private ObservableCollection<LiveAndRecordInfo> _videos = [];

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _isAllHdmiSelected;

    [ObservableProperty]
    private bool _isAllTeacherSelected;

    [ObservableProperty]
    private int _selectedDownloadCount;

    [ObservableProperty]
    private bool _isPreparingDownloads;

    [ObservableProperty]
    private bool _isLoadingVideos;

    [ObservableProperty]
    private string _videoStatusText = "请先在“我的课程”中选择课程";

    [ObservableProperty]
    private ClassInfo? _currentCourse;

    public VideoDownloadListViewModel(
        DownloadQueueService downloadQueue,
        ILearnApiService iLearnApiService,
        INotificationService notifications,
        DownloadDirectoryViewModel downloadDirectory,
        List<LiveAndRecordInfo>? initialVideos = null)
    {
        _downloadQueue = downloadQueue;
        _iLearnApiService = iLearnApiService;
        _notifications = notifications;
        DownloadDirectory = downloadDirectory;

        ReplaceVideos(initialVideos ?? []);
    }

    public string SelectedDownloadText => SelectedDownloadCount == 0
        ? "未选择"
        : $"已选择 {SelectedDownloadCount} 个文件";

    public string DownloadButtonText => IsPreparingDownloads ? "正在准备..." : "加入下载队列";

    public string DownloadHeaderText => Videos.Count == 0
        ? VideoStatusText
        : string.IsNullOrWhiteSpace(CurrentCourse?.CourseName)
            ? $"{VideoStatusText} · {SelectedDownloadText}"
            : $"{CurrentCourse.CourseName} · {VideoStatusText} · {SelectedDownloadText}";

    public bool HasVideos => Videos.Count > 0;

    public bool IsVideoListEmpty => Videos.Count == 0 && !IsLoadingVideos;

    public ObservableCollection<LiveAndRecordInfo> FilteredVideos =>
        string.IsNullOrWhiteSpace(SearchText)
            ? Videos
            : new ObservableCollection<LiveAndRecordInfo>(
                Videos.Where(video =>
                    Contains(video.LiveRecordName, SearchText) ||
                    Contains(video.TeacherName, SearchText)));

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(FilteredVideos));
        RefreshAllSelections();
    }

    partial void OnIsPreparingDownloadsChanged(bool value)
    {
        OnPropertyChanged(nameof(DownloadButtonText));
    }

    partial void OnIsLoadingVideosChanged(bool value)
    {
        OnPropertyChanged(nameof(DownloadHeaderText));
        OnPropertyChanged(nameof(IsVideoListEmpty));
    }

    partial void OnIsAllHdmiSelectedChanged(bool value)
    {
        SetAllSelections(nameof(LiveAndRecordInfo.IsHdmiSelected), value);
    }

    partial void OnIsAllTeacherSelectedChanged(bool value)
    {
        SetAllSelections(nameof(LiveAndRecordInfo.IsTeacherSelected), value);
    }

    partial void OnSelectedDownloadCountChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedDownloadText));
        OnPropertyChanged(nameof(DownloadHeaderText));
    }

    partial void OnVideoStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(DownloadHeaderText));
    }

    public async Task LoadCourseAsync(ClassInfo course)
    {
        if (CurrentCourse == course && IsLoadingVideos)
            return;

        var loadVersion = ++_loadVersion;
        if (CurrentCourse != course)
            SearchText = string.Empty;

        CurrentCourse = course;
        IsLoadingVideos = true;
        ReplaceVideos([]);
        VideoStatusText = string.IsNullOrWhiteSpace(course.CourseName)
            ? "正在加载课程视频..."
            : $"正在加载“{course.CourseName}”的视频...";

        try
        {
            var videos = await _iLearnApiService.GetLiveAndRecordInfoAsync(course.TermId ?? string.Empty, course.ClassId);
            if (loadVersion != _loadVersion)
                return;

            ReplaceVideos(videos);
            VideoStatusText = videos.Count == 0
                ? "当前课程暂无视频"
                : $"共 {videos.Count} 个视频";
        }
        catch (Exception ex)
        {
            if (loadVersion != _loadVersion)
                return;

            VideoStatusText = "视频加载失败";
            _notifications.Show("课程视频加载失败", ex.Message, AppNotificationKind.Error);
        }
        finally
        {
            if (loadVersion == _loadVersion)
                IsLoadingVideos = false;
        }
    }

    [RelayCommand]
    private async Task DownloadSelected()
    {
        if (IsPreparingDownloads)
            return;

        var selections = Videos
            .Where(video => !string.IsNullOrWhiteSpace(video.ResourceId))
            .SelectMany(video => new[]
            {
                new VideoSelection(video, "HDMI", video.IsHdmiSelected),
                new VideoSelection(video, "教师", video.IsTeacherSelected)
            })
            .Where(selection => selection.Selected)
            .ToList();

        if (selections.Count == 0)
        {
            _notifications.Show("请选择要下载的视频", "没有选中任何视频进行下载", AppNotificationKind.Info);
            return;
        }

        IsPreparingDownloads = true;
        var queued = 0;

        try
        {
            // Capture the destination before the first network request for this entire batch.
            var directory = await DownloadDirectory.CheckWritableAsync(DownloadDirectory.CurrentPath);
            if (directory is null)
                return;

            foreach (var recording in selections.GroupBy(selection => selection.Video.ResourceId))
            {
                VideoInfo info;
                try
                {
                    info = await _iLearnApiService.GetVideoInfoAsync(recording.Key);
                }
                catch (Exception ex)
                {
                    _notifications.Show("获取视频信息失败", ex.Message, AppNotificationKind.Error);
                    continue;
                }

                var queuedBefore = queued;
                foreach (var selection in recording)
                {
                    if (!await DownloadVideoAsync(selection.Video, selection.Perspective, info, directory))
                        continue;

                    queued++;
                    SetSelection(selection.Video, selection.Perspective, false);
                }

                if (queued == queuedBefore)
                    continue;

                try
                {
                    await DownloadSubtitleAsync(info, recording.Key, directory);
                }
                catch (Exception ex)
                {
                    _notifications.Show("字幕未加入队列", ex.Message, AppNotificationKind.Warning);
                }
            }
        }
        finally
        {
            IsPreparingDownloads = false;
        }

        RefreshSelectedDownloadCount();
        var failed = selections.Count - queued;
        _notifications.Show(
            "下载任务已添加",
            $"成功加入队列 {queued} 个，失败 {failed} 个",
            failed == 0 ? AppNotificationKind.Success : AppNotificationKind.Warning);
    }

    private async Task<bool> DownloadVideoAsync(
        LiveAndRecordInfo video, string perspective, VideoInfo videoInfo, string directory)
    {
        try
        {
            var videoSource = perspective == "HDMI"
                ? videoInfo.VideoList.ElementAtOrDefault(1)
                : videoInfo.VideoList.ElementAtOrDefault(0);

            if (string.IsNullOrWhiteSpace(videoSource?.VideoPath))
                return false;

            var fileName = FileNameService.BuildVideoFileName(video.LiveRecordName, perspective);
            await _downloadQueue.EnqueueAsync(new DownloadRequest(
                Id: $"{video.ResourceId}-{perspective}",
                Url: videoSource.VideoPath,
                FileName: fileName,
                OutputDirectory: directory,
                DisplayName: video.LiveRecordName,
                Perspective: perspective));
            return true;
        }
        catch (Exception ex)
        {
            _notifications.Show(
                "下载失败",
                $"无法下载视频 {video.LiveRecordName}: {ex.Message}",
                AppNotificationKind.Error);
            return false;
        }
    }

    private async Task DownloadSubtitleAsync(VideoInfo videoInfo, string fallbackId, string directory)
    {
        if (string.IsNullOrWhiteSpace(videoInfo.PhaseUrl))
            return;

        var fileName = FileNameService.BuildSubtitleFileName(videoInfo.ResourceName);
        var folder = Path.Combine(directory, "Subtitles");

        await _downloadQueue.EnqueueAsync(new DownloadRequest(
            Id: $"{(string.IsNullOrWhiteSpace(videoInfo.LiveRecordId) ? fallbackId : videoInfo.LiveRecordId)}-subtitle",
            Url: videoInfo.PhaseUrl,
            FileName: fileName,
            OutputDirectory: folder,
            DisplayName: $"{videoInfo.ResourceName} 字幕",
            Perspective: "字幕"));
    }

    private void SetAllSelections(string propertyName, bool selected)
    {
        if (_isUpdatingAllSelected)
            return;

        _isUpdatingAllSelected = true;
        try
        {
            foreach (var video in FilteredVideos)
            {
                if (propertyName == nameof(LiveAndRecordInfo.IsHdmiSelected))
                    video.IsHdmiSelected = selected;
                else
                    video.IsTeacherSelected = selected;
            }
        }
        finally
        {
            _isUpdatingAllSelected = false;
        }

        RefreshSelectedDownloadCount();
    }

    private void OnVideoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(LiveAndRecordInfo.IsHdmiSelected) or nameof(LiveAndRecordInfo.IsTeacherSelected)))
            return;

        if (_isUpdatingAllSelected)
            return;

        RefreshAllSelections();
        RefreshSelectedDownloadCount();
    }

    private void RefreshAllSelections()
    {
        _isUpdatingAllSelected = true;
        try
        {
            var visible = FilteredVideos;
            IsAllHdmiSelected = visible.Count > 0 && visible.All(video => video.IsHdmiSelected);
            IsAllTeacherSelected = visible.Count > 0 && visible.All(video => video.IsTeacherSelected);
        }
        finally
        {
            _isUpdatingAllSelected = false;
        }
    }

    private void SetSelection(LiveAndRecordInfo video, string perspective, bool selected)
    {
        if (perspective == "HDMI")
            video.IsHdmiSelected = selected;
        else if (perspective == "教师")
            video.IsTeacherSelected = selected;
    }

    private void RefreshSelectedDownloadCount()
    {
        SelectedDownloadCount = Videos.Count(video => video.IsHdmiSelected) + Videos.Count(video => video.IsTeacherSelected);
    }

    private void ReplaceVideos(IEnumerable<LiveAndRecordInfo> videos)
    {
        foreach (var video in Videos)
            video.PropertyChanged -= OnVideoPropertyChanged;

        Videos = new ObservableCollection<LiveAndRecordInfo>(videos);

        foreach (var video in Videos)
            video.PropertyChanged += OnVideoPropertyChanged;

        RefreshAllSelections();

        if (Videos.Count == 0 && CurrentCourse is null)
            VideoStatusText = "请先在“我的课程”中选择课程";

        RefreshSelectedDownloadCount();
        OnPropertyChanged(nameof(FilteredVideos));
        OnPropertyChanged(nameof(DownloadHeaderText));
        OnPropertyChanged(nameof(HasVideos));
        OnPropertyChanged(nameof(IsVideoListEmpty));
    }

    private static bool Contains(string? value, string searchText)
    {
        return value?.Contains(searchText, StringComparison.OrdinalIgnoreCase) == true;
    }

    private sealed record VideoSelection(LiveAndRecordInfo Video, string Perspective, bool Selected);
}
