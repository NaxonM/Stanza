// language: C#, file: OnlineLyricsToggleTests.cs, runtime: .NET 9, target: Windows 10/11 x64
using Stanza.Models;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

[Collection("LyricsService")]
public class OnlineLyricsToggleTests
{
    [Fact]
    public void Request_WhenFetchLyricsOnlineFalse_MissingTrackSetsStateToNoneWithoutNetwork()
    {
        App.Config = new AppConfig { fetchLyricsOnline = false };

        var service = LyricsService.Instance;
        service.Reset();

        string uniqueTrack = "OfflineTestTrack_" + Guid.NewGuid();
        string uniqueArtist = "OfflineTestArtist_" + Guid.NewGuid();

        service.Request(uniqueTrack, uniqueArtist, "Album", 200);

        // When offline, missing cache/user map results in immediate "none" state
        Assert.Equal("none", service.State);
        Assert.Null(service.SyncedLyrics);
        Assert.Equal("", service.PlainLyrics);
    }

    [Fact]
    public void Request_WhenFetchLyricsOnlineFalse_UserLyricsStillWork()
    {
        App.Config = new AppConfig { fetchLyricsOnline = false };

        var service = LyricsService.Instance;
        service.Reset();

        string track = "OfflineUserTrack_" + Guid.NewGuid();
        string artist = "OfflineUserArtist_" + Guid.NewGuid();
        string lrc = "[00:10.00]Offline user line";

        // Set up the track context so SaveUserLyrics can bind to it
        service.Request(track, artist, "Album", 200);
        bool saved = service.SaveUserLyrics(lrc);
        Assert.True(saved);

        // Request again with fetchLyricsOnline = false
        service.Request(track, artist, "Album", 200);

        Assert.Equal("synced", service.State);
        Assert.NotNull(service.SyncedLyrics);
        Assert.Single(service.SyncedLyrics);
        Assert.Equal("Offline user line", service.SyncedLyrics[0].Text);

        // Cleanup
        service.RemoveUserLyrics();
    }
}
