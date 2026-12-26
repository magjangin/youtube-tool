using System;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;
using youtube_tool.Models;

namespace youtube_tool.Services
{
    public sealed partial class YouTubeService
    {
        /// <summary>
        /// 재생목록의 모든 곡을 재생목록 이름의 하위 폴더에 4종 세트로 저장합니다.
        /// 한 곡이 실패해도 멈추지 않고 다음 곡으로 넘어가며, 실패한 곡은 폴더의 목록 파일에 남깁니다.
        /// </summary>
        public async Task BatchDownloadPlaylistAsync(
            string url,
            string outputFolder,
            IProgress<double> progress,
            Action<string> statusCallback,
            string? customTitle = null,
            AudioOutputFormat audioFormat = AudioOutputFormat.Mp3,
            bool downloadLyricsLrc = true,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Playlist playlist;
            IReadOnlyList<PlaylistVideo> tracks;

            var parsedPlaylistId = PlaylistId.TryParse(url);
            bool cacheHit = false;
            playlist = null!;
            tracks = Array.Empty<PlaylistVideo>();

            if (parsedPlaylistId is not null)
            {
                lock (_cacheLock)
                {
                    if (_cachedPlaylist is { } cached && string.Equals(cached.PlaylistId, parsedPlaylistId.Value, StringComparison.Ordinal))
                    {
                        playlist = cached.Playlist;
                        tracks = cached.Tracks;
                        cacheHit = true;
                    }
                }
            }

            if (!cacheHit)
            {
                statusCallback("재생목록 정보를 조회하는 중...");
                var playlistTask = _youtube.Playlists.GetAsync(url, cancellationToken).AsTask();
                var tracksTask = CollectPlaylistVideosAsync(url, cancellationToken);
                await Task.WhenAll(playlistTask, tracksTask).ConfigureAwait(false);
                playlist = playlistTask.Result;
                tracks = tracksTask.Result;
            }

            if (tracks.Count == 0)
            {
                statusCallback("⚠️ 재생목록에서 받을 수 있는 곡을 찾지 못했습니다.");
                return;
            }

            await EnsureFFmpegAsync(statusCallback, cancellationToken).ConfigureAwait(false);

            var folderTitle = !string.IsNullOrWhiteSpace(customTitle) ? customTitle.Trim() : playlist.Title;
            var playlistFolder = Path.Combine(outputFolder, SanitizeFileName(folderTitle));
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failedTracks = new List<PlaylistVideo>();

            for (int i = 0; i < tracks.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int index = i;
                string prefix = $"[{i + 1}/{tracks.Count}] ";
                var trackProgress = new CallbackProgress<double>(p => progress.Report((index + p) / tracks.Count));

                bool saved = false;
                try
                {
                    saved = await BatchDownloadAsync(
                        tracks[i].Url,
                        playlistFolder,
                        trackProgress,
                        msg => statusCallback(prefix + msg),
                        usedNames: usedNames,
                        audioFormat: audioFormat,
                        downloadLyricsLrc: downloadLyricsLrc,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    statusCallback($"{prefix}❌ 건너뜀: {ErrorText.Of(ex)}");
                }

                if (!saved)
                    failedTracks.Add(tracks[i]);
            }

            progress.Report(1.0);

            if (failedTracks.Count == 0)
            {
                statusCallback($"✅ 재생목록 {tracks.Count}곡 일괄 다운로드 완료!");
                return;
            }

            try
            {
                Directory.CreateDirectory(playlistFolder);
                var lines = failedTracks.Select(t => $"{t.Title}\t{t.Url}");
                await File.WriteAllLinesAsync(Path.Combine(playlistFolder, "실패한 곡.txt"), lines, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 목록 파일을 못 써도 아래 상태 메시지로 실패 수는 알림
            }

            statusCallback($"⚠️ 완료: {tracks.Count - failedTracks.Count}곡 저장, {failedTracks.Count}곡 실패 ('실패한 곡.txt' 참고)");
        }

        /// <param name="usedNames">재생목록처럼 한 폴더에 여러 곡을 저장할 때 같은 제목의 덮어쓰기를 막기 위한 사용 중인 파일명 집합</param>
        /// <returns>오디오와 동영상을 모두 저장했으면 true</returns>
        public async Task<bool> BatchDownloadAsync(
            string url,
            string outputFolder,
            IProgress<double> progress,
            Action<string> statusCallback,
            string? customTitle = null,
            ISet<string>? usedNames = null,
            AudioOutputFormat audioFormat = AudioOutputFormat.Mp3,
            bool downloadLyricsLrc = true,
            string? preferredCaptionLanguageCode = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 0. FFmpeg 준비
            await EnsureFFmpegAsync(statusCallback, cancellationToken).ConfigureAwait(false);

            var videoId = VideoId.Parse(url);
            VideoInfoModel? cachedInfo = null;
            lock (_cacheLock)
            {
                if (_cachedVideo != null && string.Equals(_cachedVideo.Id, videoId.Value, StringComparison.Ordinal))
                    cachedInfo = _cachedVideo;
            }

            statusCallback(cachedInfo != null
                ? "스트림 목록을 조회하는 중..."
                : "영상 정보와 스트림 목록을 동시에 조회하는 중...");

            VideoInfoModel videoInfo;
            StreamManifest streamManifest;
            if (cachedInfo != null)
            {
                videoInfo = cachedInfo;
                streamManifest = await _youtube.Videos.Streams.GetManifestAsync(videoId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var infoTask = FetchAndCacheVideoInfoAsync(videoId, IsShortsUrl(url), cancellationToken);
                var manifestTask = _youtube.Videos.Streams.GetManifestAsync(videoId, cancellationToken).AsTask();
                await Task.WhenAll(infoTask, manifestTask).ConfigureAwait(false);
                videoInfo = infoTask.Result;
                streamManifest = manifestTask.Result;
            }

            progress.Report(0.05);

            var titleToUse = !string.IsNullOrWhiteSpace(customTitle) ? customTitle.Trim() : videoInfo.Title;
            var safeTitle = SanitizeFileName(titleToUse);
            if (usedNames != null)
                safeTitle = ReserveUniqueName(safeTitle, usedNames);

            if (!Directory.Exists(outputFolder))
            {
                try
                {
                    Directory.CreateDirectory(outputFolder);
                }
                catch (Exception ex)
                {
                    statusCallback($"❌ 저장 폴더 생성 실패 ({outputFolder}): {ex.Message}");
                    return false;
                }
            }

            var formatOption = AudioFormatOption.FromFormat(audioFormat);
            string basePath = Path.Combine(outputFolder, safeTitle);
            string videoPath = $"{basePath}.mp4";
            string audioPath = $"{basePath}.{formatOption.Extension}";
            string thumbPath = $"{basePath}_thumbnail.jpg";
            string infoPath = $"{basePath}_info.txt";
            string lrcPath = $"{basePath}.lrc";

            // 단일 StreamManifest에서 최적 오디오/비디오 스트림 선택
            var audioOnlyStream = streamManifest.GetAudioOnlyStreams()
                .OrderByDescending(s => s.Bitrate)
                .ThenByDescending(s => s.Container == Container.Mp4)
                .FirstOrDefault();

            var videoOnlyStream = SelectBestVideoStream(streamManifest.GetVideoOnlyStreams());

            MuxedStreamInfo? muxedFallback = null;
            if (audioOnlyStream == null || videoOnlyStream == null)
            {
                muxedFallback = SelectBestVideoStream(streamManifest.GetMuxedStreams());
            }

            IStreamInfo? effectiveAudioStream = (IStreamInfo?)audioOnlyStream ?? muxedFallback;
            IStreamInfo? effectiveVideoStream = (IStreamInfo?)videoOnlyStream ?? muxedFallback;
            bool sharedMuxedSource = ReferenceEquals(effectiveAudioStream, effectiveVideoStream) && effectiveAudioStream != null;

            string tempToken = Guid.NewGuid().ToString("N");
            string? audioTempPath = effectiveAudioStream != null ? $"{basePath}.audio.{tempToken}.{effectiveAudioStream.Container.Name}.tmp" : null;
            string? videoTempPath = effectiveVideoStream != null
                ? (sharedMuxedSource ? audioTempPath : $"{basePath}.video.{tempToken}.{effectiveVideoStream.Container.Name}.tmp")
                : null;

            string? firstError = null;
            bool audioCompleted = false;
            bool mp4Completed = false;
            bool lrcCompleted = false;

            try
            {
                statusCallback("1/4·2/4: 썸네일·메타데이터 저장 및 오디오·비디오 스트림 병렬 다운로드 중...");

                var thumbTask = SaveThumbnailAsync(videoInfo, thumbPath, statusCallback, cancellationToken);
                var infoTask = SaveMetadataAsync(videoInfo, titleToUse, infoPath, statusCallback, cancellationToken);
                Task<bool> lrcTask = downloadLyricsLrc
                    ? SaveLyricsLrcAsync(videoId, videoInfo, titleToUse, lrcPath, preferredCaptionLanguageCode, statusCallback, cancellationToken)
                    : Task.FromResult(false);

                long audioTotalBytes = Math.Max(1L, effectiveAudioStream?.Size.Bytes ?? 0L);
                long videoTotalBytes = sharedMuxedSource ? 0L : Math.Max(1L, effectiveVideoStream?.Size.Bytes ?? 0L);
                long combinedBytes = Math.Max(1L, (effectiveAudioStream != null ? audioTotalBytes : 0L) + (effectiveVideoStream != null && !sharedMuxedSource ? videoTotalBytes : 0L));
                long audioDoneBytes = 0;
                long videoDoneBytes = 0;

                void ReportDownloadProgress()
                {
                    double fraction = (double)(Interlocked.Read(ref audioDoneBytes) + Interlocked.Read(ref videoDoneBytes)) / combinedBytes;
                    progress.Report(0.05 + Math.Clamp(fraction, 0.0, 1.0) * 0.75);
                }

                Task audioDownloadTask = effectiveAudioStream != null && audioTempPath != null
                    ? _youtube.Videos.Streams.DownloadAsync(
                        effectiveAudioStream,
                        audioTempPath,
                        new CallbackProgress<double>(p =>
                        {
                            Interlocked.Exchange(ref audioDoneBytes, (long)(Math.Clamp(p, 0.0, 1.0) * audioTotalBytes));
                            ReportDownloadProgress();
                        }),
                        cancellationToken).AsTask()
                    : Task.CompletedTask;

                Task videoDownloadTask = !sharedMuxedSource && effectiveVideoStream != null && videoTempPath != null
                    ? _youtube.Videos.Streams.DownloadAsync(
                        effectiveVideoStream,
                        videoTempPath,
                        new CallbackProgress<double>(p =>
                        {
                            Interlocked.Exchange(ref videoDoneBytes, (long)(Math.Clamp(p, 0.0, 1.0) * videoTotalBytes));
                            ReportDownloadProgress();
                        }),
                        cancellationToken).AsTask()
                    : Task.CompletedTask;

                // 오디오 다운로드가 끝나는 즉시 (비디오 다운로드를 기다리지 않고) 오디오 변환을 병렬 시작
                Task audioTask = Task.Run(async () =>
                {
                    if (effectiveAudioStream == null || audioTempPath == null)
                    {
                        Interlocked.CompareExchange(ref firstError, "오디오: 다운로드 가능한 오디오 스트림이 없습니다.", null);
                        statusCallback("❌ 오디오 스트림을 찾지 못했습니다.");
                        return;
                    }

                    try
                    {
                        await audioDownloadTask.ConfigureAwait(false);
                        statusCallback($"3/4: 오디오({formatOption.ShortLabel}) 변환 중...");
                        await ConvertAudioAsync(
                            audioTempPath,
                            audioPath,
                            formatOption,
                            effectiveAudioStream.Container == Container.Mp4,
                            cancellationToken).ConfigureAwait(false);
                        audioCompleted = true;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref firstError, $"오디오: {ErrorText.Of(ex)}", null);
                        statusCallback($"❌ 오디오 처리 실패: {ErrorText.Of(ex)}");
                    }
                }, cancellationToken);

                // 비디오+오디오 다운로드 완료 후 스트림 복사로 MP4 병합 (재인코딩 생략)
                Task mp4Task = Task.Run(async () =>
                {
                    if (effectiveVideoStream == null || videoTempPath == null)
                    {
                        Interlocked.CompareExchange(ref firstError, "동영상: 다운로드 가능한 비디오 스트림이 없습니다.", null);
                        statusCallback("❌ 비디오 스트림을 찾지 못했습니다.");
                        return;
                    }

                    try
                    {
                        await Task.WhenAll(audioDownloadTask, videoDownloadTask).ConfigureAwait(false);
                        progress.Report(0.82);
                        statusCallback("4/4: 동영상(MP4) 초고속 무손실 병합 중...");
                        bool videoIsH264 = effectiveVideoStream is IVideoStreamInfo vs && IsH264Codec(vs.VideoCodec);
                        await MuxToMp4Async(
                            videoTempPath,
                            sharedMuxedSource ? null : audioTempPath,
                            effectiveAudioStream?.Container == Container.Mp4,
                            videoIsH264,
                            videoPath,
                            cancellationToken).ConfigureAwait(false);
                        mp4Completed = true;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref firstError, $"동영상: {ErrorText.Of(ex)}", null);
                        statusCallback($"❌ 비디오 처리 실패: {ErrorText.Of(ex)}");
                    }
                }, cancellationToken);

                await Task.WhenAll(thumbTask, infoTask, lrcTask, audioTask, mp4Task).ConfigureAwait(false);
                lrcCompleted = lrcTask.Result;

                progress.Report(1.0);
                string lrcLabel = lrcCompleted ? ", 가사(LRC)" : string.Empty;
                statusCallback(firstError == null
                    ? $"✅ 썸네일, 메타데이터{lrcLabel}, 오디오({formatOption.ShortLabel}), 동영상(MP4) 일괄 다운로드 완료!"
                    : $"⚠️ 일부 파일 저장 실패 - {firstError}");
                return firstError == null;
            }
            finally
            {
                TryDeleteFile(audioTempPath);
                if (!sharedMuxedSource)
                    TryDeleteFile(videoTempPath);

                if (cancellationToken.IsCancellationRequested)
                {
                    if (!audioCompleted) TryDeleteFile(audioPath);
                    if (!mp4Completed) TryDeleteFile(videoPath);
                    if (!lrcCompleted) TryDeleteFile(lrcPath);
                }
            }
        }

        private async Task SaveThumbnailAsync(
            VideoInfoModel videoInfo,
            string thumbPath,
            Action<string> statusCallback,
            CancellationToken cancellationToken)
        {
            try
            {
                if (string.IsNullOrEmpty(videoInfo.ThumbnailUrl))
                    return;

                var thumbBytes = await GetThumbnailJpegAsync(videoInfo.Id, videoInfo.ThumbnailUrl, cancellationToken).ConfigureAwait(false);
                if (thumbBytes != null)
                {
                    var tempThumbPath = thumbPath + ".tmp";
                    try
                    {
                        await File.WriteAllBytesAsync(tempThumbPath, thumbBytes, cancellationToken).ConfigureAwait(false);
                        File.Move(tempThumbPath, thumbPath, overwrite: true);
                    }
                    finally
                    {
                        TryDeleteFile(tempThumbPath);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                statusCallback($"썸네일 다운로드 실패 (건너뜀): {ErrorText.Of(ex)}");
            }
        }

        private static async Task SaveMetadataAsync(
            VideoInfoModel videoInfo,
            string titleToUse,
            string infoPath,
            Action<string> statusCallback,
            CancellationToken cancellationToken)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine($"제목: {titleToUse}");
                if (!string.Equals(titleToUse, videoInfo.Title, StringComparison.Ordinal))
                    sb.AppendLine($"유튜브 원본 제목: {videoInfo.Title}");
                sb.AppendLine($"채널: {videoInfo.Channel}");
                if (videoInfo.UploadDate.HasValue)
                    sb.AppendLine($"게시일: {videoInfo.UploadDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"재생시간: {videoInfo.Duration}");
                sb.AppendLine($"URL: {videoInfo.Url}");
                sb.AppendLine(new string('-', 50));
                sb.AppendLine("설명:");
                sb.AppendLine(videoInfo.Description);
                var tempInfoPath = infoPath + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(tempInfoPath, sb.ToString(), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    File.Move(tempInfoPath, infoPath, overwrite: true);
                }
                finally
                {
                    TryDeleteFile(tempInfoPath);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                statusCallback($"메타데이터 저장 실패 (건너뜀): {ErrorText.Of(ex)}");
            }
        }

        private static T? SelectBestVideoStream<T>(IEnumerable<T> streams) where T : IVideoStreamInfo
        {
            var list = streams as IList<T> ?? streams.ToList();
            // DaVinci Resolve 호환을 위해 H.264(avc1) 스트림을 최우선으로 선택하고, 없을 때만 타 코덱으로 폴백한다.
            var h264 = list.Where(s => IsH264Codec(s.VideoCodec)).ToList();
            var pool = h264.Count > 0 ? h264 : list;
            return pool
                .OrderByDescending(s => s.VideoQuality.MaxHeight)
                .ThenByDescending(s => s.VideoQuality.Framerate)
                .ThenByDescending(s => s.Container == Container.Mp4)
                .ThenByDescending(s => s.Bitrate)
                .FirstOrDefault();
        }
    }
}
