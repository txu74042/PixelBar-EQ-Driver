using System.Text;

namespace PixelBar.Driver.Protocol;

public static class PixelBarText
{
    /// <summary>The dot-matrix font is 16 glyphs / 48 bytes wide; text frames must also fit the 64-byte report.</summary>
    public const int MaxBytes = 46;

    /// <summary>UTF-8 encodes the text and truncates on a rune boundary so the firmware never sees half a character.</summary>
    public static byte[] TruncateUtf8(string text, int maxBytes = MaxBytes)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<byte>();

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return bytes;

        var sb = new StringBuilder();
        int used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int size = rune.Utf8SequenceLength;
            if (used + size > maxBytes) break;
            sb.Append(rune.ToString());
            used += size;
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}
