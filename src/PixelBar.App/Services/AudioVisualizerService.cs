using NAudio.Wave;
using PixelBar.Driver;
using PixelBar.Driver.Protocol;

namespace PixelBar.App.Services;

/// <summary>
/// Ultra-lightweight WASAPI Loopback real-time audio analyzer:
///   1. Computes 28 logarithmic FFT spectrum bars (32 Hz..16 kHz) at ~30 fps for the EQ Visualizer overlay.
///   2. Optionally drives Halo PixelBar's Abyss-Mirror ambient light in real-time sync with music beats.
///   3. Stops capture completely (0% CPU) when both Visualizer and Music-Reactive Lighting are disabled.
/// </summary>
public sealed class AudioVisualizerService : IDisposable
{
    private const int FftSize = 1024;
    private const int BandCount = 28;

    private readonly SpeakerController _controller;
    private readonly object _lock = new();
    private readonly float[] _ring = new float[FftSize];
    private readonly float[] _window = new float[FftSize];
    private readonly float[] _smoothBands = new float[BandCount];
    private readonly double[] _re = new double[FftSize];
    private readonly double[] _im = new double[FftSize];

#pragma warning disable CS0618 // NAudio 3.3 WasapiLoopbackCapture compatibility
    private WasapiLoopbackCapture? _capture;
    private int _ringPos;
    private int _sampleRate = 48000;
    private long _lastSpectrumEmitTick;
    private long _lastLightPushTick;
    private int _lightPushInFlight;
    private float _smoothEnergy;
    private float _huePhase;
    private bool _visualizerEnabled;
    private bool _musicLightEnabled;
    private bool _musicLightRainbow = true;
    private (byte R, byte G, byte B) _musicLightBaseColor = (0x0A, 0x84, 0xFF);
    private bool _disposed;

    public event Action<float[]>? SpectrumUpdated;
    public event Action<(byte R, byte G, byte B, byte Brightness)>? ReactiveLightUpdated;

    public bool VisualizerEnabled => _visualizerEnabled;
    public bool MusicLightEnabled => _musicLightEnabled;

