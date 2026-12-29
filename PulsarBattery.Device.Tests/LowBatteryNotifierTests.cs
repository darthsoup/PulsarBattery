using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class LowBatteryNotifierTests : IDisposable
{
    private static readonly BatteryMonitor.Mouse Mouse = new("Mouse", 0x5801);

    private readonly string _defaultSound = Path.GetTempFileName();
    private readonly string _customSound = Path.GetTempFileName();

    public void Dispose()
    {
        File.Delete(_defaultSound);
        File.Delete(_customSound);
    }

    [Fact]
    public void WarningNamesTheMouseItsLevelAndWhatToDo()
    {
        var fixture = new NotifierFixture(_defaultSound);

        Assert.True(fixture.Notifier.Notify(4, 5, new("X2 CrazyLight", 0x5801), isTest: false));

        var toast = Assert.Single(fixture.Toasts);
        Assert.Equal("Mouse battery low", toast.Title);
        Assert.Equal("X2 CrazyLight has 4% left.", toast.Message);
        Assert.Equal("Connect the USB cable to charge.", toast.Detail);
        Assert.False(toast.IsTest);
    }

    [Theory]
    [InlineData(4, "Mouse battery low")]
    [InlineData(5, "Time to charge your mouse")]
    [InlineData(29, "Time to charge your mouse")]
    public void LockWarningCallsTheBatteryLowOnlyBelowTheUnlockedThreshold(int percentage, string expectedTitle)
    {
        var fixture = new NotifierFixture(_defaultSound);

        fixture.Notifier.Notify(percentage, 30, Mouse, isTest: false);

        Assert.Equal(expectedTitle, Assert.Single(fixture.Toasts).Title);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void WarningWithoutAModelStillReadsAsASentence(string? model)
    {
        var fixture = new NotifierFixture(_defaultSound);

        fixture.Notifier.Notify(4, 5, model is null ? null : new(model, null), isTest: false);

        Assert.Equal("Your mouse has 4% left.", Assert.Single(fixture.Toasts).Message);
    }

    [Fact]
    public void TestIsRecognizableAndMakesNoClaimAboutTheMouse()
    {
        var fixture = new NotifierFixture(_defaultSound);

        fixture.Notifier.Notify(14, 15, new("-", null), isTest: true);

        var toast = Assert.Single(fixture.Toasts);
        Assert.True(toast.IsTest);
        Assert.StartsWith("Test:", toast.Title);
        Assert.DoesNotContain("14", toast.Message + toast.Detail);
        Assert.DoesNotContain("-", toast.Message + toast.Detail);
        Assert.Contains("15%", toast.Detail);
    }

    [Fact]
    public void TestSaysThatAWarningAtZeroIsTurnedOff()
    {
        var fixture = new NotifierFixture(_defaultSound);

        fixture.Notifier.Notify(0, 0, null, isTest: true);

        Assert.Equal("The low battery warning is currently turned off.", Assert.Single(fixture.Toasts).Detail);
    }

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    public void ToastIsMutedOnlyForASoundingAlarmOrWhenSoundsAreOff(
        bool soundsEnabled, bool alarmFails, bool expectedMuted, bool expectedStopButton)
    {
        var fixture = new NotifierFixture(_defaultSound) { AlarmFailsToStart = alarmFails };
        fixture.Settings = fixture.Settings with { EnableBeeps = soundsEnabled };

        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);

        var toast = Assert.Single(fixture.Toasts);
        Assert.Equal(expectedMuted, toast.IsMuted);
        Assert.Equal(expectedStopButton, toast.HasStopButton);
        Assert.Equal(expectedStopButton, fixture.Notifier.IsWarningSounding);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void NotifyReportsWhetherAnythingReachedTheUser(bool toastVisible, bool soundsEnabled, bool expected)
    {
        var fixture = new NotifierFixture(_defaultSound) { IsToastVisible = toastVisible };
        fixture.Settings = fixture.Settings with { EnableBeeps = soundsEnabled };

        Assert.Equal(expected, fixture.Notifier.Notify(4, 5, Mouse, isTest: false));
        Assert.Single(fixture.Toasts);
    }

    [Fact]
    public void AlarmThatFailsLaterRepeatsTheToastWithTheWindowsSound()
    {
        var fixture = new NotifierFixture(_defaultSound);
        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);

        fixture.Playbacks[^1].Fail();

        Assert.Equal(2, fixture.Toasts.Count);
        Assert.Equal(fixture.Toasts[0] with { IsMuted = false, HasStopButton = false }, fixture.Toasts[1]);
        Assert.False(fixture.Notifier.IsWarningSounding);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void OnlyARealWarningWithoutToastAndSoundCountsAsLost(bool toastVisible, bool isTest, bool expected)
    {
        var fixture = new NotifierFixture(_defaultSound) { IsToastVisible = toastVisible };
        Assert.True(fixture.Notifier.Notify(4, 5, Mouse, isTest));
        Assert.False(fixture.Notifier.WasWarningLost);

        fixture.Playbacks[^1].Fail();

        Assert.Equal(expected, fixture.Notifier.WasWarningLost);
        fixture.Notifier.Notify(4, 5, Mouse, isTest: true);
        Assert.Equal(expected, fixture.Notifier.WasWarningLost);
        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);
        Assert.False(fixture.Notifier.WasWarningLost);
    }

    [Fact]
    public void WarningStaysLostUntilANewAttemptReachesTheUser()
    {
        var fixture = new NotifierFixture(_defaultSound) { IsToastVisible = false };
        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);
        fixture.Playbacks[^1].Fail();

        fixture.AlarmFailsToStart = true;
        Assert.False(fixture.Notifier.Notify(4, 5, Mouse, isTest: false));

        Assert.True(fixture.Notifier.WasWarningLost);
    }

    [Fact]
    public void WarningStopsSoundingWhenTheAlarmHasPlayedToItsEnd()
    {
        var fixture = new NotifierFixture(_defaultSound);
        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);

        fixture.Playbacks[^1].Complete();

        Assert.False(fixture.Notifier.IsWarningSounding);
        Assert.False(fixture.Notifier.WasWarningLost);
        Assert.Single(fixture.Toasts);
    }

    [Fact]
    public void UndecodableCustomSoundFallsBackToTheDefaultWithoutASecondToast()
    {
        var fixture = new NotifierFixture(_defaultSound);
        fixture.Settings = fixture.Settings with { LowBatterySoundPath = _customSound };
        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);

        fixture.Playbacks[0].Fail();

        Assert.Equal([_customSound, _defaultSound], fixture.Sounds.Select(uri => uri.LocalPath));
        Assert.Single(fixture.Toasts);
        Assert.True(fixture.Notifier.IsWarningSounding);
    }

    [Fact]
    public void MissingCustomSoundPlaysTheDefault()
    {
        var fixture = new NotifierFixture(_defaultSound);
        fixture.Settings = fixture.Settings with { LowBatterySoundPath = _customSound };
        File.Delete(_customSound);

        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);

        Assert.Equal(_defaultSound, Assert.Single(fixture.Sounds).LocalPath);
    }

    [Fact]
    public void WithoutAnySoundFileTheToastKeepsTheWindowsSound()
    {
        var fixture = new NotifierFixture(_defaultSound);
        File.Delete(_defaultSound);

        Assert.True(fixture.Notifier.Notify(4, 5, Mouse, isTest: false));

        Assert.Empty(fixture.Playbacks);
        Assert.False(Assert.Single(fixture.Toasts).IsMuted);
    }

    [Theory]
    [InlineData("action=stop", 0)]
    [InlineData("", 1)]
    [InlineData("anything else", 1)]
    public void StopButtonOnlySilencesAndEveryOtherClickAlsoOpensTheWindow(string argument, int expectedOpens)
    {
        var fixture = new NotifierFixture(_defaultSound);
        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);

        fixture.Notifier.OnToastInvoked(argument);

        Assert.False(fixture.Notifier.IsWarningSounding);
        Assert.Equal(1, fixture.Playbacks[0].DisposeCount);
        Assert.Equal(expectedOpens, fixture.OpenCount);
        Assert.Equal(0, fixture.WithdrawCount);
    }

    [Fact]
    public void ClearSilencesTheAlarmAndWithdrawsTheToast()
    {
        var fixture = new NotifierFixture(_defaultSound);
        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);

        fixture.Notifier.Clear();

        Assert.False(fixture.Notifier.IsWarningSounding);
        Assert.Equal(1, fixture.WithdrawCount);
    }

    [Theory]
    [InlineData("Other mouse", null)]
    [InlineData("Mouse", 0x5802)]
    public void AChargingMouseOnlyClearsItsOwnWarning(string model, int? protocolModelId)
    {
        var fixture = new NotifierFixture(_defaultSound);
        var other = new BatteryMonitor.Mouse(model, protocolModelId);
        fixture.Notifier.Notify(4, 5, other, isTest: false);
        fixture.Notifier.Notify(4, 5, Mouse, isTest: false);

        fixture.Notifier.Clear(other);
        Assert.True(fixture.Notifier.IsWarningSounding);
        Assert.Equal(0, fixture.WithdrawCount);

        fixture.Notifier.Clear(Mouse);
        Assert.False(fixture.Notifier.IsWarningSounding);
        Assert.Equal(1, fixture.WithdrawCount);
    }

    [Fact]
    public void TestAlarmDoesNotCountAsASoundingWarning()
    {
        var fixture = new NotifierFixture(_defaultSound);

        fixture.Notifier.Notify(4, 5, Mouse, isTest: true);

        Assert.Equal(1, fixture.Playbacks[0].PlayCount);
        Assert.False(fixture.Notifier.IsWarningSounding);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TestResultWaitsForTheAlarmInsteadOfClaimingIt(bool toastVisible)
    {
        var fixture = new NotifierFixture(_defaultSound) { IsToastVisible = toastVisible };
        fixture.Notifier.Notify(4, 5, Mouse, isTest: true);
        Assert.Equal((toastVisible, AlarmProgress.Starting), fixture.Notifier.TestResult);

        fixture.Playbacks[^1].IsSounding = true;
        Assert.Equal((toastVisible, AlarmProgress.Heard), fixture.Notifier.TestResult);

        fixture.Playbacks[^1].Fail();
        Assert.Equal((toastVisible, AlarmProgress.Failed), fixture.Notifier.TestResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TestResultCountsTheToastThatReplacesAFailedAlarm(bool firstToastVisible)
    {
        var fixture = new NotifierFixture(_defaultSound) { IsToastVisible = firstToastVisible };
        fixture.Notifier.Notify(4, 5, Mouse, isTest: true);
        fixture.IsToastVisible = !firstToastVisible;

        fixture.Playbacks[^1].Fail();

        Assert.Equal((true, AlarmProgress.Failed), fixture.Notifier.TestResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TestResultDoesNotCountTheAlarmOfARealWarning(bool isReplaced)
    {
        var fixture = new NotifierFixture(_defaultSound);
        fixture.Notifier.Notify(4, 5, Mouse, isTest: true);

        if (isReplaced)
        {
            fixture.Notifier.Notify(4, 5, Mouse, isTest: false);
            fixture.Playbacks[^1].IsSounding = true;
        }
        else
        {
            fixture.Notifier.StopAlarm();
        }

        Assert.Equal((true, AlarmProgress.None), fixture.Notifier.TestResult);
    }

    private sealed class NotifierFixture
    {
        public NotifierFixture(string defaultSoundPath)
        {
            var alarm = new AlarmSoundPlayer(
                () => throw new InvalidOperationException("These tests use the default output."),
                uri =>
                {
                    var playback = new FakePlayback { ThrowOnPlay = AlarmFailsToStart };
                    Sounds.Add(uri);
                    Playbacks.Add(playback);
                    return playback;
                });
            Notifier = new LowBatteryNotifier(alarm, defaultSoundPath, () => Settings, toast =>
            {
                Toasts.Add(toast);
                return IsToastVisible;
            }, () => WithdrawCount++, () => OpenCount++);
        }

        public LowBatteryNotifier Notifier { get; }
        public AppSettings Settings { get; set; } = new();
        public bool AlarmFailsToStart { get; set; }
        public bool IsToastVisible { get; set; } = true;
        public List<LowBatteryToast> Toasts { get; } = [];
        public List<Uri> Sounds { get; } = [];
        public List<FakePlayback> Playbacks { get; } = [];
        public int WithdrawCount { get; private set; }
        public int OpenCount { get; private set; }
    }
}
