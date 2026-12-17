// language: C#, file: LyricsMatchingTests.cs, runtime: .NET 9, target: Windows 10/11 x64
using System.Text.Json;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

[Collection("LyricsService")]
public class LyricsMatchingTests
{
    [Fact]
    public void IsAd_PinkFloydAdvertisement_ReturnsFalse()
    {
        // A real song titled "Advertisement" by a normal artist is NOT an advertisement
        Assert.False(LyricsService.IsAd("Advertisement", "Pink Floyd", 240));
        Assert.False(LyricsService.IsAd("The Great Advertisement", "Pink Floyd", 180));
    }

    [Fact]
    public void IsAd_ExactTitleWithEmptyOrSpotifyArtist_ReturnsTrue()
    {
        // Exact ad titles with empty artist or "spotify" are ads
        Assert.True(LyricsService.IsAd("advertisement", "", 30));
        Assert.True(LyricsService.IsAd("Advertisement", "Spotify", 30));
        Assert.True(LyricsService.IsAd("Advert", "spotify", 30));
        Assert.True(LyricsService.IsAd("spotify", "", 30));
        Assert.True(LyricsService.IsAd("spotify", "Spotify", 30));
    }

    [Fact]
    public void IsAd_DurationUnder5Seconds_ReturnsTrue()
    {
        // Audio length under 5 seconds is treated as an ad/interstitial
        Assert.True(LyricsService.IsAd("Any Track", "Any Artist", 4.9));
        Assert.True(LyricsService.IsAd("Jingle", "Station", 1.5));
    }

    [Fact]
    public void PickSearchHit_DurationDiffGreaterThan5Seconds_ReturnsNone()
    {
        // Gap of 60 seconds (180s requested vs 240s candidate) must be rejected
        var json = """
        [
            {
                "id": 1,
                "trackName": "Sample Track",
                "artistName": "Sample Artist",
                "duration": 240.0,
                "syncedLyrics": "[00:10.00]Some synced lyric"
            }
        ]
        """;
        using var doc = JsonDocument.Parse(json);
        var hit = LyricsService.PickSearchHit(doc.RootElement, 180);
        Assert.Null(hit);
    }

    [Fact]
    public void PickSearchHit_DurationDiffWithin5Seconds_ReturnsHit()
    {
        // Gap of 3 seconds (180s requested vs 183s candidate) is within 5s threshold
        var json = """
        [
            {
                "id": 1,
                "trackName": "Sample Track",
                "artistName": "Sample Artist",
                "duration": 183.0,
                "syncedLyrics": "[00:10.00]Some synced lyric"
            }
        ]
        """;
        using var doc = JsonDocument.Parse(json);
        var hit = LyricsService.PickSearchHit(doc.RootElement, 180);
        Assert.NotNull(hit);
        Assert.Equal("synced", hit.Kind);
        Assert.Single(hit.Synced);
    }

    [Fact]
    public void PickSearchHit_FreeQueryPath_RequiresNormalizedTrackAndArtistEquality()
    {
        // Free query search returns items that might not match title/artist
        var json = """
        [
            {
                "id": 1,
                "trackName": "Unrelated Track",
                "artistName": "Unrelated Artist",
                "duration": 180.0,
                "syncedLyrics": "[00:10.00]Wrong song"
            },
            {
                "id": 2,
                "trackName": "Target Track",
                "artistName": "Target Artist",
                "duration": 180.0,
                "syncedLyrics": "[00:10.00]Right song"
            }
        ]
        """;
        using var doc = JsonDocument.Parse(json);

        // With isFreeQuery: true, item 1 must be skipped and item 2 matched
        var hit = LyricsService.PickSearchHit(doc.RootElement, 180, "Target Track", "Target Artist", isFreeQuery: true);
        Assert.NotNull(hit);
        Assert.Equal("synced", hit.Kind);
        Assert.Equal("Right song", hit.Synced[0].Text);

        // If neither candidate matches target track/artist on free query, returns null
        var noHit = LyricsService.PickSearchHit(doc.RootElement, 180, "Nonexistent", "Nobody", isFreeQuery: true);
        Assert.Null(noHit);
    }

    [Fact]
    public void PickSearchHit_UnknownDuration_RequiresNormalizedTrackAndArtistEquality()
    {
        // When duration is unknown (0), title and artist must strictly match
        var json = """
        [
            {
                "id": 1,
                "trackName": "Different Title",
                "artistName": "Target Artist",
                "duration": 0,
                "syncedLyrics": "[00:10.00]Different"
            },
            {
                "id": 2,
                "trackName": "Target Title",
                "artistName": "Target Artist",
                "duration": 0,
                "syncedLyrics": "[00:10.00]Target"
            }
        ]
        """;
        using var doc = JsonDocument.Parse(json);

        var hit = LyricsService.PickSearchHit(doc.RootElement, 0, "Target Title", "Target Artist", isFreeQuery: false);
        Assert.NotNull(hit);
        Assert.Equal("Target", hit.Synced[0].Text);
    }

