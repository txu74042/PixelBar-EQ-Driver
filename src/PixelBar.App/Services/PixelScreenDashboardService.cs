using System.Text;
using PixelBar.Driver;
using PixelBar.Driver.Protocol;

namespace PixelBar.App.Services;

public enum PixelScreenMode
{
    Manual,
    Lyrics,
    DynamicBitmap
}

public enum LyricFlowMode
{
    Auto,
    ScrollRightToLeft,
    ScrollLeftToRight,
    Center,
    Left
}

public enum LyricTransitionStyle
{
    Fade,
    SlideUp,
    SlideHorizontal,
    Instant
}

public sealed record ScreenPreviewState(
    string Text,
    PixelBarTextColor Color,
    PixelBarLayout Layout,
    string ModeBadge,
    LyricTransitionStyle Transition = LyricTransitionStyle.Fade,
    bool IsLyricUpdate = false);

/// <summary>
/// Single-writer, conflict-free coordinator for Halo PixelBar dot-matrix screen modes:
///   - Live Synced Music Lyrics (fast 0xE8 text push)
///   - True 1:1 WYSIWYG 256x32 Pixel-Art Personalized Schemes (0x17 real bitmap upload + 0xEF native clock)
///   - Custom LED Text (0x17 crisp bitmap or 0xE8 scrolling text)
/// </summary>
public sealed class PixelScreenDashboardService : IDisposable
{
    private enum JobKind { Text, Scene, Bitmap }

    private sealed record ScreenFrameJob(
        long Generation,
        JobKind Kind,
        PixelBarScene Scene,
        string Text,
        PixelBarTextColor Color,
        PixelBarLayout Layout,
        byte[]? Bitmap1064 = null,
        bool SelectWorkSlot = true,
        string? StatusTitle = null);

    private readonly SpeakerController _controller;
    private readonly MusicLyricsService _lyrics;
    private readonly object _modeLock = new();
    private readonly object _pumpLock = new();

    private PixelScreenMode _mode = PixelScreenMode.Manual;
    private long _modeGeneration;
    private CancellationTokenSource? _modeCts;

    private PixelBarTextColor _lyricsColor = PixelBarTextColor.Cyan;
    private LyricFlowMode _lyricsFlow = LyricFlowMode.Auto;
    private LyricTransitionStyle _lyricsTransition = LyricTransitionStyle.Fade;

    private PixelScreenPreset? _activePreset;
    private PixelBarTextColor _galleryColor = PixelBarTextColor.Blue;

    private ScreenFrameJob? _pendingJob;
    private bool _pumpRunning;
    private string _lastSentText = "";
    private PixelBarLayout? _lastSentLayout;
    private PixelBarTextColor? _lastSentColor;
    private ScreenPreviewState? _lastPreview;
    private long _lastHardwareWriteTick;
    private bool _disposed;

    public PixelScreenMode ActiveMode { get { lock (_modeLock) return _mode; } }
    public MusicLyricsService LyricsService => _lyrics;
    public LyricFlowMode LyricsFlow => _lyricsFlow;
    public LyricTransitionStyle LyricsTransition => _lyricsTransition;
    public PixelBarTextColor LyricsColor => _lyricsColor;
    public PixelBarTextColor GalleryColor => _galleryColor;
    public PixelScreenPreset? ActivePreset => _activePreset;

    public event Action<PixelScreenMode>? ActiveModeChanged;
    public event Action<ScreenPreviewState>? PreviewUpdated;
    public event Action<NowPlayingSnapshot>? LyricsSnapshotUpdated;
    public event Action<string>? GalleryStatusUpdated;

    public PixelScreenDashboardService(SpeakerController controller)
    {
        _controller = controller;
        _lyrics = new MusicLyricsService();
        _lyrics.SnapshotUpdated += OnLyricsSnapshot;
    }

    public void ConfigureLyricsStyle(PixelBarTextColor? color = null, LyricFlowMode? flow = null,
        LyricTransitionStyle? transition = null, double? offsetSec = null)
    {
        if (color.HasValue) _lyricsColor = color.Value;
        if (flow.HasValue) _lyricsFlow = flow.Value;
        if (transition.HasValue) _lyricsTransition = transition.Value;
        if (offsetSec.HasValue) _lyrics.TimingOffsetSec = Math.Clamp(offsetSec.Value, -3.0, 3.0);

        if (ActiveMode == PixelScreenMode.Lyrics && _lastPreview is not null)
        {
            ResetLastSentCache();
            long gen = Volatile.Read(ref _modeGeneration);
            var layout = ResolveLyricsLayout(_lastPreview.Text);
            EnqueueText(gen, _lastPreview.Text, _lyricsColor, layout, _lastPreview.ModeBadge,
                _lyricsTransition, isLyric: true, force: true);
        }
    }

