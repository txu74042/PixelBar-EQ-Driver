using PixelBar.Driver.Audio;
using PixelBar.Driver.Protocol;

namespace PixelBar.Driver;

/// <summary>
/// Thread-safe, low-latency controller with DECOUPLED pipelines:
///   1. Fast APO path (< 1 ms): writes eq-state.bin under _eqLock, never waits on USB HID!
///   2. Slow USB HID path (~150 ms/cmd): runs under _hidLock with latest-wins coalescing
///      so rapid slider drags NEVER pile up queues or stall the UI.
/// </summary>
public sealed class SpeakerController : IDisposable
{
    private readonly object _eqLock = new();
    private readonly object _hidLock = new();
    private PixelBarDevice? _device;
    private bool _disposed;

    public ApoStateClient ApoClient { get; }
    public EqProfile CurrentEq { get; private set; }
    public HardwareEqState LastHardwareEq { get; private set; } = HardwareEqState.CreateFlat();
    public int? LastVolume { get; private set; }

    /// <summary>Raised when external state changes (presets, AI tools, hardware refresh). Pass fromSlider=true to avoid snapping active drags.</summary>
    public event Action<bool>? StateChanged;

    public SpeakerController(string? configDir = null, bool autoConnect = true)
    {
        ApoClient = new ApoStateClient(configDir);
        CurrentEq = ApoClient.LoadProfile();
        if (autoConnect) TryConnect();
    }

    public bool IsHardwareConnected
    {
        get { lock (_hidLock) return _device is not null; }
    }

    public string HardwareProductName
    {
        get { lock (_hidLock) return _device?.Info.Product ?? "Halo PixelBar"; }
    }

    public bool TryConnect()
    {
        lock (_hidLock)
        {
            if (_disposed) return false;
            if (_device is not null) return true;
            try
            {
                _device = PixelBarDevice.Open();
                RefreshHardwareStateLocked();
                return true;
            }
            catch
            {
                _device = null;
                return false;
            }
        }
    }

    public void Reconnect()
    {
        lock (_hidLock)
        {
            _device?.Dispose();
            _device = null;
        }
        TryConnect();
        NotifyChanged(fromSlider: false);
    }

    public void RefreshHardwareState()
    {
        lock (_hidLock)
        {
            if (_device is null) TryConnect();
            else RefreshHardwareStateLocked();
        }
        NotifyChanged(fromSlider: false);
    }

    private void RefreshHardwareStateLocked()
    {
        if (_device is null) return;
        try
        {
            LastVolume = _device.QueryVolumeLevel();
        }
        catch
        {
            _device.Dispose();
            _device = null;
        }
    }

    // ---- Fast Software APO EQ (< 1 ms, never blocked by USB HID) ----

    public uint PushSoftwareEqFast(EqProfile profile, bool saveJson = true, bool fromSlider = true)
    {
        uint rev;
        lock (_eqLock)
        {
            CurrentEq = profile.Clone();
            rev = ApoClient.PushProfileFast(CurrentEq, saveJson);
        }
        if (!fromSlider) NotifyChanged(fromSlider: false);
        return rev;
    }

    public uint ApplySoftwareEq(EqProfile profile, bool? syncHardwareOverride = null)
    {
        uint rev;
        lock (_eqLock)
        {
            CurrentEq = profile.Clone();
            CurrentEq.SyncHardwareEq = false;
            rev = ApoClient.PushProfile(CurrentEq);
        }

        NotifyChanged(fromSlider: false);
        return rev;
    }

