using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Core;
using Windows.Media.Devices;
using Windows.Media.Playback;

namespace PulsarBattery.Services;

internal static class WindowsAlarmAudio
{
    public static IAlarmPlayback CreateDefaultPlayback(Uri soundUri) => new Playback(soundUri, null);

    public static async Task<IReadOnlyList<AlarmAudioOutput>> EnumerateOutputsAsync()
    {
        var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioRenderSelector());
        var outputs = new List<AlarmAudioOutput>(devices.Count);
        foreach (var device in devices)
        {
            outputs.Add(new AlarmAudioOutput(device.Id, device.IsEnabled, uri => new Playback(uri, device)));
        }

        Log.Info(nameof(WindowsAlarmAudio), $"Found {outputs.Count} audio outputs for the low-battery alarm.");
        return outputs;
    }

    private sealed class Playback : IAlarmPlayback
    {
        private MediaPlayer? _player;
        private MediaSource? _source;
        private readonly string _outputName;
        private volatile bool _isSounding;
        private int _endPosted;
        private int _disposed;

        public event EventHandler? Completed;
        public event EventHandler? Failed;

        public bool IsSounding => _isSounding;

        public Playback(Uri soundUri, DeviceInformation? device)
        {
            _outputName = device?.Name ?? "Windows default output";
            try
            {
                _player = new MediaPlayer
                {
                    AudioCategory = MediaPlayerAudioCategory.Alerts,
                    AutoPlay = false,
                    IsLoopingEnabled = false,
                };
                _player.CommandManager.IsEnabled = false;
                if (device is not null)
                {
                    _player.AudioDevice = device;
                }

                _player.MediaOpened += OnMediaOpened;
                _player.MediaEnded += OnMediaEnded;
                _player.MediaFailed += OnMediaFailed;
                _player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
                _source = MediaSource.CreateFromUri(soundUri);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Play()
        {
            var player = _player ?? throw new ObjectDisposedException(nameof(Playback));
            player.Source = _source;
            player.Play();
            try
            {
                Log.Info(nameof(WindowsAlarmAudio), $"Low-battery sound requested on '{_outputName}'; sound level={player.AudioStateMonitor.SoundLevel}.");
            }
            catch (Exception ex)
            {
                Log.Warn(nameof(WindowsAlarmAudio), $"Sound started; audio-level diagnostics unavailable: {ex.Message}");
            }
        }

        private void OnMediaOpened(MediaPlayer sender, object args) =>
            Log.Info(nameof(WindowsAlarmAudio), $"Low-battery sound opened on '{_outputName}'.");

        private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
        {
            try
            {
                var state = sender.PlaybackState;
                _isSounding |= state == MediaPlaybackState.Playing;
                Log.Info(nameof(WindowsAlarmAudio), $"Low-battery audio on '{_outputName}' state={state}.");
            }
            catch (Exception ex)
            {
                Log.Warn(nameof(WindowsAlarmAudio), $"Audio state unavailable during teardown: {ex.Message}");
            }
        }

        private void OnMediaEnded(MediaPlayer sender, object args) => PostEnd(failed: false);

        private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            Log.Error(nameof(WindowsAlarmAudio), $"Low-battery sound failed on '{_outputName}': {args.ErrorMessage}; error={args.ExtendedErrorCode}");
            PostEnd(failed: true);
        }

        private void PostEnd(bool failed)
        {
            if (Interlocked.Exchange(ref _endPosted, 1) != 0)
            {
                return;
            }

            // Release the native callback before disposal can wait for its player resources.
            _ = Task.Run(() => (failed ? Failed : Completed)?.Invoke(this, EventArgs.Empty));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var player = _player;
            _player = null;
            var source = _source;
            _source = null;
            try
            {
                if (player is not null)
                {
                    player.MediaOpened -= OnMediaOpened;
                    player.MediaEnded -= OnMediaEnded;
                    player.MediaFailed -= OnMediaFailed;
                    player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
                    player.Pause();
                }
            }
            catch (Exception ex)
            {
                Log.Warn(nameof(WindowsAlarmAudio), $"Stopping audio on '{_outputName}' failed: {ex.Message}");
            }

            // Pause is instant, but releasing a sound that is still opening blocked for two seconds without an audio device.
            _ = Task.Run(() => Release(player, source));
        }

        private void Release(MediaPlayer? player, MediaSource? source)
        {
            try
            {
                if (player is not null)
                {
                    player.Source = null;
                    player.Dispose();
                }

                source?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn(nameof(WindowsAlarmAudio), $"Releasing audio on '{_outputName}' failed: {ex.Message}");
            }
        }
    }
}
