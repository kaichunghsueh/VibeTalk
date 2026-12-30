using System.Text.RegularExpressions;

namespace VoiceInput;

/// <summary>Removes only fillers that are safe to recognise without understanding the sentence.</summary>
public static partial class FillerCleaner
{
    public static string Clean(string text)
    {
        var cleaned = Hesitation().Replace(text, "");
        cleaned = RepeatedFillerBeforePause().Replace(cleaned, "");
        cleaned = RepeatedFiller().Replace(cleaned, "$1");
        cleaned = IsolatedFiller().Replace(cleaned, "").Trim();
        return cleaned.Any(char.IsLetterOrDigit) ? cleaned : text;
    }

    [GeneratedRegex(@"(?<!打)呃+(?!逆)[，、,…]*|(?<=^|[，。、？！,.?!\s])(?:嗯+|(?:um+|uh+)(?![-\w]))[，、,…]*\s*", RegexOptions.IgnoreCase)]
    private static partial Regex Hesitation();

    [GeneratedRegex(@"(那個|這個|就是說|就是|然後)(?:[，、,\s]*\1)+[，、,]\s*")]
    private static partial Regex RepeatedFillerBeforePause();

    [GeneratedRegex(@"(那個|這個|就是說|就是|然後)(?:[，、,\s]*\1)+")]
    private static partial Regex RepeatedFiller();

    [GeneratedRegex(@"(?<=^|[，。、？！,])(?:那個|就是說|就是)[，、,]\s*")]
    private static partial Regex IsolatedFiller();
}