using System.Text;
using PixelBar.Driver.Hid;
using PixelBar.Driver.Interop;

namespace PixelBar.Driver.Protocol;

/// <summary>
/// Thread-safe user-mode HID driver for the 花再 Halo PixelBar desktop speaker
/// (USB 2D99:A160 / A106 — Jieli SoC, control collection usage page 0xFF14).
///
/// Owns the vendor HID control collection only. All transactions are serialized on an internal
/// gate because the firmware services one HID transaction at a time.
/// </summary>
public sealed class PixelBarDevice : IDisposable
{
    private readonly HidChannel _channel;
    private readonly object _ioLock = new();
    private long _lastTransactionEndTick;
    private byte? _lightArrayIndex;
    private bool _disposed;

    public HidDeviceInfo Info { get; }

    /// <summary>Round-trip time of the last request that got an answer, in milliseconds.</summary>
    public int LatencyMs { get; private set; } = -1;

    /// <summary>Every reply collected by the last request (the firmware may answer asynchronously).</summary>
    public List<(byte Command, byte[] Payload)> LastReplies { get; private set; } = new();

    private PixelBarDevice(HidDeviceInfo info, HidChannel channel)
    {
        Info = info;
        _channel = channel;
    }

    internal static void Trace(string message)
    {
        if (Environment.GetEnvironmentVariable("PIXELBAR_TRACE") is "1" or "true")
            Console.Error.WriteLine($"[trace] {message}");
    }

    /// <summary>Finds the control collection: usage page 0xFF14 usage 0x01 on a Jieli/2D99 device.</summary>
    public static HidDeviceInfo? Find()
    {
        var all = HidEnumerator.Enumerate();
        return all.FirstOrDefault(d => d.UsagePage == 0xFF14 && d.Usage == 0x01)
            ?? all.FirstOrDefault(d => d.InstanceId.Contains("MI_04&Col02", StringComparison.OrdinalIgnoreCase));
    }

    public static PixelBarDevice Open()
    {
        var info = Find() ?? throw new InvalidOperationException(
            "Halo PixelBar control interface (usage page 0xFF14) not found — check the USB data cable.");

        var channel = HidChannel.Open(info.DevicePath, info.InputReportByteLength);
        Trace($"opened {info.DevicePath}");
        return new PixelBarDevice(info, channel);
    }

    /// <summary>Writes one 64-byte report and returns the first device reply, if any.</summary>
    public (byte Command, byte[] Payload)? Send(byte command, ReadOnlySpan<byte> payload, int timeoutMs = 600)
    {
        var replies = SendAll(command, payload, timeoutMs);
        var exact = replies.FirstOrDefault(r => r.Command == command);
        if (exact != default) return exact;
        return replies.Count > 0 ? replies[0] : null;
    }

