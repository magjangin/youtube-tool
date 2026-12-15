# YouTube Batch Suite (AGENTS.md)

유튜브 동영상/재생목록 URL 입력 한 번으로 동영상(`.mp4`), 오디오(`.mp3`), 포토샵 호환 고화질 썸네일(`_thumbnail.jpg`), 메타데이터(`_info.txt`) 4종을 일괄 저장하는 Avalonia UI 데스크톱 앱(`youtube tool` v1.1.0).
`.NET 10.0`(`net10.0`, `win-x64` Self-Contained SingleFile), `Avalonia 12.2.1`, `CommunityToolkit.Mvvm 8.4.2`, `YoutubeExplode 6.6.2`, `Xabe.FFmpeg.Downloader 6.0.2`, `SkiaSharp 3.119.4` 기반이다.

## 핵심 불변 규칙 (Always-On Invariants)
1. **분석-다운로드 캐시 유지:** `YouTubeService`의 `_cachedVideo`, `_cachedThumbnail`, `_cachedPlaylist` 스레드 안전 캐시로 중복 조회 및 썸네일 재인코딩을 생략한다.
2. **단일 `StreamManifest` 병렬 파이프라인:** 최적 오디오·`H.264` 우선 비디오를 `.tmp`로 병렬 다운로드하고, 오디오 완료 즉시 `ffmpeg.exe` 변환을 병렬 시작하며, 병합은 `-c:v copy` 무손실 복사를 우선하고 비-H.264에만 `libx264 -preset veryfast -crf 18` 폴백을 적용한다.
3. **원시 스트림 확장자 강제 변경 금지:** FFmpeg 변환 실패 시 `.webm`/`.mp4` 원본 파일을 `.mp3`로 `File.Move`하지 않는다.
4. **FFmpeg 프로세스 & 초기화 안전성:** `EnsureFFmpegAsync`는 `SemaphoreSlim` 락으로 보호하고, `RunFfmpegAsync`는 `ProcessStartInfo.ArgumentList` 및 취소 시 `process.Kill(entireProcessTree: true)`로 고아 프로세스를 즉시 정리한다.
5. **UI 스로틀링 & 비관리 리소스 해제:** `UiProgressAdapter`(`0.2%` 미만 생략, `_progressLock`)로 UI 과부하를 막고, `OnThumbnailImageChanging`·`MainWindowViewModel.Dispose`·`MainWindow.OnClosing`에서 `Bitmap`·`HttpClient`·`CancellationTokenSource`를 해제한다.
6. **픽셀 스팬 & 파일명 방어:** `HasUniformSideBars`는 `SKPixmap.GetPixelSpan()` 직접 접근(`GetPixel` 폴백)을 유지하고, `SanitizeFileName`은 `InvalidFileNameRegex` 및 `ReservedDeviceNameRegex`(`CON`, `PRN`, `AUX`, `NUL`, `COM1-9`, `LPT1-9`)를 차단한다.
7. **네이티브 `.pdb` 배포 제외:** `youtube tool.csproj`의 `StripPublishPdbs` 타겟을 유지해 `libSkiaSharp.pdb`·`libHarfBuzzSharp.pdb`가 `publish/`에 포함되지 않게 한다.

## 빌드 · 테스트 · 실행
```powershell
# Release 빌드
dotnet build "youtube tool.slnx" -c Release

# 단일 독립 실행 파일(Self-Contained SingleFile) 배포
dotnet publish "youtube tool/youtube tool.csproj" -c Release -o publish
```
- **배포 산출물:** `publish\youtube tool.exe` (단독 실행 파일 1개)
- **FFmpeg 런타임 경로:** `%LOCALAPPDATA%\YouTubeTool\ffmpeg\ffmpeg.exe` (최초 1회 자동 다운로드)
- **주요 UI/UX 동작:** URL 입력창 `Enter` 키로 즉시 조회(`FetchInfoCommand`), 작업 중 입력 잠금 및 `[⏹ 작업 취소]` 지원

## 상세 문서 라우팅 (docs/handover/)

| 문서 | 다루는 내용 |
| --- | --- |
| [architecture-and-pipeline.md](docs/handover/architecture-and-pipeline.md) | 프로젝트 개요, v1.1.0 병목 개선/병렬 파이프라인, 안정성 수정, 핵심 파일 구성 |
| [dead-ends.md](docs/handover/dead-ends.md) | 실패·회피한 설계(`DownloadAsync` 2회 호출, `.mp3` 강제 이동, `<DebugType>none</DebugType>`) |
| [environment-and-build.md](docs/handover/environment-and-build.md) | 기술 스택 정확한 버전, 빌드/배포 명령, `StripPublishPdbs` 및 산출물 경로 |
| [README.md](README.md) | 저장소 루트 사용자 안내 문서 |
