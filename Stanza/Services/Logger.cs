// language: C#, file: Services/Logger.cs, runtime: .NET 9, target: Windows 10/11 x64
// Lightweight file logger for diagnosing startup/render issues. Writes to
// %APPDATA%\Stanza\log.txt (kept short — last 200 lines).
using System.IO;
using Stanza.Models;

namespace Stanza.Services;

public static class Logger
{
    private static readonly object Gate = new();
    private static string _path;
    private static int _writeCount;

    public static string Path => _path;

    public static void Init()
    {
        try
        {
            Directory.CreateDirectory(AppConfig.DataDir);
            _path = System.IO.Path.Combine(AppConfig.DataDir, "log.txt");
            File.WriteAllLines(_path, new[] { $"— Stanza log {DateTime.Now:yyyy-MM-dd HH:mm:ss} —" });
            _writeCount = 0;
        }
        catch { }
    }

    public static void Log(string msg)
    {
        try
        {
            if (_path == null) return;
            lock (Gate)
            {
                File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss.fff} {msg}\n");
                _writeCount++;
                if (_writeCount >= 50)
                {
                    _writeCount = 0;
                    if (File.Exists(_path))
                    {
                        var lines = File.ReadAllLines(_path);
                        if (lines.Length > 200)
                            File.WriteAllLines(_path, lines[^200..]);
                    }
                }
            }
        }
        catch { }
    }

    public static void LogVerbose(string msg)
    {
        if (App.Config?.verboseLogging != true) return;
        Log(msg);
    }
}
