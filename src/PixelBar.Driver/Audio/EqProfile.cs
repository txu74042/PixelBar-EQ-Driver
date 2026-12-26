using System.Text.Json.Serialization;
using PixelBar.Driver.Protocol;

namespace PixelBar.Driver.Audio;

public enum EqFilterType : uint
{
    Peaking = 0,
    LowShelf = 1,
    HighShelf = 2,
    LowPass = 3,
    HighPass = 4,
}

public sealed class EqBand
{
    public EqFilterType FilterType { get; set; } = EqFilterType.Peaking;
    public bool Enabled { get; set; } = true;
    public float FrequencyHz { get; set; } = 1000f;
    public float GainDb { get; set; } = 0f;
    public float Q { get; set; } = 1.41421356f;

    public EqBand Clone() => new()
    {
        FilterType = FilterType,
        Enabled = Enabled,
        FrequencyHz = FrequencyHz,
        GainDb = GainDb,
        Q = Q
    };
}

/// <summary>Complete 10-band (up to 16-band) parametric/graphic EQ configuration for the APO DSP and UI.</summary>
public sealed class EqProfile
{
    public static readonly float[] Standard10BandFrequencies =
    {
        32f, 64f, 125f, 250f, 500f, 1000f, 2000f, 4000f, 8000f, 16000f
    };

    public string Name { get; set; } = "Flat";
    public string Description { get; set; } = "原声平直";
    public bool Enabled { get; set; } = true;
    public bool LimiterEnabled { get; set; } = true;
    public float PreampDb { get; set; } = 0f;
    public bool SyncHardwareEq { get; set; } = false;
    public List<EqBand> Bands { get; set; } = CreateDefaultBands();

    public static List<EqBand> CreateDefaultBands(params float[] gainsDb)
    {
        var list = new List<EqBand>(Standard10BandFrequencies.Length);
        for (int i = 0; i < Standard10BandFrequencies.Length; i++)
        {
            list.Add(new EqBand
            {
                FilterType = EqFilterType.Peaking,
                Enabled = true,
                FrequencyHz = Standard10BandFrequencies[i],
                GainDb = i < gainsDb.Length ? Math.Clamp(gainsDb[i], -12f, 12f) : 0f,
                Q = 1.41421356f
            });
        }
        return list;
    }

    public EqProfile Clone() => new()
    {
        Name = Name,
        Description = Description,
        Enabled = Enabled,
        LimiterEnabled = LimiterEnabled,
        PreampDb = PreampDb,
        SyncHardwareEq = SyncHardwareEq,
        Bands = Bands.Select(b => b.Clone()).ToList()
    };

    /// <summary>Auto-calculates safe negative preamp headroom to prevent clipping when bands are boosted.</summary>
    public void ApplyAutoPreamp()
    {
        double peak = 0.0;
        for (double f = 20.0; f <= 20000.0; f *= 1.08)
        {
            double m = EvaluateMagnitudeDb(f, 48000.0, includePreamp: false);
            if (m > peak) peak = m;
        }
        PreampDb = peak > 0.5 ? (float)Math.Round(-Math.Min(peak, 12.0), 1) : 0f;
    }

