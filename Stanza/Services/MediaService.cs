// language: C#, file: Services/MediaService.cs, runtime: .NET 9, target: Windows 10/11 x64
// Port of PlayerModel.qml: Windows SMTC (GlobalSystemMediaTransportControls*) replaces MPRIS.
// Follow-mode selection (pin / preferSpotify / any) is a 1:1 port of selectConfiguredPlayer(),
// minus the Plasma multiplexer row (Windows has none; "any" = playing > last-active > first).
// Commands map: PlayPause->TryPlay/TryPause, Next/Prev->TrySkipNext/Previous, seek->TryChangePlayback
// PositionAsync, shuffle->TryChangeShuffleEnabledAsync, loop->TryChangeAutoRepeatModeAsync.
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Stanza.Models;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Stanza.Services;

public class MediaService : INotifyPropertyChanged
{
    public static MediaService Instance { get; } = new();

    private Dispatcher _dispatcher;
    private GlobalSystemMediaTransportControlsSessionManager _manager;
    private Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, SessionsChangedEventArgs> _sessionsChangedHandler;
    private readonly List<SessionWrap> _sessions = new();
    private DispatcherTimer _tick;                  // 250ms position cadence (main.qml Timer)
    private DispatcherTimer _smtcWatchTimer;        // 5s fallback re-poll & manager recovery
    private bool _stopped;
    private bool _managerAcquiring;
    private bool _managerFaulted;
    private int _consecutiveEmptyPolls;
    private DateTime _lastManagerAcquireUtc = DateTime.MinValue;
    private string _lastActiveIdentity = "";
    private long _activityCounter;
    private int _artKey = 0;                        // cheap change detector for artwork

    public static readonly TimeSpan SmtcPollInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan EmptyManagerReacquireCooldown = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FailedManagerReacquireCooldown = TimeSpan.FromSeconds(5);
    public const int EmptyPollsBeforeReacquire = 3;

    // Coalescing refresh task runner
    private readonly object _refreshLock = new();
    private bool _refreshRunning;
    private bool _refreshPending;
    private bool _pendingForceArt;
    private long _refreshCallCount;
    public long RefreshCallCount => Interlocked.Read(ref _refreshCallCount);

    // ── bound state (matches PlayerModel.qml property surface) ──────────────
    private string _identity;
    public string Identity { get => _identity; private set => Set(ref _identity, value); }

    private string _track;
    public string Track { get => _track; private set => Set(ref _track, value); }

    private string _artist;
    public string Artist { get => _artist; private set => Set(ref _artist, value); }

    private string _album;
    public string Album { get => _album; private set => Set(ref _album, value); }

    private double _length;
    public double Length { get => _length; private set => Set(ref _length, value); }         // seconds
    public double EffectiveLength => Length > 1 ? Length : LyricsService.Instance.EstimatedDuration;

    private bool _playing;
    public bool Playing { get => _playing; private set => Set(ref _playing, value); }

    private bool _ready;
    public bool Ready { get => _ready; private set => Set(ref _ready, value); }

    public System.Windows.Media.ImageSource Artwork { get; private set; }

    private bool _canGoNext;
    public bool CanGoNext { get => _canGoNext; private set => Set(ref _canGoNext, value); }

    private bool _canGoPrevious;
    public bool CanGoPrevious { get => _canGoPrevious; private set => Set(ref _canGoPrevious, value); }

    private bool _canPlay = true;
    public bool CanPlay { get => _canPlay; private set => Set(ref _canPlay, value); }

    private bool _canPause = true;
    public bool CanPause { get => _canPause; private set => Set(ref _canPause, value); }

    public bool CanTogglePlayback => Ready && (Playing ? CanPause : CanPlay);

    private bool _canSeek;
    public bool CanSeek { get => _canSeek; private set => Set(ref _canSeek, value); }

    private bool _canControl;
    public bool CanControl { get => _canControl; private set => Set(ref _canControl, value); }

    private bool _canRaise = true;
    public bool CanRaise { get => _canRaise; private set => Set(ref _canRaise, value); }

    private bool _shuffle;
    public bool Shuffle { get => _shuffle; private set => Set(ref _shuffle, value); }

    private int _loopStatus;
    public int LoopStatus { get => _loopStatus; private set => Set(ref _loopStatus, value); }        // 0 none, 1 track, 2 playlist

    private bool _canShuffle;
    public bool CanShuffle { get => _canShuffle; private set => Set(ref _canShuffle, value); }

    private bool _canLoop;
    public bool CanLoop { get => _canLoop; private set => Set(ref _canLoop, value); }

    public List<string> Identities { get; private set; } = new();
    public string CurrentAumid { get; private set; } = "";

    private string _currentProcessName = "";
    public string CurrentProcessName { get => _currentProcessName; private set => Set(ref _currentProcessName, value); }

    // ── position extrapolation (getDaemonPosition) ───────────────────────────
    private double _lastPositionSec;
    private DateTime _lastTimelineUpdate = DateTime.MinValue;
    private double _playbackRate = 1.0;
    public double ProgressRatio { get; private set; }

    // Fallback for sessions that expose no timeline (Firefox, some browsers):
    // estimate position from when the track was first seen playing.
    private string _trackKey = "";
    private DateTime _trackStartUtc = DateTime.MinValue;
    private double _pausedPos;
    private DateTime _pausedAtUtc = DateTime.MinValue;

    private static readonly TimeSpan WinRtTimeout = TimeSpan.FromSeconds(5);

    public readonly record struct TimelineData(
        TimeSpan StartTime,
        TimeSpan EndTime,
        TimeSpan Position,
        TimeSpan MinSeekTime,
        TimeSpan MaxSeekTime,
        DateTime LastUpdatedUtc);

    public readonly record struct PlaybackSnapshot(
        bool Playing,
        double PlaybackRate,
        bool CanGoNext,
        bool CanGoPrevious,
        bool CanSeek,
        bool IsShuffleActive,
        bool CanShuffle,
        int LoopStatus,
        bool CanLoop,
        bool CanPlay = true,
        bool CanPause = true);

