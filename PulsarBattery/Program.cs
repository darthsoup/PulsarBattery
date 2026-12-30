using PulsarBattery.Services;
using PulsarBattery.Tools;
using System;
using System.Linq;

namespace PulsarBattery;

/// <summary>Replaces the generated entry point, so a second start ends before WinUI, settings or HID are touched.</summary>
internal static class Program
{
    internal static LaunchKind Launch { get; private set; }
    internal static SingleInstance? Instance { get; private set; }

    [STAThread]
    private static void Main(string[] args)
    {
        Log.Initialize(args.Contains(App.VerboseArgument, StringComparer.OrdinalIgnoreCase));
        Launch = SingleInstance.GetLaunchKind(args);
        if (!TryClaimInstance())
        {
            return;
        }

        SelfInstallService.EndOutdatedCopies();
        BundleGuard.Start();
        XamlGeneratedProgram.XamlGeneratedMain();
    }

    private static bool TryClaimInstance()
    {
        try
        {
            Instance = SingleInstance.ForCurrentUser();
            return Instance.TryClaim(Launch, SelfInstallService.CurrentVersion);
        }
        catch (Exception ex)
        {
            // A guard that fails must not keep the app from starting.
            Log.Error(nameof(Program), ex);
            return true;
        }
    }
}
