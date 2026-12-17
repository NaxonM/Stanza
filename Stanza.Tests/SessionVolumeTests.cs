using System;
using System.Collections.Generic;
using System.Diagnostics;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

public class SessionVolumeTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public SessionVolumeTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
    }
    [Fact]
    public void ResolveProcessName_SixteenHexHash_ResolvesToFirefox()
    {
        var procs = new[] { "firefox", "explorer" };
        var resolved = SessionVolumeService.ResolveProcessName("308046B0AF4A39CB", procs);
        Assert.Equal("firefox", resolved);
    }

    [Fact]
    public void ResolveProcessName_SixteenHexHash_ResolvesToFirefoxEvenIfNotRunning()
    {
        var procs = new[] { "explorer" };
        var resolved = SessionVolumeService.ResolveProcessName("308046B0AF4A39CB", procs);
        Assert.Equal("firefox", resolved);
    }

    [Fact]
    public void ResolveProcessName_ProcessWithDot_ReturnsRealProcessName()
    {
        var procs = new[] { "Microsoft.Media.Player", "explorer" };
        var aumid = "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.Media.Player";
        var resolved = SessionVolumeService.ResolveProcessName(aumid, procs);
        Assert.Equal("Microsoft.Media.Player", resolved);
    }

    [Fact]
    public void ResolveProcessName_SpotifyAumid_ReturnsSpotify()
    {
        var procs = new[] { "Spotify", "svchost" };
        var aumid = "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify";
        var resolved = SessionVolumeService.ResolveProcessName(aumid, procs);
        Assert.Equal("Spotify", resolved);
    }

    [Fact]
    public void ResolveProcessName_Chrome_ReturnsChrome()
    {
        var procs = new[] { "chrome", "explorer" };
        var resolved = SessionVolumeService.ResolveProcessName("Chrome", procs);
        Assert.Equal("chrome", resolved);
    }

    [Fact]
    public void ResolveProcessName_Edge_ReturnsMsEdge()
    {
        var procs = new[] { "msedge", "explorer" };
        var resolved = SessionVolumeService.ResolveProcessName("MSEdge", procs);
        Assert.Equal("msedge", resolved);
    }

    [Fact]
    public void ResolveProcessName_SkipsGenericTokens()
    {
        // "windows", "microsoft", "exe", "app", "com" must be skipped
        var procs = new[] { "WindowsInternal.Shell", "AppService" };
        var aumid = "Microsoft.Windows.App.exe";
        var resolved = SessionVolumeService.ResolveProcessName(aumid, procs);
        Assert.Equal("", resolved);
    }

    [Fact]
    public void ResolveProcessName_ThreeCharToken_DoesNotMatchViaContains()
    {
        // Token "foo" (3 chars) should not match process "foobar" via contains if not starts-with
        // e.g. "barfoo"
        var procs = new[] { "barfoo" };
        var aumid = "MyApp.foo";
        var resolved = SessionVolumeService.ResolveProcessName(aumid, procs);
        Assert.Equal("", resolved);
    }

    [Fact]
    public void ResolveProcessName_FourOrMoreCharToken_MatchesViaContains()
    {
        var procs = new[] { "myplayerprocess" };
        var aumid = "Company.player";
        var resolved = SessionVolumeService.ResolveProcessName(aumid, procs);
        Assert.Equal("myplayerprocess", resolved);
    }

    [Fact]
    public void ResolveProcessName_SingleArg_CachesResult()
    {
        SessionVolumeService.ClearCaches();
        var aumid = "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify";
        var resolvedFirst = SessionVolumeService.ResolveProcessName(aumid);
        Assert.Equal("spotify", resolvedFirst, ignoreCase: true);

        // Second call should return from cache directly
        var resolvedSecond = SessionVolumeService.ResolveProcessName(aumid);
        Assert.Equal(resolvedFirst, resolvedSecond);
    }

    [Fact]
    public void Live_SessionState_ExecutesWithoutError()
    {
        var (canControl, vol, muted) = SessionVolumeService.Instance.GetState("Spotify");
        _output.WriteLine($"Spotify: canControl={canControl} vol={vol} muted={muted}");
        Assert.True(vol >= 0 && vol <= 1.0);
    }

    [Theory]
    [InlineData("", 0.5, "none")]
    [InlineData("spotify", 0.0, "muted")]
    [InlineData("spotify", 0.0005, "muted")]
    [InlineData("spotify", 0.2, "low")]
    [InlineData("spotify", 0.5, "medium")]
    [InlineData("spotify", 0.9, "high")]
    public void VolumeGlyph_MapsLevelsCorrectly(string proc, double vol, string expected)
    {
        Assert.Equal(expected, SessionVolumeService.VolumeGlyph(proc, vol));
    }

    [Fact]
    public void PidCache_ExpiresAndRejectsPidReuse()
    {
        SessionVolumeService.ClearCaches();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        SessionVolumeService.CachePidName(1234, "sessA", "vlc", t0, startTimeTicks: 1000);

        Assert.True(SessionVolumeService.TryGetCachedPidName(1234, "sessA", t0.AddSeconds(5), 1000, out var name));
        Assert.Equal("vlc", name);

        // Different session instance on same PID misses immediately
        Assert.False(SessionVolumeService.TryGetCachedPidName(1234, "sessB", t0.AddSeconds(1), 1000, out _));

        // Different StartTime on same PID+session invalidates entry
        Assert.False(SessionVolumeService.TryGetCachedPidName(1234, "sessA", t0.AddSeconds(1), 2000, out _));

        // Expired TTL misses
        SessionVolumeService.CachePidName(1234, "sessA", "vlc", t0, startTimeTicks: 1000);
        Assert.False(SessionVolumeService.TryGetCachedPidName(1234, "sessA", t0.AddSeconds(11), 1000, out _));

        // Fallback (no instId) has shorter 2s TTL
        SessionVolumeService.CachePidName(5678, null, "mpv", t0, startTimeTicks: 0);
        Assert.True(SessionVolumeService.TryGetCachedPidName(5678, null, t0.AddSeconds(1), null, out var fb));
        Assert.Equal("mpv", fb);
        Assert.False(SessionVolumeService.TryGetCachedPidName(5678, null, t0.AddSeconds(3), null, out _));
    }

    [Fact]
    public void ResolveProcessName_StartsWithRejectsShortAndGenericProcNames()
    {
        var procs = new[] { "", "a", "sv", "app", "com", "exe" };
        Assert.Equal("", SessionVolumeService.ResolveProcessName("AppleMusic", procs));
        Assert.Equal("", SessionVolumeService.ResolveProcessName("CustomPlayer.exe", procs));
    }

    [Fact]
    public void ResolveProcessName_WeakMatchesAreNotCachedPermanently()
    {
        SessionVolumeService.ClearCaches();
        using var cur = Process.GetCurrentProcess();
        var procName = cur.ProcessName;

        // Strong exact match IS cached
        var strong = SessionVolumeService.ResolveProcessName(procName);
        Assert.Equal(procName, strong, ignoreCase: true);
        Assert.True(SessionVolumeService.TryGetCachedResolvedAumid(procName, out var cachedStrong));
        Assert.Equal(strong, cachedStrong);

        // Weak StartsWith match against current process must NOT be permanently cached
        if (procName.Length >= 3)
        {
            var weakAumid = procName + "WeakSuffixForTest";
            var weak = SessionVolumeService.ResolveProcessName(weakAumid);
            Assert.Equal(procName, weak, ignoreCase: true);
            Assert.False(SessionVolumeService.TryGetCachedResolvedAumid(weakAumid, out _));
        }
    }

    [Theory]
    [InlineData(@"C:\Program Files\VideoLAN\VLC\vlc.exe", new[] { "vlc", "explorer" }, "vlc")]
    [InlineData(@"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\mpv.exe", new[] { "mpv", "explorer" }, "mpv")]
    [InlineData("C:/opt/mpv/mpv-x86_64", new[] { "mpv", "explorer" }, "mpv")]
    [InlineData("VideoLAN.VLC", new[] { "vlc64" }, "vlc64")]
    public void ResolveProcessName_PathAndGuidAumids_ResolveThreeCharPlayers(string aumid, string[] procs, string expected)
    {
        Assert.Equal(expected, SessionVolumeService.ResolveProcessName(aumid, procs));
    }

    [Fact]
    public void SplitSegments_SplitsOnAnyNonAlphanumeric()
    {
        var segments = SessionVolumeService.SplitSegments(@"{1AC}\VideoLAN/VLC:vlc.exe");
        Assert.Equal(new[] { "1AC", "VideoLAN", "VLC", "vlc", "exe" }, segments);
    }

    [Fact]
    public void IsDuplicateDevice_DeduplicatesByReferenceAndId()
    {
        var devA = new object();
        var devB = new object();

        Assert.True(SessionVolumeService.IsDuplicateDevice(devA, devA, "", ""));
        Assert.True(SessionVolumeService.IsDuplicateDevice(devB, devA, "DEV-1", "dev-1"));
        Assert.False(SessionVolumeService.IsDuplicateDevice(devB, devA, "", ""));
        Assert.False(SessionVolumeService.IsDuplicateDevice(devB, devA, "dev-2", "dev-1"));
    }

    private sealed class FakeSimpleAudioVolume : SessionVolumeService.ISimpleAudioVolume
    {
        public float Level;
        public bool MuteState;
        public int SetMasterVolumeCalls;
        public int SetMuteCalls;

        public FakeSimpleAudioVolume(float level, bool muted)
        {
            Level = level;
            MuteState = muted;
        }

        public int SetMasterVolume(float level, IntPtr ctx)
        {
            Level = level;
            SetMasterVolumeCalls++;
            return 0;
        }

        public int GetMasterVolume(out float level)
        {
            level = Level;
            return 0;
        }

        public int SetMute(bool mute, IntPtr ctx)
        {
            MuteState = mute;
            SetMuteCalls++;
            return 0;
        }

        public int GetMute(out bool mute)
        {
            mute = MuteState;
            return 0;
        }
    }

    [Fact]
    public void ApplyToggleMute_ExternallyMutedSession_PreservesExistingVolume()
    {
        var fakeVol = new FakeSimpleAudioVolume(0.85f, muted: true);
        var sessions = new[]
        {
            new SessionVolumeService.AudioSessionInfo
            {
                Pid = 100,
                ProcessName = "spotify",
                Volume = 0.85f,
                Muted = true,
                State = 0,
                Vol = fakeVol
            }
        };
        var remembered = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        SessionVolumeService.ApplyToggleMute(sessions, "spotify", currentVolume: 0, remembered);

        Assert.False(fakeVol.MuteState);
        Assert.Equal(1, fakeVol.SetMuteCalls);
        Assert.Equal(0, fakeVol.SetMasterVolumeCalls);
        Assert.Equal(0.85f, fakeVol.Level, precision: 3);
    }

    [Fact]
    public void ApplyToggleMute_ZeroVolumeSession_RestoresDefaultHalfAndClearsRememberedAfterUnmute()
    {
        var fakeVol = new FakeSimpleAudioVolume(0.0f, muted: true);
        var sessions = new[]
        {
            new SessionVolumeService.AudioSessionInfo
            {
                Pid = 101,
                ProcessName = "spotify",
                Volume = 0.0f,
                Muted = true,
                State = 0,
                Vol = fakeVol
            }
        };
        var remembered = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        // Zero-volume unmute with no remembered value falls back to 0.5
        SessionVolumeService.ApplyToggleMute(sessions, "spotify", currentVolume: 0, remembered);
        Assert.False(fakeVol.MuteState);
        Assert.Equal(0.5f, fakeVol.Level, precision: 3);

        // Mute from 0.72 -> records 0.72 and zeroes/mutes
        fakeVol.Level = 0.72f;
        sessions[0].Volume = 0.72f;
        sessions[0].Muted = false;
        SessionVolumeService.ApplyToggleMute(sessions, "spotify", currentVolume: 0.72, remembered);
        Assert.True(fakeVol.MuteState);
        Assert.Equal(0.0f, fakeVol.Level, precision: 3);

        // Unmute restores 0.72 and clears remembered dictionary so later external mute at 0.90 is preserved
        sessions[0].Volume = 0.0f;
        sessions[0].Muted = true;
        SessionVolumeService.ApplyToggleMute(sessions, "spotify", currentVolume: 0, remembered);
        Assert.False(fakeVol.MuteState);
        Assert.Equal(0.72f, fakeVol.Level, precision: 3);
        Assert.Empty(remembered);
    }

    [Fact]
    public void SelectPreferredSession_PrefersActiveOverInactiveAndSkipsExpired()
    {
        var sessions = new[]
        {
            new SessionVolumeService.AudioSessionInfo
            {
                Pid = 1,
                ProcessName = "firefox",
                Volume = 0.20f,
                State = SessionVolumeService.AudioSessionStateInactive,
            },
            new SessionVolumeService.AudioSessionInfo
            {
                Pid = 2,
                ProcessName = "firefox",
                Volume = 0.95f,
                State = SessionVolumeService.AudioSessionStateExpired,
            },
            new SessionVolumeService.AudioSessionInfo
            {
                Pid = 3,
                ProcessName = "firefox",
                Volume = 0.75f,
                State = SessionVolumeService.AudioSessionStateActive,
            },
        };

        var chosen = SessionVolumeService.SelectPreferredSession(sessions, "firefox");
        Assert.NotNull(chosen);
        Assert.Equal(3u, chosen!.Pid);
        Assert.Equal(0.75f, chosen.Volume, precision: 3);

        var onlyExpired = new[] { sessions[1] };
        Assert.Null(SessionVolumeService.SelectPreferredSession(onlyExpired, "firefox"));
    }
}
