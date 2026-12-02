using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Stanza.Models;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

[Collection("LyricsService")]
public class TrackCacheSyncTests
{
    [Fact]
    public void TranslationService_TryApplyFromCache_CancelsInFlightRequestAndVerifiesActiveTrack()
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var ls = LyricsService.Instance;
        var ts = TranslationService.Instance;

        var origConfig = App.Config;
        try
        {
            App.Config = new AppConfig
            {
                aiTranslateEnabled = true,
                aiTranslateTargetLang = "Persian",
            };

            ls.LastTrack = "Ali Yazar Veli Bozar";
            ls.LastArtist = "Barış Manço";
            ls.LastAlbum = "Hal Hal";
            ls.LastLengthSec = 223;
            var linesAli = new List<LyricLine> { new(11.7, "Ali yazar, Veli bozar") };
            typeof(LyricsService).GetProperty(nameof(LyricsService.SyncedLyrics))!.SetValue(ls, linesAli);
            typeof(LyricsService).GetProperty(nameof(LyricsService.State))!.SetValue(ls, "synced");

            string aliKey = (string)typeof(TranslationService)
                .GetMethod("BuildCurrentRequestCacheKey", flags)!
                .Invoke(ts, new object?[] { null, false })!;
            Assert.Contains("ali yazar veli bozar", aliKey);

            // Seed cache entry for Ali Yazar Veli Bozar and simulate an active in-flight CTS from a previous track
            var cacheField = typeof(TranslationService).GetField("_cache", flags)!;
            var entryType = typeof(TranslationService).GetNestedType("CacheEntry", BindingFlags.NonPublic)!;
            var entry = Activator.CreateInstance(entryType)!;
            entryType.GetProperty("a")!.SetValue(entry, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            entryType.GetProperty("l")!.SetValue(entry, new List<string> { "علی می‌نویسد، ولی خراب می‌کند" });
            var cacheDict = cacheField.GetValue(ts)!;
            cacheDict.GetType().GetProperty("Item")!.SetValue(cacheDict, entry, new object[] { aliKey });

            using var prevCts = new CancellationTokenSource();
            typeof(TranslationService).GetField("_cts", flags)!.SetValue(ts, prevCts);
            var reqField = typeof(TranslationService).GetField("_requestId", flags)!;
            int prevReqId = (int)reqField.GetValue(ts)!;

            // Hitting cache for track B must cancel track A's in-flight CTS and bump _requestId
            bool applied = (bool)typeof(TranslationService)
                .GetMethod("TryApplyFromCache", flags)!
                .Invoke(ts, new object[] { aliKey })!;

            Assert.True(applied);
            Assert.True(prevCts.IsCancellationRequested);
            Assert.True((int)reqField.GetValue(ts)! > prevReqId);
            Assert.True(ts.MatchesCurrentLyrics());
            Assert.Equal("علی می‌نویسد، ولی خراب می‌کند", ts.GetTranslatedLine(0));

            // Switching LyricsService to another track must immediately reject stale translations
            ls.LastTrack = "Benden Öte Benden Ziyade";
            ls.LastAlbum = "Müsaadenizle Çocuklar";
            ls.LastLengthSec = 314;
            typeof(LyricsService).GetProperty(nameof(LyricsService.SyncedLyrics))!
                .SetValue(ls, new List<LyricLine> { new(44.7, "Bu akşam yine garip bi hüzün") });
            Assert.False(ts.MatchesCurrentLyrics());
        }
        finally
        {
            ts.Reset();
            ls.Reset();
            App.Config = origConfig;
        }
    }

    [Fact]
    public void LyricsService_Request_EarlyCacheOrOfflineReturnCancelsPriorFetch()
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var ls = LyricsService.Instance;
        var origConfig = App.Config;

        try
        {
            App.Config = new AppConfig { fetchLyricsOnline = false };
            using var pendingFetchCts = new CancellationTokenSource();
            typeof(LyricsService).GetField("_cts", flags)!.SetValue(ls, pendingFetchCts);
            var reqField = typeof(LyricsService).GetField("_requestId", flags)!;
            int reqBefore = (int)reqField.GetValue(ls)!;

            // Request for a different track that exits early before network I/O (offline mode)
            ls.Request("Ali Yazar Veli Bozar", "Barış Manço", "Hal Hal", 223);

            Assert.True(pendingFetchCts.IsCancellationRequested);
            Assert.True((int)reqField.GetValue(ls)! > reqBefore);
        }
        finally
        {
            ls.Reset();
            App.Config = origConfig;
        }
    }
}
