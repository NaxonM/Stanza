using System;
using System.IO;
using System.Linq;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

[Collection("LyricsService")]
public class LyricsCacheTests
{
    [Fact]
    public void LoadUserLyrics_CorruptedFile_CreatesBackupAndStartsClean()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Stanza_UserLyricsTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var corruptFile = Path.Combine(tempDir, "user-lyrics.json");

        try
        {
            File.WriteAllText(corruptFile, "{ invalid json content: true,,, ");

            LyricsService.Instance.LoadUserLyrics(corruptFile);

            var corruptBackups = Directory.GetFiles(tempDir, "user-lyrics.json.corrupt-*");
            Assert.Single(corruptBackups);
            Assert.Equal("{ invalid json content: true,,, ", File.ReadAllText(corruptBackups[0]));
            Assert.Equal(0, LyricsService.Instance.UserCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void LoadPersistentCache_CorruptedFile_CreatesBackupAndStartsClean()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Stanza_CacheTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var corruptFile = Path.Combine(tempDir, "lyrics-cache.json");

        try
        {
            File.WriteAllText(corruptFile, "{ not valid json: 12345 ");

            LyricsService.Instance.LoadPersistentCache(corruptFile);

            var corruptBackups = Directory.GetFiles(tempDir, "lyrics-cache.json.corrupt-*");
            Assert.Single(corruptBackups);
            Assert.Equal("{ not valid json: 12345 ", File.ReadAllText(corruptBackups[0]));
            Assert.Equal(0, LyricsService.Instance.FetchedCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void LoadUserLyrics_ValidFile_ParsesAndLoadsEntries()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Stanza_ValidLyricsTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var validFile = Path.Combine(tempDir, "user-lyrics.json");

        try
        {
            var validJson = "{\"v\":1,\"entries\":{\"mysong|myartist||0\":{\"k\":\"unsynced\",\"p\":\"hello world\"}}}";
            File.WriteAllText(validFile, validJson);

            LyricsService.Instance.LoadUserLyrics(validFile);

            Assert.Equal(1, LyricsService.Instance.UserCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task FlushCacheAsync_ConcurrentPutCache_DoesNotDeleteNewlyAddedEntry()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Stanza_ConcurrentCacheTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var cacheFile = Path.Combine(tempDir, "lyrics-cache.json");

        try
        {
            var svc = LyricsService.Instance;
            svc.ClearFetchedCache(cacheFile);

            for (int i = 0; i < 10; i++)
            {
                svc.PutCache($"seed-{i}|artist||180", new LyricsService.ApiResult
                {
                    Kind = "unsynced",
                    Plain = $"Seed lyrics {i}"
                });
            }

            var flushTask = svc.FlushCacheAsync(cacheFile);
            for (int i = 0; i < 10; i++)
            {
                svc.PutCache($"new-{i}|artist||180", new LyricsService.ApiResult
                {
                    Kind = "unsynced",
                    Plain = $"New lyrics {i}"
                });
            }
            await flushTask;

            Assert.Equal(20, svc.FetchedCount);

            svc.FlushCache(cacheFile);
            svc.LoadPersistentCache(cacheFile);
            Assert.Equal(20, svc.FetchedCount);
        }
        finally
        {
            LyricsService.Instance.ClearFetchedCache(cacheFile);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task FlushCacheAsync_Over8Mb_EvictsOldestAndSerializesDiskWrites()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Stanza_EvictCacheTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var cacheFile = Path.Combine(tempDir, "lyrics-cache.json");

        try
        {
            var svc = LyricsService.Instance;
            svc.ClearFetchedCache(cacheFile);

            // Seed ~9 MB of entries so the 8 MB ceiling triggers eviction
            string payload = new string('A', 220_000);
            for (int i = 0; i < 42; i++)
            {
                svc.PutCache($"big-{i:D2}|artist||180", new LyricsService.ApiResult
                {
                    Kind = "unsynced",
                    Plain = payload + i
                });
            }

            var t1 = svc.FlushCacheAsync(cacheFile);
            var t2 = svc.FlushCacheAsync(cacheFile);
            await System.Threading.Tasks.Task.WhenAll(t1, t2);

            Assert.True(File.Exists(cacheFile));
            Assert.True(new FileInfo(cacheFile).Length <= 8_000_000);
            Assert.InRange(svc.FetchedCount, 1, 41);
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            LyricsService.Instance.ClearFetchedCache(cacheFile);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task FlushCacheAsync_ConcurrentWithClearFetchedCache_DoesNotThrowOrResurrect()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Stanza_ClearRaceTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var cacheFile = Path.Combine(tempDir, "lyrics-cache.json");

        try
        {
            var svc = LyricsService.Instance;
            svc.ClearFetchedCache(cacheFile);

            for (int i = 0; i < 20; i++)
            {
                svc.PutCache($"race-{i}|artist||180", new LyricsService.ApiResult
                {
                    Kind = "unsynced",
                    Plain = new string('B', 20_000)
                });
            }

            var flushTask = svc.FlushCacheAsync(cacheFile);
            svc.ClearFetchedCache(cacheFile);
            await flushTask;

            Assert.Equal(0, svc.FetchedCount);
            svc.LoadPersistentCache(cacheFile);
            Assert.Equal(0, svc.FetchedCount);
        }
        finally
        {
            LyricsService.Instance.ClearFetchedCache(cacheFile);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }
}
