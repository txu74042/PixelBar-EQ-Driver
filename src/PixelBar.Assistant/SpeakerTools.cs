using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using PixelBar.Driver;
using PixelBar.Driver.Audio;
using PixelBar.Driver.Protocol;

namespace PixelBar.Assistant;

public sealed record ToolExecutionEvent(string ToolName, string ArgumentsSummary, string ResultSummary, bool Success);

/// <summary>
/// 12 OpenAI Function Calling tools for Halo PixelBar Smart Speaker:
///   EQ (APO 10-band, presets, tonal, HW 6-band) + Volume + Abyss-Mirror Light + Pixel Screen
///   + Media Playback Control + Countdown/Pomodoro Timer + Local Clock/Date.
/// </summary>
public sealed class SpeakerTools : IDisposable
{
    private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
    private const byte VK_MEDIA_PREV_TRACK = 0xB1;
    private const byte VK_MEDIA_STOP = 0xB2;
    private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private readonly SpeakerController _controller;
    private CancellationTokenSource? _timerCts;
    private DateTime? _timerEndsAt;
    private string _timerLabel = "";

    public bool HasActiveTimer => _timerEndsAt.HasValue && _timerEndsAt.Value > DateTime.Now;
    public event Action<string>? TimerCompleted;
    public Func<string, (string VoiceId, string DisplayName)>? VoiceProfileChangeHandler { get; set; }

    public SpeakerTools(SpeakerController controller) => _controller = controller;

