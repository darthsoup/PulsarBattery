using PulsarBattery.Device;
using PulsarBattery.Insights;

namespace PulsarBattery.Device.Tests;

public sealed class SettingEditsTests
{
    private static readonly DeviceSettings Confirmed = new(1000, 3, true, 1600, 2, 10, false, false, 60);
    private static readonly DeviceTarget Mouse = new("protocol", "receiver", "receiver");
    private static readonly DeviceTarget OtherMouse = new("protocol", "cable", "cable");
    private readonly SettingEdits _edits = new();

    [Fact]
    public void The_latest_value_of_a_setting_wins()
    {
        Add(new DeviceSettings(DebounceMs: 4));
        Add(new DeviceSettings(DebounceMs: 5));

        Assert.Equal(new DeviceSettings(DebounceMs: 5), Start());
        _edits.Finish();
        Assert.Null(Start());
    }

    [Fact]
    public void Different_settings_are_written_one_by_one_in_order()
    {
        Add(new DeviceSettings(PollingRateHz: 500));
        Add(new DeviceSettings(MotionSync: false));
        Add(new DeviceSettings(PollingRateHz: 2000));

        Assert.Equal(new DeviceSettings(MotionSync: false), Start());
        Assert.Equal(new DeviceSettings(PollingRateHz: 2000), Start());
    }

    [Fact]
    public void Edits_stay_visible_until_they_are_finished()
    {
        Add(new DeviceSettings(LodMm10: 20));
        Assert.Equal(Confirmed with { LodMm10 = 20 }, _edits.ApplyTo(Confirmed));

        Start();
        Assert.Equal(Confirmed with { LodMm10 = 20 }, _edits.ApplyTo(Confirmed));

        Add(new DeviceSettings(LodMm10: 7));
        Assert.Equal(Confirmed with { LodMm10 = 7 }, _edits.ApplyTo(Confirmed));

        _edits.Finish();
        Assert.Equal(Confirmed with { LodMm10 = 7 }, _edits.ApplyTo(Confirmed));

        _edits.Clear();
        Assert.Equal(Confirmed, _edits.ApplyTo(Confirmed));
    }

    [Fact]
    public void Dpi_values_of_different_stages_do_not_replace_each_other()
    {
        Add(new DeviceSettings(Dpi: 800, DpiStage: 2));
        Add(new DeviceSettings(DpiStage: 3));
        Add(new DeviceSettings(Dpi: 3200, DpiStage: 3));

        Assert.Equal(new DeviceSettings(Dpi: 800, DpiStage: 2), Start());
        Assert.Equal(new DeviceSettings(DpiStage: 3), Start());
        Assert.Equal(new DeviceSettings(Dpi: 3200, DpiStage: 3), Start());
    }

    [Fact]
    public void A_stage_switch_that_a_waiting_dpi_value_needs_is_kept()
    {
        Add(new DeviceSettings(DpiStage: 3));
        Add(new DeviceSettings(Dpi: 850, DpiStage: 3));
        Add(new DeviceSettings(DpiStage: 4));

        Assert.Equal(new DeviceSettings(DpiStage: 3), Start());
        Assert.Equal(new DeviceSettings(Dpi: 850, DpiStage: 3), Start());
        Assert.Equal(new DeviceSettings(DpiStage: 4), Start());
    }

    [Fact]
    public void The_dpi_of_a_stage_is_unknown_until_the_mouse_has_switched_to_it()
    {
        Add(new DeviceSettings(DpiStage: 1));
        var shown = _edits.ApplyTo(Confirmed);
        Assert.Equal(Confirmed with { Dpi = null, DpiStage = 1 }, shown);

        // The number of the old stage is a real choice for the new one.
        var edit = new DeviceSettings(Dpi: Confirmed.Dpi, DpiStage: 1);
        Assert.False(SettingEdits.IsAlreadyIn(shown, edit));
        Add(edit);
        Assert.Equal(Confirmed with { DpiStage = 1 }, _edits.ApplyTo(Confirmed));

        Assert.Equal(new DeviceSettings(DpiStage: 1), Start());
        _edits.Finish();
        Assert.Equal(edit, Start());
    }

    [Fact]
    public void Choosing_the_active_stage_again_keeps_its_dpi()
    {
        Add(new DeviceSettings(DpiStage: 1));
        Add(new DeviceSettings(DpiStage: Confirmed.DpiStage));

        Assert.Equal(Confirmed, _edits.ApplyTo(Confirmed));
    }

