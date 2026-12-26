using System.Globalization;
using System.Text;
using NAudio.Wave;
using PixelBar.Assistant;
using PixelBar.Assistant.Voice;
using PixelBar.Driver;
using PixelBar.Driver.Audio;
using PixelBar.Driver.Hid;
using PixelBar.Driver.Protocol;

Console.OutputEncoding = Encoding.UTF8;

string command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
var argv = args.Skip(1).ToArray();

try
{
    return command switch
    {
        "probe" => Probe(hasFlag("--all")),
        "info" => Info(),
        "status" => Status(),
        "eq" => EqCommand(),
        "hweq" => HardwareEqCommand(),
        "apo" => ApoCommand(),
        "audio-diag" => AudioDiagCommand(),
        "ai" => await AiCommandAsync(),
        "voice-test" => await VoiceSelfTestAsync(hasFlag("--speak")),
        "text" => Text(string.Join(" ", Positionals()), option("--color") ?? "magenta", option("--layout") ?? "left", !hasFlag("--no-layout")),
        "scene" => Scene(Positional(0), option("--color") ?? "white"),
        "color" => Color(Positional(0)),
        "light" => Light(option("--effect") ?? "breathing", option("--color") ?? "#00E5FF",
                         option("--brightness") ?? "medium", int.Parse(option("--speed") ?? "5")),
        "volume" => Volume(PositionalOrNull(0)),
        "selftest" => SelfTest(),
        "query" => Query(Positional(0)),
        "verify" => Verify(),
        "clock" => Scene("clock", "white"),
        "help" or "-h" or "--help" => Help(),
        _ => Unknown(command),
    };
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"device error: {ex.Message}");
    return 3;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

// ---------------------------------------------------------------------------------------------

bool hasFlag(string flag) => argv.Contains(flag, StringComparer.OrdinalIgnoreCase);

