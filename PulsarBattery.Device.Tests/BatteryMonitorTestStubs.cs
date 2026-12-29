namespace PulsarBattery.Services;

// The source-linked monitor tests inject notifications and never initialize the Windows notification service.
internal static class NotificationHelper
{
    public static bool IsWarningSounding => throw NotInjected();

    public static bool WasWarningLost => throw NotInjected();

    public static bool NotifyLowBattery(int percentage, int threshold, BatteryMonitor.Mouse? mouse) => throw NotInjected();

    public static void StopLowBatterySound() => throw NotInjected();

    public static void ClearLowBattery() => throw NotInjected();

    private static InvalidOperationException NotInjected() => new("Inject this callback in monitor tests.");
}