    [Fact]
    public void A_failure_that_a_newer_choice_overtook_is_not_reported()
    {
        Add(new DeviceSettings(PollingRateHz: 500));
        Start();
        Add(new DeviceSettings(PollingRateHz: 250));

        Assert.False(_edits.Fail());
        Assert.Empty(_edits.Failed);

        Assert.Equal(new DeviceSettings(PollingRateHz: 250), Start());
        _edits.Finish();
        Assert.Empty(_edits.Failed);
        Assert.Empty(TakeFailed(activeStage: 2));
    }

    [Fact]
    public void A_newer_choice_removes_only_the_failure_of_its_own_setting()
    {
        AddAndFail(new DeviceSettings(PollingRateHz: 500));
        AddAndFail(new DeviceSettings(SleepSeconds: 120));
        Assert.Equal([new(PollingRateHz: 500), new(SleepSeconds: 120)], Failed);

        Add(new DeviceSettings(PollingRateHz: 250));
        Assert.Equal([new(SleepSeconds: 120)], Failed);

        Start();
        Assert.True(_edits.Fail());
        Assert.Equal([new(SleepSeconds: 120), new(PollingRateHz: 250)], Failed);
    }

    [Fact]
    public void Failures_for_two_dpi_stages_both_survive()
    {
        AddAndFail(new DeviceSettings(Dpi: 850, DpiStage: 2));
        AddAndFail(new DeviceSettings(Dpi: 3200, DpiStage: 3));
        Assert.Equal([new(Dpi: 850, DpiStage: 2), new(Dpi: 3200, DpiStage: 3)], Failed);

        Add(new DeviceSettings(Dpi: 900, DpiStage: 2));
        Start();
        _edits.Finish();

        Assert.Equal([new(Dpi: 3200, DpiStage: 3)], Failed);
    }

    [Fact]
    public void A_dpi_value_is_only_overtaken_by_one_for_the_same_stage()
    {
        Add(new DeviceSettings(Dpi: 850, DpiStage: 2));
        Start();
        Add(new DeviceSettings(DpiStage: 3));
        Add(new DeviceSettings(Dpi: 3200, DpiStage: 3));

        Assert.True(_edits.Fail());
        Assert.Equal([new(Dpi: 850, DpiStage: 2)], Failed);
    }

    [Fact]
    public void A_retry_writes_each_dpi_value_to_its_stage_and_returns_to_the_active_one()
    {
        AddAndFail(new DeviceSettings(Dpi: 850, DpiStage: 2));
        AddAndFail(new DeviceSettings(Dpi: 3200, DpiStage: 3));
        AddAndFail(new DeviceSettings(MotionSync: false));

        Assert.Equal(
            [
                new(MotionSync: false),
                new(DpiStage: 2),
                new(Dpi: 850, DpiStage: 2),
                new(DpiStage: 3),
                new(Dpi: 3200, DpiStage: 3),
                new(DpiStage: 4),
            ],
            TakeFailed(activeStage: 4));
        Assert.Empty(Failed);
    }

    [Fact]
    public void A_retry_ends_with_the_stage_that_could_not_be_chosen()
    {
        AddAndFail(new DeviceSettings(DpiStage: 3));
        AddAndFail(new DeviceSettings(Dpi: 850, DpiStage: 2));

        Assert.Equal(
            [new(DpiStage: 2), new(Dpi: 850, DpiStage: 2), new(DpiStage: 3)],
            TakeFailed(activeStage: 2));
    }

    [Fact]
    public void A_retry_leaves_out_what_the_mouse_cannot_take_now()
    {
        AddAndFail(new DeviceSettings(Dpi: 850, DpiStage: 2));
        AddAndFail(new DeviceSettings(MotionSync: false));

        Assert.Equal(
            [new(MotionSync: false)],
            _edits.TakeFailed(Mouse, field => field != DeviceSettingField.Dpi, activeStage: 5));
        Assert.Equal([new(Dpi: 850, DpiStage: 2)], Failed);

        Assert.Equal(
            [new(DpiStage: 2), new(Dpi: 850, DpiStage: 2), new(DpiStage: 5)],
            TakeFailed(activeStage: 5));
        Assert.Empty(Failed);
    }

    [Fact]
    public void Edits_never_reach_another_mouse_but_count_as_failed()
    {
        AddAndFail(new DeviceSettings(LodMm10: 20));
        Add(new DeviceSettings(Dpi: 850, DpiStage: 2));
        Add(new DeviceSettings(PollingRateHz: 500));

        _edits.GiveUpOthers(OtherMouse);

        Assert.Null(Start());
        Assert.Equal(Confirmed, _edits.ApplyTo(Confirmed));
        Assert.Equal([new(LodMm10: 20), new(Dpi: 850, DpiStage: 2), new(PollingRateHz: 500)], Failed);
        Assert.Empty(TakeFailed(activeStage: 2, OtherMouse));
        Assert.Equal(3, _edits.Failed.Count(edit => edit.Target == Mouse));

        _edits.GiveUpOthers(Mouse);
        Assert.Equal(new DeviceSettings(LodMm10: 20), TakeFailed(activeStage: 2)[0]);
    }

