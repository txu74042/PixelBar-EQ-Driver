using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windows.Media.Control;

namespace PixelBar.App.Services;

public sealed record LyricLine(double TimeSec, string Text);

public sealed record CachedLyrics(List<LyricLine> Lines, string SourceName);

public sealed record NowPlayingSnapshot(
    bool HasMedia,
    bool IsPlaying,
    string Title,
    string Artist,
    string CurrentLine,
    string NextLine,
    bool HasSyncedLyrics,
    double PositionSec,
    string LyricSource = "");

/// <summary>
/// High-precision, zero-drift Windows 11 SMTC music tracker + same-source duration-matched LRC engine:
///   1. Same-source routing: QQ Music -> QQ Music official LRC API (c.y.qq.com); NetEase -> NetEase LRC API.
///   2. Exact duration scoring (SMTC EndTime) + artist + Live/DJ edition matching so Studio vs Live never drifts.
///   3. 100 ms local clock precision + lightweight 3 s timeline drift re-anchoring (zero metadata IPC hammering).
///   4. Full LRC [offset:ms] header support + smart long-line splitting for 46-byte LED matrix screens.
/// </summary>
public sealed class MusicLyricsService : IDisposable
{
    private static readonly Regex MetaLineRegex = new(
        @"^(作词|作曲|编曲|制作人|混音|母带|录音|吉他|贝斯|鼓|和声|词|曲|出品|发行|监制|企划|统筹|人声|弦乐|钢琴|键盘|OP|SP)\s*[:：]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex OffsetHeaderRegex = new(@"^\[offset\s*:\s*([+-]?\d+)\s*\]$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TimestampRegex = new(@"\[(\d{1,2}):(\d{2})(?:[\.:](\d{1,3}))?\]", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, CachedLyrics> _lrcCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _fetchInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _stateLock = new();

    private GlobalSystemMediaTransportControlsSessionManager? _smtcManager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private CancellationTokenSource? _cts;

    // Cached session state (updated by SMTC events + lightweight 3s timeline re-anchor)
    private string _sourceAppId = "";
    private string _title = "";
    private string _artist = "";
    private string _trackKey = "";
    private double _durationSec;
    private bool _isPlaying;
    private double _anchorPosSec;
    private DateTime _anchorUtc = DateTime.UtcNow;
    private DateTimeOffset _lastTimelineUpdated;
    private string _lastEmittedLine = "";
    private string _lastEmittedTrack = "";
    private bool _lastEmittedPlaying;

    private bool _running;
    private bool _disposed;

    /// <summary>User-configurable sync offset in seconds (-3.0..+3.0; positive advances lyrics earlier).</summary>
    public double TimingOffsetSec { get; set; } = 0.0;

    public event Action<NowPlayingSnapshot>? SnapshotUpdated;

    public MusicLyricsService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) PixelBarStudio/2.2");
    }

    public bool IsRunning => _running;

    public void Start()
    {
        lock (_stateLock)
        {
            if (_disposed || _running) return;
            _running = true;
            _lastEmittedLine = "";
            _lastEmittedTrack = "";
            _cts = new CancellationTokenSource();
        }
        var ct = _cts!.Token;
        _ = Task.Run(() => RunPrecisionLoopAsync(ct), ct);
    }

