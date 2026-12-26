using PixelBar.Driver;
using PixelBar.Driver.Protocol;

namespace PixelBar.Assistant.Voice;

public sealed record VoiceUiStatus(VoiceEngineState EngineState, string BadgeText, bool IsSpeaking);

/// <summary>
/// Full XiaoAi / Tmall-Genie smart-speaker orchestrator for Halo PixelBar:
///   Wake / Mic Button -> Duck playing music -> Wake chime -> PixelBar LISTEN display
///   -> Silero VAD capture -> SenseVoice INT8 offline ASR -> AI 13-Tool Execution
///   -> Offline Multi-Voice Neural TTS -> Smoothly restore music -> Return PixelBar to Clock.
/// Uses monotonic turn generation IDs so Turn N+1 cleanly supersedes Turn N and never loses TTS playback.
/// </summary>
public sealed class SmartSpeakerCoordinator : IDisposable
{
    private readonly SpeakerController _controller;
    private readonly AiTuningAssistant _assistant;
    private readonly SherpaVoiceEngine _voice;
    private readonly OfflineNeuralTts _tts;
    private readonly AudioSessionDucker _ducker;
    private readonly object _turnLock = new();
    private CancellationTokenSource? _activeTurnCts;
    private CancellationTokenSource? _clockRestoreCts;
    private long _activeTurnId;
    private bool _isSpeaking;
    private bool _disposed;

    public SherpaVoiceEngine VoiceEngine => _voice;
    public OfflineNeuralTts Tts => _tts;
    public bool SpeakReplies { get; set; } = true;
    public bool ModelsAvailable => _voice.ModelsAvailable;

    public event Action<VoiceUiStatus>? StatusChanged;
    public event Action<string>? UserVoiceTranscribed;
    public event Action<AssistantTurnResult>? AssistantVoiceReplied;
    public event Action<string>? TimerAlertTriggered;
    public event Action<VoiceProfile>? VoiceProfileChanged;
    public event Action<string>? VoiceWarning;

    /// <summary>Optional hook so voice turns never clobber active Lyrics / PC Monitor / Pomodoro displays.</summary>
    public Func<bool>? IsExternalScreenModeActive { get; set; }
    public Action? ResumeExternalScreenRequested { get; set; }

    public SmartSpeakerCoordinator(SpeakerController controller, AiTuningAssistant assistant)
    {
        _controller = controller;
        _assistant = assistant;
        _voice = new SherpaVoiceEngine { MicGain = assistant.Config.MicGain };
        _tts = new OfflineNeuralTts
        {
            VoiceId = assistant.Config.TtsVoice,
            Speed = assistant.Config.TtsSpeed
        };
        _ducker = new AudioSessionDucker();
        SpeakReplies = assistant.Config.SpeakVoiceReplies;

        _voice.StateChanged += _ => EmitStatus();
        _voice.WakeWordDetected += OnWakeDetected;
        _voice.CommandTranscribed += OnCommandTranscribed;
        _tts.PlaybackError += msg => VoiceWarning?.Invoke(msg);

        _assistant.Tools.TimerCompleted += OnTimerCompleted;
        _assistant.Tools.VoiceProfileChangeHandler = HandleToolVoiceChange;
    }

    public void SetWakeEnabled(bool enabled)
    {
        if (_disposed) return;
        if (enabled)
        {
            _voice.EnableWakeListening();
        }
        else
        {
            CancelActiveTurn();
            _tts.Stop();
            _ducker.Restore();
            _voice.DisableListening();
        }
        EmitStatus();
    }

    public void ToggleManualListen()
    {
        if (_disposed) return;
        if (_voice.State == VoiceEngineState.CapturingCommand)
        {
            _voice.FinishCaptureNow();
            return;
        }

        // Barge-in: supersede any in-flight turn immediately so old turn's finally cannot clobber this one
        Interlocked.Increment(ref _activeTurnId);
        CancelActiveTurn();
        _tts.Stop();
        _isSpeaking = false;

        _ducker.Duck(0.18f);
        ChimePlayer.PlayWakeChime();
        ShowScreenBestEffort("LISTEN", PixelBarTextColor.Cyan);
        _voice.StartManualCapture();
        EmitStatus();
    }

