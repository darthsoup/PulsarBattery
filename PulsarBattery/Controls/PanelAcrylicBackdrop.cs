using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System.Collections.Generic;

namespace PulsarBattery.Controls;

/// <summary>Acrylic of the Quick Settings kind; <see cref="DesktopAcrylicBackdrop"/> only knows the one of menus.</summary>
public sealed partial class PanelAcrylicBackdrop : SystemBackdrop
{
    // Kept for good: the garbage collector would release a target on its own thread, and WinUI ends the process then.
    private static readonly List<object> Targets = [];

    // Always active: otherwise the acrylic turns solid while the flyout slides out without the activation.
    private readonly SystemBackdropConfiguration _configuration = new() { IsInputActive = true };
    private DesktopAcrylicController? _controller;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        Targets.Add(target);
        CopyDefaults(target, xamlRoot);
        _controller = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Base };
        _controller.SetSystemBackdropConfiguration(_configuration);
        _controller.AddSystemBackdropTarget(target);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot) =>
        CopyDefaults(target, xamlRoot);

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        base.OnTargetDisconnected(target);
        _controller?.RemoveSystemBackdropTarget(target);
        _controller?.Dispose();
        _controller = null;
    }

    private void CopyDefaults(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        var defaults = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        _configuration.Theme = defaults.Theme;
        _configuration.IsHighContrast = defaults.IsHighContrast;
        _configuration.HighContrastBackgroundColor = defaults.HighContrastBackgroundColor;
    }
}