    public void StartLyricsMode()
    {
        _activePreset = null;
        long gen = SwitchMode(PixelScreenMode.Lyrics);
        _lyrics.Start();
        var layout = ResolveLyricsLayout("等待音乐播放");
        EmitPreview(new ScreenPreviewState("等待音乐播放", _lyricsColor, layout, "实时歌词", _lyricsTransition, true));
        EnqueueText(gen, "LYRICS", _lyricsColor, PixelBarLayout.Center, "实时歌词", LyricTransitionStyle.Instant, isLyric: false, force: true);
    }

    /// <summary>
    /// Applies a WYSIWYG personalized scheme:
    ///   - Native ticking clock -> 0xEF Clock scene
    ///   - All other pixel-art designs -> renders EXACT 256x32 bitmap &amp; pushes via HID 0x17!
    ///   - Clock-containing bitmaps auto-refresh cleanly at every minute boundary.
    /// </summary>
    public void ApplyPreset(PixelScreenPreset preset, PixelBarTextColor color)
    {
        _galleryColor = color;
        _activePreset = preset;

        if (preset.IsNativeHardwareClock)
        {
            long gen = SwitchMode(PixelScreenMode.Manual);
            GalleryStatusUpdated?.Invoke($"已上屏 · {preset.Title}");
            EnqueueScene(gen, PixelBarScene.Clock, color, DateTime.Now.ToString("HH:mm"), preset.Title);
            return;
        }

        if (preset.HasLiveClock)
        {
            long gen = SwitchMode(PixelScreenMode.DynamicBitmap);
            var cts = new CancellationTokenSource();
            lock (_modeLock) _modeCts = cts;
            var ct = cts.Token;

            _ = Task.Run(async () =>
            {
                bool first = true;
                while (!ct.IsCancellationRequested && Volatile.Read(ref _modeGeneration) == gen)
                {
                    var now = DateTime.Now;
                    byte[] pixels = PixelMatrixRenderer.RenderPreset(preset.Id, now);
                    byte[] encoded = PixelBitmapEncoder.Encode(pixels);

                    if (first) GalleryStatusUpdated?.Invoke($"正在写入点阵屏 · {preset.Title}...");
                    EnqueueBitmap(gen, encoded, color, selectWorkSlot: first, preset.Title);
                    first = false;

                    int msUntilNextMin = Math.Clamp((60 - now.Second) * 1000 - now.Millisecond + 250, 1000, 61000);
                    try { await Task.Delay(msUntilNextMin, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }, ct);
            return;
        }

        // Static 256x32 pixel-art bitmap push via 0x17
        long staticGen = SwitchMode(PixelScreenMode.Manual);
        GalleryStatusUpdated?.Invoke($"正在写入点阵屏 · {preset.Title}...");
        byte[] staticPixels = PixelMatrixRenderer.RenderPreset(preset.Id, DateTime.Now);
        byte[] staticEncoded = PixelBitmapEncoder.Encode(staticPixels);
        EnqueueBitmap(staticGen, staticEncoded, color, selectWorkSlot: true, preset.Title);
    }

    /// <summary>Pushes a custom 256x32 pixel-art bitmap directly via 0x17 (1:1 WYSIWYG).</summary>
    public void SendCustomBitmapText(string text, PixelBarTextColor color, bool framed = false)
    {
        _activePreset = null;
        _galleryColor = color;
        long gen = SwitchMode(PixelScreenMode.Manual);
        GalleryStatusUpdated?.Invoke($"正在写入自定义点阵...");
        byte[] pixels = PixelMatrixRenderer.RenderCustomText(text, framed);
        byte[] encoded = PixelBitmapEncoder.Encode(pixels);
        EnqueueBitmap(gen, encoded, color, selectWorkSlot: true, $"自定义 · {text}");
    }

    public void SetGalleryColor(PixelBarTextColor color)
    {
        _galleryColor = color;
        if (ActiveMode == PixelScreenMode.Lyrics) return;

        var (r, g, b) = color.ToRgb();
        if (_activePreset is { IsNativeHardwareClock: true })
        {
            ApplyPreset(_activePreset, color);
            return;
        }

        // For 0x17 pixel bitmaps, 0xEF screen theme color recolors the LEDs instantaneously without re-uploading flash!
        _ = Task.Run(() => _controller.SetScreenColor(r, g, b));
    }

    public void StopActiveMode(bool restoreClock = true)
    {
        _activePreset = null;
        long gen = SwitchMode(PixelScreenMode.Manual);
        if (restoreClock)
        {
            GalleryStatusUpdated?.Invoke("已恢复原生时钟");
            EnqueueScene(gen, PixelBarScene.Clock, _galleryColor, DateTime.Now.ToString("HH:mm"), "原生走秒时钟");
        }
    }

    public void SendManualText(string text, PixelBarTextColor color, PixelBarLayout layout)
    {
        _activePreset = null;
        _galleryColor = color;
        long gen = SwitchMode(PixelScreenMode.Manual);
        GalleryStatusUpdated?.Invoke($"滚动字幕 · {text}");
        EnqueueText(gen, text, color, layout, "自定义文字", LyricTransitionStyle.Fade, isLyric: false, force: true);
    }

    public void SendScene(PixelBarScene scene, string label, PixelBarTextColor? color = null)
    {
        var c = color ?? _galleryColor;
        long gen = SwitchMode(PixelScreenMode.Manual);
        string preview = scene == PixelBarScene.Clock ? DateTime.Now.ToString("HH:mm") : $"[ {label} ]";
        EnqueueScene(gen, scene, c, preview, $"场景 · {label}");
    }

    public void ForceRefreshCurrentMode()
    {
        if (ActiveMode == PixelScreenMode.Lyrics && _lastPreview is not null)
        {
            ResetLastSentCache();
            long gen = Volatile.Read(ref _modeGeneration);
            var p = _lastPreview;
            EnqueueText(gen, p.Text, p.Color, p.Layout, p.ModeBadge, LyricTransitionStyle.Instant, isLyric: p.IsLyricUpdate, force: true);
        }
        else if (ActiveMode == PixelScreenMode.DynamicBitmap && _activePreset is not null)
        {
            ApplyPreset(_activePreset, _galleryColor);
        }
    }

    private long SwitchMode(PixelScreenMode next)
    {
        long gen;
        lock (_modeLock)
        {
            _mode = next;
            gen = Interlocked.Increment(ref _modeGeneration);
            try { _modeCts?.Cancel(); } catch { }
            try { _modeCts?.Dispose(); } catch { }
            _modeCts = null;
        }

        if (next != PixelScreenMode.Lyrics)
            _lyrics.Stop();

        ResetLastSentCache();
        ActiveModeChanged?.Invoke(next);
        return gen;
    }

    private void ResetLastSentCache()
    {
        lock (_pumpLock)
        {
            _lastSentText = "";
            _lastSentLayout = null;
            _lastSentColor = null;
        }
    }

    private void OnLyricsSnapshot(NowPlayingSnapshot snap)
    {
        LyricsSnapshotUpdated?.Invoke(snap);

        long gen;
        lock (_modeLock)
        {
            if (_mode != PixelScreenMode.Lyrics) return;
            gen = Volatile.Read(ref _modeGeneration);
        }

        string line = string.IsNullOrWhiteSpace(snap.CurrentLine) ? "等待音乐..." : snap.CurrentLine;
        var layout = ResolveLyricsLayout(line);
        var color = snap.IsPlaying ? _lyricsColor : PixelBarTextColor.White;
        string badge = !snap.HasMedia ? "等待播放"
            : !snap.IsPlaying ? "已暂停"
            : string.IsNullOrEmpty(snap.LyricSource) ? "歌词同步中" : snap.LyricSource;

        EnqueueText(gen, line, color, layout, badge, _lyricsTransition, isLyric: true);
    }

    private PixelBarLayout ResolveLyricsLayout(string text) => _lyricsFlow switch
    {
        LyricFlowMode.ScrollRightToLeft => PixelBarLayout.ScrollRightToLeft,
        LyricFlowMode.ScrollLeftToRight => PixelBarLayout.ScrollLeftToRight,
        LyricFlowMode.Center => PixelBarLayout.Center,
        LyricFlowMode.Left => PixelBarLayout.Left,
        _ => EstimateWidthPx(text) > 256 ? PixelBarLayout.ScrollRightToLeft : PixelBarLayout.Center
    };

    private static int EstimateWidthPx(string text)
    {
        int px = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            bool wide = (cp >= 0x2E80 && cp <= 0xA4CF) || (cp >= 0xAC00 && cp <= 0xD7A3) ||
                        (cp >= 0xF900 && cp <= 0xFAFF) || (cp >= 0xFF00 && cp <= 0xFF60);
            px += wide ? 16 : 9;
        }
        return px;
    }

    private static string FitToStaticWidth(string text, int maxPx = 256)
    {
        if (EstimateWidthPx(text) <= maxPx) return text;
        var sb = new StringBuilder();
        int px = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            int w = ((cp >= 0x2E80 && cp <= 0xA4CF) || (cp >= 0xAC00 && cp <= 0xD7A3) ||
                     (cp >= 0xF900 && cp <= 0xFAFF) || (cp >= 0xFF00 && cp <= 0xFF60)) ? 16 : 9;
            if (px + w > maxPx) break;
            sb.Append(rune.ToString());
            px += w;
        }
        return sb.ToString();
    }

    private void EmitPreview(ScreenPreviewState st)
    {
        _lastPreview = st;
        PreviewUpdated?.Invoke(st);
    }

    private void EnqueueText(long gen, string text, PixelBarTextColor color, PixelBarLayout layout,
        string badge, LyricTransitionStyle transition, bool isLyric, bool force = false)
    {
        if (Volatile.Read(ref _modeGeneration) != gen) return;

        bool changed;
        lock (_pumpLock)
        {
            changed = force
                || !string.Equals(text, _lastSentText, StringComparison.Ordinal)
                || _lastSentLayout != layout
                || _lastSentColor != color;
        }

        if (!changed) return;

        EmitPreview(new ScreenPreviewState(text, color, layout, badge, transition, isLyric));
        EnqueueJob(new ScreenFrameJob(gen, JobKind.Text, PixelBarScene.Clock, text, color, layout));
    }

    private void EnqueueScene(long gen, PixelBarScene scene, PixelBarTextColor color, string previewText, string badge)
    {
        if (Volatile.Read(ref _modeGeneration) != gen) return;
        EmitPreview(new ScreenPreviewState(previewText, color, PixelBarLayout.Center, badge, LyricTransitionStyle.Fade, false));
        EnqueueJob(new ScreenFrameJob(gen, JobKind.Scene, scene, "", color, PixelBarLayout.Center));
    }

    private void EnqueueBitmap(long gen, byte[] encoded1064, PixelBarTextColor color, bool selectWorkSlot, string title)
    {
        if (Volatile.Read(ref _modeGeneration) != gen) return;
        EmitPreview(new ScreenPreviewState(title, color, PixelBarLayout.Center, "256×32 点阵", LyricTransitionStyle.Fade, false));
        EnqueueJob(new ScreenFrameJob(gen, JobKind.Bitmap, PixelBarScene.Work, "", color, PixelBarLayout.Center,
            Bitmap1064: encoded1064, SelectWorkSlot: selectWorkSlot, StatusTitle: title));
    }

    private void EnqueueJob(ScreenFrameJob job)
    {
        lock (_pumpLock)
        {
            _pendingJob = job;
            if (!_pumpRunning)
            {
                _pumpRunning = true;
                _ = Task.Run(RunScreenPump);
            }
        }
    }

    private void RunScreenPump()
    {
        while (true)
        {
            ScreenFrameJob? job;
            lock (_pumpLock)
            {
                job = _pendingJob;
                _pendingJob = null;
                if (job is null)
                {
                    _pumpRunning = false;
                    return;
                }
            }

            if (Volatile.Read(ref _modeGeneration) != job.Generation) continue;

            long elapsed = Environment.TickCount64 - _lastHardwareWriteTick;
            if (_lastHardwareWriteTick > 0 && elapsed < 180)
            {
                Thread.Sleep((int)(180 - elapsed));
                if (Volatile.Read(ref _modeGeneration) != job.Generation) continue;
            }

            try
            {
                if (job.Kind == JobKind.Scene)
                {
                    _controller.SetScene(job.Scene, job.Color);
                    _lastHardwareWriteTick = Environment.TickCount64;
                    ResetLastSentCache();
                }
                else if (job.Kind == JobKind.Bitmap && job.Bitmap1064 is not null)
                {
                    var (r, g, b) = job.Color.ToRgb();
                    bool ok = _controller.PushPixelBitmap(job.Bitmap1064, r, g, b, job.SelectWorkSlot);
                    _lastHardwareWriteTick = Environment.TickCount64;
                    ResetLastSentCache();
                    if (!string.IsNullOrEmpty(job.StatusTitle))
                    {
                        GalleryStatusUpdated?.Invoke(ok
                            ? $"已上屏（1:1 真点阵）· {job.StatusTitle}"
                            : $"上屏失败（请检查音箱连接）· {job.StatusTitle}");
                    }
                }
                else
                {
                    string wireText = job.Layout is PixelBarLayout.Center or PixelBarLayout.Left
                        ? FitToStaticWidth(job.Text, 256)
                        : job.Text;

                    bool needLayout;
                    lock (_pumpLock)
                    {
                        needLayout = _lastSentLayout != job.Layout || _lastSentColor != job.Color;
                    }

                    if (_controller.ShowScreenText(wireText, job.Color, job.Layout, applyLayout: needLayout))
                    {
                        _lastHardwareWriteTick = Environment.TickCount64;
                        lock (_pumpLock)
                        {
                            _lastSentText = job.Text;
                            _lastSentLayout = job.Layout;
                            _lastSentColor = job.Color;
                        }
                    }
                }
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SwitchMode(PixelScreenMode.Manual);
        _lyrics.Dispose();
    }
}
