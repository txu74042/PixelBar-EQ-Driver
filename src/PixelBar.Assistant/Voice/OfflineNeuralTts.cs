using System.Text;
using System.Text.RegularExpressions;
using NAudio.Wave;
using SherpaOnnx;

namespace PixelBar.Assistant.Voice;

public enum TtsEngineKind
{
    Kokoro,
    Melo
}

public sealed record VoiceProfile(string Id, string DisplayName, TtsEngineKind Engine, int SpeakerId, string Tagline);

/// <summary>
/// 100% offline multi-voice neural Chinese + English TTS powered by Sherpa-ONNX:
///   - Kokoro v1.1-zh INT8 (103 speakers: 55 Chinese female + 45 Chinese male + English)
///   - MeloTTS ZH+EN (classic ultra-fast bilingual female fallback)
/// Uses thread-safe NAudio WaveOutEvent (no Win32 message loop needed) so consecutive
/// multi-turn voice replies always play reliably on Halo PixelBar with instant barge-in.
/// </summary>
public sealed class OfflineNeuralTts : IDisposable
{
    public static readonly VoiceProfile[] AvailableVoices =
    {
        new("kokoro:zf_warm",      "晓柔 · 温柔女声", TtsEngineKind.Kokoro, 3,  "柔和自然女声"),
        new("kokoro:zf_clear",     "晓清 · 清脆女声", TtsEngineKind.Kokoro, 12, "清晰明快女声"),
        new("kokoro:zf_sweet",     "晓甜 · 灵动女声", TtsEngineKind.Kokoro, 22, "活泼灵动女声"),
        new("kokoro:zf_calm",      "晓知 · 知性女声", TtsEngineKind.Kokoro, 38, "沉稳知性女声"),
        new("kokoro:zm_sunny",     "云希 · 阳光男声", TtsEngineKind.Kokoro, 58, "清澈年轻男声"),
        new("kokoro:zm_deep",      "云健 · 磁性男声", TtsEngineKind.Kokoro, 65, "低沉磁性男声"),
        new("kokoro:zm_broadcast", "云扬 · 播音男声", TtsEngineKind.Kokoro, 77, "稳重播音男声"),
        new("melo:default",        "小再经典 · 双语女声", TtsEngineKind.Melo, 0, "极速中英女声"),
    };

    private readonly string _modelsRoot;
    private readonly object _engineLock = new();
    private readonly object _playLock = new();
    private OfflineTts? _kokoroTts;
    private OfflineTts? _meloTts;
    private WaveOut? _activePlayer;
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    public string VoiceId { get; set; } = "kokoro:zf_warm";
    public float Speed { get; set; } = 1.05f;
    public float PlaybackVolume { get; set; } = 0.92f;

    public event Action<string>? PlaybackError;

    public string KokoroDirectory => Path.Combine(_modelsRoot, "kokoro-int8-multi-lang-v1_1");
    public string MeloDirectory => Path.Combine(_modelsRoot, "vits-melo-tts-zh_en");
    public bool KokoroAvailable => File.Exists(Path.Combine(KokoroDirectory, "model.int8.onnx"));
    public bool MeloAvailable => File.Exists(Path.Combine(MeloDirectory, "model.onnx"));
    public bool ModelAvailable => KokoroAvailable || MeloAvailable;

    public OfflineNeuralTts(string? modelsRoot = null)
    {
        _modelsRoot = modelsRoot ?? SherpaVoiceEngine.ResolveSherpaModelsDir();
    }

