using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

public class BetaFeaturesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisBetaTests", Guid.NewGuid().ToString("N"));

    public BetaFeaturesTests()
    {
        Directory.CreateDirectory(_root);
        BetaFeaturesConfig.Reset();
    }

    public void Dispose()
    {
        BetaFeaturesConfig.Reset();
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void BetaSettings_AllDefaultToOff_AndResetCleanly()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.BetaPreloadNextVideo);
        Assert.False(defaults.BetaShareVideoStream);
        Assert.False(defaults.BetaSmoothVideoSync);
        Assert.False(defaults.BetaSeekBackgroundVideoWithSong);
        Assert.False(defaults.BetaGentleHddFileCaching);
        Assert.False(defaults.BetaSmartAnimatedCoverThreads);
        Assert.False(defaults.BetaLowOverheadTrackSwitch);

        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        vm.BetaPreloadNextVideo = true;
        vm.BetaShareVideoStream = true;
        vm.BetaSmoothVideoSync = true;
        vm.BetaSeekBackgroundVideoWithSong = true;
        vm.BetaGentleHddFileCaching = true;
        vm.BetaSmartAnimatedCoverThreads = true;
        vm.BetaLowOverheadTrackSwitch = true;

        Assert.True(BetaFeaturesConfig.PreloadNextVideo);
        Assert.True(BetaFeaturesConfig.SeekBackgroundVideoWithSong);

        vm.ResetBetaFeaturesCommand.Execute(null);

        Assert.False(vm.BetaPreloadNextVideo);
        Assert.False(vm.BetaShareVideoStream);
        Assert.False(vm.BetaSmoothVideoSync);
        Assert.False(vm.BetaSeekBackgroundVideoWithSong);
        Assert.False(vm.BetaGentleHddFileCaching);
        Assert.False(vm.BetaSmartAnimatedCoverThreads);
        Assert.False(vm.BetaLowOverheadTrackSwitch);
        Assert.False(BetaFeaturesConfig.PreloadNextVideo);
        Assert.False(BetaFeaturesConfig.SeekBackgroundVideoWithSong);
    }

    [Theory]
    // Shorter video (20s) under a longer song (90s): modulo loops cleanly across seam & seeks.
    [InlineData(false, 5000, 5000, 20000, false, VideoBackdrop.SyncAction.None, 5000, 1.0)]
    [InlineData(false, 19950, 20050, 20000, false, VideoBackdrop.SyncAction.None, 50, 1.0)]
    [InlineData(false, 1000, 75000, 20000, false, VideoBackdrop.SyncAction.Seek, 15000, 1.0)]
    [InlineData(true, 20000, 25000, 20000, false, VideoBackdrop.SyncAction.Restart, 5000, 1.0)]
    // Longer video (120s) tracks 1:1 while song runs and resets cleanly when trackEpoch forces 00:00.
    [InlineData(false, 45100, 45000, 120000, false, VideoBackdrop.SyncAction.None, 45000, 0.97)]
    [InlineData(false, 45000, 45150, 120000, false, VideoBackdrop.SyncAction.None, 45150, 1.03)]
    [InlineData(false, 60000, 0, 120000, true, VideoBackdrop.SyncAction.Seek, 0, 1.0)]
    public void EvaluateSync_HandlesLoopWrappingAndSmoothRateNudges(
        bool ended, long timeMs, long targetMs, long lengthMs, bool force,
        VideoBackdrop.SyncAction expectedAction, long expectedTargetMs, double expectedRate)
    {
        var decision = VideoBackdrop.EvaluateSync(
            ended, timeMs, targetMs, lengthMs, force, loopWithTrack: true, smoothSync: true);

        Assert.Equal(expectedAction, decision.Action);
        Assert.Equal(expectedTargetMs, decision.TargetMs);
        Assert.Equal(expectedRate, decision.RateMultiplier, precision: 3);
    }

    [Fact]
    public void PlaybackFileWarmer_GentlePolicy_ProtectsLowRamAndRespectsStartDelay()
    {
        Assert.Equal(PlaybackFileWarmer.GentleLowRamMaxBytes,
            PlaybackFileWarmer.EffectiveMaxBytes(gentle: true, 4L * 1024 * 1024 * 1024));
        Assert.Equal(PlaybackFileWarmer.MaxBytes,
            PlaybackFileWarmer.EffectiveMaxBytes(gentle: true, 16L * 1024 * 1024 * 1024));
        Assert.Equal(PlaybackFileWarmer.MaxBytes,
            PlaybackFileWarmer.EffectiveMaxBytes(gentle: false, 4L * 1024 * 1024 * 1024));

        Assert.Equal(PlaybackFileWarmer.GentleDefaultDelayMs,
            PlaybackFileWarmer.EffectiveStartDelayMs(0, gentle: true));
        Assert.Equal(0,
            PlaybackFileWarmer.EffectiveStartDelayMs(0, gentle: false));
    }

    [Fact]
    public async Task PlaybackFileWarmer_GentleMode_ReadsFullSmallFileWithoutErrors()
    {
        var path = Path.Combine(_root, "sample.flac");
        File.WriteAllBytes(path, new byte[2_200_000]);

        using var warmer = new PlaybackFileWarmer(startDelayMs: 0, gentleOverride: true);
        warmer.Warm(path);
        warmer.StartNow();
        await warmer.Current.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2_200_000, warmer.BytesRead);
    }

    [Fact]
    public void ResolveLoopSyncedDecision_SuppressesKeyframeSeekStormsWhileAllowingExplicitSeeks()
    {
        var rawSeek = new VideoBackdrop.SyncDecision(VideoBackdrop.SyncAction.Seek, 15000, 1.0);

        // Inside post-seek cooldown: suppress unforced seek so H.264 decoder can emit clean I+P frames.
        var cooled = VideoBackdrop.ResolveLoopSyncedDecision(
            rawSeek, timeMs: 13500, lengthMs: 20000, force: false, loopWithTrack: true, msSinceLastSeek: 500, lastSeekTargetMs: 15000);
        Assert.Equal(VideoBackdrop.SyncAction.None, cooled.Action);
        Assert.Equal(1.0, cooled.RateMultiplier, precision: 3);

        // Outside cooldown, typical GOP keyframe offset (<= 2200ms): keep 1.0x rate instead of
        // hard-seeking or clock-bending (which causes LibVLC 3 vout ~30ms judder).
        var steady = VideoBackdrop.ResolveLoopSyncedDecision(
            rawSeek, timeMs: 13800, lengthMs: 20000, force: false, loopWithTrack: true, msSinceLastSeek: 3000, lastSeekTargetMs: 10000);
        Assert.Equal(VideoBackdrop.SyncAction.None, steady.Action);
        Assert.Equal(1.0, steady.RateMultiplier, precision: 3);

        // Also strip 1.03x/0.97x rate nudges from EvaluateSync during loop playback.
        var rawNudge = new VideoBackdrop.SyncDecision(VideoBackdrop.SyncAction.None, 14000, 1.03);
        var stabilized = VideoBackdrop.ResolveLoopSyncedDecision(
            rawNudge, timeMs: 13900, lengthMs: 20000, force: false, loopWithTrack: true, msSinceLastSeek: 3000, lastSeekTargetMs: 10000);
        Assert.Equal(VideoBackdrop.SyncAction.None, stabilized.Action);
        Assert.Equal(1.0, stabilized.RateMultiplier, precision: 3);

        // Post-seek frame filter drops up to N transitional macroblock frames within window,
        // and immediately disarms when paused or window expires.
        int dropCount = 2;
        Assert.True(VideoDecodeSession.ShouldSuppressPostSeekFrame(ref dropCount, nowTick: 1050, suppressUntilTick: 1280, paused: false));
        Assert.True(VideoDecodeSession.ShouldSuppressPostSeekFrame(ref dropCount, nowTick: 1090, suppressUntilTick: 1280, paused: false));
        Assert.False(VideoDecodeSession.ShouldSuppressPostSeekFrame(ref dropCount, nowTick: 1130, suppressUntilTick: 1280, paused: false));

        int expiredCount = 3;
        Assert.False(VideoDecodeSession.ShouldSuppressPostSeekFrame(ref expiredCount, nowTick: 1300, suppressUntilTick: 1280, paused: false));
        Assert.Equal(0, expiredCount);

        int pausedCount = 3;
        Assert.False(VideoDecodeSession.ShouldSuppressPostSeekFrame(ref pausedCount, nowTick: 1050, suppressUntilTick: 1280, paused: true));
        Assert.Equal(0, pausedCount);

        // Explicit seek / track reset (force: true) always executes immediately.
        var forced = VideoBackdrop.ResolveLoopSyncedDecision(
            rawSeek, timeMs: 13800, lengthMs: 20000, force: true, loopWithTrack: true, msSinceLastSeek: 100, lastSeekTargetMs: 15000);
        Assert.Equal(VideoBackdrop.SyncAction.Seek, forced.Action);
        Assert.Equal(15000, forced.TargetMs);

        // Large genuine divergence outside cooldown still re-syncs cleanly.
        var bigDrift = VideoBackdrop.ResolveLoopSyncedDecision(
            rawSeek, timeMs: 5000, lengthMs: 20000, force: false, loopWithTrack: true, msSinceLastSeek: 6000, lastSeekTargetMs: 5000);
        Assert.Equal(VideoBackdrop.SyncAction.Seek, bigDrift.Action);
    }

    [Fact]
    public void SeekBackgroundVideoWithSong_HoldsWhileStoppedOrPaused_AndBumpsSeekEpoch()
    {
        var trackPath = Path.Combine(_root, "track.mp3");
        File.WriteAllBytes(trackPath, new byte[64]);
        var audio = new FakeAudioPlayer();
        var lib = new FakeLibraryService();
        var track = new Track { Title = "Hong Kong", Artist = "The Weeknd", FilePath = trackPath, Duration = TimeSpan.FromMinutes(3) };
        lib.Tracks.Add(track);
        var player = new PlayerViewModel(audio, lib, new TestPersistenceService(), new FakeAnimatedCoverService());

        Assert.False(player.LyricsBackgroundHoldsWhilePaused);

        player.BetaSeekBackgroundVideoWithSong = true;
        // Stopped at 00:00 while Seek Sync is active: hold paused at 00:00 rather than free-playing.
        Assert.True(player.LyricsBackgroundHoldsWhilePaused);

        player.ReplaceQueueAndPlay(new[] { track }, 0);
        Assert.False(player.LyricsBackgroundHoldsWhilePaused);

        player.PlayPauseCommand.Execute(null); // Pause
        Assert.True(player.LyricsBackgroundHoldsWhilePaused);

        var epochBefore = player.VideoSeekEpoch;
        player.SeekTo(TimeSpan.FromSeconds(45));
        Assert.True(player.VideoSeekEpoch > epochBefore);
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
