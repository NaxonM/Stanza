// language: C#, file: Services/LyricsService.cs, runtime: .NET 9, target: Windows 10/11 x64
// Port of LyricsClient.qml + LyricsLrcLib.qml + LrcParser.qml + Utils.qml.
// LRCLIB /api/get → /api/search (name pair → free query) → decorated-strip retry.
// Fetched cache persists to %APPDATA%\Stanza\lyrics-cache.json with an 8 MB byte
// ceiling and oldest-first eviction; user lyrics (user-lyrics.json) override and never
// auto-delete. Ad filter and 429 Retry-After handling are ports of the QML logic.
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Stanza.Models;

namespace Stanza.Services;

public sealed record LyricLine(double Time, string Text);

public class LyricsService : INotifyPropertyChanged
{
    public static LyricsService Instance { get; } = new();

    public static string ClientId => _clientId.Value;
    private static readonly Lazy<string> _clientId = new(() =>
        $"Stanza/{App.VersionString} (https://github.com/NaxonM/Stanza)");

    private static readonly HttpClient Http = CreateClient();
    private const string Endpoint = "https://lrclib.net";

    // ── state (LyricsClient.qml surface) ─────────────────────────────────────
    public string State { get; private set; } = "idle"; // idle|loading|synced|unsynced|instrumental|rateLimited|ad|none
    public IReadOnlyList<LyricLine> SyncedLyrics { get; private set; } = null;
    public string PlainLyrics { get; private set; } = "";
    public int RetryAfterSec { get; private set; }
    public double EstimatedDuration => (SyncedLyrics != null && SyncedLyrics.Count > 0)
        ? Math.Ceiling(SyncedLyrics[^1].Time + 5.0)
        : 0;

    private Dictionary<string, CacheEntry> _memoryCache = new(StringComparer.Ordinal);
    private Dictionary<string, CacheEntry> _userMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _negativeCache = new(StringComparer.Ordinal);
    private readonly object _negativeCacheLock = new();
    private const long NegativeCacheTtlMs = 30 * 60 * 1000L; // 30 minutes
    private long _blockedUntilMs;
    private int _requestId;

    private readonly System.Windows.Threading.DispatcherTimer _cacheSaveTimer;
    private bool _cacheDirty;
    private long _cacheGeneration;
    private readonly object _cacheGate = new();
    private readonly object _diskWriteGate = new();

    public LyricsService()
    {
        _cacheSaveTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _cacheSaveTimer.Tick += OnCacheSaveTimerTick;
    }

    private void OnCacheSaveTimerTick(object sender, EventArgs e)
    {
        _cacheSaveTimer.Stop();
        _ = FlushCacheAsync();
    }

    public string LastTrack = "", LastArtist = "", LastAlbum = "";
    public double LastLengthSec;

    private const int MaxPayloadBytes = 8_000_000;

    public string CurrentKey => CacheKey(LastTrack, LastArtist, LastAlbum, DurationSeconds(LastLengthSec));
    public string CurrentUserKey => UserKey(LastTrack, LastArtist, LastAlbum);
    public bool HasUserLyrics => _userMap.ContainsKey(CurrentUserKey) || _userMap.ContainsKey(CurrentKey);
    public int FetchedCount { get { lock (_cacheGate) return _memoryCache.Count; } }
    public int UserCount => _userMap.Count;