    public readonly record struct MediaSnapshot(
        string Title,
        string Artist,
        string Subtitle,
        string AlbumTitle,
        bool HasThumbnail);

    public static string BuildTrackKey(string track, string artist, string aumid) =>
        $"{track}|{artist}|{aumid}".ToLowerInvariant();

    public static (double lengthSec, double positionSec) ComputeTimelineMetrics(TimelineData tl)
    {
        if (tl.EndTime > tl.StartTime)
        {
            double len = (tl.EndTime - tl.StartTime).TotalSeconds;
            double pos = Math.Max(0, Math.Min(len, (tl.Position - tl.StartTime).TotalSeconds));
            return (len, pos);
        }

        double rawPos = tl.Position > TimeSpan.Zero ? tl.Position.TotalSeconds : 0;
        return (0, rawPos);
    }

    public static (long ticks, double relativeTargetSec) ComputeSeekTarget(
        double positionSec, double fallbackLengthSec, TimelineData tl)
    {
        double effectiveLen = tl.EndTime > tl.StartTime
            ? (tl.EndTime - tl.StartTime).TotalSeconds
            : fallbackLengthSec;
        double target = effectiveLen > 0
            ? Math.Max(0, Math.Min(effectiveLen, Math.Round(positionSec)))
            : Math.Max(0, Math.Round(positionSec));

        TimeSpan start = tl.EndTime > tl.StartTime ? tl.StartTime : TimeSpan.Zero;
        TimeSpan absoluteSeek = start + TimeSpan.FromSeconds(target);

        if (tl.MaxSeekTime > tl.MinSeekTime)
        {
            if (absoluteSeek < tl.MinSeekTime) absoluteSeek = tl.MinSeekTime;
            if (absoluteSeek > tl.MaxSeekTime) absoluteSeek = tl.MaxSeekTime;
            target = Math.Max(0, (absoluteSeek - start).TotalSeconds);
            if (effectiveLen > 0) target = Math.Min(effectiveLen, target);
        }

        return (absoluteSeek.Ticks, target);
    }

    private static TimelineData ReadTimelineData(GlobalSystemMediaTransportControlsSessionTimelineProperties tl)
    {
        if (tl == null) return default;
        DateTime updatedUtc = DateTime.MinValue;
        try { updatedUtc = tl.LastUpdatedTime.UtcDateTime; } catch { }
        return new TimelineData(
            tl.StartTime,
            tl.EndTime,
            tl.Position,
            tl.MinSeekTime,
            tl.MaxSeekTime,
            updatedUtc);
    }

    private DateTime ComputeAnchorTime(DateTime lastUpdatedUtc, DateTime nowUtc, bool playing)
    {
        DateTime anchorTime;
        try
        {
            anchorTime = ResolveTimelineAnchor(lastUpdatedUtc, nowUtc);
        }
        catch
        {
            anchorTime = nowUtc;
        }

        if (playing && _pausedAtUtc != DateTime.MinValue)
        {
            if (anchorTime <= _pausedAtUtc)
                anchorTime = nowUtc;
            else
                _pausedAtUtc = DateTime.MinValue;
        }

        return anchorTime;
    }

    public static DateTime ResolveTimelineAnchor(DateTime lastUpdatedUtc, DateTime fallbackNowUtc)
    {
        return lastUpdatedUtc.Year < 2000 ? fallbackNowUtc : lastUpdatedUtc;
    }

    public static double ExtrapolatePosition(double lastPositionSec, DateTime lastTimelineUpdate, DateTime nowUtc, double length, bool playing, double playbackRate)
    {
        if (length <= 0) return lastPositionSec;
        double rate = playbackRate != 0 ? playbackRate : 1.0;
        double delta = (nowUtc - lastTimelineUpdate).TotalSeconds * rate;
        double pos = lastPositionSec + (playing ? delta : 0);
        if (pos < 0) pos = 0;
        if (pos > length) pos = length;
        return pos;
    }

    public double GetDaemonPosition() => GetDaemonPosition(DateTime.UtcNow);

    public double GetDaemonPosition(DateTime nowUtc)
    {
        if (!Ready) return 0;
        double rate = _playbackRate != 0 ? _playbackRate : 1.0;
        if (Length <= 0)
        {
            // No timeline: estimate from track start; freeze while paused.
            if (Playing && _trackStartUtc != DateTime.MinValue)
                return Math.Max(0, (nowUtc - _trackStartUtc).TotalSeconds * rate);
            return Math.Max(0, _pausedPos);
        }
        return ExtrapolatePosition(_lastPositionSec, _lastTimelineUpdate, nowUtc, Length, Playing, _playbackRate);
    }

    public static string FormatTime(double seconds)
    {
        var sec = Math.Max(0, (int)Math.Floor(seconds));
        return $"{sec / 60}:{(sec % 60):00}";
    }

    public event PropertyChangedEventHandler PropertyChanged;

