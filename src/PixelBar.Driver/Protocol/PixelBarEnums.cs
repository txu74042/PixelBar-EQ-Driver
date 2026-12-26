namespace PixelBar.Driver.Protocol;

/// <summary>Commands accepted on the 0xFF14 control interface (reverse-engineered, live hardware-verified).</summary>
public enum PixelBarCommand : byte
{
    /// <summary>Push 256x32 monochrome bitmap file (1064 bytes) to pixel display flash slot.</summary>
    PixelFile = 0x17,

    /// <summary>Query 6-band hardware DSP EQ (62, 250, 1000, 4000, 8000, 16000 Hz).</summary>
    EqGet = 0x43,

    /// <summary>Set one hardware EQ band: payload [bandIdx(0..5), freqHi, freqLo, gainRaw(0..12)].</summary>
    EqSet = 0x44,

    /// <summary>Reset all 6 hardware EQ bands back to flat (0x06 = 0 dB).</summary>
    EqReset = 0x45,

    /// <summary>Query hardware volume. Empty payload; reply [maxVol(0x10), currentVol(0..16)].</summary>
    QueryVolume = 0x66,

    /// <summary>Set hardware volume, payload = level (0..16).</summary>
    SetVolume = 0x67,

    /// <summary>Query ambient lighting status.</summary>
    QueryAmbientLight = 0x6A,

    /// <summary>Ambient light: payload 13 &lt;effect&gt; R G B &lt;brightness&gt; &lt;speed&gt;, repeated 3x / 30 ms.</summary>
    AmbientLight = 0x6B,

    /// <summary>Query active audio input source (0x03 = USB Audio).</summary>
    QuerySource = 0xC3,

    /// <summary>Query sound mode status.</summary>
    QuerySoundMode = 0xC4,

    /// <summary>Query UTF-8 device name ("花再 Halo PixelBar").</summary>
    QueryDeviceName = 0xC9,

    /// <summary>Send text to the dot-matrix screen: payload &lt;color&gt; &lt;len&gt; &lt;utf8...&gt;.</summary>
    Text = 0xE8,

    /// <summary>Query current pixel display state (RGB color, group, mode, category, option).</summary>
    QueryPixelState = 0xEE,

    /// <summary>Dot-matrix control: layout, scene and screen colour share this command.</summary>
    Display = 0xEF,
}

/// <summary>Built-in screen scenes (payload 02 R G B 00 01 &lt;id&gt; FF FF under <see cref="PixelBarCommand.Display"/>).</summary>
public enum PixelBarScene : byte
{
    Clock = 0,
    Game = 1,
    Work = 2,
    Read = 3,
    Cats = 4,
    Dogs = 5,
    Memes = 6,
    Cyber = 7,
    Waves = 8,
}

public enum PixelBarTextColor : byte
{
    White = 0,
    Red = 1,
    Green = 2,
    Blue = 3,
    Yellow = 4,
    Cyan = 5,
    Magenta = 6,
}

/// <summary>Text layout (payload 01 R G B 00 02 &lt;scroll&gt; &lt;mode&gt; FF under <see cref="PixelBarCommand.Display"/>).</summary>
public enum PixelBarLayout : byte
{
    Left = 0,
    Center = 1,
    Right = 2,
    Stretch = 3,
    ScrollLeftToRight = 4,
    ScrollRightToLeft = 5,
}

public enum PixelBarLightEffect : byte
{
    Breathing = 1,
    ColorTide = 2,
    Static = 3,
    Ripple = 4,
    Flow = 5,
    Dynamic = 6,
    Off = 7,
}

public enum PixelBarLightBrightness : byte
{
    Off = 0,
    Low = 25,
    Medium = 60,
    High = 100,
}

public static class PixelBarEnums
{
    /// <summary>Hardware RGB for the seven named text colours (used by the layout frame).</summary>
    public static (byte R, byte G, byte B) ToRgb(this PixelBarTextColor color) => color switch
    {
        PixelBarTextColor.White => (0xFF, 0xFF, 0xFF),
        PixelBarTextColor.Red => (0xFF, 0x00, 0x00),
        PixelBarTextColor.Green => (0x00, 0xFF, 0x00),
        PixelBarTextColor.Blue => (0x00, 0x00, 0xFF),
        PixelBarTextColor.Yellow => (0xFF, 0xFF, 0x00),
        PixelBarTextColor.Cyan => (0x00, 0xFF, 0xFF),
        PixelBarTextColor.Magenta => (0xFF, 0x00, 0xFF),
        _ => (0xFF, 0xFF, 0xFF),
    };

    public static (byte Scroll, byte Mode) ToWire(this PixelBarLayout layout) => layout switch
    {
        PixelBarLayout.Left => (0, 0),
        PixelBarLayout.Center => (0, 1),
        PixelBarLayout.Right => (0, 2),
        PixelBarLayout.Stretch => (0, 3),
        PixelBarLayout.ScrollLeftToRight => (1, 0),
        PixelBarLayout.ScrollRightToLeft => (1, 1),
        _ => (0, 0),
    };

    public static bool TryParse<T>(string text, out T value) where T : struct, Enum
    {
        foreach (var name in Enum.GetNames<T>())
        {
            if (string.Equals(name, text.Replace("-", "").Replace("_", ""), StringComparison.OrdinalIgnoreCase))
            {
                value = Enum.Parse<T>(name);
                return true;
            }
        }
        value = default;
        return false;
    }

    public static bool TryParseHexColor(string text, out (byte R, byte G, byte B) rgb)
    {
        rgb = default;
        var hex = text.Trim().TrimStart('#');
        if (hex.Length != 6) return false;
        foreach (char c in hex) if (!Uri.IsHexDigit(c)) return false;
        rgb = (Convert.ToByte(hex[..2], 16), Convert.ToByte(hex.Substring(2, 2), 16), Convert.ToByte(hex[4..], 16));
        return true;
    }
}