string? option(string name)
{
    int i = Array.FindIndex(argv, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
    return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null;
}

string[] Positionals()
{
    var values = new List<string>();
    for (int i = 0; i < argv.Length; i++)
    {
        if (argv[i].StartsWith("--"))
        {
            if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--")) i++;
            continue;
        }
        values.Add(argv[i]);
    }
    return values.ToArray();
}

string Positional(int index)
{
    var values = Positionals();
    if (index < values.Length) return values[index];
    throw new ArgumentException($"missing argument #{index + 1}");
}

string? PositionalOrNull(int index)
{
    var values = Positionals();
    return index < values.Length ? values[index] : null;
}

int Help()
{
    Console.WriteLine("""
        pixelbar — 花再 Halo PixelBar 双层 EQ 驱动与 AI 助手 CLI (USB 2D99:A160 / Windows APO)

        用法:
          pixelbar info                                  音箱信息、音频端点、HID 集合与 APO 状态
          pixelbar status                                查询硬件音量、6 段硬件 EQ 与往返延迟
          pixelbar verify                                实机协议 + 硬件 EQ 自检
          pixelbar eq [presets]                          查看当前 10 段 APO EQ 与可用预设
          pixelbar eq preset <name>                      切换预设 (flat|clear-desk|music-hifi|bass-boost|vocal|fps-game|movie|late-night|acoustic)
          pixelbar eq set <10个dB值>                     设置 10 段 EQ (32..16k Hz, -12..+12 dB)
          pixelbar eq bypass <on|off>                    开启或旁路软件 APO EQ
          pixelbar hweq                                  读取音箱内置 6 段硬件 DSP EQ (0x43)
          pixelbar hweq set <6个档位(-6..+6)>            直接写入音箱 6 段硬件 EQ (62/250/1k/4k/8k/16k Hz)
          pixelbar hweq reset                            复位硬件 6 段 EQ 为平直 (0x45)
          pixelbar apo <status|install|uninstall>        查看 / 安装 / 卸载 Windows 系统级 APO 驱动
          pixelbar ai "<自然语言调音或控制指令>"          调用 AI 助手自动调节 EQ、硬件 DSP、灯光或屏幕
          pixelbar volume [0-16]                         查询或设置硬件音量
          pixelbar text <s> [--color cyan] [--layout center]
          pixelbar scene <clock|game|work|read|cats|dogs|memes|cyber|waves>
          pixelbar color <#RRGGBB>
          pixelbar light --effect <breathing|color-tide|static|ripple|flow|dynamic> [--color #RRGGBB] [--brightness low|medium|high] [--speed 1-10]
          pixelbar probe [--all]
        """);
    return 0;
}

int Unknown(string name)
{
    Console.Error.WriteLine($"unknown command: {name}");
    Help();
    return 2;
}

int EqCommand()
{
    using var ctrl = new SpeakerController();
    string? sub = PositionalOrNull(0)?.ToLowerInvariant();

    if (sub is null or "show")
    {
        var eq = ctrl.CurrentEq;
        Console.WriteLine($"software EQ   : {eq.Name} ({eq.Description})");
        Console.WriteLine($"state         : {(eq.Enabled ? "ON" : "BYPASS")}  preamp={eq.PreampDb:+0.0;-0.0;0.0} dB  limiter={(eq.LimiterEnabled ? "ON" : "OFF")}  syncHw={(eq.SyncHardwareEq ? "ON" : "OFF")}");
        Console.WriteLine($"bands (10)    : {eq.FormatBandsCompact()}");
        Console.WriteLine($"apo status    : {ctrl.ApoClient.GetRuntimeStatus().SummaryText}");
        return 0;
    }

    if (sub == "presets")
    {
        Console.WriteLine("built-in presets:");
        foreach (var p in EqPresets.BuiltIns)
            Console.WriteLine($"  {p.Name,-12} {p.Description}");
        return 0;
    }

    if (sub == "preset")
    {
        string name = Positional(1);
        var applied = ctrl.ApplyPreset(name) ?? throw new ArgumentException($"unknown preset '{name}'. Run 'pixelbar eq presets' to list.");
        Console.WriteLine($"applied preset: {applied.Name} (preamp {applied.PreampDb:+0.0;-0.0;0.0} dB)");
        Console.WriteLine($"bands (10)    : {applied.FormatBandsCompact()}");
        if (ctrl.IsHardwareConnected && applied.SyncHardwareEq)
            Console.WriteLine($"hardware 6-eq : {ctrl.LastHardwareEq.Summary()}");
        return 0;
    }

    if (sub == "bypass")
    {
        string mode = Positional(1).ToLowerInvariant();
        var next = ctrl.CurrentEq.Clone();
        next.Enabled = mode is "off" or "false" or "0";
        ctrl.ApplySoftwareEq(next);
        Console.WriteLine($"software EQ   : {(next.Enabled ? "ENABLED" : "BYPASSED")}");
        return 0;
    }

    if (sub == "set")
    {
        var pos = Positionals().Skip(1).ToArray();
        if (pos.Length != 10)
            throw new ArgumentException("expected 10 gain values in dB (-12..12) for 32 64 125 250 500 1k 2k 4k 8k 16k Hz");
        var next = ctrl.CurrentEq.Clone();
        next.Name = "CLI-Custom";
        next.Enabled = true;
        for (int i = 0; i < 10; i++)
        {
            if (!float.TryParse(pos[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float g))
                throw new ArgumentException($"invalid gain value '{pos[i]}'");
            next.Bands[i].GainDb = Math.Clamp(g, -12f, 12f);
        }
        next.ApplyAutoPreamp();
        uint rev = ctrl.ApplySoftwareEq(next);
        Console.WriteLine($"updated EQ    : rev={rev} preamp={next.PreampDb:+0.0;-0.0;0.0} dB");
        Console.WriteLine($"bands (10)    : {next.FormatBandsCompact()}");
        return 0;
    }

    throw new ArgumentException($"unknown eq subcommand '{sub}'");
}

int HardwareEqCommand()
{
    using var device = PixelBarDevice.Open();
    string? sub = PositionalOrNull(0)?.ToLowerInvariant();

    if (sub is null or "get" or "show")
    {
        var eq = device.QueryHardwareEq();
        Console.WriteLine(eq is null ? "hardware EQ   : no reply (0x43)" : $"hardware EQ   : {eq.Summary()}");
        return eq is null ? 1 : 0;
    }

    if (sub == "reset")
    {
        var eq = device.ResetHardwareEq();
        Console.WriteLine(eq is null ? "hardware EQ   : reset sent (no readback)" : $"hardware EQ   : reset -> {eq.Summary()}");
        return 0;
    }

    if (sub == "set")
    {
        var pos = Positionals().Skip(1).ToArray();
        if (pos.Length != 6)
            throw new ArgumentException("expected 6 integer steps (-6..+6) for 62 250 1000 4000 8000 16000 Hz");
        int[] steps = pos.Select(s =>
        {
            if (!int.TryParse(s, out int val) || val < -6 || val > 6)
                throw new ArgumentException($"invalid step '{s}', expected integer -6..+6");
            return val;
        }).ToArray();
        var confirmed = device.SetHardwareEq(steps);
        Console.WriteLine(confirmed is null ? "hardware EQ   : written" : $"hardware EQ   : {confirmed.Summary()}");
        return 0;
    }

    throw new ArgumentException($"unknown hweq subcommand '{sub}'");
}

int AudioDiagCommand()
{
    using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
    using var dev = enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
    Console.WriteLine($"Endpoint : {dev.FriendlyName}");
    Console.WriteLine($"MasterVol: {dev.AudioEndpointVolume.MasterVolumeLevelScalar:P0}  Mute={dev.AudioEndpointVolume.Mute}");
    Console.WriteLine($"PeakNow  : {dev.AudioMeterInformation.MasterPeakValue:F4}");
    var sessions = dev.AudioSessionManager.Sessions;
    Console.WriteLine($"Sessions : {sessions.Count}");
    for (int i = 0; i < sessions.Count; i++)
    {
        var s = sessions[i];
        int pid = (int)s.GetProcessID;
        string pname = "";
        try { pname = pid > 0 ? System.Diagnostics.Process.GetProcessById(pid).ProcessName : "System"; } catch { pname = $"PID:{pid}"; }
        Console.WriteLine($"  [{i}] {pname,-18} pid={pid,-6} state={s.State,-24} vol={s.SimpleAudioVolume.Volume:P0} mute={s.SimpleAudioVolume.Mute} peak={s.AudioMeterInformation.MasterPeakValue:F4}");
    }
    // Sample 500 ms from Halo PixelBar's built-in microphone (matched by name!) to verify REAL physical sound!
    try
    {
        int micIdx = -1;
        for (int i = 0; i < WaveIn.DeviceCount; i++)
        {
            string n = WaveIn.GetCapabilities(i).ProductName;
            Console.WriteLine($"  Mic[{i}]  : {n}");
            if (n.Contains("PixelBar", StringComparison.OrdinalIgnoreCase) || n.Contains("Halo", StringComparison.OrdinalIgnoreCase) || n.Contains("花再", StringComparison.OrdinalIgnoreCase))
                micIdx = i;
        }
        if (micIdx >= 0)
        {
            double sumSq = 0;
            double peakAbs = 0;
            long count = 0;
            using var wi = new WaveIn { DeviceNumber = micIdx, WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 50 };
            wi.DataAvailable += (_, e) =>
            {
                for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
                {
                    double f = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8)) / 32768.0;
                    sumSq += f * f;
                    if (Math.Abs(f) > peakAbs) peakAbs = Math.Abs(f);
                    count++;
                }
            };
            wi.StartRecording();
            Thread.Sleep(600);
            wi.StopRecording();
            double rms = count > 0 ? Math.Sqrt(sumSq / count) : 0;
            Console.WriteLine($"PixelBarMic[{micIdx}] RMS={rms:F5} Peak={peakAbs:F5} (samples={count})");
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"MicRMS   : error ({ex.Message})");
    }
    return 0;
}

