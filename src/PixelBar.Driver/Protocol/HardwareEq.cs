namespace PixelBar.Driver.Protocol;

/// <summary>
/// One band of the Halo PixelBar's native Jieli 6-band hardware DSP EQ (commands 0x43 / 0x44 / 0x45).
/// Firmware valid raw gain range: 0x00..0x0C (center 0x06 = 0 dB, step range -6..+6).
/// </summary>
public sealed record HardwareEqBand(byte Index, ushort FrequencyHz, int GainStep)
{
    public const int MinStep = -6;
    public const int MaxStep = 6;
    public const byte CenterRaw = 0x06;
    public const byte MaxRaw = 0x0C;

    public static readonly ushort[] DefaultFrequencies = { 62, 250, 1000, 4000, 8000, 16000 };

    public byte RawGain => (byte)Math.Clamp(GainStep + CenterRaw, 0, MaxRaw);

    public static int RawToStep(byte raw) => Math.Clamp(raw, (byte)0, MaxRaw) - CenterRaw;

    /// <summary>4-byte payload for HID command 0x44: [bandIndex, freqHi, freqLo, rawGain].</summary>
    public byte[] ToWirePayload() => new[]
    {
        Index,
        (byte)(FrequencyHz >> 8),
        (byte)(FrequencyHz & 0xFF),
        RawGain
    };
}

/// <summary>Snapshot of all 6 hardware DSP EQ bands read from command 0x43 or 0x45.</summary>
public sealed record HardwareEqState(byte HeaderFlag, IReadOnlyList<HardwareEqBand> Bands)
{
    public static HardwareEqState CreateFlat()
    {
        var bands = new HardwareEqBand[HardwareEqBand.DefaultFrequencies.Length];
        for (int i = 0; i < bands.Length; i++)
            bands[i] = new HardwareEqBand((byte)i, HardwareEqBand.DefaultFrequencies[i], 0);
        return new HardwareEqState(0x02, bands);
    }

    /// <summary>
    /// Parses a 0x43 response: [flag(0x02), count(0x06), band0(4B)...band5(4B)] (26 bytes),
    /// or a 0x45 reset response: [band0(4B)...band5(4B)] (24 bytes).
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> payload, out HardwareEqState? state)
    {
        state = null;
        if (payload.Length >= 26 && payload[1] >= 1 && payload[1] <= 10)
        {
            byte flag = payload[0];
            int count = payload[1];
            if (payload.Length < 2 + count * 4) return false;
            var bands = ParseBands(payload.Slice(2, count * 4), count);
            state = new HardwareEqState(flag, bands);
            return true;
        }

        if (payload.Length == 24 && payload[0] == 0x00)
        {
            var bands = ParseBands(payload, 6);
            state = new HardwareEqState(0x02, bands);
            return true;
        }

        return false;
    }

    private static List<HardwareEqBand> ParseBands(ReadOnlySpan<byte> data, int count)
    {
        var bands = new List<HardwareEqBand>(count);
        for (int i = 0; i < count; i++)
        {
            int off = i * 4;
            byte idx = data[off];
            ushort freq = (ushort)((data[off + 1] << 8) | data[off + 2]);
            byte raw = data[off + 3];
            // Fallback to default frequency if firmware slot was uninitialized (0 Hz)
            if (freq == 0 && i < HardwareEqBand.DefaultFrequencies.Length)
                freq = HardwareEqBand.DefaultFrequencies[i];
            bands.Add(new HardwareEqBand(idx == 0 && i > 0 ? (byte)i : idx, freq, HardwareEqBand.RawToStep(raw)));
        }
        return bands;
    }

    public string Summary()
        => string.Join("  ", Bands.Select(b => $"{FormatFreq(b.FrequencyHz)}:{(b.GainStep >= 0 ? "+" : "")}{b.GainStep}"));

    private static string FormatFreq(ushort hz) => hz >= 1000 ? $"{hz / 1000.0:0.#}k" : $"{hz}Hz";
}
