// language: C#, file: Services/LruJsonCache.cs, runtime: .NET 9, target: Windows 10/11 x64
// Thread-safe in-memory LRU cache backed by debounced atomic JSON persistence with
// byte-ceiling eviction, generation guards against clear/flush races, and corrupt-file backup.
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace Stanza.Services;

internal sealed class LruJsonCache<TEntry> where TEntry : class
{
    private readonly object _gate = new();
    private readonly object _diskWriteGate = new();
    private readonly int _maxPayloadBytes;
    private readonly string _logPrefix;
    private readonly Func<TEntry, long> _getAccessTime;
    private readonly Action<TEntry, long> _setAccessTime;
    private readonly Func<TEntry, TEntry> _cloneEntry;
    private readonly Func<Dictionary<string, TEntry>, string> _serialize;
    private readonly Func<string, Dictionary<string, TEntry>> _deserialize;
    private readonly string _emptyJson;

    private Dictionary<string, TEntry> _entries = new(StringComparer.Ordinal);
    private bool _dirty;
    private long _generation;
    private DispatcherTimer _saveTimer;

    public LruJsonCache(
        int maxPayloadBytes,
        string logPrefix,
        Func<TEntry, long> getAccessTime,
        Action<TEntry, long> setAccessTime,
        Func<TEntry, TEntry> cloneEntry,
        Func<Dictionary<string, TEntry>, string> serialize,
        Func<string, Dictionary<string, TEntry>> deserialize,
        string emptyJson,
        bool createTimerOnConstruct = true)
    {
        _maxPayloadBytes = maxPayloadBytes;
        _logPrefix = logPrefix;
        _getAccessTime = getAccessTime;
        _setAccessTime = setAccessTime;
        _cloneEntry = cloneEntry;
        _serialize = serialize;
        _deserialize = deserialize;
        _emptyJson = emptyJson;
        if (createTimerOnConstruct)
            EnsureTimer();
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public void EnsureTimer()
    {
        if (_saveTimer != null) return;
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _ = FlushAsync();
        };
    }

    private Func<string> _defaultPathProvider;
    public void SetDefaultPathProvider(Func<string> pathProvider) => _defaultPathProvider = pathProvider;