    /// <summary>
    /// Evaluates exact RBJ biquad composite frequency response in dB (mirrors C++ biquad_dsp.h).
    /// </summary>
    public double EvaluateMagnitudeDb(double freqHz, double sampleRate = 48000.0, bool includePreamp = true)
    {
        if (!Enabled || freqHz <= 0 || sampleRate <= 0) return 0.0;

        double preampLinear = includePreamp ? Math.Pow(10.0, Math.Clamp(PreampDb, -18f, 12f) / 20.0) : 1.0;
        double totalMagSq = preampLinear * preampLinear;

        double w = 2.0 * Math.PI * freqHz / sampleRate;
        double cosW = Math.Cos(w);
        double cos2W = Math.Cos(2.0 * w);
        double sinW = Math.Sin(w);
        double sin2W = Math.Sin(2.0 * w);

        foreach (var band in Bands)
        {
            if (!band.Enabled) continue;
            if ((band.FilterType is EqFilterType.Peaking or EqFilterType.LowShelf or EqFilterType.HighShelf)
                && Math.Abs(band.GainDb) < 0.02f)
                continue;

            double gain = Math.Clamp(band.GainDb, -18.0, 18.0);
            double q = Math.Clamp(band.Q, 0.15, 16.0);
            double f0 = Math.Clamp(band.FrequencyHz, 15.0, sampleRate * 0.48);

            double w0 = 2.0 * Math.PI * f0 / sampleRate;
            double cw0 = Math.Cos(w0);
            double sw0 = Math.Sin(w0);
            double alpha = sw0 / (2.0 * q);
            double A = Math.Pow(10.0, gain / 40.0);

            double b0 = 1, b1 = 0, b2 = 0, a0 = 1, a1 = 0, a2 = 0;
            switch (band.FilterType)
            {
                case EqFilterType.Peaking:
                    b0 = 1 + alpha * A; b1 = -2 * cw0; b2 = 1 - alpha * A;
                    a0 = 1 + alpha / A; a1 = -2 * cw0; a2 = 1 - alpha / A;
                    break;
                case EqFilterType.LowShelf:
                {
                    double t = 2 * Math.Sqrt(A) * alpha;
                    b0 = A * ((A + 1) - (A - 1) * cw0 + t);
                    b1 = 2 * A * ((A - 1) - (A + 1) * cw0);
                    b2 = A * ((A + 1) - (A - 1) * cw0 - t);
                    a0 = (A + 1) + (A - 1) * cw0 + t;
                    a1 = -2 * ((A - 1) + (A + 1) * cw0);
                    a2 = (A + 1) + (A - 1) * cw0 - t;
                    break;
                }
                case EqFilterType.HighShelf:
                {
                    double t = 2 * Math.Sqrt(A) * alpha;
                    b0 = A * ((A + 1) + (A - 1) * cw0 + t);
                    b1 = -2 * A * ((A - 1) + (A + 1) * cw0);
                    b2 = A * ((A + 1) + (A - 1) * cw0 - t);
                    a0 = (A + 1) - (A - 1) * cw0 + t;
                    a1 = 2 * ((A - 1) - (A + 1) * cw0);
                    a2 = (A + 1) - (A - 1) * cw0 - t;
                    break;
                }
                case EqFilterType.LowPass:
                    b0 = (1 - cw0) * 0.5; b1 = 1 - cw0; b2 = (1 - cw0) * 0.5;
                    a0 = 1 + alpha; a1 = -2 * cw0; a2 = 1 - alpha;
                    break;
                case EqFilterType.HighPass:
                    b0 = (1 + cw0) * 0.5; b1 = -(1 + cw0); b2 = (1 + cw0) * 0.5;
                    a0 = 1 + alpha; a1 = -2 * cw0; a2 = 1 - alpha;
                    break;
            }

            if (Math.Abs(a0) < 1e-12) continue;
            b0 /= a0; b1 /= a0; b2 /= a0; a1 /= a0; a2 /= a0;

            double numRe = b0 + b1 * cosW + b2 * cos2W;
            double numIm = -(b1 * sinW + b2 * sin2W);
            double denRe = 1.0 + a1 * cosW + a2 * cos2W;
            double denIm = -(a1 * sinW + a2 * sin2W);
            double denSq = denRe * denRe + denIm * denIm;
            if (denSq > 1e-18)
                totalMagSq *= (numRe * numRe + numIm * numIm) / denSq;
        }

        return totalMagSq < 1e-18 ? -180.0 : 10.0 * Math.Log10(totalMagSq);
    }

    /// <summary>
    /// Projects this 10-band curve onto Halo PixelBar's 6 native hardware DSP frequencies
    /// (62, 250, 1000, 4000, 8000, 16000 Hz) clamped to [-6..+6].
    /// </summary>
    public int[] ProjectToHardware6Bands()
    {
        var steps = new int[6];
        if (!Enabled) return steps;
        for (int i = 0; i < 6; i++)
        {
            double db = EvaluateMagnitudeDb(HardwareEqBand.DefaultFrequencies[i], 48000.0, includePreamp: false);
            // Scale smoothly into [-6..+6] hardware range
            steps[i] = Math.Clamp((int)Math.Round(db * 0.5), HardwareEqBand.MinStep, HardwareEqBand.MaxStep);
        }
        return steps;
    }