    public event PropertyChangedEventHandler PropertyChanged;
    private void Raise(params string[] names)
    {
        foreach (var n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    private static HttpClient CreateClient()
    {
        // lrclib /api/get regularly takes ~6s (verified live); leave headroom for
        // the search fallback chain that runs when the signature lookup misses.
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.Add("Lrclib-Client", ClientId);
        return c;
    }

    // ── LRC parsing (LrcParser.qml) ─────────────────────────────────────────
    private static readonly Regex OffsetRe = new(@"\[offset:([+-]?\d+)\]", RegexOptions.IgnoreCase);
    private static readonly Regex TagRe = new(@"\[(\d{1,2}):(\d{2})(?:\.(\d{1,3}))?\]");
    private static readonly Regex HtmlTagRe = new(@"<[^>]+>");
    private static readonly Regex WsRe = new(@"\s+");

    public static List<LyricLine> ParseLyrics(string text)
    {
        if (string.IsNullOrEmpty(text)) return new List<LyricLine>();
        double offset = 0;
        var om = OffsetRe.Match(text);
        if (om.Success && int.TryParse(om.Groups[1].Value, out var rawOffsetMs))
        {
            // Note: LRC specification states that a positive [offset:+ms] should shift lyrics earlier (subtracting time).
            // Stanza currently preserves the existing convention (+offset added to timestamp). Leave as-is per spec.
            offset = rawOffsetMs / 1000.0;
        }

        var lyrics = new List<(double t, string s)>();
        foreach (var line in text.Split('\n'))
        {
            var tags = new List<double>();
            foreach (Match m in TagRe.Matches(line))
            {
                var minutes = int.Parse(m.Groups[1].Value);
                var seconds = int.Parse(m.Groups[2].Value);
                double frac = 0;
                if (m.Groups[3].Success)
                    frac = int.Parse(m.Groups[3].Value) / Math.Pow(10, m.Groups[3].Length);
                tags.Add(minutes * 60 + seconds + frac);
            }
            if (tags.Count == 0) continue;

            var lyricText = WsRe.Replace(
                HtmlTagRe.Replace(TagRe.Replace(line, ""), ""), " ").Trim();
            foreach (var t in tags)
                lyrics.Add((t + offset, lyricText));
        }
        return lyrics.OrderBy(x => x.t).Select(x => new LyricLine(x.t, x.s)).ToList();
    }

    public static string ParsePlain(string text) =>
        string.IsNullOrEmpty(text) ? "" : WsRe.Replace(HtmlTagRe.Replace(text, ""), " ").Trim();

    public static int DurationSeconds(double lengthSec)
    {
        if (lengthSec <= 0) return 0;
        var sec = (int)Math.Round(lengthSec);
        return sec < 1 || sec > 3600 ? 0 : sec;
    }

    public static bool IsAd(string track, string artist, double lengthSec)
    {
        if (lengthSec > 0 && lengthSec < 5) return true;
        var t = (track ?? "").ToLowerInvariant().Trim();
        var a = (artist ?? "").ToLowerInvariant().Trim();
        if (t.Length == 0) return false;

        bool isAdTitle = t is "advertisement" or "advert" or "spotify";
        bool isAdArtist = a.Length == 0 || a == "spotify";
        if (isAdTitle && isAdArtist) return true;

        return false;
    }

    public static string CacheKey(string track, string artist, string album, int durSec) =>
        $"{track ?? ""}|{artist ?? ""}|{album ?? ""}|{durSec}".ToLowerInvariant();

    public static string UserKey(string track, string artist, string album) =>
        $"{track ?? ""}|{artist ?? ""}|{album ?? ""}".ToLowerInvariant();

    public bool IsNegativeCached(string key)
    {
        lock (_negativeCacheLock)
        {
            if (_negativeCache.TryGetValue(key, out var missTime))
                return (Environment.TickCount64 - missTime) < NegativeCacheTtlMs;
            return false;
        }
    }

    public void PutNegativeCache(string key)
    {
        lock (_negativeCacheLock)
        {
            _negativeCache[key] = Environment.TickCount64;
        }
    }

    // ── request flow ─────────────────────────────────────────────────────────
    private CancellationTokenSource _cts;

    public void Reset()
    {
        Interlocked.Increment(ref _requestId);
        try { _cts?.Cancel(); } catch { }
        _cts = null;
        SetState("idle", null, "");
        RetryAfterSec = 0;
        Raise(nameof(RetryAfterSec));
    }

    private void SetState(string state, IReadOnlyList<LyricLine> synced, string plain)
    {
        State = state;
        SyncedLyrics = synced;
        PlainLyrics = plain;
        Raise(nameof(SyncedLyrics), nameof(PlainLyrics), nameof(State));
    }

    private void ApplyResult(ApiResult result, bool fromUser)
    {
        switch (result?.Kind ?? "none")
        {
            case "synced":
                SetState("synced", result.Synced, result.Plain);
                break;
            case "unsynced":
                SetState("unsynced", null, result.Plain);
                break;
            case "instrumental":
                SetState("instrumental", null, "");
                break;
            case "ad":
                SetState("ad", null, "");
                break;
            case "rateLimited":
                RetryAfterSec = Math.Max(1, result.RetryAfter);
                _blockedUntilMs = Environment.TickCount64 + RetryAfterSec * 1000L;
                SetState("rateLimited", null, "");
                Raise(nameof(RetryAfterSec));
                break;
            default:
                SetState("none", null, "");
                break;
        }
    }

    public async void Request(string track, string artist, string album, double lengthSec)
    {
        LastTrack = track ?? "";
        LastArtist = artist ?? "";
        LastAlbum = album ?? "";
        LastLengthSec = lengthSec;

        // Supersede and cancel any previous in-flight lyrics fetch immediately so even cache/ad/offline
        // early returns cannot be overwritten later by a slow response from the prior track.
        int id = Interlocked.Increment(ref _requestId);
        try { _cts?.Cancel(); } catch { }
        _cts = null;

        if (string.IsNullOrEmpty(track) || string.IsNullOrEmpty(artist))
        {
            SetState("idle", null, "");
            RetryAfterSec = 0;
            Raise(nameof(RetryAfterSec));
            return;
        }

        if (IsAd(track, artist, lengthSec))
        {
            ApplyResult(new ApiResult { Kind = "ad" }, false);
            return;
        }

        var durSec = DurationSeconds(lengthSec);
        var key = CacheKey(track, artist, album, durSec);
        var userKey = UserKey(track, artist, album);

        if (_userMap.TryGetValue(userKey, out var userEntry) || _userMap.TryGetValue(key, out userEntry))
        {
            ApplyResult(ExpandEntry(userEntry), true);
            return;
        }

        CacheEntry cached;
        lock (_cacheGate)
        {
            if (_memoryCache.TryGetValue(key, out cached))
                cached.a = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        if (cached != null)
        {
            ApplyResult(ExpandEntry(cached), false);
            return;
        }

        var now = Environment.TickCount64;
        lock (_negativeCacheLock)
        {
            if (_negativeCache.TryGetValue(key, out var missTime))
            {
                if (now - missTime < NegativeCacheTtlMs)
                {
                    Logger.LogVerbose($"lyrics negative cache hit for '{track}'");
                    SetState("none", null, "");
                    return;
                }
                else
                {
                    _negativeCache.Remove(key);
                }
            }
        }

        if (now < _blockedUntilMs)
        {
            RetryAfterSec = Math.Max(1, (int)Math.Ceiling((_blockedUntilMs - now) / 1000.0));
            SetState("rateLimited", null, "");
            Raise(nameof(RetryAfterSec));
            return;
        }

        if (App.Config?.fetchLyricsOnline == false)
        {
            SetState("none", null, "");
            return;
        }

        SetState("loading", null, "");

        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;

        try
        {
            var result = await FetchLyricsAsync(track, artist, album, durSec, ct);
            Logger.LogVerbose($"lyrics fetch: '{track}' → kind={result?.Kind} synced={result?.Synced?.Count ?? 0} plain={result?.Plain?.Length ?? 0}");
            if (id != Volatile.Read(ref _requestId) || ct.IsCancellationRequested) return;
            if (result != null)
            {
                if (result.Kind == "rateLimited")
                {
                    ApplyResult(result, false);
                    return;
                }
                if (result.Kind == "none")
                {
                    lock (_negativeCacheLock)
                    {
                        _negativeCache[key] = Environment.TickCount64;
                    }
                }
                else
                {
                    PutCache(key, result);
                }
                ApplyResult(result, false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            /* superseded by a newer request */
        }
        catch (TaskCanceledException)
        {
            // HttpClient timeout — ct was not cancelled by us
            Logger.LogVerbose($"lyrics fetch timed out for '{track}'");
            if (id == Volatile.Read(ref _requestId))
                ApplyResult(new ApiResult { Kind = "none" }, false);
        }
        catch (RateLimitException rle)
        {
            var retrySec = Math.Max(1, rle.RetryAfter);
            _blockedUntilMs = Environment.TickCount64 + retrySec * 1000L;
            Logger.Log($"lyrics rate-limited, retry after {retrySec}s");
            if (id == Volatile.Read(ref _requestId))
            {
                RetryAfterSec = retrySec;
                Raise(nameof(RetryAfterSec));
                ApplyResult(new ApiResult { Kind = "rateLimited", RetryAfter = retrySec }, false);
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"lyrics fetch FAILED: {ex.GetType().Name}: {ex.Message}");
            if (id == Volatile.Read(ref _requestId))
                ApplyResult(new ApiResult { Kind = "none" }, false);
        }
    }

    private static string StripDecorations(string name) => WsRe.Replace(
        Regex.Replace(
            Regex.Replace(
                Regex.Replace(name ?? "", @"\s*[\(\[\{][^)\]\}]{0,80}[\)\]\}]\s*", " "),
                @"\s+featuring\s+.+$", "", RegexOptions.IgnoreCase),
            @"\s+(feat\.?|ft\.?)\s+.+$", "", RegexOptions.IgnoreCase),
        " ").Trim();

    public sealed record ApiResult
    {
        public string Kind { get; set; } = "none";
        public IReadOnlyList<LyricLine> Synced { get; set; } = Array.Empty<LyricLine>();
        public string Plain { get; set; } = "";
        public int RetryAfter { get; set; } = 1;
    }

    private async Task<ApiResult> FetchLyricsAsync(string track, string artist, string album, int durSec, CancellationToken ct)
    {
        // A failing/slow signature lookup must not abort the chain — fall straight
        // through to the search fallbacks (timeouts previously orphaned requests).
        ApiResult get = null;
        try
        {
            get = await GetBySignatureAsync(track, artist, album, durSec, ct);
        }
        catch (RateLimitException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Logger.Log($"lyrics get failed, falling back to search: {ex.GetType().Name}: {ex.Message}");
        }
        if (get != null && get.Kind != "none") return get;

        var search = await SearchFallbackAsync(track, artist, durSec, ct);
        if (search != null && search.Kind != "none") return search;

        var clean = StripDecorations(track);
        if (!string.IsNullOrEmpty(clean) && clean != track)
            return await SearchFallbackAsync(clean, artist, durSec, ct) ?? new ApiResult { Kind = "none" };

        return search ?? new ApiResult { Kind = "none" };
    }

    private async Task<ApiResult> GetBySignatureAsync(string track, string artist, string album, int durSec, CancellationToken ct)
    {
        var url = $"{Endpoint}/api/get?track_name={Uri.EscapeDataString(track)}&artist_name={Uri.EscapeDataString(artist)}";
        if (!string.IsNullOrEmpty(album)) url += $"&album_name={Uri.EscapeDataString(album)}";
        if (durSec >= 1 && durSec <= 3600) url += $"&duration={durSec}";
        var data = await GetJsonAsync(url, ct);
        return ResultFromRecord(data);
    }

    private static ApiResult ResultFromRecord(JsonElement? data)
    {
        if (data == null || data.Value.ValueKind != JsonValueKind.Object)
            return new ApiResult { Kind = "none" };
        var d = data.Value;
        if (d.TryGetProperty("instrumental", out var inst) && inst.ValueKind == JsonValueKind.True)
            return new ApiResult { Kind = "instrumental" };

        var synced = d.TryGetProperty("syncedLyrics", out var sl) && sl.ValueKind == JsonValueKind.String
            ? ParseLyrics(sl.GetString())
            : new List<LyricLine>();
        var plain = d.TryGetProperty("plainLyrics", out var pl) && pl.ValueKind == JsonValueKind.String
            ? ParsePlain(pl.GetString())
            : "";
        if (synced.Count > 0) return new ApiResult { Kind = "synced", Synced = synced, Plain = plain };
        if (!string.IsNullOrEmpty(plain)) return new ApiResult { Kind = "unsynced", Plain = plain };
        return new ApiResult { Kind = "none" };
    }

    public const double MaxSyncedDurationDiffSec = 5.0;

    public static ApiResult PickSearchHit(JsonElement? resultsEl, int durSec, string reqTrack = null, string reqArtist = null, bool isFreeQuery = false)
    {
        if (resultsEl == null || resultsEl.Value.ValueKind != JsonValueKind.Array)
            return null;
        ApiResult bestSynced = null, plain = null;
        double bestDiff = 1e9;
        bool instrumental = false;

        foreach (var item in resultsEl.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            item.TryGetProperty("duration", out var durEl);
            double itemDur = durEl.ValueKind == JsonValueKind.Number ? durEl.GetDouble() : 0;
            bool durationUnknown = durSec < 1 || itemDur <= 0;

            if (isFreeQuery || durationUnknown)
            {
                string itemTrack = null;
                if (item.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String)
                    itemTrack = tn.GetString();
                else if (item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    itemTrack = n.GetString();

                string itemArtist = null;
                if (item.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String)
                    itemArtist = an.GetString();

                var normItemTrack = MediaService.Norm(itemTrack);
                var normItemArtist = MediaService.Norm(itemArtist);
                var normReqTrack = MediaService.Norm(reqTrack);
                var normReqArtist = MediaService.Norm(reqArtist);

                if (normReqTrack == null || normReqArtist == null ||
                    !string.Equals(normItemTrack, normReqTrack, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(normItemArtist, normReqArtist, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            var rec = ResultFromRecord(item);
            if (rec.Kind == "instrumental")
            {
                instrumental = true;
            }
            else if (rec.Kind == "synced")
            {
                if (durSec >= 1 && itemDur > 0)
                {
                    double diff = Math.Abs(itemDur - durSec);
                    if (diff > MaxSyncedDurationDiffSec)
                    {
                        // Reject synced candidates whose duration differs by more than 5 seconds
                        continue;
                    }
                    if (diff <= 2)
                        return rec;
                    if (diff < bestDiff) { bestDiff = diff; bestSynced = rec; }
                }
                else if (bestSynced == null)
                {
                    bestSynced = rec;
                }
            }
            else if (rec.Kind == "unsynced" && plain == null)
            {
                plain = rec;
            }
        }
        return bestSynced ?? plain ?? (instrumental ? new ApiResult { Kind = "instrumental" } : null);
    }

    private async Task<ApiResult> SearchFallbackAsync(string track, string artist, int durSec, CancellationToken ct)
    {
        var url = $"{Endpoint}/api/search?track_name={Uri.EscapeDataString(track)}&artist_name={Uri.EscapeDataString(artist)}";
        var res = await GetJsonAsync(url, ct);
        var hit = PickSearchHit(res, durSec, track, artist, isFreeQuery: false);
        if (hit != null) return hit;

        var url2 = $"{Endpoint}/api/search?q={Uri.EscapeDataString(track + " " + artist)}";
        var res2 = await GetJsonAsync(url2, ct);
        return PickSearchHit(res2, durSec, track, artist, isFreeQuery: true);
    }

    public static int ParseRetryAfterSeconds(System.Net.Http.Headers.RetryConditionHeaderValue retryAfter, DateTimeOffset? nowUtc = null)
    {
        if (retryAfter?.Delta is TimeSpan ts)
            return Math.Max(1, (int)Math.Ceiling(ts.TotalSeconds));
        if (retryAfter?.Date is DateTimeOffset dt)
        {
            var remaining = (dt - (nowUtc ?? DateTimeOffset.UtcNow)).TotalSeconds;
            return Math.Max(1, (int)Math.Ceiling(remaining));
        }
        return 1;
    }

    private static async Task<JsonElement?> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, ct);
        if ((int)resp.StatusCode == 404) return null;
        if ((int)resp.StatusCode == 429)
            throw new RateLimitException(ParseRetryAfterSeconds(resp.Headers.RetryAfter));
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch { throw new InvalidDataException("invalid json"); }
    }

    private sealed class RateLimitException : Exception
    {
        public int RetryAfter;
        public RateLimitException(int retry) { RetryAfter = retry; }
    }

    // ── caches ───────────────────────────────────────────────────────────────
    private sealed class CacheEntry
    {
        public string k { get; set; }
        public List<List<double>> l { get; set; } = new(); // [time, text-as-?] — text stored via second list
        public List<string> t { get; set; } = new();       // parallel texts (kept separate for compact JSON)
        public string p { get; set; } = "";
        public long a { get; set; }
    }

    private static CacheEntry CompactEntry(ApiResult result)
    {
        var e = new CacheEntry { k = result.Kind, p = result.Plain ?? "", a = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        foreach (var line in result.Synced ?? Array.Empty<LyricLine>())
        {
            e.l.Add(new List<double> { Math.Round(line.Time, 3) });
            e.t.Add(line.Text ?? "");
        }
        return e;
    }

    private static ApiResult ExpandEntry(CacheEntry entry)
    {
        if (entry == null) return null;
        var synced = new List<LyricLine>();
        for (int i = 0; i < entry.l?.Count; i++)
        {
            var times = entry.l[i];
            if (times == null || times.Count == 0) continue;
            var text = i < entry.t?.Count ? entry.t[i] : "";
            synced.Add(new LyricLine(times[0], text));
        }
        return new ApiResult { Kind = entry.k ?? "none", Synced = synced, Plain = entry.p ?? "" };
    }

    public void PutCache(string key, ApiResult result)
    {
        if (result == null || result.Kind is "rateLimited" or "ad" or "none") return;
        lock (_cacheGate)
        {
            _memoryCache[key] = CompactEntry(result);
            _cacheDirty = true;
        }
        RestartCacheSaveTimer();
        Raise(nameof(FetchedCount));
    }

    private Dictionary<string, CacheEntry> CloneCacheSnapshotLocked()
    {
        var snapshot = new Dictionary<string, CacheEntry>(_memoryCache.Count, StringComparer.Ordinal);
        foreach (var kv in _memoryCache)
        {
            var v = kv.Value;
            if (v == null) continue;
            snapshot[kv.Key] = new CacheEntry
            {
                k = v.k,
                p = v.p,
                a = v.a,
                l = v.l != null ? v.l.Select(row => row != null ? new List<double>(row) : new List<double>()).ToList() : new List<List<double>>(),
                t = v.t != null ? new List<string>(v.t) : new List<string>()
            };
        }
        return snapshot;
    }

    private void RestartCacheSaveTimer()
    {
        try
        {
            if (_cacheSaveTimer.Dispatcher.CheckAccess())
            {
                _cacheSaveTimer.Stop();
                _cacheSaveTimer.Start();
            }
            else
            {
                _cacheSaveTimer.Dispatcher.BeginInvoke(() =>
                {
                    _cacheSaveTimer.Stop();
                    _cacheSaveTimer.Start();
                });
            }
        }
        catch
        {
            _ = FlushCacheAsync();
        }
    }

    public void FlushCache() => FlushCache(AppConfig.FetchedCachePath);

    public void FlushCache(string path)
    {
        Dictionary<string, CacheEntry> snapshot;
        long gen;
        lock (_cacheGate)
        {
            if (!_cacheDirty) return;
            _cacheDirty = false;
            gen = _cacheGeneration;
            snapshot = CloneCacheSnapshotLocked();
        }

        SavePersistentCacheSnapshot(snapshot, path, gen);
    }

    public Task FlushCacheAsync() => FlushCacheAsync(AppConfig.FetchedCachePath);

    public Task FlushCacheAsync(string path)
    {
        Dictionary<string, CacheEntry> snapshot;
        long gen;
        lock (_cacheGate)
        {
            if (!_cacheDirty) return Task.CompletedTask;
            _cacheDirty = false;
            gen = _cacheGeneration;
            snapshot = CloneCacheSnapshotLocked();
        }

        return Task.Run(() => SavePersistentCacheSnapshot(snapshot, path, gen));
    }

    public void LoadPersistentCache() => LoadPersistentCache(AppConfig.FetchedCachePath);

    public void LoadPersistentCache(string path)
    {
        if (!File.Exists(path))
        {
            lock (_cacheGate)
            {
                _memoryCache = new(StringComparer.Ordinal);
                _cacheDirty = false;
                _cacheGeneration++;
            }
            return;
        }
        Dictionary<string, CacheEntry> loaded;
        try
        {
            var text = File.ReadAllText(path);
            JsonElement entriesElement;
            using (var doc = JsonDocument.Parse(text))
            {
                if (doc.RootElement.TryGetProperty("entries", out var entries))
                    entriesElement = entries.Clone();
                else
                    entriesElement = default;
            }
            loaded = entriesElement.ValueKind != JsonValueKind.Undefined
                ? JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(entriesElement.GetRawText()) ?? new(StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            Logger.Log($"LyricsService.LoadPersistentCache failed: {ex.Message}");
            try
            {
                var corruptPath = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
                File.Copy(path, corruptPath, overwrite: true);
                Logger.Log($"Backed up corrupt lyrics cache to {corruptPath}");
            }
            catch (Exception copyEx)
            {
                Logger.Log($"Failed to backup corrupt lyrics cache: {copyEx.Message}");
            }
            loaded = new(StringComparer.Ordinal);
        }
        lock (_cacheGate)
        {
            _memoryCache = loaded;
            _cacheDirty = false;
            _cacheGeneration++;
        }
        Raise(nameof(FetchedCount));
    }

    public void LoadUserLyrics() => LoadUserLyrics(AppConfig.UserLyricsPath);

    public void LoadUserLyrics(string path)
    {
        if (!File.Exists(path)) { _userMap = new(StringComparer.Ordinal); return; }
        try
        {
            var text = File.ReadAllText(path);
            JsonElement entriesElement;
            using (var doc = JsonDocument.Parse(text))
            {
                if (doc.RootElement.TryGetProperty("entries", out var entries))
                    entriesElement = entries.Clone();
                else
                    entriesElement = default;
            }
            _userMap = entriesElement.ValueKind != JsonValueKind.Undefined
                ? JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(entriesElement.GetRawText()) ?? new(StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            Logger.Log($"LyricsService.LoadUserLyrics failed: {ex.Message}");
            try
            {
                var corruptPath = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
                File.Copy(path, corruptPath, overwrite: true);
                Logger.Log($"Backed up corrupt user lyrics to {corruptPath}");
            }
            catch (Exception copyEx)
            {
                Logger.Log($"Failed to backup corrupt user lyrics: {copyEx.Message}");
            }
            _userMap = new(StringComparer.Ordinal);
        }
        Raise(nameof(UserCount));
    }

    private void SavePersistentCacheSnapshot(Dictionary<string, CacheEntry> snapshot, string path, long expectedGeneration)
    {
        lock (_diskWriteGate)
        {
            if (Volatile.Read(ref _cacheGeneration) != expectedGeneration)
                return;

            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var evictedKeys = new List<(string Key, long AccessTime)>();
                string json = "";
                for (int guard = 0; guard < 80; guard++)
                {
                    json = JsonSerializer.Serialize(new { v = 2, entries = snapshot });
                    if (Encoding.UTF8.GetByteCount(json) <= MaxPayloadBytes) break;
                    if (snapshot.Count == 0) break;
                    var drop = Math.Max(1, snapshot.Count / 20);
                    foreach (var kv in snapshot.OrderBy(kv => kv.Value.a).Take(drop).ToList())
                    {
                        evictedKeys.Add((kv.Key, kv.Value.a));
                        snapshot.Remove(kv.Key);
                    }
                    if (snapshot.Count == 0)
                    {
                        json = JsonSerializer.Serialize(new { v = 2, entries = snapshot });
                        break;
                    }
                }
                AtomicFile.WriteAllTextAtomic(path, json);
                if (evictedKeys.Count > 0)
                {
                    lock (_cacheGate)
                    {
                        if (Volatile.Read(ref _cacheGeneration) == expectedGeneration)
                        {
                            foreach (var (evKey, evictedA) in evictedKeys)
                            {
                                if (_memoryCache.TryGetValue(evKey, out var current) && current.a <= evictedA)
                                    _memoryCache.Remove(evKey);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"LyricsService.SavePersistentCache failed: {ex.Message}");
            }
        }
    }

    private void SaveUserMap()
    {
        try
        {
            Directory.CreateDirectory(AppConfig.DataDir);
            var json = JsonSerializer.Serialize(new { v = 1, entries = _userMap });
            AtomicFile.WriteAllTextAtomic(AppConfig.UserLyricsPath, json);
        }
        catch (Exception ex)
        {
            Logger.Log($"LyricsService.SaveUserMap failed: {ex.Message}");
        }
        Raise(nameof(UserCount));
    }

    public void ClearFetchedCache() => ClearFetchedCache(AppConfig.FetchedCachePath);

    public void ClearFetchedCache(string path)
    {
        long gen;
        lock (_cacheGate)
        {
            _memoryCache.Clear();
            _cacheDirty = false;
            gen = ++_cacheGeneration;
        }
        lock (_negativeCacheLock)
        {
            _negativeCache.Clear();
        }
        try { _cacheSaveTimer?.Stop(); } catch { }
        SavePersistentCacheSnapshot(new Dictionary<string, CacheEntry>(StringComparer.Ordinal), path, gen);
        Raise(nameof(FetchedCount));
    }

    public void ClearUserLyrics()
    {
        _userMap.Clear();
        SaveUserMap();
        Raise(nameof(UserCount), nameof(HasUserLyrics));
        if (!string.IsNullOrEmpty(LastTrack) || !string.IsNullOrEmpty(LastArtist))
            Request(LastTrack, LastArtist, LastAlbum, LastLengthSec);
        else if (State is "synced" or "unsynced")
            Reset();
    }

    // ── user lyrics editor (LyricsClient saveUserLyrics etc.) ───────────────
    public ApiResult ResultFromRaw(string raw)
    {
        var synced = ParseLyrics(raw);
        var plain = ParsePlain(raw);
        if (synced.Count > 0) return new ApiResult { Kind = "synced", Synced = synced, Plain = plain };
        if (!string.IsNullOrEmpty(plain)) return new ApiResult { Kind = "unsynced", Plain = plain };
        return new ApiResult { Kind = "none" };
    }

    public bool SaveUserLyrics(string raw, string key = null)
    {
        var targetKey = key ?? CurrentUserKey;
        if (string.IsNullOrEmpty(targetKey)) return false;
        var result = ResultFromRaw(raw);
        if (result.Kind == "none") return false;
        _userMap[targetKey] = CompactEntry(result);
        SaveUserMap();
        if (targetKey == CurrentUserKey || targetKey == CurrentKey)
        {
            ApplyResult(result, true);
        }
        Raise(nameof(HasUserLyrics));
        return true;
    }

    public void RemoveUserLyrics(string key = null)
    {
        bool isCurrentTrack = key == null ||
            string.Equals(key, CurrentUserKey, StringComparison.Ordinal) ||
            string.Equals(key, CurrentKey, StringComparison.Ordinal);

        bool removed = false;
        if (key == null)
        {
            removed |= _userMap.Remove(CurrentUserKey);
            removed |= _userMap.Remove(CurrentKey);
        }
        else if (!string.IsNullOrEmpty(key))
        {
            removed |= _userMap.Remove(key);
            if (isCurrentTrack)
            {
                removed |= _userMap.Remove(CurrentUserKey);
                removed |= _userMap.Remove(CurrentKey);
            }
        }

        if (removed)
        {
            SaveUserMap();
            Raise(nameof(HasUserLyrics));
        }

        if (isCurrentTrack)
            Request(LastTrack, LastArtist, LastAlbum, LastLengthSec);
    }

    public string RawTextForCurrent()
    {
        if (State == "synced" && SyncedLyrics is { Count: > 0 })
            return string.Join("\n", SyncedLyrics.Select(l => FormatLrcLine(l.Time, l.Text)));
        return PlainLyrics ?? "";
    }

    public static string FormatLrcLine(double time, string text)
    {
        int totalCs = (int)Math.Round(Math.Max(0, time) * 100.0);
        int m = totalCs / 6000;
        int whole = (totalCs / 100) % 60;
        int cs = totalCs % 100;
        return $"[{m:00}:{whole:00}.{cs:00}]{text}";
    }

    public void Refetch()
    {
        lock (_cacheGate)
        {
            if (_memoryCache.Remove(CurrentKey))
                _cacheDirty = true;
        }
        lock (_negativeCacheLock)
        {
            _negativeCache.Remove(CurrentKey);
            _negativeCache.Remove(CurrentUserKey);
        }
        RestartCacheSaveTimer();
        _blockedUntilMs = 0;
        Request(LastTrack, LastArtist, LastAlbum, LastLengthSec);
    }
}