    public void Stop()
    {
        CancellationTokenSource? oldCts;
        lock (_stateLock)
        {
            _running = false;
            oldCts = _cts;
            _cts = null;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        _ = Task.Run(DetachSession);
    }

    private async Task RunPrecisionLoopAsync(CancellationToken ct)
    {
        try
        {
            if (_smtcManager is null)
            {
                _smtcManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                _smtcManager.CurrentSessionChanged += OnCurrentSessionChanged;
            }
            AttachSession(_smtcManager.GetCurrentSession());
        }
        catch
        {
            SnapshotUpdated?.Invoke(new NowPlayingSnapshot(false, false, "", "", "SMTC 媒体服务不可用", "", false, 0));
            return;
        }

        int ticksSinceReanchor = 0;
        // 100 ms high-precision local clock + 500 ms lightweight SMTC timeline lock (zero metadata IPC)
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (++ticksSinceReanchor >= 5) // every 500 ms: read pure in-memory timeline struct
                {
                    ticksSinceReanchor = 0;
                    ReanchorTimelineGently();
                }
                EmitCurrentSnapshot(force: false);
            }
            catch { }

            try { await Task.Delay(100, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        if (!_running || _disposed) return;
        try { AttachSession(sender.GetCurrentSession()); } catch { }
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        DetachSession();
        if (session is null || !_running || _disposed)
        {
            lock (_stateLock)
            {
                _sourceAppId = "";
                _title = "";
                _artist = "";
                _trackKey = "";
                _durationSec = 0;
                _isPlaying = false;
                _anchorPosSec = 0;
            }
            EmitCurrentSnapshot(force: true);
            return;
        }

        string appId = "";
        try { appId = session.SourceAppUserModelId ?? ""; } catch { }

        lock (_stateLock)
        {
            _currentSession = session;
            _sourceAppId = appId;
            _lastTimelineUpdated = default;
        }

        try
        {
            session.MediaPropertiesChanged += OnMediaPropertiesChanged;
            session.PlaybackInfoChanged += OnPlaybackInfoChanged;
            session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
        }
        catch { }

        RefreshPlaybackAndTimeline(session, forceAnchor: true);
        _ = RefreshMediaMetadataAsync(session);
    }

    private void DetachSession()
    {
        GlobalSystemMediaTransportControlsSession? s;
        lock (_stateLock)
        {
            s = _currentSession;
            _currentSession = null;
        }
        if (s is null) return;
        try { s.MediaPropertiesChanged -= OnMediaPropertiesChanged; } catch { }
        try { s.PlaybackInfoChanged -= OnPlaybackInfoChanged; } catch { }
        try { s.TimelinePropertiesChanged -= OnTimelinePropertiesChanged; } catch { }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        if (!_running || _disposed) return;
        _ = RefreshMediaMetadataAsync(sender);
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        if (!_running || _disposed) return;
        RefreshPlaybackAndTimeline(sender, forceAnchor: true);
        EmitCurrentSnapshot(force: true);
    }

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        if (!_running || _disposed) return;
        RefreshPlaybackAndTimeline(sender, forceAnchor: true);
    }

    private void ReanchorTimelineGently()
    {
        GlobalSystemMediaTransportControlsSession? s;
        lock (_stateLock) s = _currentSession;
        if (s is null) return;
        RefreshPlaybackAndTimeline(s, forceAnchor: false);
    }

    private void RefreshPlaybackAndTimeline(GlobalSystemMediaTransportControlsSession session, bool forceAnchor)
    {
        try
        {
            var pb = session.GetPlaybackInfo();
            bool playing = pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var tl = session.GetTimelineProperties();
            double rawPos = Math.Max(0, tl.Position.TotalSeconds);
            double endSec = Math.Max(0, tl.EndTime.TotalSeconds);
            var updated = tl.LastUpdatedTime;

            double estimatedPos = rawPos;
            if (playing && updated != default)
            {
                double delta = (DateTimeOffset.UtcNow - updated).TotalSeconds;
                if (delta is >= 0 and < 600) estimatedPos += delta;
            }

            lock (_stateLock)
            {
                if (endSec > 10) _durationSec = endSec;
                bool statusFlipped = _isPlaying != playing;
                _isPlaying = playing;

                double currentLocal = playing
                    ? _anchorPosSec + (DateTime.UtcNow - _anchorUtc).TotalSeconds
                    : _anchorPosSec;

                bool timelineChanged = updated != default && updated != _lastTimelineUpdated;
                bool drifted = Math.Abs(estimatedPos - currentLocal) > 0.12;

                if (forceAnchor || statusFlipped || timelineChanged || drifted)
                {
                    _anchorPosSec = estimatedPos;
                    _anchorUtc = DateTime.UtcNow;
                    if (updated != default) _lastTimelineUpdated = updated;
                }
            }
        }
        catch { }
    }

    private async Task RefreshMediaMetadataAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var media = await session.TryGetMediaPropertiesAsync();
            string title = CleanTrackField(media?.Title ?? "");
            string artist = CleanTrackField(media?.Artist ?? "");

            // Wait briefly so players (especially QQMusic) finish updating EndTime & Position for the NEW song!
            await Task.Delay(280).ConfigureAwait(false);
            if (!_running || _disposed) return;
            RefreshPlaybackAndTimeline(session, forceAnchor: true);

            double durationSec;
            string sourceAppId;
            string key;
            bool changed;
            lock (_stateLock)
            {
                durationSec = _durationSec;
                sourceAppId = _sourceAppId;
                key = string.IsNullOrWhiteSpace(title) ? "" : $"{sourceAppId}||{title}||{artist}";
                changed = !string.Equals(key, _trackKey, StringComparison.Ordinal);
                _title = title;
                _artist = artist;
                _trackKey = key;
                if (changed)
                {
                    _lastEmittedLine = "";
                    if (_durationSec > 10 && _anchorPosSec > _durationSec - 2)
                    {
                        _anchorPosSec = 0;
                        _anchorUtc = DateTime.UtcNow;
                    }
                }
            }

            if (changed && !string.IsNullOrEmpty(key))
            {
                EnsureLyricsFetched(key, sourceAppId, title, artist, durationSec);
            }
            EmitCurrentSnapshot(force: true);
        }
        catch { }
    }

    private void EmitCurrentSnapshot(bool force)
    {
        string title, artist, trackKey;
        bool isPlaying;
        double posSec;

        lock (_stateLock)
        {
            title = _title;
            artist = _artist;
            trackKey = _trackKey;
            isPlaying = _isPlaying;
            posSec = isPlaying
                ? _anchorPosSec + (DateTime.UtcNow - _anchorUtc).TotalSeconds
                : _anchorPosSec;
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            if (force || _lastEmittedTrack != "")
            {
                _lastEmittedTrack = "";
                _lastEmittedLine = "";
                SnapshotUpdated?.Invoke(new NowPlayingSnapshot(false, false, "", "", "等待音乐播放...", "", false, 0));
            }
            return;
        }

        string fallbackBanner = string.IsNullOrWhiteSpace(artist) ? title : $"{title} - {artist}";
        string curLine, nextLine, sourceName;
        bool hasSynced;

        if (_lrcCache.TryGetValue(trackKey, out var cached) && cached.Lines.Count > 0)
        {
            // Minimal +0.12s lookahead compensates ~20ms HID + human visual reaction cleanly
            var (cur, next) = FindActiveLine(cached.Lines, posSec + 0.12 + TimingOffsetSec);
            curLine = string.IsNullOrWhiteSpace(cur) ? fallbackBanner : cur;
            nextLine = next;
            hasSynced = true;
            sourceName = cached.SourceName;
        }
        else
        {
            curLine = fallbackBanner;
            nextLine = _fetchInFlight.ContainsKey(trackKey) ? "正在匹配同源歌词..." : "未匹配到滚动歌词（显示歌名）";
            hasSynced = false;
            sourceName = "";
        }

        // Only raise UI/HID update when the displayed line, track, or play/pause state actually changes!
        if (!force &&
            string.Equals(curLine, _lastEmittedLine, StringComparison.Ordinal) &&
            string.Equals(trackKey, _lastEmittedTrack, StringComparison.Ordinal) &&
            isPlaying == _lastEmittedPlaying)
        {
            return;
        }

        _lastEmittedLine = curLine;
        _lastEmittedTrack = trackKey;
        _lastEmittedPlaying = isPlaying;

        SnapshotUpdated?.Invoke(new NowPlayingSnapshot(
            true, isPlaying, title, artist, curLine, nextLine, hasSynced, posSec, sourceName));
    }

    private void EnsureLyricsFetched(string trackKey, string sourceAppId, string title, string artist, double durationSec)
    {
        if (_lrcCache.ContainsKey(trackKey) || !_fetchInFlight.TryAdd(trackKey, 1)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                CachedLyrics? result = null;
                bool isQQ = sourceAppId.Contains("QQMusic", StringComparison.OrdinalIgnoreCase) ||
                            sourceAppId.Contains("Tencent", StringComparison.OrdinalIgnoreCase);
                bool isNetEase = sourceAppId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase) ||
                                 sourceAppId.Contains("NetEase", StringComparison.OrdinalIgnoreCase);

                if (isQQ)
                {
                    result = await FetchQQMusicLyricsAsync(title, artist, durationSec).ConfigureAwait(false)
                          ?? await FetchNetEaseLyricsAsync(title, artist, durationSec).ConfigureAwait(false)
                          ?? await FetchLrcLibLyricsAsync(title, artist, durationSec).ConfigureAwait(false);
                }
                else if (isNetEase)
                {
                    result = await FetchNetEaseLyricsAsync(title, artist, durationSec).ConfigureAwait(false)
                          ?? await FetchQQMusicLyricsAsync(title, artist, durationSec).ConfigureAwait(false)
                          ?? await FetchLrcLibLyricsAsync(title, artist, durationSec).ConfigureAwait(false);
                }
                else
                {
                    bool hasCjk = title.Any(c => c >= 0x4E00 && c <= 0x9FFF);
                    result = hasCjk
                        ? await FetchQQMusicLyricsAsync(title, artist, durationSec).ConfigureAwait(false)
                          ?? await FetchNetEaseLyricsAsync(title, artist, durationSec).ConfigureAwait(false)
                          ?? await FetchLrcLibLyricsAsync(title, artist, durationSec).ConfigureAwait(false)
                        : await FetchLrcLibLyricsAsync(title, artist, durationSec).ConfigureAwait(false)
                          ?? await FetchQQMusicLyricsAsync(title, artist, durationSec).ConfigureAwait(false)
                          ?? await FetchNetEaseLyricsAsync(title, artist, durationSec).ConfigureAwait(false);
                }

                _lrcCache[trackKey] = result ?? new CachedLyrics(new List<LyricLine>(), "");
                EmitCurrentSnapshot(force: true);
            }
            catch
            {
                _lrcCache[trackKey] = new CachedLyrics(new List<LyricLine>(), "");
            }
            finally
            {
                _fetchInFlight.TryRemove(trackKey, out _);
            }
        });
    }

    private async Task<CachedLyrics?> FetchQQMusicLyricsAsync(string title, string artist, double targetDurSec)
    {
        try
        {
            string query = Uri.EscapeDataString(string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}");
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://c.y.qq.com/soso/fcgi-bin/client_search_cp?p=1&n=8&w={query}&format=json");
            req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("song", out var song) ||
                !song.TryGetProperty("list", out var list) ||
                list.ValueKind != JsonValueKind.Array ||
                list.GetArrayLength() == 0)
                return null;

            string? bestMid = null;
            double bestScore = double.NegativeInfinity;

            foreach (var item in list.EnumerateArray())
            {
                string mid = item.TryGetProperty("songmid", out var m) ? (m.GetString() ?? "") : "";
                if (string.IsNullOrEmpty(mid)) continue;
                string name = item.TryGetProperty("songname", out var sn) ? (sn.GetString() ?? "") : "";
                double dur = item.TryGetProperty("interval", out var iv) && iv.TryGetDouble(out double d) ? d : 0;
                string singer = "";
                if (item.TryGetProperty("singer", out var sg) && sg.ValueKind == JsonValueKind.Array && sg.GetArrayLength() > 0)
                    singer = sg[0].TryGetProperty("name", out var sgn) ? (sgn.GetString() ?? "") : "";

                double score = ScoreCandidate(title, artist, targetDurSec, name, singer, dur);
                if (score > bestScore && score > 0)
                {
                    bestScore = score;
                    bestMid = mid;
                }
            }

            if (string.IsNullOrEmpty(bestMid)) return null;

            using var lrcReq = new HttpRequestMessage(HttpMethod.Get,
                $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid={bestMid}&format=json&nobase64=1");
            lrcReq.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
            using var lrcResp = await _http.SendAsync(lrcReq).ConfigureAwait(false);
            if (!lrcResp.IsSuccessStatusCode) return null;

            string lrcJson = await lrcResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var lrcDoc = JsonDocument.Parse(lrcJson);
            if (lrcDoc.RootElement.TryGetProperty("lyric", out var lrcEl) && lrcEl.ValueKind == JsonValueKind.String)
            {
                string raw = WebUtility.HtmlDecode(lrcEl.GetString() ?? "");
                var lines = ParseLrc(raw);
                if (lines.Count > 0) return new CachedLyrics(lines, "QQ音乐同源");
            }
        }
        catch { }
        return null;
    }

    private async Task<CachedLyrics?> FetchNetEaseLyricsAsync(string title, string artist, double targetDurSec)
    {
        try
        {
            string query = Uri.EscapeDataString(string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}");
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://music.163.com/api/search/get/web?s={query}&type=1&limit=8");
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var res) ||
                !res.TryGetProperty("songs", out var songs) ||
                songs.ValueKind != JsonValueKind.Array ||
                songs.GetArrayLength() == 0)
                return null;

            long bestId = 0;
            double bestScore = double.NegativeInfinity;

            foreach (var item in songs.EnumerateArray())
            {
                long id = item.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out long v) ? v : 0;
                if (id <= 0) continue;
                string name = item.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                double dur = item.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out double ms) ? ms / 1000.0 : 0;
                string singer = "";
                if (item.TryGetProperty("artists", out var ar) && ar.ValueKind == JsonValueKind.Array && ar.GetArrayLength() > 0)
                    singer = ar[0].TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";

                double score = ScoreCandidate(title, artist, targetDurSec, name, singer, dur);
                if (score > bestScore && score > 0)
                {
                    bestScore = score;
                    bestId = id;
                }
            }

            if (bestId <= 0) return null;

            using var lrcReq = new HttpRequestMessage(HttpMethod.Get,
                $"https://music.163.com/api/song/lyric?id={bestId}&lv=1&tv=-1");
            lrcReq.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            using var lrcResp = await _http.SendAsync(lrcReq).ConfigureAwait(false);
            if (!lrcResp.IsSuccessStatusCode) return null;

            string lrcJson = await lrcResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var lrcDoc = JsonDocument.Parse(lrcJson);
            if (lrcDoc.RootElement.TryGetProperty("lrc", out var lrcObj) &&
                lrcObj.TryGetProperty("lyric", out var lrcText) &&
                lrcText.ValueKind == JsonValueKind.String)
            {
                var lines = ParseLrc(lrcText.GetString() ?? "");
                if (lines.Count > 0) return new CachedLyrics(lines, "网易云同源");
            }
        }
        catch { }
        return null;
    }

    private async Task<CachedLyrics?> FetchLrcLibLyricsAsync(string title, string artist, double targetDurSec)
    {
        try
        {
            string url = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}";
            if (targetDurSec > 10) url += $"&duration={(int)Math.Round(targetDurSec)}";
            using var resp = await _http.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("syncedLyrics", out var synced) && synced.ValueKind == JsonValueKind.String)
            {
                var lines = ParseLrc(synced.GetString() ?? "");
                if (lines.Count > 0) return new CachedLyrics(lines, "LRCLib");
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Title-first strict candidate scorer: NEVER allows an unrelated song to win via duration coincidence;
    /// duration breaks ties strictly among different editions (Studio vs Live vs DJ) of the SAME song.
    /// </summary>
    private static double ScoreCandidate(string wantTitle, string wantArtist, double wantDurSec,
        string candTitle, string candArtist, double candDurSec)
    {
        string wt = NormalizeTitle(wantTitle);
        string ct = NormalizeTitle(candTitle);
        string wtBase = StripBrackets(wt);
        string ctBase = StripBrackets(ct);

        // 1. MANDATORY Title Match (hard reject completely unrelated songs!)
        double score;
        if (string.Equals(wt, ct, StringComparison.OrdinalIgnoreCase))
            score = 220;
        else if (!string.IsNullOrEmpty(wtBase) && string.Equals(wtBase, ctBase, StringComparison.OrdinalIgnoreCase))
            score = 170;
        else if (!string.IsNullOrEmpty(wtBase) && !string.IsNullOrEmpty(ctBase) &&
                 (ctBase.Contains(wtBase, StringComparison.OrdinalIgnoreCase) || wtBase.Contains(ctBase, StringComparison.OrdinalIgnoreCase)))
            score = 110;
        else
            return -1000; // Hard reject wrong song!

        // 2. Artist Match
        if (!string.IsNullOrWhiteSpace(wantArtist) && !string.IsNullOrWhiteSpace(candArtist))
        {
            string wa = wantArtist.Trim().ToLowerInvariant();
            string ca = candArtist.Trim().ToLowerInvariant();
            if (string.Equals(wa, ca, StringComparison.OrdinalIgnoreCase)) score += 65;
            else if (ca.Contains(wa) || wa.Contains(ca)) score += 45;
            else score -= 45;
        }

        // 3. Live / DJ / Remix / Instrumental edition consistency
        string wtRaw = wantTitle.ToLowerInvariant();
        string ctRaw = candTitle.ToLowerInvariant();
        foreach (string tag in new[] { "live", "演唱会", "dj", "remix", "伴奏", "纯音乐", "1.1x", "0.8x" })
        {
            bool wantHas = wtRaw.Contains(tag);
            bool candHas = ctRaw.Contains(tag);
            if (wantHas && candHas) score += 30;
            else if (!wantHas && candHas) score -= 45;
            else if (wantHas && !candHas) score -= 25;
        }

        // 4. Duration tie-breaker among matched editions of the SAME song
        if (wantDurSec > 10 && candDurSec > 10)
        {
            double diff = Math.Abs(candDurSec - wantDurSec);
            if (diff <= 2.0) score += 45;
            else if (diff <= 5.0) score += 25;
            else if (diff <= 10.0) score += 5;
            else score -= Math.Min(40, diff * 0.8);
        }

        return score;
    }

    private static string NormalizeTitle(string s)
        => Regex.Replace((s ?? "").Trim(), @"\s+", " ").ToLowerInvariant();

    private static string StripBrackets(string s)
        => Regex.Replace(s, @"[\(\（\[【].*?[\)\）\]】]", "").Trim();

    public static List<LyricLine> ParseLrc(string rawLrc)
    {
        var list = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(rawLrc)) return list;

        double lrcOffsetSec = 0;
        foreach (string rawLine in rawLrc.Split('\n'))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;

            var offMatch = OffsetHeaderRegex.Match(trimmed);
            if (offMatch.Success && int.TryParse(offMatch.Groups[1].Value, out int offMs))
            {
                // Standard LRC spec: positive [offset:ms] shifts lyrics EARLIER -> subtract from timestamp
                lrcOffsetSec = -offMs / 1000.0;
                continue;
            }

            var matches = TimestampRegex.Matches(trimmed);
            if (matches.Count == 0) continue;

            string text = TimestampRegex.Replace(trimmed, "").Trim();
            if (string.IsNullOrWhiteSpace(text) || MetaLineRegex.IsMatch(text)) continue;

            foreach (Match m in matches)
            {
                int min = int.Parse(m.Groups[1].Value);
                int sec = int.Parse(m.Groups[2].Value);
                double frac = 0;
                if (m.Groups[3].Success && m.Groups[3].Length > 0)
                {
                    string f = m.Groups[3].Value;
                    frac = int.Parse(f) / Math.Pow(10, f.Length);
                }
                double t = Math.Max(0, min * 60.0 + sec + frac + lrcOffsetSec);
                list.Add(new LyricLine(t, text));
            }
        }

        list.Sort((a, b) => a.TimeSec.CompareTo(b.TimeSec));
        return list;
    }

    private static (string Current, string Next) FindActiveLine(List<LyricLine> lines, double posSec)
    {
        int idx = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].TimeSec <= posSec) idx = i;
            else break;
        }
        if (idx < 0) return ("", lines.Count > 0 ? lines[0].Text : "");

        string cur = lines[idx].Text;
        string next = (idx + 1 < lines.Count) ? lines[idx + 1].Text : "";

        if (Encoding.UTF8.GetByteCount(cur) > 42 && idx + 1 < lines.Count)
        {
            double start = lines[idx].TimeSec;
            double end = lines[idx + 1].TimeSec;
            double span = end - start;
            if (span >= 2.2)
            {
                var (part1, part2) = SplitLyricInHalf(cur);
                if (!string.IsNullOrEmpty(part2))
                {
                    double progress = (posSec - start) / span;
                    return progress < 0.50 ? (part1, part2) : (part2, next);
                }
            }
        }

        return (cur, next);
    }

    private static (string First, string Second) SplitLyricInHalf(string text)
    {
        int mid = text.Length / 2;
        int splitAt = -1;
        for (int offset = 0; offset <= Math.Min(6, mid - 1); offset++)
        {
            int right = mid + offset;
            if (right < text.Length && IsBreakChar(text[right])) { splitAt = right + 1; break; }
            int left = mid - offset;
            if (left > 1 && IsBreakChar(text[left])) { splitAt = left + 1; break; }
        }
        if (splitAt <= 0 || splitAt >= text.Length) splitAt = mid;
        return (text[..splitAt].Trim(), text[splitAt..].Trim());
    }

    private static bool IsBreakChar(char c) => c is ' ' or '，' or ',' or '、' or '。' or '；' or ';' or '！' or '？' or '-' or '/';

    private static string CleanTrackField(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        string clean = Regex.Replace(s, @"\s*[-–—]\s*(网易云音乐|QQ音乐|酷狗音乐|酷我音乐|Spotify|Bilibili).*$", "", RegexOptions.IgnoreCase);
        return clean.Trim();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        if (_smtcManager is not null)
        {
            try { _smtcManager.CurrentSessionChanged -= OnCurrentSessionChanged; } catch { }
            _smtcManager = null;
        }
        _http.Dispose();
    }
}
