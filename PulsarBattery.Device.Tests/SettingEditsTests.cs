using PulsarBattery.Device;
using PulsarBattery.Insights;

namespace PulsarBattery.Device.Tests;

public sealed class SettingEditsTests
{
    private static readonly DeviceSettings Confirmed = new(1000, 3, true, 1600, 2, 10, false, false, 60);
    private readonly SettingEdits _edits = new();

    [Fact]
    public void The_latest_value_of_a_setting_wins()
    {
        _edits.Add(new DeviceSettings(DebounceMs: 4));
        _edits.Add(new DeviceSettings(DebounceMs: 5));

        Assert.Equal(new DeviceSettings(DebounceMs: 5), _edits.Start());
        _edits.Finish();
        Assert.Null(_edits.Start());
    }

    [Fact]
    public void Different_settings_are_written_one_by_one_in_order()
    {
        _edits.Add(new DeviceSettings(PollingRateHz: 500));
        _edits.Add(new DeviceSettings(MotionSync: false));
        _edits.Add(new DeviceSettings(PollingRateHz: 2000));

        Assert.Equal(new DeviceSettings(MotionSync: false), _edits.Start());
        Assert.Equal(new DeviceSettings(PollingRateHz: 2000), _edits.Start());
    }

    [Fact]
    public void Edits_stay_visible_until_they_are_finished()
    {
        _edits.Add(new DeviceSettings(LodMm10: 20));
        Assert.Equal(Confirmed with { LodMm10 = 20 }, _edits.ApplyTo(Confirmed));

        _edits.Start();
        Assert.Equal(Confirmed with { LodMm10 = 20 }, _edits.ApplyTo(Confirmed));

        _edits.Add(new DeviceSettings(LodMm10: 7));
        Assert.Equal(Confirmed with { LodMm10 = 7 }, _edits.ApplyTo(Confirmed));

        _edits.Finish();
        Assert.Equal(Confirmed with { LodMm10 = 7 }, _edits.ApplyTo(Confirmed));

        _edits.Clear();
        Assert.Equal(Confirmed, _edits.ApplyTo(Confirmed));
    }

    [Fact]
    public void Dpi_values_of_different_stages_do_not_replace_each_other()
    {
        _edits.Add(new DeviceSettings(Dpi: 800, DpiStage: 2));
        _edits.Add(new DeviceSettings(DpiStage: 3));
        _edits.Add(new DeviceSettings(Dpi: 3200, DpiStage: 3));

        Assert.Equal(new DeviceSettings(Dpi: 800, DpiStage: 2), _edits.Start());
        Assert.Equal(new DeviceSettings(DpiStage: 3), _edits.Start());
        Assert.Equal(new DeviceSettings(Dpi: 3200, DpiStage: 3), _edits.Start());
    }

    [Fact]
    public void A_stage_switch_that_a_waiting_dpi_value_needs_is_kept()
    {
        _edits.Add(new DeviceSettings(DpiStage: 3));
        _edits.Add(new DeviceSettings(Dpi: 850, DpiStage: 3));
        _edits.Add(new DeviceSettings(DpiStage: 4));

        Assert.Equal(new DeviceSettings(DpiStage: 3), _edits.Start());
        Assert.Equal(new DeviceSettings(Dpi: 850, DpiStage: 3), _edits.Start());
        Assert.Equal(new DeviceSettings(DpiStage: 4), _edits.Start());
    }

    [Fact]
    public void The_dpi_of_a_stage_is_unknown_until_the_mouse_has_switched_to_it()
    {
        _edits.Add(new DeviceSettings(DpiStage: 1));
        var shown = _edits.ApplyTo(Confirmed);
        Assert.Equal(Confirmed with { Dpi = null, DpiStage = 1 }, shown);

        // The number of the old stage is a real choice for the new one.
        var edit = new DeviceSettings(Dpi: Confirmed.Dpi, DpiStage: 1);
        Assert.False(SettingEdits.IsAlreadyIn(shown, edit));
        _edits.Add(edit);
        Assert.Equal(Confirmed with { DpiStage = 1 }, _edits.ApplyTo(Confirmed));

        Assert.Equal(new DeviceSettings(DpiStage: 1), _edits.Start());
        _edits.Finish();
        Assert.Equal(edit, _edits.Start());
    }

    [Fact]
    public void Choosing_the_active_stage_again_keeps_its_dpi()
    {
        _edits.Add(new DeviceSettings(DpiStage: 1));
        _edits.Add(new DeviceSettings(DpiStage: Confirmed.DpiStage));

        Assert.Equal(Confirmed, _edits.ApplyTo(Confirmed));
    }

    [Fact]
    public void An_edit_is_recognized_in_the_values_of_the_mouse()
    {
        Assert.True(SettingEdits.IsAlreadyIn(Confirmed, new DeviceSettings(AngleSnap: false)));
        Assert.False(SettingEdits.IsAlreadyIn(Confirmed, new DeviceSettings(AngleSnap: true)));
        Assert.False(SettingEdits.IsAlreadyIn(Confirmed, new DeviceSettings(Dpi: 1600, DpiStage: 1)));
    }

    [Theory]
    [InlineData(10, "10 s")]
    [InlineData(60, "1 min")]
    [InlineData(90, "1 min 30 s")]
    [InlineData(120, "2 min")]
    [InlineData(1800, "30 min")]
    public void Sleep_times_read_like_durations(int seconds, string expected) =>
        Assert.Equal(expected, SettingText.Duration(seconds));

    [Fact]
    public void Every_setting_has_a_name()
    {
        foreach (var field in Enum.GetValues<DeviceSettingField>().Where(field => field != DeviceSettingField.None))
        {
            Assert.NotEmpty(SettingText.Name(field));
        }
    }
}