int ApoCommand()
{
    string sub = (PositionalOrNull(0) ?? "status").ToLowerInvariant();
    var client = new ApoStateClient();

    if (sub == "status")
    {
        var st = client.GetRuntimeStatus();
        Console.WriteLine($"dll deployed  : {st.DllDeployed} ({client.DeployedDllPath})");
        Console.WriteLine($"com registered: {st.ComRegistered} ({ApoStateClient.ApoClsid})");
        Console.WriteLine($"attached      : {st.AttachedToPixelBar} ({st.EndpointName} {st.EndpointGuid})");
        Console.WriteLine($"live processing: {st.IsProcessingLive}");
        if (st.SampleRate > 0)
            Console.WriteLine($"stream        : {st.SampleRate:0} Hz {st.Channels}ch  rev={st.ActiveRevision}  frames={st.FramesProcessed:N0}");
        Console.WriteLine($"summary       : {st.SummaryText}");
        return 0;
    }

    if (sub is "install" or "uninstall")
    {
        var (ok, msg) = ApoStateClient.LaunchApoScript(install: sub == "install");
        Console.WriteLine(msg);
        return ok ? 0 : 1;
    }

    throw new ArgumentException("usage: pixelbar apo <status|install|uninstall>");
}

async Task<int> AiCommandAsync()
{
    string prompt = string.Join(" ", Positionals());
    if (string.IsNullOrWhiteSpace(prompt))
        throw new ArgumentException("usage: pixelbar ai \"低音太重了，帮我调清爽一点\"");

    using var ctrl = new SpeakerController();
    using var ai = new AiTuningAssistant(ctrl);
    ai.ToolExecuted += ev => Console.WriteLine($"  [tool] {ev.ToolName} -> {ev.ResultSummary}");

    var turn = await ai.AskAsync(prompt);
    Console.WriteLine();
    Console.WriteLine(turn.ReplyText);
    return 0;
}

