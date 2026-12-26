using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using YoutubeExplode;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.ClosedCaptions;
using youtube_tool.Models;

namespace youtube_tool.Services
{
    public sealed partial class YouTubeService : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly YoutubeClient _youtube;
        private readonly object _cacheLock = new();

        private VideoInfoModel? _cachedVideo;
        private (string VideoId, string ThumbnailUrl, byte[] JpegBytes)? _cachedThumbnail;
        private (string PlaylistId, Playlist Playlist, IReadOnlyList<PlaylistVideo> Tracks, VideoInfoModel Info)? _cachedPlaylist;
        private (string VideoId, IReadOnlyList<ClosedCaptionTrackInfo> Tracks)? _cachedManualCaptions;
        private bool _disposed;

        private static readonly Regex InvalidFileNameRegex = BuildInvalidFileNameRegex();

        [GeneratedRegex("^(CON|PRN|AUX|NUL|CONIN\\$|CONOUT\\$|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
        private static partial Regex ReservedDeviceNameRegex();

        private static Regex BuildInvalidFileNameRegex()
        {
            var invalidChars = Regex.Escape(new string(Path.GetInvalidFileNameChars()));
            return new Regex($"((?>[{invalidChars}]*)\\.+$)|([{invalidChars}])", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        public YouTubeService()
        {
            _httpClient = CreateOptimizedHttpClient();
            _youtube = new YoutubeClient(_httpClient);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _httpClient.Dispose();
        }

        /// <summary>
        /// 한국어 로케일(ko-KR) 및 한국 지역 쿠키를 기본 탑재한 HttpClient를 생성합니다.
        /// 이를 통해 유튜브의 다국어 번역 제목 중 한국어 제목을 최우선으로 받아옵니다.
        /// </summary>
        private static HttpClient CreateOptimizedHttpClient()
        {
            var cookieContainer = new CookieContainer();
            try
            {
                // 유튜브에 한국어 로케일 및 한국 지역 설정 쿠키 주입
                cookieContainer.Add(new Uri("https://www.youtube.com"), new Cookie("PREF", "hl=ko&gl=KR"));
            }
            catch
            {
            }

            var handler = new HttpClientHandler
            {
                CookieContainer = cookieContainer,
                AutomaticDecompression = DecompressionMethods.All
            };

            var client = new HttpClient(handler);
            client.DefaultRequestHeaders.Add("Accept-Language", "ko-KR,ko;q=0.9,en-US;q=0.8,en;q=0.7");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
            return client;
        }

        /// <summary>
        /// 재생목록 전용 링크인지 확인합니다. watch?v=...&amp;list=... 처럼 영상이 지정된 링크는 기존처럼 영상 1개로 처리합니다.
        /// </summary>
        public static bool IsPlaylistUrl(string url) =>
            VideoId.TryParse(url) is null && PlaylistId.TryParse(url) is not null;

        public static bool IsShortsUrl(string url) =>
            !string.IsNullOrWhiteSpace(url) &&
            url.Contains("/shorts/", StringComparison.OrdinalIgnoreCase);

        private async Task<IReadOnlyList<PlaylistVideo>> CollectPlaylistVideosAsync(string url, CancellationToken cancellationToken)
        {
            var list = new List<PlaylistVideo>();
            await foreach (var video in _youtube.Playlists.GetVideosAsync(url, cancellationToken).ConfigureAwait(false))
            {
                list.Add(video);
            }
            return list;
        }

        private async Task<VideoInfoModel> GetPlaylistInfoAsync(string url, CancellationToken cancellationToken)
        {
            var playlistTask = _youtube.Playlists.GetAsync(url, cancellationToken).AsTask();
            var tracksTask = CollectPlaylistVideosAsync(url, cancellationToken);
            await Task.WhenAll(playlistTask, tracksTask).ConfigureAwait(false);

            var playlist = playlistTask.Result;
            var tracks = tracksTask.Result;
            var author = playlist.Author?.ChannelTitle;

            var model = new VideoInfoModel
            {
                Id = playlist.Id,
                Title = playlist.Title,
                Channel = string.IsNullOrEmpty(author) ? $"{tracks.Count}곡" : $"{author} · {tracks.Count}곡",
                Duration = TimeSpan.FromTicks(tracks.Sum(t => t.Duration?.Ticks ?? 0)),
                ThumbnailUrl = playlist.Thumbnails.OrderByDescending(t => t.Resolution.Area).FirstOrDefault()?.Url ?? string.Empty,
                Url = playlist.Url,
                Description = playlist.Description,
                IsPlaylist = true
            };

            lock (_cacheLock)
            {
                _cachedPlaylist = (playlist.Id.Value, playlist, tracks, model);
            }

            return model;
        }

        public async Task<VideoInfoModel> GetVideoInfoAsync(string url, CancellationToken cancellationToken = default)
        {
            if (IsPlaylistUrl(url))
                return await GetPlaylistInfoAsync(url, cancellationToken).ConfigureAwait(false);

            var videoId = VideoId.Parse(url);
            return await FetchAndCacheVideoInfoAsync(videoId, IsShortsUrl(url), cancellationToken).ConfigureAwait(false);
        }

        private async Task<VideoInfoModel> FetchAndCacheVideoInfoAsync(VideoId videoId, bool isShortsUrl, CancellationToken cancellationToken)
        {
            var videoTask = _youtube.Videos.GetAsync(videoId, cancellationToken).AsTask();
            var captionsTask = GetManualCaptionTracksAsync(videoId, cancellationToken);
            var shortsThumbTask = TryResolveShortsThumbnailUrlAsync(videoId, isShortsUrl, cancellationToken);
            await Task.WhenAll(videoTask, captionsTask, shortsThumbTask).ConfigureAwait(false);

            var video = videoTask.Result;
            var manualTracks = captionsTask.Result;
            var highestThumb = shortsThumbTask.Result
                ?? video.Thumbnails.OrderByDescending(t => t.Resolution.Area).FirstOrDefault()?.Url
                ?? string.Empty;

            var model = new VideoInfoModel
            {
                Id = video.Id,
                Title = video.Title,
                Channel = video.Author.ChannelTitle,
                Duration = video.Duration,
                UploadDate = video.UploadDate,
                ThumbnailUrl = highestThumb,
                Url = video.Url,
                Description = video.Description,
                IsPlaylist = false,
                ManualCaptions = manualTracks
                    .Select(t => new CaptionTrackOption(t.Language.Code, t.Language.Name))
                    .ToList()
            };

            lock (_cacheLock)
            {
                _cachedVideo = model;
            }

            return model;
        }

        /// <summary>
        /// 유튜브 쇼츠의 원본 세로(9:16) 썸네일 URL을 조회합니다.
        /// oardefault.jpg는 쇼츠 전용(일반 가로 영상은 404)이며, /shorts/ URL에서 없을 때만 oar2.jpg를 폴백으로 확인합니다.
        /// </summary>
        private async Task<string?> TryResolveShortsThumbnailUrlAsync(VideoId videoId, bool isShortsUrl, CancellationToken cancellationToken)
        {
            var oarDefaultUrl = $"https://i.ytimg.com/vi/{videoId.Value}/oardefault.jpg";
            if (await UrlExistsAsync(oarDefaultUrl, cancellationToken).ConfigureAwait(false))
                return oarDefaultUrl;

            if (isShortsUrl)
            {
                var oar2Url = $"https://i.ytimg.com/vi/{videoId.Value}/oar2.jpg";
                if (await UrlExistsAsync(oar2Url, cancellationToken).ConfigureAwait(false))
                    return oar2Url;
            }

            return null;
        }

        private async Task<bool> UrlExistsAsync(string url, CancellationToken cancellationToken)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                return res.IsSuccessStatusCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 썸네일을 다운로드하고 표준 JPEG로 변환한 뒤 캐시합니다. 이후 다운로드 단계에서 재사용됩니다.
        /// </summary>
        public async Task<byte[]?> GetThumbnailJpegAsync(string videoIdOrKey, string thumbnailUrl, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(thumbnailUrl))
                return null;

            lock (_cacheLock)
            {
                if (_cachedThumbnail is { } cached &&
                    (string.Equals(cached.ThumbnailUrl, thumbnailUrl, StringComparison.Ordinal) ||
                     (!string.IsNullOrEmpty(videoIdOrKey) && string.Equals(cached.VideoId, videoIdOrKey, StringComparison.Ordinal))))
                {
                    return cached.JpegBytes;
                }
            }

            var rawBytes = await _httpClient.GetByteArrayAsync(thumbnailUrl, cancellationToken).ConfigureAwait(false);
            byte[] finalBytes;
            try
            {
                finalBytes = EncodeThumbnailJpeg(rawBytes) ?? rawBytes;
            }
            catch
            {
                finalBytes = rawBytes;
            }

            lock (_cacheLock)
            {
                _cachedThumbnail = (videoIdOrKey, thumbnailUrl, finalBytes);
            }

            return finalBytes;
        }

        private static void TryDeleteFile(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return;
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        private static string ReserveUniqueName(string name, ISet<string> usedNames)
        {
            var candidate = name;
            for (int n = 2; !usedNames.Add(candidate); n++)
                candidate = $"{name} ({n})";
            return candidate;
        }

        private static string SanitizeFileName(string fileName)
        {
            var sanitized = InvalidFileNameRegex.Replace(fileName, "_").Trim('.', ' ');

            // Windows MAX_PATH (260자) 제한 방지를 위해 파일명 길이 80자로 제한
            if (sanitized.Length > 80)
                sanitized = sanitized[..80].TrimEnd('.', ' ');

            if (string.IsNullOrWhiteSpace(sanitized))
                return "YouTube_Video";

            var baseName = sanitized.Split('.', 2)[0].TrimEnd(' ');
            if (ReservedDeviceNameRegex().IsMatch(baseName))
                sanitized = $"_{sanitized}";

            return sanitized;
        }

        private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
        {
            public void Report(T value) => callback(value);
        }
    }
}
