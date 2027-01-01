using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using PulsarBattery.Tools;
using System;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace PulsarBattery.Services;

/// <summary>Puts the main window back where the user left it and remembers every later move.</summary>
internal sealed partial class WindowPlacementKeeper : IDisposable
{
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    private readonly AppWindow _window;
    private readonly DispatcherQueueTimer _saveTimer;

    // What the window was last given or found in; only a difference from it is a change worth saving.
    private WindowPlacement? _current;
    private int _minimumSizeDpi;

    public WindowPlacementKeeper(AppWindow window, DispatcherQueue dispatcher)
    {
        _window = window;
        _saveTimer = dispatcher.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(500);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick += (_, _) => Save();
        _window.Changed += Window_Changed;

        // A start in the tray lays out the page long before the first show, so it needs the final size now.
        Restore(isShowing: false);
    }

    private OverlappedPresenter? Presenter => _window.Presenter as OverlappedPresenter;

    /// <summary>Shows the window where the user left it, also if displays have changed while it was hidden.</summary>
    public void Show()
    {
        if (Presenter is { State: OverlappedPresenterState.Minimized } minimized)
        {
            minimized.Restore();
        }
        else if (!_window.IsVisible)
        {
            Restore(isShowing: true);
        }

        _window.Show();
    }

    private void Restore(bool isShowing)
    {
        try
        {
            if (Presenter is not { } presenter || presenter.State == OverlappedPresenterState.Minimized)
            {
                return;
            }

            if (presenter.State == OverlappedPresenterState.Maximized)
            {
                // A maximized window stays maximized while hidden, so it only needs a new place if its display is gone.
                if (DisplayArea.GetFromWindowId(_window.Id, DisplayAreaFallback.None) is not null)
                {
                    return;
                }

                presenter.Restore();
            }

            var saved = AppSettingsService.Current.Window;
            var display = saved is null
                ? DisplayArea.GetFromWindowId(_window.Id, DisplayAreaFallback.Nearest)
                : DisplayArea.GetFromRect(new RectInt32(saved.X, saved.Y, saved.Width, saved.Height), DisplayAreaFallback.Nearest);
            _current = WindowBounds.Fit(saved, display.WorkArea, GetDpi(display));
            var bounds = _current.IsMaximized && !isShowing
                ? display.WorkArea
                : new RectInt32(_current.X, _current.Y, _current.Width, _current.Height);

            // Windows rescales a window that reaches a display with another scale, so only the second call is exact.
            _window.MoveAndResize(bounds);
            UpdateMinimumSize();
            _window.MoveAndResize(bounds);
            if (_current.IsMaximized && isShowing)
            {
                // This also shows the window, so it never appears at its smaller size first.
                presenter.Maximize();
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(WindowPlacementKeeper), ex);
        }
    }

    /// <summary>Remembers the placement now; call before the window is hidden or closed.</summary>
    public void Save()
    {
        _saveTimer.Stop();
        try
        {
            if (!_window.IsVisible || Presenter is not { } presenter)
            {
                return;
            }

            var display = DisplayArea.GetFromWindowId(_window.Id, DisplayAreaFallback.Nearest);
            var dpi = GetDpi(display);
            var placement = presenter.State switch
            {
                OverlappedPresenterState.Restored => new WindowPlacement(
                    _window.Position.X, _window.Position.Y, _window.Size.Width, _window.Size.Height, Dpi: dpi),
                // Keeps the size to go back to, moved to the display the window is maximized on.
                OverlappedPresenterState.Maximized => WindowBounds.Fit(_current, display.WorkArea, dpi) with { IsMaximized = true },
                _ => _current,
            };
            if (placement != _current)
            {
                _current = placement;
                AppSettingsService.Update(settings => settings with { Window = placement });
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(WindowPlacementKeeper), ex);
        }
    }

    public void Dispose()
    {
        _saveTimer.Stop();
        _window.Changed -= Window_Changed;
    }

    private void Window_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        try
        {
            UpdateMinimumSize();
            if (args.DidPositionChange || args.DidSizeChange)
            {
                _saveTimer.Stop();
                _saveTimer.Start();
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(WindowPlacementKeeper), ex);
        }
    }

    private void UpdateMinimumSize()
    {
        var display = DisplayArea.GetFromWindowId(_window.Id, DisplayAreaFallback.Nearest);
        var dpi = GetDpi(display);
        if (dpi == _minimumSizeDpi || Presenter is not { } presenter)
        {
            return;
        }

        var minimum = WindowBounds.MinimumSize(display.WorkArea, dpi);
        presenter.PreferredMinimumWidth = minimum.Width;
        presenter.PreferredMinimumHeight = minimum.Height;
        _minimumSizeDpi = dpi;
    }

    internal static int GetDpi(DisplayArea display)
    {
        const int EffectiveDpi = 0;
        var monitor = Win32Interop.GetMonitorFromDisplayId(display.DisplayId);
        return GetDpiForMonitor(monitor, EffectiveDpi, out var dpi, out _) == 0 ? (int)dpi : 96;
    }
}
