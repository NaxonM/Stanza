// language: C#, file: Services/SecretStore.cs, runtime: .NET 9, target: Windows 10/11 x64
// Stores user-supplied API keys encrypted with Windows DPAPI (CurrentUser scope)
// in %APPDATA%\Stanza\ai-key.bin so config.json never contains secrets.
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Stanza.Models;

namespace Stanza.Services;

public static class SecretStore
{
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly object _fileGate = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] ProtectBytes(byte[] plain)
    {
        if (plain == null || plain.Length == 0) return Array.Empty<byte>();
        var inBlob = new DataBlob { cbData = plain.Length, pbData = Marshal.AllocHGlobal(plain.Length) };
        DataBlob outBlob = default;
        try
        {
            Marshal.Copy(plain, 0, inBlob.pbData, plain.Length);
            if (!CryptProtectData(ref inBlob, "Stanza BYOK", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out outBlob))
            {
                throw new InvalidOperationException($"DPAPI Protect failed: 0x{Marshal.GetLastWin32Error():X}");
            }
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero)
            {
                Marshal.Copy(new byte[plain.Length], 0, inBlob.pbData, plain.Length);
                Marshal.FreeHGlobal(inBlob.pbData);
            }
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    public static byte[] UnprotectBytes(byte[] cipher)
    {
        if (cipher == null || cipher.Length == 0) return Array.Empty<byte>();
        var inBlob = new DataBlob { cbData = cipher.Length, pbData = Marshal.AllocHGlobal(cipher.Length) };
        DataBlob outBlob = default;
        try
        {
            Marshal.Copy(cipher, 0, inBlob.pbData, cipher.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out outBlob))
            {
                throw new InvalidOperationException($"DPAPI Unprotect failed: 0x{Marshal.GetLastWin32Error():X}");
            }
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero)
            {
                Marshal.Copy(new byte[outBlob.cbData], 0, outBlob.pbData, outBlob.cbData);
                LocalFree(outBlob.pbData);
            }
        }
    }

    public static void SaveApiKey(string apiKey, string path = null)
    {
        path ??= AppConfig.AiKeyPath;
        var trimmed = (apiKey ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            ClearApiKey(path);
            return;
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var protectedBytes = ProtectBytes(Encoding.UTF8.GetBytes(trimmed));
        var tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        lock (_fileGate)
        {
            try
            {
                File.WriteAllBytes(tmp, protectedBytes);
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(tmp, path, overwrite: true);
                        break;
                    }
                    catch (Exception ex) when (attempt < 5 && ex is UnauthorizedAccessException or IOException)
                    {
                        Thread.Sleep(15);
                    }
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch { }
            }
        }
    }

    public static string LoadApiKey(string path = null)
    {
        path ??= AppConfig.AiKeyPath;
        lock (_fileGate)
        {
            if (!File.Exists(path)) return "";
            try
            {
                var cipher = File.ReadAllBytes(path);
                if (cipher.Length == 0) return "";
                return Encoding.UTF8.GetString(UnprotectBytes(cipher));
            }
            catch (Exception ex)
            {
                Logger.Log($"SecretStore.LoadApiKey failed: {ex.Message}");
                return "";
            }
        }
    }

    public static List<string> ParseKeys(string raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in raw.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                list.Add(trimmed);
        }
        return list;
    }

    public static List<string> LoadApiKeys(string path = null) => ParseKeys(LoadApiKey(path));

    public static bool HasApiKey(string path = null) => LoadApiKeys(path).Count > 0;

    public static void ClearApiKey(string path = null)
    {
        path ??= AppConfig.AiKeyPath;
        lock (_fileGate)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Logger.Log($"SecretStore.ClearApiKey failed: {ex.Message}");
            }
        }
    }
}