async Task<int> VoiceSelfTestAsync(bool speakOut)
{
    int failed = 0;
    void Step(string name, bool ok, string detail)
    {
        if (!ok) failed++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name,-34} {detail}");
    }

    Console.WriteLine("smart-speaker voice pipeline verification (Multi-Voice Kokoro/Melo TTS -> KWS Wake -> SenseVoice ASR -> Multi-Turn Playback)");

    using var tts = new OfflineNeuralTts { VoiceId = "kokoro:zf_warm", Speed = 1.05f };
    using var engine = new SherpaVoiceEngine();
    Step("Sherpa-ONNX ASR/KWS/VAD models", engine.ModelsAvailable, SherpaVoiceEngine.ResolveSherpaModelsDir());
    Step("Kokoro v1.1-zh multi-voice model", tts.KokoroAvailable, tts.KokoroDirectory);
    Step("MeloTTS ZH+EN fallback model", tts.MeloAvailable, tts.MeloDirectory);
    if (!engine.ModelsAvailable || !tts.ModelAvailable) return 1;

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var (samples, sr) = tts.SynthesizeSamples("你好小再，帮我切到桌面去闷通透模式");
    sw.Stop();
    Step("Kokoro Female TTS synthesis", samples.Length > sr, $"{samples.Length / (double)sr:F2} s @ {sr} Hz in {sw.ElapsedMilliseconds} ms (cold load)");
    if (samples.Length <= sr) return 1;

    // Linear resample sr -> 16 kHz mono float[] PCM
    int targetLen = (int)Math.Round(samples.Length * (16000.0 / sr));
    var pcm16k = new float[targetLen];
    double ratio = (double)sr / 16000.0;
    for (int i = 0; i < targetLen; i++)
    {
        double src = i * ratio;
        int idx = (int)src;
        float frac = (float)(src - idx);
        float s0 = samples[Math.Min(idx, samples.Length - 1)];
        float s1 = samples[Math.Min(idx + 1, samples.Length - 1)];
        pcm16k[i] = s0 + (s1 - s0) * frac;
    }
    Step("Resample -> 16kHz PCM", pcm16k.Length > 16000, $"{pcm16k.Length / 16000.0:F2} s");

    sw.Restart();
    string kw = engine.TestWakeSpotter(pcm16k);
    sw.Stop();
    Step("KWS wake word spotted", !string.IsNullOrWhiteSpace(kw), $"keyword=\"{kw}\" ({sw.ElapsedMilliseconds} ms)");

    sw.Restart();
    string asr = engine.RecognizeSamples(pcm16k);
    sw.Stop();
    bool asrGood = asr.Contains("去闷") || asr.Contains("通透") || asr.Contains("桌面");
    Step("SenseVoice-Small INT8 ASR", asrGood, $"\"{asr}\" ({sw.ElapsedMilliseconds} ms)");

    // Instant voice-timbre switch test: Female -> Male (0ms reload!)
    sw.Restart();
    tts.VoiceId = "kokoro:zm_deep";
    var (maleSamples, maleSr) = tts.SynthesizeSamples("好的，已经为你切换为低沉磁性男声。");
    sw.Stop();
    Step("Switch voice -> Male (Kokoro)", maleSamples.Length > maleSr / 2, $"{maleSamples.Length / (double)maleSr:F2} s audio in {sw.ElapsedMilliseconds} ms");

    // Verify AudioSessionDucker cleanly ducks & restores without throwing
    bool duckOk = false;
    try
    {
        using var ducker = new AudioSessionDucker();
        ducker.Duck(0.25f);
        ducker.Restore();
        duckOk = true;
    }
    catch { }
    Step("Core Audio session ducker", duckOk, "duck/restore ok");

    if (speakOut)
    {
        // Specifically verify 2 consecutive live playback turns on ThreadPool threads!
        tts.VoiceId = "kokoro:zf_warm";
        bool turn1 = await Task.Run(() => tts.SpeakAsync("第一轮播报正常，现在是温柔女声。"));
        Step("Live Turn 1 playback (Female)", turn1, "kokoro:zf_warm");

        await Task.Delay(250);
        tts.VoiceId = "kokoro:zm_sunny";
        bool turn2 = await Task.Run(() => tts.SpeakAsync("第二轮连续播报也完全正常，现在是阳光男声。"));
        Step("Live Turn 2 playback (Male)", turn2, "kokoro:zm_sunny");
    }

    Console.WriteLine();
    Console.WriteLine(failed == 0 ? "result: all voice checks passed" : $"result: {failed} check(s) failed");
    return failed == 0 ? 0 : 1;
}

