using System.Collections.Concurrent;
using System.Threading.Channels;
using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class BatteryMonitorTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ShortLoopDelay = TimeSpan.FromMilliseconds(5);

    [Fact]
    public async Task LockChecksImmediatelyDespiteLongRegularPollInterval()
    {
        await using var fixture = new MonitorFixture();
        fixture.Monitor.Start();
        var initialRead = await fixture.NextReadAsync();
        initialRead.Complete(Status(25));
        await fixture.WaitForEvaluationAsync(initialRead.Number);

        fixture.Monitor.OnWorkstationLockChanged(true);

        var lockRead = await fixture.NextReadAsync();
        lockRead.Complete(Status(25));
        var alert = await fixture.NextAlertAsync();
        Assert.Equal(30, alert.Threshold);
        Assert.Equal(25, alert.Status.Percentage);
        Assert.Equal(2, fixture.ReadCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task LockDuringReadUsesLockedThresholdWithoutWaitingForAnotherRead(int elapsedSeconds)
    {
        await using var fixture = new MonitorFixture();
        fixture.Monitor.Start();
        var pendingRead = await fixture.NextReadAsync();

        fixture.Monitor.OnWorkstationLockChanged(true);
        fixture.Clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));
        pendingRead.Complete(Status(25));

        var alert = await fixture.NextAlertAsync();
        Assert.Equal(30, alert.Threshold);
        Assert.Equal(1, fixture.ReadCount);
    }

    [Fact]
    public async Task UnlockDuringReadDoesNotUseThePreviousLockedThreshold()
    {
        await using var fixture = new MonitorFixture();
        fixture.Monitor.OnWorkstationLockChanged(true);
        fixture.Monitor.Start();
        var pendingRead = await fixture.NextReadAsync();

        fixture.Monitor.OnWorkstationLockChanged(false);
        pendingRead.Complete(Status(25));
        await fixture.WaitForEvaluationAsync(pendingRead.Number);
        await fixture.DisposeAsync();

        Assert.Empty(fixture.Alerts);
        Assert.Equal(1, fixture.ReadCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task UnavailableOrInvalidReadAtARegularCheckSilencesTheWarningAndKeepsItsToast(int? percentage)
    {
        await using var fixture = new MonitorFixture { IsWarningSounding = true };
        fixture.Monitor.Start();
        var read = await fixture.NextReadAsync();
        read.Complete(percentage is int value ? Status(value) : null);
        await fixture.WaitForSoundStopAsync();
        await fixture.DisposeAsync();

        Assert.Empty(fixture.Alerts);
        Assert.Equal(0, fixture.ClearCount);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 60)]
    [InlineData(false, 0)]
    public async Task MissedReadNeitherSilencesTheAlarmOfAUserWhoLeftNorEndsTheExtraChecks(bool locked, int elapsedSeconds)
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay);
        if (locked)
        {
            fixture.Monitor.OnWorkstationLockChanged(true);
        }

        fixture.Monitor.Start();
        var firstRead = await fixture.NextReadAsync();
        fixture.IsWarningSounding = true;
        fixture.Clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));
        firstRead.Complete(Status(4));
        await fixture.NextAlertAsync();

        await fixture.CompleteReadsAsync(null, null, Status(4));
        Assert.Equal(0, fixture.SoundStopCount);

        await fixture.CompleteReadsAsync(Status(4, charging: true));
        await fixture.WaitForClearAsync();
        Assert.Single(fixture.Alerts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(63)]
    public async Task ReadWithoutASoundingWarningLeavesATestAlarmAlone(int? percentage)
    {
        await using var fixture = new MonitorFixture();
        fixture.Monitor.Start();
        var read = await fixture.NextReadAsync();
        read.Complete(percentage is int value ? Status(value) : null);
        await fixture.WaitForEvaluationAsync(read.Number);
        await fixture.DisposeAsync();

        Assert.Equal(0, fixture.SoundStopCount);
        Assert.Equal(0, fixture.ClearCount);
    }

    [Theory]
    [InlineData(25, true, 1)]
    [InlineData(33, false, 1)]
    [InlineData(32, false, 0)]
    public async Task ChargingOrClearRecoveryWithdrawsTheWarning(int percentage, bool charging, int expectedClears)
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1 };
        fixture.Monitor.OnWorkstationLockChanged(true);
        fixture.Monitor.Start();
        (await fixture.NextReadAsync()).Complete(Status(25));
        await fixture.NextAlertAsync();
        fixture.Monitor.OnWorkstationLockChanged(false);

        await fixture.CompleteReadsAsync(Status(percentage, charging), Status(percentage, charging));
        await fixture.DisposeAsync();

        Assert.Single(fixture.Alerts);
        Assert.Equal(expectedClears, fixture.ClearCount);
    }

    [Theory]
    [InlineData(7, 0)]
    [InlineData(8, 1)]
    [InlineData(30, 1)]
    public async Task WarningIsWithdrawnOnceTheLevelIsClearlyAboveItsOwnThreshold(int percentage, int expectedClears)
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1 };
        fixture.Monitor.Start();

        await fixture.CompleteReadsAsync(Status(4), Status(percentage), Status(percentage), Status(percentage));
        await fixture.DisposeAsync();

        Assert.Equal(5, Assert.Single(fixture.Alerts).Threshold);
        Assert.Equal(expectedClears, fixture.ClearCount);
    }

    [Fact]
    public async Task WithdrawnWarningStillDelaysLockRemindersButNotTheNextCriticalWarning()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1, AlertCooldownMinutes = 24 * 60 };
        fixture.Monitor.Start();
        await fixture.CompleteReadsAsync(Status(4), Status(8));

        fixture.Monitor.OnWorkstationLockChanged(true);
        await fixture.CompleteReadsAsync(Status(8));
        fixture.Monitor.OnWorkstationLockChanged(false);
        await fixture.CompleteReadsAsync(Status(4), Status(4));
        await fixture.DisposeAsync();

        Assert.Equal([(4, 5), (4, 5)], fixture.Alerts.Select(alert => (alert.Status.Percentage, alert.Threshold)));
        Assert.Equal(1, fixture.ClearCount);
    }

    [Fact]
    public async Task ACabledMouseThatAnswersWhileTheWarnedOneSleepsDoesNotWithdrawTheWarning()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1 };
        var other = Status(60) with { Model = "Other mouse", Connection = ConnectionKind.Dongle };
        var cabled = other with { IsCharging = true, Connection = ConnectionKind.Wired };
        fixture.Monitor.Start();

        await fixture.CompleteReadsAsync(Status(4), cabled, Status(4), cabled, Status(4));
        Assert.Equal((1, 0), (fixture.Alerts.Count, fixture.ClearCount));

        await fixture.CompleteReadsAsync(other, other);
        Assert.Equal((1, 1), (fixture.Alerts.Count, fixture.ClearCount));
    }

    [Theory]
    [InlineData("Other mouse", null)]
    [InlineData("Test mouse", 0x5802)]
    public async Task TwoLowMiceThatTakeTurnsWarnOnceEachPerCooldown(string model, int? protocolModelId)
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1, AlertCooldownMinutes = 24 * 60 };
        var other = Status(1) with { Model = model, ProtocolModelId = protocolModelId, Connection = ConnectionKind.Dongle };
        fixture.Monitor.Start();

        await fixture.CompleteReadsAsync(Status(4), other, Status(4), other, Status(4), other);
        Assert.Equal([Status(4), other], fixture.Alerts.Select(alert => alert.Status));

        var read = await fixture.NextReadAsync();
        fixture.Clock.Advance(TimeSpan.FromHours(24));
        read.Complete(Status(3));
        await fixture.WaitForEvaluationAsync(read.Number);
        await fixture.CompleteReadsAsync(other, Status(3), other);
        await fixture.DisposeAsync();
        Assert.Equal([Status(4), other, Status(3), other], fixture.Alerts.Select(alert => alert.Status));
    }

    [Fact]
    public async Task AnotherMouseThatNeedsNoWarningDoesNotEndTheCooldown()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1 };
        var other = Status(60) with { Model = "Other mouse", Connection = ConnectionKind.Dongle };
        fixture.Monitor.Start();

        await fixture.CompleteReadsAsync(Status(4), other, Status(4), other with { IsCharging = true }, Status(4));
        await fixture.DisposeAsync();

        Assert.Equal((1, 1), (fixture.Alerts.Count, fixture.ClearCount));
    }

    [Fact]
    public async Task AChargedMouseOnTheCableEndsItsOwnCooldownButNotTheAlarmOfAnother()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1, AlertCooldownMinutes = 24 * 60 };
        var other = Status(4) with { Model = "Other mouse", Connection = ConnectionKind.Dongle };
        fixture.Monitor.Start();
        await fixture.CompleteReadsAsync(other, Status(4));
        fixture.IsWarningSounding = true;

        await fixture.CompleteReadsAsync(other with { IsCharging = true, Connection = ConnectionKind.Wired }, Status(4));
        Assert.Equal((2, 0, 0), (fixture.Alerts.Count, fixture.SoundStopCount, fixture.ClearCount));

        fixture.IsWarningSounding = false;
        await fixture.CompleteReadsAsync(other, other, Status(4));
        await fixture.DisposeAsync();
        Assert.Equal([other, Status(4), other], fixture.Alerts.Select(alert => alert.Status));
    }

    [Theory]
    [InlineData(4, true, true)]
    [InlineData(80, false, false)]
    public async Task AnotherMouseThatChargesOrSleepsKeepsTheWarning(int percentage, bool isCharging, bool isOnline)
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        var other = new PulsarBatteryReader.BatteryStatus(
            percentage, isCharging, "Other mouse", ConnectionKind.Dongle, IsMouseOnline: isOnline);
        fixture.Monitor.Start();
        await fixture.CompleteReadsAsync(Status(4));
        fixture.IsWarningSounding = true;

        await fixture.CompleteReadsAsync(other, Status(4));
        await fixture.DisposeAsync();

        Assert.Equal((1, 0, 0), (fixture.Alerts.Count, fixture.SoundStopCount, fixture.ClearCount));
    }

    [Fact]
    public async Task AFirstWarningIsNotHeldBackForAMouseThatStaysLowOnTheCable()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1 };
        var cabled = Status(3) with { Model = "Other mouse", Connection = ConnectionKind.Wired };
        fixture.Monitor.Start();

        await fixture.CompleteReadsAsync(Status(4), cabled, Status(4), cabled);
        await fixture.DisposeAsync();

        Assert.Equal([Status(4), cabled], fixture.Alerts.Select(alert => alert.Status));
    }

    [Fact]
    public async Task UnlockSilencesTheWarning()
    {
        await using var fixture = new MonitorFixture();
        fixture.Monitor.OnWorkstationLockChanged(true);
        fixture.Monitor.Start();
        (await fixture.NextReadAsync()).Complete(Status(25));
        await fixture.NextAlertAsync();
        fixture.IsWarningSounding = true;

        fixture.Monitor.OnWorkstationLockChanged(false);

        Assert.Equal(1, fixture.SoundStopCount);
        Assert.Equal(0, fixture.ClearCount);
    }

    [Fact]
    public async Task SoundingWarningKeepsALockedSessionPollingUntilTheMouseCharges()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay);
        fixture.Monitor.OnWorkstationLockChanged(true);
        fixture.Monitor.Start();
        var firstRead = await fixture.NextReadAsync();
        fixture.IsWarningSounding = true;
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        firstRead.Complete(Status(25));
        await fixture.NextAlertAsync();

        await fixture.CompleteReadsAsync(Status(25), Status(24, charging: true));
        await fixture.WaitForClearAsync();

        Assert.Single(fixture.Alerts);
    }

    [Fact]
    public async Task LockedSessionStopsPollingAfterTheLockWindowWhenNothingSounds()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay);
        fixture.Monitor.OnWorkstationLockChanged(true);
        fixture.Monitor.Start();
        var read = await fixture.NextReadAsync();
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        read.Complete(Status(80));

        await fixture.WaitForLoopsAsync(3);

        Assert.Equal(1, fixture.ReadCount);
    }

    [Fact]
    public async Task RiseAboveTheActiveThresholdSilencesTheWarningAndKeepsItsToast()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay);
        fixture.Monitor.Start();
        (await fixture.NextReadAsync()).Complete(Status(4));
        await fixture.NextAlertAsync();
        fixture.IsWarningSounding = true;

        await fixture.CompleteReadsAsync(Status(5));
        await fixture.WaitForSoundStopAsync();

        Assert.Equal(0, fixture.ClearCount);
    }

    [Fact]
    public async Task ExtraChecksWhileAWarningSoundsNeverRestartItEvenWithoutACooldown()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay);
        fixture.Settings = fixture.Settings with { AlertCooldownMinutes = 0 };
        fixture.Monitor.Start();
        (await fixture.NextReadAsync()).Complete(Status(4));
        await fixture.NextAlertAsync();
        fixture.IsWarningSounding = true;

        await fixture.CompleteReadsAsync(Status(4), Status(4), Status(4));
        await fixture.DisposeAsync();

        Assert.Single(fixture.Alerts);
    }

    [Fact]
    public async Task ExtraChecksDoNotPostponeTheRegularCheck()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay);
        fixture.Monitor.Start();
        (await fixture.NextReadAsync()).Complete(Status(4));
        await fixture.NextAlertAsync();
        fixture.IsWarningSounding = true;

        for (var i = 0; i < 2; i++)
        {
            var extraRead = await fixture.NextReadAsync();
            fixture.Clock.Advance(TimeSpan.FromMinutes(fixture.Settings.PollIntervalMinutes / 2));
            extraRead.Complete(Status(4));
        }

        Assert.Single(fixture.Alerts);
        await fixture.CompleteReadsAsync(Status(4));
        await fixture.NextAlertAsync();
    }

    [Fact]
    public async Task AMissedCheckIsRepeatedAfterAMinuteHoweverLongTheIntervalIs()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay);
        fixture.Monitor.Start();
        await fixture.CompleteReadsAsync([null]);
        await fixture.WaitForLoopsAsync(2);

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        await fixture.CompleteReadsAsync(Status(4));
        Assert.Equal(4, (await fixture.NextAlertAsync()).Status.Percentage);
        await fixture.WaitForLoopsAsync(1);

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        await fixture.WaitForLoopsAsync(3);
        Assert.Equal(2, fixture.ReadCount);
    }

    [Fact]
    public async Task LockDuringAnExtraCheckStillGetsItsReminder()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay);
        fixture.Settings = fixture.Settings with { AlertCooldownMinutes = 0 };
        fixture.Monitor.Start();
        (await fixture.NextReadAsync()).Complete(Status(4));
        await fixture.NextAlertAsync();
        fixture.IsWarningSounding = true;
        var extraRead = await fixture.NextReadAsync();

        fixture.Monitor.OnWorkstationLockChanged(true);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        extraRead.Complete(Status(4));

        Assert.Equal(30, (await fixture.NextAlertAsync()).Threshold);
    }

    [Fact]
    public async Task FirstCriticalWarningIgnoresTheCooldownOfALockReminder()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1, AlertCooldownMinutes = 24 * 60 };
        fixture.Monitor.OnWorkstationLockChanged(true);
        fixture.Monitor.Start();
        var lockRead = await fixture.NextReadAsync();
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        lockRead.Complete(Status(25));
        Assert.Equal(30, (await fixture.NextAlertAsync()).Threshold);

        fixture.Monitor.OnWorkstationLockChanged(false);
        await fixture.CompleteReadsAsync(Status(5), Status(3), Status(2), Status(5), Status(4));
        await fixture.DisposeAsync();

        Assert.Equal([25, 3], fixture.Alerts.Select(alert => alert.Status.Percentage));
        Assert.Equal(5, fixture.Alerts.Last().Threshold);
    }

    [Theory]
    [InlineData(30, 30, false)]
    [InlineData(30, 32, false)]
    [InlineData(30, 33, true)]
    [InlineData(99, 99, false)]
    [InlineData(99, 100, true)]
    public async Task OnlyAClearRecoveryEndsTheCooldown(int threshold, int recovery, bool warnsAgain)
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with
        {
            PollIntervalMinutes = 1,
            AlertThresholdUnlockedPercent = threshold,
            AlertThresholdLockedPercent = threshold,
        };
        fixture.Monitor.Start();

        await fixture.CompleteReadsAsync(Status(threshold - 1), Status(recovery), Status(threshold - 1));
        await fixture.DisposeAsync();

        Assert.Equal(warnsAgain ? 2 : 1, fixture.Alerts.Count);
    }

    [Fact]
    public async Task StartInALockedSessionGivesNoReminderUntilTheNextLock()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay, readSessionLockState: true);
        fixture.Monitor.Start();
        await fixture.WaitForLoopsAsync(3);
        Assert.Equal(0, fixture.ReadCount);

        fixture.SessionLockState = false;
        await fixture.CompleteReadsAsync(Status(25));
        Assert.Empty(fixture.Alerts);

        fixture.SessionLockState = true;
        await fixture.CompleteReadsAsync(Status(25));
        Assert.Equal(30, (await fixture.NextAlertAsync()).Threshold);
    }

    [Fact]
    public async Task LockEventCountsEvenWhenTheSessionStateWasNeverReadable()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay, readSessionLockState: true) { SessionLockState = null };
        fixture.Monitor.Start();
        await fixture.CompleteReadsAsync(Status(25));

        fixture.Monitor.OnWorkstationLockChanged(true);
        await fixture.CompleteReadsAsync(Status(25));

        Assert.Equal(30, (await fixture.NextAlertAsync()).Threshold);
    }

    [Fact]
    public async Task LockTransitionKeepsCooldownAndAllowsWarningAfterItExpires()
    {
        await using var fixture = new MonitorFixture();
        fixture.Monitor.Start();
        var firstRead = await fixture.NextReadAsync();
        firstRead.Complete(Status(1));
        Assert.Equal(5, (await fixture.NextAlertAsync()).Threshold);

        fixture.Monitor.OnWorkstationLockChanged(true);
        var lockRead = await fixture.NextReadAsync();
        lockRead.Complete(Status(1));
        await fixture.WaitForEvaluationAsync(lockRead.Number);
        fixture.Monitor.OnWorkstationLockChanged(false);
        Assert.Single(fixture.Alerts);

        fixture.Clock.Advance(TimeSpan.FromMinutes(21));
        fixture.Monitor.OnWorkstationLockChanged(true);
        var laterRead = await fixture.NextReadAsync();
        laterRead.Complete(Status(1));
        Assert.Equal(30, (await fixture.NextAlertAsync()).Threshold);
        await fixture.DisposeAsync();

        Assert.Equal(2, fixture.Alerts.Count);
    }

    [Fact]
    public async Task FailedNotificationCanRetryImmediatelyAndSuccessfulRetryStartsCooldown()
    {
        await using var fixture = new MonitorFixture { AcceptNotifications = false };
        fixture.Monitor.Start();
        var firstRead = await fixture.NextReadAsync();
        firstRead.Complete(Status(1));
        Assert.Equal(5, (await fixture.NextAlertAsync()).Threshold);

        fixture.AcceptNotifications = true;
        fixture.Monitor.OnWorkstationLockChanged(true);
        var retryRead = await fixture.NextReadAsync();
        retryRead.Complete(Status(1));
        Assert.Equal(30, (await fixture.NextAlertAsync()).Threshold);

        fixture.Monitor.OnWorkstationLockChanged(false);
        fixture.Monitor.OnWorkstationLockChanged(true);
        var cooldownRead = await fixture.NextReadAsync();
        cooldownRead.Complete(Status(1));
        await fixture.WaitForEvaluationAsync(cooldownRead.Number);
        await fixture.DisposeAsync();

        Assert.Equal(2, fixture.Alerts.Count);
        Assert.Equal(3, fixture.ReadCount);
    }

    [Fact]
    public async Task WarningThatWasLostAfterAcceptanceIsRepeatedDespiteTheCooldown()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1, AlertCooldownMinutes = 24 * 60 };
        fixture.Monitor.Start();
        await fixture.CompleteReadsAsync(Status(4), Status(4));

        var read = await fixture.NextReadAsync();
        Assert.Single(fixture.Alerts);
        fixture.WasWarningLost = true;
        read.Complete(Status(4));
        await fixture.WaitForEvaluationAsync(read.Number);
        await fixture.CompleteReadsAsync(Status(4), Status(4));
        await fixture.DisposeAsync();

        Assert.Equal(2, fixture.Alerts.Count);
    }

    [Fact]
    public async Task ALostWarningIsRepeatedForItsOwnMouseOnly()
    {
        await using var fixture = new MonitorFixture(ShortLoopDelay) { PollEveryLoop = true };
        fixture.Settings = fixture.Settings with { PollIntervalMinutes = 1, AlertCooldownMinutes = 24 * 60 };
        var other = Status(4) with { Model = "Other mouse" };
        var third = Status(4) with { Model = "Third mouse" };
        fixture.Monitor.Start();
        await fixture.CompleteReadsAsync(Status(4), other);

        var read = await fixture.NextReadAsync();
        fixture.WasWarningLost = true;
        read.Complete(Status(4));
        await fixture.WaitForEvaluationAsync(read.Number);
        await fixture.CompleteReadsAsync(third, other, Status(4));
        await fixture.DisposeAsync();

        Assert.Equal([Status(4), other, third, other], fixture.Alerts.Select(alert => alert.Status));
    }

    [Fact]
    public async Task DisposalDuringReadSuppressesLateAlertAndIgnoresLaterSessionEvents()
    {
        await using var fixture = new MonitorFixture();
        fixture.Monitor.OnWorkstationLockChanged(true);
        fixture.Monitor.Start();
        var pendingRead = await fixture.NextReadAsync();

        fixture.Monitor.Dispose();
        pendingRead.Complete(Status(1));
        await fixture.Monitor.Completion.WaitAsync(TestTimeout);
        fixture.Monitor.OnWorkstationLockChanged(false);
        fixture.Monitor.OnWorkstationLockChanged(true);

        Assert.Empty(fixture.Alerts);
        Assert.Equal(1, fixture.ReadCount);
        Assert.Throws<ObjectDisposedException>(() => fixture.Monitor.Start());
    }

    [Fact]
    public async Task RepeatedStartKeepsOneWorkerAndDuplicateLocksDoNotDuplicateThePendingAlert()
    {
        await using var fixture = new MonitorFixture();
        fixture.Monitor.Start();
        var worker = fixture.Monitor.Completion;
        var pendingRead = await fixture.NextReadAsync();
        fixture.Monitor.Start();
        Assert.Same(worker, fixture.Monitor.Completion);

        for (var i = 0; i < 20; i++)
        {
            fixture.Monitor.OnWorkstationLockChanged(true);
        }

        pendingRead.Complete(Status(25));
        await fixture.NextAlertAsync();
        await fixture.DisposeAsync();

        Assert.Single(fixture.Alerts);
        Assert.Equal(1, fixture.ReadCount);
    }

    private static PulsarBatteryReader.BatteryStatus Status(int percentage, bool charging = false)
        => new(percentage, charging, "Test mouse");

    private sealed record Alert(PulsarBatteryReader.BatteryStatus Status, int Threshold);

    private sealed class ReadRequest(int number)
    {
        private readonly TaskCompletionSource<PulsarBatteryReader.BatteryStatus?> _result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Number { get; } = number;
        public void Complete(PulsarBatteryReader.BatteryStatus? status) => _result.TrySetResult(status);
        public PulsarBatteryReader.BatteryStatus? Wait() => _result.Task.GetAwaiter().GetResult();
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp = TimeSpan.TicksPerSecond;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _timestamp, elapsed.Ticks);
    }

    private sealed class MonitorFixture : IAsyncDisposable
    {
        private readonly Channel<ReadRequest> _reads = Channel.CreateUnbounded<ReadRequest>();
        private readonly Channel<int> _evaluations = Channel.CreateUnbounded<int>();
        private readonly Channel<Alert> _alerts = Channel.CreateUnbounded<Alert>();
        private readonly Channel<bool> _soundStops = Channel.CreateUnbounded<bool>();
        private readonly Channel<bool> _clears = Channel.CreateUnbounded<bool>();
        private readonly Channel<bool> _loops = Channel.CreateUnbounded<bool>();
        private readonly ConcurrentBag<ReadRequest> _allReads = [];
        private int _readCount;
        private int _lastEvaluation;
        private int _soundStopCount;
        private int _clearCount;
        private int _disposed;
        private volatile bool _isWarningSounding;
        private volatile bool _wasWarningLost;
        private volatile object? _sessionLockState = true;
        private volatile AppSettings _settings = new() { PollIntervalMinutes = 120 };

        public MonitorFixture(TimeSpan? loopDelay = null, bool readSessionLockState = false)
        {
            Monitor = new BatteryMonitor(
                Read, GetSettings, Notify, StopSound, Clear, CheckWarningSounding, () => _wasWarningLost,
                readSessionLockState ? () => (bool?)_sessionLockState : null,
                timeProvider: Clock, loopDelay: loopDelay);
        }

        public BatteryMonitor Monitor { get; }
        public ManualClock Clock { get; } = new();
        public ConcurrentQueue<Alert> Alerts { get; } = new();
        public bool AcceptNotifications { get; set; } = true;
        public bool PollEveryLoop { get; init; }
        public int ReadCount => Volatile.Read(ref _readCount);
        public int SoundStopCount => Volatile.Read(ref _soundStopCount);
        public int ClearCount => Volatile.Read(ref _clearCount);
        public AppSettings Settings { get => _settings; set => _settings = value; }
        public bool IsWarningSounding { get => _isWarningSounding; set => _isWarningSounding = value; }
        public bool WasWarningLost { set => _wasWarningLost = value; }
        public bool? SessionLockState { get => (bool?)_sessionLockState; set => _sessionLockState = value; }

        public async Task<ReadRequest> NextReadAsync()
            => await _reads.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);

        /// <summary>Answers one read per status and waits until the check of the last one looks at its level.
        /// That check may still run afterwards, so move the clock only while the next read is waiting.</summary>
        public async Task CompleteReadsAsync(params PulsarBatteryReader.BatteryStatus?[] statuses)
        {
            foreach (var status in statuses)
            {
                var read = await NextReadAsync();
                read.Complete(status);
                await WaitForEvaluationAsync(read.Number);
            }
        }

        public async Task<Alert> NextAlertAsync()
            => await _alerts.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);

        public async Task WaitForEvaluationAsync(int readNumber)
        {
            int evaluated;
            do
            {
                evaluated = await _evaluations.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
            }
            while (evaluated < readNumber);
            Assert.Equal(readNumber, evaluated);
        }

        public async Task WaitForSoundStopAsync()
        {
            await _soundStops.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
        }

        public async Task WaitForClearAsync()
        {
            await _clears.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
        }

        public async Task WaitForLoopsAsync(int count)
        {
            while (_loops.Reader.TryRead(out _))
            {
            }

            for (var i = 0; i < count; i++)
            {
                await _loops.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Monitor.Dispose();
                foreach (var request in _allReads)
                {
                    request.Complete(null);
                }
            }

            await Monitor.Completion.WaitAsync(TestTimeout);
        }

        private PulsarBatteryReader.BatteryStatus? Read()
        {
            var request = new ReadRequest(Interlocked.Increment(ref _readCount));
            _allReads.Add(request);
            if (Volatile.Read(ref _disposed) != 0)
            {
                request.Complete(null);
            }

            _reads.Writer.TryWrite(request);
            return request.Wait();
        }

        private AppSettings GetSettings()
        {
            var readNumber = ReadCount;
            if (readNumber > _lastEvaluation)
            {
                _lastEvaluation = readNumber;
                _evaluations.Writer.TryWrite(readNumber);
            }

            return _settings;
        }

        private bool Notify(PulsarBatteryReader.BatteryStatus status, int threshold)
        {
            var accepted = AcceptNotifications;
            _wasWarningLost = false;
            var alert = new Alert(status, threshold);
            Alerts.Enqueue(alert);
            _alerts.Writer.TryWrite(alert);
            return accepted;
        }

        private void StopSound()
        {
            Interlocked.Increment(ref _soundStopCount);
            _soundStops.Writer.TryWrite(true);
        }

        private void Clear()
        {
            Interlocked.Increment(ref _clearCount);
            _clears.Writer.TryWrite(true);
        }

        // An idle loop ends up here on the monitor's own thread, so advancing the clock cannot race with a check.
        private bool CheckWarningSounding()
        {
            _loops.Writer.TryWrite(true);
            if (PollEveryLoop)
            {
                Clock.Advance(TimeSpan.FromMinutes(1));
            }

            return _isWarningSounding;
        }
    }
}