    public VoiceProfile ResolveProfile(string? voiceId = null)
    {
        string key = (voiceId ?? VoiceId ?? "").Trim();

        // Exact ID match
        foreach (var v in AvailableVoices)
        {
            if (string.Equals(v.Id, key, StringComparison.OrdinalIgnoreCase))
                return EnsureEngineAvailable(v);
        }

        // Natural-language / legacy alias match
        string lower = key.ToLowerInvariant();
        VoiceProfile picked = lower switch
        {
            var s when s.Contains("磁性") || s.Contains("云健") || s.Contains("低沉") || s.Contains("deep") || s.Contains("yunjian") => AvailableVoices[5],
            var s when s.Contains("播音") || s.Contains("云扬") || s.Contains("broadcast") || s.Contains("yunyang") => AvailableVoices[6],
            var s when s.Contains("男") || s.Contains("云希") || s.Contains("阳光") || s.Contains("sunny") || s.Contains("yunxi") => AvailableVoices[4],
            var s when s.Contains("清脆") || s.Contains("晓清") || s.Contains("clear") => AvailableVoices[1],
            var s when s.Contains("甜") || s.Contains("活泼") || s.Contains("灵动") || s.Contains("晓甜") || s.Contains("xiaoyi") => AvailableVoices[2],
            var s when s.Contains("知性") || s.Contains("沉稳") || s.Contains("晓知") || s.Contains("calm") => AvailableVoices[3],
            var s when s.Contains("经典") || s.Contains("melo") || s.Contains("双语") => AvailableVoices[7],
            _ => AvailableVoices[0]
        };

        return EnsureEngineAvailable(picked);
    }

    public VoiceProfile NextVoice()
    {
        var cur = ResolveProfile();
        var usable = AvailableVoices.Where(v => v.Engine == TtsEngineKind.Kokoro ? KokoroAvailable : MeloAvailable).ToArray();
        if (usable.Length == 0) return cur;
        int idx = Array.FindIndex(usable, v => v.Id == cur.Id);
        var next = usable[(idx + 1) % usable.Length];
        VoiceId = next.Id;
        return next;
    }

    private VoiceProfile EnsureEngineAvailable(VoiceProfile profile)
    {
        if (profile.Engine == TtsEngineKind.Kokoro && !KokoroAvailable && MeloAvailable)
            return AvailableVoices[^1];
        if (profile.Engine == TtsEngineKind.Melo && !MeloAvailable && KokoroAvailable)
            return AvailableVoices[0];
        return profile;
    }

    private OfflineTts EnsureEngine(TtsEngineKind kind)
    {
        lock (_engineLock)
        {
            if (kind == TtsEngineKind.Kokoro)
            {
                if (_kokoroTts is not null) return _kokoroTts;
                if (!KokoroAvailable)
                    throw new FileNotFoundException($"Kokoro multi-voice TTS model not found at {KokoroDirectory}");

                string dir = KokoroDirectory;
                var lexicons = new[] { "lexicon-us-en.txt", "lexicon-zh.txt" }
                    .Select(f => Path.Combine(dir, f))
                    .Where(File.Exists)
                    .ToArray();
                var fsts = new[] { "phone-zh.fst", "date-zh.fst", "number-zh.fst" }
                    .Select(f => Path.Combine(dir, f))
                    .Where(File.Exists)
                    .ToArray();

                var cfg = new OfflineTtsConfig();
                cfg.Model.Kokoro.Model = Path.Combine(dir, "model.int8.onnx");
                cfg.Model.Kokoro.Voices = Path.Combine(dir, "voices.bin");
                cfg.Model.Kokoro.Tokens = Path.Combine(dir, "tokens.txt");
                cfg.Model.Kokoro.DictDir = Path.Combine(dir, "dict");
                cfg.Model.Kokoro.Lexicon = string.Join(",", lexicons);
                cfg.Model.Kokoro.LengthScale = 1.0f;
                cfg.Model.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
                cfg.Model.Debug = 0;
                cfg.Model.Provider = "cpu";
                cfg.RuleFsts = string.Join(",", fsts);
                cfg.MaxNumSentences = 1;

                _kokoroTts = new OfflineTts(cfg);
                return _kokoroTts;
            }
            else
            {
                if (_meloTts is not null) return _meloTts;
                if (!MeloAvailable)
                    throw new FileNotFoundException($"MeloTTS model not found at {MeloDirectory}");

                string dir = MeloDirectory;
                var fsts = new[] { "phone.fst", "date.fst", "number.fst" }
                    .Select(f => Path.Combine(dir, f))
                    .Where(File.Exists)
                    .ToArray();

                var cfg = new OfflineTtsConfig();
                cfg.Model.Vits.Model = Path.Combine(dir, "model.onnx");
                cfg.Model.Vits.Lexicon = Path.Combine(dir, "lexicon.txt");
                cfg.Model.Vits.Tokens = Path.Combine(dir, "tokens.txt");
                cfg.Model.Vits.DictDir = Path.Combine(dir, "dict");
                cfg.Model.Vits.NoiseScale = 0.667f;
                cfg.Model.Vits.NoiseScaleW = 0.8f;
                cfg.Model.Vits.LengthScale = 1.0f;
                cfg.Model.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
                cfg.Model.Debug = 0;
                cfg.Model.Provider = "cpu";
                cfg.RuleFsts = string.Join(",", fsts);
                cfg.MaxNumSentences = 2;

                _meloTts = new OfflineTts(cfg);
                return _meloTts;
            }
        }
    }