int Probe(bool includeAll)
{
    var devices = HidEnumerator.Enumerate(includeAll);
    if (devices.Count == 0)
    {
        Console.Error.WriteLine($"no {(includeAll ? "" : "PixelBar ")}HID collections found — device unplugged?");
        return 1;
    }

    foreach (var device in devices)
    {
        Console.WriteLine(new string('=', 100));
        Console.WriteLine($"path        : {device.DevicePath}");
        Console.WriteLine($"instance    : {device.InstanceId}");
        Console.WriteLine($"vid/pid/ver : {device.VendorId:X4}:{device.ProductId:X4} v{device.VersionNumber:X4}");
        Console.WriteLine($"manufacturer: {device.Manufacturer}");
        Console.WriteLine($"product     : {device.Product}");
        Console.WriteLine($"serial      : {device.SerialNumber}");
        Console.WriteLine($"usage       : page 0x{device.UsagePage:X4} usage 0x{device.Usage:X4}");
        Console.WriteLine($"reports     : in={device.InputReportByteLength}B out={device.OutputReportByteLength}B feature={device.FeatureReportByteLength}B");
    }

    return 0;
}

int Info()
{
    var control = PixelBarDevice.Find();
    var hid = HidEnumerator.Enumerate();
    var endpoints = AudioEndpointProbe.ForUsbIds(PixelBarIds.VendorId, PixelBarIds.ProductId);
    var apo = new ApoStateClient().GetRuntimeStatus();

    Console.WriteLine("speaker");
    Console.WriteLine($"  product      : {hid.FirstOrDefault()?.Product ?? "(not found)"}");
    Console.WriteLine($"  usb id       : {PixelBarIds.VendorIdHex}:{PixelBarIds.ProductIdHex}");
    Console.WriteLine($"  serial       : {hid.FirstOrDefault()?.SerialNumber ?? "-"}");
    Console.WriteLine();

    Console.WriteLine("audio endpoints");
    if (endpoints.Count == 0) Console.WriteLine("  (none matched)");
    foreach (var e in endpoints)
        Console.WriteLine($"  [{e.StateName,-11}] {e.FriendlyName} / {e.DeviceDescription} ({e.Id})");
    Console.WriteLine();

    Console.WriteLine("windows APO EQ driver");
    Console.WriteLine($"  status       : {apo.SummaryText}");
    Console.WriteLine();

    Console.WriteLine("HID collections");
    foreach (var d in hid)
        Console.WriteLine($"  page 0x{d.UsagePage:X4} usage 0x{d.Usage:X4}  in={d.InputReportByteLength,3}B out={d.OutputReportByteLength,3}B  {Shorten(d.DevicePath)}");
    Console.WriteLine();

    Console.WriteLine($"control interface: {(control is null ? "NOT FOUND" : "0xFF14 usage 1 (MI_04 / Col02)")}");
    return control is null ? 1 : 0;
}

static string Shorten(string path)
{
    int i = path.IndexOf("mi_", StringComparison.OrdinalIgnoreCase);
    return i > 0 ? "..." + path[i..] : path;
}

