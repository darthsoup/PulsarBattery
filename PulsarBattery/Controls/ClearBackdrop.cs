using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace PulsarBattery.Controls;

/// <summary>Makes a window see-through, so that only its content shows.</summary>
internal sealed partial class ClearBackdrop : SystemBackdrop
{
    private static Windows.UI.Composition.Compositor? _compositor;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        DispatcherQueue.GetForCurrentThread().EnsureSystemDispatcherQueue();
        target.SystemBackdrop = (_compositor ??= new()).CreateColorBrush(Microsoft.UI.Colors.Transparent);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        // Never call the base: WinUI passes null for the target of a window, the base throws and the process ends.
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        base.OnTargetDisconnected(target);
        target.SystemBackdrop = null;
    }
}