    public void StopSpeaking()
    {
        Interlocked.Increment(ref _activeTurnId);
        CancelActiveTurn();
        _tts.Stop();
        _ducker.Restore();
        _isSpeaking = false;
        _voice.Resume();
        EmitStatus();
    }

    public void ApplyVoiceConfig(AssistantConfig cfg)
    {
        SpeakReplies = cfg.SpeakVoiceReplies;
        _tts.VoiceId = cfg.TtsVoice;
        _tts.Speed = cfg.TtsSpeed;
        _voice.MicGain = cfg.MicGain;
    }

    /// <summary>Plays a short preview line in the currently selected timbre without self-triggering wake word.</summary>
    public async Task PreviewCurrentVoiceAsync()
    {
        if (_disposed || !_tts.ModelAvailable) return;
        long turnId = Interlocked.Increment(ref _activeTurnId);
        var cts = ReplaceActiveTurnCts();

        _tts.Stop();
        _voice.Suspend();
        _ducker.Duck(0.22f);
        _isSpeaking = true;
        EmitStatus();

        try
        {
            await _tts.PreviewCurrentVoiceAsync(cts.Token).ConfigureAwait(false);
        }
        finally
        {
            if (Volatile.Read(ref _activeTurnId) == turnId)
            {
                _isSpeaking = false;
                await Task.Delay(180).ConfigureAwait(false);
                if (Volatile.Read(ref _activeTurnId) == turnId)
                {
                    _ducker.Restore();
                    _voice.Resume();
                    EmitStatus();
                }
            }
        }
    }

    private (string VoiceId, string DisplayName) HandleToolVoiceChange(string request)
    {
        VoiceProfile picked = string.Equals(request, "next", StringComparison.OrdinalIgnoreCase)
            ? _tts.NextVoice()
            : _tts.ResolveProfile(request);

        _tts.VoiceId = picked.Id;
        _assistant.Config.TtsVoice = picked.Id;
        try { _assistant.Config.SaveSettings(); } catch { }
        VoiceProfileChanged?.Invoke(picked);
        return (picked.Id, picked.DisplayName);
    }

    private void OnWakeDetected(string keyword)
    {
        if (_disposed) return;
        Interlocked.Increment(ref _activeTurnId);
        CancelActiveTurn();
        _tts.Stop();
        _isSpeaking = false;

        _ducker.Duck(0.18f);
        ChimePlayer.PlayWakeChime();
        ShowScreenBestEffort("LISTEN", PixelBarTextColor.Cyan);
        EmitStatus();
    }

    private void OnCommandTranscribed(string text)
    {
        if (_disposed) return;
        long turnId = Interlocked.Increment(ref _activeTurnId);
        var cts = ReplaceActiveTurnCts();
        _ = Task.Run(() => HandleSpokenTurnAsync(text, turnId, cts.Token));
    }

    private async Task HandleSpokenTurnAsync(string text, long turnId, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested) return;

            if (string.IsNullOrWhiteSpace(text))
            {
                ChimePlayer.PlayEndListenChime();
                ScheduleClockRestore(1.5);
                return;
            }

            // Instant stop/barge-in phrase
            if (text is "算了" or "没事" or "取消" or "退下" or "闭嘴" or "别说了")
            {
                ChimePlayer.PlayEndListenChime();
                ScheduleClockRestore(1.0);
                return;
            }

            UserVoiceTranscribed?.Invoke(text);
            ShowScreenBestEffort("THINK...", PixelBarTextColor.Yellow);

            // Suspend mic while thinking & speaking so TTS never self-triggers
            _voice.Suspend();

            var turn = await _assistant.AskAsync(text, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || Volatile.Read(ref _activeTurnId) != turnId) return;

            AssistantVoiceReplied?.Invoke(turn);
            ShowScreenBestEffort("AI OK", PixelBarTextColor.Blue);