int Status()
{
    using var device = PixelBarDevice.Open();
    var payload = device.QueryVolume();
    var hwEq = device.QueryHardwareEq();
    var devName = device.QueryDeviceName();
    Console.WriteLine($"control iface : {devName ?? device.Info.Product} ({device.Info.VendorId:X4}:{device.Info.ProductId:X4})");
    Console.WriteLine($"latency       : {(payload is null ? "-" : device.LatencyMs + " ms")}");
    Console.WriteLine(payload is { Length: >= 2 }
        ? $"volume        : {payload[1]}/{payload[0]} (raw {PixelBarFrame.Hex(payload)})"
        : "volume        : no reply");
    Console.WriteLine($"hardware EQ   : {(hwEq is null ? "no reply" : hwEq.Summary())}");
    return payload is null ? 1 : 0;
}

int Text(string text, string colorName, string layoutName, bool applyLayout)
{
    var color = ParseEnum<PixelBarTextColor>(colorName, "text colour");
    var layout = ParseEnum<PixelBarLayout>(layoutName, "layout");
    using var device = PixelBarDevice.Open();
    device.ShowText(text, color, layout, applyLayout);
    Console.WriteLine($"text          : \"{text}\" ({Encoding.UTF8.GetByteCount(text)} bytes) color={color} layout={layout}");
    Console.WriteLine($"reply         : {FormatReplies(device.LastReplies)}");
    return 0;
}

int Scene(string? name, string colorName)
{
    if (name is null) throw new ArgumentException("missing scene name (clock game work read cats dogs memes cyber waves)");
    var scene = ParseEnum<PixelBarScene>(name, "scene");
    var color = ParseEnum<PixelBarTextColor>(colorName, "colour");
    using var device = PixelBarDevice.Open();
    device.SetScene(scene, color);
    Console.WriteLine($"scene         : {scene}");
    Console.WriteLine($"reply         : {FormatReplies(device.LastReplies)}");
    return 0;
}

int Color(string? hex)
{
    if (hex is null) throw new ArgumentException("missing colour, e.g. #F0B4C8");
    if (!PixelBarEnums.TryParseHexColor(hex, out var rgb))
        throw new ArgumentException($"bad colour '{hex}', expected #RRGGBB");

    using var device = PixelBarDevice.Open();
    device.SetScreenColor(rgb.R, rgb.G, rgb.B);
    Console.WriteLine($"screen colour : #{rgb.R:X2}{rgb.G:X2}{rgb.B:X2}");
    return 0;
}

int Light(string effectName, string colorHex, string brightnessName, int speed)
{
    var effect = ParseEnum<PixelBarLightEffect>(effectName, "effect");
    var brightness = ParseEnum<PixelBarLightBrightness>(brightnessName, "brightness");
    if (!PixelBarEnums.TryParseHexColor(colorHex, out var rgb))
        throw new ArgumentException($"bad colour '{colorHex}', expected #RRGGBB");
    if (speed is < 1 or > 10) throw new ArgumentException("speed must be 1..10");

    using var device = PixelBarDevice.Open();
    bool ok = device.SetAmbientLight(effect, rgb.R, rgb.G, rgb.B, brightness, (byte)speed);
    Console.WriteLine($"ambient light : {effect} #{rgb.R:X2}{rgb.G:X2}{rgb.B:X2} {brightness}({(byte)brightness}%) speed={speed} -> {(ok ? "OK (echo confirmed)" : "NO ACK")}");
    return ok ? 0 : 1;
}

int Volume(string? level)
{
    using var device = PixelBarDevice.Open();
    if (level is null)
    {
        var payload = device.QueryVolume();
        Console.WriteLine(payload is { Length: >= 2 }
            ? $"volume        : {payload[1]}/{payload[0]} ({device.LatencyMs} ms)"
            : "volume        : no reply");
        return payload is null ? 1 : 0;
    }

    if (!byte.TryParse(level, out byte value) || value > 16)
        throw new ArgumentException("volume must be 0..16");
    device.SetVolume(value);
    Console.WriteLine($"volume        : {value}/16 set");
    return 0;
}

static string FormatReplies(List<(byte Command, byte[] Payload)> replies)
    => replies.Count == 0 ? "none" : string.Join(" | ", replies.Select(r => $"0x{r.Command:X2}:{PixelBarFrame.Hex(r.Payload)}"));

