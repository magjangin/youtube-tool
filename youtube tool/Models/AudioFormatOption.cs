using System;
using System.Collections.Generic;
using System.Linq;

namespace youtube_tool.Models
{
    public enum AudioOutputFormat
    {
        Mp3,
        Wav,
        M4a,
        Flac,
        Aiff
    }

    public sealed record AudioFormatOption(
        AudioOutputFormat Format,
        string Extension,
        string ShortLabel,
        string DisplayName)
    {
        public static IReadOnlyList<AudioFormatOption> All { get; } =
        [
            new(AudioOutputFormat.Mp3, "mp3", "MP3", "MP3 (.mp3) - 고음질 범용 VBR"),
            new(AudioOutputFormat.Wav, "wav", "WAV", "WAV (.wav) - 무압축 PCM (영상 편집 표준)"),
            new(AudioOutputFormat.M4a, "m4a", "M4A", "M4A (.m4a) - AAC 고효율"),
            new(AudioOutputFormat.Flac, "flac", "FLAC", "FLAC (.flac) - 무손실 압축"),
            new(AudioOutputFormat.Aiff, "aiff", "AIFF", "AIFF (.aiff) - 무압축 PCM")
        ];

        public static AudioFormatOption FromFormat(AudioOutputFormat format) =>
            All.FirstOrDefault(o => o.Format == format) ?? All[0];
    }
}
