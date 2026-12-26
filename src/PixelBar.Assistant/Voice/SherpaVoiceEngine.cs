using System.Text.RegularExpressions;
using NAudio.Wave;
using PixelBar.Driver.Audio;
using SherpaOnnx;

namespace PixelBar.Assistant.Voice;

public enum VoiceEngineState
{
    Off,
    IdleWakeListening,
    CapturingCommand,
    Recognizing,
    Suspended
}

/// <summary>
/// Ultra-low-CPU offline Chinese/English voice engine powered by Sherpa-ONNX:
///   1. Silero VAD (0.6 MB) — detects speech activity (~0.3% idle CPU)
///   2. Zipformer Chinese Keyword Spotter (5 MB INT8) — listens for "你好小再 / 小再 / 花再" (~1% CPU)
///   3. SenseVoice-Small INT8 (155 MB) — high-accuracy offline ZH+EN ASR (~0.15s per utterance, 0% idle CPU)
/// Supports both hands-free Wake-Word mode and One-Click Push-to-Talk mode.
/// </summary>
public sealed class SherpaVoiceEngine : IDisposable
{
    private const int SampleRate = 16000;
    private const int VadWindowSamples = 512; // 32 ms at 16 kHz

    private readonly string _modelsRoot;
    private readonly object _stateLock = new();
    private readonly object _asrLock = new();

    private WaveIn? _waveIn;
    private VoiceActivityDetector? _vad;
    private KeywordSpotter? _kws;
    private OnlineStream? _kwsStream;
    private OfflineRecognizer? _senseVoice;

    private readonly List<float> _vadAccum = new(1024);
    private readonly List<float> _captureBuffer = new(SampleRate * 10);

    private VoiceEngineState _state = VoiceEngineState.Off;
    private bool _wakeModeEnabled;
    private bool _speechStartedInCapture;
    private DateTime _captureStartedAt;
    private DateTime _lastSpeechAt;
    private bool _disposed;

    public float MicGain { get; set; } = 2.6f;
    public string ActiveMicName { get; private set; } = "未启动";
    public VoiceEngineState State { get { lock (_stateLock) return _state; } }

    public event Action<VoiceEngineState>? StateChanged;
    public event Action<string>? WakeWordDetected;
    public event Action<string>? CommandTranscribed;
    public event Action<string>? StatusMessage;
    public event Action<float>? MicLevelChanged;

    public SherpaVoiceEngine(string? modelsRoot = null)
    {
        _modelsRoot = modelsRoot ?? ResolveSherpaModelsDir();
    }

    public static string ResolveSherpaModelsDir()
    {
        string? root = ApoStateClient.FindWorkspaceRoot();
        if (root is not null)
        {
            string p = Path.Combine(root, "models", "sherpa");
            if (Directory.Exists(p)) return p;
        }
        return @"e:\PixelBar\models\sherpa";
    }

    public bool ModelsAvailable =>
        File.Exists(VadModelPath) &&
        File.Exists(KwsEncoderPath) &&
        File.Exists(SenseVoiceModelPath);

    private string VadModelPath => Path.Combine(_modelsRoot, "silero_vad.onnx");
    private string KwsDir => Path.Combine(_modelsRoot, "sherpa-onnx-kws-zipformer-wenetspeech-3.3M-2024-01-01");
    private string KwsEncoderPath => Path.Combine(KwsDir, "encoder-epoch-12-avg-2-chunk-16-left-64.int8.onnx");
    private string KwsDecoderPath => Path.Combine(KwsDir, "decoder-epoch-12-avg-2-chunk-16-left-64.int8.onnx");
    private string KwsJoinerPath => Path.Combine(KwsDir, "joiner-epoch-12-avg-2-chunk-16-left-64.int8.onnx");
    private string KwsTokensPath => Path.Combine(KwsDir, "tokens.txt");
    private string KwsKeywordsPath => Path.Combine(_modelsRoot, "keywords-pixelbar.txt");

    private string SenseVoiceDir => Path.Combine(_modelsRoot, "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17");
    private string SenseVoiceModelPath => Path.Combine(SenseVoiceDir, "model.int8.onnx");
    private string SenseVoiceTokensPath => Path.Combine(SenseVoiceDir, "tokens.txt");