    public AudioVisualizerService(SpeakerController controller)
    {
        _controller = controller;
        for (int i = 0; i < FftSize; i++)
            _window[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (FftSize - 1)));
    }

    public void SetVisualizerEnabled(bool enabled)
    {
        lock (_lock)
        {
            _visualizerEnabled = enabled;
            UpdateCaptureStateLocked();
        }
        if (!enabled)
        {
            Array.Clear(_smoothBands);
            SpectrumUpdated?.Invoke(Array.Empty<float>());
        }
    }

    public void SetMusicLightEnabled(bool enabled, bool rainbowMode = true, (byte R, byte G, byte B)? baseColor = null)
    {
        lock (_lock)
        {
            _musicLightEnabled = enabled;
            _musicLightRainbow = rainbowMode;
            if (baseColor.HasValue) _musicLightBaseColor = baseColor.Value;
            UpdateCaptureStateLocked();
        }
    }

    public void SetMusicLightStyle(bool rainbowMode, (byte R, byte G, byte B) baseColor)
    {
        lock (_lock)
        {
            _musicLightRainbow = rainbowMode;
            _musicLightBaseColor = baseColor;
        }
    }

    private void UpdateCaptureStateLocked()
    {
        bool needCapture = !_disposed && (_visualizerEnabled || _musicLightEnabled);
        if (needCapture && _capture is null)
        {
            try
            {
                var cap = new WasapiLoopbackCapture();
#pragma warning restore CS0618
                _sampleRate = cap.WaveFormat.SampleRate > 0 ? cap.WaveFormat.SampleRate : 48000;
                cap.DataAvailable += OnLoopbackData;
                cap.RecordingStopped += (_, _) => { };
                cap.StartRecording();
                _capture = cap;
            }
            catch
            {
                _capture = null;
            }
        }
        else if (!needCapture && _capture is not null)
        {
            try
            {
                _capture.DataAvailable -= OnLoopbackData;
                _capture.StopRecording();
                _capture.Dispose();
            }
            catch { }
            _capture = null;
        }
    }

    private void OnLoopbackData(object? sender, WaveInEventArgs e)
    {
        try
        {
            if (_disposed || e.BytesRecorded < 8 || _capture is null) return;
            var fmt = _capture.WaveFormat;
            int channels = Math.Max(1, fmt.Channels);

            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
            {
                int frameBytes = channels * 4;
                int frames = e.BytesRecorded / frameBytes;
                for (int f = 0; f < frames; f++)
                {
                    float sum = 0f;
                    int offset = f * frameBytes;
                    for (int c = 0; c < channels; c++)
                        sum += BitConverter.ToSingle(e.Buffer, offset + c * 4);
                    _ring[_ringPos] = sum / channels;
                    _ringPos = (_ringPos + 1) & (FftSize - 1);
                }
            }
            else if (fmt.BitsPerSample == 16)
            {
                int frameBytes = channels * 2;
                int frames = e.BytesRecorded / frameBytes;
                for (int f = 0; f < frames; f++)
                {
                    float sum = 0f;
                    int offset = f * frameBytes;
                    for (int c = 0; c < channels; c++)
                        sum += BitConverter.ToInt16(e.Buffer, offset + c * 2) / 32768f;
                    _ring[_ringPos] = sum / channels;
                    _ringPos = (_ringPos + 1) & (FftSize - 1);
                }
            }

            long now = Environment.TickCount64;
            if (now - _lastSpectrumEmitTick < 33) return; // ~30 fps
            _lastSpectrumEmitTick = now;

            ComputeBands(out float bass, out float mid, out float treble);

            if (_visualizerEnabled)
            {
                var copy = new float[BandCount];
                Array.Copy(_smoothBands, copy, BandCount);
                SpectrumUpdated?.Invoke(copy);
            }

            if (_musicLightEnabled && now - _lastLightPushTick >= 240)
            {
                _lastLightPushTick = now;
                PushReactiveLight(bass, mid, treble);
            }
        }
        catch { }
    }

    private void ComputeBands(out float bass, out float mid, out float treble)
    {
        int start = _ringPos;
        for (int i = 0; i < FftSize; i++)
        {
            float s = _ring[(start + i) & (FftSize - 1)] * _window[i];
            _re[i] = s;
            _im[i] = 0.0;
        }

        Fft(_re, _im);

        double minLog = Math.Log10(32.0);
        double maxLog = Math.Log10(16000.0);
        double binHz = (double)_sampleRate / FftSize;
        int half = FftSize / 2;

        float bassSum = 0, midSum = 0, trebleSum = 0;
        for (int b = 0; b < BandCount; b++)
        {
            double f0 = Math.Pow(10.0, minLog + (double)b / BandCount * (maxLog - minLog));
            double f1 = Math.Pow(10.0, minLog + (double)(b + 1) / BandCount * (maxLog - minLog));
            int k0 = Math.Clamp((int)Math.Floor(f0 / binHz), 1, half - 1);
            int k1 = Math.Clamp((int)Math.Ceiling(f1 / binHz), k0, half - 1);

            double magPeak = 0;
            for (int k = k0; k <= k1; k++)
            {
                double m = Math.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]) / (FftSize * 0.25);
                if (m > magPeak) magPeak = m;
            }

            // Convert magnitude to perceptually pleasing 0..1 bar height (-56 dB..0 dB)
            double db = 20.0 * Math.Log10(magPeak + 1e-6);
            float norm = (float)Math.Clamp((db + 54.0) / 50.0, 0.0, 1.0);

            // Fast attack, graceful release
            float prev = _smoothBands[b];
            float next = norm > prev ? prev + (norm - prev) * 0.58f : prev * 0.80f + norm * 0.20f;
            _smoothBands[b] = next;

            if (b < 7) bassSum += next;
            else if (b < 18) midSum += next;
            else trebleSum += next;
        }

        bass = bassSum / 7f;
        mid = midSum / 11f;
        treble = trebleSum / 10f;
    }

    private void PushReactiveLight(float bass, float mid, float treble)
    {
        if (Interlocked.CompareExchange(ref _lightPushInFlight, 1, 0) != 0) return;

        float energy = Math.Clamp(bass * 0.62f + mid * 0.28f + treble * 0.10f, 0f, 1f);
        _smoothEnergy = energy > _smoothEnergy
            ? _smoothEnergy + (energy - _smoothEnergy) * 0.65f
            : _smoothEnergy * 0.78f + energy * 0.22f;

        byte brightness = (byte)Math.Clamp((int)Math.Round(12 + _smoothEnergy * 88), 10, 100);
        byte r, g, b;
        if (_musicLightRainbow)
        {
            _huePhase = (_huePhase + 1.8f + bass * 14f) % 360f;
            (r, g, b) = HsvToRgb(_huePhase, 0.85f, 1.0f);
        }
        else
        {
            (r, g, b) = _musicLightBaseColor;
        }

        ReactiveLightUpdated?.Invoke((r, g, b, brightness));

        _ = Task.Run(() =>
        {
            try
            {
                _controller.SetAmbientLight(PixelBarLightEffect.Static, r, g, b, brightness, 0xFF);
            }
            finally
            {
                Interlocked.Exchange(ref _lightPushInFlight, 0);
            }
        });
    }

    private static (byte R, byte G, byte B) HsvToRgb(float h, float s, float v)
    {
        float c = v * s;
        float x = c * (1 - MathF.Abs((h / 60f) % 2 - 1));
        float m = v - c;
        (float r1, float g1, float b1) = h switch
        {
            < 60 => (c, x, 0f),
            < 120 => (x, c, 0f),
            < 180 => (0f, c, x),
            < 240 => (0f, x, c),
            < 300 => (x, 0f, c),
            _ => (c, 0f, x)
        };
        return ((byte)Math.Clamp((int)((r1 + m) * 255), 0, 255),
                (byte)Math.Clamp((int)((g1 + m) * 255), 0, 255),
                (byte)Math.Clamp((int)((b1 + m) * 255), 0, 255));
    }

    private static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenR = Math.Cos(ang);
            double wlenI = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double wR = 1.0, wI = 0.0;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j;
                    int v = u + half;
                    double tR = re[v] * wR - im[v] * wI;
                    double tI = re[v] * wI + im[v] * wR;
                    re[v] = re[u] - tR;
                    im[v] = im[u] - tI;
                    re[u] += tR;
                    im[u] += tI;
                    double nextWR = wR * wlenR - wI * wlenI;
                    wI = wR * wlenI + wI * wlenR;
                    wR = nextWR;
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _visualizerEnabled = false;
            _musicLightEnabled = false;
            UpdateCaptureStateLocked();
        }
    }
}