    public bool Set<T>(ref T field, T value, [CallerMemberName] string name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private void Raise(params string[] names)
    {
        foreach (var n in names)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public void Start()
    {
        _stopped = false;
        _dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _tick?.Stop();
        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _tick.Tick += (_, _) => RefreshPosition();
        _smtcWatchTimer?.Stop();
        _smtcWatchTimer = new DispatcherTimer { Interval = SmtcPollInterval };
        _smtcWatchTimer.Tick += (_, _) => OnSmtcWatchTick();
        _smtcWatchTimer.Start();
        _ = ReacquireManagerAsync(force: true);
    }

    public void Stop()
    {
        _stopped = true;
        _smtcWatchTimer?.Stop();
        _smtcWatchTimer = null;
        _tick?.Stop();
        _tick = null;
        DetachManager();
    }

    public static bool IsRpcDisconnect(Exception ex)
    {
        while (ex != null)
        {
            if (ex is ObjectDisposedException or System.Runtime.InteropServices.InvalidComObjectException)
                return true;
            if (ex is System.Runtime.InteropServices.COMException com)
            {
                // RPC_S_SERVER_UNAVAILABLE, RPC_S_CALL_FAILED, RPC_S_CALL_FAILED_DNE,
                // RPC_E_DISCONNECTED, RPC_E_SERVER_DIED_DNE, CO_E_OBJNOTCONNECTED
                uint hr = unchecked((uint)com.HResult);
                if (hr is 0x800706BA or 0x800706BE or 0x800706BF or 0x80010108 or 0x80010007 or 0x800401FD)
                    return true;
            }
            ex = ex.InnerException;
        }
        return false;
    }

    public static bool ShouldReacquireManager(
        bool hasManager,
        bool faulted,
        int consecutiveEmptyPolls,
        TimeSpan sinceLastAcquire,
        TimeSpan emptyReacquireCooldown,
        TimeSpan failedReacquireCooldown)
    {
        if (!hasManager || faulted)
            return sinceLastAcquire >= failedReacquireCooldown;
        if (consecutiveEmptyPolls >= EmptyPollsBeforeReacquire)
            return sinceLastAcquire >= emptyReacquireCooldown;
        return false;
    }

    private void OnSmtcWatchTick()
    {
        if (_stopped) return;
        var sinceLast = _lastManagerAcquireUtc == DateTime.MinValue
            ? TimeSpan.MaxValue
            : DateTime.UtcNow - _lastManagerAcquireUtc;

        if (ShouldReacquireManager(
                _manager != null,
                _managerFaulted,
                _consecutiveEmptyPolls,
                sinceLast,
                EmptyManagerReacquireCooldown,
                FailedManagerReacquireCooldown))
        {
            _ = ReacquireManagerAsync(force: _manager == null || _managerFaulted);
            return;
        }

        if (_manager != null && !_managerAcquiring)
            ReloadSessions();
    }

    private void DetachManager()
    {
        var old = _manager;
        var handler = _sessionsChangedHandler;
        _manager = null;
        _sessionsChangedHandler = null;
        if (old != null && handler != null)
        {
            try { old.SessionsChanged -= handler; }
            catch (Exception ex) { Logger.Log($"Unhook SessionsChanged failed: {ex.Message}"); }
        }
    }

    private void MarkManagerFaulted(string context, Exception ex)
    {
        Logger.Log($"SMTC manager disconnect in {context}: {ex.Message}");
        _managerFaulted = true;
        _ = ReacquireManagerAsync(force: true);
    }

    private async Task ReacquireManagerAsync(bool force)
    {
        if (_stopped || _managerAcquiring) return;
        _managerAcquiring = true;
        _lastManagerAcquireUtc = DateTime.UtcNow;

        bool hadManager = _manager != null;
        bool wasFaulted = _managerFaulted;
        try
        {
            var mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
                .AsTask().WaitAsync(WinRtTimeout);
            if (_stopped) return;

            if (mgr == null)
            {
                if (hadManager || wasFaulted)
                    Logger.Log("MediaService.ReacquireManagerAsync returned null");
                DetachManager();
                _managerFaulted = false;
                return;
            }

            if (!force && ReferenceEquals(_manager, mgr) && !_managerFaulted)
            {
                ReloadSessions();
                return;
            }

            DetachManager();
            _manager = mgr;
            _managerFaulted = false;
            _sessionsChangedHandler = (_, _) => Post(ReloadSessions);
            try { mgr.SessionsChanged += _sessionsChangedHandler; }
            catch (Exception ex)
            {
                Logger.Log($"Hook SessionsChanged failed: {ex.Message}");
                _managerFaulted = true;
            }

            if (hadManager && wasFaulted)
                Logger.Log("MediaService re-acquired SMTC session manager after disconnect");

            ReloadSessions();
        }
        catch (Exception ex)
        {
            if (force || wasFaulted)
                Logger.Log($"MediaService.ReacquireManagerAsync failed: {ex.Message}");
            if (force)
                DetachManager();
            _managerFaulted = false;
        }
        finally
        {
            _managerAcquiring = false;
        }
    }

    private void Post(Action a)
    {
        if (_dispatcher == null || _dispatcher.CheckAccess())
            a();
        else
            _dispatcher.BeginInvoke(a);
    }

    // ── session plumbing ─────────────────────────────────────────────────────
    public sealed class SessionWrap
    {
        public GlobalSystemMediaTransportControlsSession S;
        public string Identity = "";
        public string Aumid = "";
        public bool IsSpotify;
        public long LastActivitySeq;

        private Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> _mediaPropsHandler;
        private Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> _playbackInfoHandler;
        private Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, TimelinePropertiesChangedEventArgs> _timelinePropsHandler;

        public void Hook(MediaService owner, Action onAny)
        {
            Unhook();
            if (S == null) return;
            void RecordIfPlayingAndRefresh()
            {
                try
                {
                    if (S?.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        LastActivitySeq = System.Threading.Interlocked.Increment(ref owner._activityCounter);
                        if (!string.IsNullOrEmpty(Identity))
                            owner._lastActiveIdentity = Identity;
                    }
                }
                catch { }
                onAny();
            }
            _mediaPropsHandler = (_, _) => owner.Post(RecordIfPlayingAndRefresh);
            _playbackInfoHandler = (_, _) => owner.Post(RecordIfPlayingAndRefresh);
            _timelinePropsHandler = (_, _) => owner.Post(() =>
            {
                if (ReferenceEquals(this, owner._current))
                    owner.RefreshTimeline();
            });

            try { S.MediaPropertiesChanged += _mediaPropsHandler; }
            catch (Exception ex) { Logger.Log($"Hook MediaPropertiesChanged failed: {ex.Message}"); }

            try { S.PlaybackInfoChanged += _playbackInfoHandler; }
            catch (Exception ex) { Logger.Log($"Hook PlaybackInfoChanged failed: {ex.Message}"); }

            try { S.TimelinePropertiesChanged += _timelinePropsHandler; }
            catch (Exception ex) { Logger.Log($"Hook TimelinePropertiesChanged failed: {ex.Message}"); }
        }

        public void Unhook()
        {
            if (S != null)
            {
                if (_mediaPropsHandler != null)
                {
                    try { S.MediaPropertiesChanged -= _mediaPropsHandler; }
                    catch (Exception ex) { Logger.Log($"Unhook MediaPropertiesChanged failed: {ex.Message}"); }
                }
                if (_playbackInfoHandler != null)
                {
                    try { S.PlaybackInfoChanged -= _playbackInfoHandler; }
                    catch (Exception ex) { Logger.Log($"Unhook PlaybackInfoChanged failed: {ex.Message}"); }
                }
                if (_timelinePropsHandler != null)
                {
                    try { S.TimelinePropertiesChanged -= _timelinePropsHandler; }
                    catch (Exception ex) { Logger.Log($"Unhook TimelinePropertiesChanged failed: {ex.Message}"); }
                }
            }
            _mediaPropsHandler = null;
            _playbackInfoHandler = null;
            _timelinePropsHandler = null;
        }
    }

    private void ReloadSessions()
    {
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> currentSessions;
        try
        {
            currentSessions = _manager?.GetSessions() ?? Array.Empty<GlobalSystemMediaTransportControlsSession>();
        }
        catch (Exception ex)
        {
            if (IsRpcDisconnect(ex))
                MarkManagerFaulted(nameof(ReloadSessions), ex);
            else
                Logger.Log($"GetSessions failed: {ex.Message}");
            currentSessions = Array.Empty<GlobalSystemMediaTransportControlsSession>();
        }

        if (currentSessions.Count == 0)
            _consecutiveEmptyPolls++;
        else
            _consecutiveEmptyPolls = 0;

        var toUnhook = new List<SessionWrap>();
        lock (_sessions)
        {
            var newWrappers = new List<SessionWrap>();
            var remainingOld = new List<SessionWrap>(_sessions);

            foreach (var s in currentSessions)
            {
                var aumid = s.SourceAppUserModelId ?? "";
                var existingIdx = remainingOld.FindIndex(w => string.Equals(w.Aumid, aumid, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    var existing = remainingOld[existingIdx];
                    remainingOld.RemoveAt(existingIdx);
                    if (existing.S != s)
                    {
                        existing.Unhook();
                        existing.S = s;
                        existing.Identity = ResolveIdentity(existing.Aumid, s);
                        existing.IsSpotify = IsSpotify(existing.Aumid, existing.Identity);
                        existing.Hook(this, () => RefreshCurrent());
                    }
                    newWrappers.Add(existing);
                }
                else
                {
                    var w = new SessionWrap { S = s, Aumid = aumid };
                    w.Identity = ResolveIdentity(w.Aumid, s);
                    w.IsSpotify = IsSpotify(w.Aumid, w.Identity);
                    try
                    {
                        if (s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        {
                            w.LastActivitySeq = System.Threading.Interlocked.Increment(ref _activityCounter);
                            if (!string.IsNullOrEmpty(w.Identity))
                                _lastActiveIdentity = w.Identity;
                        }
                    }
                    catch { }
                    w.Hook(this, () => RefreshCurrent());
                    newWrappers.Add(w);
                }
            }

            toUnhook.AddRange(remainingOld);
            _sessions.Clear();
            _sessions.AddRange(newWrappers);
        }

        foreach (var old in toUnhook)
        {
            old.Unhook();
        }

        RefreshCurrent();
        RefreshIdentities();
    }

    public static string ResolveIdentity(string aumid, GlobalSystemMediaTransportControlsSession s)
    {
        // Sessions expose no DisplayName (verified: only SourceAppUserModelId on 22621),
        // so the friendly name is derived from the AUMID.
        if (string.IsNullOrWhiteSpace(aumid)) return "";
        var baseId = aumid.Split('!')[0];
        if (baseId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            baseId = baseId[..^4];
        // packaged: "Microsoft.ZuneMusic_8wekyb3d8bbwe" -> "ZuneMusic"
        var us = baseId.LastIndexOf('_');
        if (us > 0 && baseId.Length - us > 12)   // long suffix = package family hash
        {
            var last = baseId[(us + 1)..];
            if (last.All(c => char.IsLetterOrDigit(c)) && last.Length >= 8)
                baseId = baseId[..us];
        }
        return baseId.Trim();
    }

    private static bool IsSpotify(string aumid, string identity)
    {
        var hay = (aumid + " " + identity).ToLowerInvariant();
        return hay.Contains("spotify");
    }

    private void RefreshIdentities()
    {
        var out_ = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_sessions)
            foreach (var w in _sessions)
            {
                var name = w.Identity;
                if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;
                out_.Add(name);
            }
        Identities = out_;
        Raise(nameof(Identities));
    }

    public readonly record struct SessionCandidate(
        string Identity,
        bool IsSpotify,
        bool IsPlaying,
        long LastActivitySeq);

    public static int SelectConfiguredSessionIndex(
        IReadOnlyList<SessionCandidate> candidates,
        string mode,
        string pinName,
        string lastName)
    {
        if (candidates == null || candidates.Count == 0) return -1;
        string pinLow = (pinName ?? "").Trim().ToLowerInvariant();
        string lastLow = (lastName ?? "").Trim().ToLowerInvariant();

        int pin = -1, spotify = -1, playing = -1, last = -1, first = 0;
        long bestPlayingSeq = long.MinValue;

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.IsSpotify && spotify < 0) spotify = i;
            var low = (c.Identity ?? "").ToLowerInvariant();
            if (pinLow.Length > 0 && low == pinLow && pin < 0) pin = i;
            if (lastLow.Length > 0 && low == lastLow && last < 0) last = i;
            if (c.IsPlaying && (playing < 0 || c.LastActivitySeq > bestPlayingSeq))
            {
                playing = i;
                bestPlayingSeq = c.LastActivitySeq;
            }
        }

        return mode switch
        {
            "pin" => pin >= 0 ? pin : (playing >= 0 ? playing : (last >= 0 ? last : first)),
            "preferSpotify" => spotify >= 0 ? spotify : (playing >= 0 ? playing : (last >= 0 ? last : first)),
            _ => playing >= 0 ? playing : (last >= 0 ? last : first),
        };
    }

    // ── follow-mode selection (port of selectConfiguredPlayer) ──────────────
    private SessionWrap PickConfiguredSession()
    {
        var cfg = App.Config;
        var mode = cfg?.playerFollowMode is "pin" or "any" or "preferSpotify"
            ? cfg.playerFollowMode
            : (string.IsNullOrWhiteSpace(cfg?.playerIdentity) ? "any" : "preferSpotify");
        var pinName = (cfg?.playerIdentity ?? "").Trim();
        var lastName = _lastActiveIdentity;

        lock (_sessions)
        {
            if (_sessions.Count == 0) return null;
            var candidates = new List<SessionCandidate>(_sessions.Count);
            foreach (var w in _sessions)
            {
                bool isPlaying = false;
                try
                {
                    isPlaying = w.S?.GetPlaybackInfo()?.PlaybackStatus
                        == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                }
                catch (Exception ex)
                {
                    Logger.Log($"GetPlaybackInfo in PickConfiguredSession failed: {ex.Message}");
                }
                candidates.Add(new SessionCandidate(w.Identity ?? "", w.IsSpotify, isPlaying, w.LastActivitySeq));
            }
            int idx = SelectConfiguredSessionIndex(candidates, mode, pinName, lastName);
            return idx >= 0 ? _sessions[idx] : null;
        }
    }

    public void SelectConfiguredPlayer()
    {
        var chosen = PickConfiguredSession();
        ApplyCurrent(chosen);
    }

    private SessionWrap _current;

    private void ApplyCurrent(SessionWrap w)
    {
        bool changed = !ReferenceEquals(_current, w);
        RefreshCurrent(forceArt: changed);
    }

    public void RefreshCurrent() => RefreshCurrent(false);

    public void RefreshTimeline()
    {
        if (_dispatcher != null && !_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(RefreshTimeline);
            return;
        }

        var w = _current;
        if (w?.S == null) return;

        GlobalSystemMediaTransportControlsSessionTimelineProperties tl = null;
        try { tl = w.S.GetTimelineProperties(); }
        catch (Exception ex) { Logger.Log($"GetTimelineProperties in RefreshTimeline failed: {ex.Message}"); }

        if (tl == null) return;

        ApplyTimelineData(ReadTimelineData(tl), DateTime.UtcNow);
    }

    public void ApplyTimelineData(TimelineData tlData, DateTime nowUtc)
    {
        var (newLen, relPos) = ComputeTimelineMetrics(tlData);
        if (newLen <= 0 && tlData.Position <= TimeSpan.Zero)
            return;

        if (newLen > 0 && Math.Abs(Length - newLen) > 0.5)
            Length = newLen;

        var anchorTime = ComputeAnchorTime(tlData.LastUpdatedUtc, nowUtc, Playing);

        if (relPos > 0 || newLen > 0)
            _lastPositionSec = relPos;
        _lastTimelineUpdate = anchorTime;

        UpdateProgress(nowUtc);
        Raise(nameof(ProgressRatio), "PositionSeconds");
        UpdateTickCadence(Playing);
    }

    public void RefreshCurrent(bool forceArt)
    {
        if (_dispatcher != null && !_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => RefreshCurrent(forceArt));
            return;
        }

        lock (_refreshLock)
        {
            if (forceArt) _pendingForceArt = true;
            if (_refreshRunning)
            {
                _refreshPending = true;
                return;
            }
            _refreshRunning = true;
        }
        _ = RunRefreshLoopAsync();
    }

    private async Task RunRefreshLoopAsync()
    {
        while (true)
        {
            bool forceArt;
            lock (_refreshLock)
            {
                forceArt = _pendingForceArt;
                _pendingForceArt = false;
                _refreshPending = false;
            }

            try
            {
                await RefreshCurrentCoreAsync(forceArt);
            }
            catch (Exception ex)
            {
                Logger.Log($"RefreshCurrentCoreAsync failed: {ex.Message}");
            }

            lock (_refreshLock)
            {
                if (!_refreshPending)
                {
                    _refreshRunning = false;
                    break;
                }
            }
        }
    }

    private async Task RefreshCurrentCoreAsync(bool forceArt)
    {
        Interlocked.Increment(ref _refreshCallCount);

        var chosen = PickConfiguredSession();
        bool sessionChanged = !ReferenceEquals(_current, chosen);
        _current = chosen;
        CurrentAumid = chosen?.Aumid ?? "";
        if (sessionChanged || string.IsNullOrEmpty(CurrentProcessName))
            CurrentProcessName = chosen == null ? "" : SessionVolumeService.ResolveProcessName(chosen.Aumid);
        if (sessionChanged)
            forceArt = true;

        var w = _current;
        if (w == null)
        {
            bool wasPlaying = Playing;
            Ready = false;
            Track = null;
            Artist = null;
            Album = null;
            Identity = null;
            Playing = false;
            Length = 0;
            CanGoNext = false;
            CanGoPrevious = false;
            CanPlay = false;
            CanPause = false;
            CanSeek = false;
            CanControl = false;
            CanRaise = false;
            Shuffle = false;
            LoopStatus = 0;
            CanShuffle = false;
            CanLoop = false;
            CurrentProcessName = "";
            _trackKey = "";
            _trackStartUtc = DateTime.MinValue;
            _pausedPos = 0;
            _pausedAtUtc = DateTime.MinValue;
            _lastPositionSec = 0;
            _lastTimelineUpdate = DateTime.UtcNow;

            UpdateProgress(_lastTimelineUpdate);
            Raise(nameof(ProgressRatio), "PositionSeconds");
            UpdateTickCadence(wasPlaying);

            _artKey = 0;
            _artLoadingKey = 0;
            _ = SetArtworkAsync(null, 0, 0);
            return;
        }

        var s = w.S;
        GlobalSystemMediaTransportControlsSessionPlaybackInfo pi = null;
        GlobalSystemMediaTransportControlsSessionMediaProperties mp = null;
        GlobalSystemMediaTransportControlsSessionTimelineProperties tl = null;

        try { pi = s.GetPlaybackInfo(); }
        catch (Exception ex)
        {
            if (IsRpcDisconnect(ex)) MarkManagerFaulted(nameof(RefreshCurrentCoreAsync) + ".GetPlaybackInfo", ex);
            else Logger.Log($"GetPlaybackInfo failed: {ex.Message}");
        }

        try
        {
            var mpOp = s.TryGetMediaPropertiesAsync();
            if (mpOp != null)
                mp = await mpOp.AsTask().WaitAsync(WinRtTimeout);
        }
        catch (Exception ex)
        {
            if (IsRpcDisconnect(ex)) MarkManagerFaulted(nameof(RefreshCurrentCoreAsync) + ".TryGetMediaPropertiesAsync", ex);
            else Logger.Log($"TryGetMediaPropertiesAsync failed: {ex.Message}");
        }

        try { tl = s.GetTimelineProperties(); }
        catch (Exception ex)
        {
            if (IsRpcDisconnect(ex)) MarkManagerFaulted(nameof(RefreshCurrentCoreAsync) + ".GetTimelineProperties", ex);
            else Logger.Log($"GetTimelineProperties failed: {ex.Message}");
        }

        if (pi == null)
        {
            return;
        }

        var pbSnap = new PlaybackSnapshot(
            Playing: pi.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
            PlaybackRate: (pi.PlaybackRate != null && pi.PlaybackRate.Value != 0) ? pi.PlaybackRate.Value : 1.0,
            CanGoNext: pi.Controls?.IsNextEnabled == true,
            CanGoPrevious: pi.Controls?.IsPreviousEnabled == true,
            CanSeek: pi.Controls?.IsPlaybackPositionEnabled == true,
            IsShuffleActive: pi.IsShuffleActive == true,
            CanShuffle: pi.Controls?.IsShuffleEnabled == true,
            LoopStatus: pi.AutoRepeatMode switch
            {
                Windows.Media.MediaPlaybackAutoRepeatMode.Track => 1,
                Windows.Media.MediaPlaybackAutoRepeatMode.List => 2,
                _ => 0,
            },
            CanLoop: pi.Controls?.IsRepeatEnabled == true,
            CanPlay: pi.Controls?.IsPlayEnabled != false,
            CanPause: pi.Controls?.IsPauseEnabled != false);

        bool preserveExistingMeta = mp == null && !sessionChanged && Ready;
        var mediaSnap = ResolveMediaSnapshot(
            mp != null
                ? new MediaSnapshot(mp.Title, mp.Artist, mp.Subtitle, mp.AlbumTitle, mp.Thumbnail != null)
                : null,
            preserveExistingMeta,
            Track,
            Artist,
            Album,
            Artwork != null);

        var tlData = ReadTimelineData(tl);
        ApplySessionState(w.Identity, w.Aumid, sessionChanged, pbSnap, mediaSnap, tlData, DateTime.UtcNow);

        if (!preserveExistingMeta)
        {
            int artKey = Hash(Track, Artist, Album, w.Aumid);
            if (artKey == 0) artKey = 1;
            if (forceArt || (artKey != _artKey && artKey != _artLoadingKey))
            {
                _ = SetArtworkAsync(mp?.Thumbnail, artKey, 0);
            }
        }
    }

    public static MediaSnapshot ResolveMediaSnapshot(
        MediaSnapshot? fetched,
        bool preserveExisting,
        string prevTitle,
        string prevArtist,
        string prevAlbum,
        bool hasPrevArtwork)
    {
        if (fetched.HasValue)
            return fetched.Value;
        if (preserveExisting)
            return new MediaSnapshot(prevTitle, prevArtist, null, prevAlbum, hasPrevArtwork);
        return default;
    }

    public void ApplySessionState(
        string identity,
        string aumid,
        bool sessionChanged,
        PlaybackSnapshot pb,
        MediaSnapshot media,
        TimelineData tlData,
        DateTime nowUtc)
    {
        var track = Norm(media.Title);
        var artist = Norm(media.Artist) ?? Norm(media.Subtitle);
        var album = Norm(media.AlbumTitle);

        bool playing = pb.Playing;
        bool hasMeta = track != null || artist != null || media.HasThumbnail;
        bool prevPlaying = Playing;
        bool ready = hasMeta || playing || (identity != null && identity.Length > 0);

        // Compute new track/artist/ready BEFORE evaluating track key so same-session track switches reset state immediately.
        var key = BuildTrackKey(ready ? track : null, ready ? artist : null, aumid);
        bool sameTrack = !sessionChanged && key == _trackKey;
        if (!sameTrack)
        {
            _trackKey = key;
            _trackStartUtc = (ready && playing) ? nowUtc : DateTime.MinValue;
            _pausedPos = 0;
            _pausedAtUtc = DateTime.MinValue;
        }

        Ready = ready;
        Track = ready ? track : null;
        Artist = ready ? artist : null;
        Album = ready ? album : null;
        Identity = ready ? (identity != null && identity.Length > 0 ? identity : null) : null;
        Playing = ready && playing;

        var (newLen, relPos) = ComputeTimelineMetrics(tlData);
        if (newLen > 0 || !sameTrack)
            Length = newLen;

        CanGoNext = pb.CanGoNext;
        CanGoPrevious = pb.CanGoPrevious;
        CanPlay = ready && pb.CanPlay;
        CanPause = ready && pb.CanPause;
        CanSeek = ready && pb.CanSeek;
        CanControl = true;
        CanRaise = ready;
        Shuffle = pb.IsShuffleActive;
        CanShuffle = pb.CanShuffle;
        LoopStatus = pb.LoopStatus;
        CanLoop = pb.CanLoop;

        double rate = pb.PlaybackRate != 0 ? pb.PlaybackRate : 1.0;
        _playbackRate = rate;

        if (prevPlaying && !Playing)
            _pausedAtUtc = nowUtc;

        DateTime anchorTime = ComputeAnchorTime(tlData.LastUpdatedUtc, nowUtc, Playing);

        _lastPositionSec = newLen > 0 ? relPos : 0;
        _lastTimelineUpdate = anchorTime;

        // Estimator bookkeeping for timeline-less sessions
        if (Length <= 0)
        {
            if (prevPlaying && !Playing)
            {
                _pausedPos = _trackStartUtc == DateTime.MinValue
                    ? _pausedPos
                    : Math.Max(0, (nowUtc - _trackStartUtc).TotalSeconds * rate);
                _trackStartUtc = DateTime.MinValue;
            }
            else if (Playing && _trackStartUtc == DateTime.MinValue)
            {
                _trackStartUtc = nowUtc - TimeSpan.FromSeconds(_pausedPos / rate);
                _pausedPos = 0;
            }
        }

        if (Playing && Identity != null) _lastActiveIdentity = Identity;

        UpdateProgress(nowUtc);
        Raise(nameof(ProgressRatio), "PositionSeconds");
        UpdateTickCadence(prevPlaying);
    }

    public (DateTime lastTimelineUpdate, double lastPositionSec, DateTime trackStartUtc, double pausedPos, DateTime pausedAtUtc, int artKey, int displayedArtKey) GetEstimatorStateForTest() =>
        (_lastTimelineUpdate, _lastPositionSec, _trackStartUtc, _pausedPos, _pausedAtUtc, _artKey, _displayedArtKey);

    private void UpdateTickCadence(bool wasPlaying)
    {
        bool shouldTick = Playing;
        if (shouldTick)
        {
            if (_tick != null && !_tick.IsEnabled)
                _tick.Start();
        }
        else
        {
            if (_tick != null && _tick.IsEnabled)
            {
                _tick.Stop();
                RefreshPosition();
            }
            else if (wasPlaying && !Playing)
            {
                RefreshPosition();
            }
        }
    }

    private long _artworkSerial;
    private int _artLoadingKey;
    private int _displayedArtKey;

    private async Task SetArtworkAsync(IRandomAccessStreamReference thumb, int key, int retry = 0)
    {
        long serial = ++_artworkSerial;
        if (thumb == null)
        {
            if (serial != _artworkSerial) return;
            _artKey = 0;
            _artLoadingKey = 0;
            Artwork = null;
            _displayedArtKey = 0;
            Raise(nameof(Artwork));
            return;
        }

        _artLoadingKey = key;
        try
        {
            using var ras = await thumb.OpenReadAsync().AsTask().WaitAsync(WinRtTimeout);
            if (serial != _artworkSerial) return;

            uint size = checked((uint)ras.Size);
            if (size == 0) throw new IOException("empty thumbnail");
            using var reader = new DataReader(ras);
            await reader.LoadAsync(size).AsTask().WaitAsync(WinRtTimeout);
            if (serial != _artworkSerial) return;

            var bytes = new byte[size];
            reader.ReadBytes(bytes);

            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            using var ms = new MemoryStream(bytes);
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 512;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            if (serial != _artworkSerial) return;

            Artwork = bmp;
            _artKey = key;
            _artLoadingKey = 0;
            _displayedArtKey = key;
            Raise(nameof(Artwork));
        }
        catch (Exception ex)
        {
            if (serial != _artworkSerial) return;
            Logger.Log($"artwork load failed (retry {retry}): {ex.Message}");
            if (retry < 1)
            {
                await Task.Delay(500);
                if (serial == _artworkSerial && Ready && Session != null && Session == _current?.S)
                {
                    await SetArtworkAsync(thumb, key, retry + 1);
                    return;
                }
            }
            if (serial != _artworkSerial) return;
            _artKey = 0;
            _artLoadingKey = 0;
            // On failure for a different track key than the one currently shown, set Artwork to null.
            if (_displayedArtKey != key || Artwork == null)
            {
                Artwork = null;
                _displayedArtKey = 0;
                Raise(nameof(Artwork));
            }
        }
    }

    private static int Hash(params string[] parts)
    {
        var sb = new StringBuilder();
        foreach (var p in parts) sb.Append(p ?? "").Append('|');
        return sb.ToString().ToLowerInvariant().GetHashCode(StringComparison.Ordinal);
    }

    public void RefreshPosition()
    {
        UpdateProgress(DateTime.UtcNow);
        Raise(nameof(ProgressRatio));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("PositionSeconds"));
    }