    [Fact]
    public void A_mouse_without_waiting_edits_changes_its_connection_unnoticed()
    {
        Add(new DeviceSettings(PollingRateHz: 500));
        Start();
        _edits.Finish();

        _edits.GiveUpOthers(OtherMouse);
        Assert.Empty(_edits.Failed);

        Add(new DeviceSettings(PollingRateHz: 250), OtherMouse);
        _edits.GiveUpOthers(OtherMouse);
        Assert.Equal(new SettingEdit(new DeviceSettings(PollingRateHz: 250), OtherMouse), _edits.Start());
    }

    [Fact]
    public void Of_two_choices_lost_to_another_mouse_the_newer_one_is_reported()
    {
        Add(new DeviceSettings(PollingRateHz: 500));
        Start();
        Add(new DeviceSettings(PollingRateHz: 250));
        _edits.GiveUpOthers(OtherMouse);

        Assert.False(_edits.Fail());
        Assert.Equal([new(PollingRateHz: 250)], Failed);
    }

    [Fact]
    public void Choosing_the_setting_again_for_the_new_mouse_replaces_the_lost_edit()
    {
        Add(new DeviceSettings(PollingRateHz: 500));
        Add(new DeviceSettings(LodMm10: 20));
        _edits.GiveUpOthers(OtherMouse);

        Add(new DeviceSettings(PollingRateHz: 250), OtherMouse);

        Assert.Equal([new(LodMm10: 20)], Failed);
    }

    [Fact]
    public void A_confirmed_dpi_value_is_not_doubted_when_the_mouse_reports_another_stage()
    {
        Assert.True(SettingEdits.IsContradictedBy(Confirmed, new DeviceSettings(Dpi: 850, DpiStage: 2)));
        Assert.False(SettingEdits.IsContradictedBy(Confirmed, new DeviceSettings(Dpi: 1600, DpiStage: 2)));
        Assert.False(SettingEdits.IsContradictedBy(Confirmed, new DeviceSettings(Dpi: 850, DpiStage: 3)));
        Assert.True(SettingEdits.IsContradictedBy(Confirmed, new DeviceSettings(DpiStage: 3)));
        Assert.True(SettingEdits.IsContradictedBy(Confirmed, new DeviceSettings(MotionSync: false)));
    }

    [Fact]
    public void A_confirmed_value_is_not_doubted_when_the_mouse_leaves_it_out()
    {
        Assert.False(SettingEdits.IsContradictedBy(Confirmed with { Dpi = null }, new DeviceSettings(Dpi: 850, DpiStage: 2)));
        Assert.False(SettingEdits.IsContradictedBy(Confirmed with { DpiStage = null }, new DeviceSettings(DpiStage: 3)));
        Assert.False(SettingEdits.IsContradictedBy(new DeviceSettings(), new DeviceSettings(MotionSync: false)));
        Assert.True(SettingEdits.IsContradictedBy(new DeviceSettings(MotionSync: true), new DeviceSettings(MotionSync: false)));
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

    [Fact]
    public void The_name_of_a_dpi_change_tells_its_stage()
    {
        Assert.NotEqual(
            SettingText.Name(new DeviceSettings(Dpi: 850, DpiStage: 2)),
            SettingText.Name(new DeviceSettings(Dpi: 850, DpiStage: 3)));
        Assert.Equal(SettingText.Name(DeviceSettingField.Dpi), SettingText.Name(new DeviceSettings(Dpi: 850)));
        Assert.Equal(SettingText.Name(DeviceSettingField.DpiStage), SettingText.Name(new DeviceSettings(DpiStage: 2)));
    }

    private IEnumerable<DeviceSettings> Failed => _edits.Failed.Select(edit => edit.Change);

    private void Add(DeviceSettings change, DeviceTarget? target = null) => _edits.Add(new SettingEdit(change, target ?? Mouse));

    private DeviceSettings? Start() => _edits.Start()?.Change;

    private IReadOnlyList<DeviceSettings> TakeFailed(int activeStage, DeviceTarget? target = null) =>
        _edits.TakeFailed(target ?? Mouse, _ => true, activeStage);

    private void AddAndFail(DeviceSettings change)
    {
        Add(change);
        Start();
        Assert.True(_edits.Fail());
    }
}