            if (SpeakReplies && !string.IsNullOrWhiteSpace(turn.ReplyText))
            {
                _isSpeaking = true;
                EmitStatus();
                try
                {
                    bool spoke = await _tts.SpeakAsync(turn.ReplyText, ct).ConfigureAwait(false);
                    if (!spoke && !ct.IsCancellationRequested)
                    {
                        VoiceWarning?.Invoke("本轮回复未能生成有效语音，请检查模型目录或音频设备。");
                    }
                }
                finally
                {
                    if (Volatile.Read(ref _activeTurnId) == turnId)
                    {
                        _isSpeaking = false;
                        EmitStatus();
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _activeTurnId) == turnId)
                AssistantVoiceReplied?.Invoke(new AssistantTurnResult($"语音处理出错：{ex.Message}", Array.Empty<ToolExecutionEvent>(), true));
        }
        finally
        {
            // Only clean up ducking & resume mic if no newer turn has taken over!
            if (Volatile.Read(ref _activeTurnId) == turnId)
            {
                await Task.Delay(220).ConfigureAwait(false);
                if (Volatile.Read(ref _activeTurnId) == turnId)
                {
                    _ducker.Restore();
                    ScheduleClockRestore(5.0);
                    _voice.Resume();
                    EmitStatus();
                }
            }
        }
    }

    private void OnTimerCompleted(string label)
    {
        _ = Task.Run(async () =>
        {
            long turnId = Interlocked.Increment(ref _activeTurnId);
            var cts = ReplaceActiveTurnCts();

            string msg = string.IsNullOrWhiteSpace(label) ? "时间到了！" : $"「{label}」时间到了！";
            TimerAlertTriggered?.Invoke(msg);
            _ducker.Duck(0.18f);
            ShowScreenBestEffort("TIME UP!", PixelBarTextColor.Yellow);
            _ = Task.Run(() => _controller.SetAmbientLight(PixelBarLightEffect.Breathing, 0xFF, 0x9F, 0x0A, 90, 8));
            ChimePlayer.PlayTimerAlarm();
            await Task.Delay(1600).ConfigureAwait(false);

            if (SpeakReplies && Volatile.Read(ref _activeTurnId) == turnId)
            {
                _voice.Suspend();
                _isSpeaking = true;
                EmitStatus();
                try { await _tts.SpeakAsync(msg, cts.Token).ConfigureAwait(false); }
                finally
                {
                    if (Volatile.Read(ref _activeTurnId) == turnId)
                    {
                        _isSpeaking = false;
                        _voice.Resume();
                        EmitStatus();
                    }
                }
            }

            if (Volatile.Read(ref _activeTurnId) == turnId)
            {
                _ducker.Restore();
                ScheduleClockRestore(5.0);
            }
        });
    }

    private CancellationTokenSource ReplaceActiveTurnCts()
    {
        lock (_turnLock)
        {
            try { _activeTurnCts?.Cancel(); } catch { }
            try { _activeTurnCts?.Dispose(); } catch { }
            _activeTurnCts = new CancellationTokenSource();
            return _activeTurnCts;
        }
    }

    private void CancelActiveTurn()
    {
        lock (_turnLock)
        {
            try { _activeTurnCts?.Cancel(); } catch { }
        }
    }

    private void ShowScreenBestEffort(string ascii, PixelBarTextColor color)
    {
        _clockRestoreCts?.Cancel();
        _ = Task.Run(() => _controller.ShowScreenText(ascii, color, PixelBarLayout.Center));
    }

    private void ScheduleClockRestore(double delaySeconds)
    {
        _clockRestoreCts?.Cancel();
        var cts = new CancellationTokenSource();
        _clockRestoreCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cts.Token).ConfigureAwait(false);
                if (!cts.IsCancellationRequested && !_assistant.Tools.HasActiveTimer)
                {
                    if (IsExternalScreenModeActive?.Invoke() == true)
                        ResumeExternalScreenRequested?.Invoke();
                    else
                        _controller.SetScene(PixelBarScene.Clock);
                }
            }
            catch { }
        });
    }

    private void EmitStatus()
    {
        var st = _voice.State;
        string text = _isSpeaking ? "播报中"
            : st switch
            {
                VoiceEngineState.IdleWakeListening => "待唤醒「小再」",
                VoiceEngineState.CapturingCommand => "正在聆听...",
                VoiceEngineState.Recognizing => "识别中...",
                VoiceEngineState.Suspended => "处理中...",
                _ => "语音已关"
            };
        StatusChanged?.Invoke(new VoiceUiStatus(st, text, _isSpeaking));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelActiveTurn();
        _clockRestoreCts?.Cancel();
        _assistant.Tools.TimerCompleted -= OnTimerCompleted;
        _assistant.Tools.VoiceProfileChangeHandler = null;
        _tts.Dispose();
        _voice.Dispose();
        _ducker.Dispose();
    }
}
