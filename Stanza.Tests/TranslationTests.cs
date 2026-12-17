// language: C#, file: Stanza.Tests/TranslationTests.cs, runtime: .NET 9, target: Windows 10/11 x64
using System.IO;
using System.Text;
using Stanza.Models;
using Stanza.Services;
using Stanza.UI;
using Xunit;

namespace Stanza.Tests;

public class TranslationTests
{
    [Fact]
    public void SecretStore_DpapiRoundTripEncryptsOnDisk()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"sc-key-test-{Guid.NewGuid():N}.bin");
        try
        {
            const string secret = "sk-test-byok-1234567890-abcdef";
            SecretStore.SaveApiKey(secret, tempPath);

            Assert.True(SecretStore.HasApiKey(tempPath));
            var cipherBytes = File.ReadAllBytes(tempPath);
            Assert.NotEmpty(cipherBytes);
            Assert.DoesNotContain(secret, Encoding.UTF8.GetString(cipherBytes));
            Assert.Equal(secret, SecretStore.LoadApiKey(tempPath));

            SecretStore.ClearApiKey(tempPath);
            Assert.False(File.Exists(tempPath));
            Assert.Equal("", SecretStore.LoadApiKey(tempPath));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Theory]
    [InlineData("https://api.openai.com/v1", true, "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://openrouter.ai/api/v1/", true, "https://openrouter.ai/api/v1/chat/completions")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/openai", true, "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions")]
    [InlineData("https://generativelanguage.googleapis.com/openai", true, "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions")]
    [InlineData("https://api.deepseek.com/v1", true, "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("http://127.0.0.1:11434/v1/chat/completions", true, "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("ftp://invalid.example.com", false, "")]
    [InlineData("", false, "")]
    public void TryNormalizeChatCompletionsUrl_NormalizesAndValidates(string input, bool expectedOk, string expectedUrl)
    {
        bool ok = TranslationService.TryNormalizeChatCompletionsUrl(input, out var url, out var err);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedUrl, url);
            Assert.Equal("", err);
        }
        else
        {
            Assert.NotEmpty(err);
        }
    }

    [Fact]
    public void ParseBatchResponse_HandlesJsonFenceArrayAndFallback()
    {
        var orig = new[] { "Hello world", "Night sky" };

        var jsonObj = TranslationService.ParseBatchResponse(
            "```json\n{\"translations\":[\"سلام دنیا\",\"آسمان شب\"]}\n```", orig);
        Assert.Equal(new[] { "سلام دنیا", "آسمان شب" }, jsonObj);

        var bareArr = TranslationService.ParseBatchResponse("[\"Hola mundo\", \"Cielo nocturno\"]", orig);
        Assert.Equal(new[] { "Hola mundo", "Cielo nocturno" }, bareArr);

        var numbered = TranslationService.ParseBatchResponse("1. Merhaba dünya\n2. Gece gökyüzü", orig);
        Assert.Equal(new[] { "Merhaba dünya", "Gece gökyüzü" }, numbered);

        var partial = TranslationService.ParseBatchResponse("{\"translations\":[\"Bonjour le monde\"]}", orig);
        Assert.Equal(new[] { "Bonjour le monde", "Night sky" }, partial);
    }

    [Theory]
    [InlineData(false, "bilingual", true, "bilingual")]
    [InlineData(true, "original", true, "bilingual")]
    [InlineData(true, "bilingual", true, "translated")]
    [InlineData(true, "translated", true, "original")]
    public void PopupNextTranslateDisplayMode_CyclesCleanly(bool curEnabled, string curMode, bool expEnabled, string expMode)
    {
        var (enabled, mode) = PopupWindow.NextTranslateDisplayMode(curEnabled, curMode);
        Assert.Equal(expEnabled, enabled);
        Assert.Equal(expMode, mode);
    }

    [Fact]
    public void PopupFormatPlainTranslation_FormatsAllModesCleanly()
    {
        const string plain = "Line one\nLine two";
        var tr = new[] { "خط یک", "خط دو" };

        Assert.Equal(plain, PopupWindow.FormatPlainTranslation(plain, tr, "original"));
        Assert.Equal("خط یک\nخط دو", PopupWindow.FormatPlainTranslation(plain, tr, "translated"));
        Assert.Equal("Line one\n  خط یک\nLine two\n  خط دو", PopupWindow.FormatPlainTranslation(plain, tr, "bilingual"));
    }

    [Fact]
    public void ComputeLinesHash_DiffersWhenLyricsChange()
    {
        var a = new[] { "Line A", "Line B" };
        var b = new[] { "Line A", "Line C" };
        Assert.Equal(TranslationService.ComputeLinesHash(a), TranslationService.ComputeLinesHash(a));
        Assert.NotEqual(TranslationService.ComputeLinesHash(a), TranslationService.ComputeLinesHash(b));
    }

    [Fact]
    public void BuildChatCompletionPayload_AdaptsToReasoningAndStandardModels()
    {
        string std = TranslationService.BuildChatCompletionPayload("gpt-4.1-mini", "sys", "usr", 256);
        Assert.Contains("\"temperature\":0.2", std);
        Assert.Contains("\"max_tokens\":256", std);
        Assert.DoesNotContain("max_completion_tokens", std);

        string reasoning = TranslationService.BuildChatCompletionPayload("gpt-5-mini", "sys", "usr", 256);
        Assert.DoesNotContain("\"temperature\"", reasoning);
        Assert.Contains("\"max_completion_tokens\":256", reasoning);
        Assert.DoesNotContain("\"max_tokens\"", reasoning);
    }

    [Fact]
    public void SecretStoreParseKeys_HandlesMultiLineCommasDeduplicates()
    {
        var keys = SecretStore.ParseKeys(" sk-1 , sk-2\nsk-1\r\nsk-3; sk-2 ");
        Assert.Equal(new[] { "sk-1", "sk-2", "sk-3" }, keys);
    }

    [Fact]
    public void BuildFailoverChain_RotatesKeysAndAppendsFallbackProvider()
    {
        var chain = TranslationService.BuildFailoverChain(
            primaryProvider: "openai",
            primaryEndpoint: "https://api.openai.com/v1",
            primaryModel: "gpt-4.1-mini",
            primaryKeys: new[] { "pk1", "pk2", "pk3" },
            primaryCursor: 1,
            failoverEnabled: true,
            failoverProvider: "ollama",
            failoverEndpoint: "http://127.0.0.1:11434/v1",
            failoverModel: "llama3.2",
            failoverKeys: Array.Empty<string>(),
            failoverCursor: 0,
            out var err);

        Assert.Equal("", err);
        Assert.Equal(4, chain.Count);
        Assert.Equal(("pk2", 1, false), (chain[0].ApiKey, chain[0].KeySlotIndex, chain[0].IsFailover));
        Assert.Equal(("pk3", 2, false), (chain[1].ApiKey, chain[1].KeySlotIndex, chain[1].IsFailover));
        Assert.Equal(("pk1", 0, false), (chain[2].ApiKey, chain[2].KeySlotIndex, chain[2].IsFailover));
        Assert.Equal(("ollama", "", true), (chain[3].ProviderId, chain[3].ApiKey, chain[3].IsFailover));
    }

    [Theory]
    [InlineData(true, "translated", "original", "ready", true)]
    [InlineData(true, "bilingual", "original", "ready", true)]
    [InlineData(true, "follow", "bilingual", "ready", true)]
    [InlineData(true, "follow", "translated", "ready", true)]
    [InlineData(true, "follow", "original", "ready", false)]
    [InlineData(true, "original", "bilingual", "ready", false)]
    [InlineData(false, "translated", "bilingual", "ready", false)]
    [InlineData(true, "translated", "bilingual", "translating", false)]
    public void ChipShouldShowTranslatedOnChip_RespectsModesAndState(
        bool enabled, string chipMode, string popupMode, string trState, bool expected)
    {
        var cfg = new AppConfig
        {
            aiTranslateEnabled = enabled,
            aiTranslateChipMode = chipMode,
            aiTranslateDisplayMode = popupMode,
        };
        Assert.Equal(expected, ChipView.ShouldShowTranslatedOnChip(cfg, trState));
    }

    [Theory]
    [InlineData(true, "bilingual", "original", "ready", true)]
    [InlineData(true, "follow", "bilingual", "ready", true)]
    [InlineData(true, "follow", "translated", "ready", false)]
    [InlineData(true, "translated", "bilingual", "ready", false)]
    [InlineData(true, "bilingual", "bilingual", "translating", false)]
    [InlineData(false, "bilingual", "bilingual", "ready", false)]
    public void ChipShouldShowBilingualOnChip_RespectsModesAndState(
        bool enabled, string chipMode, string popupMode, string trState, bool expected)
    {
        var cfg = new AppConfig
        {
            aiTranslateEnabled = enabled,
            aiTranslateChipMode = chipMode,
            aiTranslateDisplayMode = popupMode,
        };
        Assert.Equal(expected, ChipView.ShouldShowBilingualOnChip(cfg, trState));
    }

    [Fact]
    public void FindFlaggedTranslationIndices_DetectsUntranslatedLinesAndRefusals()
    {
        var originals = new[]
        {
            "Yeh husn parcham",
            "Ooh, yeah!",
            "So dance to my beat",
            "Cause i'm feelin' hot",
            "give me the aha i'm ma call you later"
        };
        var translations = new[]
        {
            "پرچم حسن",
            "Ooh, yeah!",
            "So dance to my beat",
            "Cause i'm feelin' hot",
            "The provided lyric \"give me the aha i'm ma call you later\" is in english, not hindi. as a hindi language transliterator, i can only convert..."
        };

        var flagged = TranslationService.FindFlaggedTranslationIndices(originals, translations, "Persian");
        Assert.Equal(new[] { 2, 3, 4 }, flagged);
        Assert.True(TranslationService.IsMetaRefusal(originals[4], translations[4]));
        Assert.True(TranslationService.IsVocalizationOnly("Ooh, yeah!"));
        Assert.False(TranslationService.IsVocalizationOnly("So dance to my beat"));
    }

    [Fact]
    public void SecretStore_SaveApiKey_ConcurrentWritesLeaveNoTmpFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sc-secret-conc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var keyPath = Path.Combine(tempDir, "ai-key.bin");

        try
        {
            System.Threading.Tasks.Parallel.For(0, 20, i =>
            {
                SecretStore.SaveApiKey($"sk-concurrent-test-{i}", keyPath);
            });

            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            Assert.StartsWith("sk-concurrent-test-", SecretStore.LoadApiKey(keyPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ExtractChatCompletionContent_ValidatesChoicesArrayContentAndFinishReasonLength()
    {
        // Non-array choices throws clean InvalidOperationException
        Assert.Throws<InvalidOperationException>(() =>
            TranslationService.ExtractChatCompletionContent("{\"choices\": \"invalid\"}"));

        // Array content parts are concatenated
        var arrayContentJson = """
        {
            "choices": [{
                "finish_reason": "stop",
                "message": {
                    "content": [
                        { "type": "text", "text": "{\"translations\":" },
                        { "type": "text", "text": "[\"سلام\"]}" }
                    ]
                }
            }]
        }
        """;
        Assert.Equal("{\"translations\":[\"سلام\"]}", TranslationService.ExtractChatCompletionContent(arrayContentJson));

        // Empty content with finish_reason == "length" surfaces token limit reason
        var lengthEmptyJson = """
        {
            "choices": [{
                "finish_reason": "length",
                "message": { "content": "" }
            }]
        }
        """;
        var ex = Assert.Throws<InvalidOperationException>(() =>
            TranslationService.ExtractChatCompletionContent(lengthEmptyJson));
        Assert.Contains("finish_reason: length", ex.Message);

        // Non-empty content with finish_reason == "length" still returns content
        var lengthNonEmptyJson = """
        {
            "choices": [{
                "finish_reason": "length",
                "message": { "content": "{\"translations\":[\"hi\"]}" }
            }]
        }
        """;
        Assert.Equal("{\"translations\":[\"hi\"]}", TranslationService.ExtractChatCompletionContent(lengthNonEmptyJson));
    }

    [Fact]
    public void ParseBatchResponse_HandlesBracketBeforeObjectTrailingBracesFencesAndIndexedRepair()
    {
        var orig = new[] { "Hello world", "Night sky", "Morning sun" };

        // '[' precedes '{' and trailing prose contains '{' and ']'
        var proseWithBrackets = "[Note: {ignored}] {\"translations\":[\"سلام دنیا\",\"آسمان شب\",\"خورشید صبح\"]} trailing {extra} [ok]";
        Assert.Equal(
            new[] { "سلام دنیا", "آسمان شب", "خورشید صبح" },
            TranslationService.ParseBatchResponse(proseWithBrackets, orig, out bool exact1));
        Assert.True(exact1);

        // Fenced JSON embedded in surrounding prose
        var embeddedFence = "Sure! Here is your JSON:\n```json\n{\"translations\":[\"A\",\"B\",\"C\"]}\n```\nHope this helps {ref}!";
        Assert.Equal(
            new[] { "A", "B", "C" },
            TranslationService.ParseBatchResponse(embeddedFence, orig, out bool exact2));
        Assert.True(exact2);

        // Merged lines containing embedded newline are split back into expected count
        var mergedNewline = "{\"translations\":[\"Line1\\nLine2\",\"Line3\"]}";
        Assert.Equal(
            new[] { "Line1", "Line2", "Line3" },
            TranslationService.ParseBatchResponse(mergedNewline, orig, out bool exact3));
        Assert.True(exact3);

        // Indexed objects place translations at exact indices without shifting subsequent lines
        var indexedPartial = "{\"translations\":[{\"i\":0,\"text\":\"First\"},{\"i\":2,\"text\":\"Third\"}]}";
        Assert.Equal(
            new[] { "First", "Night sky", "Third" },
            TranslationService.ParseBatchResponse(indexedPartial, orig, out bool exact4));
        Assert.False(exact4);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestConnectionAsync_ReasoningModelUses1024TokensAndSurfacesLengthLimit()
    {
        int port = GetFreeTcpPort();
        string baseUrl = $"http://127.0.0.1:{port}/v1";
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        string capturedRequestBody = "";
        int requestCount = 0;
        var serverTask = System.Threading.Tasks.Task.Run(async () =>
        {
            while (listener.IsListening && requestCount < 2)
            {
                System.Net.HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                int idx = System.Threading.Interlocked.Increment(ref requestCount);
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                capturedRequestBody = await reader.ReadToEndAsync();

                string respJson = idx == 1
                    ? "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"{\\\"translations\\\":[\\\"سلام دنیا\\\"]}\"}]}}]}"
                    : "{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"\"}}]}";

                byte[] bytes = Encoding.UTF8.GetBytes(respJson);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        try
        {
            var okRes = await TranslationService.TestConnectionAsync(baseUrl, "gpt-5-mini", "sk-test", "Persian");
            Assert.True(okRes.Ok, okRes.Message);
            Assert.Contains("\"max_completion_tokens\":1024", capturedRequestBody);

            var lenRes = await TranslationService.TestConnectionAsync(baseUrl, "gpt-5-mini", "sk-test", "Persian");
            Assert.False(lenRes.Ok);
            Assert.Contains("finish_reason: length", lenRes.Message);
        }
        finally
        {
            listener.Stop();
            await serverTask;
        }
    }

    internal static int GetFreeTcpPort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

[Collection("LyricsService")]
public class TranslationSingletonTests
{
    [Fact]
    public async System.Threading.Tasks.Task FlushCacheAsync_Over4Mb_EvictsBatchAndPreservesNewest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sc-tr-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var cachePath = Path.Combine(tempDir, "translations-cache.json");

        try
        {
            var ts = TranslationService.Instance;
            ts.ClearCache(cachePath);

            // Seed ~4.6 MB so MaxPayloadBytes (4,000,000) triggers batch eviction
            string bigLine = new string('X', 150_000);
            for (int i = 0; i < 31; i++)
                ts.PutCacheEntry($"tr-{i:D2}", new[] { bigLine + i }, accessTimeMs: 1000 + i);

            await ts.FlushCacheAsync(cachePath);

            Assert.True(File.Exists(cachePath));
            Assert.True(new FileInfo(cachePath).Length <= 4_000_000);
            Assert.InRange(ts.CachedCount, 1, 30);
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            TranslationService.Instance.ClearCache(cachePath);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task TripleFireLyricsEvents_SendsSingleNonCancelledRequest_AndErrorClearsActiveKey()
    {
        int port = TranslationTests.GetFreeTcpPort();
        string baseUrl = $"http://127.0.0.1:{port}/v1";
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        int httpCalls = 0;
        var serverTask = System.Threading.Tasks.Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                System.Net.HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                System.Threading.Interlocked.Increment(ref httpCalls);
                // Small delay so synchronous PropertyChanged triple-fire overlaps with in-flight request
                await System.Threading.Tasks.Task.Delay(60);

                var respJson = "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"{\\\"translations\\\":[\\\"خط اول\\\"]}\"}}]}";
                byte[] bytes = Encoding.UTF8.GetBytes(respJson);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        var oldConfig = App.Config;
        var ls = LyricsService.Instance;
        var ts = TranslationService.Instance;
        ts.Attach();

        try
        {
            ts.Reset();
            ls.Reset();

            // 1. Trigger error state (openai requires API key; empty key path / missing key)
            App.Config = new AppConfig
            {
                aiTranslateEnabled = true,
                aiTranslateAuto = true,
                aiTranslateProvider = "custom",
                aiTranslateEndpoint = "", // invalid endpoint -> immediate configError
                aiTranslateModel = "local-model",
                aiTranslateTargetLang = "Persian",
            };

            string track = "TripleFireTrack_" + Guid.NewGuid().ToString("N");
            string artist = "TripleFireArtist";
            ls.LastTrack = track;
            ls.LastArtist = artist;
            ls.LastAlbum = "";
            ls.LastLengthSec = 180;

            string userKey = LyricsService.UserKey(track, artist, "");
            ls.SaveUserLyrics("[00:05.00]First line", userKey);

            // Error state must NOT leave ActiveCacheKey stuck
            Assert.Equal("error", ts.State);
            Assert.Equal("", ts.ActiveCacheKey);

            // 2. Fix config to valid local Ollama-style endpoint (no key required) and re-trigger
            App.Config = new AppConfig
            {
                aiTranslateEnabled = true,
                aiTranslateAuto = true,
                aiTranslateProvider = "ollama",
                aiTranslateEndpoint = baseUrl,
                aiTranslateModel = "llama3.2",
                aiTranslateTargetLang = "Persian",
            };

            // Trigger the 3 sequential PropertyChanged notifications via SaveUserLyrics -> SetState
            ls.SaveUserLyrics("[00:05.00]First line updated", userKey);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (ts.State != "ready" && sw.ElapsedMilliseconds < 5000)
                await System.Threading.Tasks.Task.Delay(25);

            Assert.Equal("ready", ts.State);
            Assert.Equal(1, httpCalls);
            Assert.Equal("خط اول", ts.GetTranslatedLine(0));

            ls.RemoveUserLyrics(userKey);
        }
        finally
        {
            listener.Stop();
            await serverTask;
            App.Config = oldConfig;
            ts.Reset();
            ls.Reset();
        }
    }

    [Fact]
    public void AssessLanguageMatchLocally_ClassifiesScriptsAccurately()
    {
        var persian = new[] { "امشب هوا چقدر خوبه", "کنار تو آرومم" };
        var english = new[] { "Dancing in the moonlight", "Every single night" };
        var japanese = new[] { "夜に駆ける", "君の笑顔" };
        var mixedJapaneseEnglish = new[] { "こんにちはこんにちはこんにちは", "Please translate this whole English chorus" };
        var vocalOnly = new[] { "Ooh, yeah!", "La la la", "" };

        Assert.Equal(TranslationService.LanguageMatchAssessment.SameLanguage,
            TranslationService.AssessLanguageMatchLocally(persian, "Persian"));
        Assert.Equal(TranslationService.LanguageMatchAssessment.DifferentLanguage,
            TranslationService.AssessLanguageMatchLocally(english, "Persian"));
        Assert.Equal(TranslationService.LanguageMatchAssessment.DifferentLanguage,
            TranslationService.AssessLanguageMatchLocally(persian, "English"));
        Assert.Equal(TranslationService.LanguageMatchAssessment.Ambiguous,
            TranslationService.AssessLanguageMatchLocally(english, "English"));
        Assert.Equal(TranslationService.LanguageMatchAssessment.SameLanguage,
            TranslationService.AssessLanguageMatchLocally(japanese, "Japanese"));
        Assert.Equal(TranslationService.LanguageMatchAssessment.DifferentLanguage,
            TranslationService.AssessLanguageMatchLocally(mixedJapaneseEnglish, "Japanese"));
        Assert.Equal(TranslationService.LanguageMatchAssessment.SameLanguage,
            TranslationService.AssessLanguageMatchLocally(vocalOnly, "English"));
    }

    [Fact]
    public void BuildLanguageDetectionSample_And_ParseSameLanguageResponse_Work()
    {
        var lines = new[] { "", "Ooh yeah!", "Line 1", "Line 2", "Line 3", "Line 4", "Line 5", "Line 6", "Line 7", "Line 8" };
        string sample = TranslationService.BuildLanguageDetectionSample(lines);
        Assert.DoesNotContain("Ooh yeah!", sample);
        Assert.Contains("Line 1", sample);
        Assert.Contains("Line 8", sample);
        Assert.Equal(6, sample.Split('\n').Length);

        Assert.True(TranslationService.ParseSameLanguageResponse("{\"same_language\": true}"));
        Assert.False(TranslationService.ParseSameLanguageResponse("```json\n{\"same_language\": false}\n```"));
        Assert.Null(TranslationService.ParseSameLanguageResponse("not json"));
    }

    [Fact]
    public async System.Threading.Tasks.Task TranslationService_SkipsSameLanguageViaSmallAiProbe()
    {
        var ts = TranslationService.Instance;
        var ls = LyricsService.Instance;
        var oldConfig = App.Config;

        int port;
        var tmp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        tmp.Start();
        port = ((System.Net.IPEndPoint)tmp.LocalEndpoint).Port;
        tmp.Stop();

        string baseUrl = $"http://127.0.0.1:{port}/v1";
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        int httpCalls = 0;
        var serverTask = System.Threading.Tasks.Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    System.Threading.Interlocked.Increment(ref httpCalls);
                    string body = "{\"choices\":[{\"message\":{\"content\":\"{\\\"same_language\\\":true}\"}}]}";
                    byte[] buf = Encoding.UTF8.GetBytes(body);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(buf);
                    ctx.Response.Close();
                }
                catch { break; }
            }
        });

        try
        {
            ts.Reset();
            ls.Reset();
            string track = "LangSkipTrack_" + Guid.NewGuid().ToString("N");
            string artist = "LangSkipArtist";
            ls.LastTrack = track;
            ls.LastArtist = artist;
            ls.LastAlbum = "";
            ls.LastLengthSec = 180;
            string userKey = LyricsService.UserKey(track, artist, "");
            ls.SaveUserLyrics("[00:05.00]Dancing in the moonlight\n[00:10.00]Every single night", userKey);

            App.Config = new AppConfig
            {
                aiTranslateEnabled = true,
                aiTranslateAuto = false,
                aiTranslateProvider = "ollama",
                aiTranslateEndpoint = baseUrl,
                aiTranslateModel = "llama3.2",
                aiTranslateTargetLang = "English",
            };

            await ts.TranslateCurrentAsync(force: true);

            Assert.Equal("skipped", ts.State);
            Assert.False(ts.MatchesCurrentLyrics());
            Assert.Equal(1, httpCalls);

            // Second call should hit skipped cache with 0 extra HTTP calls
            await ts.TranslateCurrentAsync(force: false);
            Assert.Equal("skipped", ts.State);
            Assert.Equal(1, httpCalls);

            ls.RemoveUserLyrics(userKey);
        }
        finally
        {
            listener.Stop();
            await serverTask;
            App.Config = oldConfig;
            ts.Reset();
            ls.Reset();
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task TranslationService_ChunkCountMismatch_FailsAndDoesNotCacheUntranslatedLines()
    {
        var ts = TranslationService.Instance;
        var ls = LyricsService.Instance;
        var oldConfig = App.Config;

        int port = TranslationTests.GetFreeTcpPort();
        string baseUrl = $"http://127.0.0.1:{port}/v1";
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var serverTask = System.Threading.Tasks.Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    // Always return 1 line for a 2-line chunk so both primary and indexed repair fail alignment
                    string body = "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"{\\\"translations\\\":[\\\"فقط یک خط\\\"]}\"}}]}";
                    byte[] buf = Encoding.UTF8.GetBytes(body);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(buf);
                    ctx.Response.Close();
                }
                catch { break; }
            }
        });

        try
        {
            ts.Reset();
            ls.Reset();
            string track = "MismatchTrack_" + Guid.NewGuid().ToString("N");
            string artist = "MismatchArtist";
            ls.LastTrack = track;
            ls.LastArtist = artist;
            ls.LastAlbum = "";
            ls.LastLengthSec = 180;
            string userKey = LyricsService.UserKey(track, artist, "");
            ls.SaveUserLyrics("[00:05.00]First English line\n[00:10.00]Second English line", userKey);

            App.Config = new AppConfig
            {
                aiTranslateEnabled = true,
                aiTranslateAuto = false,
                aiTranslateProvider = "ollama",
                aiTranslateEndpoint = baseUrl,
                aiTranslateModel = "llama3.2",
                aiTranslateTargetLang = "Persian",
            };

            int countBefore = ts.CachedCount;
            await ts.TranslateCurrentAsync(force: true);

            Assert.Equal("error", ts.State);
            Assert.Equal("", ts.ActiveCacheKey);
            Assert.Equal(countBefore, ts.CachedCount);

            ls.RemoveUserLyrics(userKey);
        }
        finally
        {
            listener.Stop();
            await serverTask;
            App.Config = oldConfig;
            ts.Reset();
            ls.Reset();
        }
    }

    [Fact]
    public void TranslationService_LoadPersistentCache_CorruptedFileCreatesBackupAndStartsClean()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sc-tr-corrupt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var corruptFile = Path.Combine(tempDir, "translations-cache.json");

        try
        {
            File.WriteAllText(corruptFile, "{ invalid translation json,,, ");

            TranslationService.Instance.LoadPersistentCache(corruptFile);

            var corruptBackups = Directory.GetFiles(tempDir, "translations-cache.json.corrupt-*");
            Assert.Single(corruptBackups);
            Assert.Equal("{ invalid translation json,,, ", File.ReadAllText(corruptBackups[0]));
            Assert.Equal(0, TranslationService.Instance.CachedCount);
        }
        finally
        {
            TranslationService.Instance.ClearCache(corruptFile);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }
}
