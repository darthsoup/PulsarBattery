using System.Diagnostics;
using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class SingleInstanceTests : IDisposable
{
    private static readonly Version Older = new(1, 4, 9);
    private static readonly Version Current = new(1, 5, 0);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);

    // Long enough for an answer on a busy machine, short enough to wait it out.
    private static readonly TimeSpan Medium = TimeSpan.FromSeconds(1);

    // A random folder name, so no test ever meets another one or a real copy of the app.
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "PulsarBatteryInstanceTests-" + Guid.NewGuid().ToString("N"));
    private readonly List<RunningCopy> _copies = [];

    [Theory]
    [InlineData(LaunchKind.Open, LaunchDecision.Start)]
    [InlineData(LaunchKind.Background, LaunchDecision.Start)]
    [InlineData(LaunchKind.Handover, LaunchDecision.Start)]
    internal void StartsWhenNothingRuns(LaunchKind launch, LaunchDecision expected) =>
        Assert.Equal(expected, SingleInstance.Decide(launch, isRunning: false, Current, running: null));

    [Theory]
    // The user starts a copy: an update takes over, anything else shows the window that is there.
    [InlineData(LaunchKind.Open, "1.5.0", "1.4.9", LaunchDecision.ReplaceRunningCopy)]
    [InlineData(LaunchKind.Open, "1.5.0", "1.5.0", LaunchDecision.ShowRunningCopy)]
    [InlineData(LaunchKind.Open, "1.4.9", "1.5.0", LaunchDecision.ShowRunningCopy)]
    [InlineData(LaunchKind.Open, "1.5.0", null, LaunchDecision.ShowRunningCopy)]
    // Local builds are 0.0.0: a release replaces them, and they leave a release alone.
    [InlineData(LaunchKind.Open, "0.6.0", "0.0.0", LaunchDecision.ReplaceRunningCopy)]
    [InlineData(LaunchKind.Open, "0.0.0", "0.6.0", LaunchDecision.ShowRunningCopy)]
    [InlineData(LaunchKind.Background, "0.0.0", "0.6.0", LaunchDecision.Quit)]
    // Windows starts a copy at sign-in: an old startup entry must not displace a newer version.
    [InlineData(LaunchKind.Background, "1.4.9", "1.5.0", LaunchDecision.Quit)]
    [InlineData(LaunchKind.Background, "1.5.0", "1.5.0", LaunchDecision.Quit)]
    [InlineData(LaunchKind.Background, "1.5.0", null, LaunchDecision.Quit)]
    [InlineData(LaunchKind.Background, "1.10.0", "1.9.0", LaunchDecision.ReplaceRunningCopy)]
    // The running copy asked for its successor and exits on its own.
    [InlineData(LaunchKind.Handover, "1.5.0", "1.5.0", LaunchDecision.WaitThenStart)]
    [InlineData(LaunchKind.Handover, "1.5.0", "1.4.9", LaunchDecision.WaitThenStart)]
    internal void DecidesNextToARunningCopy(LaunchKind launch, string own, string? running, LaunchDecision expected) =>
        Assert.Equal(expected, SingleInstance.Decide(launch, isRunning: true, new Version(own), running is null ? null : new Version(running)));

    [Theory]
    [InlineData("", LaunchKind.Open)]
    [InlineData("--verbose", LaunchKind.Open)]
    [InlineData("--background", LaunchKind.Background)]
    [InlineData("--TRAY --verbose", LaunchKind.Background)]
    [InlineData("--restart --verbose", LaunchKind.Handover)]
    [InlineData(@"--cleanup-source-exe C:\Downloads\PulsarBattery.exe", LaunchKind.Handover)]
    internal void ReadsTheLaunchKindFromTheCommandLine(string arguments, LaunchKind expected) =>
        Assert.Equal(expected, SingleInstance.GetLaunchKind(arguments.Split(' ')));

    [Fact]
    public void NameDependsOnTheDataFolderOnly()
    {
        var name = SingleInstance.GetName(@"C:\Users\Someone\AppData\Local\PulsarBattery");

        Assert.Equal(name, SingleInstance.GetName(@"c:\users\someone\appdata\local\pulsarbattery\"));
        Assert.NotEqual(name, SingleInstance.GetName(@"C:\Users\Other\AppData\Local\PulsarBattery"));
        Assert.Matches("^PulsarBattery-[0-9A-F]{16}$", name);
    }

    [Fact]
    public void SecondStartShowsTheRunningWindowAndEnds()
    {
        var shows = 0;
        RunningCopy first = null!;
        first = Run(Current, show: () =>
        {
            Interlocked.Increment(ref shows);
            first.Instance.ConfirmShown();
        });

        Assert.True(first.Claimed);
        Assert.False(Run(Current).Claimed);
        Assert.False(Run(Older).Claimed);
        Assert.Equal(2, shows);
    }

    [Fact]
    public void BackgroundStartEndsWithoutShowingAWindow()
    {
        var shows = 0;
        Run(Current, show: () => Interlocked.Increment(ref shows));

        Assert.False(Run(Current, LaunchKind.Background).Claimed);
        Assert.False(Run(Older, LaunchKind.Background).Claimed);
        Assert.Equal(0, shows);
    }

    [Theory]
    [InlineData("1.4.9")]
    [InlineData("0.0.0")]
    public void UpdateAsksTheOlderCopyToExitAndTakesOver(string olderVersion)
    {
        var ownExits = 0;
        RunningCopy older = null!;
        older = Run(new Version(olderVersion), exit: () => older.End());

        var update = Run(Current, exit: () => Interlocked.Increment(ref ownExits));

        Assert.True(update.Claimed);
        Assert.True(older.HasEnded);
        Assert.Equal(0, ownExits);
        Assert.False(Run(Older, LaunchKind.Background).Claimed);
    }

    [Fact]
    public async Task HandoverWaitsUntilThePredecessorHasEnded()
    {
        var predecessor = Run(Current);
        var successor = Task.Run(() => Run(Current, LaunchKind.Handover));

        await Task.Delay(200);
        Assert.False(successor.IsCompleted);

        predecessor.End();
        Assert.True((await successor.WaitAsync(Patience)).Claimed);
    }

    [Fact]
    public async Task StartDuringTheExitOfTheRunningCopyBecomesTheNextOne()
    {
        // Its window is already closed, so nobody confirms the request to show it.
        var exiting = Run(Current, show: () => { });
        var next = Task.Run(() => Run(Current));

        await Task.Delay(200);
        exiting.End();

        Assert.True((await next.WaitAsync(Patience)).Claimed);
    }

    [Theory]
    [InlineData(LaunchKind.Open)]
    [InlineData(LaunchKind.Handover)]
    internal void StartsNextToACopyThatDoesNotRespond(LaunchKind launch)
    {
        var hung = Run(Current, listens: false);

        Assert.True(Run(Current, launch, timeout: Short).Claimed);
        Assert.False(hung.HasEnded);
    }

    [Fact]
    public void CopyStartedNextToAHungOneInheritsTheClaim()
    {
        var shows = 0;
        var hung = Run(Current, listens: false);
        RunningCopy second = null!;
        second = Run(Current, timeout: Short, show: () =>
        {
            Interlocked.Increment(ref shows);
            second.Instance.ConfirmShown();
        });
        Assert.False(Run(Current).Claimed);

        hung.End();

        Assert.False(Run(Current).Claimed);
        Assert.False(Run(Current, LaunchKind.Background).Claimed);
        Assert.Equal(2, shows);
    }

    [Fact]
    public void CopyStartedNextToAHungOnePublishesItsVersionOnlyAsItsHeir()
    {
        var hung = Run(Current, listens: false);
        RunningCopy local = null!;
        local = Run(new Version(0, 0, 0), timeout: Short, show: () => local.ConfirmUnlessEnded(), exit: () => local.End());
        Assert.True(local.Claimed);
        Assert.False(Run(Older, LaunchKind.Background).Claimed);

        hung.End();
        // Answered only after the takeover, because the end of the hung copy was signaled first.
        Assert.False(Run(new Version(0, 0, 0)).Claimed);

        Assert.True(Run(Older, timeout: Medium).Claimed);
        Assert.True(local.HasEnded);
    }

    [Fact]
    public void HeirOfAHungCopyKeepsTheClaimWhileItExits()
    {
        var exits = 0;
        var hung = Run(Older, listens: false);
        RunningCopy heir = null!;
        // Its process still saves when the update gives up waiting.
        heir = Run(Current, timeout: Short, show: () => heir.Instance.ConfirmShown(), exit: () => Interlocked.Increment(ref exits));
        hung.End();
        // Answered only after the takeover, because the end of the hung copy was signaled first.
        Assert.False(Run(Current).Claimed);

        var update = Run(new Version(1, 6, 0), timeout: Medium);
        Assert.Equal(1, exits);
        update.End();

        // Had the update owned the mutex, its end would have left it to this start.
        Assert.False(Run(Current, LaunchKind.Background).Claimed);
    }

    [Theory]
    [InlineData("1.4.9", false)]
    [InlineData("1.6.0", true)]
    public void CopyNextToAHungOneExitsOnlyForANewerOne(string version, bool replaces)
    {
        var hung = Run(new Version(1, 0, 0), listens: false);
        RunningCopy second = null!;
        second = Run(Current, timeout: Short, show: () => second.ConfirmUnlessEnded(), exit: () => second.End());

        Assert.Equal(replaces, Run(new Version(version), timeout: Medium).Claimed);

        Assert.Equal(replaces, second.HasEnded);
        Assert.False(hung.HasEnded);
    }

    [Theory]
    [InlineData(false)]
    // The listener of a process still takes requests while its window hangs.
    [InlineData(true)]
    public void LaterStartsMeetTheHealthyCopyNextToAnOlderHungOneAtOnce(bool hungCopyListens)
    {
        var shows = 0;
        var hung = Run(Older, listens: hungCopyListens);
        RunningCopy second = null!;
        second = Run(Current, timeout: Medium, show: () =>
        {
            Interlocked.Increment(ref shows);
            second.Instance.ConfirmShown();
        });
        Assert.True(second.Claimed);
        var start = Stopwatch.GetTimestamp();

        Assert.False(Run(Current, LaunchKind.Background).Claimed);
        Assert.Equal(0, shows);
        Assert.False(Run(Current).Claimed);
        Assert.Equal(1, shows);

        Assert.True(Stopwatch.GetElapsedTime(start) < Patience / 2);
        Assert.False(hung.HasEnded);
    }

    private RunningCopy Run(
        Version version, LaunchKind launch = LaunchKind.Open, Action? show = null, Action? exit = null,
        bool listens = true, TimeSpan? timeout = null)
    {
        var copy = new RunningCopy(_folder, version, launch, show ?? (() => { }), exit ?? (() => { }), listens, timeout ?? Patience);
        lock (_copies)
        {
            _copies.Add(copy);
        }

        return copy;
    }

    public void Dispose() => _copies.ForEach(copy => copy.End());

    /// <summary>A thread stands in for a process: it owns the mutex and abandons it when it ends.</summary>
    private sealed class RunningCopy
    {
        private readonly ManualResetEventSlim _end = new();
        private readonly Thread _thread;

        public SingleInstance Instance { get; }
        public bool Claimed { get; private set; }
        public bool HasEnded => !_thread.IsAlive;

        public RunningCopy(string folder, Version version, LaunchKind launch, Action show, Action exit, bool listens, TimeSpan timeout)
        {
            Instance = new SingleInstance(folder) { ResponseTimeout = timeout, HandoverTimeout = timeout };
            using var started = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                Claimed = Instance.TryClaim(launch, version);
                if (Claimed && listens)
                {
                    Instance.Listen(show, exit);
                }

                started.Set();
                if (Claimed)
                {
                    _end.Wait();
                }
            }) { IsBackground = true };
            _thread.Start();
            Assert.True(started.Wait(Patience * 2));
        }

        /// <summary>The listener belongs to the process, which here outlives the copy.</summary>
        public void ConfirmUnlessEnded()
        {
            if (!HasEnded)
            {
                Instance.ConfirmShown();
            }
        }

        public void End()
        {
            _end.Set();
            _thread.Join(Patience);
        }
    }
}