    /// <summary>
    /// Writes one report and collects every reply until the line goes quiet for
    /// <paramref name="quietMs"/> (or <paramref name="timeoutMs"/> elapses). Thread-safe.
    /// </summary>
    public List<(byte Command, byte[] Payload)> SendAll(byte command, ReadOnlySpan<byte> payload,
        int timeoutMs = 600, int quietMs = 150)
    {
        var packet = PixelBarFrame.Build(command, payload);

        lock (_ioLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Jieli HID firmware needs a short ~25 ms breathing gap between consecutive transactions
            long sinceLast = Environment.TickCount64 - _lastTransactionEndTick;
            if (_lastTransactionEndTick > 0 && sinceLast < 25)
                Thread.Sleep((int)(25 - sinceLast));

            Trace($"write cmd=0x{command:X2} len={payload.Length}");

            if (!_channel.Write(packet, 400, out int error))
                throw new IOException($"HID write failed (Win32 {error})");

            var replies = new List<(byte, byte[])>();
            LastReplies = replies;
            long deadline = Environment.TickCount64 + timeoutMs;
            while (true)
            {
                int remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 0) break;

                int wait = replies.Count == 0 ? remaining : Math.Min(remaining, quietMs);
                var report = _channel.Read(wait, out int readError);
                if (report is null)
                {
                    Trace($"read stop win32={readError} replies={replies.Count}");
                    break;
                }

                Trace($"read {report.Length}B");
                if (PixelBarFrame.IsResponse(report, out byte replyCommand, out byte[] response))
                    replies.Add((replyCommand, response));
            }
            _lastTransactionEndTick = Environment.TickCount64;
            return replies;
        }
    }

    // ---- Hardware Volume ----

    /// <summary>Queries the hardware volume. Returns raw payload [max, current] (null when unanswered).</summary>
    public byte[]? QueryVolume()
    {
        long started = Environment.TickCount64;
        var reply = Send((byte)PixelBarCommand.QueryVolume, ReadOnlySpan<byte>.Empty, 800);
        if (reply is not null) LatencyMs = (int)(Environment.TickCount64 - started);
        return reply?.Payload;
    }

    public int? QueryVolumeLevel()
    {
        var payload = QueryVolume();
        return payload is { Length: >= 2 } ? payload[1] : null;
    }

    public byte[]? SetVolume(byte level)
    {
        byte clamped = Math.Min(level, (byte)16);
        return Send((byte)PixelBarCommand.SetVolume, new[] { clamped }, 600)?.Payload;
    }

    // ---- Native Hardware 6-Band DSP EQ (0x43 / 0x44 / 0x45) ----

    /// <summary>Reads the speaker's live 6-band hardware DSP EQ (62, 250, 1000, 4000, 8000, 16000 Hz).</summary>
    public HardwareEqState? QueryHardwareEq()
    {
        var reply = Send((byte)PixelBarCommand.EqGet, ReadOnlySpan<byte>.Empty, 600);
        if (reply is null) return null;
        return HardwareEqState.TryParse(reply.Value.Payload, out var state) ? state : null;
    }

    /// <summary>Updates a single hardware EQ band (index 0..5, gainStep -6..+6).</summary>
    public bool SetHardwareEqBand(byte bandIndex, ushort frequencyHz, int gainStep)
    {
        if (bandIndex > 5) throw new ArgumentOutOfRangeException(nameof(bandIndex), "Hardware EQ supports bands 0..5.");
        var band = new HardwareEqBand(bandIndex, frequencyHz, Math.Clamp(gainStep, HardwareEqBand.MinStep, HardwareEqBand.MaxStep));
        var reply = Send((byte)PixelBarCommand.EqSet, band.ToWirePayload(), 500);
        return reply is not null && reply.Value.Payload.Length > 0 && reply.Value.Payload[0] == 0x01;
    }

    /// <summary>Writes all 6 hardware EQ bands sequentially and returns the confirmed readback state.</summary>
    public HardwareEqState? SetHardwareEq(IReadOnlyList<int> sixBandSteps, IReadOnlyList<ushort>? frequencies = null)
    {
        if (sixBandSteps.Count != 6)
            throw new ArgumentException("Hardware EQ requires exactly 6 band gain steps (-6..+6).", nameof(sixBandSteps));

        var freqs = frequencies ?? HardwareEqBand.DefaultFrequencies;
        for (int i = 0; i < 6; i++)
        {
            ushort f = i < freqs.Count ? freqs[i] : HardwareEqBand.DefaultFrequencies[i];
            SetHardwareEqBand((byte)i, f, sixBandSteps[i]);
            Thread.Sleep(25);
        }
        return QueryHardwareEq();
    }

    /// <summary>Resets all 6 hardware DSP EQ bands to flat (0 dB).</summary>
    public HardwareEqState? ResetHardwareEq()
    {
        var reply = Send((byte)PixelBarCommand.EqReset, ReadOnlySpan<byte>.Empty, 600);
        if (reply is not null && HardwareEqState.TryParse(reply.Value.Payload, out var state))
            return state;
        return QueryHardwareEq();
    }

    public string? QueryDeviceName()
    {
        var reply = Send((byte)PixelBarCommand.QueryDeviceName, ReadOnlySpan<byte>.Empty, 500);
        return reply is { Payload.Length: > 0 } ? Encoding.UTF8.GetString(reply.Value.Payload).TrimEnd('\0') : null;
    }

    public byte? QueryInputSource()
    {
        var reply = Send((byte)PixelBarCommand.QuerySource, ReadOnlySpan<byte>.Empty, 500);
        return reply is { Payload.Length: >= 1 } ? reply.Value.Payload[0] : null;
    }

    // ---- Dot-Matrix Screen & Ambient Lighting ----

    /// <summary>
    /// Pushes text (UTF-8, truncated to 46 bytes) using official TempoHub 1.3.1 wire spec:
    ///   1. 0xEF layout + RGB color FIRST (01 R G B 00 02 scroll align FF)
    ///   2. 0xE8 text payload SECOND with byte 0 ALWAYS 0x00 ([0x00, utf8_len, ...utf8])
    /// Sending a non-zero byte 0 on 0xE8 is invalid firmware input and can disrupt device audio!
    /// </summary>
    public byte[]? ShowText(string text, PixelBarTextColor color = PixelBarTextColor.Magenta,
        PixelBarLayout layout = PixelBarLayout.Left, bool applyLayout = true)
    {
        if (applyLayout) SetLayout(color, layout);

        var utf8 = PixelBarText.TruncateUtf8(text);
        var payload = new byte[2 + utf8.Length];
        payload[0] = 0x00; // MUST ALWAYS be 0x00 per TempoHub 1.3.1 USBPcap spec; color is in 0xEF!
        payload[1] = (byte)utf8.Length;
        utf8.CopyTo(payload, 2);

        return Send((byte)PixelBarCommand.Text, payload, 500)?.Payload;
    }

    public byte[]? SetLayout(PixelBarTextColor color, PixelBarLayout layout)
    {
        var (r, g, b) = color.ToRgb();
        var (scroll, mode) = layout.ToWire();
        byte[] payload = { 0x01, r, g, b, 0x00, 0x02, scroll, mode, 0xFF };
        return Send((byte)PixelBarCommand.Display, payload, 500)?.Payload;
    }

    public byte[]? SetScene(PixelBarScene scene, PixelBarTextColor color = PixelBarTextColor.White)
    {
        var (r, g, b) = color.ToRgb();
        if (scene == PixelBarScene.Clock)
        {
            // Official TempoHub 1.3.1 clock restore frame: 01 R G B 00 01 00 00 FF
            byte[] clockPayload = { 0x01, r, g, b, 0x00, 0x01, 0x00, 0x00, 0xFF };
            return Send((byte)PixelBarCommand.Display, clockPayload, 500)?.Payload;
        }
        byte[] payload = { 0x02, r, g, b, 0x00, 0x01, (byte)scene, 0xFF, 0xFF };
        return Send((byte)PixelBarCommand.Display, payload, 500)?.Payload;
    }

    public byte[]? SetScreenColor(byte r, byte g, byte b)
    {
        byte[] payload = { 0x03, r, g, b, 0x00, 0x00, 0xFF, 0xFF, 0xFF };
        return Send((byte)PixelBarCommand.Display, payload, 600)?.Payload;
    }

    /// <summary>
    /// Uploads a real 256x32 monochrome pixel bitmap (1064 bytes from <see cref="PixelBitmapEncoder.Encode"/>)
    /// to the Halo PixelBar display via official TempoHub 0xEF WORK-slot selection + 0x17 file transfer.
    /// What renders in the 256x32 buffer appears pixel-for-pixel identically on the physical speaker!
    /// </summary>
    public bool PushPixelBitmap(ReadOnlySpan<byte> encoded1064, byte r, byte g, byte b, bool selectWorkSlot = true)
    {
        const byte modePixel = 0x00;
        const byte stateStart = 0x00;
        const byte stateAppSendData = 0x01;
        const byte stateSendData = 0x02;
        const byte stateSendNext = 0x03;
        const byte stateEnd = 0x04;
        const byte stateCheckFinish = 0x05;
        const byte stateCursorError = 0x06;
        const byte stateCheckError = 0x07;
        const byte stateOtherError = 0x08;
        const int maxChunk = PixelBarFrame.MaxPayload - 4; // 46 bytes per HID report (<= 50B limit)

        if (encoded1064.Length == 0) return false;

        lock (_ioLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            long sinceLast = Environment.TickCount64 - _lastTransactionEndTick;
            if (_lastTransactionEndTick > 0 && sinceLast < 25)
                Thread.Sleep((int)(25 - sinceLast));

            DrainInputLocked();

            // 1. Select WORK scene slot (category=2, option=0) with desired LED RGB color so 0x17 displays immediately
            if (selectWorkSlot)
            {
                byte group = 0x00;
                WriteFrameLocked((byte)PixelBarCommand.QueryPixelState, ReadOnlySpan<byte>.Empty);
                var stateResp = ReadCommandLocked((byte)PixelBarCommand.QueryPixelState, null, 450);
                if (stateResp is { Length: > 4 }) group = stateResp[4];

                WriteFrameLocked((byte)PixelBarCommand.Display,
                    new byte[] { 0x02, r, g, b, group, 0x01, (byte)PixelBarScene.Work, 0xFF, 0xFF });
                ReadCommandLocked((byte)PixelBarCommand.Display, null, 800);

                WriteFrameLocked((byte)PixelBarCommand.Display,
                    new byte[] { 0x01, r, g, b, group, 0x01, (byte)PixelBarScene.Work, 0x00, 0xFF });
                ReadCommandLocked((byte)PixelBarCommand.Display, null, 800);
            }

            // 2. Send 0x17 START handshake
            int size = encoded1064.Length;
            WriteFrameLocked((byte)PixelBarCommand.PixelFile, new byte[]
            {
                modePixel,
                stateStart,
                (byte)((size >> 24) & 0xFF),
                (byte)((size >> 16) & 0xFF),
                (byte)((size >> 8) & 0xFF),
                (byte)(size & 0xFF)
            });

            var startAck = ReadCommandLocked((byte)PixelBarCommand.PixelFile, modePixel, 3000);
            if (startAck is null || startAck.Length < 2 || startAck[1] != stateAppSendData)
            {
                _lastTransactionEndTick = Environment.TickCount64;
                return false;
            }

            int requestedChunk = startAck.Length >= 4 ? ((startAck[2] << 8) | startAck[3]) : maxChunk;
            int chunkSize = requestedChunk <= 0 ? maxChunk : Math.Min(requestedChunk, maxChunk);

            // 3. Stream bitmap chunks with cursor-error retry support
            int pkgIndex = 0;
            int offset = 0;
            int retries = 0;
            var pktBuf = new byte[4 + chunkSize];

            while (retries < 16)
            {
                int remaining = size - offset;
                if (remaining <= 0)
                {
                    WriteFrameLocked((byte)PixelBarCommand.PixelFile, new byte[] { modePixel, stateEnd });
                    var fin = ReadCommandLocked((byte)PixelBarCommand.PixelFile, modePixel, 2000);
                    _lastTransactionEndTick = Environment.TickCount64;
                    return fin is { Length: >= 2 } && fin[1] == stateCheckFinish;
                }

                int take = Math.Min(chunkSize, remaining);
                pktBuf[0] = modePixel;
                pktBuf[1] = stateSendData;
                pktBuf[2] = (byte)((pkgIndex >> 8) & 0xFF);
                pktBuf[3] = (byte)(pkgIndex & 0xFF);
                encoded1064.Slice(offset, take).CopyTo(pktBuf.AsSpan(4, take));

                WriteFrameLocked((byte)PixelBarCommand.PixelFile, pktBuf.AsSpan(0, 4 + take));
                offset += take;
                pkgIndex++;

                bool sentLast = offset >= size;
                if (sentLast)
                    WriteFrameLocked((byte)PixelBarCommand.PixelFile, new byte[] { modePixel, stateEnd });

                var resp = ReadCommandLocked((byte)PixelBarCommand.PixelFile, modePixel, 3000);
                if (resp is null || resp.Length < 2)
                {
                    _lastTransactionEndTick = Environment.TickCount64;
                    return false;
                }

                byte st = resp[1];
                if (st == stateCheckFinish)
                {
                    _lastTransactionEndTick = Environment.TickCount64;
                    return true;
                }
                if (st == stateSendNext)
                {
                    if (sentLast)
                    {
                        var fin = ReadCommandLocked((byte)PixelBarCommand.PixelFile, modePixel, 2000);
                        _lastTransactionEndTick = Environment.TickCount64;
                        return fin is { Length: >= 2 } && fin[1] == stateCheckFinish;
                    }
                    continue;
                }
                if (st == stateCursorError && resp.Length >= 4)
                {
                    pkgIndex = (resp[2] << 8) | resp[3];
                    offset = Math.Clamp(pkgIndex * chunkSize, 0, size);
                    retries++;
                    continue;
                }
                if (st == stateCheckError || st == stateOtherError)
                {
                    _lastTransactionEndTick = Environment.TickCount64;
                    return false;
                }

                if (sentLast)
                {
                    var fin = ReadCommandLocked((byte)PixelBarCommand.PixelFile, modePixel, 2000);
                    _lastTransactionEndTick = Environment.TickCount64;
                    return fin is { Length: >= 2 } && fin[1] == stateCheckFinish;
                }

                _lastTransactionEndTick = Environment.TickCount64;
                return false;
            }

            _lastTransactionEndTick = Environment.TickCount64;
            return false;
        }
    }

    private void DrainInputLocked()
    {
        for (int i = 0; i < 8; i++)
        {
            if (_channel.Read(15, out _) is null) break;
        }
    }

    private void WriteFrameLocked(byte command, ReadOnlySpan<byte> payload)
    {
        var packet = PixelBarFrame.Build(command, payload);
        if (!_channel.Write(packet, 400, out int error))
            throw new IOException($"HID write failed (Win32 {error})");
    }

    private byte[]? ReadCommandLocked(byte expectedCommand, byte? expectedPayload0, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            int rem = (int)(deadline - Environment.TickCount64);
            if (rem <= 0) return null;

            var raw = _channel.Read(Math.Min(rem, 80), out _);
            if (raw is null) continue;

            if (!PixelBarFrame.IsResponse(raw, out byte cmd, out byte[] payload)) continue;
            if (cmd != expectedCommand) continue;
            if (expectedPayload0.HasValue && (payload.Length == 0 || payload[0] != expectedPayload0.Value)) continue;
            return payload;
        }
    }

    /// <summary>Queries ambient light state (0x6A). Byte 0 is the device-specific light_array_index (0x20 on PID_A160, 0x13 on PID_A106).</summary>
    public byte[]? QueryAmbientLight()
    {
        var reply = Send((byte)PixelBarCommand.QueryAmbientLight, ReadOnlySpan<byte>.Empty, 600);
        if (reply is { Payload.Length: >= 2 } && reply.Value.Payload[0] != 0)
            _lightArrayIndex = reply.Value.Payload[0];
        return reply?.Payload;
    }

    private byte ResolveLightArrayIndex()
    {
        if (_lightArrayIndex.HasValue) return _lightArrayIndex.Value;
        QueryAmbientLight();
        if (_lightArrayIndex.HasValue) return _lightArrayIndex.Value;
        // Fallback by hardware PID: PID_A160 uses 0x20, older PID_A106 uses 0x13
        return Info.ProductId == 0xA106 ? (byte)0x13 : (byte)0x20;
    }

    /// <summary>
    /// Sets abyss-mirror ambient lighting via 0x6B using the hardware-queried light_array_index
    /// (0x20 on PID_A160). Brightness is 0..100 (0x00..0x64). Returns true when device echoes the frame.
    /// </summary>
    public bool SetAmbientLight(PixelBarLightEffect effect, byte r, byte g, byte b,
        PixelBarLightBrightness brightness = PixelBarLightBrightness.High, byte speed = 5)
        => SetAmbientLight(effect, r, g, b, (byte)brightness, speed);

    public bool SetAmbientLight(PixelBarLightEffect effect, byte r, byte g, byte b,
        byte brightnessPercent, byte speed = 5)
    {
        byte arrayIdx = ResolveLightArrayIndex();

        byte[] payload;
        if (effect == PixelBarLightEffect.Off || brightnessPercent == 0)
        {
            payload = new byte[] { arrayIdx, (byte)PixelBarLightEffect.Off, 0x00, 0x00, 0x01, 0xFF, 0xFF };
        }
        else
        {
            byte bri = Math.Min(brightnessPercent, (byte)100);
            byte spd = effect == PixelBarLightEffect.Static
                ? (byte)0xFF
                : (byte)Math.Clamp((int)speed, 1, 10);
            payload = new byte[] { arrayIdx, (byte)effect, r, g, b, bri, spd };
        }

        var reply = Send((byte)PixelBarCommand.AmbientLight, payload, 500);
        return reply is { Payload.Length: >= 2 } && reply.Value.Payload[0] == arrayIdx;
    }

    public void Dispose()
    {
        lock (_ioLock)
        {
            if (_disposed) return;
            _disposed = true;
            _channel.Dispose();
        }
    }
}
