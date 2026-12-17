// language: C#, file: Services/SessionVolumeService.cs, runtime: .NET 9, target: Windows 10/11 x64
// Port of the MPRIS per-player volume (player.volume / changeVolume) onto Windows Core Audio.
// SMTC exposes no volume, so we enumerate WASAPI audio sessions (IAudioSessionManager2 →
// IAudioSessionEnumerator) and match them to the SMTC player by process name derived from its
// AUMID. Write goes to every audio session owned by the matched process (browsers spawn one
// session per media element). Mute-restore mirrors PlayerModel.toggleMute().
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace Stanza.Services;

public class SessionVolumeService
{
    public static SessionVolumeService Instance { get; } = new();

    // ── COM surface (vtable order matters) ──────────────────────────────────
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCls { }

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }
    private enum CLSCTX { ALL = 0x17 }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow flow, int mask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow flow, ERole role, out IMMDevice device);
        [PreserveSig] int GetDevice(string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr cb);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr cb);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, CLSCTX ctx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        // IAudioSessionManager
        [PreserveSig] int GetAudioSessionControl(IntPtr guid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, int flags, out IntPtr volume);
        // IAudioSessionManager2
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
        [PreserveSig] int RegisterSessionNotification(IntPtr notification);
        [PreserveSig] int UnregisterSessionNotification(IntPtr notification);
        [PreserveSig] int RegisterDuckNotification(IntPtr sessionId, IntPtr duck);
        [PreserveSig] int UnregisterDuckNotification(IntPtr duck);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr ctx);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr ctx);
        [PreserveSig] int GetGroupingParam(out Guid guid);
        [PreserveSig] int SetGroupingParam(ref Guid guid, IntPtr ctx);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr notification);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notification);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr ctx);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr ctx);
        [PreserveSig] int GetGroupingParam(out Guid guid);
        [PreserveSig] int SetGroupingParam(ref Guid guid, IntPtr ctx);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr notification);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notification);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, IntPtr ctx);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute(bool mute, IntPtr ctx);
        [PreserveSig] int GetMute(out bool mute);
    }

    public const int AudioSessionStateInactive = 0;
    public const int AudioSessionStateActive = 1;
    public const int AudioSessionStateExpired = 2;

    public sealed class AudioSessionInfo
    {
        public uint Pid;
        public string ProcessName;
        public float Volume;
        public bool Muted;
        public int State; // 0 inactive, 1 active, 2 expired
        public ISimpleAudioVolume Vol;
    }

    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    public static bool IsDuplicateDevice(object candidate, object defaultDevice, string candidateId, string defaultId) =>
        (defaultDevice != null && ReferenceEquals(candidate, defaultDevice)) ||
        (!string.IsNullOrEmpty(defaultId) && string.Equals(candidateId, defaultId, StringComparison.OrdinalIgnoreCase));

    private List<AudioSessionInfo> EnumerateSessions(bool keepVolumeIface = false)
    {
        var result = new List<AudioSessionInfo>();
        var seenSessionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IMMDeviceEnumerator enumerator = null;
        var devicesToSearch = new List<(string id, IMMDevice dev)>();

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCls();

            // 1. Default render endpoint
            IMMDevice defDevice = null;
            string defId = "";
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out defDevice) == 0 && defDevice != null)
            {
                try { defDevice.GetId(out defId); } catch { defId = ""; }
                devicesToSearch.Add((!string.IsNullOrEmpty(defId) ? defId : "default", defDevice));
            }
            else if (defDevice != null)
            {
                Marshal.ReleaseComObject(defDevice);
                defDevice = null;
            }

            // 2. Other active render endpoints (stretch goal)
            if (enumerator.EnumAudioEndpoints(EDataFlow.eRender, 1 /* DEVICE_STATE_ACTIVE */, out var devCol) == 0 && devCol != null)
            {
                try
                {
                    if (devCol.GetCount(out int devCount) == 0)
                    {
                        for (int d = 0; d < devCount; d++)
                        {
                            IMMDevice dev = null;
                            bool added = false;
                            try
                            {
                                if (devCol.Item(d, out dev) != 0 || dev == null)
                                    continue;

                                string devId = null;
                                try { dev.GetId(out devId); } catch { devId = null; }

                                if (IsDuplicateDevice(dev, defDevice, devId, defId))
                                    continue;

                                devicesToSearch.Add((!string.IsNullOrEmpty(devId) ? devId : $"dev{d}", dev));
                                added = true;
                            }
                            finally
                            {
                                if (dev != null && !added)
                                    Marshal.ReleaseComObject(dev);
                            }
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(devCol);
                }
            }

            for (int dIdx = 0; dIdx < devicesToSearch.Count; dIdx++)
            {
                var (deviceId, device) = devicesToSearch[dIdx];
                object unk = null;
                IAudioSessionManager2 mgr = null;
                IAudioSessionEnumerator sessions = null;
                try
                {
                    Guid iid = IidIAudioSessionManager2;
                    if (device.Activate(ref iid, CLSCTX.ALL, IntPtr.Zero, out unk) != 0 || unk == null)
                        continue;

                    mgr = unk as IAudioSessionManager2;
                    if (mgr == null || mgr.GetSessionEnumerator(out sessions) != 0 || sessions == null)
                        continue;

                    if (sessions.GetCount(out var count) != 0)
                        continue;

                    for (int i = 0; i < count; i++)
                    {
                        IAudioSessionControl ctrl = null;
                        bool keptComRef = false;
                        try
                        {
                            if (sessions.GetSession(i, out ctrl) != 0 || ctrl == null)
                                continue;

                            var ctrl2 = ctrl as IAudioSessionControl2;
                            if (ctrl2 == null) continue;

                            if (ctrl2.GetProcessId(out uint pid) != 0 || pid == 0)
                                continue;

                            if (ctrl.GetState(out int state) != 0)
                                continue;

                            var vol = ctrl as ISimpleAudioVolume;
                            if (vol == null) continue;

                            if (vol.GetMasterVolume(out float volume) != 0)
                                continue;

                            if (vol.GetMute(out bool muted) != 0)
                                continue;

                            string instId = null;
                            bool hasInstId = ctrl2.GetSessionInstanceIdentifier(out instId) == 0 && !string.IsNullOrEmpty(instId);
                            if (!hasInstId)
                                instId = $"{pid}:{i}";
                            var key = $"{deviceId}|{instId}";
                            if (!seenSessionKeys.Add(key))
                                continue;

                            string procName = ResolvePidProcessName(pid, hasInstId ? instId : null, state);
                            if (string.IsNullOrEmpty(procName))
                                continue;

                            result.Add(new AudioSessionInfo
                            {
                                Pid = pid,
                                ProcessName = procName,
                                Volume = volume,
                                Muted = muted,
                                State = state,
                                Vol = keepVolumeIface ? vol : null
                            });
                            keptComRef = keepVolumeIface;
                        }
                        catch
                        {
                            continue;
                        }
                        finally
                        {
                            if (ctrl != null && !keptComRef)
                                Marshal.ReleaseComObject(ctrl);
                        }
                    }
                }
                catch
                {
                    continue;
                }
                finally
                {
                    if (sessions != null) Marshal.ReleaseComObject(sessions);
                    if (mgr != null) Marshal.ReleaseComObject(mgr);
                    else if (unk != null && Marshal.IsComObject(unk)) Marshal.ReleaseComObject(unk);
                    Marshal.ReleaseComObject(device);
                    devicesToSearch[dIdx] = (deviceId, null);
                }
            }
        }
        catch
        {
            // no audio endpoint or device churn
        }
        finally
        {
            foreach (var (_, dev) in devicesToSearch)
                if (dev != null) Marshal.ReleaseComObject(dev);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
        return result;
    }

    private static void ReleaseSessionComRefs(IEnumerable<AudioSessionInfo> sessions)
    {
        foreach (var s in sessions)
        {
            if (s.Vol != null)
            {
                try { Marshal.ReleaseComObject(s.Vol); } catch { }
                s.Vol = null;
            }
        }
    }

    // ── Session caching (250 ms) ─────────────────────────────────────────────
    private List<AudioSessionInfo> _sessionCache = new();
    private DateTime _sessionCacheAt = DateTime.MinValue;
    private readonly object _sessionLock = new();

    private List<AudioSessionInfo> GetCachedSessions()
    {
        lock (_sessionLock)
        {
            if ((DateTime.UtcNow - _sessionCacheAt).TotalMilliseconds < 250)
                return _sessionCache;

            _sessionCache = EnumerateSessions(keepVolumeIface: false);
            _sessionCacheAt = DateTime.UtcNow;
            return _sessionCache;
        }
    }

    public static AudioSessionInfo SelectPreferredSession(IEnumerable<AudioSessionInfo> sessions, string processName)
    {
        if (sessions == null || string.IsNullOrEmpty(processName))
            return null;

        var matches = sessions
            .Where(s => s != null
                        && string.Equals(s.ProcessName, processName, StringComparison.OrdinalIgnoreCase)
                        && s.State != AudioSessionStateExpired)
            .ToList();
        if (matches.Count == 0)
            return null;

        return matches.FirstOrDefault(s => s.State == AudioSessionStateActive) ?? matches[0];
    }

    public (bool canControl, double volume, bool muted) GetState(string processName)
    {
        if (string.IsNullOrEmpty(processName))
            return (false, 0, false);

        var active = SelectPreferredSession(GetCachedSessions(), processName);
        if (active == null)
            return (false, 0, false);

        return (true, active.Muted ? 0 : active.Volume, active.Muted);
    }

    // ── AUMID → process name resolution ─────────────────────────────────────
    private static readonly Dictionary<string, string> Alias = new(StringComparer.OrdinalIgnoreCase)
    {
        ["msedge"] = "msedge",
        ["microsoftedge"] = "msedge",
        ["msedgewebview2"] = "msedgewebview2",
        ["zunemusic"] = "microsoftmediaplayer",
        ["wmplayer"] = "wmplayer",
        ["groove"] = "groovemusic",
        ["groovemusic"] = "groovemusic",
    };

    private static readonly HashSet<string> GenericTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "microsoft", "windows", "app", "com"
    };

    private static readonly HashSet<string> _loggedUnresolvedAumids = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> _loggedResolvedAumids = new(StringComparer.OrdinalIgnoreCase);

    private static string Norm(string s) =>
        new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    public readonly record struct AumidCacheEntry(string ProcessName, DateTime CachedAtUtc);
    public readonly record struct PidCacheEntry(string ProcessName, DateTime CachedAtUtc, long StartTimeTicks);

    private enum MatchStrength { None, Weak, Strong }

    private static readonly TimeSpan AumidCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PidSessionCacheTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PidFallbackCacheTtl = TimeSpan.FromSeconds(2);

    private static readonly ConcurrentDictionary<string, AumidCacheEntry> _resolvedAumidCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, PidCacheEntry> _pidNameCache = new(StringComparer.Ordinal);

    private static List<string> _procNamesCache = new();
    private static DateTime _procCacheAt = DateTime.MinValue;
    private static readonly object _procLock = new();

    public static void ClearCaches()
    {
        _resolvedAumidCache.Clear();
        _pidNameCache.Clear();
        lock (_procLock)
        {
            _procNamesCache.Clear();
            _procCacheAt = DateTime.MinValue;
        }
    }

    private static string BuildPidCacheKey(uint pid, string instId) =>
        !string.IsNullOrEmpty(instId) ? $"{pid}|{instId}" : $"pid:{pid}";

    public static bool TryGetCachedPidName(
        uint pid, string instId, DateTime nowUtc, long? liveStartTimeTicks, out string processName)
    {
        var key = BuildPidCacheKey(pid, instId);
        if (_pidNameCache.TryGetValue(key, out var entry))
        {
            var ttl = !string.IsNullOrEmpty(instId) ? PidSessionCacheTtl : PidFallbackCacheTtl;
            bool withinTtl = (nowUtc - entry.CachedAtUtc) < ttl;
            bool startMatches = liveStartTimeTicks == null || entry.StartTimeTicks == 0 ||
                                liveStartTimeTicks.Value == entry.StartTimeTicks;
            if (withinTtl && startMatches)
            {
                processName = entry.ProcessName;
                return true;
            }
            _pidNameCache.TryRemove(key, out _);
        }
        processName = "";
        return false;
    }

    public static void CachePidName(uint pid, string instId, string processName, DateTime nowUtc, long startTimeTicks = 0)
    {
        if (string.IsNullOrEmpty(processName)) return;
        if (_pidNameCache.Count > 256)
        {
            foreach (var kv in _pidNameCache)
            {
                var maxTtl = kv.Key.StartsWith("pid:", StringComparison.Ordinal) ? PidFallbackCacheTtl : PidSessionCacheTtl;
                if ((nowUtc - kv.Value.CachedAtUtc) >= maxTtl)
                    _pidNameCache.TryRemove(kv.Key, out _);
            }
        }
        _pidNameCache[BuildPidCacheKey(pid, instId)] = new PidCacheEntry(processName, nowUtc, startTimeTicks);
    }

    private static string ResolvePidProcessName(uint pid, string instId, int state)
    {
        if (state == AudioSessionStateExpired) return "";
        var now = DateTime.UtcNow;
        if (TryGetCachedPidName(pid, instId, now, liveStartTimeTicks: null, out var cached))
            return cached;

        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            var procName = p?.ProcessName ?? "";
            if (string.IsNullOrEmpty(procName))
                return "";

            long startTicks = 0;
            try { startTicks = p.StartTime.ToUniversalTime().Ticks; } catch { }
            CachePidName(pid, instId, procName, now, startTicks);
            return procName;
        }
        catch
        {
            return "";
        }
    }

    public static List<string> GetRunningProcessNames() => GetRunningProcessNames(forceRefresh: false);

    public static List<string> GetRunningProcessNames(bool forceRefresh)
    {
        lock (_procLock)
        {
            if (!forceRefresh && (DateTime.UtcNow - _procCacheAt).TotalMilliseconds < 30000 && _procNamesCache.Count > 0)
                return _procNamesCache;
            var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in System.Diagnostics.Process.GetProcesses())
            {
                try
                {
                    if (!string.IsNullOrEmpty(p.ProcessName))
                        list.Add(p.ProcessName);
                }
                catch { }
                finally { p.Dispose(); }
            }
            _procNamesCache = list.ToList();
            _procCacheAt = DateTime.UtcNow;
            return _procNamesCache;
        }
    }

    public static bool TryGetCachedResolvedAumid(string aumid, out string processName)
    {
        if (!string.IsNullOrWhiteSpace(aumid) && _resolvedAumidCache.TryGetValue(aumid, out var entry))
        {
            if ((DateTime.UtcNow - entry.CachedAtUtc) < AumidCacheTtl)
            {
                processName = entry.ProcessName;
                return true;
            }
            _resolvedAumidCache.TryRemove(aumid, out _);
        }
        processName = "";
        return false;
    }

    private static bool Is16Hex(string s) =>
        s.Length == 16 && s.All(char.IsAsciiHexDigit);

    public static string ResolveProcessName(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return "";
        if (TryGetCachedResolvedAumid(aumid, out var cached))
            return cached;

        var (resolved, strength) = ResolveProcessNameCore(aumid, GetRunningProcessNames(forceRefresh: false));
        if (strength != MatchStrength.Strong)
        {
            // Bypass the 30s snapshot cache on Step 1 miss so newly launched players match cleanly.
            (resolved, strength) = ResolveProcessNameCore(aumid, GetRunningProcessNames(forceRefresh: true));
        }

        if (!string.IsNullOrEmpty(resolved))
        {
            LogResolved(aumid, resolved);
            // Only cache strong matches; weak matches (StartsWith/Contains/fallback) must not lock an AUMID permanently.
            if (strength == MatchStrength.Strong)
                _resolvedAumidCache[aumid] = new AumidCacheEntry(resolved, DateTime.UtcNow);
        }
        else
        {
            LogUnresolved(aumid);
        }
        return resolved;
    }

    public static string ResolveProcessName(string aumid, IReadOnlyList<string> runningProcessNames)
    {
        var (resolved, _) = ResolveProcessNameCore(aumid, runningProcessNames);
        if (!string.IsNullOrEmpty(resolved))
            LogResolved(aumid, resolved);
        else if (!string.IsNullOrWhiteSpace(aumid))
            LogUnresolved(aumid);
        return resolved;
    }

    private static (string processName, MatchStrength strength) ResolveProcessNameCore(
        string aumid, IReadOnlyList<string> runningProcessNames)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return ("", MatchStrength.None);

        var trimmed = aumid.Trim();
        if (Is16Hex(trimmed))
        {
            var ff = runningProcessNames.FirstOrDefault(p => string.Equals(p, "firefox", StringComparison.OrdinalIgnoreCase)) ?? "firefox";
            return (ff, MatchStrength.Strong);
        }

        // Collect candidate tokens from AUMID
        var rawTokens = new List<string>();

        if (trimmed.Contains('!'))
        {
            var parts = trimmed.Split('!', 2);
            rawTokens.Add(parts[1]);
            rawTokens.Add(parts[0]);
        }
        else
        {
            rawTokens.Add(trimmed);
        }

        foreach (var seg in SplitSegments(trimmed))
        {
            rawTokens.Add(seg);
        }

        var candidateTokens = new List<string>();
        foreach (var raw in rawTokens)
        {
            var tok = Norm(raw);
            if (tok.Length < 3 || GenericTokens.Contains(tok)) continue;
            if (Alias.TryGetValue(tok, out var alias))
                tok = alias;
            if (!GenericTokens.Contains(tok) && !candidateTokens.Contains(tok, StringComparer.OrdinalIgnoreCase))
                candidateTokens.Add(tok);
        }

        // Match against running processes
        // 1. Exact normalized equality
        foreach (var tok in candidateTokens)
        {
            foreach (var proc in runningProcessNames)
            {
                if (string.Equals(Norm(proc), tok, StringComparison.OrdinalIgnoreCase))
                    return (proc, MatchStrength.Strong);
            }
        }

        // 2. Starts-with (require >= 3 chars and non-generic process names)
        foreach (var tok in candidateTokens)
        {
            foreach (var proc in runningProcessNames)
            {
                var normProc = Norm(proc);
                if (normProc.Length < 3 || GenericTokens.Contains(normProc))
                    continue;
                if (normProc.StartsWith(tok, StringComparison.OrdinalIgnoreCase) ||
                    tok.StartsWith(normProc, StringComparison.OrdinalIgnoreCase))
                    return (proc, MatchStrength.Weak);
            }
        }

        // 3. Contains only when token and process have 4 or more characters
        foreach (var tok in candidateTokens)
        {
            if (tok.Length < 4) continue;
            foreach (var proc in runningProcessNames)
            {
                var normProc = Norm(proc);
                if (normProc.Length >= 4 && !GenericTokens.Contains(normProc) &&
                    (normProc.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                     tok.Contains(normProc, StringComparison.OrdinalIgnoreCase)))
                    return (proc, MatchStrength.Weak);
            }
        }

        // Fallback for well-known media apps even if not in runningProcessNames snapshot
        foreach (var tok in candidateTokens)
        {
            if (tok.Equals("firefox", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("spotify", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("chrome", StringComparison.OrdinalIgnoreCase))
                return (tok, MatchStrength.Weak);
        }

        return ("", MatchStrength.None);
    }

    private static void LogResolved(string aumid, string proc)
    {
        lock (_loggedResolvedAumids)
        {
            if (_loggedResolvedAumids.Add(aumid))
            {
                Logger.Log($"Resolved player process: {proc} (AUMID: {aumid})");
            }
        }
    }

    private static void LogUnresolved(string aumid)
    {
        lock (_loggedUnresolvedAumids)
        {
            if (_loggedUnresolvedAumids.Add(aumid))
            {
                Logger.Log($"Unresolved AUMID: {aumid}");
            }
        }
    }

    public static IEnumerable<string> SplitSegments(string aumid)
    {
        if (string.IsNullOrEmpty(aumid)) yield break;
        var sb = new System.Text.StringBuilder();
        foreach (var c in aumid)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
            else if (sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    // ── per-player volume control ───────────────────────────────────────────
    private readonly Dictionary<string, double> _volumeBeforeMute = new(StringComparer.OrdinalIgnoreCase);

    public bool CanControl(string processName) => GetState(processName).canControl;

    public double GetVolume(string processName) => GetState(processName).volume;

    public void SetVolume(string processName, double value)
    {
        if (string.IsNullOrEmpty(processName)) return;
        var allSessions = EnumerateSessions(keepVolumeIface: true);
        try
        {
            foreach (var s in allSessions)
            {
                if (!string.Equals(s.ProcessName, processName, StringComparison.OrdinalIgnoreCase) || s.State == AudioSessionStateExpired)
                    continue;
                try
                {
                    s.Vol.SetMasterVolume((float)value, IntPtr.Zero);
                    if (value > 0.001)
                        s.Vol.SetMute(false, IntPtr.Zero);
                }
                catch { }
            }
        }
        finally
        {
            ReleaseSessionComRefs(allSessions);
        }
        lock (_sessionLock) { _sessionCacheAt = DateTime.MinValue; }
    }

    public void ToggleMute(string processName, double currentVolume)
    {
        if (string.IsNullOrEmpty(processName)) return;
        var allSessions = EnumerateSessions(keepVolumeIface: true);
        try
        {
            ApplyToggleMute(allSessions, processName, currentVolume, _volumeBeforeMute);
        }
        finally
        {
            ReleaseSessionComRefs(allSessions);
        }
        lock (_sessionLock) { _sessionCacheAt = DateTime.MinValue; }
    }

    public static void ApplyToggleMute(
        IEnumerable<AudioSessionInfo> sessions,
        string processName,
        double currentVolume,
        IDictionary<string, double> volumeBeforeMute)
    {
        if (string.IsNullOrEmpty(processName)) return;
        volumeBeforeMute.TryGetValue(processName, out var remembered);

        if (currentVolume > 0.001)
        {
            volumeBeforeMute[processName] = currentVolume;
            foreach (var s in sessions)
            {
                if (!string.Equals(s.ProcessName, processName, StringComparison.OrdinalIgnoreCase) || s.State == AudioSessionStateExpired)
                    continue;
                try
                {
                    s.Vol.SetMasterVolume(0f, IntPtr.Zero);
                    s.Vol.SetMute(true, IntPtr.Zero);
                }
                catch { }
            }
        }
        else
        {
            volumeBeforeMute.Remove(processName);
            foreach (var s in sessions)
            {
                if (!string.Equals(s.ProcessName, processName, StringComparison.OrdinalIgnoreCase) || s.State == AudioSessionStateExpired)
                    continue;
                try
                {
                    s.Vol.SetMute(false, IntPtr.Zero);
                    if (remembered > 0.001)
                    {
                        s.Vol.SetMasterVolume((float)remembered, IntPtr.Zero);
                    }
                    else if (!(s.Muted && s.Volume > 0.001f))
                    {
                        // Externally muted sessions already carry their MasterVolume; only fall back to 0.5 when volume is 0.
                        s.Vol.SetMasterVolume(0.5f, IntPtr.Zero);
                    }
                }
                catch { }
            }
        }
    }

    /// Glyph selector for the volume icon row (volumeIcon() port).
    public static string VolumeGlyph(string processName, double volume)
    {
        if (string.IsNullOrEmpty(processName)) return "none";
        if (volume <= 0.001) return "muted";
        if (volume < 0.34) return "low";
        if (volume < 0.67) return "medium";
        return "high";
    }
}