int Verify()
{
    int failures = 0;
    void Step(string name, bool ok, string detail)
    {
        if (!ok) failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name,-30} {detail}");
    }

    Console.WriteLine("live hardware verification");

    var control = PixelBarDevice.Find();
    Step("control interface 0xFF14", control is not null, control is null ? "not found" : Shorten(control.DevicePath));
    if (control is null) { Console.WriteLine("  abort: no device"); return 1; }
    Step("report size 64/64", control.OutputReportByteLength == 64 && control.InputReportByteLength == 64,
        $"out={control.OutputReportByteLength} in={control.InputReportByteLength}");

    var endpoints = AudioEndpointProbe.ForUsbIds(PixelBarIds.VendorId, PixelBarIds.ProductId);
    Step("audio endpoint active", endpoints.Any(e => e.IsActive),
        endpoints.Count == 0 ? "no MMDevices endpoint" : string.Join(", ", endpoints.Select(e => $"{e.FriendlyName} [{e.StateName}]")));

    using var device = PixelBarDevice.Open();

    var volume = device.QueryVolume();
    Step("volume query (0x66)", volume is not null, volume is null ? "timeout" : PixelBarFrame.Hex(volume));

    var source = device.QueryInputSource();
    Step("audio input source (0xC3)", source is not null, source is null ? "no reply" : $"0x{source.Value:X2} (USB Audio)");

    var initialEq = device.QueryHardwareEq();
    Step("hardware 6-band EQ get (0x43)", initialEq is { Bands.Count: 6 }, initialEq?.Summary() ?? "no reply");

    if (initialEq is { Bands.Count: 6 })
    {
        int orig0 = initialEq.Bands[0].GainStep;
        int probeStep = orig0 == 2 ? 1 : 2;
        bool wrote = device.SetHardwareEqBand(0, initialEq.Bands[0].FrequencyHz, probeStep);
        var readback = device.QueryHardwareEq();
        bool verified = wrote && readback is { Bands.Count: 6 } && readback.Bands[0].GainStep == probeStep;
        Step("hardware EQ write+read (0x44)", verified, $"band0={readback?.Bands[0].GainStep}");
        device.SetHardwareEqBand(0, initialEq.Bands[0].FrequencyHz, orig0);
    }

    device.SetScene(PixelBarScene.Clock);
    Step("scene frame acknowledged", device.LastReplies.Count > 0, FormatReplies(device.LastReplies));

    Console.WriteLine();
    Console.WriteLine(failures == 0
        ? "result: all live checks passed"
        : $"result: {failures} check(s) failed");
    return failures == 0 ? 0 : 1;
}

int Query(string hexCommand)
{
    byte command = Convert.ToByte(hexCommand.Replace("0x", ""), 16);
    if (command is not (0x43 or 0x66 or 0x6A or 0xC3 or 0xC4 or 0xC8 or 0xC9 or 0xE7 or 0xEE))
        throw new ArgumentException($"query only accepts verified read-only commands 0x43, 0x66, 0x6A, 0xC3, 0xC4, 0xC8, 0xC9, 0xE7, 0xEE (got 0x{command:X2})");

    using var device = PixelBarDevice.Open();
    var replies = device.SendAll(command, ReadOnlySpan<byte>.Empty, 900, 200);
    Console.WriteLine($"query         : 0x{command:X2}");
    Console.WriteLine($"reply         : {FormatReplies(replies)}");
    return 0;
}

int SelfTest()
{
    Console.WriteLine("probing report delivery methods (2.5 s each)");
    foreach (var result in PixelBarChannelProbe.Run())
    {
        string state = result.ErrorCode == -1 ? "TIMEOUT (blocked)"
            : result.Ok ? "ok"
            : $"failed win32={result.ErrorCode}";
        Console.WriteLine($"  usage {result.Usage,-7} {result.Method,-11} {state,-18} {result.ElapsedMs,5} ms");
    }
    return 0;
}

static T ParseEnum<T>(string text, string what) where T : struct, Enum
{
    if (PixelBarEnums.TryParse<T>(text, out var value)) return value;
    throw new ArgumentException($"unknown {what} '{text}'; known: {string.Join(", ", Enum.GetNames<T>())}");
}
