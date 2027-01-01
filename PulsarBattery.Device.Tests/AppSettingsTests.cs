using System.Text.Json;
using System.Text.Json.Nodes;
using PulsarBattery.Services;
using PulsarBattery.Tools;

namespace PulsarBattery.Device.Tests;

public sealed class AppSettingsTests
{
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void InvalidIntervalsFallBackToFiniteDefaults(double invalidValue)
    {
        var result = AppSettings.Sanitize(new AppSettings
        {
            PollIntervalMinutes = invalidValue,
            LogIntervalMinutes = invalidValue,
            AlertCooldownMinutes = invalidValue,
        });

        Assert.Equal(1, result.PollIntervalMinutes);
        Assert.Equal(5, result.LogIntervalMinutes);
        Assert.Equal(20, result.AlertCooldownMinutes);
    }

    [Fact]
    public void OutOfRangeValuesAreClampedAndLocaleIsNormalized()
    {
        var result = AppSettings.Sanitize(new AppSettings
        {
            PollIntervalMinutes = 0,
            LogIntervalMinutes = 1000,
            AlertCooldownMinutes = -20,
            AlertThresholdUnlockedPercent = -1,
            AlertThresholdLockedPercent = 101,
            LowBatterySoundPath = "  ",
            Language = "  DE-de  ",
        });

        Assert.Equal(1, result.PollIntervalMinutes);
        Assert.Equal(240, result.LogIntervalMinutes);
        Assert.Equal(0, result.AlertCooldownMinutes);
        Assert.Equal(0, result.AlertThresholdUnlockedPercent);
        Assert.Equal(100, result.AlertThresholdLockedPercent);
        Assert.Null(result.LowBatterySoundPath);
        Assert.Equal("de-DE", result.Language);
        Assert.Equal(result, AppSettings.Sanitize(result));
    }

    [Theory]
    [InlineData(0, 800, 96)]
    [InlineData(1120, -1, 96)]
    [InlineData(1120, 800, 0)]
    public void UnusableWindowPlacementIsForgotten(int width, int height, int dpi)
    {
        var result = AppSettings.Sanitize(new AppSettings { Window = new WindowPlacement(10, 10, width, height, Dpi: dpi) });

        Assert.Null(result.Window);
    }

    [Fact]
    public void ValidSettingsRemainUnchanged()
    {
        var settings = new AppSettings
        {
            PollIntervalMinutes = 2.5,
            LogIntervalMinutes = 7.5,
            AlertCooldownMinutes = 0,
            LowBatterySoundPath = @"C:\Sounds\battery.wav",
            Language = "en-US",
            EnableBeeps = false,
            PlayAlarmOnAllAudioDevices = true,
            ShowBatteryInTray = false,
            UseTaskbarStrip = true,
        };

        Assert.Equal(settings, AppSettings.Sanitize(settings));
    }

    [Fact]
    public void TheTaskbarShowsThePercentageInTheIconUntilTheStripIsChosen()
    {
        Assert.True(new AppSettings().ShowBatteryInTray);
        Assert.False(Parse("""{"ShowBatteryInTray":true}""").UseTaskbarStrip);
        Assert.True(Parse("""{"UseTaskbarStrip":true}""").UseTaskbarStrip);
    }

    [Fact]
    public void FieldsMissingFromAnOlderFileGetTheirDefaults()
    {
        var customized = new AppSettings
        {
            PollIntervalMinutes = 2,
            LogIntervalMinutes = 7,
            AlertThresholdUnlockedPercent = 11,
            AlertThresholdLockedPercent = 44,
            EnableBeeps = false,
            PlayAlarmOnAllAudioDevices = true,
            LowBatterySoundPath = @"C:\Sounds\battery.wav",
            AlertCooldownMinutes = 3,
            MinimizeToTrayOnClose = false,
            HasShownTrayHint = true,
            ShowBatteryInTray = false,
            Language = "de-DE",
            Theme = AppSettings.DarkTheme,
            Window = new WindowPlacement(1, 2, 800, 600, IsMaximized: true),
            UseTaskbarStrip = true,
        };
        var complete = ToJson(customized);
        var defaults = ToJson(new AppSettings());

        Assert.Equal(new AppSettings(), Parse("{}"));
        foreach (var name in complete.Select(property => property.Key))
        {
            var older = complete.DeepClone().AsObject();
            older.Remove(name);
            var expected = older.DeepClone().AsObject();
            if (defaults[name] is { } value)
            {
                expected[name] = value.DeepClone();
            }

            Assert.False(JsonNode.DeepEquals(complete[name], defaults[name]), $"{name} must differ from its default here.");
            Assert.True(JsonNode.DeepEquals(expected, ToJson(Parse(older.ToJsonString()))), $"{name} lost its default.");
        }
    }

    [Theory]
    [InlineData("light", "light")]
    [InlineData(" Dark ", "dark")]
    [InlineData("LIGHT", "light")]
    [InlineData("auto", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void UnknownThemesFollowWindows(string? theme, string? expected)
    {
        Assert.Equal(expected, AppSettings.Sanitize(new AppSettings { Theme = theme }).Theme);
    }

    [Theory]
    [InlineData(800, 600, true)]
    [InlineData(1, 1, true)]
    [InlineData(0, 600, false)]
    [InlineData(800, 0, false)]
    [InlineData(-800, 600, false)]
    public void WindowBoundsWithoutAnAreaAreForgotten(int width, int height, bool isKept)
    {
        var window = new WindowPlacement(-1920, -40, width, height);

        Assert.Equal(isKept ? window : null, AppSettings.Sanitize(new AppSettings { Window = window }).Window);
    }

    [Fact]
    public void UnsupportedLocaleFallsBackToSystemLanguage()
    {
        Assert.Null(AppSettings.Sanitize(new AppSettings { Language = "unsupported" }).Language);
    }

    private static JsonObject ToJson(AppSettings settings) =>
        JsonSerializer.SerializeToNode(settings, SettingsJsonContext.Default.AppSettings)!.AsObject();

    private static AppSettings Parse(string json) =>
        JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)!;
}
