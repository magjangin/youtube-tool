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
        private bool _disposed;

        private static readonly Regex InvalidFileNameRegex = BuildInvalidFileNameRegex();

        [GeneratedRegex("^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex ReservedDeviceNameRegex();

        private static Regex BuildInvalidFileNameRegex()
        {
            var invalidChars = Regex.Escape(new string(Path.GetInvalidFileNameChars()));
            return new Regex($"([{invalidChars}]*\\.+$)|([{invalidChars}])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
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
            return await FetchAndCacheVideoInfoAsync(videoId, cancellationToken).ConfigureAwait(false);
        }

        private async Task<VideoInfoModel> FetchAndCacheVideoInfoAsync(VideoId videoId, CancellationToken cancellationToken)
        {
            var video = await _youtube.Videos.GetAsync(videoId, cancellationToken).ConfigureAwait(false);
            var highestThumb = video.Thumbnails.OrderByDescending(t => t.Resolution.Area).FirstOrDefault()?.Url ?? string.Empty;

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
                IsPlaylist = false
            };

            lock (_cacheLock)
            {
                _cachedVideo = model;
            }

            return model;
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

            if (ReservedDeviceNameRegex().IsMatch(sanitized))
                sanitized = $"_{sanitized}";

            return sanitized;
        }

        private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
        {
            public void Report(T value) => callback(value);
        }
    }
}