    public bool TryGetAndTouch(string key, out TEntry entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out entry) && entry != null)
            {
                _setAccessTime(entry, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return true;
            }
        }
        entry = null;
        return false;
    }

    public void Put(string key, TEntry entry)
    {
        lock (_gate)
        {
            _entries[key] = entry;
            _dirty = true;
        }
        RestartSaveTimer();
    }

    public bool Remove(string key)
    {
        bool removed;
        lock (_gate)
        {
            removed = _entries.Remove(key);
            if (removed) _dirty = true;
        }
        if (removed) RestartSaveTimer();
        return removed;
    }

    public void Load(string path)
    {
        if (!File.Exists(path))
        {
            lock (_gate)
            {
                _entries = new(StringComparer.Ordinal);
                _dirty = false;
                _generation++;
            }
            return;
        }

        Dictionary<string, TEntry> loaded;
        try
        {
            var text = File.ReadAllText(path);
            loaded = _deserialize(text) ?? new(StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            Logger.Log($"{_logPrefix} load failed: {ex.Message}");
            try
            {
                var corruptPath = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
                File.Copy(path, corruptPath, overwrite: true);
                Logger.Log($"Backed up corrupt {_logPrefix} to {corruptPath}");
            }
            catch (Exception copyEx)
            {
                Logger.Log($"Failed to backup corrupt {_logPrefix}: {copyEx.Message}");
            }
            loaded = new(StringComparer.Ordinal);
        }

        lock (_gate)
        {
            _entries = new Dictionary<string, TEntry>(loaded, StringComparer.Ordinal);
            _dirty = false;
            _generation++;
        }
    }

    public void Clear(string path, bool deleteFile)
    {
        long gen;
        lock (_gate)
        {
            _entries.Clear();
            _dirty = false;
            gen = ++_generation;
        }
        StopSaveTimer();

        if (deleteFile)
        {
            lock (_diskWriteGate)
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch (Exception ex)
                {
                    Logger.Log($"{_logPrefix} clear failed: {ex.Message}");
                }
            }
        }
        else
        {
            SaveSnapshot(new Dictionary<string, TEntry>(StringComparer.Ordinal), path, gen);
        }
    }

    public void Flush(string path)
    {
        Dictionary<string, TEntry> snapshot;
        long gen;
        lock (_gate)
        {
            if (!_dirty) return;
            _dirty = false;
            gen = _generation;
            snapshot = CloneSnapshotLocked();
        }
        SaveSnapshot(snapshot, path, gen);
    }

    public Task FlushAsync()
    {
        var path = _defaultPathProvider?.Invoke();
        return string.IsNullOrEmpty(path) ? Task.CompletedTask : FlushAsync(path);
    }

    public Task FlushAsync(string path)
    {
        Dictionary<string, TEntry> snapshot;
        long gen;
        lock (_gate)
        {
            if (!_dirty) return Task.CompletedTask;
            _dirty = false;
            gen = _generation;
            snapshot = CloneSnapshotLocked();
        }
        return Task.Run(() => SaveSnapshot(snapshot, path, gen));
    }

    private Dictionary<string, TEntry> CloneSnapshotLocked()
    {
        var snapshot = new Dictionary<string, TEntry>(_entries.Count, StringComparer.Ordinal);
        foreach (var kv in _entries)
        {
            if (kv.Value != null)
                snapshot[kv.Key] = _cloneEntry(kv.Value);
        }
        return snapshot;
    }

    private void RestartSaveTimer()
    {
        if (_saveTimer == null) return;
        try
        {
            if (_saveTimer.Dispatcher.CheckAccess())
            {
                _saveTimer.Stop();
                _saveTimer.Start();
            }
            else
            {
                _saveTimer.Dispatcher.BeginInvoke(() =>
                {
                    _saveTimer.Stop();
                    _saveTimer.Start();
                });
            }
        }
        catch
        {
            _ = FlushAsync();
        }
    }

    private void StopSaveTimer()
    {
        if (_saveTimer == null) return;
        try
        {
            if (_saveTimer.Dispatcher.CheckAccess())
                _saveTimer.Stop();
            else
                _saveTimer.Dispatcher.BeginInvoke(() => _saveTimer.Stop());
        }
        catch { }
    }

    private void SaveSnapshot(Dictionary<string, TEntry> snapshot, string path, long expectedGeneration)
    {
        lock (_diskWriteGate)
        {
            if (Volatile.Read(ref _generation) != expectedGeneration)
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
                    json = _serialize(snapshot);
                    if (Encoding.UTF8.GetByteCount(json) <= _maxPayloadBytes) break;
                    if (snapshot.Count == 0) break;

                    int drop = Math.Max(1, snapshot.Count / 20);
                    foreach (var kv in snapshot.OrderBy(kv => _getAccessTime(kv.Value)).Take(drop).ToList())
                    {
                        evictedKeys.Add((kv.Key, _getAccessTime(kv.Value)));
                        snapshot.Remove(kv.Key);
                    }
                    if (snapshot.Count == 0)
                    {
                        json = _emptyJson;
                        break;
                    }
                }

                AtomicFile.WriteAllTextAtomic(path, json);

                if (evictedKeys.Count > 0)
                {
                    lock (_gate)
                    {
                        if (Volatile.Read(ref _generation) == expectedGeneration)
                        {
                            foreach (var (evKey, evictedA) in evictedKeys)
                            {
                                if (_entries.TryGetValue(evKey, out var current) && _getAccessTime(current) <= evictedA)
                                    _entries.Remove(evKey);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"{_logPrefix} save failed: {ex.Message}");
            }
        }
    }
}
