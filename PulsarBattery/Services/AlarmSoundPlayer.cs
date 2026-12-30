using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace PulsarBattery.Services;

internal sealed record AlarmAudioOutput(string Id, bool IsEnabled, Func<Uri, IAlarmPlayback> CreatePlayback);

/// <summary>One sound on one output. Ends with exactly one of the two events.</summary>
internal interface IAlarmPlayback : IDisposable
{
    event EventHandler? Completed;
    event EventHandler? Failed;

    /// <summary>The output has confirmed that the sound plays; <see cref="Play"/> only asks for it.</summary>
    bool IsSounding { get; }

    void Play();
}

/// <summary>How far the last alarm got.</summary>
internal enum AlarmProgress
{
    /// <summary>There was none, or it was stopped.</summary>
    None,
    /// <summary>Requested, but no output has confirmed it yet.</summary>
    Starting,
    Heard,
    /// <summary>Every output failed.</summary>
    Failed,
}

internal sealed class AlarmSoundPlayer(
    Func<Task<IReadOnlyList<AlarmAudioOutput>>> enumerateOutputs,
    Func<Uri, IAlarmPlayback> createDefaultPlayback) : IDisposable
{
    private readonly object _gate = new();

    // Each playback with the way to start the fallback sound on the same output, or null when none is left.
    private readonly Dictionary<IAlarmPlayback, Func<IAlarmPlayback>?> _playbacks = new(ReferenceEqualityComparer.Instance);
    private long _generation;
    private bool _isRequested;
    private bool _isStarting;
    private bool _wasHeard;
    private bool _disposed;
    private Task _pendingStart = Task.CompletedTask;

    /// <summary>An alarm that <see cref="Play"/> accepted failed on every output, so nobody heard it.</summary>
    public event EventHandler? Silent;

    /// <summary>True from the request on, before any output has confirmed the sound; see <see cref="Progress"/>.</summary>
    public bool IsPlaying
    {
        get { lock (_gate) return _isStarting || _playbacks.Count > 0; }
    }

    public AlarmProgress Progress
    {
        get
        {
            lock (_gate)
            {
                return !_isRequested ? AlarmProgress.None
                    : _wasHeard || _playbacks.Keys.Any(playback => playback.IsSounding) ? AlarmProgress.Heard
                    : IsPlaying ? AlarmProgress.Starting
                    : AlarmProgress.Failed;
            }
        }
    }

    internal Task PendingStart
    {
        get { lock (_gate) return _pendingStart; }
    }

    /// <summary>Plays the sound once. An output that cannot play it gets one try with the fallback sound.</summary>
    public bool Play(Uri soundUri, bool allOutputs, Uri? fallbackUri = null)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            StopLocked();
            _isRequested = true;
            fallbackUri = fallbackUri == soundUri ? null : fallbackUri;
            if (!allOutputs)
            {
                _pendingStart = Task.CompletedTask;
                return TryStartLocked(createDefaultPlayback, soundUri, fallbackUri);
            }

            // Enumeration must not block the UI or delay Stop while Windows resolves endpoints.
            _isStarting = true;
            var generation = _generation;
            _pendingStart = Task.Run(() => PlayOnAllOutputsAsync(soundUri, fallbackUri, generation));
            return true;
        }
    }

    private async Task PlayOnAllOutputsAsync(Uri soundUri, Uri? fallbackUri, long generation)
    {
        IReadOnlyList<AlarmAudioOutput> outputs;
        try
        {
            outputs = await enumerateOutputs().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(nameof(AlarmSoundPlayer), $"Audio output enumeration failed: {ex}");
            outputs = Array.Empty<AlarmAudioOutput>();
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var started = false;
        foreach (var output in outputs)
        {
            if (!output.IsEnabled || string.IsNullOrWhiteSpace(output.Id) || !ids.Add(output.Id))
            {
                continue;
            }

            lock (_gate)
            {
                if (_disposed || generation != _generation)
                {
                    return;
                }

                started |= TryStartLocked(output.CreatePlayback, soundUri, fallbackUri);
            }
        }

        bool isSilent;
        lock (_gate)
        {
            if (_disposed || generation != _generation)
            {
                return;
            }

            if (!started)
            {
                TryStartLocked(createDefaultPlayback, soundUri, fallbackUri);
            }

            _isStarting = false;
            isSilent = IsSilentLocked();
        }

        RaiseIfSilent(isSilent);
    }

    private bool TryStartLocked(Func<Uri, IAlarmPlayback> createPlayback, Uri soundUri, Uri? fallbackUri) =>
        TryStartLocked(() => createPlayback(soundUri), fallbackUri is null ? null : () => createPlayback(fallbackUri));

    private bool TryStartLocked(Func<IAlarmPlayback> createPlayback, Func<IAlarmPlayback>? createFallback)
    {
        IAlarmPlayback? playback = null;
        try
        {
            playback = createPlayback();
            playback.Completed += OnPlaybackCompleted;
            playback.Failed += OnPlaybackFailed;
            _playbacks.Add(playback, createFallback);
            playback.Play();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(nameof(AlarmSoundPlayer), $"Starting alarm on an audio output failed: {ex}");
            if (playback is not null)
            {
                _playbacks.Remove(playback);
                ReleasePlayback(playback);
            }

            return createFallback is not null && TryStartLocked(createFallback, null);
        }
    }

    private void OnPlaybackCompleted(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (sender is IAlarmPlayback playback && _playbacks.Remove(playback))
            {
                _wasHeard = true;
                ReleasePlayback(playback);
            }
        }
    }

    private void OnPlaybackFailed(object? sender, EventArgs e)
    {
        bool isSilent;
        lock (_gate)
        {
            if (sender is not IAlarmPlayback playback || !_playbacks.Remove(playback, out var createFallback))
            {
                return;
            }

            ReleasePlayback(playback);
            if (createFallback is not null)
            {
                TryStartLocked(createFallback, null);
            }

            isSilent = IsSilentLocked();
        }

        RaiseIfSilent(isSilent);
    }

    private bool IsSilentLocked() => !_isStarting && !_wasHeard && _playbacks.Count == 0;

    // Never inside the lock: the subscriber takes its own lock before it calls into this class.
    private void RaiseIfSilent(bool isSilent)
    {
        if (isSilent)
        {
            Silent?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        _generation++;
        _isRequested = false;
        _isStarting = false;
        _wasHeard = false;
        var playbacks = new List<IAlarmPlayback>(_playbacks.Keys);
        _playbacks.Clear();
        foreach (var playback in playbacks)
        {
            ReleasePlayback(playback);
        }
    }

    private void ReleasePlayback(IAlarmPlayback playback)
    {
        try
        {
            playback.Completed -= OnPlaybackCompleted;
            playback.Failed -= OnPlaybackFailed;
        }
        catch (Exception ex)
        {
            Log.Warn(nameof(AlarmSoundPlayer), $"Removing audio end handlers failed: {ex.Message}");
        }

        try
        {
            playback.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(nameof(AlarmSoundPlayer), $"Releasing an alarm audio output failed: {ex}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            StopLocked();
        }
    }
}
