// language: C#, file: LoggerTests.cs, runtime: .NET 9, target: Windows 10/11 x64
using System.IO;
using Stanza.Models;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

[Collection("LyricsService")]
public class LoggerTests
{
    private static string ReadLogFile()
    {
        using var stream = new FileStream(Logger.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void Init_CreatesDataDirectoryAndHeader()
    {
        Logger.Init();
        Assert.NotNull(Logger.Path);
        Assert.True(File.Exists(Logger.Path));

        var content = ReadLogFile();
        Assert.Contains("Stanza log", content);
    }

    [Fact]
    public void LogVerbose_WhenDisabled_DoesNotWriteTrackMetadata()
    {
        App.Config = new AppConfig { verboseLogging = false };

        Logger.Init();
        string secretTrack = "PrivateTrackName_" + Guid.NewGuid();
        Logger.LogVerbose(secretTrack);

        var content = ReadLogFile();
        Assert.DoesNotContain(secretTrack, content);
    }

    [Fact]
    public void LogVerbose_WhenEnabled_WritesTrackMetadata()
    {
        App.Config = new AppConfig { verboseLogging = true };

        Logger.Init();
        string secretTrack = "PrivateTrackName_" + Guid.NewGuid();
        Logger.LogVerbose(secretTrack);

        var content = ReadLogFile();
        Assert.Contains(secretTrack, content);

        // Reset config back to default
        App.Config.verboseLogging = false;
    }
}