    [Fact]
    public void ParseLyrics_HugeOffset_DoesNotThrowOverflowException()
    {
        // A huge offset string that overflows Int32 must not crash ParseLyrics
        var text = "[offset:999999999999999999999999999999999999]\n[00:01.00]Hello world";
        var lines = LyricsService.ParseLyrics(text);
        Assert.Single(lines);
        Assert.Equal("Hello world", lines[0].Text);
        Assert.Equal(1.0, lines[0].Time);
    }

    [Fact]
    public void NegativeCache_CleanMiss_CachesFor30Minutes()
    {
        var service = LyricsService.Instance;
        string key = "neg_test_" + Guid.NewGuid();

        Assert.False(service.IsNegativeCached(key));
        service.PutNegativeCache(key);
        Assert.True(service.IsNegativeCached(key));
    }

    [Fact]
    public void UserLyrics_UserKey_DoesNotContainDuration()
    {
        string key = LyricsService.UserKey("My Track", "My Artist", "My Album");
        Assert.Equal("my track|my artist|my album", key);
        Assert.DoesNotContain("|0", key);
        Assert.DoesNotContain("|180", key);
    }

    [Fact]
    public void UserLyrics_OldDurationKey_LoadsAndResolves()
    {
        var service = LyricsService.Instance;
        service.Reset();

        string track = "OldDurationTrack_" + Guid.NewGuid();
        string artist = "OldDurationArtist_" + Guid.NewGuid();
        string album = "Album";
        int durSec = 180;

        // Save under the legacy duration-based key
        string oldKey = LyricsService.CacheKey(track, artist, album, durSec);
        string lrc = "[00:05.00]Legacy duration line";
        bool saved = service.SaveUserLyrics(lrc, oldKey);
        Assert.True(saved);

        // Set current track state to match
        service.LastTrack = track;
        service.LastArtist = artist;
        service.LastAlbum = album;
        service.LastLengthSec = durSec;

        // HasUserLyrics must resolve the old key
        Assert.True(service.HasUserLyrics);

        // Request must find the entry in user map via old key fallback
        service.Request(track, artist, album, durSec);
        Assert.Equal("synced", service.State);
        Assert.Single(service.SyncedLyrics);
        Assert.Equal("Legacy duration line", service.SyncedLyrics[0].Text);

        // Cleanup
        service.RemoveUserLyrics();
        Assert.False(service.HasUserLyrics);
    }

    [Fact]
    public void Editor_SavesUnderCapturedKeyEvenIfCurrentTrackChanged()
    {
        var service = LyricsService.Instance;
        service.Reset();

        string songA_Track = "SongA_" + Guid.NewGuid();
        string songA_Artist = "ArtistA_" + Guid.NewGuid();
        string songA_Key = LyricsService.UserKey(songA_Track, songA_Artist, "");

        string songB_Track = "SongB_" + Guid.NewGuid();
        string songB_Artist = "ArtistB_" + Guid.NewGuid();

        // Simulate opening editor for Song A
        string capturedKey = songA_Key;

        // Track switches to Song B while editor is open
        service.LastTrack = songB_Track;
        service.LastArtist = songB_Artist;
        service.LastAlbum = "";
        service.LastLengthSec = 200;

        // User clicks Save in editor: passed key is Song A
        bool saved = service.SaveUserLyrics("[00:10.00]Song A Lyrics", capturedKey);
        Assert.True(saved);

        // Now switch back to Song A and check it has the saved user lyrics
        service.Request(songA_Track, songA_Artist, "", 200);
        Assert.Equal("synced", service.State);
        Assert.Equal("Song A Lyrics", service.SyncedLyrics[0].Text);

        // Cleanup
        service.RemoveUserLyrics();
    }

    [Fact]
    public void FormatLrcLine_CarriesCentisecondOverflowIntoSecondsAndMinutes()
    {
        Assert.Equal("[00:00.00]start", LyricsService.FormatLrcLine(0, "start"));
        Assert.Equal("[01:00.00]carry", LyricsService.FormatLrcLine(59.999, "carry"));
        Assert.Equal("[01:05.12]mid", LyricsService.FormatLrcLine(65.12, "mid"));
    }

    [Fact]
    public void PickSearchHit_MetadataOnlyOrWhitespaceSyncedLyrics_IgnoredInFavorOfValidHit()
    {
        var json = """
        [
            {
                "id": 1,
                "trackName": "Sample Track",
                "artistName": "Sample Artist",
                "duration": 180.0,
                "syncedLyrics": "[ti:Sample Track]\n   ",
                "plainLyrics": "   \n  "
            },
            {
                "id": 2,
                "trackName": "Sample Track",
                "artistName": "Sample Artist",
                "duration": 180.0,
                "syncedLyrics": "",
                "plainLyrics": "Actual plain lyric"
            }
        ]
        """;
        using var doc = JsonDocument.Parse(json);
        var hit = LyricsService.PickSearchHit(doc.RootElement, 180);
        Assert.NotNull(hit);
        Assert.Equal("unsynced", hit.Kind);
        Assert.Equal("Actual plain lyric", hit.Plain);
    }

