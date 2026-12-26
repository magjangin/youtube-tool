using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using Xabe.FFmpeg.Downloader;
using youtube_tool.Models;

namespace youtube_tool.Services
{
    public sealed partial class YouTubeService
    {
        // FFmpeg 바이너리 저장 경로: %LOCALAPPDATA%\YouTubeTool\ffmpeg\
        private static readonly string FFmpegDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "YouTubeTool", "ffmpeg");

        private static string FFmpegExePath => Path.Combine(FFmpegDir, "ffmpeg.exe");

        private static readonly SemaphoreSlim FFmpegInitLock = new(1, 1);
        private static volatile bool _ffmpegReady;

        // JPEG 압축으로 바 안쪽 색이 미세하게 흔들리는 것을 허용하는 채널별 오차
        private const int SideBarColorTolerance = 12;
        // 앨범아트 경계 바로 옆은 JPEG 번짐이 있어 판별에서 제외하는 폭(px)
        private const int SideBarEdgeGuard = 4;

        /// <summary>
        /// FFmpeg 바이너리가 없으면 스레드 안전하게 한 번만 다운로드합니다.
        /// </summary>
        private static async Task EnsureFFmpegAsync(Action<string> statusCallback, CancellationToken cancellationToken)
        {
            if (_ffmpegReady && File.Exists(FFmpegExePath))
                return;

            await FFmpegInitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_ffmpegReady && File.Exists(FFmpegExePath))
                    return;

                Directory.CreateDirectory(FFmpegDir);

                if (!File.Exists(FFmpegExePath))
                {
                    statusCallback("⬇️ FFmpeg를 처음 다운로드 중입니다 (약 60~80MB, 한 번만 실행됩니다)...");
                    await FFmpegDownloader.GetLatestVersion(FFmpegVersion.Official, FFmpegDir)
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                    statusCallback("✅ FFmpeg 다운로드 완료!");
                }

