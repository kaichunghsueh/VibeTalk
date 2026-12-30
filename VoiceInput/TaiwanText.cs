using OpenccNetLib;

namespace VoiceInput;

public static class TaiwanText
{
    private static readonly Lazy<Opencc> Converter = new(() => new Opencc("s2twp"));

    public static string Convert(string text) => Converter.Value.Convert(text);
}