    /// <summary>Synthesizes text offline into mono float PCM samples + sample rate.</summary>
    public (float[] Samples, int SampleRate) SynthesizeSamples(string text, float? speedOverride = null, string? voiceOverride = null)
    {
        string clean = CleanForSpeech(text);
        if (string.IsNullOrWhiteSpace(clean))
            return (Array.Empty<float>(), 24000);

        var profile = ResolveProfile(voiceOverride);
        var tts = EnsureEngine(profile.Engine);
        float speed = Math.Clamp(speedOverride ?? Speed, 0.75f, 1.45f);

        lock (_engineLock)
        {
            var audio = tts.Generate(clean, speed, speakerId: profile.SpeakerId);
            var samples = audio.Samples;
            int sr = audio.SampleRate > 0 ? audio.SampleRate : (profile.Engine == TtsEngineKind.Kokoro ? 24000 : 44100);
            if (samples is null || samples.Length == 0)
                return (Array.Empty<float>(), sr);

            var copy = new float[samples.Length];
            Array.Copy(samples, copy, samples.Length);
            ApplySoftEdges(copy, sr);
            return (copy, sr);
        }
    }

    /// <summary>Synthesizes and plays a short voice preview in the currently selected timbre.</summary>
    public Task<bool> PreviewCurrentVoiceAsync(CancellationToken cancellationToken = default)
    {
        var p = ResolveProfile();
        return SpeakAsync($"你好，我是小再，当前声线是{p.DisplayName.Split('·')[0].Trim()}，随时为你服务。", cancellationToken);
    }

    /// <summary>Synthesizes and plays text sentence-by-sentence with low latency and instant cancellation.</summary>
    public async Task<bool> SpeakAsync(string text, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(text) || !ModelAvailable) return false;