                if (File.Exists(FFmpegExePath))
                    _ffmpegReady = true;
            }
            finally
            {
                FFmpegInitLock.Release();
            }
        }

        private static async Task ConvertAudioAsync(
            string audioTempPath,
            string audioOutputPath,
            AudioFormatOption formatOption,
            bool isSourceMp4Container,
            CancellationToken cancellationToken)
        {
            if (formatOption.Format == AudioOutputFormat.M4a && isSourceMp4Container)
            {
                var copyArgs = BuildAudioConvertArgs(audioTempPath, audioOutputPath, "-c:a", "copy", "-movflags", "+faststart");
                var (copyExit, _) = await RunFfmpegAsync(copyArgs, cancellationToken).ConfigureAwait(false);
                if (copyExit == 0)
                    return;
            }

            string[] codecArgs = formatOption.Format switch
            {
                AudioOutputFormat.Mp3 => ["-c:a", "libmp3lame", "-q:a", "0"],
                AudioOutputFormat.Wav => ["-c:a", "pcm_s16le"],
                AudioOutputFormat.M4a => ["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"],
                AudioOutputFormat.Flac => ["-c:a", "flac"],
                AudioOutputFormat.Aiff => ["-c:a", "pcm_s16be"],
                _ => throw new ArgumentOutOfRangeException(nameof(formatOption), formatOption.Format, "지원하지 않는 오디오 형식입니다.")
            };

            var args = BuildAudioConvertArgs(audioTempPath, audioOutputPath, codecArgs);
            var (exitCode, stdErr) = await RunFfmpegAsync(args, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
                throw new InvalidOperationException($"FFmpeg {formatOption.ShortLabel} 변환 실패 (종료 코드 {exitCode}): {TrimError(stdErr)}");
        }

        private static List<string> BuildAudioConvertArgs(string audioTempPath, string audioOutputPath, params string[] codecArgs)
        {
            var args = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                "-i", audioTempPath,
                "-vn"
            };
            args.AddRange(codecArgs);
            args.Add("-threads");
            args.Add(Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture));
            args.Add(audioOutputPath);
            return args;
        }

        private static bool IsH264Codec(string? videoCodec) =>
            !string.IsNullOrWhiteSpace(videoCodec) &&
            (videoCodec.StartsWith("avc", StringComparison.OrdinalIgnoreCase) ||
             videoCodec.Contains("h264", StringComparison.OrdinalIgnoreCase));

        private static List<string> BuildMuxBaseArgs(string videoTempPath, string? audioTempPath)
        {
            var args = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                "-i", videoTempPath
            };

            if (audioTempPath != null)
            {
                args.AddRange(["-i", audioTempPath, "-map", "0:v:0", "-map", "1:a:0"]);
            }
            else
            {
                args.AddRange(["-map", "0:v:0", "-map", "0:a:0?"]);
            }

            return args;
        }

        private static async Task MuxToMp4Async(
            string videoTempPath,
            string? audioTempPath,
            bool audioIsMp4Container,
            bool videoIsH264,
            string videoOutputPath,
            CancellationToken cancellationToken)
        {
            if (videoIsH264)
            {
                var copyArgs = BuildMuxBaseArgs(videoTempPath, audioTempPath);
                copyArgs.AddRange(["-c:v", "copy", "-c:a", audioIsMp4Container ? "copy" : "aac"]);
                if (!audioIsMp4Container)
                    copyArgs.AddRange(["-b:a", "192k"]);
                copyArgs.AddRange([
                    "-movflags", "+faststart",
                    "-threads", Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
                    videoOutputPath
                ]);

                var (exitCode, _) = await RunFfmpegAsync(copyArgs, cancellationToken).ConfigureAwait(false);
                if (exitCode == 0)
                    return;
            }

            // H.264 스트림이 없거나 스트림 복사 실패 시 DaVinci Resolve 호환 H.264 + AAC로 인코딩
            var encodeArgs = BuildMuxBaseArgs(videoTempPath, audioTempPath);
            encodeArgs.AddRange([
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
                "-c:a", audioIsMp4Container ? "copy" : "aac"
            ]);
            if (!audioIsMp4Container)
                encodeArgs.AddRange(["-b:a", "192k"]);
            encodeArgs.AddRange([
                "-movflags", "+faststart",
                "-threads", Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
                videoOutputPath
            ]);

            var (retryExit, retryErr) = await RunFfmpegAsync(encodeArgs, cancellationToken).ConfigureAwait(false);
            if (retryExit != 0)
                throw new InvalidOperationException($"FFmpeg MP4 병합 실패 (종료 코드 {retryExit}): {TrimError(retryErr)}");
        }

        // 전체 시간으로 끊지 않는다. H.264가 없는 고해상도 영상은 다시 인코딩하므로 긴 영상은 30분을 쉽게 넘긴다.
        // CPU를 전혀 쓰지 않는 상태가 이만큼 이어질 때만 멈춘 것으로 보고 끝낸다.
        private static readonly TimeSpan FfmpegStallLimit = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan FfmpegStallPoll = TimeSpan.FromSeconds(5);

        /// <summary>프로세스가 <paramref name="stallLimit"/> 동안 CPU를 쓰지 않으면 <paramref name="stallCts"/>를 취소한다.</summary>
        internal static async Task CancelWhenStalledAsync(
            Process process, TimeSpan stallLimit, TimeSpan poll, CancellationTokenSource stallCts)
        {
            try
            {
                var lastCpu = TimeSpan.Zero;
                var idle = TimeSpan.Zero; // 시계 대신 확인 횟수로 세어 PC 절전 시간을 멈춤으로 오해하지 않는다.
                while (idle < stallLimit)
                {
                    await Task.Delay(poll, stallCts.Token).ConfigureAwait(false);
                    var cpu = process.TotalProcessorTime;
                    idle = cpu == lastCpu ? idle + poll : TimeSpan.Zero;
                    lastCpu = cpu;
                }
                stallCts.Cancel();
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException
                                           or System.ComponentModel.Win32Exception)
            {
                // 작업이 끝났거나 취소됨
            }
        }

        private static async Task<(int ExitCode, string StdErr)> RunFfmpegAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = FFmpegExePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8
            };

            foreach (var arg in arguments)
                startInfo.ArgumentList.Add(arg);

            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                throw new InvalidOperationException("FFmpeg 프로세스를 시작할 수 없습니다.");

            using var ctr = stallCts.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
            });

            var stdOutTask = process.StandardOutput.ReadToEndAsync();
            var stdErrTask = process.StandardError.ReadToEndAsync();
            var stallWatch = CancelWhenStalledAsync(process, FfmpegStallLimit, FfmpegStallPoll, stallCts);

            try
            {
                await process.WaitForExitAsync(stallCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 취소/멈춤 감지 시 프로세스 트리 종료 후 파이프 읽기 태스크가 미관찰 예외로 남지 않게 짧게 정리한다.
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                try
                {
                    await Task.WhenAll(stdOutTask, stdErrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch
                {
                }

                if (!cancellationToken.IsCancellationRequested)
                    throw new TimeoutException($"FFmpeg가 {(int)FfmpegStallLimit.TotalMinutes}분 동안 멈춰 있어 중단했습니다.");

                throw;
            }

            stallCts.Cancel();
            await stallWatch.ConfigureAwait(false);
            await Task.WhenAll(stdOutTask, stdErrTask).ConfigureAwait(false);

            return (process.ExitCode, stdErrTask.Result);
        }

        private static string TrimError(string stdErr)
        {
            if (string.IsNullOrWhiteSpace(stdErr))
                return "알 수 없는 FFmpeg 오류";
            var trimmed = stdErr.Trim();
            return trimmed.Length > 300 ? trimmed[..300] + "..." : trimmed;
        }

        /// <summary>
        /// 썸네일을 표준 JPEG로 변환합니다. 유튜브 뮤직 음원처럼 양옆이 단색 바인 썸네일은 가운데 정사각형만 남깁니다.
        /// 디코딩할 수 없는 데이터면 null을 반환합니다.
        /// </summary>
        public static byte[]? EncodeThumbnailJpeg(byte[] source)
        {
            using var decoded = SKBitmap.Decode(source);
            if (decoded == null)
                return null;

            using var square = CropSideBarsToSquare(decoded);
            using var image = SKImage.FromBitmap(square ?? decoded);
            using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 100);
            return jpeg.ToArray();
        }

        /// <summary>
        /// 양옆이 같은 단색 바이면 가운데 정사각형을 잘라 반환하고, 아니면 null을 반환합니다.
        /// URL이 아닌 픽셀로 판별하므로 유튜브 뮤직 링크의 16:9 뮤직비디오 썸네일은 잘리지 않습니다.
        /// </summary>
        private static SKBitmap? CropSideBarsToSquare(SKBitmap bitmap)
        {
            int barWidth = (bitmap.Width - bitmap.Height) / 2;
            if (barWidth <= SideBarEdgeGuard * 2)
                return null;

            int scanWidth = barWidth - SideBarEdgeGuard;
            int rightBarStart = bitmap.Width - scanWidth;

            if (!HasUniformSideBars(bitmap, barWidth, scanWidth, rightBarStart))
                return null;

            var square = new SKBitmap();
            var center = SKRectI.Create(barWidth, 0, bitmap.Height, bitmap.Height);
            if (bitmap.ExtractSubset(square, center))
                return square;

            square.Dispose();
            return null;
        }

        private static bool HasUniformSideBars(SKBitmap bitmap, int barWidth, int scanWidth, int rightBarStart)
        {
            using var pixmap = bitmap.PeekPixels();
            if (pixmap != null &&
                pixmap.BytesPerPixel == 4 &&
                (bitmap.ColorType == SKColorType.Bgra8888 || bitmap.ColorType == SKColorType.Rgba8888))
            {
                var span = pixmap.GetPixelSpan();
                int rowBytes = pixmap.RowBytes;
                int refIdx = (bitmap.Height / 2) * rowBytes + (barWidth / 2) * 4;
                byte refC0 = span[refIdx];
                byte refC1 = span[refIdx + 1];
                byte refC2 = span[refIdx + 2];

                for (int y = 0; y < bitmap.Height; y += 2)
                {
                    int rowStart = y * rowBytes;
                    for (int x = 0; x < scanWidth; x += 2)
                    {
                        int leftIdx = rowStart + x * 4;
                        int rightIdx = rowStart + (rightBarStart + x) * 4;
                        if (!IsNearChannels(span[leftIdx], span[leftIdx + 1], span[leftIdx + 2], refC0, refC1, refC2) ||
                            !IsNearChannels(span[rightIdx], span[rightIdx + 1], span[rightIdx + 2], refC0, refC1, refC2))
                        {
                            return false;
                        }
                    }
                }
                return true;
            }

            var barColor = bitmap.GetPixel(barWidth / 2, bitmap.Height / 2);
            for (int y = 0; y < bitmap.Height; y += 2)
            {
                for (int x = 0; x < scanWidth; x += 2)
                {
                    if (!IsNearColor(bitmap.GetPixel(x, y), barColor) ||
                        !IsNearColor(bitmap.GetPixel(rightBarStart + x, y), barColor))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool IsNearChannels(byte a0, byte a1, byte a2, byte b0, byte b1, byte b2) =>
            Math.Abs(a0 - b0) <= SideBarColorTolerance &&
            Math.Abs(a1 - b1) <= SideBarColorTolerance &&
            Math.Abs(a2 - b2) <= SideBarColorTolerance;

        private static bool IsNearColor(SKColor a, SKColor b) =>
            Math.Abs(a.Red - b.Red) <= SideBarColorTolerance &&
            Math.Abs(a.Green - b.Green) <= SideBarColorTolerance &&
            Math.Abs(a.Blue - b.Blue) <= SideBarColorTolerance;
    }
}