    private void UpdateProgress(DateTime nowUtc)
    {
        double len = EffectiveLength;
        ProgressRatio = (!Ready || len <= 0)
            ? 0
            : Math.Min(1, Math.Max(0, GetDaemonPosition(nowUtc) / len));
    }

    // ── commands ─────────────────────────────────────────────────────────────
    private GlobalSystemMediaTransportControlsSession Session =>
        _current?.S;

    public async void TogglePlayback()
    {
        var s = Session; if (s == null || !Ready) return;
        try
        {
            var pi = s.GetPlaybackInfo();
            if (pi == null) return;
            if (Playing && pi.Controls?.IsPauseEnabled != false)
                await s.TryPauseAsync();
            else if (!Playing && pi.Controls?.IsPlayEnabled != false)
                await s.TryPlayAsync();
        }
        catch (Exception ex)
        {
            Logger.Log($"TogglePlayback failed: {ex.Message}");
        }
    }

    public async void Next()
    {
        var s = Session; if (s == null) return;
        try { await s.TrySkipNextAsync(); }
        catch (Exception ex) { Logger.Log($"Next failed: {ex.Message}"); }
    }

    public async void Previous()
    {
        var s = Session; if (s == null) return;
        try { await s.TrySkipPreviousAsync(); }
        catch (Exception ex) { Logger.Log($"Previous failed: {ex.Message}"); }
    }

