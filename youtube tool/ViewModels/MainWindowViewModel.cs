using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using youtube_tool.Models;
using youtube_tool.Services;

namespace youtube_tool.ViewModels
{
    public partial class MainWindowViewModel : ObservableObject, IDisposable
    {
        private readonly YouTubeService _youtubeService = new();
        private readonly object _progressLock = new();
        private CancellationTokenSource? _cts;
        private double _lastReportedProgress = -1;
        private long _lastProgressPostTicks;
        private int _disposed;

        private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        [ObservableProperty]
        private string _videoUrl = string.Empty;

        [ObservableProperty]
        private string _statusMessage = "유튜브 동영상 주소를 입력하고 [분석하기] 버튼을 누르세요.";

        [ObservableProperty]
        private double _progressValue = 0;

        [ObservableProperty]
        private bool _isDownloading = false;

        [ObservableProperty]
        private bool _isInfoLoaded = false;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CaptionStatusText))]
        [NotifyPropertyChangedFor(nameof(BatchTargetSummary))]
        private VideoInfoModel? _videoInfo;

        [ObservableProperty]
        private string _videoTitle = string.Empty;

        [ObservableProperty]
        private Bitmap? _thumbnailImage;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(BatchTargetSummary))]
        private AudioFormatOption _selectedAudioFormat = AudioFormatOption.All[0];

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(BatchTargetSummary))]
        [NotifyPropertyChangedFor(nameof(ShowCaptionLanguageSelector))]
        [NotifyPropertyChangedFor(nameof(CaptionStatusText))]
        private bool _downloadLyricsLrc = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasManualCaptions))]
        [NotifyPropertyChangedFor(nameof(ShowCaptionLanguageSelector))]
        [NotifyPropertyChangedFor(nameof(CaptionStatusText))]
        [NotifyPropertyChangedFor(nameof(BatchTargetSummary))]
        private IReadOnlyList<CaptionTrackOption> _availableManualCaptions = Array.Empty<CaptionTrackOption>();

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CaptionStatusText))]
        private CaptionTrackOption? _selectedManualCaption;

        public IReadOnlyList<AudioFormatOption> AudioFormats => AudioFormatOption.All;

        public bool HasManualCaptions => AvailableManualCaptions.Count > 0;

        public bool ShowCaptionLanguageSelector => DownloadLyricsLrc && AvailableManualCaptions.Count > 1;

        public string CaptionStatusText
        {
            get
            {
                if (!DownloadLyricsLrc)
                    return "📝 가사(.lrc) 저장 꺼짐";
                if (VideoInfo?.IsPlaylist == true)
                    return "📝 재생목록: 곡별 수동 자막이 있으면 .lrc 저장 (자동 자막 제외)";
                if (AvailableManualCaptions.Count == 0)
                    return "📝 수동 자막 없음 (자동 생성 자막 제외 → .lrc 생략)";
                return AvailableManualCaptions.Count == 1
                    ? $"📝 수동 자막 감지: {SelectedManualCaption?.DisplayName} (.lrc 저장)"
                    : $"📝 수동 자막 {AvailableManualCaptions.Count}개 감지 (.lrc 저장 대상 선택 가능)";
            }
        }

        public string BatchTargetSummary
        {
            get
            {
                bool includeLrc = DownloadLyricsLrc && (VideoInfo?.IsPlaylist == true || HasManualCaptions);
                string lrcSegment = includeLrc ? " + [수동 자막 LRC]" : string.Empty;
                return $"✨ 일괄 저장 대상: [MP4 고화질 동영상] + [{SelectedAudioFormat.ShortLabel} 음원] + [원본 썸네일] + [상세 메타데이터 TXT]{lrcSegment}";
            }
        }

        [ObservableProperty]
        private string _saveFolderPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "YouTube_Downloads");

        public MainWindowViewModel()
        {
            if (!Directory.Exists(SaveFolderPath))
            {
                try
                {
                    Directory.CreateDirectory(SaveFolderPath);
                }
                catch
                {
                }
            }
        }

        partial void OnThumbnailImageChanging(Bitmap? oldValue, Bitmap? newValue)
        {
            if (!ReferenceEquals(oldValue, newValue))
                oldValue?.Dispose();
        }

        // 링크를 바꾸면 이전 링크의 제목·썸네일이 남지 않도록 분석 결과를 비움
        partial void OnVideoUrlChanged(string value)
        {
            VideoTitle = string.Empty;
            IsInfoLoaded = false;
            VideoInfo = null;
            ThumbnailImage = null;
            AvailableManualCaptions = Array.Empty<CaptionTrackOption>();
            SelectedManualCaption = null;
        }

        [RelayCommand]
        private async Task FetchInfoAsync()
        {
            if (IsDownloading)
                return;

            if (string.IsNullOrWhiteSpace(VideoUrl))
            {
                ReportStatus("⚠️ 유튜브 URL을 입력해 주세요.");
                return;
            }

            using var cts = BeginOperation();
            try
            {
                IsDownloading = true;
                IsInfoLoaded = false;
                ReportStatus("🔍 동영상 정보를 분석하는 중...");

                var url = VideoUrl.Trim();
                var info = await _youtubeService.GetVideoInfoAsync(url, cts.Token);
                if (IsDisposed || cts.IsCancellationRequested)
                    return;

                VideoInfo = info;
                VideoTitle = info.Title;
                AvailableManualCaptions = info.ManualCaptions;
                SelectedManualCaption = info.ManualCaptions.Count > 0 ? info.ManualCaptions[0] : null;

                // 썸네일 비동기 로드 및 캐시 (이미 인코딩된 JPEG를 바이트 캐시에 저장해 다운로드 시 재사용)
                if (!string.IsNullOrEmpty(info.ThumbnailUrl))
                {
                    var jpegBytes = await _youtubeService.GetThumbnailJpegAsync(info.Id, info.ThumbnailUrl, cts.Token);
                    if (IsDisposed || cts.IsCancellationRequested)
                        return;

                    if (jpegBytes != null)
                    {
                        var bmp = await Task.Run(() =>
                        {
                            using var ms = new MemoryStream(jpegBytes, writable: false);
                            return new Bitmap(ms);
                        }, cts.Token);
                        if (IsDisposed || cts.IsCancellationRequested)
                        {
                            bmp.Dispose();
                            return;
                        }
                        ThumbnailImage = bmp;
                    }
                }
                else
                {
                    ThumbnailImage = null;
                }

                IsInfoLoaded = true;
                ReportStatus(info.IsPlaylist
                    ? "💡 재생목록 분석 완료! 제목 칸의 이름으로 폴더를 만들어 곡마다 저장합니다."
                    : "💡 동영상 분석 완료! 아래 [일괄 다운로드 시작] 버튼을 누르세요.");
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                ReportStatus("⏹ 작업이 취소되었습니다.");
                if (!IsDisposed)
                    IsInfoLoaded = false;
            }
            catch (Exception ex)
            {
                ReportStatus($"❌ 동영상 분석 실패: {ErrorText.Of(ex)}");
                if (!IsDisposed)
                    IsInfoLoaded = false;
            }
            finally
            {
                EndOperation(cts);
                if (!IsDisposed)
                    IsDownloading = false;
            }
        }

        [RelayCommand]
        private async Task StartBatchDownloadAsync()
        {
            if (IsDownloading)
                return;

            if (string.IsNullOrWhiteSpace(VideoUrl))
            {
                ReportStatus("⚠️ 유튜브 URL을 입력해 주세요.");
                return;
            }

            using var cts = BeginOperation();
            try
            {
                IsDownloading = true;
                _lastReportedProgress = -1;
                _lastProgressPostTicks = 0;
                ReportProgress(0);

                var progress = new UiProgressAdapter(ReportProgress);
                var url = VideoUrl.Trim();

                var audioFormat = SelectedAudioFormat.Format;
                var downloadLrc = DownloadLyricsLrc;
                var preferredCaptionLang = SelectedManualCaption?.LanguageCode;

                if (YouTubeService.IsPlaylistUrl(url))
                {
                    await _youtubeService.BatchDownloadPlaylistAsync(
                        url,
                        SaveFolderPath,
                        progress,
                        ReportStatus,
                        VideoTitle,
                        audioFormat,
                        downloadLrc,
                        cts.Token);
                }
                else
                {
                    await _youtubeService.BatchDownloadAsync(
                        url,
                        SaveFolderPath,
                        progress,
                        ReportStatus,
                        VideoTitle,
                        audioFormat: audioFormat,
                        downloadLyricsLrc: downloadLrc,
                        preferredCaptionLanguageCode: preferredCaptionLang,
                        cancellationToken: cts.Token);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                ReportStatus("⏹ 작업이 취소되었습니다.");
            }
            catch (Exception ex)
            {
                ReportStatus($"❌ 일괄 다운로드 실패: {ErrorText.Of(ex)}");
            }
            finally
            {
                EndOperation(cts);
                if (!IsDisposed)
                    IsDownloading = false;
            }
        }

        [RelayCommand]
        public void Cancel()
        {
            if (SafeCancel(Volatile.Read(ref _cts)))
                ReportStatus("⏹ 작업 취소 중...");
        }

        [RelayCommand]
        private void OpenFolder()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(SaveFolderPath))
                {
                    ReportStatus("⚠️ 저장 폴더 경로를 입력해 주세요.");
                    return;
                }

                var folderPath = Path.GetFullPath(SaveFolderPath.Trim());
                if (!Directory.Exists(folderPath))
                    Directory.CreateDirectory(folderPath);

                if (OperatingSystem.IsWindows())
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        UseShellExecute = false
                    };
                    psi.ArgumentList.Add(folderPath);
                    using var _ = Process.Start(psi);
                }
                else
                {
                    using var _ = Process.Start(new ProcessStartInfo
                    {
                        FileName = folderPath,
                        UseShellExecute = true
                    });
                }

                ReportStatus($"📂 저장 폴더를 열었습니다: {folderPath}");
            }
            catch (Exception ex)
            {
                ReportStatus($"❌ 폴더 열기 실패: {ex.Message}");
            }
        }

        private static bool SafeCancel(CancellationTokenSource? cts)
        {
            if (cts == null)
                return false;

            try
            {
                if (cts.IsCancellationRequested)
                    return false;
                cts.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        private CancellationTokenSource BeginOperation()
        {
            var previous = Interlocked.Exchange(ref _cts, null);
            SafeCancel(previous);

            var next = new CancellationTokenSource();
            Volatile.Write(ref _cts, next);
            if (IsDisposed)
                SafeCancel(Interlocked.Exchange(ref _cts, null));
            return next;
        }

        private void EndOperation(CancellationTokenSource cts)
        {
            Interlocked.CompareExchange(ref _cts, null, cts);
        }

        private void ReportStatus(string message)
        {
            if (IsDisposed)
                return;

            if (Dispatcher.UIThread.CheckAccess())
                StatusMessage = message;
            else
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsDisposed)
                        StatusMessage = message;
                });
        }

        private void ReportProgress(double fraction)
        {
            if (IsDisposed)
                return;

            double percent = Math.Clamp(fraction * 100.0, 0.0, 100.0);
            long now = Environment.TickCount64;
            lock (_progressLock)
            {
                if (percent > 0.0 && _lastReportedProgress > percent)
                    percent = _lastReportedProgress;

                if (percent is > 0.0 and < 100.0 &&
                    (Math.Abs(percent - _lastReportedProgress) < 0.2 || now - _lastProgressPostTicks < 50))
                    return;

                _lastReportedProgress = percent;
                _lastProgressPostTicks = now;
            }

            if (Dispatcher.UIThread.CheckAccess())
                ProgressValue = percent;
            else
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsDisposed)
                        ProgressValue = percent;
                });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            var cts = Interlocked.Exchange(ref _cts, null);
            SafeCancel(cts);

            ThumbnailImage = null;
            _youtubeService.Dispose();
        }

        private sealed class UiProgressAdapter(Action<double> handler) : IProgress<double>
        {
            public void Report(double value) => handler(value);
        }
    }
}