    /// <summary>JSON schema array passed in the OpenAI Chat Completions `tools` field.</summary>
    public static readonly object[] ToolSchemas =
    {
        MakeTool("get_speaker_status",
            "读取花再 Halo PixelBar 当前状态：硬件连接、音量(0-16)、软件 10 段 APO EQ 曲线及 Windows APO 驱动运行状态。",
            new { type = "object", properties = new { } }),

        MakeTool("apply_eq_preset",
            "应用一个内置或自定义的音效预设。可选内置预设: flat(原声平直), clear-desk(桌面去闷通透), music-hifi(音乐Hi-Fi), bass-boost(重低音), vocal(清澈人声), fps-game(FPS听声辨位), movie(电影院), late-night(深夜防扰民), acoustic(轻音乐/爵士)。",
            new
            {
                type = "object",
                properties = new
                {
                    preset = new { type = "string", description = "预设名称，如 fps-game, clear-desk, movie, vocal, bass-boost, late-night, music-hifi, flat" }
                },
                required = new[] { "preset" }
            }),

        MakeTool("set_software_eq",
            "精确设置 10 段参量/图示 EQ（32, 64, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 Hz），每段增益范围 -12 到 +12 dB，并自动计算安全前级衰减防破音。",
            new
            {
                type = "object",
                properties = new
                {
                    name = new { type = "string", description = "本次调音名称" },
                    description = new { type = "string", description = "简短调音说明" },
                    gains_db = new
                    {
                        type = "array",
                        items = new { type = "number" },
                        description = "长度必须为 10 的数组，依次对应 32Hz..16kHz 的增益 dB (-12..12)"
                    },
                    enabled = new { type = "boolean", description = "是否启用 EQ（false 为直通旁路）" }
                },
                required = new[] { "gains_db" }
            }),

        MakeTool("adjust_eq_tonal",
            "在当前 EQ 基础上做相对音色微调（例如低音减一点、人声突出一点、高频柔和一点），单位 dB，范围 -6 到 +6。",
            new
            {
                type = "object",
                properties = new
                {
                    bass_delta_db = new { type = "number", description = "低频 (32-125Hz) 相对变化 dB" },
                    low_mid_delta_db = new { type = "number", description = "中低频 (125-500Hz) 相对变化 dB" },
                    vocal_mid_delta_db = new { type = "number", description = "人声中频 (1k-4kHz) 相对变化 dB" },
                    treble_delta_db = new { type = "number", description = "高频 (4k-16kHz) 相对变化 dB" }
                }
            }),

        MakeTool("set_volume",
            "设置 Halo PixelBar 硬件音量。支持绝对值 (0-16) 或相对增减 (delta)。",
            new
            {
                type = "object",
                properties = new
                {
                    level = new { type = "integer", description = "绝对音量 0-16（0 为静音）" },
                    delta = new { type = "integer", description = "相对变化量，如 +2 或 -2" }
                }
            }),

        MakeTool("set_ambient_light",
            "设置或关闭音箱深渊镜氛围灯颜色、灯效、亮度与速度。",
            new
            {
                type = "object",
                properties = new
                {
                    effect = new { type = "string", description = "breathing, color-tide, static, ripple, flow, dynamic, off(关灯)" },
                    color_hex = new { type = "string", description = "RGB 十六进制颜色，例如 #FF8C42, #5E8BFF, #F0B4C8" },
                    brightness = new { type = "string", description = "off, low, medium, high" },
                    speed = new { type = "integer", description = "速度 1-10" }
                }
            }),

        MakeTool("set_scene",
            "切换像素点阵屏内置场景：clock(时钟), game(游戏), work(工作), read(阅读), cats(猫), dogs(狗), memes(表情), cyber(赛博), waves(海浪)。",
            new
            {
                type = "object",
                properties = new
                {
                    scene = new { type = "string", description = "场景名" }
                },
                required = new[] { "scene" }
            }),

        MakeTool("set_screen_text",
            "在像素点阵屏显示短 ASCII 英文/数字/颜文字（如 'EQ:GAME', 'HI-FI', '^_^'），尽量不超过 12 个字符。",
            new
            {
                type = "object",
                properties = new
                {
                    text = new { type = "string", description = "短 ASCII 文字或颜文字" },
                    color = new { type = "string", description = "white, red, green, blue, yellow, cyan, magenta" },
                    layout = new { type = "string", description = "left, center, right, stretch, scroll-left-to-right, scroll-right-to-left" }
                },
                required = new[] { "text" }
            }),

        MakeTool("media_control",
            "控制电脑正在播放的音乐或视频（网易云、QQ音乐、B站、浏览器、Spotify 等）：暂停/继续播放、下一首、上一首、停止。",
            new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", description = "play_pause, next, previous, stop" }
                },
                required = new[] { "action" }
            }),

        MakeTool("set_timer",
            "设置倒计时提醒或番茄钟，到点会响铃并语音播报提醒，倒计时期间还会在像素点阵屏显示剩余时间；或取消当前倒计时。",
            new
            {
                type = "object",
                properties = new
                {
                    minutes = new { type = "number", description = "倒计时分钟数，例如 5 或 25" },
                    seconds = new { type = "integer", description = "附加秒数，例如 30" },
                    label = new { type = "string", description = "提醒名称，例如 番茄钟、泡面、休息" },
                    cancel = new { type = "boolean", description = "设为 true 取消当前倒计时" }
                }
            }),

        MakeTool("get_time_and_date",
            "获取当前电脑准确的本地时间、日期和星期几。",
            new { type = "object", properties = new { } }),

        MakeTool("set_voice_profile",
            "切换小再的语音播报声线（女声/男声/不同音色）。支持：温柔女声(kokoro:zf_warm)、清脆女声(kokoro:zf_clear)、灵动女声(kokoro:zf_sweet)、知性女声(kokoro:zf_calm)、阳光男声(kokoro:zm_sunny)、磁性男声(kokoro:zm_deep)、播音男声(kokoro:zm_broadcast)、经典女声(melo:default)，或填 next 切到下一个声线。",
            new
            {
                type = "object",
                properties = new
                {
                    voice = new { type = "string", description = "目标声线名称或ID，如 阳光男声、磁性男声、温柔女声、清脆女声、next" }
                },
                required = new[] { "voice" }
            }),
    };

    private static object MakeTool(string name, string description, object parameters) => new
    {
        type = "function",
        function = new { name, description, parameters }
    };

    public (string JsonResult, ToolExecutionEvent Event) Execute(string toolName, string argumentsJson)
    {
        try
        {
            using var doc = string.IsNullOrWhiteSpace(argumentsJson)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(argumentsJson);
            var args = doc.RootElement;

            return toolName switch
            {
                "get_speaker_status" => ExecGetStatus(),
                "apply_eq_preset" => ExecApplyPreset(args),
                "set_software_eq" => ExecSetSoftwareEq(args),
                "adjust_eq_tonal" => ExecAdjustTonal(args),
                "set_volume" => ExecSetVolume(args),
                "set_ambient_light" => ExecSetAmbientLight(args),
                "set_scene" => ExecSetScene(args),
                "set_screen_text" => ExecSetScreenText(args),
                "media_control" => ExecMediaControl(args),
                "set_timer" => ExecSetTimer(args),
                "get_time_and_date" => ExecGetTimeAndDate(),
                "set_voice_profile" => ExecSetVoiceProfile(args),
                _ => Fail(toolName, argumentsJson, $"未知工具: {toolName}")
            };
        }
        catch (Exception ex)
        {
            return Fail(toolName, argumentsJson, ex.Message);
        }
    }

    private (string, ToolExecutionEvent) ExecGetStatus()
    {
        _controller.RefreshHardwareState();
        var apo = _controller.ApoClient.GetRuntimeStatus();
        var eq = _controller.CurrentEq;
        var hw = _controller.LastHardwareEq;

        var payload = new
        {
            hardwareConnected = _controller.IsHardwareConnected,
            product = _controller.HardwareProductName,
            volume = _controller.LastVolume,
            maxVolume = 16,
            activeTimer = HasActiveTimer ? $"{_timerLabel} 剩余 {(int)(_timerEndsAt!.Value - DateTime.Now).TotalSeconds} 秒" : null,
            apo = new
            {
                installed = apo.AttachedToPixelBar,
                live = apo.IsProcessingLive,
                sampleRate = apo.SampleRate,
                channels = apo.Channels,
                summary = apo.SummaryText
            },
            softwareEq = new
            {
                eq.Name,
                eq.Description,
                eq.Enabled,
                eq.PreampDb,
                eq.SyncHardwareEq,
                bands = eq.Bands.Select(b => new { hz = b.FrequencyHz, gainDb = b.GainDb }).ToArray()
            },
            hardwareEq6Band = hw.Bands.Select(b => new { index = b.Index, hz = b.FrequencyHz, step = b.GainStep }).ToArray()
        };

        string summary = $"音量={_controller.LastVolume?.ToString() ?? "未知"}/16, EQ={eq.Name}, APO={(apo.IsProcessingLive ? "运行中" : apo.AttachedToPixelBar ? "已挂载" : "未安装")}";
        return (JsonSerializer.Serialize(payload), new ToolExecutionEvent("get_speaker_status", "", summary, true));
    }

    private (string, ToolExecutionEvent) ExecApplyPreset(JsonElement args)
    {
        string presetName = args.TryGetProperty("preset", out var p) ? (p.GetString() ?? "flat") : "flat";
        var applied = _controller.ApplyPreset(presetName);
        if (applied is null)
            return Fail("apply_eq_preset", presetName, $"未找到预设 '{presetName}'");

        string msg = $"已切换到预设 {applied.Name}（{applied.Description.Split('—')[0].Trim()}）";
        return (JsonSerializer.Serialize(new { ok = true, preset = applied.Name, preampDb = applied.PreampDb, bands = applied.FormatBandsCompact() }),
            new ToolExecutionEvent("apply_eq_preset", presetName, msg, true));
    }

    private (string, ToolExecutionEvent) ExecSetSoftwareEq(JsonElement args)
    {
        var profile = _controller.CurrentEq.Clone();
        profile.Name = args.TryGetProperty("name", out var n) && !string.IsNullOrWhiteSpace(n.GetString()) ? n.GetString()! : "AI-Custom";
        if (args.TryGetProperty("description", out var d) && !string.IsNullOrWhiteSpace(d.GetString()))
            profile.Description = d.GetString()!;
        profile.Enabled = !args.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False;

        if (args.TryGetProperty("gains_db", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var item in arr.EnumerateArray())
            {
                if (i >= profile.Bands.Count) break;
                if (item.TryGetDouble(out double val))
                    profile.Bands[i].GainDb = (float)Math.Round(Math.Clamp(val, -12.0, 12.0), 1);
                i++;
            }
        }

        profile.ApplyAutoPreamp();
        uint rev = _controller.ApplySoftwareEq(profile);
        string summary = $"已应用 10 段 EQ「{profile.Name}」(rev {rev})";
        return (JsonSerializer.Serialize(new { ok = true, revision = rev, profile.Name, profile.PreampDb, bands = profile.FormatBandsCompact() }),
            new ToolExecutionEvent("set_software_eq", profile.Name, summary, true));
    }

    private (string, ToolExecutionEvent) ExecAdjustTonal(JsonElement args)
    {
        float bass = GetFloat(args, "bass_delta_db");
        float lowMid = GetFloat(args, "low_mid_delta_db");
        float vocal = GetFloat(args, "vocal_mid_delta_db");
        float treble = GetFloat(args, "treble_delta_db");

        var updated = _controller.AdjustTonalBalance(
            Math.Clamp(bass, -6f, 6f),
            Math.Clamp(lowMid, -6f, 6f),
            Math.Clamp(vocal, -6f, 6f),
            Math.Clamp(treble, -6f, 6f));

        string argText = $"低音{bass:+0.#;-0.#;0} 中低{lowMid:+0.#;-0.#;0} 人声{vocal:+0.#;-0.#;0} 高频{treble:+0.#;-0.#;0}";
        return (JsonSerializer.Serialize(new { ok = true, delta = argText, preampDb = updated.PreampDb, bands = updated.FormatBandsCompact() }),
            new ToolExecutionEvent("adjust_eq_tonal", argText, $"已微调音色（{argText}）", true));
    }

    private (string, ToolExecutionEvent) ExecSetHardwareEq(JsonElement args)
    {
        if (args.TryGetProperty("reset", out var rst) && rst.ValueKind == JsonValueKind.True)
        {
            var res = _controller.ResetHardwareEq();
            if (res is null) return Fail("set_hardware_eq", "reset", "音箱硬件未连接");
            return (JsonSerializer.Serialize(new { ok = true, hardwareEq = res.Summary() }),
                new ToolExecutionEvent("set_hardware_eq", "reset", "硬件 6 段 EQ 已复位", true));
        }

        if (!args.TryGetProperty("bands_6", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Fail("set_hardware_eq", "", "缺少 bands_6 数组或 reset=true");

        var steps = new List<int>(6);
        foreach (var item in arr.EnumerateArray())
        {
            if (steps.Count >= 6) break;
            steps.Add(Math.Clamp(item.GetInt32(), -6, 6));
        }
        while (steps.Count < 6) steps.Add(0);

        var updated = _controller.SetHardwareEqAll(steps);
        if (updated is null) return Fail("set_hardware_eq", string.Join(",", steps), "音箱硬件未连接");
        return (JsonSerializer.Serialize(new { ok = true, hardwareEq = updated.Summary() }),
            new ToolExecutionEvent("set_hardware_eq", string.Join(",", steps), $"硬件 6 段 EQ 已应用: {updated.Summary()}", true));
    }

    private (string, ToolExecutionEvent) ExecSetVolume(JsonElement args)
    {
        int target;
        if (args.TryGetProperty("level", out var lvl) && lvl.TryGetInt32(out int abs))
            target = Math.Clamp(abs, 0, 16);
        else if (args.TryGetProperty("delta", out var dlt) && dlt.TryGetInt32(out int delta))
            target = Math.Clamp((_controller.LastVolume ?? 8) + delta, 0, 16);
        else
            return Fail("set_volume", "", "需要 level 或 delta 参数");

        var res = _controller.SetVolume(target);
        if (res is null) return Fail("set_volume", target.ToString(), "音箱硬件未连接");
        return (JsonSerializer.Serialize(new { ok = true, volume = res.Value }),
            new ToolExecutionEvent("set_volume", $"{target}/16", $"音量已调至 {res.Value}/16", true));
    }

    private (string, ToolExecutionEvent) ExecSetAmbientLight(JsonElement args)
    {
        string effStr = args.TryGetProperty("effect", out var e) ? (e.GetString() ?? "breathing") : "breathing";
        if (!PixelBarEnums.TryParse<PixelBarLightEffect>(effStr, out var effect))
            effect = PixelBarLightEffect.Breathing;

        if (effect == PixelBarLightEffect.Off)
        {
            bool offOk = _controller.SetAmbientLight(PixelBarLightEffect.Off, 0, 0, 0, PixelBarLightBrightness.Off, 1);
            if (!offOk) return Fail("set_ambient_light", "off", "音箱硬件未连接");
            return (JsonSerializer.Serialize(new { ok = true, light = "off" }),
                new ToolExecutionEvent("set_ambient_light", "off", "深渊镜氛围灯已关闭", true));
        }

        string colorHex = args.TryGetProperty("color_hex", out var c) ? (c.GetString() ?? "#5E8BFF") : "#5E8BFF";
        if (!PixelBarEnums.TryParseHexColor(colorHex, out var rgb)) rgb = (0x5E, 0x8B, 0xFF);

        string briStr = args.TryGetProperty("brightness", out var b) ? (b.GetString() ?? "high") : "high";
        if (!PixelBarEnums.TryParse<PixelBarLightBrightness>(briStr, out var brightness))
            brightness = PixelBarLightBrightness.High;

        int speed = args.TryGetProperty("speed", out var s) && s.TryGetInt32(out int sp) ? Math.Clamp(sp, 1, 10) : 5;

        bool ok = _controller.SetAmbientLight(effect, rgb.R, rgb.G, rgb.B, brightness, (byte)speed);
        string desc = $"{effect} #{rgb.R:X2}{rgb.G:X2}{rgb.B:X2} {(byte)brightness}%";
        if (!ok) return Fail("set_ambient_light", desc, "音箱硬件未连接");
        return (JsonSerializer.Serialize(new { ok = true, light = desc }),
            new ToolExecutionEvent("set_ambient_light", desc, $"氛围灯已设为 {desc}", true));
    }

    private (string, ToolExecutionEvent) ExecSetScene(JsonElement args)
    {
        string sceneStr = args.TryGetProperty("scene", out var s) ? (s.GetString() ?? "clock") : "clock";
        if (!PixelBarEnums.TryParse<PixelBarScene>(sceneStr, out var scene))
            return Fail("set_scene", sceneStr, $"未知场景: {sceneStr}");

        bool ok = _controller.SetScene(scene);
        if (!ok) return Fail("set_scene", scene.ToString(), "音箱硬件未连接");
        return (JsonSerializer.Serialize(new { ok = true, scene = scene.ToString() }),
            new ToolExecutionEvent("set_scene", scene.ToString(), $"点阵屏已切至 {scene}", true));
    }

    private (string, ToolExecutionEvent) ExecSetScreenText(JsonElement args)
    {
        string text = args.TryGetProperty("text", out var t) ? (t.GetString() ?? "EQ OK") : "EQ OK";
        string colStr = args.TryGetProperty("color", out var c) ? (c.GetString() ?? "cyan") : "cyan";
        string layStr = args.TryGetProperty("layout", out var l) ? (l.GetString() ?? "center") : "center";

        if (!PixelBarEnums.TryParse<PixelBarTextColor>(colStr, out var color)) color = PixelBarTextColor.Cyan;
        if (!PixelBarEnums.TryParse<PixelBarLayout>(layStr, out var layout)) layout = PixelBarLayout.Center;

        bool ok = _controller.ShowScreenText(text, color, layout);
        if (!ok) return Fail("set_screen_text", text, "音箱硬件未连接");
        return (JsonSerializer.Serialize(new { ok = true, text }),
            new ToolExecutionEvent("set_screen_text", text, $"点阵屏已显示 \"{text}\"", true));
    }

    private (string, ToolExecutionEvent) ExecMediaControl(JsonElement args)
    {
        string action = args.TryGetProperty("action", out var a) ? (a.GetString() ?? "play_pause").ToLowerInvariant() : "play_pause";
        (byte vk, string label) = action switch
        {
            "next" => (VK_MEDIA_NEXT_TRACK, "已切到下一首"),
            "previous" or "prev" => (VK_MEDIA_PREV_TRACK, "已切到上一首"),
            "stop" => (VK_MEDIA_STOP, "已停止播放"),
            _ => (VK_MEDIA_PLAY_PAUSE, "已切换播放/暂停")
        };

        keybd_event(vk, 0, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        keybd_event(vk, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
        return (JsonSerializer.Serialize(new { ok = true, action, message = label }),
            new ToolExecutionEvent("media_control", action, label, true));
    }

    private (string, ToolExecutionEvent) ExecSetTimer(JsonElement args)
    {
        if (args.TryGetProperty("cancel", out var cancel) && cancel.ValueKind == JsonValueKind.True)
        {
            _timerCts?.Cancel();
            _timerEndsAt = null;
            _ = Task.Run(() => _controller.SetScene(PixelBarScene.Clock));
            return (JsonSerializer.Serialize(new { ok = true, cancelled = true }),
                new ToolExecutionEvent("set_timer", "cancel", "已取消倒计时", true));
        }

        double mins = args.TryGetProperty("minutes", out var m) && m.TryGetDouble(out double mv) ? mv : 0;
        int secs = args.TryGetProperty("seconds", out var s) && s.TryGetInt32(out int sv) ? sv : 0;
        int totalSec = Math.Clamp((int)Math.Round(mins * 60 + secs), 5, 3600 * 4);
        string label = args.TryGetProperty("label", out var l) ? (l.GetString() ?? "") : "";

        _timerCts?.Cancel();
        var cts = new CancellationTokenSource();
        _timerCts = cts;
        _timerLabel = label;
        _timerEndsAt = DateTime.Now.AddSeconds(totalSec);

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var rem = _timerEndsAt.Value - DateTime.Now;
                    if (rem <= TimeSpan.Zero) break;
                    string clockStr = $"{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}";
                    _controller.ShowScreenText(clockStr, PixelBarTextColor.Cyan, PixelBarLayout.Center);
                    int waitMs = rem.TotalSeconds <= 15 ? 1000 : 10000;
                    await Task.Delay(Math.Min(waitMs, Math.Max(200, (int)rem.TotalMilliseconds)), cts.Token).ConfigureAwait(false);
                }

                if (!cts.IsCancellationRequested)
                {
                    _timerEndsAt = null;
                    TimerCompleted?.Invoke(label);
                }
            }
            catch (OperationCanceledException) { }
        });

        string pretty = totalSec >= 60
            ? (totalSec % 60 == 0 ? $"{totalSec / 60} 分钟" : $"{totalSec / 60} 分 {totalSec % 60} 秒")
            : $"{totalSec} 秒";
        string msg = string.IsNullOrWhiteSpace(label) ? $"已开启 {pretty} 倒计时" : $"已开启「{label}」{pretty} 倒计时";
        return (JsonSerializer.Serialize(new { ok = true, seconds = totalSec, label, endsAt = _timerEndsAt.Value.ToString("HH:mm:ss") }),
            new ToolExecutionEvent("set_timer", pretty, msg, true));
    }

    private (string, ToolExecutionEvent) ExecGetTimeAndDate()
    {
        var now = DateTime.Now;
        string week = now.DayOfWeek switch
        {
            DayOfWeek.Monday => "星期一", DayOfWeek.Tuesday => "星期二", DayOfWeek.Wednesday => "星期三",
            DayOfWeek.Thursday => "星期四", DayOfWeek.Friday => "星期五", DayOfWeek.Saturday => "星期六", _ => "星期日"
        };
        string msg = $"{now:yyyy年M月d日} {week} {now:HH:mm}";
        return (JsonSerializer.Serialize(new { time = now.ToString("HH:mm"), date = now.ToString("yyyy-MM-dd"), weekday = week, formatted = msg }),
            new ToolExecutionEvent("get_time_and_date", "", msg, true));
    }

    private (string, ToolExecutionEvent) ExecSetVoiceProfile(JsonElement args)
    {
        string voice = args.TryGetProperty("voice", out var v) ? (v.GetString() ?? "next") : "next";
        if (VoiceProfileChangeHandler is null)
            return Fail("set_voice_profile", voice, "当前模式未挂载语音声线引擎");

        var (id, name) = VoiceProfileChangeHandler(voice);
        return (JsonSerializer.Serialize(new { ok = true, voiceId = id, displayName = name }),
            new ToolExecutionEvent("set_voice_profile", voice, $"声线已切换为「{name}」", true));
    }

    /// <summary>Zero-network ultra-fast intent router for everyday XiaoAi-style voice commands.</summary>
    public (bool Handled, string Reply, List<ToolExecutionEvent> Events) TryHandleOffline(string userText)
    {
        var events = new List<ToolExecutionEvent>();
        string q = userText.Trim();

        // Media playback shortcuts (< 10 ms!)
        if (Regex.IsMatch(q, @"^(下一首|切歌|换一首|放下一首)"))
        {
            var (_, ev) = Execute("media_control", "{\"action\":\"next\"}");
            events.Add(ev);
            return (true, "好，下一首。", events);
        }
        if (Regex.IsMatch(q, @"^(上一首|前一首)"))
        {
            var (_, ev) = Execute("media_control", "{\"action\":\"previous\"}");
            events.Add(ev);
            return (true, "好，上一首。", events);
        }
        if (Regex.IsMatch(q, @"^(暂停|暂停播放|先停一下|继续播放|恢复播放|播放音乐)"))
        {
            var (_, ev) = Execute("media_control", "{\"action\":\"play_pause\"}");
            events.Add(ev);
            return (true, q.Contains("暂停") || q.Contains("停") ? "已暂停播放。" : "继续播放。", events);
        }

        // Clock & date
        if (Regex.IsMatch(q, @"(现在几点|几点了|报时|今天几号|星期几|周几)"))
        {
            var now = DateTime.Now;
            string week = now.DayOfWeek switch
            {
                DayOfWeek.Monday => "一", DayOfWeek.Tuesday => "二", DayOfWeek.Wednesday => "三",
                DayOfWeek.Thursday => "四", DayOfWeek.Friday => "五", DayOfWeek.Saturday => "六", _ => "日"
            };
            string reply = q.Contains("几号") || q.Contains("星期") || q.Contains("周")
                ? $"今天是{now.Month}月{now.Day}日，星期{week}。"
                : $"现在是{now.Hour}点{now.Minute:00}分。";
            return (true, reply, events);
        }

        // Voice timbre switching shortcuts
        if (VoiceProfileChangeHandler is not null && Regex.IsMatch(q, @"(换.*?(声线|声音|音色|男声|女声)|切.*?(声线|音色|男声|女声)|用.*?(男声|女声|播音|磁性|清脆|温柔))"))
        {
            string target = q.Contains("磁性") || q.Contains("低沉") || q.Contains("云健") ? "磁性男声"
                          : q.Contains("播音") || q.Contains("云扬") ? "播音男声"
                          : q.Contains("男") || q.Contains("云希") || q.Contains("阳光") ? "阳光男声"
                          : q.Contains("清脆") || q.Contains("晓清") ? "清脆女声"
                          : q.Contains("甜") || q.Contains("活泼") || q.Contains("灵动") || q.Contains("晓甜") ? "灵动女声"
                          : q.Contains("知性") || q.Contains("沉稳") || q.Contains("晓知") ? "知性女声"
                          : q.Contains("经典") ? "经典女声"
                          : q.Contains("女") || q.Contains("温柔") || q.Contains("晓柔") ? "温柔女声"
                          : "next";
            var (_, ev) = Execute("set_voice_profile", JsonSerializer.Serialize(new { voice = target }));
            events.Add(ev);
            return (true, $"好呀，{ev.ResultSummary}，你听这个声音怎么样？", events);
        }

        // Quick countdown timer
        var timerMatch = Regex.Match(q, @"(\d+)\s*(分钟|分|秒)");
        if (timerMatch.Success && (q.Contains("倒计时") || q.Contains("提醒") || q.Contains("闹钟") || q.Contains("番茄")))
        {
            int n = int.Parse(timerMatch.Groups[1].Value);
            string unit = timerMatch.Groups[2].Value;
            string json = unit == "秒" ? $"{{\"seconds\":{n}}}" : $"{{\"minutes\":{n}}}";
            var (_, ev) = Execute("set_timer", json);
            events.Add(ev);
            return (true, $"{ev.ResultSummary}，像素屏会同步显示剩余时间。", events);
        }

        // Presets
        if (Regex.IsMatch(q, @"(fps|脚步|听声辨位|打瓦|吃鸡|cs)", RegexOptions.IgnoreCase))
        {
            var (_, ev) = Execute("apply_eq_preset", "{\"preset\":\"fps-game\"}");
            events.Add(ev);
            return (true, "已切换到 FPS 听声辨位音效。", events);
        }
        if (Regex.IsMatch(q, @"(去闷|清爽|通透|发闷|浑浊)"))
        {
            var (_, ev) = Execute("apply_eq_preset", "{\"preset\":\"clear-desk\"}");
            events.Add(ev);
            return (true, "已切换到桌面去闷通透音效。", events);
        }
        if (Regex.IsMatch(q, @"(低音太重|轰头|低音少|减低音|低频太多)"))
        {
            var (_, ev) = Execute("adjust_eq_tonal", "{\"bass_delta_db\":-3.5,\"low_mid_delta_db\":-2.0,\"treble_delta_db\":1.0}");
            events.Add(ev);
            return (true, "已帮你减轻低音并提亮高频，听感会清爽很多。", events);
        }
        if (Regex.IsMatch(q, @"(加低音|低音重|重低音|动次打次)"))
        {
            var (_, ev) = Execute("apply_eq_preset", "{\"preset\":\"bass-boost\"}");
            events.Add(ev);
            return (true, "已切换到重低音律动音效。", events);
        }
        if (Regex.IsMatch(q, @"(人声|播客|网课)"))
        {
            var (_, ev) = Execute("apply_eq_preset", "{\"preset\":\"vocal\"}");
            events.Add(ev);
            return (true, "已切换到清澈人声音效。", events);
        }
        if (Regex.IsMatch(q, @"(电影|影院|追剧|大片)"))
        {
            var (_, ev) = Execute("apply_eq_preset", "{\"preset\":\"movie\"}");
            events.Add(ev);
            return (true, "已切换到电影院沉浸音效。", events);
        }
        if (Regex.IsMatch(q, @"(深夜|夜间|防扰民|别吵)"))
        {
            var (_, ev) = Execute("apply_eq_preset", "{\"preset\":\"late-night\"}");
            events.Add(ev);
            return (true, "已切换到深夜防扰民模式。", events);
        }
        if (Regex.IsMatch(q, @"(重置|复位|平直|还原|默认)\s*(eq|均衡器|音效)?", RegexOptions.IgnoreCase))
        {
            var (_, ev) = Execute("apply_eq_preset", "{\"preset\":\"flat\"}");
            events.Add(ev);
            return (true, "已还原为原声平直 EQ。", events);
        }

        // Volume
        var volMatch = Regex.Match(q, @"(?:音量|声音).*?(\d{1,2})");
        if (volMatch.Success && int.TryParse(volMatch.Groups[1].Value, out int v))
        {
            var (_, ev) = Execute("set_volume", $"{{\"level\":{Math.Clamp(v, 0, 16)}}}");
            events.Add(ev);
            return (true, $"音量已调到 {Math.Clamp(v, 0, 16)}。", events);
        }

        // Light off / color
        if (q.Contains("关灯") || (q.Contains("灯") && q.Contains("关")))
        {
            var (_, ev) = Execute("set_ambient_light", "{\"effect\":\"off\"}");
            events.Add(ev);
            return (true, "已关闭深渊镜氛围灯。", events);
        }
        if (q.Contains("灯"))
        {
            string hex = q.Contains("暖") || q.Contains("橙") ? "#FF8C42"
                       : q.Contains("粉") ? "#F0B4C8"
                       : q.Contains("青") || q.Contains("冰") ? "#00E5FF"
                       : q.Contains("蓝") ? "#5E8BFF"
                       : q.Contains("紫") ? "#9B7BFF"
                       : q.Contains("绿") ? "#34C759"
                       : "#FF8C42";
            string eff = q.Contains("常亮") || q.Contains("静态") ? "static"
                       : q.Contains("律动") || q.Contains("动态") ? "dynamic"
                       : q.Contains("流光") ? "flow"
                       : "breathing";
            var (_, ev) = Execute("set_ambient_light", $"{{\"effect\":\"{eff}\",\"color_hex\":\"{hex}\",\"brightness\":\"high\",\"speed\":5}}");
            events.Add(ev);
            return (true, "氛围灯已为你调好。", events);
        }

        return (false, "", events);
    }

    private static float GetFloat(JsonElement args, string name)
        => args.TryGetProperty(name, out var prop) && prop.TryGetDouble(out double d) ? (float)d : 0f;

    private static (string, ToolExecutionEvent) Fail(string name, string args, string error)
        => (JsonSerializer.Serialize(new { ok = false, error }), new ToolExecutionEvent(name, args, error, false));

    public void Dispose() => _timerCts?.Cancel();
}
