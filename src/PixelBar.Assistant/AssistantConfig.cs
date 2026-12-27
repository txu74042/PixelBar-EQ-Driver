using System.Text.Json;
using PixelBar.Driver.Audio;

namespace PixelBar.Assistant;

/// <summary>
/// Configuration for the Halo PixelBar AI Tuning &amp; Smart-Speaker Voice Assistant.
/// Reuses existing config/voice.json + config/secrets.local.json + DEEPSEEK_API_KEY seamlessly.
/// </summary>
public sealed class AssistantConfig
{
    public string LlmBaseUrl { get; set; } = "https://api.deepseek.com";
    public string LlmModel { get; set; } = "deepseek-chat";
    public string LlmApiKeyEnv { get; set; } = "DEEPSEEK_API_KEY";
    public int LlmTimeoutSeconds { get; set; } = 35;
    public bool SyncScreenOnAiAction { get; set; } = true;

    // Smart-speaker voice settings
    public bool VoiceWakeEnabled { get; set; } = false;
    public bool SpeakVoiceReplies { get; set; } = true;
    public string TtsVoice { get; set; } = "kokoro:zf_warm";
    public float TtsSpeed { get; set; } = 1.05f;
    public float MicGain { get; set; } = 2.6f;
    public string Theme { get; set; } = "dark";
    public string LyricsFlow { get; set; } = "Auto";
    public string LyricsTransition { get; set; } = "Fade";
    public string LyricsColor { get; set; } = "Cyan";
    public double LyricsOffsetSec { get; set; } = 0.0;
    public bool AutoGenreEqEnabled { get; set; } = false;

    public string ConfigDirectory { get; private set; } = "";
    public string? ApiKey { get; private set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);

    public static AssistantConfig Load(string? configDir = null)
    {
        string dir = configDir ?? ApoStateClient.ResolveDefaultConfigDir();
        var cfg = new AssistantConfig { ConfigDirectory = dir };

        string primary = Path.Combine(dir, "assistant.json");
        string fallback = Path.Combine(dir, "voice.json");
        string? source = File.Exists(primary) ? primary : (File.Exists(fallback) ? fallback : null);

        if (source is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(source));
                var root = doc.RootElement;
                if (root.TryGetProperty("llmBaseUrl", out var url) && !string.IsNullOrWhiteSpace(url.GetString()))
                    cfg.LlmBaseUrl = url.GetString()!;
                if (root.TryGetProperty("llmModel", out var model) && !string.IsNullOrWhiteSpace(model.GetString()))
                    cfg.LlmModel = model.GetString()!;
                if (root.TryGetProperty("llmApiKeyEnv", out var env) && !string.IsNullOrWhiteSpace(env.GetString()))
                    cfg.LlmApiKeyEnv = env.GetString()!;
                if (root.TryGetProperty("llmTimeoutSeconds", out var to) && to.TryGetInt32(out int sec))
                    cfg.LlmTimeoutSeconds = Math.Clamp(sec, 5, 120);
                if (root.TryGetProperty("syncScreenOnAiAction", out var sync) && sync.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    cfg.SyncScreenOnAiAction = sync.GetBoolean();
                if (root.TryGetProperty("voiceWakeEnabled", out var vw) && vw.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    cfg.VoiceWakeEnabled = vw.GetBoolean();
                if (root.TryGetProperty("speakVoiceReplies", out var sv) && sv.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    cfg.SpeakVoiceReplies = sv.GetBoolean();
                if (root.TryGetProperty("ttsVoice", out var tv) && !string.IsNullOrWhiteSpace(tv.GetString()))
                    cfg.TtsVoice = tv.GetString()!;
                if (root.TryGetProperty("ttsSpeed", out var ts) && ts.TryGetDouble(out double spd))
                    cfg.TtsSpeed = (float)Math.Clamp(spd, 0.75, 1.45);
                if (root.TryGetProperty("micGain", out var mg) && mg.TryGetDouble(out double g))
                    cfg.MicGain = (float)Math.Clamp(g, 0.5, 8.0);
                if (root.TryGetProperty("theme", out var th) && !string.IsNullOrWhiteSpace(th.GetString()))
                    cfg.Theme = th.GetString()!.Trim().ToLowerInvariant();
                if (root.TryGetProperty("lyricsFlow", out var lf) && !string.IsNullOrWhiteSpace(lf.GetString()))
                    cfg.LyricsFlow = lf.GetString()!.Trim();
                if (root.TryGetProperty("lyricsTransition", out var lt) && !string.IsNullOrWhiteSpace(lt.GetString()))
                    cfg.LyricsTransition = lt.GetString()!.Trim();
                if (root.TryGetProperty("lyricsColor", out var lc) && !string.IsNullOrWhiteSpace(lc.GetString()))
                    cfg.LyricsColor = lc.GetString()!.Trim();
                if (root.TryGetProperty("lyricsOffsetSec", out var lo) && lo.TryGetDouble(out double loVal))
                    cfg.LyricsOffsetSec = Math.Clamp(loVal, -3.0, 3.0);
                if (root.TryGetProperty("autoGenreEqEnabled", out var age) && age.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    cfg.AutoGenreEqEnabled = age.GetBoolean();
            }
            catch { }
        }

        cfg.ApiKey = ResolveApiKey(dir, cfg.LlmApiKeyEnv);
        return cfg;
    }

    public void SaveSettings(string? baseUrl = null, string? model = null, string? newApiKey = null)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl)) LlmBaseUrl = baseUrl.Trim();
        if (!string.IsNullOrWhiteSpace(model)) LlmModel = model.Trim();
        Directory.CreateDirectory(ConfigDirectory);

        string path = Path.Combine(ConfigDirectory, "assistant.json");
        var payload = new
        {
            llmBaseUrl = LlmBaseUrl,
            llmModel = LlmModel,
            llmApiKeyEnv = LlmApiKeyEnv,
            llmTimeoutSeconds = LlmTimeoutSeconds,
            syncScreenOnAiAction = SyncScreenOnAiAction,
            voiceWakeEnabled = VoiceWakeEnabled,
            speakVoiceReplies = SpeakVoiceReplies,
            ttsVoice = TtsVoice,
            ttsSpeed = TtsSpeed,
            micGain = MicGain,
            theme = Theme,
            lyricsFlow = LyricsFlow,
            lyricsTransition = LyricsTransition,
            lyricsColor = LyricsColor,
            lyricsOffsetSec = LyricsOffsetSec,
            autoGenreEqEnabled = AutoGenreEqEnabled
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));

        if (!string.IsNullOrWhiteSpace(newApiKey))
        {
            ApiKey = newApiKey.Trim();
            string secretsPath = Path.Combine(ConfigDirectory, "secrets.local.json");
            File.WriteAllText(secretsPath,
                JsonSerializer.Serialize(new { deepseekApiKey = ApiKey }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static string? ResolveApiKey(string configDir, string envName)
    {
        string? envVal = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(envVal)) return envVal.Trim();

        string secretsPath = Path.Combine(configDir, "secrets.local.json");
        if (File.Exists(secretsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(secretsPath));
                foreach (string prop in new[] { "deepseekApiKey", "apiKey", "llmApiKey" })
                {
                    if (doc.RootElement.TryGetProperty(prop, out var val) && !string.IsNullOrWhiteSpace(val.GetString()))
                        return val.GetString()!.Trim();
                }
            }
            catch { }
        }

        return null;
    }
}
