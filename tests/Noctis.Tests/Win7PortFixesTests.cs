using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

public class Win7PortFixesTests
{
    [Theory]
    [InlineData(Win7MediaKeyService.AppCommandMediaPlayPause, Win7MediaKeyService.MediaKeyAction.PlayPause)]
    [InlineData(Win7MediaKeyService.AppCommandMediaPlay, Win7MediaKeyService.MediaKeyAction.PlayOnly)]
    [InlineData(Win7MediaKeyService.AppCommandMediaPause, Win7MediaKeyService.MediaKeyAction.PauseOnly)]
    [InlineData(Win7MediaKeyService.AppCommandMediaNextTrack, Win7MediaKeyService.MediaKeyAction.NextTrack)]
    [InlineData(Win7MediaKeyService.AppCommandMediaPreviousTrack, Win7MediaKeyService.MediaKeyAction.PreviousTrack)]
    [InlineData(Win7MediaKeyService.AppCommandMediaStop, Win7MediaKeyService.MediaKeyAction.Stop)]
    [InlineData(999, Win7MediaKeyService.MediaKeyAction.None)]
    public void Win7MediaKeys_MapAppCommand_HandlesStandardCommands(int command, Win7MediaKeyService.MediaKeyAction expected)
    {
        var lParam = (IntPtr)(command << 16);
        Assert.Equal(command, Win7MediaKeyService.ExtractAppCommand(lParam));
        Assert.Equal(expected, Win7MediaKeyService.MapAppCommand(command));
    }

    [Theory]
    [InlineData(Win7MediaKeyService.HotkeyIdPlayPause, Win7MediaKeyService.MediaKeyAction.PlayPause)]
    [InlineData(Win7MediaKeyService.HotkeyIdNext, Win7MediaKeyService.MediaKeyAction.NextTrack)]
    [InlineData(Win7MediaKeyService.HotkeyIdPrev, Win7MediaKeyService.MediaKeyAction.PreviousTrack)]
    [InlineData(Win7MediaKeyService.HotkeyIdStop, Win7MediaKeyService.MediaKeyAction.Stop)]
    [InlineData(0, Win7MediaKeyService.MediaKeyAction.None)]
    public void Win7MediaKeys_MapHotKeyId_HandlesRegisteredIds(int id, Win7MediaKeyService.MediaKeyAction expected)
    {
        Assert.Equal(expected, Win7MediaKeyService.MapHotKeyId(id));
    }

    [Fact]
    public void FileWarmer_GentleMode_AdaptsDelayAndLowRamLimit()
    {
        Assert.Equal(PlaybackFileWarmer.GentleDefaultDelayMs, PlaybackFileWarmer.EffectiveStartDelayMs(0, gentle: true));
        Assert.Equal(250, PlaybackFileWarmer.EffectiveStartDelayMs(250, gentle: true));
        Assert.Equal(0, PlaybackFileWarmer.EffectiveStartDelayMs(0, gentle: false));

        Assert.Equal(PlaybackFileWarmer.GentleLowRamMaxBytes, PlaybackFileWarmer.EffectiveMaxBytes(gentle: true, 4L * 1024 * 1024 * 1024));
        Assert.Equal(PlaybackFileWarmer.MaxBytes, PlaybackFileWarmer.EffectiveMaxBytes(gentle: true, 16L * 1024 * 1024 * 1024));
        Assert.Equal(PlaybackFileWarmer.MaxBytes, PlaybackFileWarmer.EffectiveMaxBytes(gentle: false, 4L * 1024 * 1024 * 1024));
    }

    [Theory]
    [InlineData("1.8.0", "1.8.0")]
    [InlineData("1.8.0.0", "1.8.0")]
    [InlineData("1.8.0.1", "1.8.0.1")]
    [InlineData("1.6.9.4", "1.6.9.4")]
    public void FourPartVersions_StayDistinctWhileHidingZeroRevision(string raw, string formatted)
    {
        var parsed = Version.Parse(raw);
        Assert.Equal(formatted, UpdateService.FormatVersion(parsed));
    }

    [Fact]
    public void FourPartVersions_IsSameVersionDistinguishesHotfixes()
    {
        var v180 = new Version(1, 8, 0, 0);
        Assert.True(SettingsViewModel.IsSameVersion(Version.Parse("1.8.0"), v180));
        Assert.False(SettingsViewModel.IsSameVersion(Version.Parse("1.8.0.1"), v180));
    }
}
