using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

public class HotkeyTests
{
    [Fact]
    public void TryParse_CtrlAltF10_Succeeds()
    {
        Assert.True(HotkeyService.TryParse("Ctrl+Alt+F10", out uint mods, out uint vk));
        Assert.Equal(0x3u, mods); // MOD_ALT (1) | MOD_CONTROL (2)
        Assert.Equal(0x79u, vk);  // VK_F10 = 0x79
    }

    [Fact]
    public void TryParse_CtrlAlt1_Succeeds()
    {
        Assert.True(HotkeyService.TryParse("Ctrl+Alt+1", out uint mods, out uint vk));
        Assert.Equal(0x3u, mods);
        Assert.Equal(0x31u, vk);  // '1' = 0x31
    }

    [Fact]
    public void TryParse_CtrlAltNumPad1_Succeeds()
    {
        Assert.True(HotkeyService.TryParse("Ctrl+Alt+NumPad1", out uint mods, out uint vk));
        Assert.Equal(0x3u, mods);
        Assert.Equal(0x61u, vk);  // VK_NUMPAD1 = 0x61
    }

    [Fact]
    public void TryParse_F5NoModifier_IsRejected()
    {
        Assert.False(HotkeyService.TryParse("F5", out uint mods, out uint vk));
        Assert.Equal(0u, mods);
    }

    [Theory]
    [InlineData("Ctrl+Space", 0x20)]
    [InlineData("Alt+Tab", 0x09)]
    [InlineData("Shift+Return", 0x0D)]
    [InlineData("Ctrl+Enter", 0x0D)]
    [InlineData("Win+Left", 0x25)]
    [InlineData("Ctrl+Up", 0x26)]
    [InlineData("Ctrl+Right", 0x27)]
    [InlineData("Ctrl+Down", 0x28)]
    [InlineData("Ctrl+D0", 0x30)]
    [InlineData("Ctrl+D9", 0x39)]
    [InlineData("Ctrl+F1", 0x70)]
    [InlineData("Ctrl+F12", 0x7B)]
    [InlineData("Ctrl+F24", 0x87)]
    public void TryParse_SpecialKeys_Succeed(string shortcut, uint expectedVk)
    {
        Assert.True(HotkeyService.TryParse(shortcut, out uint mods, out uint vk));
        Assert.True(mods != 0);
        Assert.Equal(expectedVk, vk);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+InvalidKeyName")]
    [InlineData("Ctrl+é")]
    [InlineData("Ctrl+۱")]
    [InlineData("Ctrl+α")]
    public void TryParse_InvalidShortcuts_AreRejected(string shortcut)
    {
        Assert.False(HotkeyService.TryParse(shortcut, out _, out _));
    }

    [Fact]
    public void Register_WithoutAttachedWindow_RejectsNonEmptyAndAllowsEmpty()
    {
        using var svc = new HotkeyService();
        Assert.Equal(HotkeyResult.Ok, svc.Register(""));
        Assert.Equal(HotkeyResult.Ok, svc.Register("   "));
        Assert.Equal(HotkeyResult.Invalid, svc.Register("Ctrl+Alt+F10"));
    }
}