    public EqProfile? ApplyPreset(string presetName, bool? syncHardwareOverride = null)
    {
        var preset = EqPresets.FindByName(presetName)
            ?? ApoClient.LoadCustomPresets().FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase))?.Clone();
        if (preset is null) return null;

        lock (_eqLock)
        {
            preset.SyncHardwareEq = syncHardwareOverride ?? CurrentEq.SyncHardwareEq;
        }
        ApplySoftwareEq(preset, syncHardwareOverride);
        return preset;
    }

    public EqProfile AdjustTonalBalance(float bassDeltaDb = 0f, float lowMidDeltaDb = 0f, float vocalMidDeltaDb = 0f, float trebleDeltaDb = 0f)
    {
        EqProfile next;
        lock (_eqLock)
        {
            next = CurrentEq.Clone();
        }
        next.Name = "AI-Tuned";
        next.Description = "AI 智能微调";
        next.Enabled = true;

        float[] deltas =
        {
            bassDeltaDb,
            bassDeltaDb,
            bassDeltaDb * 0.65f + lowMidDeltaDb * 0.5f,
            lowMidDeltaDb,
            lowMidDeltaDb * 0.4f + vocalMidDeltaDb * 0.5f,
            vocalMidDeltaDb,
            vocalMidDeltaDb,
            vocalMidDeltaDb * 0.5f + trebleDeltaDb * 0.6f,
            trebleDeltaDb,
            trebleDeltaDb * 0.85f
        };

        for (int i = 0; i < Math.Min(next.Bands.Count, deltas.Length); i++)
        {
            next.Bands[i].GainDb = (float)Math.Round(Math.Clamp(next.Bands[i].GainDb + deltas[i], -12f, 12f), 1);
        }

        next.ApplyAutoPreamp();
        ApplySoftwareEq(next);
        return next;
    }

    // ---- Direct Hardware 6-Band DSP EQ ----

    public HardwareEqState? SetHardwareEqBand(byte bandIndex, int gainStep, bool readback = false)
    {
        lock (_hidLock)
        {
            if (!EnsureConnectedLocked()) return null;
            try
            {
                ushort freq = bandIndex < LastHardwareEq.Bands.Count
                    ? LastHardwareEq.Bands[bandIndex].FrequencyHz
                    : HardwareEqBand.DefaultFrequencies[Math.Clamp((int)bandIndex, 0, 5)];
                _device!.SetHardwareEqBand(bandIndex, freq, gainStep);

                if (readback)
                {
                    var updated = _device.QueryHardwareEq();
                    if (updated is not null) LastHardwareEq = updated;
                }
                else
                {
                    var list = LastHardwareEq.Bands.ToList();
                    if (bandIndex < list.Count)
                        list[bandIndex] = list[bandIndex] with { GainStep = Math.Clamp(gainStep, -6, 6) };
                    LastHardwareEq = LastHardwareEq with { Bands = list };
                }
            }
            catch
            {
                DropConnectionLocked();
                return null;
            }
        }
        if (readback) NotifyChanged(fromSlider: false);
        return LastHardwareEq;
    }

    public HardwareEqState? SetHardwareEqAll(IReadOnlyList<int> sixBandSteps, bool notify = true)
    {
        lock (_hidLock)
        {
            if (!EnsureConnectedLocked()) return null;
            try
            {
                var updated = _device!.SetHardwareEq(sixBandSteps);
                if (updated is not null) LastHardwareEq = updated;
            }
            catch
            {
                DropConnectionLocked();
                return null;
            }
        }
        if (notify) NotifyChanged(fromSlider: false);
        return LastHardwareEq;
    }

    public HardwareEqState? ResetHardwareEq()
    {
        lock (_hidLock)
        {
            if (!EnsureConnectedLocked()) return null;
            try
            {
                var updated = _device!.ResetHardwareEq();
                if (updated is not null) LastHardwareEq = updated;
            }
            catch
            {
                DropConnectionLocked();
                return null;
            }
        }
        NotifyChanged(fromSlider: false);
        return LastHardwareEq;
    }

    // ---- Volume, Lighting & Pixel Screen ----

    public int? SetVolume(int level, bool notify = true)
    {
        int clamped = Math.Clamp(level, 0, 16);
        lock (_hidLock)
        {
            if (!EnsureConnectedLocked()) return null;
            try
            {
                _device!.SetVolume((byte)clamped);
                LastVolume = clamped;
            }
            catch
            {
                DropConnectionLocked();
                return null;
            }
        }
        if (notify) NotifyChanged(fromSlider: false);
        return clamped;
    }

    public bool SetAmbientLight(PixelBarLightEffect effect, byte r, byte g, byte b,
        PixelBarLightBrightness brightness = PixelBarLightBrightness.High, byte speed = 5)
        => SetAmbientLight(effect, r, g, b, (byte)brightness, speed);

    public bool SetAmbientLight(PixelBarLightEffect effect, byte r, byte g, byte b,
        byte brightnessPercent, byte speed = 5)
    {
        lock (_hidLock)
        {
            if (!EnsureConnectedLocked()) return false;
            try
            {
                return _device!.SetAmbientLight(effect, r, g, b, brightnessPercent, speed);
            }
            catch
            {
                DropConnectionLocked();
                return false;
            }
        }
    }

    public bool SetScene(PixelBarScene scene, PixelBarTextColor color = PixelBarTextColor.White)
    {
        lock (_hidLock)
        {
            if (!EnsureConnectedLocked()) return false;
            try
            {
                _device!.SetScene(scene, color);
                return true;
            }
            catch
            {
                DropConnectionLocked();
                return false;
            }
        }
    }

    public bool SetScreenColor(byte r, byte g, byte b)
    {
        lock (_hidLock)
        {
            if (!EnsureConnectedLocked()) return false;
            try
            {
                _device!.SetScreenColor(r, g, b);
                return true;
            }
            catch
            {
                DropConnectionLocked();
                return false;
            }
        }
    }

    public bool ShowScreenText(string text, PixelBarTextColor color = PixelBarTextColor.Cyan,
        PixelBarLayout layout = PixelBarLayout.Center, bool applyLayout = true)
    {
        lock (_hidLock)
        {
            if (!EnsureConnectedLocked()) return false;
            try
            {
                _device!.ShowText(text, color, layout, applyLayout);
                return true;
            }
            catch
            {
                DropConnectionLocked();
                return false;
            }
        }
    }

    public bool PushPixelBitmap(byte[] encoded1064, byte r, byte g, byte b, bool selectWorkSlot = true)
    {
        lock (_hidLock)
        {
            if (!EnsureConnectedLocked()) return false;
            try
            {
                return _device!.PushPixelBitmap(encoded1064, r, g, b, selectWorkSlot);
            }
            catch
            {
                DropConnectionLocked();
                return false;
            }
        }
    }

    private bool EnsureConnectedLocked()
    {
        if (_disposed) return false;
        if (_device is not null) return true;
        try
        {
            _device = PixelBarDevice.Open();
            return true;
        }
        catch
        {
            _device = null;
            return false;
        }
    }

    private void DropConnectionLocked()
    {
        _device?.Dispose();
        _device = null;
    }

    private void NotifyChanged(bool fromSlider) => StateChanged?.Invoke(fromSlider);

    public void Dispose()
    {
        lock (_hidLock)
        {
            if (_disposed) return;
            _disposed = true;
            _device?.Dispose();
            _device = null;
        }
    }
}
