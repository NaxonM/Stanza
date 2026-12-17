// language: C#, file: Services/AtomicFile.cs, runtime: .NET 9, target: Windows 10/11 x64
using System.Collections.Concurrent;
using System.IO;

namespace Stanza.Services;

public static class AtomicFile
{
    private static readonly ConcurrentDictionary<string, object> PathLocks = new(StringComparer.OrdinalIgnoreCase);

    public static void WriteAllTextAtomic(string path, string text)
    {
        var fullPath = Path.GetFullPath(path);
        var gate = PathLocks.GetOrAdd(fullPath, _ => new object());

        lock (gate)
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tmp = $"{fullPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, text);

                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(fullPath))
                        {
                            var bak = fullPath + ".bak";
                            File.Replace(tmp, fullPath, bak);
                        }
                        else
                        {
                            File.Move(tmp, fullPath, overwrite: true);
                        }
                        break;
                    }
                    catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
                    {
                        Thread.Sleep(15);
                    }
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tmp))
                        File.Delete(tmp);
                }
                catch { }
            }
        }
    }
}
