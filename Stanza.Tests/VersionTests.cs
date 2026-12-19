// language: C#, file: VersionTests.cs, runtime: .NET 9, target: Windows 10/11 x64
using Xunit;
using Stanza.Services;

namespace Stanza.Tests;

public class VersionTests
{
    [Fact]
    public void VersionString_ReturnsInformationalVersionFromCsproj()
    {
        Assert.NotNull(App.VersionString);
        Assert.False(string.IsNullOrWhiteSpace(App.VersionString));
        Assert.Equal("1.2.3", App.VersionString);
    }

    [Fact]
    public void LyricsService_ClientId_UsesVersionString()
    {
        Assert.StartsWith("Stanza/", LyricsService.ClientId);
        Assert.Contains(App.VersionString, LyricsService.ClientId);
        Assert.Equal($"Stanza/{App.VersionString} (https://github.com/NaxonM/Stanza)", LyricsService.ClientId);
    }

    [Theory]
    [InlineData("v1.0.1", "1.0.0", true)]
    [InlineData("1.1.0", "1.0.0", true)]
    [InlineData("v1.0.0", "1.0.0", false)]
    [InlineData("v0.9.9", "1.0.0", false)]
    [InlineData("v1.0.0-beta.1", "1.0.0", false)]
    [InlineData("v1.0.0", "1.0.0-beta.1", true)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.1", true)]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2", true)]
    [InlineData("1.0.0-rc.1", "1.0.0-beta.9", true)]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha", true)]
    [InlineData("1.0.0-1", "1.0.0-alpha", false)]
    [InlineData("1.0.0-alpha", "1.0.0-1", true)]
    [InlineData("1.0.0.1", "1.0.0", true)]
    [InlineData("1.0.0.0", "1.0.0", false)]
    [InlineData("1.0.0", "1.0.0.1", false)]
    [InlineData("1.0.0+build.5", "1.0.0+build.1", false)]
    [InlineData("1.0.1+build.1", "1.0.0+build.9", true)]
    [InlineData("", "1.0.0", false)]
    public void UpdateService_IsNewerVersion_ComparesSemVerTags(string latest, string current, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsNewerVersion(latest, current));
    }

    [Fact]
    public void UpdateService_TryParseVersion_PreservesRevisionAndPreRelease()
    {
        Assert.True(UpdateService.TryParseVersion("v1.2.3.4-rc.1+build.9", out var ver, out var pre));
        Assert.Equal(new Version(1, 2, 3, 4), ver);
        Assert.Equal("rc.1", pre);

        Assert.False(UpdateService.TryParseVersion("1.0.0-", out _, out _));
    }

    [Fact]
    public async Task UpdateService_CheckForUpdatesAsync_HonorsCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var before = UpdateService.Instance.LastResult;
        var res = await UpdateService.Instance.CheckForUpdatesAsync(cts.Token);
        Assert.Same(before, res);
    }

    [Theory]
    [InlineData("https://github.com/NaxonM/Stanza/releases/tag/v1.2.0", true)]
    [InlineData("https://api.github.com/repos/NaxonM/Stanza", true)]
    [InlineData("http://github.com/NaxonM/Stanza/releases", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData("ms-msdt:/id", false)]
    [InlineData("https://evil.com/github.com", false)]
    [InlineData("", false)]
    public void UpdateService_IsSafeExternalReleaseUrl_AllowsOnlyHttpsGitHub(string url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsSafeExternalReleaseUrl(url));
    }
}