        Stop();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_playLock) _activeCts = linked;

        string cleaned = CleanForSpeech(text);
        var sentences = SplitSentences(cleaned);
        if (sentences.Count == 0) return false;

        bool spokeAny = false;
        try
        {
            float speed = Speed;
            string voice = VoiceId;

            // Pipeline: synthesize next sentence on background thread while playing current sentence
            Task<(float[] Samples, int SampleRate)>? nextSynth =
                Task.Run(() => SynthesizeSamples(sentences[0], speed, voice), linked.Token);

            for (int i = 0; i < sentences.Count && nextSynth is not null; i++)
            {
                var (samples, sr) = await nextSynth.ConfigureAwait(false);
                if (linked.IsCancellationRequested) break;

                nextSynth = (i + 1 < sentences.Count)
                    ? Task.Run(() => SynthesizeSamples(sentences[i + 1], speed, voice), linked.Token)
                    : null;

                if (samples.Length > 256)
                {
                    await PlayPcmAsync(samples, sr, linked.Token).ConfigureAwait(false);
                    spokeAny = true;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PlaybackError?.Invoke($"语音播报异常：{ex.Message}");
        }
        finally
        {
            lock (_playLock)
            {
                if (ReferenceEquals(_activeCts, linked)) _activeCts = null;
            }
            linked.Dispose();
        }
        return spokeAny;
    }

    public void Stop()
    {
        lock (_playLock)
        {
            try { _activeCts?.Cancel(); } catch { }
            try { _activePlayer?.Stop(); } catch { }
        }
    }

    private async Task PlayPcmAsync(float[] samples, int sampleRate, CancellationToken ct)
    {
        byte[] pcm16 = FloatToPcm16Bytes(samples);
        double durationSec = (double)samples.Length / Math.Max(8000, sampleRate);

        using var ms = new MemoryStream(pcm16);
        using var raw = new RawSourceWaveStream(ms, new WaveFormat(sampleRate, 16, 1));
        using var waveOut = new WaveOut
        {
            Volume = Math.Clamp(PlaybackVolume, 0.05f, 1.0f)
        };

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        waveOut.PlaybackStopped += (_, args) =>
        {
            if (args.Exception is not null)
                tcs.TrySetException(args.Exception);
            else
                tcs.TrySetResult();
        };

        lock (_playLock) _activePlayer = waveOut;
        using var reg = ct.Register(() =>
        {
            try { waveOut.Stop(); } catch { }
            tcs.TrySetCanceled(ct);
        });

        try
        {
            waveOut.Init(raw);
            waveOut.Play();

            // Safety deadline so a device hot-unplug can never hang playback forever
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(durationSec + 4.0), ct)).ConfigureAwait(false);
            if (completed == tcs.Task)
                await tcs.Task.ConfigureAwait(false);
            else
                try { waveOut.Stop(); } catch { }
        }
        finally
        {
            lock (_playLock)
            {
                if (ReferenceEquals(_activePlayer, waveOut)) _activePlayer = null;
            }
        }
    }

    private static byte[] FloatToPcm16Bytes(float[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            float clamped = Math.Clamp(samples[i], -0.98f, 0.98f);
            short s16 = (short)Math.Round(clamped * 32767f);
            bytes[i * 2] = (byte)(s16 & 0xFF);
            bytes[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
        }
        return bytes;
    }

    private static void ApplySoftEdges(float[] samples, int sampleRate)
    {
        int fade = Math.Min(samples.Length / 4, Math.Max(1, sampleRate / 120)); // ~8 ms
        for (int i = 0; i < fade; i++)
        {
            float g = (float)i / fade;
            samples[i] *= g;
            samples[samples.Length - 1 - i] *= g;
        }
    }

    public static string CleanForSpeech(string text, int maxChars = 240)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = Regex.Replace(text, @"```[\s\S]*?```", "");
        s = Regex.Replace(s, @"\|[^\r\n]*\|", "");
        s = Regex.Replace(s, @"\[([^\]]+)\]\([^\)]+\)", "$1"); // markdown links
        s = Regex.Replace(s, @"[\uD800-\uDFFF]", "");          // strip surrogate-pair emojis
        s = s.Replace("**", "").Replace("__", "").Replace("`", "").Replace("#", "").Replace("•", "")
             .Replace("✅", "").Replace("⚠️", "").Replace("🎉", "").Replace("⚙", "").Replace("🎤", "")
             .Replace("⏰", "").Replace("—", "，").Replace("～", "到").Replace("~", "到");
        s = Regex.Replace(s, @"\s*dB\b", "分贝", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"[\r\n]+", "，");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        s = s.Trim('，', ',', ' ');
        return s.Length <= maxChars ? s : s[..maxChars];
    }

    private static List<string> SplitSentences(string text)
    {
        var result = new List<string>();
        var parts = Regex.Split(text, @"(?<=[。！？!?；;])");
        var current = new StringBuilder();
        foreach (var raw in parts)
        {
            string p = raw.Trim();
            if (p.Length == 0) continue;
            if (current.Length + p.Length > 55 && current.Length > 0)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            current.Append(p);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        lock (_engineLock)
        {
            _kokoroTts?.Dispose();
            _kokoroTts = null;
            _meloTts?.Dispose();
            _meloTts = null;
        }
    }
}
