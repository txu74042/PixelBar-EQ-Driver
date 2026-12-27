using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windows.Media.Control;

namespace PixelBar.App.Services;

public sealed record AutoGenreEqStatus(
    bool Enabled,
    bool HasQQMusicTrack,
    bool IsPlaying,
    string Title,
    string Artist,
    SongGenreClassification? Classification,
    string StatusText);

/// <summary>
/// Event-driven Windows 11 SMTC tracker dedicated to QQ Music:
///   1. Detects whenever QQ Music starts or switches songs (zero busy-polling, ~0% idle CPU).
///   2. Queries official QQ Music song detail API (c.y.qq.com search + u.y.qq.com get_song_detail_yqq)
///      to read the authoritative genre, language, and editorial intro.
///   3. Classifies into 12 Halo PixelBar-tuned genre EQ curves with instant per-track caching.
/// </summary>
public sealed class AutoGenreEqService : IDisposable
{
    private static readonly Regex CleanNoiseRegex = new(
        @"\s*[\(\[（【](?:feat\.?|ft\.?|官方|完整版|高清|无损|SQ|HQ|Hi-?Res|伴奏)[^\)\]）】]*[\)\]）】]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, SongGenreClassification> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    private GlobalSystemMediaTransportControlsSessionManager? _smtcManager;
    private GlobalSystemMediaTransportControlsSession? _qqSession;
    private bool _enabled;
    private bool _disposed;
    private long _classifySeq;
    private string _lastTrackKey = "";
    private string _lastAppliedTrackKey = "";

    public bool IsEnabled { get { lock (_lock) return _enabled; } }

    /// <summary>Raised whenever status text, current song, or classification updates (for UI badge).</summary>
    public event Action<AutoGenreEqStatus>? StatusUpdated;

    /// <summary>Raised when a new QQ Music song's optimal genre EQ should be applied to the APO driver.</summary>
    public event Action<SongGenreClassification, string, string>? AutoEqMatched;

    public AutoGenreEqService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) PixelBarStudio/2.3");
    }

    public void SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (_disposed || _enabled == enabled) return;
            _enabled = enabled;
            if (!enabled)
            {
                _lastTrackKey = "";
                _lastAppliedTrackKey = "";
                Interlocked.Increment(ref _classifySeq);
            }
        }

        if (enabled)
        {
            StatusUpdated?.Invoke(new AutoGenreEqStatus(true, false, false, "", "", null, "正在监听 QQ 音乐播放..."));
            _ = Task.Run(AttachAsync);
        }
        else
        {
            _ = Task.Run(DetachAll);
            StatusUpdated?.Invoke(new AutoGenreEqStatus(false, false, false, "", "", null, "开启后自动识别 QQ 音乐曲风并实时匹配最佳 10 段 EQ"));
        }
    }

    /// <summary>Forces re-checking the current QQ Music song and re-applying its matched EQ.</summary>
    public void ForceRefreshNow()
    {
        if (!IsEnabled) return;
        lock (_lock)
        {
            _lastTrackKey = "";
            _lastAppliedTrackKey = "";
        }
        _ = Task.Run(async () =>
        {
            await AttachAsync().ConfigureAwait(false);
            GlobalSystemMediaTransportControlsSession? s;
            lock (_lock) s = _qqSession;
            if (s is not null) await HandleSessionUpdateAsync(s, forceReapply: true).ConfigureAwait(false);
        });
    }

    private async Task AttachAsync()
    {
        try
        {
            if (_smtcManager is null)
            {
                _smtcManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                _smtcManager.SessionsChanged += OnSessionsChanged;
                _smtcManager.CurrentSessionChanged += OnCurrentSessionChanged;
            }
            if (!IsEnabled || _disposed) return;
            RebindQQMusicSession();
        }
        catch
        {
            StatusUpdated?.Invoke(new AutoGenreEqStatus(true, false, false, "", "", null, "等待 QQ 音乐启动..."));
        }
    }

    private void DetachAll()
    {
        DetachQQSession();
        if (_smtcManager is not null)
        {
            try { _smtcManager.SessionsChanged -= OnSessionsChanged; } catch { }
            try { _smtcManager.CurrentSessionChanged -= OnCurrentSessionChanged; } catch { }
        }
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        if (!IsEnabled || _disposed) return;
        RebindQQMusicSession();
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        if (!IsEnabled || _disposed) return;
        RebindQQMusicSession();
    }

    private void RebindQQMusicSession()
    {
        if (_smtcManager is null || !IsEnabled || _disposed) return;

        GlobalSystemMediaTransportControlsSession? found = null;
        try
        {
            // Prefer an actively playing QQ Music session; fallback to any open QQ Music session
            var sessions = _smtcManager.GetSessions();
            foreach (var s in sessions)
            {
                if (!IsQQMusicApp(s.SourceAppUserModelId)) continue;
                var pb = s.GetPlaybackInfo();
                if (pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    found = s;
                    break;
                }
                found ??= s;
            }
        }
        catch { }

        bool changed;
        lock (_lock)
        {
            changed = !ReferenceEquals(_qqSession, found);
        }

        if (changed)
        {
            DetachQQSession();
            if (found is null)
            {
                lock (_lock) _lastTrackKey = "";
                StatusUpdated?.Invoke(new AutoGenreEqStatus(true, false, false, "", "", null, "等待 QQ 音乐播放歌曲..."));
                return;
            }

            lock (_lock) _qqSession = found;
            try
            {
                found.MediaPropertiesChanged += OnMediaPropertiesChanged;
                found.PlaybackInfoChanged += OnPlaybackInfoChanged;
            }
            catch { }
        }

        if (found is not null)
            _ = HandleSessionUpdateAsync(found, forceReapply: changed);
    }

    private void DetachQQSession()
    {
        GlobalSystemMediaTransportControlsSession? s;
        lock (_lock)
        {
            s = _qqSession;
            _qqSession = null;
        }
        if (s is null) return;
        try { s.MediaPropertiesChanged -= OnMediaPropertiesChanged; } catch { }
        try { s.PlaybackInfoChanged -= OnPlaybackInfoChanged; } catch { }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        if (!IsEnabled || _disposed) return;
        _ = HandleSessionUpdateAsync(sender, forceReapply: false);
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        if (!IsEnabled || _disposed) return;
        _ = HandleSessionUpdateAsync(sender, forceReapply: false);
    }

    private async Task HandleSessionUpdateAsync(GlobalSystemMediaTransportControlsSession session, bool forceReapply)
    {
        if (!IsEnabled || _disposed) return;

        try
        {
            var pb = session.GetPlaybackInfo();
            bool isPlaying = pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var media = await session.TryGetMediaPropertiesAsync();
            if (!IsEnabled || _disposed) return;

            string title = CleanField(media?.Title ?? "");
            string artist = CleanField(media?.Artist ?? "");
            string album = CleanField(media?.AlbumTitle ?? "");
            string smtcGenres = media?.Genres is { Count: > 0 } ? string.Join(" ", media.Genres) : "";

            if (string.IsNullOrWhiteSpace(title))
            {
                StatusUpdated?.Invoke(new AutoGenreEqStatus(true, false, isPlaying, "", "", null, "等待 QQ 音乐播放歌曲..."));
                return;
            }

            string trackKey = $"{title}||{artist}";
            bool isNewTrack;
            bool needApply;
            lock (_lock)
            {
                isNewTrack = !string.Equals(trackKey, _lastTrackKey, StringComparison.OrdinalIgnoreCase);
                _lastTrackKey = trackKey;
                needApply = forceReapply || (isPlaying && !string.Equals(trackKey, _lastAppliedTrackKey, StringComparison.OrdinalIgnoreCase));
            }

            if (!isNewTrack && !needApply)
            {
                if (_cache.TryGetValue(trackKey, out var cachedOnly))
                {
                    StatusUpdated?.Invoke(new AutoGenreEqStatus(true, true, isPlaying, title, artist, cachedOnly,
                        isPlaying ? $"已匹配「{cachedOnly.DisplayName}」" : $"已暂停 · {cachedOnly.DisplayName}"));
                }
                return;
            }

            long seq = Interlocked.Increment(ref _classifySeq);

            if (_cache.TryGetValue(trackKey, out var cached))
            {
                ApplyIfCurrent(seq, trackKey, title, artist, isPlaying, cached, needApply);
                return;
            }

            StatusUpdated?.Invoke(new AutoGenreEqStatus(true, true, isPlaying, title, artist, null, $"正在识别《{title}》曲风..."));

            var classified = await ClassifyFromQQMusicAsync(title, artist, album, smtcGenres).ConfigureAwait(false);
            _cache[trackKey] = classified;

            ApplyIfCurrent(seq, trackKey, title, artist, isPlaying, classified, needApply || isPlaying);
        }
        catch { }
    }

    private void ApplyIfCurrent(long seq, string trackKey, string title, string artist, bool isPlaying,
        SongGenreClassification classified, bool applyEq)
    {
        if (!IsEnabled || _disposed || Volatile.Read(ref _classifySeq) != seq) return;

        StatusUpdated?.Invoke(new AutoGenreEqStatus(
            true, true, isPlaying, title, artist, classified,
            isPlaying ? $"已自动调音 · {classified.Reason}" : $"已识别（暂停中）· {classified.DisplayName}"));

        if (applyEq && isPlaying)
        {
            lock (_lock) _lastAppliedTrackKey = trackKey;
            AutoEqMatched?.Invoke(classified, title, artist);
        }
    }

    private async Task<SongGenreClassification> ClassifyFromQQMusicAsync(
        string title, string artist, string album, string smtcGenres)
    {
        try
        {
            var meta = await FetchQQSongMetadataAsync(title, artist).ConfigureAwait(false);
            if (meta is not null)
            {
                string genreText = string.IsNullOrWhiteSpace(meta.Genre) ? smtcGenres : meta.Genre;
                return MusicGenreCatalog.Classify(
                    title, artist, string.IsNullOrWhiteSpace(meta.Album) ? album : meta.Album,
                    genreText, meta.GenreId, meta.Language, meta.Intro);
            }
        }
        catch { }

        // Offline / fallback classification from title + artist + SMTC genres
        return MusicGenreCatalog.Classify(title, artist, album, smtcGenres, 0, "", "");
    }

    private sealed record QQSongMeta(string Genre, int GenreId, string Language, string Intro, string Album);

    private async Task<QQSongMeta?> FetchQQSongMetadataAsync(string title, string artist)
    {
        string query = Uri.EscapeDataString(string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}");
        using var searchReq = new HttpRequestMessage(HttpMethod.Get,
            $"https://c.y.qq.com/soso/fcgi-bin/client_search_cp?p=1&n=6&w={query}&format=json");
        searchReq.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
        using var searchResp = await _http.SendAsync(searchReq).ConfigureAwait(false);
        if (!searchResp.IsSuccessStatusCode) return null;

        string searchJson = await searchResp.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var searchDoc = JsonDocument.Parse(searchJson);
        if (!searchDoc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("song", out var songObj) ||
            !songObj.TryGetProperty("list", out var list) ||
            list.ValueKind != JsonValueKind.Array)
            return null;

        // Title-first best candidate selection (prevents unrelated song mismatch!)
        string bestMid = "";
        long bestId = 0;
        string bestAlbum = "";
        int bestScore = int.MinValue;

        foreach (var item in list.EnumerateArray())
        {
            string sMid = item.TryGetProperty("songmid", out var m) ? m.GetString() ?? "" : "";
            long sId = item.TryGetProperty("songid", out var idEl) && idEl.TryGetInt64(out long v) ? v : 0;
            string sName = item.TryGetProperty("songname", out var n) ? n.GetString() ?? "" : "";
            string sAlbum = item.TryGetProperty("albumname", out var al) ? al.GetString() ?? "" : "";
            string sArtist = "";
            if (item.TryGetProperty("singer", out var singers) && singers.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var s in singers.EnumerateArray())
                    if (s.TryGetProperty("name", out var sn) && !string.IsNullOrWhiteSpace(sn.GetString()))
                        names.Add(sn.GetString()!);
                sArtist = string.Join(" ", names);
            }

            if (string.IsNullOrEmpty(sMid) && sId == 0) continue;
            int score = ScoreMatch(title, artist, sName, sArtist);
            if (score > bestScore)
            {
                bestScore = score;
                bestMid = sMid;
                bestId = sId;
                bestAlbum = sAlbum;
            }
        }

        if (bestScore < 0 || (string.IsNullOrEmpty(bestMid) && bestId == 0)) return null;

        // Fetch authoritative QQ Music song detail (genre, genreId, language, intro)
        string payloadJson = JsonSerializer.Serialize(new
        {
            songinfo = new
            {
                method = "get_song_detail_yqq",
                module = "music.pf_song_detail_svr",
                param = new { song_mid = bestMid, song_id = bestId }
            }
        });

        using var detailReq = new HttpRequestMessage(HttpMethod.Get,
            $"https://u.y.qq.com/cgi-bin/musicu.fcg?data={Uri.EscapeDataString(payloadJson)}");
        detailReq.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
        using var detailResp = await _http.SendAsync(detailReq).ConfigureAwait(false);
        if (!detailResp.IsSuccessStatusCode) return null;

        string detailJson = await detailResp.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var detailDoc = JsonDocument.Parse(detailJson);
        if (!detailDoc.RootElement.TryGetProperty("songinfo", out var si) ||
            !si.TryGetProperty("data", out var sd))
            return null;

        int genreId = 0;
        if (sd.TryGetProperty("track_info", out var ti) &&
            ti.TryGetProperty("genre", out var gidEl) &&
            gidEl.TryGetInt32(out int gid))
        {
            genreId = gid;
        }

        string genreText = "";
        string language = "";
        string intro = "";
        if (sd.TryGetProperty("info", out var info))
        {
            genreText = ExtractInfoValues(info, "genre");
            language = ExtractInfoValues(info, "lan");
            intro = ExtractInfoValues(info, "intro");
        }

        return new QQSongMeta(genreText, genreId, language, intro, bestAlbum);
    }

    private static string ExtractInfoValues(JsonElement info, string key)
    {
        if (!info.TryGetProperty(key, out var node) ||
            !node.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array)
            return "";

        var parts = new List<string>();
        foreach (var c in content.EnumerateArray())
        {
            if (c.TryGetProperty("value", out var v))
            {
                string val = (v.GetString() ?? "").Trim();
                if (!string.IsNullOrEmpty(val)) parts.Add(val);
            }
        }
        return string.Join(" ", parts);
    }

    private static int ScoreMatch(string targetTitle, string targetArtist, string candTitle, string candArtist)
    {
        string tt = Normalize(targetTitle);
        string ct = Normalize(candTitle);
        if (string.IsNullOrEmpty(tt) || string.IsNullOrEmpty(ct)) return -1000;

        int score;
        if (ct == tt) score = 120;
        else if (ct.Contains(tt, StringComparison.Ordinal) || tt.Contains(ct, StringComparison.Ordinal)) score = 70;
        else return -1000;

        string ta = Normalize(targetArtist);
        string ca = Normalize(candArtist);
        if (!string.IsNullOrEmpty(ta) && !string.IsNullOrEmpty(ca))
        {
            if (ca.Contains(ta, StringComparison.Ordinal) || ta.Contains(ca, StringComparison.Ordinal))
                score += 60;
        }
        return score;
    }

    private static string Normalize(string s)
    {
        string cleaned = CleanNoiseRegex.Replace(s ?? "", "");
        var chars = cleaned.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return new string(chars);
    }

    private static string CleanField(string raw)
        => (raw ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static bool IsQQMusicApp(string? appId)
        => !string.IsNullOrEmpty(appId) &&
           (appId.Contains("QQMusic", StringComparison.OrdinalIgnoreCase) ||
            appId.Contains("Tencent", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        DetachAll();
        _http.Dispose();
    }
}
