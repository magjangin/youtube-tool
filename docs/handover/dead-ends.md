# 시도했다가 실패했거나 피한 것들 (Dead Ends)

- **`YoutubeExplode.Converter`의 `DownloadAsync` 2회 호출 방식:** 내부적으로 매번 `StreamManifest`를 다시 받아오고 오디오를 2번 내려받으며 순차 실행하므로, `YoutubeExplode.Videos.Streams.DownloadAsync` + 직접 `ffmpeg.exe` 병합 파이프라인으로 대체했습니다.
- **FFmpeg 실패 시 원시 스트림 `File.Move(..., ".mp3")` 폴백:** WebM/Opus 또는 MP4/AAC 바이트를 `.mp3` 확장자로 옮기면 재생/편집기가 손상 파일로 인식하며, MP4 스트림일 경우 출력 파일과 의미가 충돌합니다.
- **`<DebugType>none</DebugType>`만으로 네이티브 `.pdb` 제거 시도:** `SkiaSharp.NativeAssets.Win32` 및 `HarfBuzzSharp.NativeAssets.Win32` NuGet 패키지가 `publish/` 폴더에 `libSkiaSharp.pdb`·`libHarfBuzzSharp.pdb`(약 100MB)를 복사합니다. `youtube tool.csproj`에 `<Target Name="StripPublishPdbs" AfterTargets="ComputeFilesToPublish">`를 추가해 `.pdb`를 `ResolvedFileToPublish`에서 제거했습니다.
