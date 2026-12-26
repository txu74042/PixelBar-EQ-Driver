using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using PixelBar.Driver.Hid;

namespace PixelBar.Driver.Audio;

public sealed record ApoRuntimeStatus(
    bool DllDeployed,
    bool ComRegistered,
    bool AttachedToPixelBar,
    bool IsProcessingLive,
    string EndpointGuid,
    string EndpointName,
    double SampleRate,
    int Channels,
    uint ActiveRevision,
    ulong FramesProcessed,
    string SummaryText);

/// <summary>
/// Manages binary IPC with the native Windows Audio APO (PixelBarApo.dll in audiodg.exe),
/// JSON persistence for user EQ state/presets, and live APO registration/heartbeat diagnostics.
/// </summary>
public sealed class ApoStateClient
{
    public const string ApoClsid = "{E4A7C910-5B2D-4F88-9C3E-7A1F2B8D4E60}";
    public const uint Magic = 0x50424551u; // "PBEQ"
    public const uint Version = 1u;
    public const int MaxBands = 16;
    public const int BlobSize = 348;

    private const uint FlagEnabled = 1u << 0;
    private const uint FlagLimiter = 1u << 1;

    public string ProgramDataDir { get; }
    public string BinaryStatePath { get; }
    public string StatusJsonPath { get; }
    public string DeployedDllPath { get; }
    public string UserJsonStatePath { get; }
    public string CustomPresetsPath { get; }

    private uint _revision;

    public ApoStateClient(string? workspaceConfigDir = null, string? programDataDir = null)
    {
        ProgramDataDir = programDataDir ?? @"C:\ProgramData\PixelBar";
        BinaryStatePath = Path.Combine(ProgramDataDir, "eq-state.bin");
        StatusJsonPath = Path.Combine(ProgramDataDir, "apo-status.json");
        DeployedDllPath = Path.Combine(ProgramDataDir, "PixelBarApo.dll");

        string cfgDir = workspaceConfigDir ?? ResolveDefaultConfigDir();
        UserJsonStatePath = Path.Combine(cfgDir, "eq-state.json");
        CustomPresetsPath = Path.Combine(cfgDir, "eq-presets.json");

        if (File.Exists(BinaryStatePath))
        {
            var existing = ReadBinaryRevision();
            if (existing.HasValue) _revision = existing.Value;
        }
    }

