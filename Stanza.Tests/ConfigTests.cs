using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Stanza.Models;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

public class ConfigTests
{
    [Fact]
    public void DefaultConfig_SerializesAndRoundTrips()
    {
        var config = new AppConfig();
        var json = JsonSerializer.Serialize(config);
        var deserialized = JsonSerializer.Deserialize<AppConfig>(json);

        Assert.NotNull(deserialized);
        Assert.Null(deserialized.chipX);
        Assert.Null(deserialized.chipY);
        Assert.Null(deserialized.taskbarX);
        Assert.Null(deserialized.taskbarY);
    }

    [Fact]
    public void NullPositions_SurviveRoundTrip()
    {
        var config = new AppConfig
        {
            chipX = null,
            chipY = null,
            taskbarX = null
        };
        var json = JsonSerializer.Serialize(config);
        var deserialized = JsonSerializer.Deserialize<AppConfig>(json);

        Assert.NotNull(deserialized);
        Assert.Null(deserialized.chipX);
        Assert.Null(deserialized.chipY);
        Assert.Null(deserialized.taskbarX);
    }

    [Fact]
    public void SpecificPositions_SurviveRoundTrip()
    {
        var config = new AppConfig
        {
            chipX = 150.5,
            chipY = 200.25,
            taskbarX = 450.0
        };
        var json = JsonSerializer.Serialize(config);
        var deserialized = JsonSerializer.Deserialize<AppConfig>(json);

        Assert.NotNull(deserialized);
        Assert.Equal(150.5, deserialized.chipX);
        Assert.Equal(200.25, deserialized.chipY);
        Assert.Equal(450.0, deserialized.taskbarX);
    }

    [Fact]
    public void CompactSkipMode_DefaultsToHoverAndRoundTrips()
    {
        var config = new AppConfig();
        Assert.Equal("hover", config.compactSkipMode);

        config.compactSkipMode = "always";
        var json = JsonSerializer.Serialize(config);
        var deserialized = JsonSerializer.Deserialize<AppConfig>(json);

        Assert.NotNull(deserialized);
        Assert.Equal("always", deserialized.compactSkipMode);
    }

    [Fact]
    public void AtomicFile_WritesAndReplacesWithBackup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "StanzaTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var targetFile = Path.Combine(tempDir, "config.json");

        try
        {
            AtomicFile.WriteAllTextAtomic(targetFile, "{\"test\": 1}");
            Assert.True(File.Exists(targetFile));
            Assert.Equal("{\"test\": 1}", File.ReadAllText(targetFile));
            Assert.False(File.Exists(targetFile + ".tmp"));

            AtomicFile.WriteAllTextAtomic(targetFile, "{\"test\": 2}");
            Assert.True(File.Exists(targetFile));
            Assert.Equal("{\"test\": 2}", File.ReadAllText(targetFile));
            Assert.True(File.Exists(targetFile + ".bak"));
            Assert.Equal("{\"test\": 1}", File.ReadAllText(targetFile + ".bak"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void AtomicFile_ConcurrentWritesToSamePath_DoNotCollideOrLeaveTemps()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "StanzaTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var targetFile = Path.Combine(tempDir, "lyrics-cache.json");

        try
        {
            Parallel.For(0, 24, i =>
            {
                AtomicFile.WriteAllTextAtomic(targetFile, $"{{\"seq\":{i}}}");
            });

            Assert.True(File.Exists(targetFile));
            using var doc = JsonDocument.Parse(File.ReadAllText(targetFile));
            Assert.True(doc.RootElement.TryGetProperty("seq", out _));
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }
}
