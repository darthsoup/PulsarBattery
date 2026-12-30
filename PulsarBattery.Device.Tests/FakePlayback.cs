using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

internal sealed class FakePlayback : IAlarmPlayback
{
    public event EventHandler? Completed;
    public event EventHandler? Failed;
    public bool IsSounding { get; set; }
    public bool ThrowOnPlay { get; init; }
    public bool ThrowOnDispose { get; init; }
    public int PlayCount { get; private set; }
    public int DisposeCount { get; private set; }

    public void Play()
    {
        PlayCount++;
        if (ThrowOnPlay)
            throw new InvalidOperationException("Output failed to start.");
    }

    public void Complete() => Completed?.Invoke(this, EventArgs.Empty);

    public void Fail() => CaptureFailure()();

    /// <summary>The failure as Windows posts it: it still arrives after the player let go of this playback.</summary>
    public Action CaptureFailure()
    {
        var failed = Failed;
        return () => failed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        DisposeCount++;
        if (ThrowOnDispose)
            throw new InvalidOperationException("Output failed to dispose.");
    }
}
