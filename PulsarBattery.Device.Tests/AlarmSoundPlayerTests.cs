using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class AlarmSoundPlayerTests
{
    private static readonly Uri Sound = new("file:///C:/Sounds/battery.wav");
    private static readonly Uri Fallback = new("file:///C:/Windows/Media/Alarm02.wav");
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(3);

    [Fact]
    public void DefaultOutputStartsImmediatelyWithoutEnumeratingDevices()
    {
        var playback = new FakePlayback();
        using var player = new AlarmSoundPlayer(
            () => throw new InvalidOperationException("Default playback must not enumerate devices."),
            uri =>
            {
                Assert.Equal(Sound, uri);
                return playback;
            });

        Assert.True(player.Play(Sound, allOutputs: false));

        Assert.Equal(1, playback.PlayCount);
    }

    [Fact]
    public async Task AllOutputsPlayOncePerEnabledDeviceWithoutExtraDefaultPlayback()
    {
        var headset = new FakePlayback();
        var speakers = new FakePlayback();
        var ignored = new FakePlayback();
        var defaultPlayback = new FakePlayback();
        using var player = Player(
            [Output("HEADSET", ignored, enabled: false), Output("headset", headset),
                Output("HEADSET", ignored), Output("speakers", speakers), Output("", ignored)],
            defaultPlayback);

        Assert.True(player.Play(Sound, allOutputs: true));
        await player.PendingStart.WaitAsync(TestTimeout);

        Assert.Equal(1, headset.PlayCount);
        Assert.Equal(1, speakers.PlayCount);
        Assert.Equal(0, ignored.PlayCount);
        Assert.Equal(0, defaultPlayback.PlayCount);
    }

    [Fact]
    public async Task OneUnavailableOutputDoesNotPreventOtherOutputsFromPlaying()
    {
        var broken = new FakePlayback { ThrowOnPlay = true };
        var speakers = new FakePlayback();
        var defaultPlayback = new FakePlayback();
        using var player = Player(
            [new("unplugged", true, _ => throw new InvalidOperationException("Output removed.")),
                Output("broken", broken), Output("speakers", speakers)],
            defaultPlayback);

        player.Play(Sound, allOutputs: true);
        await player.PendingStart.WaitAsync(TestTimeout);

        Assert.Equal(1, speakers.PlayCount);
        Assert.Equal(1, broken.DisposeCount);
        Assert.Equal(0, defaultPlayback.PlayCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrFailedDeviceEnumerationFallsBackToDefault(bool enumerationFails)
    {
        var defaultPlayback = new FakePlayback();
        using var player = new AlarmSoundPlayer(
            () => enumerationFails
                ? Task.FromException<IReadOnlyList<AlarmAudioOutput>>(new InvalidOperationException("Enumeration failed."))
                : Task.FromResult<IReadOnlyList<AlarmAudioOutput>>([]),
            _ => defaultPlayback);

        player.Play(Sound, allOutputs: true);
        await player.PendingStart.WaitAsync(TestTimeout);

        Assert.Equal(1, defaultPlayback.PlayCount);
    }

    [Fact]
    public async Task OutputsThatAllFailToStartFallBackToDefaultOnce()
    {
        var broken = new FakePlayback { ThrowOnPlay = true };
        var defaultPlayback = new FakePlayback();
        using var player = Player([Output("broken", broken)], defaultPlayback);

        player.Play(Sound, allOutputs: true);
        await player.PendingStart.WaitAsync(TestTimeout);

        Assert.Equal(1, broken.DisposeCount);
        Assert.Equal(1, defaultPlayback.PlayCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopOrDisposalPreventsLatePlaybackAfterEnumeration(bool dispose)
    {
        var enumeration = new PendingEnumeration();
        var playback = new FakePlayback();
        var defaultPlayback = new FakePlayback();
        using var player = new AlarmSoundPlayer(enumeration.Start, _ => defaultPlayback);
        player.Play(Sound, allOutputs: true);
        var pendingStart = player.PendingStart;
        await enumeration.Started.Task.WaitAsync(TestTimeout);

        if (dispose)
            player.Dispose();
        else
            player.Stop();
        enumeration.Result.SetResult([Output("speakers", playback)]);
        await pendingStart.WaitAsync(TestTimeout);

        Assert.Equal(0, playback.PlayCount);
        Assert.Equal(0, defaultPlayback.PlayCount);
        if (dispose)
            Assert.False(player.Play(Sound, allOutputs: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementIgnoresTheOldEnumerationIncludingItsFallback(bool enumerationFails)
    {
        var enumeration = new PendingEnumeration();
        var oldPlayback = new FakePlayback();
        var replacement = new FakePlayback();
        using var player = new AlarmSoundPlayer(enumeration.Start, _ => replacement);
        player.Play(Sound, allOutputs: true);
        var oldStart = player.PendingStart;
        await enumeration.Started.Task.WaitAsync(TestTimeout);

        Assert.True(player.Play(Sound, allOutputs: false));
        if (enumerationFails)
            enumeration.Result.SetException(new InvalidOperationException("Late enumeration failure."));
        else
            enumeration.Result.SetResult([Output("speakers", oldPlayback)]);
        await oldStart.WaitAsync(TestTimeout);

        Assert.Equal(0, oldPlayback.PlayCount);
        Assert.Equal(1, replacement.PlayCount);
        Assert.Equal(0, replacement.DisposeCount);
    }

    [Fact]
    public async Task CompletionDisposesOnlyTheFinishedOutputAndStopCleansUpTheRest()
    {
        var headset = new FakePlayback();
        var speakers = new FakePlayback();
        using var player = Player([Output("headset", headset), Output("speakers", speakers)]);
        player.Play(Sound, allOutputs: true);
        await player.PendingStart.WaitAsync(TestTimeout);

        headset.Complete();

        Assert.Equal(1, headset.DisposeCount);
        Assert.Equal(0, speakers.DisposeCount);

        player.Stop();
        headset.Complete();

        Assert.Equal(1, headset.DisposeCount);
        Assert.Equal(1, speakers.DisposeCount);
    }

    [Fact]
    public async Task ADisposalFailureDoesNotLeakOtherOutputsOrPreventTheNextAlarm()
    {
        var broken = new FakePlayback { ThrowOnDispose = true };
        var speakers = new FakePlayback();
        var next = new FakePlayback();
        using var player = Player([Output("broken", broken), Output("speakers", speakers)], next);
        player.Play(Sound, allOutputs: true);
        await player.PendingStart.WaitAsync(TestTimeout);

        Assert.True(player.Play(Sound, allOutputs: false));

        Assert.Equal(1, broken.DisposeCount);
        Assert.Equal(1, speakers.DisposeCount);
        Assert.Equal(1, next.PlayCount);
        player.Dispose();
        Assert.Equal(1, next.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SoundThatCannotBePlayedIsReplacedByTheFallbackOnce(bool failsImmediately)
    {
        var playbacks = new List<(Uri Uri, FakePlayback Playback)>();
        using var player = DefaultPlayer(playbacks, uri => failsImmediately && uri == Sound);
        var silentCount = 0;
        player.Silent += (_, _) => silentCount++;

        Assert.True(player.Play(Sound, allOutputs: false, Fallback));
        if (!failsImmediately)
            playbacks[0].Playback.Fail();

        Assert.Equal([Sound, Fallback], playbacks.Select(started => started.Uri));
        Assert.Equal(1, playbacks[0].Playback.DisposeCount);
        Assert.True(player.IsPlaying);
        Assert.Equal(0, silentCount);

        playbacks[1].Playback.Fail();

        Assert.Equal(2, playbacks.Count);
        Assert.False(player.IsPlaying);
        Assert.Equal(1, silentCount);
    }

    [Fact]
    public void FailingFallbackSoundIsNotTriedTwice()
    {
        var playbacks = new List<(Uri Uri, FakePlayback Playback)>();
        using var player = DefaultPlayer(playbacks, _ => true);

        Assert.False(player.Play(Fallback, allOutputs: false, Fallback));

        Assert.Single(playbacks);
        Assert.False(player.IsPlaying);
    }

    [Fact]
    public void FailureAfterStopStartsNothingAndReportsNothing()
    {
        var playbacks = new List<(Uri Uri, FakePlayback Playback)>();
        using var player = DefaultPlayer(playbacks);
        var silentCount = 0;
        player.Silent += (_, _) => silentCount++;
        player.Play(Sound, allOutputs: false, Fallback);
        var lateFailure = playbacks[0].Playback.CaptureFailure();

        player.Stop();
        lateFailure();

        Assert.Single(playbacks);
        Assert.False(player.IsPlaying);
        Assert.Equal(0, silentCount);
    }

    [Fact]
    public async Task EachOutputFallsBackOnItsOwnAndOneHeardOutputIsEnough()
    {
        var started = new List<(string Output, Uri Uri, FakePlayback Playback)>();
        AlarmAudioOutput Recording(string id) => new(id, true, uri =>
        {
            var playback = new FakePlayback();
            started.Add((id, uri, playback));
            return playback;
        });
        using var player = Player([Recording("headset"), Recording("speakers")]);
        var silentCount = 0;
        player.Silent += (_, _) => silentCount++;
        player.Play(Sound, allOutputs: true, Fallback);
        await player.PendingStart.WaitAsync(TestTimeout);

        started[0].Playback.Fail();
        started[1].Playback.Fail();

        Assert.Equal(
            [("headset", Sound), ("speakers", Sound), ("headset", Fallback), ("speakers", Fallback)],
            started.Select(start => (start.Output, start.Uri)));

        started[2].Playback.Complete();
        started[3].Playback.Fail();

        Assert.False(player.IsPlaying);
        Assert.Equal(0, silentCount);
    }

    [Fact]
    public async Task AllOutputsReportSilenceWhenNotEvenTheDefaultOutputStarts()
    {
        var broken = new FakePlayback { ThrowOnPlay = true };
        using var player = Player([Output("broken", broken)], new FakePlayback { ThrowOnPlay = true });
        var silentCount = 0;
        player.Silent += (_, _) => silentCount++;

        Assert.True(player.Play(Sound, allOutputs: true));
        await player.PendingStart.WaitAsync(TestTimeout);

        Assert.Equal(1, silentCount);
        Assert.False(player.IsPlaying);
    }

    [Fact]
    public async Task IsPlayingCoversTheDeviceSearchAndEndsWithTheSound()
    {
        var enumeration = new PendingEnumeration();
        var playback = new FakePlayback();
        using var player = new AlarmSoundPlayer(enumeration.Start, _ => new FakePlayback());
        Assert.False(player.IsPlaying);

        player.Play(Sound, allOutputs: true);
        Assert.True(player.IsPlaying);

        enumeration.Result.SetResult([Output("speakers", playback)]);
        await player.PendingStart.WaitAsync(TestTimeout);
        Assert.True(player.IsPlaying);

        playback.Complete();
        Assert.False(player.IsPlaying);
    }

    [Fact]
    public async Task AnAlarmIsOnlyHeardOnceAnOutputConfirmsIt()
    {
        var enumeration = new PendingEnumeration();
        var headset = new FakePlayback();
        var speakers = new FakePlayback();
        using var player = new AlarmSoundPlayer(enumeration.Start, _ => new FakePlayback());
        Assert.Equal(AlarmProgress.None, player.Progress);

        player.Play(Sound, allOutputs: true);
        Assert.Equal(AlarmProgress.Starting, player.Progress);
        enumeration.Result.SetResult([Output("headset", headset), Output("speakers", speakers)]);
        await player.PendingStart.WaitAsync(TestTimeout);
        Assert.Equal(AlarmProgress.Starting, player.Progress);

        speakers.IsSounding = true;
        Assert.Equal(AlarmProgress.Heard, player.Progress);
        speakers.Complete();
        headset.Fail();
        Assert.Equal(AlarmProgress.Heard, player.Progress);

        player.Stop();
        Assert.Equal(AlarmProgress.None, player.Progress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAlarmThatNoOutputPlaysHasFailed(bool failsAfterItStarted)
    {
        var enumeration = new PendingEnumeration();
        var defaultPlayback = new FakePlayback { ThrowOnPlay = !failsAfterItStarted };
        using var player = new AlarmSoundPlayer(enumeration.Start, _ => defaultPlayback);
        player.Play(Sound, allOutputs: true);
        enumeration.Result.SetException(new InvalidOperationException("Enumeration failed."));
        await player.PendingStart.WaitAsync(TestTimeout);
        if (failsAfterItStarted)
        {
            defaultPlayback.IsSounding = true;
            defaultPlayback.Fail();
        }

        Assert.Equal(AlarmProgress.Failed, player.Progress);
    }

    private static AlarmSoundPlayer DefaultPlayer(
        List<(Uri Uri, FakePlayback Playback)> playbacks, Func<Uri, bool>? throwsOnPlay = null)
        => new(() => throw new InvalidOperationException("Default playback must not enumerate devices."), uri =>
        {
            var playback = new FakePlayback { ThrowOnPlay = throwsOnPlay?.Invoke(uri) == true };
            playbacks.Add((uri, playback));
            return playback;
        });

    private static AlarmSoundPlayer Player(
        IReadOnlyList<AlarmAudioOutput> outputs, FakePlayback? defaultPlayback = null)
        => new(() => Task.FromResult(outputs), _ => defaultPlayback ?? new FakePlayback());

    private static AlarmAudioOutput Output(string id, FakePlayback playback, bool enabled = true)
        => new(id, enabled, uri =>
        {
            Assert.Equal(Sound, uri);
            return playback;
        });

    private sealed class PendingEnumeration
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<AlarmAudioOutput>> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<AlarmAudioOutput>> Start()
        {
            Started.TrySetResult();
            return Result.Task;
        }
    }
}
