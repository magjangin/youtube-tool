# 개발 환경, 기술 스택 및 빌드 · 배포

## 1. 기술 스택
- **런타임 & 타겟:** `.NET 10.0` (`net10.0`, `win-x64` Self-Contained SingleFile)
- **UI 프레임워크:** `Avalonia` / `Avalonia.Desktop` / `Avalonia.Themes.Fluent` / `Avalonia.Fonts.Inter` `12.2.2`
- **MVVM:** `CommunityToolkit.Mvvm` `8.4.2`
- **YouTube 추출:** `YoutubeExplode` `6.6.4` (및 `YoutubeExplode.Converter` `6.6.4`)
- **FFmpeg 런타임:** `Xabe.FFmpeg.Downloader` `6.0.2` (최초 1회 `%LOCALAPPDATA%\YouTubeTool\ffmpeg\ffmpeg.exe` 자동 다운로드)
- **이미지 처리:** `SkiaSharp` `3.119.4` (썸네일 디코딩·유튜브 뮤직 단색 사이드바 자동 크롭·JPEG 100 인코딩)

## 2. 빌드 및 배포

```powershell
# Release 빌드
dotnet build "youtube tool.slnx" -c Release

# 단일 독립 실행 파일(Self-Contained SingleFile) 배포
dotnet publish "youtube tool/youtube tool.csproj" -c Release -o publish
```

- **산출물 위치:** `publish\youtube tool.exe` (네이티브 `.pdb` 없이 단독 실행 파일 1개만 생성)
- **네이티브 `.pdb` 제거:** `youtube tool/youtube tool.csproj`의 `<Target Name="StripPublishPdbs" AfterTargets="ComputeFilesToPublish">` 타겟이 `SkiaSharp.NativeAssets.Win32` 및 `HarfBuzzSharp.NativeAssets.Win32`의 `libSkiaSharp.pdb`·`libHarfBuzzSharp.pdb`(약 100MB)를 `ResolvedFileToPublish`에서 제외합니다.