    public string FormatBandsCompact()
        => string.Join(", ", Bands.Select(b =>
            $"{(b.FrequencyHz >= 1000 ? $"{b.FrequencyHz / 1000f:0.#}k" : $"{b.FrequencyHz:0}")}:{(b.GainDb >= 0 ? "+" : "")}{b.GainDb:0.#}dB"));
}

/// <summary>Built-in EQ presets tuned for the Halo PixelBar desktop soundbar.</summary>
public static class EqPresets
{
    public static IReadOnlyList<EqProfile> BuiltIns { get; } = new[]
    {
        Make("flat", "原声平直", "所有频段 0 dB，无音染",
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, preamp: 0),

        Make("clear-desk", "桌面去闷通透", "削减桌面反射 125–250Hz 浑浊感，提升人声与高频空气感",
            -1.0f, -1.5f, -3.5f, -2.5f, 0.0f, 1.0f, 2.0f, 2.5f, 2.0f, 1.5f, preamp: -2.0f),

        Make("music-hifi", "音乐 Hi-Fi", "微 V 型曲线，弹性低频配合细腻高频解析",
            2.5f, 3.0f, 1.0f, -1.0f, -0.5f, 0.5f, 1.5f, 2.5f, 3.0f, 2.0f, preamp: -3.0f),

        Make("bass-boost", "重低音律动", "强化 32–125Hz 下潜与量感，适合电子/嘻哈",
            5.0f, 6.0f, 4.0f, 1.0f, -1.0f, 0.0f, 1.0f, 1.5f, 1.0f, 0.5f, preamp: -5.5f),

        Make("vocal", "清澈人声", "突出 1k–4kHz 嘴型与气息，适合播客、网课、抒情歌曲",
            -2.0f, -1.5f, -1.0f, -0.5f, 1.5f, 3.0f, 3.5f, 2.5f, 1.0f, 0.0f, preamp: -3.5f),

        Make("fps-game", "FPS 听声辨位", "压低爆炸轰鸣，锐化 2k–8kHz 脚步声与换弹声定位",
            -4.0f, -3.0f, -2.0f, -1.0f, 0.5f, 1.5f, 4.0f, 5.0f, 4.5f, 2.0f, preamp: -4.5f),

        Make("movie", "电影院沉浸", "丰厚低频氛围 + 清晰对白中频 + 宽广高频细节",
            4.0f, 4.5f, 2.0f, -1.0f, 0.5f, 2.0f, 2.5f, 1.5f, 2.5f, 2.0f, preamp: -4.5f),

        Make("late-night", "深夜防扰民", "大幅衰减低频共振防穿墙，保持小音量下清晰对白",
            -8.0f, -7.0f, -4.5f, -1.5f, 1.0f, 2.5f, 3.0f, 1.5f, -0.5f, -1.5f, preamp: -2.5f),

        Make("acoustic", "轻音乐 / 爵士", "温润中低频搭配自然延展高频，久听不累",
            1.5f, 2.0f, 1.5f, 0.5f, 0.0f, 1.0f, 1.5f, 2.0f, 2.5f, 1.5f, preamp: -2.5f),
    };

    private static EqProfile Make(string name, string desc, string detail,
        float b32, float b64, float b125, float b250, float b500,
        float b1k, float b2k, float b4k, float b8k, float b16k, float preamp)
        => new()
        {
            Name = name,
            Description = $"{desc} — {detail}",
            Enabled = true,
            LimiterEnabled = true,
            PreampDb = preamp,
            SyncHardwareEq = false,
            Bands = EqProfile.CreateDefaultBands(b32, b64, b125, b250, b500, b1k, b2k, b4k, b8k, b16k)
        };

    public static EqProfile? FindByName(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string q = query.Trim().ToLowerInvariant();

        // Direct key match
        var exact = BuiltIns.FirstOrDefault(p => p.Name.Equals(q, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact.Clone();

        // Friendly Chinese/English alias match
        string? mapped = q switch
        {
            "平直" or "默认" or "还原" or "重置" or "原声" or "reset" or "default" => "flat",
            "清爽" or "去闷" or "通透" or "桌面" or "clear" => "clear-desk",
            "音乐" or "听歌" or "hifi" or "music" => "music-hifi",
            "低音" or "重低音" or "电音" or "摇滚" or "bass" => "bass-boost",
            "人声" or "播客" or "语音" or "声乐" or "vocal" => "vocal",
            "游戏" or "fps" or "吃鸡" or "瓦罗兰特" or "cs" or "脚步" or "game" => "fps-game",
            "电影" or "影院" or "观影" or "追剧" or "movie" or "cinema" => "movie",
            "深夜" or "夜间" or "晚上" or "安静" or "night" => "late-night",
            "轻音乐" or "爵士" or "古典" or "原声吉他" or "jazz" or "acoustic" => "acoustic",
            _ => null
        };

        if (mapped is not null)
            return BuiltIns.First(p => p.Name == mapped).Clone();

        return BuiltIns.FirstOrDefault(p =>
            p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            p.Description.Contains(q, StringComparison.OrdinalIgnoreCase))?.Clone();
    }
}
