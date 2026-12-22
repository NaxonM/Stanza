using System;
using System.Collections.Generic;
using System.ComponentModel;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

public class MediaServiceTests
{
    [Fact]
    public void ResolveTimelineAnchor_YearBelow2000_DefaultsToNow()
    {
        var defaultTime = new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fallbackNow = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);

        var anchor = MediaService.ResolveTimelineAnchor(defaultTime, fallbackNow);

        Assert.Equal(fallbackNow, anchor);
    }

    [Fact]
    public void ResolveTimelineAnchor_YearAbove2000_PreservesTime()
    {
        var validTime = new DateTime(2025, 5, 20, 10, 30, 0, DateTimeKind.Utc);
        var fallbackNow = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);

        var anchor = MediaService.ResolveTimelineAnchor(validTime, fallbackNow);

        Assert.Equal(validTime, anchor);
    }

    [Fact]
    public void ExtrapolatePosition_PlayingNormalRate_ExtrapolatesLinearly()
    {
        var anchor = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var now = anchor.AddSeconds(10);
        double lastPos = 30.0;
        double length = 200.0;

        double pos = MediaService.ExtrapolatePosition(lastPos, anchor, now, length, playing: true, playbackRate: 1.0);

        Assert.Equal(40.0, pos, precision: 3);
    }

    [Fact]
    public void ExtrapolatePosition_PlayingFasterRate_MultipliesDelta()
    {
        var anchor = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var now = anchor.AddSeconds(10);
        double lastPos = 30.0;
        double length = 200.0;

        // 1.5x speed: 10s delta -> 15s progress
        double pos = MediaService.ExtrapolatePosition(lastPos, anchor, now, length, playing: true, playbackRate: 1.5);

        Assert.Equal(45.0, pos, precision: 3);
    }

    [Fact]
    public void ExtrapolatePosition_PlayingSlowerRate_MultipliesDelta()
    {
        var anchor = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var now = anchor.AddSeconds(10);
        double lastPos = 30.0;
        double length = 200.0;

        // 0.5x speed: 10s delta -> 5s progress
        double pos = MediaService.ExtrapolatePosition(lastPos, anchor, now, length, playing: true, playbackRate: 0.5);

        Assert.Equal(35.0, pos, precision: 3);
    }

    [Fact]
    public void ExtrapolatePosition_ZeroRate_DefaultsToOne()
    {
        var anchor = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var now = anchor.AddSeconds(10);
        double lastPos = 30.0;
        double length = 200.0;

        double pos = MediaService.ExtrapolatePosition(lastPos, anchor, now, length, playing: true, playbackRate: 0.0);

        Assert.Equal(40.0, pos, precision: 3);
    }

    [Fact]
    public void ExtrapolatePosition_Paused_FreezesPosition()
    {
        var anchor = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var now = anchor.AddSeconds(20);
        double lastPos = 55.0;
        double length = 200.0;

        double pos = MediaService.ExtrapolatePosition(lastPos, anchor, now, length, playing: false, playbackRate: 1.0);

        Assert.Equal(55.0, pos, precision: 3);
    }

    [Fact]
    public void ExtrapolatePosition_ClampsToLength()
    {
        var anchor = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var now = anchor.AddSeconds(100);
        double lastPos = 180.0;
        double length = 200.0;

        double pos = MediaService.ExtrapolatePosition(lastPos, anchor, now, length, playing: true, playbackRate: 1.0);

        Assert.Equal(200.0, pos, precision: 3);
    }

    [Fact]
    public void ExtrapolatePosition_ClampsToZero()
    {
        var anchor = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var now = anchor.AddSeconds(10);
        double lastPos = -20.0;
        double length = 200.0;

        double pos = MediaService.ExtrapolatePosition(lastPos, anchor, now, length, playing: false, playbackRate: 1.0);

        Assert.Equal(0.0, pos, precision: 3);
    }

    [Fact]
    public void SetHelper_WhenValueChanges_RaisesEventAndReturnsTrue()
    {
        var service = new MediaService();
        var raisedEvents = new List<string>();
        service.PropertyChanged += (_, e) => { if (e.PropertyName != null) raisedEvents.Add(e.PropertyName); };

        string testField = "initial";
        bool changed = service.Set(ref testField, "updated", "TestProp");

        Assert.True(changed);
        Assert.Equal("updated", testField);
        Assert.Single(raisedEvents);
        Assert.Equal("TestProp", raisedEvents[0]);
    }

    [Fact]
    public void SetHelper_WhenValueUnchanged_DoesNotRaiseEventAndReturnsFalse()
    {
        var service = new MediaService();
        var raisedEvents = new List<string>();
        service.PropertyChanged += (_, e) => { if (e.PropertyName != null) raisedEvents.Add(e.PropertyName); };

        string testField = "same";
        bool changed = service.Set(ref testField, "same", "TestProp");

        Assert.False(changed);
        Assert.Equal("same", testField);
        Assert.Empty(raisedEvents);
    }

    [Fact]
    public void SessionWrap_Unhook_IsSafeWhenSessionNull()
    {
        var wrap = new MediaService.SessionWrap();
        // Should not throw
        wrap.Unhook();
        wrap.Unhook();
    }

    [Theory]
    [InlineData("Spotify.exe", "Spotify")]
    [InlineData("chrome.exe", "chrome")]
    [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", "Microsoft.ZuneMusic")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void ResolveIdentity_FormatsExpectedNames(string aumid, string expected)
    {
        var identity = MediaService.ResolveIdentity(aumid, null);
        Assert.Equal(expected, identity);
    }

    [Fact]
    public void RefreshCurrent_SafeInvocation_DoesNotLoopOrHang()
    {
        var service = new MediaService();
        service.RefreshCurrent();
    }

    [Fact]
    public void RefreshTimeline_SafeInvocation_DoesNotThrowOrHang()
    {
        var service = new MediaService();
        service.RefreshTimeline();
    }

    [Theory]
    [InlineData(-5.0, "0:00")]
    [InlineData(0.0, "0:00")]
    [InlineData(9.8, "0:09")]
    [InlineData(65.2, "1:05")]
    [InlineData(600.0, "10:00")]
    public void FormatTime_FormatsMinutesAndSeconds(double sec, string expected)
    {
        Assert.Equal(expected, MediaService.FormatTime(sec));
    }

    [Fact]
    public void ApplySessionState_TrackChangeOnSameSession_ResetsEstimatorAndLength()
    {
        var service = new MediaService();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var pb = new MediaService.PlaybackSnapshot(true, 1.0, true, true, true, false, false, 0, false);

        // Track 1 with a 180s timeline
        service.ApplySessionState(
            "Spotify", "Spotify.exe", sessionChanged: true, pb,
            new MediaService.MediaSnapshot("Song A", "Artist A", null, "Album A", false),
            new MediaService.TimelineData(TimeSpan.Zero, TimeSpan.FromSeconds(180), TimeSpan.FromSeconds(45), TimeSpan.Zero, TimeSpan.Zero, t0),
            t0);

        Assert.Equal("Song A", service.Track);
        Assert.Equal(180, service.Length);

        // Track 2 on the same session without a timeline: TrackKey must use new Track/Artist and reset Length to 0
        var t1 = t0.AddSeconds(30);
        service.ApplySessionState(
            "Spotify", "Spotify.exe", sessionChanged: false, pb,
            new MediaService.MediaSnapshot("Song B", "Artist B", null, "Album B", false),
            default,
            t1);

        Assert.Equal("Song B", service.Track);
        Assert.Equal("Artist B", service.Artist);
        Assert.Equal(0, service.Length);
        Assert.Equal(0, service.GetDaemonPosition(t1), precision: 3);
        Assert.Equal(5.0, service.GetDaemonPosition(t1.AddSeconds(5)), precision: 3);

        // Track 3 (still timeline-less) on same session resets elapsed estimator back to 0
        var t2 = t1.AddSeconds(25);
        service.ApplySessionState(
            "Spotify", "Spotify.exe", sessionChanged: false, pb,
            new MediaService.MediaSnapshot("Song C", "Artist C", null, "Album C", false),
            default,
            t2);

        Assert.Equal(0, service.GetDaemonPosition(t2), precision: 3);
        Assert.Equal(4.0, service.GetDaemonPosition(t2.AddSeconds(4)), precision: 3);
    }

    [Fact]
    public void ApplySessionState_TimelinelessPauseAndResume_FreezesAndRestoresWithoutSnapback()
    {
        var service = new MediaService();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var playingPb = new MediaService.PlaybackSnapshot(true, 1.5, true, true, false, false, false, 0, false);
        var pausedPb = playingPb with { Playing = false };
        var media = new MediaService.MediaSnapshot("Stream", "Host", null, null, false);

        service.ApplySessionState("Firefox", "308046B0AF4A39CB", true, playingPb, media, default, t0);
        Assert.Equal(15.0, service.GetDaemonPosition(t0.AddSeconds(10)), precision: 3);

        // Pause at t0 + 10s -> freezes at 15s
        var tPause = t0.AddSeconds(10);
        service.ApplySessionState("Firefox", "308046B0AF4A39CB", false, pausedPb, media, default, tPause);
        Assert.Equal(15.0, service.GetDaemonPosition(tPause), precision: 3);

        // Subsequent refresh while still paused 60s later must NOT advance _pausedPos
        var tStillPaused = tPause.AddSeconds(60);
        service.ApplySessionState("Firefox", "308046B0AF4A39CB", false, pausedPb, media, default, tStillPaused);
        Assert.Equal(15.0, service.GetDaemonPosition(tStillPaused), precision: 3);

        // Resume at tStillPaused -> restores _trackStartUtc from _pausedPos / rate and clears _pausedPos
        service.ApplySessionState("Firefox", "308046B0AF4A39CB", false, playingPb, media, default, tStillPaused);
        var tAfterResume = tStillPaused.AddSeconds(2);
        Assert.Equal(18.0, service.GetDaemonPosition(tAfterResume), precision: 3);

        // Follow-up refresh while playing must NOT snap _trackStartUtc backwards
        service.ApplySessionState("Firefox", "308046B0AF4A39CB", false, playingPb, media, default, tAfterResume);
        Assert.Equal(18.0, service.GetDaemonPosition(tAfterResume), precision: 3);
        Assert.Equal(21.0, service.GetDaemonPosition(tAfterResume.AddSeconds(2)), precision: 3);
    }

    [Fact]
    public void ApplySeekResult_Timelineless_RespectsRateAndPlayingState()
    {
        var service = new MediaService();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var playingPb = new MediaService.PlaybackSnapshot(true, 2.0, false, false, true, false, false, 0, false);
        var pausedPb = playingPb with { Playing = false };
        var media = new MediaService.MediaSnapshot("Video", "Channel", null, null, false);

        service.ApplySessionState("Firefox", "308046B0AF4A39CB", true, playingPb, media, default, t0);
        Assert.True(service.ApplySeekResult(ok: true, sameSession: true, target: 20, nowUtc: t0));
        Assert.Equal(24.0, service.GetDaemonPosition(t0.AddSeconds(2)), precision: 3);

        // Next refresh while playing must not snap back
        service.ApplySessionState("Firefox", "308046B0AF4A39CB", false, playingPb, media, default, t0.AddSeconds(2));
        Assert.Equal(24.0, service.GetDaemonPosition(t0.AddSeconds(2)), precision: 3);

        // Pause and seek while paused
        service.ApplySessionState("Firefox", "308046B0AF4A39CB", false, pausedPb, media, default, t0.AddSeconds(3));
        Assert.True(service.ApplySeekResult(ok: true, sameSession: true, target: 35, nowUtc: t0.AddSeconds(4)));
        Assert.Equal(35.0, service.GetDaemonPosition(t0.AddSeconds(20)), precision: 3);
    }

    [Fact]
    public void ApplySessionState_EmptyMediaAndZeroTimeline_ClearsPriorTrackState()
    {
        var service = new MediaService();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var playingPb = new MediaService.PlaybackSnapshot(true, 1.0, true, true, true, false, false, 0, false);

        service.ApplySessionState(
            "Spotify", "Spotify.exe", true, playingPb,
            new MediaService.MediaSnapshot("Prior Track", "Prior Artist", null, "Prior Album", false),
            new MediaService.TimelineData(TimeSpan.Zero, TimeSpan.FromSeconds(210), TimeSpan.FromSeconds(50), TimeSpan.Zero, TimeSpan.Zero, t0),
            t0);

        service.ApplySessionState(
            "Spotify", "Spotify.exe", false,
            playingPb with { Playing = false },
            default,
            default,
            t0.AddSeconds(5));

        Assert.Null(service.Track);
        Assert.Null(service.Artist);
        Assert.False(service.Playing);
        Assert.Equal(0, service.Length);
    }

    [Fact]
    public void ApplyTimelineData_ZeroedTimeline_DoesNotShiftAnchor()
    {
        var service = new MediaService();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var pb = new MediaService.PlaybackSnapshot(true, 1.0, true, true, true, false, false, 0, false);

        service.ApplySessionState(
            "Spotify", "Spotify.exe", true, pb,
            new MediaService.MediaSnapshot("Song", "Artist", null, null, false),
            new MediaService.TimelineData(TimeSpan.Zero, TimeSpan.FromSeconds(200), TimeSpan.FromSeconds(40), TimeSpan.Zero, TimeSpan.Zero, t0),
            t0);

        // Zeroed timeline update later must not shift _lastTimelineUpdate while keeping Length = 200
        service.ApplyTimelineData(default, t0.AddSeconds(25));

        var state = service.GetEstimatorStateForTest();
        Assert.Equal(200, service.Length);
        Assert.Equal(40, state.lastPositionSec);
        Assert.Equal(t0, state.lastTimelineUpdate);
    }

    [Fact]
    public void ApplySessionState_ResumeWithStaleLastUpdatedTime_ClampsAnchorToNow()
    {
        var service = new MediaService();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var playingPb = new MediaService.PlaybackSnapshot(true, 1.0, true, true, true, false, false, 0, false);
        var pausedPb = playingPb with { Playing = false };
        var media = new MediaService.MediaSnapshot("Song", "Artist", null, null, false);
        var tlAtPause = new MediaService.TimelineData(TimeSpan.Zero, TimeSpan.FromSeconds(200), TimeSpan.FromSeconds(60), TimeSpan.Zero, TimeSpan.Zero, t0);

        service.ApplySessionState("Spotify", "Spotify.exe", true, playingPb, media, tlAtPause, t0);
        service.ApplySessionState("Spotify", "Spotify.exe", false, pausedPb, media, tlAtPause, t0.AddSeconds(10));

        // Resume 60s later while player still reports stale LastUpdatedTime = t0
        var tResume = t0.AddSeconds(70);
        service.ApplySessionState("Spotify", "Spotify.exe", false, playingPb, media, tlAtPause, tResume);

        Assert.Equal(60.0, service.GetDaemonPosition(tResume), precision: 3);

        // Second refresh 1s later with the same stale LastUpdatedTime still clamps to now
        service.ApplySessionState("Spotify", "Spotify.exe", false, playingPb, media, tlAtPause, tResume.AddSeconds(1));
        Assert.Equal(60.0, service.GetDaemonPosition(tResume.AddSeconds(1)), precision: 3);

        // Once player bumps LastUpdatedTime past pause, normal anchor resumes
        var tFresh = tResume.AddSeconds(5);
        var tlFresh = tlAtPause with { Position = TimeSpan.FromSeconds(65), LastUpdatedUtc = tFresh };
        service.ApplySessionState("Spotify", "Spotify.exe", false, playingPb, media, tlFresh, tFresh);
        Assert.Equal(67.0, service.GetDaemonPosition(tFresh.AddSeconds(2)), precision: 3);
    }

    [Fact]
    public void ComputeTimelineMetrics_RespectsNonZeroStartTime()
    {
        var tl = new MediaService.TimelineData(
            StartTime: TimeSpan.FromSeconds(1000),
            EndTime: TimeSpan.FromSeconds(1200),
            Position: TimeSpan.FromSeconds(1050),
            MinSeekTime: TimeSpan.FromSeconds(1010),
            MaxSeekTime: TimeSpan.FromSeconds(1190),
            LastUpdatedUtc: DateTime.UtcNow);

        var (len, pos) = MediaService.ComputeTimelineMetrics(tl);

        Assert.Equal(200, len);
        Assert.Equal(50, pos);
    }

    [Theory]
    [InlineData(5, 1010, 10)]
    [InlineData(80, 1080, 80)]
    [InlineData(195, 1190, 190)]
    public void ComputeSeekTarget_OffsetsStartTimeAndClampsToMinMaxSeek(double reqSec, long expectedSec, double expectedRelSec)
    {
        var tl = new MediaService.TimelineData(
            StartTime: TimeSpan.FromSeconds(1000),
            EndTime: TimeSpan.FromSeconds(1200),
            Position: TimeSpan.FromSeconds(1050),
            MinSeekTime: TimeSpan.FromSeconds(1010),
            MaxSeekTime: TimeSpan.FromSeconds(1190),
            LastUpdatedUtc: DateTime.UtcNow);

        var (ticks, rel) = MediaService.ComputeSeekTarget(reqSec, 200, tl);

        Assert.Equal(expectedSec * TimeSpan.TicksPerSecond, ticks);
        Assert.Equal(expectedRelSec, rel);
    }

    [Fact]
    public void ApplySeekResult_WhenFailedOrSessionChanged_DoesNotMutateTimelineState()
    {
        var service = new MediaService();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var pb = new MediaService.PlaybackSnapshot(false, 1.0, true, true, true, false, false, 0, false);

        service.ApplySessionState(
            "Spotify", "Spotify.exe", true, pb,
            new MediaService.MediaSnapshot("Song", "Artist", null, null, false),
            new MediaService.TimelineData(TimeSpan.Zero, TimeSpan.FromSeconds(200), TimeSpan.FromSeconds(40), TimeSpan.Zero, TimeSpan.Zero, t0),
            t0);

        Assert.Equal(0.2, service.ProgressRatio, precision: 3);

        Assert.False(service.ApplySeekResult(ok: false, sameSession: true, target: 120, nowUtc: t0.AddSeconds(5)));
        Assert.False(service.ApplySeekResult(ok: true, sameSession: false, target: 120, nowUtc: t0.AddSeconds(5)));

        var state = service.GetEstimatorStateForTest();
        Assert.Equal(40, state.lastPositionSec);
        Assert.Equal(t0, state.lastTimelineUpdate);
        Assert.Equal(0.2, service.ProgressRatio, precision: 3);
    }

    [Fact]
    public void CanTogglePlayback_RespectsPlayAndPauseCapabilities()
    {
        var service = new MediaService();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var media = new MediaService.MediaSnapshot("Stream", "Artist", null, null, false);

        var playingNoPause = new MediaService.PlaybackSnapshot(
            true, 1.0, true, true, false, false, false, 0, false, CanPlay: true, CanPause: false);
        service.ApplySessionState("Radio", "Radio.exe", true, playingNoPause, media, default, t0);
        Assert.False(service.CanTogglePlayback);

        var pausedNoPlay = new MediaService.PlaybackSnapshot(
            false, 1.0, true, true, false, false, false, 0, false, CanPlay: false, CanPause: true);
        service.ApplySessionState("Radio", "Radio.exe", false, pausedNoPlay, media, default, t0.AddSeconds(5));
        Assert.False(service.CanTogglePlayback);

        var playingCanPause = playingNoPause with { CanPause = true };
        service.ApplySessionState("Radio", "Radio.exe", false, playingCanPause, media, default, t0.AddSeconds(10));
        Assert.True(service.CanTogglePlayback);
    }

    [Fact]
    public void SelectConfiguredSessionIndex_LastActivePrefersMostRecentPlayingSession()
    {
        var candidates = new[]
        {
            new MediaService.SessionCandidate("OlderPlayer", false, true, LastActivitySeq: 10),
            new MediaService.SessionCandidate("NewerPlayer", false, true, LastActivitySeq: 25),
        };

        int idx = MediaService.SelectConfiguredSessionIndex(candidates, "any", "", "OlderPlayer");
        Assert.Equal(1, idx);
    }

    [Fact]
    public void ResolveMediaSnapshot_WhenTransientFetchFailsOnSameSession_PreservesExistingMetadata()
    {
        var preserved = MediaService.ResolveMediaSnapshot(
            fetched: null,
            preserveExisting: true,
            prevTitle: "Current Song",
            prevArtist: "Current Artist",
            prevAlbum: "Current Album",
            hasPrevArtwork: true);

        Assert.Equal("Current Song", preserved.Title);
        Assert.Equal("Current Artist", preserved.Artist);
        Assert.Equal("Current Album", preserved.AlbumTitle);
        Assert.True(preserved.HasThumbnail);

        var cleared = MediaService.ResolveMediaSnapshot(
            fetched: null,
            preserveExisting: false,
            prevTitle: "Old Song",
            prevArtist: "Old Artist",
            prevAlbum: "Old Album",
            hasPrevArtwork: true);

        Assert.Null(cleared.Title);
        Assert.Null(cleared.Artist);
        Assert.False(cleared.HasThumbnail);
    }

    [Theory]
    [InlineData(unchecked((int)0x800706BA), true)] // RPC_S_SERVER_UNAVAILABLE
    [InlineData(unchecked((int)0x800706BE), true)] // RPC_S_CALL_FAILED
    [InlineData(unchecked((int)0x800706BF), true)] // RPC_S_CALL_FAILED_DNE
    [InlineData(unchecked((int)0x80010108), true)] // RPC_E_DISCONNECTED
    [InlineData(unchecked((int)0x80010007), true)] // RPC_E_SERVER_DIED_DNE
    [InlineData(unchecked((int)0x800401FD), true)] // CO_E_OBJNOTCONNECTED
    [InlineData(unchecked((int)0x80070005), false)] // E_ACCESSDENIED
    [InlineData(unchecked((int)0x80004005), false)] // E_FAIL
    public void IsRpcDisconnect_ClassifiesComHResults(int hresult, bool expected)
    {
        var ex = new System.Runtime.InteropServices.COMException("test", hresult);
        Assert.Equal(expected, MediaService.IsRpcDisconnect(ex));
    }

    [Fact]
    public void IsRpcDisconnect_DetectsDisposedAndWrappedExceptions()
    {
        Assert.True(MediaService.IsRpcDisconnect(new ObjectDisposedException("smtc")));
        Assert.True(MediaService.IsRpcDisconnect(new System.Runtime.InteropServices.InvalidComObjectException()));
        Assert.True(MediaService.IsRpcDisconnect(new InvalidOperationException("outer",
            new System.Runtime.InteropServices.COMException("inner", unchecked((int)0x800706BA)))));
        Assert.False(MediaService.IsRpcDisconnect(new TimeoutException("timeout")));
    }

    [Theory]
    [InlineData(false, false, 0, 1, false)]  // missing manager, within 5s cooldown
    [InlineData(false, false, 0, 5, true)]   // missing manager, cooldown elapsed
    [InlineData(true, true, 0, 4, false)]    // faulted manager, within 5s cooldown
    [InlineData(true, true, 0, 5, true)]     // faulted manager, cooldown elapsed
    [InlineData(true, false, 2, 60, false)]  // healthy manager, below empty threshold
    [InlineData(true, false, 3, 29, false)]  // empty polls, within 30s cooldown
    [InlineData(true, false, 3, 30, true)]   // empty polls, cooldown elapsed
    [InlineData(true, false, 0, 60, false)]  // healthy with active sessions
    public void ShouldReacquireManager_RespectsFaultAndCooldowns(
        bool hasManager, bool faulted, int emptyPolls, int secondsSinceLast, bool expected)
    {
        bool actual = MediaService.ShouldReacquireManager(
            hasManager,
            faulted,
            emptyPolls,
            TimeSpan.FromSeconds(secondsSinceLast),
            MediaService.EmptyManagerReacquireCooldown,
            MediaService.FailedManagerReacquireCooldown);
        Assert.Equal(expected, actual);
    }
}