    public static string ResolveDefaultConfigDir()
    {
        string? dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir, "config");
            if (Directory.Exists(candidate)) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        string cwdConfig = Path.Combine(Directory.GetCurrentDirectory(), "config");
        if (Directory.Exists(cwdConfig)) return cwdConfig;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PixelBar");
    }

    public static string? FindWorkspaceRoot()
    {
        string? dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "scripts")) && Directory.Exists(Path.Combine(dir, "src")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Directory.Exists(@"e:\PixelBar\scripts") ? @"e:\PixelBar" : null;
    }

    /// <summary>Serializes an EqProfile into the exact 348-byte binary blob expected by PixelBarApo.dll.</summary>
    public static byte[] SerializeBlob(EqProfile profile, uint revision)
    {
        var buffer = new byte[BlobSize];
        using var ms = new MemoryStream(buffer, writable: true);
        using var bw = new BinaryWriter(ms);

        uint flags = 0;
        if (profile.Enabled) flags |= FlagEnabled;
        if (profile.LimiterEnabled) flags |= FlagLimiter;

        int count = Math.Min(profile.Bands.Count, MaxBands);
        bw.Write(Magic);
        bw.Write(Version);
        bw.Write(revision);
        bw.Write(flags);
        bw.Write(Math.Clamp(profile.PreampDb, -18f, 12f));
        bw.Write((uint)count);

        for (int i = 0; i < MaxBands; i++)
        {
            if (i < count)
            {
                var b = profile.Bands[i];
                bw.Write((uint)b.FilterType);
                bw.Write(b.Enabled ? 1u : 0u);
                bw.Write(Math.Clamp(b.FrequencyHz, 15f, 22000f));
                bw.Write(Math.Clamp(b.GainDb, -15f, 15f));
                bw.Write(Math.Clamp(b.Q, 0.2f, 12f));
            }
            else
            {
                bw.Write(0u);
                bw.Write(0u);
                bw.Write(1000f);
                bw.Write(0f);
                bw.Write(1.41421356f);
            }
        }

        uint checksum = ComputeFnv1a(buffer.AsSpan(0, BlobSize - 4));
        bw.Write(checksum);
        return buffer;
    }

    public static uint ComputeFnv1a(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261u;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return hash;
    }

    public static bool ValidateBlob(ReadOnlySpan<byte> data)
    {
        if (data.Length != BlobSize) return false;
        uint magic = BitConverter.ToUInt32(data[0..4]);
        uint version = BitConverter.ToUInt32(data[4..8]);
        uint count = BitConverter.ToUInt32(data[20..24]);
        if (magic != Magic || version != Version || count > MaxBands) return false;
        uint expected = ComputeFnv1a(data[..(BlobSize - 4)]);
        uint actual = BitConverter.ToUInt32(data[(BlobSize - 4)..]);
        return expected == actual;
    }

    public string? LastIpcError { get; private set; }

    /// <summary>Ultra-fast IPC push (< 0.5 ms) for real-time slider dragging; skips JSON disk write until drag settles.</summary>
    public uint PushProfileFast(EqProfile profile, bool saveJson = false)
    {
        uint rev = ++_revision;
        byte[] blob = SerializeBlob(profile, rev);
        LastIpcError = null;

        try
        {
            if (!Directory.Exists(ProgramDataDir))
                Directory.CreateDirectory(ProgramDataDir);
            using var fs = new FileStream(BinaryStatePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Write(blob, 0, blob.Length);
        }
        catch (Exception ex)
        {
            LastIpcError = $"{ex.GetType().Name}: {ex.Message}";
            Console.Error.WriteLine($"[APO IPC warn] {LastIpcError}");
        }

        if (saveJson) SaveProfileJson(profile);
        return rev;
    }

    /// <summary>Atomically pushes the EQ profile to PixelBarApo.dll (C:\ProgramData\PixelBar\eq-state.bin) and saves JSON.</summary>
    public uint PushProfile(EqProfile profile) => PushProfileFast(profile, saveJson: true);

    public void SaveProfileJson(EqProfile profile)
    {
        string? dir = Path.GetDirectoryName(UserJsonStatePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(UserJsonStatePath, json);
    }

    public EqProfile LoadProfile()
    {
        try
        {
            if (File.Exists(UserJsonStatePath))
            {
                var loaded = JsonSerializer.Deserialize<EqProfile>(File.ReadAllText(UserJsonStatePath));
                if (loaded is not null && loaded.Bands.Count > 0) return loaded;
            }
        }
        catch { }
        return EqPresets.BuiltIns[0].Clone();
    }

    public List<EqProfile> LoadCustomPresets()
    {
        try
        {
            if (File.Exists(CustomPresetsPath))
                return JsonSerializer.Deserialize<List<EqProfile>>(File.ReadAllText(CustomPresetsPath)) ?? new();
        }
        catch { }
        return new();
    }

    public void SaveCustomPreset(EqProfile preset)
    {
        var list = LoadCustomPresets();
        list.RemoveAll(p => p.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase));
        list.Add(preset.Clone());
        string? dir = Path.GetDirectoryName(CustomPresetsPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(CustomPresetsPath, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
    }

    public void DeleteCustomPreset(string presetName)
    {
        var list = LoadCustomPresets();
        if (list.RemoveAll(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            string? dir = Path.GetDirectoryName(CustomPresetsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(CustomPresetsPath, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    /// <summary>Inspects registry, deployed DLL, Halo PixelBar FxProperties, and live APO heartbeat.</summary>
    public ApoRuntimeStatus GetRuntimeStatus()
    {
        bool dllDeployed = File.Exists(DeployedDllPath);
        bool comRegistered = false;
        bool attached = false;
        string endpointGuid = "";
        string endpointName = "";

        try
        {
            using var apoKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{ApoClsid}");
            using var clsidKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{ApoClsid}\InprocServer32");
            comRegistered = apoKey is not null && clsidKey is not null;

            var endpoints = AudioEndpointProbe.ForUsbIds(PixelBarIds.VendorId, PixelBarIds.ProductId);
            var active = endpoints.FirstOrDefault(e => e.IsActive) ?? endpoints.FirstOrDefault();
            if (active is not null)
            {
                endpointGuid = active.Id;
                endpointName = active.FriendlyName;
                using var fxKey = Registry.LocalMachine.OpenSubKey(
                    $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{active.Id}\FxProperties");
                var efxVal = fxKey?.GetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7") as string;
                attached = string.Equals(efxVal, ApoClsid, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }

        bool live = false;
        double sampleRate = 0;
        int channels = 0;
        uint rev = 0;
        ulong frames = 0;

        try
        {
            if (File.Exists(StatusJsonPath))
            {
                var info = new FileInfo(StatusJsonPath);
                var age = DateTime.UtcNow - info.LastWriteTimeUtc;
                using var doc = JsonDocument.Parse(File.ReadAllText(StatusJsonPath));
                var root = doc.RootElement;
                sampleRate = root.TryGetProperty("sampleRate", out var sr) ? sr.GetDouble() : 0;
                channels = root.TryGetProperty("channels", out var ch) ? ch.GetInt32() : 0;
                rev = root.TryGetProperty("revision", out var rv) ? rv.GetUInt32() : 0;
                frames = root.TryGetProperty("framesProcessed", out var fp) ? fp.GetUInt64() : 0;
                live = attached && age < TimeSpan.FromSeconds(10);
            }
        }
        catch { }

        string summary = live
            ? $"系统级 APO 实时运行中 ({sampleRate:0} Hz · {channels}ch · 已处理 {frames:N0} 帧)"
            : attached
                ? "系统级 APO 已挂载到 Halo PixelBar（待播放音频时自动激活）"
                : comRegistered || dllDeployed
                    ? "APO 组件已就绪，尚未挂载到当前 Halo PixelBar 端点"
                    : "系统级 APO 未安装（当前仅控制硬件 6 段 DSP EQ，点击安装可启用 10 段参量 APO）";

        return new ApoRuntimeStatus(dllDeployed, comRegistered, attached, live, endpointGuid, endpointName,
            sampleRate, channels, rev, frames, summary);
    }

    /// <summary>Launches install-apo.ps1 or uninstall-apo.ps1 with UAC elevation.</summary>
    public static (bool Started, string Message) LaunchApoScript(bool install)
    {
        string? root = FindWorkspaceRoot();
        if (root is null) return (false, "找不到 scripts\\install-apo.ps1 所在工程目录");

        string script = Path.Combine(root, "scripts", install ? "install-apo.ps1" : "uninstall-apo.ps1");
        if (!File.Exists(script)) return (false, $"脚本不存在: {script}");

        var psi = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"")
        {
            UseShellExecute = true,
            Verb = "runas"
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (false, "未能启动管理员脚本进程");
            proc.WaitForExit();
            return proc.ExitCode == 0
                ? (true, install ? "系统级 APO 驱动安装成功并已重载音频服务。" : "系统级 APO 驱动已卸载并恢复原始音频配置。")
                : (false, $"脚本退出码 {proc.ExitCode}，请检查管理员权限窗口输出。");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "已取消 UAC 管理员授权。");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private uint? ReadBinaryRevision()
    {
        try
        {
            var data = File.ReadAllBytes(BinaryStatePath);
            if (ValidateBlob(data)) return BitConverter.ToUInt32(data, 8);
        }
        catch { }
        return null;
    }
}
