using PulsarBattery.Tools;
using System.Globalization;

namespace PulsarBattery.Device.Tests;

public sealed class LocalizationServiceTests
{
    [Theory]
    [InlineData("de-DE", "en-GB", "de-DE")]
    [InlineData("DE-de", "en-GB", "de-DE")]
    [InlineData("en-US", "de-DE", "en-US")]
    [InlineData(null, "de-DE", "de-DE")]
    [InlineData(null, "de-AT", "de-DE")]
    [InlineData(null, "en-GB", "en-US")]
    [InlineData(null, "fr-FR", "en-US")]
    [InlineData("xx-XX", "de-DE", "de-DE")]
    public void LocaleFor_PrefersSettingAndFallsBackToWindows(string? setting, string windowsCulture, string expected)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(windowsCulture);
        try
        {
            Assert.Equal(expected, LocalizationService.LocaleFor(setting));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