    /// <summary>Enables hands-free "小再" wake-word monitoring (~1% CPU).</summary>
    public void EnableWakeListening()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureVadAndKwsLoaded();
            _wakeModeEnabled = true;
            EnsureMicStarted();
            SetStateLocked(VoiceEngineState.IdleWakeListening);
        }
        // Pre-warm SenseVoice in background so the very first command has zero cold-start delay
        _ = Task.Run(EnsureSenseVoiceLoaded);
    }

    /// <summary>Stops microphone capture completely (0% extra CPU).</summary>
    public void DisableListening()
    {
        lock (_stateLock)
        {
            _wakeModeEnabled = false;
            StopMicLocked();
            _captureBuffer.Clear();
            SetStateLocked(VoiceEngineState.Off);
        }
    }

    /// <summary>Starts capturing a single voice command immediately (one-click mic button, no wake word needed).</summary>
    public void StartManualCapture()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureVadLoaded();
            EnsureMicStarted();
            BeginCaptureLocked();
        }
        _ = Task.Run(EnsureSenseVoiceLoaded);
    }

    /// <summary>Finishes an active voice capture early and transcribes immediately.</summary>
    public void FinishCaptureNow()
    {
        float[]? samples = null;
        lock (_stateLock)
        {
            if (_state != VoiceEngineState.CapturingCommand) return;
            samples = _captureBuffer.ToArray();
            _captureBuffer.Clear();
            SetStateLocked(VoiceEngineState.Recognizing);
        }
        if (samples is not null) _ = Task.Run(() => TranscribeAndEmit(samples));
    }

    /// <summary>Temporarily ignores mic audio while the assistant is speaking via TTS.</summary>
    public void Suspend()
    {
        lock (_stateLock)
        {
            if (_state == VoiceEngineState.Off) return;
            _captureBuffer.Clear();
            _vad?.Reset();
            ResetKwsStreamLocked();
            SetStateLocked(VoiceEngineState.Suspended);
        }
    }

    /// <summary>Resumes wake-word listening (or turns mic off if only manual PTT was used).</summary>
    public void Resume()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _vad?.Reset();
            ResetKwsStreamLocked();
            if (_wakeModeEnabled)
            {
                EnsureMicStarted();
                SetStateLocked(VoiceEngineState.IdleWakeListening);
            }
            else
            {
                StopMicLocked();
                SetStateLocked(VoiceEngineState.Off);
            }
        }
    }

    /// <summary>Offline self-test helper: runs SenseVoice-Small INT8 on 16kHz float samples.</summary>
    public string RecognizeSamples(float[] samples)
    {
        if (samples.Length < SampleRate / 5) return "";
        EnsureSenseVoiceLoaded();
        lock (_asrLock)
        {
            if (_senseVoice is null) return "";
            using var stream = _senseVoice.CreateStream();
            stream.AcceptWaveform(SampleRate, samples);
            _senseVoice.Decode(stream);
            return CleanTranscript(stream.Result.Text);
        }
    }

    /// <summary>Offline self-test helper: tests KWS wake-word detection on 16kHz float samples.</summary>
    public string TestWakeSpotter(float[] samples)
    {
        EnsureVadAndKwsLoaded();
        using var stream = _kws!.CreateStream();
        stream.AcceptWaveform(SampleRate, samples);
        // Append 0.4s trailing silence so the final syllable flushes cleanly
        stream.AcceptWaveform(SampleRate, new float[SampleRate * 4 / 10]);
        stream.InputFinished();
        while (_kws.IsReady(stream))
        {
            _kws.Decode(stream);
            var res = _kws.GetResult(stream);
            if (!string.IsNullOrWhiteSpace(res.Keyword))
                return res.Keyword;
        }
        return "";
    }

    private void EnsureVadLoaded()
    {
        if (_vad is not null) return;
        if (!File.Exists(VadModelPath))
            throw new FileNotFoundException($"缺少 Silero VAD 模型: {VadModelPath}");

        var cfg = new VadModelConfig
        {
            SampleRate = SampleRate,
            NumThreads = 1,
            Provider = "cpu",
            Debug = 0,
            SileroVad = new SileroVadModelConfig
            {
                Model = VadModelPath,
                Threshold = 0.45f,
                MinSilenceDuration = 0.75f,
                MinSpeechDuration = 0.15f,
                WindowSize = VadWindowSamples,
                MaxSpeechDuration = 10.0f
            }
        };
        _vad = new VoiceActivityDetector(cfg, 15.0f);
    }

    private void EnsureVadAndKwsLoaded()
    {
        EnsureVadLoaded();
        if (_kws is not null) return;
        if (!File.Exists(KwsEncoderPath))
            throw new FileNotFoundException($"缺少中文唤醒词模型: {KwsEncoderPath}");

        var cfg = new KeywordSpotterConfig
        {
            FeatConfig = new FeatureConfig { SampleRate = SampleRate, FeatureDim = 80 },
            ModelConfig = new OnlineModelConfig
            {
                Transducer = new OnlineTransducerModelConfig
                {
                    Encoder = KwsEncoderPath,
                    Decoder = KwsDecoderPath,
                    Joiner = KwsJoinerPath
                },
                Tokens = KwsTokensPath,
                NumThreads = 1,
                Provider = "cpu",
                Debug = 0
            },
            MaxActivePaths = 4,
            NumTrailingBlanks = 1,
            KeywordsScore = 1.5f,
            KeywordsThreshold = 0.25f,
            KeywordsFile = KwsKeywordsPath
        };
        _kws = new KeywordSpotter(cfg);
        _kwsStream = _kws.CreateStream();
    }

    private void EnsureSenseVoiceLoaded()
    {
        lock (_asrLock)
        {
            if (_senseVoice is not null || _disposed) return;
            if (!File.Exists(SenseVoiceModelPath))
                throw new FileNotFoundException($"缺少 SenseVoice 识别模型: {SenseVoiceModelPath}");

            var cfg = new OfflineRecognizerConfig
            {
                FeatConfig = new FeatureConfig { SampleRate = SampleRate, FeatureDim = 80 },
                ModelConfig = new OfflineModelConfig
                {
                    SenseVoice = new OfflineSenseVoiceModelConfig
                    {
                        Model = SenseVoiceModelPath,
                        Language = "auto",
                        UseInverseTextNormalization = 1
                    },
                    Tokens = SenseVoiceTokensPath,
                    NumThreads = 2,
                    Provider = "cpu",
                    Debug = 0
                },
                DecodingMethod = "greedy_search"
            };
            _senseVoice = new OfflineRecognizer(cfg);
            StatusMessage?.Invoke("SenseVoice 离线语音引擎已就绪");
        }
    }

    private void EnsureMicStarted()
    {
        if (_waveIn is not null) return;

        int deviceIndex = FindPixelBarMicIndex();
        ActiveMicName = deviceIndex >= 0
            ? WaveIn.GetCapabilities(deviceIndex).ProductName
            : "系统默认麦克风";

        _waveIn = new WaveIn
        {
            DeviceNumber = deviceIndex >= 0 ? deviceIndex : 0,
            WaveFormat = new WaveFormat(SampleRate, 16, 1),
            BufferMilliseconds = 64
        };
        _waveIn.DataAvailable += OnMicDataAvailable;
        _waveIn.StartRecording();
    }

    private void StopMicLocked()
    {
        if (_waveIn is null) return;
        try
        {
            _waveIn.DataAvailable -= OnMicDataAvailable;
            _waveIn.StopRecording();
            _waveIn.Dispose();
        }
        catch { }
        _waveIn = null;
    }

    private static int FindPixelBarMicIndex()
    {
        int count = WaveIn.DeviceCount;
        for (int i = 0; i < count; i++)
        {
            string name = WaveIn.GetCapabilities(i).ProductName;
            if (name.Contains("PixelBar", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Halo", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("花再", StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return count > 0 ? 0 : -1;
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded < 2) return;

        int sampleCount = e.BytesRecorded / 2;
        var samples = new float[sampleCount];
        float gain = MicGain;
        double sumSq = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            short s = (short)(e.Buffer[i * 2] | (e.Buffer[i * 2 + 1] << 8));
            float f = Math.Clamp((s / 32768.0f) * gain, -1.0f, 1.0f);
            samples[i] = f;
            sumSq += f * f;
        }
        float rms = (float)Math.Sqrt(sumSq / sampleCount);
        MicLevelChanged?.Invoke(rms);

        string? detectedKeyword = null;
        float[]? finishedUtterance = null;

        lock (_stateLock)
        {
            if (_disposed || _state is VoiceEngineState.Off or VoiceEngineState.Suspended or VoiceEngineState.Recognizing)
                return;

            if (_state == VoiceEngineState.IdleWakeListening)
            {
                // Run Silero VAD first; only wake KWS when speech or residual audio is active
                bool speechNow = FeedVadLocked(samples);
                if ((speechNow || rms > 0.015f) && _kws is not null && _kwsStream is not null)
                {
                    _kwsStream.AcceptWaveform(SampleRate, samples);
                    while (_kws.IsReady(_kwsStream))
                    {
                        _kws.Decode(_kwsStream);
                        var res = _kws.GetResult(_kwsStream);
                        if (!string.IsNullOrWhiteSpace(res.Keyword))
                        {
                            detectedKeyword = res.Keyword;
                            _kws.Reset(_kwsStream);
                            BeginCaptureLocked();
                            break;
                        }
                    }
                }
            }
            else if (_state == VoiceEngineState.CapturingCommand)
            {
                _captureBuffer.AddRange(samples);
                bool speechNow = FeedVadLocked(samples) || rms > 0.032f;
                var now = DateTime.UtcNow;

                if (speechNow)
                {
                    _speechStartedInCapture = true;
                    _lastSpeechAt = now;
                }

                double elapsedSec = (now - _captureStartedAt).TotalSeconds;
                double silenceSec = (now - _lastSpeechAt).TotalSeconds;

                bool doneSpeaking = _speechStartedInCapture && silenceSec >= 0.90 && _captureBuffer.Count >= SampleRate / 2;
                bool startTimeout = !_speechStartedInCapture && elapsedSec >= 5.5;
                bool maxDuration = elapsedSec >= 10.0;

                if (doneSpeaking || startTimeout || maxDuration)
                {
                    finishedUtterance = _speechStartedInCapture ? _captureBuffer.ToArray() : Array.Empty<float>();
                    _captureBuffer.Clear();
                    SetStateLocked(VoiceEngineState.Recognizing);
                }
            }
        }

        if (detectedKeyword is not null)
            WakeWordDetected?.Invoke(detectedKeyword);

        if (finishedUtterance is not null)
            _ = Task.Run(() => TranscribeAndEmit(finishedUtterance));
    }

    private bool FeedVadLocked(float[] samples)
    {
        if (_vad is null) return false;
        _vadAccum.AddRange(samples);
        while (_vadAccum.Count >= VadWindowSamples)
        {
            var chunk = _vadAccum.GetRange(0, VadWindowSamples).ToArray();
            _vadAccum.RemoveRange(0, VadWindowSamples);
            _vad.AcceptWaveform(chunk);
            while (!_vad.IsEmpty()) _vad.Pop(); // keep internal queue bounded
        }
        return _vad.IsSpeechDetected();
    }

    private void BeginCaptureLocked()
    {
        _captureBuffer.Clear();
        _vadAccum.Clear();
        _vad?.Reset();
        _speechStartedInCapture = false;
        _captureStartedAt = DateTime.UtcNow;
        _lastSpeechAt = _captureStartedAt;
        SetStateLocked(VoiceEngineState.CapturingCommand);
    }

    private void ResetKwsStreamLocked()
    {
        if (_kws is not null && _kwsStream is not null)
        {
            try { _kws.Reset(_kwsStream); } catch { }
        }
    }

    private void TranscribeAndEmit(float[] samples)
    {
        string transcript = "";
        try
        {
            if (samples.Length >= SampleRate / 4)
                transcript = RecognizeSamples(samples);
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke($"语音识别异常: {ex.Message}");
        }

        CommandTranscribed?.Invoke(transcript);
    }

    private void SetStateLocked(VoiceEngineState next)
    {
        if (_state == next) return;
        _state = next;
        StateChanged?.Invoke(next);
    }

    /// <summary>Cleans SenseVoice output (strips leading wake-word echo and stray spaces).</summary>
    public static string CleanTranscript(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        // Strip leading wake word if user spoke "小再，下一首歌" in one breath
        s = Regex.Replace(s, @"^(你好)?(小再同学|小再小再|花再花再|小再|小在|花再|小崽)[，,。、！!\s]*", "");
        return s.Trim();
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            StopMicLocked();
            _kwsStream?.Dispose();
            _kws?.Dispose();
            _vad?.Dispose();
        }
        lock (_asrLock)
        {
            _senseVoice?.Dispose();
            _senseVoice = null;
        }
    }
}