    public async void SeekTo(double positionSec)
    {
        await SeekToAsync(positionSec);
    }

    public async Task<bool> SeekToAsync(double positionSec)
    {
        var s = Session;
        if (s == null) return false;

        GlobalSystemMediaTransportControlsSessionTimelineProperties tl = null;
        try { tl = s.GetTimelineProperties(); }
        catch (Exception ex) { Logger.Log($"GetTimelineProperties in SeekTo failed: {ex.Message}"); }

        var (ticks, target) = ComputeSeekTarget(positionSec, Length, ReadTimelineData(tl));

        bool ok;
        try
        {
            // Verified quirk (music-assistant #6181): Spotify may echo a stale position after
            // its own restart — the follow-up timeline refresh below corrects the display.
            var seekOp = s.TryChangePlaybackPositionAsync(ticks);
            ok = seekOp != null && await seekOp.AsTask().WaitAsync(WinRtTimeout);
        }
        catch (Exception ex)
        {
            Logger.Log($"SeekTo failed: {ex.Message}");
            return false;
        }

        return ApplySeekResult(ok, ReferenceEquals(s, _current?.S), target, DateTime.UtcNow);
    }

    public bool ApplySeekResult(bool ok, bool sameSession, double target, DateTime nowUtc)
    {
        if (!ok || !sameSession)
        {
            Logger.Log($"SeekTo ignored (ok={ok}, sameSession={sameSession})");
            return false;
        }

        double rate = _playbackRate != 0 ? _playbackRate : 1.0;
        if (Length <= 0)
        {
            // Keep the estimator in sync for timeline-less sessions without triggering pause-snapback.
            if (Playing)
            {
                _trackStartUtc = nowUtc - TimeSpan.FromSeconds(target / rate);
                _pausedPos = 0;
            }
            else
            {
                _trackStartUtc = DateTime.MinValue;
                _pausedPos = target;
            }
        }

        _lastPositionSec = target;
        _lastTimelineUpdate = nowUtc;
        if (Playing)
            _pausedAtUtc = DateTime.MinValue;
        UpdateProgress(nowUtc);
        Raise(nameof(ProgressRatio), "PositionSeconds");
        UpdateTickCadence(Playing);
        return true;
    }

