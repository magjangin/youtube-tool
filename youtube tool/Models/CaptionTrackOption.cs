namespace youtube_tool.Models
{
    public sealed record CaptionTrackOption(string LanguageCode, string LanguageName)
    {
        public string DisplayName => string.IsNullOrWhiteSpace(LanguageCode)
            ? LanguageName
            : $"{LanguageName} ({LanguageCode})";
    }
}