    [Fact]
    public void PickSearchHit_MetadataSyncedWithPlain_DoesNotOverrideRealSyncedHit()
    {
        var json = """
        [
            {
                "id": 1,
                "trackName": "Sample Track",
                "artistName": "Sample Artist",
                "duration": 180.0,
                "syncedLyrics": "[ar:Sample Artist]\n",
                "plainLyrics": "Fallback plain lyric"
            },
            {
                "id": 2,
                "trackName": "Sample Track",
                "artistName": "Sample Artist",
                "duration": 181.0,
                "syncedLyrics": "[00:12.00]Real synced line"
            }
        ]
        """;
        using var doc = JsonDocument.Parse(json);
        var hit = LyricsService.PickSearchHit(doc.RootElement, 180);
        Assert.NotNull(hit);
        Assert.Equal("synced", hit.Kind);
        Assert.Equal("Real synced line", hit.Synced[0].Text);
    }

    [Fact]
    public void ParseLyrics_EqualTimestamps_PreservesOriginalOrder()
    {
        var linesInput = Enumerable.Range(1, 20)
            .Select(i => $"[00:10.00]Line {i:D2}")
            .ToArray();
        var lrc = string.Join("\n", linesInput);

        var parsed = LyricsService.ParseLyrics(lrc);
        Assert.Equal(20, parsed.Count);
        for (int i = 0; i < 20; i++)
            Assert.Equal($"Line {i + 1:D2}", parsed[i].Text);
    }

    [Fact]
    public void ParseRetryAfterSeconds_SupportsDeltaAndHttpDate()
    {
        var now = new System.DateTimeOffset(2026, 6, 1, 12, 0, 0, System.TimeSpan.Zero);

        var deltaHeader = new System.Net.Http.Headers.RetryConditionHeaderValue(System.TimeSpan.FromSeconds(12.2));
        Assert.Equal(13, LyricsService.ParseRetryAfterSeconds(deltaHeader, now));

        var dateHeader = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(42));
        Assert.Equal(42, LyricsService.ParseRetryAfterSeconds(dateHeader, now));

        var pastDateHeader = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(-10));
        Assert.Equal(1, LyricsService.ParseRetryAfterSeconds(pastDateHeader, now));

        Assert.Equal(1, LyricsService.ParseRetryAfterSeconds(null, now));
    }

    [Fact]
    public void Editor_RemovesCapturedKeyEvenIfCurrentTrackChanged()
    {
        var service = LyricsService.Instance;
        service.Reset();

        string songA_Track = "SongA_Rem_" + System.Guid.NewGuid();
        string songA_Artist = "ArtistA_Rem_" + System.Guid.NewGuid();
        string songA_Key = LyricsService.UserKey(songA_Track, songA_Artist, "");

        string songB_Track = "SongB_Rem_" + System.Guid.NewGuid();
        string songB_Artist = "ArtistB_Rem_" + System.Guid.NewGuid();
        string songB_Key = LyricsService.UserKey(songB_Track, songB_Artist, "");

        Assert.True(service.SaveUserLyrics("[00:10.00]Song A Lyrics", songA_Key));
        Assert.True(service.SaveUserLyrics("[00:20.00]Song B Lyrics", songB_Key));

        // Switch current track to Song B
        service.LastTrack = songB_Track;
        service.LastArtist = songB_Artist;
        service.LastAlbum = "";
        service.LastLengthSec = 200;

        // Remove Song A using captured key while Song B is playing
        service.RemoveUserLyrics(songA_Key);

        // Song B's user lyrics must remain intact
        Assert.True(service.HasUserLyrics);

        // Switch to Song A and verify its user lyrics were removed
        service.LastTrack = songA_Track;
        service.LastArtist = songA_Artist;
        Assert.False(service.HasUserLyrics);

        // Cleanup Song B
        service.RemoveUserLyrics(songB_Key);
    }

    [Fact]
    public void Request_WhenTrackIsAd_SetsStateToAd()
    {
        var service = LyricsService.Instance;
        service.Reset();
        try
        {
            service.Request("Advertisement", "Spotify", "", 30);
            Assert.Equal("ad", service.State);
            Assert.Null(service.SyncedLyrics);
            Assert.Equal("", service.PlainLyrics);
        }
        finally
        {
            service.Reset();
        }
    }

    [Fact]
    public void BuildLyricsDebounceKey_IncludesDurationSeconds()
    {
        string k0 = App.BuildLyricsDebounceKey("Song", "Artist", "Album", true, 0);
        string k215 = App.BuildLyricsDebounceKey("Song", "Artist", "Album", true, 215.2);
        string k215b = App.BuildLyricsDebounceKey("Song", "Artist", "Album", true, 215.4);

        Assert.NotEqual(k0, k215);
        Assert.Equal(k215, k215b);
    }
}