    public async void ToggleShuffle()
    {
        var s = Session; if (s == null || !CanShuffle) return;
        try { await s.TryChangeShuffleActiveAsync(!Shuffle); }
        catch (Exception ex) { Logger.Log($"ToggleShuffle failed: {ex.Message}"); }
    }

    public async void CycleLoop()
    {
        var s = Session; if (s == null || !CanLoop) return;
        // QML order: none -> playlist -> track -> none (AutoRepeatMode: None/Track/List)
        var next = LoopStatus switch
        {
            0 => Windows.Media.MediaPlaybackAutoRepeatMode.List,
            2 => Windows.Media.MediaPlaybackAutoRepeatMode.Track,
            _ => Windows.Media.MediaPlaybackAutoRepeatMode.None,
        };
        try { await s.TryChangeAutoRepeatModeAsync(next); }
        catch (Exception ex) { Logger.Log($"CycleLoop failed: {ex.Message}"); }
    }

    public void PinIdentity(string name)
    {
        if (App.Config != null)
        {
            App.Config.playerFollowMode = "pin";
            App.Config.playerIdentity = name ?? "";
            App.Config.Save();
        }
        RefreshCurrent();
    }

    // ── volume passthrough (MPRIS player.volume -> WASAPI session volume) ────
    private (bool canControl, double volume, bool muted) VolumeState =>
        Ready && CurrentProcessName.Length > 0 ? SessionVolumeService.Instance.GetState(CurrentProcessName) : (false, 0, false);

