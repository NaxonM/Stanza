// language: C#, file: Services/TranslationService.cs, runtime: .NET 9, target: Windows 10/11 x64
// OpenAI-compatible BYOK lyrics translation service: batches a track's non-empty lines
// into a single JSON /chat/completions call, preserves LRC timestamps 1:1, caches translations
// on disk (%APPDATA%\Stanza\translations-cache.json), and loads keys from SecretStore.
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Stanza.Models;

namespace Stanza.Services;

public sealed record AiProviderPreset(
    string Id, string Name, string Endpoint, string DefaultModel, bool RequiresKey, string[] SuggestedModels);

public sealed record TranslationTarget(
    string ProviderId, string EndpointUrl, string Model, string ApiKey, int KeySlotIndex, bool IsFailover);

public class TranslationService : INotifyPropertyChanged
{
    public static TranslationService Instance { get; } = new();

    public static readonly IReadOnlyList<AiProviderPreset> Presets = new List<AiProviderPreset>
    {
        new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-4.1-mini", true,
            ["gpt-4.1-mini", "gpt-5-mini", "gpt-4o-mini"]),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1", "openrouter/free", true,
            ["openrouter/free", "openai/gpt-4.1-mini", "google/gemini-2.5-flash"]),
        new("groq", "Groq", "https://api.groq.com/openai/v1", "llama-3.3-70b-versatile", true,
            ["llama-3.3-70b-versatile", "llama-3.1-8b-instant", "openai/gpt-oss-20b"]),
        new("gemini", "Gemini (OpenAI API)", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-3.5-flash-lite", true,
            ["gemini-3.5-flash-lite", "gemini-3.5-flash", "gemini-3-flash"]),
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1", "deepseek-chat", true,
            ["deepseek-chat", "deepseek-reasoner"]),
        new("ollama", "Ollama / Local", "http://127.0.0.1:11434/v1", "llama3.2", false,
            ["llama3.2", "qwen2.5", "gemma2"]),
        new("custom", "Custom", "", "", false,
            Array.Empty<string>()),
    };

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(45),
    };

    private const int MaxPayloadBytes = 4_000_000;

    private sealed class CacheEntry
    {
        public long a { get; set; }
        public List<string> l { get; set; }
        public bool s { get; set; }
    }

    private readonly object _cacheGate = new();
    private readonly object _diskWriteGate = new();
    private Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private bool _cacheDirty;
    private long _cacheGeneration;
    private System.Windows.Threading.DispatcherTimer _cacheSaveTimer;
    private CancellationTokenSource _cts;
    private int _requestId;
    private bool _attached;
    private int _primaryKeyCursor;
    private int _failoverKeyCursor;

    public string State { get; private set; } = "idle"; // idle|translating|ready|skipped|error
    public string ErrorMessage { get; private set; } = "";
    public string ActiveCacheKey { get; private set; } = "";
    public string ActiveRouteLabel { get; private set; } = "";
    public IReadOnlyList<string> TranslatedLines { get; private set; }
    public string TranslatedPlain { get; private set; } = "";
    public int CachedCount { get { lock (_cacheGate) return _cache.Count; } }

    public event PropertyChangedEventHandler PropertyChanged;

    public void Attach()
    {
        if (_attached) return;
        _attached = true;

        _cacheSaveTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _cacheSaveTimer.Tick += (_, _) =>
        {
            _cacheSaveTimer.Stop();
            _ = FlushCacheAsync();
        };

        LyricsService.Instance.PropertyChanged += OnLyricsPropertyChanged;
        if (App.Instance != null)
            App.Instance.ConfigChanged += OnConfigChanged;
    }

    private void OnConfigChanged()
    {
        var c = App.Config;
        if (c == null || !c.aiTranslateEnabled)
        {
            if (State != "idle") Reset();
            return;
        }
        var expected = BuildCurrentRequestCacheKey(out _, out _);
        if (!string.IsNullOrEmpty(expected) && (expected != ActiveCacheKey || State == "error"))
        {
            if (c.aiTranslateAuto)
                _ = TranslateCurrentAsync(force: false);
            else if (!TryApplyFromCache(expected))
                Reset();
        }
    }

    private void OnLyricsPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(LyricsService.State) or nameof(LyricsService.SyncedLyrics) or nameof(LyricsService.PlainLyrics)))
            return;

        var ls = LyricsService.Instance;
        if (ls.State is not ("synced" or "unsynced"))
        {
            Reset();
            return;
        }

        var c = App.Config;
        if (c == null || !c.aiTranslateEnabled)
        {
            Reset();
            return;
        }

        var key = BuildCurrentRequestCacheKey(out _, out _);
        if (string.IsNullOrEmpty(key))
        {
            Reset();
            return;
        }

        if (key == ActiveCacheKey && State is "ready" or "translating" or "skipped") return;
        if (TryApplyFromCache(key)) return;

        if (c.aiTranslateAuto)
            _ = TranslateCurrentAsync(force: false);
        else
            Reset();
    }

    private int CancelPendingRequest()
    {
        int next = Interlocked.Increment(ref _requestId);
        try { _cts?.Cancel(); } catch { }
        _cts = null;
        return next;
    }

    public void Reset()
    {
        CancelPendingRequest();
        SetState("idle", "", null, null, "");
    }

    public bool MatchesCurrentLyrics()
    {
        if (State != "ready" || string.IsNullOrEmpty(ActiveCacheKey))
            return false;
        string currentKey = BuildCurrentRequestCacheKey(out _, out _);
        return !string.IsNullOrEmpty(currentKey) && string.Equals(ActiveCacheKey, currentKey, StringComparison.Ordinal);
    }

    public string GetTranslatedLine(int index)
    {
        var lines = TranslatedLines;
        if (lines == null || index < 0 || index >= lines.Count) return null;
        return lines[index];
    }

    public async Task TranslateCurrentAsync(bool force = false)
    {
        var c = App.Config;
        var ls = LyricsService.Instance;
        if (c == null || ls.State is not ("synced" or "unsynced")) return;

        var key = BuildCurrentRequestCacheKey(out var sourceLines, out var isSynced);
        if (string.IsNullOrEmpty(key) || sourceLines.Count == 0)
        {
            Reset();
            return;
        }

        if (!force && key == ActiveCacheKey && State is "translating" or "skipped")
            return;
        if (!force && TryApplyFromCache(key))
            return;

        string targetLang = string.IsNullOrWhiteSpace(c.aiTranslateTargetLang) ? "English" : c.aiTranslateTargetLang.Trim();

        var localAssessment = AssessLanguageMatchLocally(sourceLines, targetLang);
        if (localAssessment == LanguageMatchAssessment.SameLanguage)
        {
            CancelPendingRequest();
            PutCacheEntry(key, Array.Empty<string>(), skipped: true);
            if (string.Equals(BuildCurrentRequestCacheKey(out _, out _), key, StringComparison.Ordinal))
                SetState("skipped", "", key, null, "", $"Already in {targetLang}");
            return;
        }

        var primaryKeys = SecretStore.LoadApiKeys(AppConfig.AiKeyPath);
        var failoverKeys = SecretStore.LoadApiKeys(AppConfig.AiFailoverKeyPath);

        var targets = BuildFailoverChain(
            c.aiTranslateProvider, c.aiTranslateEndpoint, c.aiTranslateModel, primaryKeys, _primaryKeyCursor,
            c.aiFailoverEnabled, c.aiFailoverProvider, c.aiFailoverEndpoint, c.aiFailoverModel, failoverKeys, _failoverKeyCursor,
            out var configError);

        if (targets.Count == 0)
        {
            CancelPendingRequest();
            SetState("error", configError, "", null, "", "");
            return;
        }

        int myReq = CancelPendingRequest();
        var cts = new CancellationTokenSource();
        _cts = cts;

        SetState("translating", "", key, null, "", "");

        if (localAssessment == LanguageMatchAssessment.Ambiguous)
        {
            var probeTarget = targets[0];
            try
            {
                bool sameLang = await CheckSameLanguageViaAiAsync(
                    probeTarget.EndpointUrl, probeTarget.Model, probeTarget.ApiKey, targetLang, sourceLines, cts.Token);
                if (myReq != Volatile.Read(ref _requestId) || cts.IsCancellationRequested) return;
                if (sameLang)
                {
                    PutCacheEntry(key, Array.Empty<string>(), skipped: true);
                    if (string.Equals(BuildCurrentRequestCacheKey(out _, out _), key, StringComparison.Ordinal))
                        SetState("skipped", "", key, null, "", $"Already in {targetLang}");
                    return;
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (myReq != Volatile.Read(ref _requestId) || cts.IsCancellationRequested) return;
                Logger.Log($"TranslationService language check skipped: {ex.Message}");
            }
        }

        Exception lastError = null;
        for (int attempt = 0; attempt < targets.Count; attempt++)
        {
            var t = targets[attempt];
            try
            {
                var translated = await RequestBatchTranslationAsync(
                    t.EndpointUrl, t.Model, t.ApiKey, targetLang, sourceLines, cts.Token);
                if (myReq != Volatile.Read(ref _requestId) || cts.IsCancellationRequested) return;

                if (t.IsFailover)
                    _failoverKeyCursor = t.KeySlotIndex;
                else
                    _primaryKeyCursor = t.KeySlotIndex;

                string routeLabel = t.IsFailover
                    ? $"Failover: {t.ProviderId} #{t.KeySlotIndex + 1}"
                    : $"{t.ProviderId} #{t.KeySlotIndex + 1}";

                PutCacheEntry(key, translated);

                // Even if the user switched tracks before the HTTP response completed, keep the
                // completed translation in disk cache above, but never publish it onto another track.
                if (!string.Equals(BuildCurrentRequestCacheKey(out _, out _), key, StringComparison.Ordinal))
                    return;

                SetState("ready", "", key, translated, string.Join("\n", translated), routeLabel);
                return;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (myReq != Volatile.Read(ref _requestId) || cts.IsCancellationRequested) return;
                lastError = ex;
                Logger.Log($"TranslationService attempt {attempt + 1}/{targets.Count} ({t.ProviderId} #{t.KeySlotIndex + 1}) failed: {ex.Message}");

                // Rotate away from failing key for future requests
                if (t.IsFailover && failoverKeys.Count > 1)
                    _failoverKeyCursor = (t.KeySlotIndex + 1) % failoverKeys.Count;
                else if (!t.IsFailover && primaryKeys.Count > 1)
                    _primaryKeyCursor = (t.KeySlotIndex + 1) % primaryKeys.Count;
            }
        }

        if (myReq != Volatile.Read(ref _requestId)) return;
        if (!string.Equals(BuildCurrentRequestCacheKey(out _, out _), key, StringComparison.Ordinal)) return;
        string summary = targets.Count > 1 && lastError != null
            ? $"All {targets.Count} keys/providers failed: {lastError.Message}"
            : (lastError?.Message ?? "Translation failed.");
        SetState("error", summary, "", null, "", "");
    }

    public static List<TranslationTarget> BuildFailoverChain(
        string primaryProvider, string primaryEndpoint, string primaryModel, IReadOnlyList<string> primaryKeys, int primaryCursor,
        bool failoverEnabled, string failoverProvider, string failoverEndpoint, string failoverModel, IReadOnlyList<string> failoverKeys, int failoverCursor,
        out string error)
    {
        error = "";
        var targets = new List<TranslationTarget>();

        void AppendSlot(string provId, string ep, string mdl, IReadOnlyList<string> keys, int cursor, bool isFailover, ref string slotErr)
        {
            var preset = FindPreset(provId);
            bool keyReq = preset?.RequiresKey ?? false;
            if (!TryNormalizeChatCompletionsUrl(ep, out var url, out var urlErr))
            {
                if (string.IsNullOrEmpty(slotErr)) slotErr = urlErr;
                return;
            }
            if (string.IsNullOrWhiteSpace(mdl))
            {
                if (string.IsNullOrEmpty(slotErr)) slotErr = "Select an AI model in Settings -> Translation.";
                return;
            }

            if (keys != null && keys.Count > 0)
            {
                int start = ((cursor % keys.Count) + keys.Count) % keys.Count;
                for (int i = 0; i < keys.Count; i++)
                {
                    int slotIdx = (start + i) % keys.Count;
                    targets.Add(new TranslationTarget(provId ?? "custom", url, mdl.Trim(), keys[slotIdx], slotIdx, isFailover));
                }
            }
            else if (!keyReq)
            {
                targets.Add(new TranslationTarget(provId ?? "custom", url, mdl.Trim(), "", 0, isFailover));
            }
            else if (string.IsNullOrEmpty(slotErr))
            {
                slotErr = "Add your API key in Settings -> Translation.";
            }
        }

        AppendSlot(primaryProvider, primaryEndpoint, primaryModel, primaryKeys, primaryCursor, false, ref error);
        if (failoverEnabled)
        {
            string ignored = "";
            AppendSlot(failoverProvider, failoverEndpoint, failoverModel, failoverKeys, failoverCursor, true, ref ignored);
        }

        if (targets.Count == 0 && string.IsNullOrEmpty(error))
            error = "Configure an AI provider and key in Settings -> Translation.";

        return targets;
    }

    public static AiProviderPreset FindPreset(string id) =>
        Presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public static bool TryNormalizeChatCompletionsUrl(string endpoint, out string url, out string error)
    {
        url = "";
        error = "";
        var trimmed = (endpoint ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "Set an API base URL in Settings -> Translation.";
            return false;
        }
        // Auto-upgrade legacy Gemini OpenAI URL that missed /v1beta
        if (string.Equals(trimmed, "https://generativelanguage.googleapis.com/openai", StringComparison.OrdinalIgnoreCase))
            trimmed = "https://generativelanguage.googleapis.com/v1beta/openai";

        if (!trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed += "/chat/completions";

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Invalid API base URL (must start with http:// or https://).";
            return false;
        }

        url = uri.ToString();
        return true;
    }

    public static string ComputeLinesHash(IReadOnlyList<string> lines)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i] ?? "";
                for (int j = 0; j < line.Length; j++)
                {
                    hash ^= line[j];
                    hash *= 1099511628211UL;
                }
                hash ^= '\n';
                hash *= 1099511628211UL;
            }
            return hash.ToString("x16");
        }
    }

    private string BuildCurrentRequestCacheKey(out List<string> sourceLines, out bool isSynced)
    {
        sourceLines = new List<string>();
        isSynced = false;
        var ls = LyricsService.Instance;
        var c = App.Config;
        if (ls == null || c == null) return "";

        if (ls.State == "synced" && ls.SyncedLyrics is { Count: > 0 })
        {
            isSynced = true;
            foreach (var l in ls.SyncedLyrics)
                sourceLines.Add(l.Text ?? "");
        }
        else if (ls.State == "unsynced" && !string.IsNullOrWhiteSpace(ls.PlainLyrics))
        {
            foreach (var raw in ls.PlainLyrics.Replace("\r\n", "\n").Split('\n'))
                sourceLines.Add(raw);
        }
        else
        {
            return "";
        }

        string targetLang = (c.aiTranslateTargetLang ?? "English").Trim().ToLowerInvariant();
        string baseTrackKey = !string.IsNullOrWhiteSpace(ls.CurrentKey) ? ls.CurrentKey : "track";
        string hash = ComputeLinesHash(sourceLines);
        return $"v2|{baseTrackKey}|{targetLang}|{hash}";
    }

    private bool TryApplyFromCache(string key)
    {
        CacheEntry entry = null;
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(key, out entry))
                entry.a = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        if (entry == null) return false;
        if (entry.s)
        {
            CancelPendingRequest();
            string targetLang = string.IsNullOrWhiteSpace(App.Config?.aiTranslateTargetLang)
                ? "English"
                : App.Config.aiTranslateTargetLang.Trim();
            SetState("skipped", "", key, null, "", $"Already in {targetLang}");
            return true;
        }
        if (entry.l == null || entry.l.Count == 0) return false;

        // Cancel any in-flight translation from an earlier track so it can never overwrite this cache hit
        CancelPendingRequest();
        var copy = new List<string>(entry.l);
        SetState("ready", "", key, copy, string.Join("\n", copy));
        return true;
    }

    private const int MaxLinesPerBatch = 45;

    private static readonly Regex MetaRefusalRe = new(
        @"(the provided (lyric|text|line)|as a[n]? \w+.*(translat|transliterat|ai|model)|please provide|i can(?:not|'t) (translat|transliterat|assist)|i can only (convert|translat)|is in english, not)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VocalTokenRe = new(
        @"^(o+h+|a+h+|u+h+|e+h+|m+h*m+|h+m+|y+e+a+h*|y+a+h*|l+a+|n+a+|d+a+|b+a+|h+e+y+|y+o+|a+y+|w+h?o+a+h?|skrrt|brr+|dj)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public enum LanguageMatchAssessment
    {
        SameLanguage,
        DifferentLanguage,
        Ambiguous,
    }

    public static LanguageMatchAssessment AssessLanguageMatchLocally(IReadOnlyList<string> sourceLines, string targetLang)
    {
        if (sourceLines == null || sourceLines.Count == 0)
            return LanguageMatchAssessment.SameLanguage;

        int totalLetters = 0;
        int latinLetters = 0;
        int arabicScriptLetters = 0;
        int persianSpecificLetters = 0;
        int cyrillicLetters = 0;
        int kanaLetters = 0;
        int hangulLetters = 0;
        int cjkHanLetters = 0;
        int greekLetters = 0;
        int hebrewLetters = 0;
        int thaiLetters = 0;
        int meaningfulLines = 0;

        foreach (var raw in sourceLines)
        {
            var line = (raw ?? "").Trim();
            if (string.IsNullOrEmpty(line) || IsVocalizationOnly(line))
                continue;

            meaningfulLines++;
            foreach (char ch in line)
            {
                if (!char.IsLetter(ch)) continue;
                totalLetters++;

                if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '\u00C0' && ch <= '\u024F'))
                    latinLetters++;
                else if ((ch >= '\u0600' && ch <= '\u06FF') || (ch >= '\u0750' && ch <= '\u077F') ||
                         (ch >= '\uFB50' && ch <= '\uFDFF') || (ch >= '\uFE70' && ch <= '\uFEFF'))
                {
                    arabicScriptLetters++;
                    if (ch is 'پ' or 'چ' or 'ژ' or 'گ' or 'ک' or 'ی')
                        persianSpecificLetters++;
                }
                else if (ch >= '\u0400' && ch <= '\u04FF')
                    cyrillicLetters++;
                else if (ch >= '\u3040' && ch <= '\u30FF')
                    kanaLetters++;
                else if ((ch >= '\uAC00' && ch <= '\uD7AF') || (ch >= '\u1100' && ch <= '\u11FF') || (ch >= '\u3130' && ch <= '\u318F'))
                    hangulLetters++;
                else if (ch >= '\u4E00' && ch <= '\u9FFF')
                    cjkHanLetters++;
                else if (ch >= '\u0370' && ch <= '\u03FF')
                    greekLetters++;
                else if (ch >= '\u0590' && ch <= '\u05FF')
                    hebrewLetters++;
                else if (ch >= '\u0E00' && ch <= '\u0E7F')
                    thaiLetters++;
            }
        }

        if (meaningfulLines == 0 || totalLetters == 0)
            return LanguageMatchAssessment.SameLanguage;

        double latinRatio = (double)latinLetters / totalLetters;
        var l = (targetLang ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(l))
            return LanguageMatchAssessment.Ambiguous;

        if (!IsNonLatinTargetLanguage(targetLang))
            return latinRatio < 0.15 ? LanguageMatchAssessment.DifferentLanguage : LanguageMatchAssessment.Ambiguous;

        if (latinRatio >= 0.20)
            return LanguageMatchAssessment.DifferentLanguage;

        if (l is "persian" or "farsi" || l.Contains("فارسی"))
        {
            double arRatio = (double)arabicScriptLetters / totalLetters;
            if (arRatio < 0.15) return LanguageMatchAssessment.DifferentLanguage;
            if (arRatio >= 0.80 && (persianSpecificLetters >= 2 || (totalLetters <= 40 && persianSpecificLetters >= 1)))
                return LanguageMatchAssessment.SameLanguage;
            return LanguageMatchAssessment.Ambiguous;
        }

        if (l is "arabic" || l.Contains("عرب"))
        {
            double arRatio = (double)arabicScriptLetters / totalLetters;
            if (arRatio < 0.15) return LanguageMatchAssessment.DifferentLanguage;
            if (persianSpecificLetters >= 2) return LanguageMatchAssessment.DifferentLanguage;
            return LanguageMatchAssessment.Ambiguous;
        }

        if (l == "japanese")
        {
            double jpRatio = (double)(kanaLetters + cjkHanLetters) / totalLetters;
            if ((double)kanaLetters / totalLetters >= 0.15 && jpRatio >= 0.80) return LanguageMatchAssessment.SameLanguage;
            if (jpRatio < 0.15) return LanguageMatchAssessment.DifferentLanguage;
            return LanguageMatchAssessment.Ambiguous;
        }

        if (l == "korean")
        {
            double krRatio = (double)hangulLetters / totalLetters;
            if (krRatio >= 0.80) return LanguageMatchAssessment.SameLanguage;
            if (krRatio < 0.10) return LanguageMatchAssessment.DifferentLanguage;
            return LanguageMatchAssessment.Ambiguous;
        }

        if (l is "chinese" or "mandarin" or "cantonese")
        {
            double zhRatio = (double)cjkHanLetters / totalLetters;
            if (zhRatio >= 0.80 && kanaLetters == 0) return LanguageMatchAssessment.SameLanguage;
            if (zhRatio < 0.15) return LanguageMatchAssessment.DifferentLanguage;
            return LanguageMatchAssessment.Ambiguous;
        }

        if (l == "greek")
        {
            double r = (double)greekLetters / totalLetters;
            return r >= 0.80 ? LanguageMatchAssessment.SameLanguage : r < 0.15 ? LanguageMatchAssessment.DifferentLanguage : LanguageMatchAssessment.Ambiguous;
        }

        if (l == "hebrew")
        {
            double r = (double)hebrewLetters / totalLetters;
            return r >= 0.80 ? LanguageMatchAssessment.SameLanguage : r < 0.15 ? LanguageMatchAssessment.DifferentLanguage : LanguageMatchAssessment.Ambiguous;
        }

        if (l == "thai")
        {
            double r = (double)thaiLetters / totalLetters;
            return r >= 0.80 ? LanguageMatchAssessment.SameLanguage : r < 0.15 ? LanguageMatchAssessment.DifferentLanguage : LanguageMatchAssessment.Ambiguous;
        }

        if (l is "russian" or "ukrainian" or "belarusian" or "bulgarian")
        {
            if ((double)cyrillicLetters / totalLetters < 0.15) return LanguageMatchAssessment.DifferentLanguage;
            return LanguageMatchAssessment.Ambiguous;
        }

        return LanguageMatchAssessment.Ambiguous;
    }

    public static string BuildLanguageDetectionSample(IReadOnlyList<string> sourceLines)
    {
        if (sourceLines == null || sourceLines.Count == 0) return "";
        var candidates = new List<string>();
        foreach (var raw in sourceLines)
        {
            var t = (raw ?? "").Trim();
            if (!string.IsNullOrEmpty(t) && !IsVocalizationOnly(t))
                candidates.Add(t);
        }
        if (candidates.Count == 0) return "";

        const int maxSampleLines = 6;
        const int maxChars = 420;
        var selected = new List<string>(maxSampleLines);
        if (candidates.Count <= maxSampleLines)
        {
            selected.AddRange(candidates);
        }
        else
        {
            for (int i = 0; i < maxSampleLines; i++)
            {
                int idx = (int)Math.Round(i * (candidates.Count - 1.0) / (maxSampleLines - 1.0));
                selected.Add(candidates[idx]);
            }
        }

        var sb = new StringBuilder();
        foreach (var line in selected)
        {
            string clipped = line.Length > 100 ? line[..100] : line;
            if (sb.Length > 0) sb.Append('\n');
            if (sb.Length + clipped.Length > maxChars) break;
            sb.Append(clipped);
        }
        return sb.ToString();
    }

    public static bool? ParseSameLanguageResponse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string cleaned = raw.Trim();

        int objStart = cleaned.IndexOf('{');
        int objEnd = cleaned.LastIndexOf('}');
        if (objStart >= 0 && objEnd > objStart)
        {
            string objJson = cleaned[objStart..(objEnd + 1)];
            try
            {
                using var doc = JsonDocument.Parse(objJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("same_language", out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.True) return true;
                    if (prop.ValueKind == JsonValueKind.False) return false;
                    if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out bool parsed))
                        return parsed;
                }
            }
            catch { }
        }

        var m = Regex.Match(cleaned, @"""same_language""\s*:\s*(true|false)", RegexOptions.IgnoreCase);
        if (m.Success)
            return string.Equals(m.Groups[1].Value, "true", StringComparison.OrdinalIgnoreCase);

        return null;
    }

    private static async Task<bool> CheckSameLanguageViaAiAsync(
        string url, string model, string apiKey, string targetLang, IReadOnlyList<string> sourceLines, CancellationToken ct)
    {
        string sample = BuildLanguageDetectionSample(sourceLines);
        if (string.IsNullOrWhiteSpace(sample))
            return true;

        string systemPrompt =
            $"You are a language detector. Determine if the provided song lyrics are predominantly (80%+) already written in {targetLang} " +
            "(ignoring vocalizations like ooh, yeah, la-la). If a significant portion is in another language or Romanized from another language, return false. " +
            "Respond ONLY with valid JSON: {\"same_language\": true} or {\"same_language\": false}.";

        int maxTokens = IsOpenAiReasoningModel(model) ? 256 : 64;
        string raw = await SendChatCompletionAsync(url, model, apiKey, systemPrompt, sample, maxTokens, ct);
        return ParseSameLanguageResponse(raw) ?? false;
    }

    public static bool IsNonLatinTargetLanguage(string targetLang)
    {
        var l = (targetLang ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(l)) return false;
        return l is "persian" or "farsi" or "arabic" or "russian" or "ukrainian" or "belarusian" or "bulgarian"
            or "japanese" or "korean" or "chinese" or "mandarin" or "cantonese" or "hindi" or "urdu"
            or "hebrew" or "thai" or "greek" or "georgian" or "armenian" or "bengali" or "tamil" or "telugu"
            || l.Contains("فارسی") || l.Contains("عرب");
    }

    public static bool IsVocalizationOnly(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return true;
        var tokens = Regex.Matches(s, @"[A-Za-z0-9\p{L}']+");
        if (tokens.Count == 0) return true;
        foreach (Match m in tokens)
        {
            if (!VocalTokenRe.IsMatch(m.Value)) return false;
        }
        return true;
    }

    public static bool IsMetaRefusal(string orig, string translated)
    {
        if (string.IsNullOrWhiteSpace(translated)) return false;
        if (MetaRefusalRe.IsMatch(translated)) return true;
        int origLen = (orig ?? "").Length;
        return origLen > 0 && translated.Length > Math.Max(140, origLen * 3 + 50);
    }

    public static List<int> FindFlaggedTranslationIndices(
        IReadOnlyList<string> originals, IReadOnlyList<string> translations, string targetLang)
    {
        bool expectNonLatin = IsNonLatinTargetLanguage(targetLang);
        var flagged = new List<int>();
        for (int i = 0; i < originals.Count && i < translations.Count; i++)
        {
            string orig = (originals[i] ?? "").Trim();
            string tr = (translations[i] ?? "").Trim();
            if (string.IsNullOrEmpty(orig)) continue;

            if (IsMetaRefusal(orig, tr))
            {
                flagged.Add(i);
                continue;
            }

            if (expectNonLatin && !IsVocalizationOnly(orig))
            {
                bool hasNonAsciiLetter = tr.Any(ch => ch > 0x7F && char.IsLetter(ch));
                bool origHasMultiWordLatin = orig.Any(ch => (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z'));
                if (!hasNonAsciiLetter && origHasMultiWordLatin)
                    flagged.Add(i);
            }
        }
        return flagged;
    }

    private static async Task<List<string>> RequestBatchTranslationAsync(
        string url, string model, string apiKey, string targetLang, List<string> sourceLines, CancellationToken ct)
    {
        var nonEmptyIndices = new List<int>();
        var nonEmptyTexts = new List<string>();
        for (int i = 0; i < sourceLines.Count; i++)
        {
            var t = (sourceLines[i] ?? "").Trim();
            if (!string.IsNullOrEmpty(t))
            {
                nonEmptyIndices.Add(i);
                nonEmptyTexts.Add(t);
            }
        }

        if (nonEmptyTexts.Count == 0)
            return new List<string>(sourceLines);

        string systemPrompt =
            $"You are a multilingual song lyrics translator. Lyrics often mix multiple languages (for example Hindi, Spanish, Korean, or Arabic alongside English) or Romanized script. " +
            $"Translate EVERY single line naturally into {targetLang}, regardless of what language that line is in — NEVER leave English or secondary-language lines untranslated unless {targetLang} is English. " +
            $"Only keep a line unchanged if it is ALREADY written in {targetLang} or contains only vocalizations (ooh, ah, yeah, la-la) or punctuation. " +
            $"NEVER transliterate into another script, NEVER explain, NEVER refuse, and NEVER output notes about languages. " +
            "Respond ONLY with a valid JSON object {\"translations\": [\"...\"]} with the exact same number of strings in matching order.";

        var mapped = new List<string>(nonEmptyTexts.Count);
        for (int offset = 0; offset < nonEmptyTexts.Count; offset += MaxLinesPerBatch)
        {
            var chunk = nonEmptyTexts.GetRange(offset, Math.Min(MaxLinesPerBatch, nonEmptyTexts.Count - offset));
            var translatedChunk = await TranslateChunkWithAlignmentAsync(
                url, model, apiKey, targetLang, systemPrompt, chunk, ct);
            mapped.AddRange(translatedChunk);
        }

        // Targeted repair pass for any lines skipped in a foreign language or replaced by model commentary
        var flagged = FindFlaggedTranslationIndices(nonEmptyTexts, mapped, targetLang);
        if (flagged.Count > 0 && flagged.Count <= 25)
        {
            try
            {
                var repairInputs = flagged.Select(idx => nonEmptyTexts[idx]).ToList();
                string repairPrompt =
                    $"Translate each phrase below accurately and naturally into {targetLang}. " +
                    "Do NOT refuse, explain, or transliterate. Respond ONLY with JSON: {\"translations\": [\"...\"]} matching the exact input count.";
                string repairPayload = JsonSerializer.Serialize(new { target = targetLang, lines = repairInputs });
                string repairRaw = await SendChatCompletionAsync(url, model, apiKey, repairPrompt, repairPayload, maxTokens: 2048, ct);
                var repaired = ParseBatchResponseCore(repairRaw, repairInputs, out bool repairExact, out bool repairIndexed);
                if (repairExact || repairIndexed)
                {
                    for (int r = 0; r < flagged.Count; r++)
                    {
                        int targetIdx = flagged[r];
                        if (!IsMetaRefusal(nonEmptyTexts[targetIdx], repaired[r]))
                            mapped[targetIdx] = repaired[r];
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Logger.Log($"TranslationService repair pass skipped: {ex.Message}");
            }
        }

        // Final guard: never persist or display an LLM meta-refusal in lyrics UI
        for (int k = 0; k < mapped.Count; k++)
        {
            if (IsMetaRefusal(nonEmptyTexts[k], mapped[k]))
                mapped[k] = nonEmptyTexts[k];
        }

        var full = new List<string>(sourceLines.Count);
        for (int i = 0; i < sourceLines.Count; i++)
            full.Add("");
        for (int k = 0; k < nonEmptyIndices.Count; k++)
            full[nonEmptyIndices[k]] = mapped[k];

        return full;
    }

    public static async Task<(bool Ok, string Message)> TestConnectionAsync(
        string endpoint, string model, string apiKeyOrMultiKeys, string targetLang, CancellationToken ct = default)
    {
        if (!TryNormalizeChatCompletionsUrl(endpoint, out var url, out var urlErr))
            return (false, urlErr);
        if (string.IsNullOrWhiteSpace(model))
            return (false, "Enter a model name first.");

        var keys = SecretStore.ParseKeys(apiKeyOrMultiKeys);
        if (keys.Count == 0) keys.Add("");

        string lang = string.IsNullOrWhiteSpace(targetLang) ? "English" : targetLang.Trim();
        Exception lastEx = null;
        for (int i = 0; i < keys.Count; i++)
        {
            try
            {
                string raw = await SendChatCompletionAsync(
                    url,
                    model.Trim(),
                    keys[i],
                    $"Translate the input phrase to {lang}. Return ONLY JSON: {{\"translations\":[\"...\"]}}.",
                    JsonSerializer.Serialize(new { lines = new[] { "Hello world" } }),
                    maxTokens: 1024,
                    ct);
                var parsed = ParseBatchResponse(raw, new[] { "Hello world" });
                string suffix = keys.Count > 1 ? $" via key #{i + 1}/{keys.Count}" : "";
                return (true, $"Connected{suffix} ({parsed[0]})");
            }
            catch (Exception ex)
            {
                lastEx = ex;
            }
        }
        return (false, lastEx?.Message ?? "Connection test failed.");
    }

    public static bool IsOpenAiReasoningModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var m = model.Trim().ToLowerInvariant();
        if (m.Contains('/')) m = m[(m.LastIndexOf('/') + 1)..];
        return m.StartsWith("gpt-5") || m.StartsWith("o1") || m.StartsWith("o3") || m.StartsWith("o4");
    }

    public static string BuildChatCompletionPayload(string model, string systemPrompt, string userPrompt, int maxTokens)
    {
        var messages = new[]
        {
            new { role = "system", content = systemPrompt },
            new { role = "user", content = userPrompt },
        };

        if (IsOpenAiReasoningModel(model))
        {
            return JsonSerializer.Serialize(new
            {
                model,
                max_completion_tokens = maxTokens,
                messages,
            });
        }

        return JsonSerializer.Serialize(new
        {
            model,
            temperature = 0.2,
            max_tokens = maxTokens,
            messages,
        });
    }

    private static async Task<string> SendChatCompletionAsync(
        string url, string model, string apiKey, string systemPrompt, string userPrompt, int maxTokens, CancellationToken ct)
    {
        string payload = BuildChatCompletionPayload(model, systemPrompt, userPrompt, maxTokens);

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        using var resp = await Http.SendAsync(req, ct);
        string json = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            string detail = ExtractApiError(json);
            throw resp.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new InvalidOperationException("Invalid API key or unauthorized."),
                HttpStatusCode.TooManyRequests => new InvalidOperationException("AI provider rate-limited (429)."),
                HttpStatusCode.NotFound => new InvalidOperationException($"Endpoint or model not found (404). {detail}".Trim()),
                _ => new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {(string.IsNullOrEmpty(detail) ? resp.ReasonPhrase : detail)}"),
            };
        }

        return ExtractChatCompletionContent(json);
    }

    public static string ExtractChatCompletionContent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("Empty response from AI provider.");
        }

        var first = choices[0];
        if (first.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Unexpected response schema from AI provider.");

        string finishReason = first.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String
            ? (fr.GetString() ?? "")
            : "";

        if (!first.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Unexpected response schema from AI provider.");

        if (!msg.TryGetProperty("content", out var contentEl))
        {
            if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("AI response hit token limit (finish_reason: length) with empty content.");
            throw new InvalidOperationException("Unexpected response schema from AI provider.");
        }

        string content;
        if (contentEl.ValueKind == JsonValueKind.String)
        {
            content = contentEl.GetString() ?? "";
        }
        else if (contentEl.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in contentEl.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    sb.Append(part.GetString());
                }
                else if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var txtEl))
                {
                    if (txtEl.ValueKind == JsonValueKind.String)
                        sb.Append(txtEl.GetString());
                    else if (txtEl.ValueKind == JsonValueKind.Object &&
                             txtEl.TryGetProperty("value", out var valEl) &&
                             valEl.ValueKind == JsonValueKind.String)
                        sb.Append(valEl.GetString());
                }
            }
            content = sb.ToString();
        }
        else if (contentEl.ValueKind == JsonValueKind.Null || contentEl.ValueKind == JsonValueKind.Undefined)
        {
            content = "";
        }
        else
        {
            throw new InvalidOperationException("Unexpected response schema from AI provider.");
        }

        if (string.IsNullOrWhiteSpace(content) && string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("AI response hit token limit (finish_reason: length) with empty content.");

        return content;
    }

    private static string ExtractApiError(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                    return msg.GetString() ?? "";
                if (err.ValueKind == JsonValueKind.String)
                    return err.GetString() ?? "";
            }
        }
        catch { }
        return "";
    }

    private static async Task<List<string>> TranslateChunkWithAlignmentAsync(
        string url, string model, string apiKey, string targetLang, string systemPrompt, List<string> chunk, CancellationToken ct)
    {
        string chunkPayload = JsonSerializer.Serialize(new { target = targetLang, lines = chunk });
        string raw = await SendChatCompletionAsync(url, model, apiKey, systemPrompt, chunkPayload, maxTokens: 4096, ct);
        var parsed = ParseBatchResponseCore(raw, chunk, out bool exactCountMatch, out bool usedIndexed);
        if (exactCountMatch || usedIndexed || chunk.Count <= 1)
            return parsed;

        Logger.Log($"TranslationService chunk count mismatch (expected {chunk.Count}); running indexed alignment repair.");
        try
        {
            var indexedItems = chunk.Select((text, i) => new { i, text }).ToList();
            string indexedPrompt =
                $"Translate EVERY numbered item below naturally into {targetLang}. " +
                $"Preserve exact indices 0..{chunk.Count - 1} and never merge or split items. " +
                "Respond ONLY with valid JSON: {\"translations\":[{\"i\":0,\"text\":\"...\"}]}.";
            string indexedPayload = JsonSerializer.Serialize(new { target = targetLang, items = indexedItems });
            string repairRaw = await SendChatCompletionAsync(url, model, apiKey, indexedPrompt, indexedPayload, maxTokens: 4096, ct);
            var repaired = ParseBatchResponseCore(repairRaw, chunk, out bool repairExact, out bool repairIndexed);
            if (repairExact || repairIndexed)
                return repaired;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Logger.Log($"TranslationService indexed alignment repair failed: {ex.Message}");
        }

        // Never shift subsequent lines in a multi-line chunk onto wrong LRC timestamps
        return new List<string>(chunk);
    }

    public static List<string> ParseBatchResponse(string rawContent, IReadOnlyList<string> originals)
        => ParseBatchResponseCore(rawContent, originals, out _, out _);

    public static List<string> ParseBatchResponse(string rawContent, IReadOnlyList<string> originals, out bool exactCountMatch)
        => ParseBatchResponseCore(rawContent, originals, out exactCountMatch, out _);

    private static List<string> ParseBatchResponseCore(
        string rawContent, IReadOnlyList<string> originals, out bool exactCountMatch, out bool usedIndexedAlignment)
    {
        int expected = originals.Count;
        usedIndexedAlignment = false;
        if (expected == 0)
        {
            exactCountMatch = true;
            return new List<string>();
        }

        var candidates = new List<string>();
        foreach (var block in ExtractFencedBlocks(rawContent))
            candidates.Add(block);

        var cleaned = StripCodeFence(rawContent).Trim();
        if (!string.IsNullOrEmpty(cleaned))
            candidates.Add(cleaned);

        var rawTrimmed = (rawContent ?? "").Trim();
        if (!string.IsNullOrEmpty(rawTrimmed) && !string.Equals(rawTrimmed, cleaned, StringComparison.Ordinal))
            candidates.Add(rawTrimmed);

        List<string> bestFallback = null;

        foreach (var text in candidates)
        {
            // 1a. Always check JSON objects first (even if '[' precedes '{' in prose/tags)
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '{') continue;
                if (!TryExtractBalancedJson(text, i, '{', '}', out var objJson)) continue;

                var indexed = TryExtractIndexedTranslationsFromObject(objJson, expected);
                if (indexed != null)
                {
                    usedIndexedAlignment = true;
                    return MaterializeIndexedResult(indexed, originals, out exactCountMatch);
                }

                var extracted = TryExtractJsonTranslations(objJson);
                if (extracted != null)
                {
                    if (TryAlignListToExpected(extracted, originals, out var exactAligned))
                    {
                        exactCountMatch = true;
                        return exactAligned;
                    }
                    if (bestFallback == null && extracted.Count > 0)
                        bestFallback = extracted;
                }
            }

            // 1b. Check JSON arrays (including arrays of indexed objects)
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '[') continue;
                if (!TryExtractBalancedJson(text, i, '[', ']', out var arrJson)) continue;

                var indexed = TryExtractIndexedTranslationsFromArray(arrJson, expected);
                if (indexed != null)
                {
                    usedIndexedAlignment = true;
                    return MaterializeIndexedResult(indexed, originals, out exactCountMatch);
                }

                var extracted = TryExtractJsonArray(arrJson);
                if (extracted != null)
                {
                    if (TryAlignListToExpected(extracted, originals, out var exactAligned))
                    {
                        exactCountMatch = true;
                        return exactAligned;
                    }
                    if (bestFallback == null && extracted.Count > 0)
                        bestFallback = extracted;
                }
            }
        }

        // 2. Fallback: newline-split if the model ignored JSON wrapper
        if (bestFallback == null && !string.IsNullOrWhiteSpace(cleaned))
        {
            var rawLines = cleaned.Replace("\r\n", "\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => Regex.Replace(l.Trim(), @"^\d+[\.\)\:]\s*", ""))
                .ToList();
            if (rawLines.Count == expected)
            {
                exactCountMatch = true;
                return NormalizeResultList(rawLines, originals);
            }
        }

        if (bestFallback == null || bestFallback.Count == 0)
            throw new InvalidOperationException("AI returned unreadable translation format.");

        if (expected == 1 && bestFallback.Count > 1)
        {
            string joined = string.Join(" ", bestFallback.Select(s => (s ?? "").Trim()).Where(s => !string.IsNullOrEmpty(s)));
            exactCountMatch = false;
            return new List<string> { string.IsNullOrEmpty(joined) ? (originals[0] ?? "") : joined };
        }

        exactCountMatch = bestFallback.Count == expected;
        return NormalizeResultList(bestFallback, originals);
    }

    private static bool TryAlignListToExpected(List<string> parsed, IReadOnlyList<string> originals, out List<string> aligned)
    {
        int expected = originals.Count;
        if (parsed.Count == expected)
        {
            aligned = NormalizeResultList(parsed, originals);
            return true;
        }

        if (parsed.Count < expected && parsed.Any(s => !string.IsNullOrEmpty(s) && s.Contains('\n')))
        {
            var expanded = new List<string>(expected);
            foreach (var item in parsed)
            {
                var parts = (item ?? "").Replace("\r\n", "\n")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    expanded.Add("");
                else
                    expanded.AddRange(parts);
            }
            if (expanded.Count == expected)
            {
                aligned = NormalizeResultList(expanded, originals);
                return true;
            }
        }

        aligned = null;
        return false;
    }

    private static List<string> NormalizeResultList(IReadOnlyList<string> parsed, IReadOnlyList<string> originals)
    {
        int expected = originals.Count;
        var result = new List<string>(expected);
        for (int i = 0; i < expected; i++)
        {
            string val = i < parsed.Count ? (parsed[i] ?? "").Trim() : "";
            result.Add(string.IsNullOrEmpty(val) ? (originals[i] ?? "") : val);
        }
        return result;
    }

    private static List<string> MaterializeIndexedResult(
        Dictionary<int, string> indexed, IReadOnlyList<string> originals, out bool exactCountMatch)
    {
        int expected = originals.Count;
        var result = new List<string>(expected);
        int matched = 0;
        for (int i = 0; i < expected; i++)
        {
            if (indexed.TryGetValue(i, out var val))
            {
                matched++;
                var trimmed = (val ?? "").Trim();
                result.Add(string.IsNullOrEmpty(trimmed) ? (originals[i] ?? "") : trimmed);
            }
            else
            {
                result.Add(originals[i] ?? "");
            }
        }
        exactCountMatch = matched == expected;
        return result;
    }

    private static List<string> ExtractFencedBlocks(string s)
    {
        var blocks = new List<string>();
        if (string.IsNullOrWhiteSpace(s)) return blocks;
        int pos = 0;
        while (pos < s.Length)
        {
            int start = s.IndexOf("```", pos, StringComparison.Ordinal);
            if (start < 0) break;
            int bodyStart = start + 3;
            int nl = s.IndexOf('\n', bodyStart);
            int end = s.IndexOf("```", bodyStart, StringComparison.Ordinal);
            if (end < 0) break;

            string inner;
            if (nl >= 0 && nl < end)
                inner = s.Substring(nl + 1, end - nl - 1).Trim();
            else
                inner = s.Substring(bodyStart, end - bodyStart).Trim();

            if (!string.IsNullOrEmpty(inner))
                blocks.Add(inner);

            pos = end + 3;
        }
        return blocks;
    }

    private static bool TryExtractBalancedJson(string text, int startIdx, char openChar, char closeChar, out string slice)
    {
        slice = null;
        if (startIdx < 0 || startIdx >= text.Length || text[startIdx] != openChar)
            return false;

        int depth = 0;
        bool inString = false;
        bool escape = false;
        for (int i = startIdx; i < text.Length; i++)
        {
            char ch = text[i];
            if (inString)
            {
                if (escape)
                    escape = false;
                else if (ch == '\\')
                    escape = true;
                else if (ch == '"')
                    inString = false;
            }
            else
            {
                if (ch == '"')
                {
                    inString = true;
                }
                else if (ch == openChar)
                {
                    depth++;
                }
                else if (ch == closeChar)
                {
                    depth--;
                    if (depth == 0)
                    {
                        slice = text.Substring(startIdx, i - startIdx + 1);
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static string StripCodeFence(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var trimmed = s.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return trimmed;
        int firstNl = trimmed.IndexOf('\n');
        if (firstNl < 0) return trimmed;
        trimmed = trimmed.Substring(firstNl + 1);
        int endFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (endFence >= 0) trimmed = trimmed.Substring(0, endFence);
        return trimmed;
    }

    private static Dictionary<int, string> TryExtractIndexedTranslationsFromObject(string json, int expected)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;

            if (doc.RootElement.TryGetProperty("translations", out var arr) && arr.ValueKind == JsonValueKind.Array)
                return ExtractIndexedMapFromArrayElement(arr, expected);
            if (doc.RootElement.TryGetProperty("lines", out var arr2) && arr2.ValueKind == JsonValueKind.Array)
                return ExtractIndexedMapFromArrayElement(arr2, expected);

            var map = new Dictionary<int, string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!int.TryParse(prop.Name, out int idx) || idx < 0 || idx >= expected)
                    return null;
                if (prop.Value.ValueKind == JsonValueKind.String)
                    map[idx] = prop.Value.GetString() ?? "";
                else
                    return null;
            }
            return map.Count > 0 ? map : null;
        }
        catch { }
        return null;
    }

    private static Dictionary<int, string> TryExtractIndexedTranslationsFromArray(string json, int expected)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            return ExtractIndexedMapFromArrayElement(doc.RootElement, expected);
        }
        catch { }
        return null;
    }

    private static Dictionary<int, string> ExtractIndexedMapFromArrayElement(JsonElement arr, int expected)
    {
        var map = new Dictionary<int, string>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return null;
            int idx = -1;
            if (item.TryGetProperty("i", out var iEl) && iEl.ValueKind == JsonValueKind.Number && iEl.TryGetInt32(out int v1))
                idx = v1;
            else if (item.TryGetProperty("index", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out int v2))
                idx = v2;
            else if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out int v3))
                idx = v3;
            else
                return null;

            if (idx < 0 || idx >= expected) continue;

            string text = null;
            foreach (var key in new[] { "text", "translation", "translated", "t", "line", "value" })
            {
                if (item.TryGetProperty(key, out var valEl))
                {
                    text = valEl.ValueKind == JsonValueKind.String ? (valEl.GetString() ?? "") : valEl.ToString();
                    break;
                }
            }
            if (text == null) return null;
            map[idx] = text;
        }
        return map.Count > 0 ? map : null;
    }

    private static List<string> TryExtractJsonTranslations(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (doc.RootElement.TryGetProperty("translations", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                if (arr.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object)) return null;
                return arr.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "") : e.ToString()).ToList();
            }
            if (doc.RootElement.TryGetProperty("lines", out var arr2) && arr2.ValueKind == JsonValueKind.Array)
            {
                if (arr2.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object)) return null;
                return arr2.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "") : e.ToString()).ToList();
            }
        }
        catch { }
        return null;
    }

    private static List<string> TryExtractJsonArray(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            if (doc.RootElement.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object)) return null;
            return doc.RootElement.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "") : e.ToString())
                .ToList();
        }
        catch { }
        return null;
    }

    private void SetState(string state, string errorMessage, string activeKey, IReadOnlyList<string> lines, string plain, string routeLabel = "")
    {
        void Apply()
        {
            State = state;
            ErrorMessage = errorMessage ?? "";
            ActiveCacheKey = activeKey ?? "";
            ActiveRouteLabel = routeLabel ?? "";
            TranslatedLines = lines;
            TranslatedPlain = plain ?? "";
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveRouteLabel)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TranslatedLines)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TranslatedPlain)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ErrorMessage)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
        }

        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp != null && !disp.HasShutdownStarted && !disp.HasShutdownFinished && !disp.CheckAccess())
            disp.Invoke(Apply);
        else
            Apply();
    }

    // ── Persistent cache ─────────────────────────────────────────────────────
    public void PutCacheEntry(string key, IReadOnlyList<string> lines, long? accessTimeMs = null, bool skipped = false)
    {
        if (string.IsNullOrEmpty(key) || lines == null) return;
        lock (_cacheGate)
        {
            _cache[key] = new CacheEntry
            {
                a = accessTimeMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                l = skipped ? new List<string>() : new List<string>(lines),
                s = skipped,
            };
            _cacheDirty = true;
        }
        RestartCacheSaveTimer();
    }

    private void RestartCacheSaveTimer()
    {
        if (_cacheSaveTimer == null) return;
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

    private void StopCacheSaveTimer()
    {
        if (_cacheSaveTimer == null) return;
        try
        {
            if (_cacheSaveTimer.Dispatcher.CheckAccess())
                _cacheSaveTimer.Stop();
            else
                _cacheSaveTimer.Dispatcher.BeginInvoke(() => _cacheSaveTimer.Stop());
        }
        catch { }
    }

    private Dictionary<string, CacheEntry> CloneCacheSnapshotLocked()
    {
        return _cache.ToDictionary(
            kv => kv.Key,
            kv => new CacheEntry
            {
                a = kv.Value.a,
                l = kv.Value.l != null ? new List<string>(kv.Value.l) : null,
                s = kv.Value.s,
            },
            StringComparer.Ordinal);
    }

    public void LoadPersistentCache() => LoadPersistentCache(AppConfig.TranslationsCachePath);

    public void LoadPersistentCache(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(json);
            if (parsed != null)
            {
                lock (_cacheGate)
                {
                    _cache = new Dictionary<string, CacheEntry>(parsed, StringComparer.Ordinal);
                    _cacheDirty = false;
                    _cacheGeneration++;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"Translation cache load failed: {ex.Message}");
        }
    }

    public void ClearCache() => ClearCache(AppConfig.TranslationsCachePath);

    public void ClearCache(string path)
    {
        lock (_cacheGate)
        {
            _cache.Clear();
            _cacheDirty = false;
            _cacheGeneration++;
        }
        StopCacheSaveTimer();
        lock (_diskWriteGate)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                Logger.Log($"Translation cache clear failed: {ex.Message}");
            }
        }
        Reset();
    }

    public void FlushCache() => FlushCache(AppConfig.TranslationsCachePath);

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

    public Task FlushCacheAsync() => FlushCacheAsync(AppConfig.TranslationsCachePath);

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
                    json = JsonSerializer.Serialize(snapshot);
                    if (Encoding.UTF8.GetByteCount(json) <= MaxPayloadBytes) break;
                    if (snapshot.Count == 0) break;

                    int drop = Math.Max(1, snapshot.Count / 20);
                    foreach (var kv in snapshot.OrderBy(kv => kv.Value.a).Take(drop).ToList())
                    {
                        evictedKeys.Add((kv.Key, kv.Value.a));
                        snapshot.Remove(kv.Key);
                    }
                    if (snapshot.Count == 0)
                    {
                        json = "{}";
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
                                if (_cache.TryGetValue(evKey, out var current) && current.a <= evictedA)
                                    _cache.Remove(evKey);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Translation cache save failed: {ex.Message}");
            }
        }
    }
}