    public bool CanSetVolume => VolumeState.canControl;

    public double Volume => VolumeState.volume;

    public void SetVolume(double value)
    {
        SessionVolumeService.Instance.SetVolume(CurrentProcessName, Math.Max(0, Math.Min(1, value)));
        Raise(nameof(Volume));
        Raise(nameof(CanSetVolume));
    }

    public void ChangeVolume(double delta) => SetVolume(Volume + delta);

    public void ToggleMute()
    {
        SessionVolumeService.Instance.ToggleMute(CurrentProcessName, Volume);
        Raise(nameof(Volume));
        Raise(nameof(CanSetVolume));
    }

    public string VolumeIcon() =>
        SessionVolumeService.VolumeGlyph(CurrentProcessName, Volume);

    // ── raise ────────────────────────────────────────────────────────────────
    public void Raise()
    {
        if (!Ready) return;
        RaiseService.BringToFront(CurrentProcessName);
    }

    // ── metadata normalization (port of normalizedMetadata) ────────────────
    private static readonly Regex SpaceAndControls = new(
        "[\0-\x1f\x7f-\x9f\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]");
    private static readonly Regex IgnorableMarks = new(
        "[\u00ad\u200b\u200e\u200f\u202a-\u202e\u2060-\u2064\ufeff]");
    private static readonly Regex CollapseWs = new(@"\s+");
    private static readonly Regex OnlySeparators = new(@"^[,;|/\\\-_.:()\[\]{}'""`]*$");

    public static string Norm(object value)
    {
        if (value == null) return null;
        var text = value.ToString();
        text = IgnorableMarks.Replace(text, "");
        text = SpaceAndControls.Replace(text, " ");
        text = CollapseWs.Replace(text, " ").Trim();
        if (OnlySeparators.IsMatch(text) || text.Length == 0) return null;
        return text;
    }
}
