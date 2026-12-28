using System.Collections.Frozen;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Dreame;

namespace Dreame2Mqtt.Tests;

public class SnapshotTests
{
    internal static DreameSnapshot Snapshot(params (DreameProperty Property, JsonNode? Value)[] values)
    {
        var map = values.ToDictionary(v => v.Property.Id, v => v.Value);
        return new DreameSnapshot(map.ToFrozenDictionary(), map.Keys.ToFrozenSet());
    }

    [Theory]
    [InlineData(1, 2, "cleaning")]    // sweeping
    [InlineData(7, 2, "cleaning")]    // mopping
    [InlineData(12, 2, "cleaning")]   // sweeping and mopping
    [InlineData(3, 2, "paused")]
    [InlineData(21, 2, "paused")]     // washing paused, off the dock
    [InlineData(4, 2, "error")]
    [InlineData(5, 5, "returning")]
    [InlineData(10, 2, "returning")]  // returning to wash
    [InlineData(6, 1, "docked")]      // charging
    [InlineData(13, 3, "docked")]     // charging completed
    [InlineData(9, 2, "docked")]      // washing the mop in the dock
    [InlineData(8, 2, "docked")]      // drying
    [InlineData(22, 2, "docked")]     // emptying the bin
    [InlineData(2, 2, "idle")]        // idle, off the dock
    [InlineData(2, 1, "docked")]      // idle on the dock, charging
    [InlineData(2, 3, "docked")]      // idle on the dock, full
    [InlineData(250, 2, "idle")]      // a state this bridge has never heard of
    public void State_maps_to_a_home_assistant_vacuum_state(int state, int charging, string expected)
    {
        var snapshot = Snapshot((DreameCatalog.State, state), (DreameCatalog.ChargingStatus, charging));

        Assert.Equal(expected, snapshot.VacuumState);
    }

    [Theory]
    [InlineData(2, "cleaning")]
    [InlineData(1, "paused")]
    [InlineData(3, "returning")]
    [InlineData(6, "docked")]
    [InlineData(12, "error")]
    [InlineData(18, "cleaning")]
    [InlineData(0, "idle")]
    public void Without_a_state_the_status_decides(int status, string expected)
    {
        Assert.Equal(expected, Snapshot((DreameCatalog.Status, status)).VacuumState);
    }

    [Theory]
    // The Gen 2 this morning: 2.1 paused, 4.1 sleeping, 3.2 charging,
    // task 1 still open — docked, not paused.
    [InlineData(3, 14, 1, "docked")]
    [InlineData(3, 14, 3, "docked")]   // charge completed
    [InlineData(3, 6, 2, "paused")]    // 4.1 charging alone, not docked by 3.2
    [InlineData(3, 1, 2, "paused")]    // paused off the dock
    [InlineData(3, 14, 2, "paused")]   // sleeping flag without the dock
    [InlineData(21, 14, 1, "docked")]  // washing paused, on the dock
    public void Paused_on_the_dock_is_docked_not_paused(int state, int status, int charging, string expected)
    {
        var snapshot = Snapshot(
            (DreameCatalog.State, state), (DreameCatalog.Status, status),
            (DreameCatalog.ChargingStatus, charging), (DreameCatalog.BatteryLevel, 100));

        Assert.Equal(expected, snapshot.VacuumState);
        Assert.Equal(expected == "docked", snapshot.Docked);
    }

    [Fact]
    public void An_L10s_Ultra_paused_with_a_warning_is_read_correctly()
    {
        // Values of the kind this model reports while paused with the "remove the mop pads" warning.
        var snapshot = Snapshot(
            (DreameCatalog.State, 3), (DreameCatalog.Error, 68), (DreameCatalog.ChargingStatus, 2),
            (DreameCatalog.BatteryLevel, 100), (DreameCatalog.SuctionLevel, 3), (DreameCatalog.CleaningMode, 201728),
            (DreameCatalog.WaterVolume, 2), (DreameCatalog.SelfWashBaseStatus, 0), (DreameCatalog.DustCollection, 0));

        Assert.Equal("paused", snapshot.VacuumState);
        // A robot whose dock washes the pads reports 68 whenever they are on. It is not a problem.
        Assert.Equal(68, snapshot.RawErrorCode);
        Assert.Equal(0, snapshot.ErrorCode);
        Assert.Equal("no_error", snapshot.ErrorName);
        Assert.False(snapshot.ErrorIsWarning);
        Assert.False(snapshot.Docked);
        Assert.Equal("turbo", snapshot.SuctionLevel);
        Assert.True(snapshot.SelfWashBase);
        Assert.True(snapshot.AutoEmptyBase);
        Assert.True(snapshot.MopPadLifting);
        Assert.Equal(new CleaningModeGroup(0, 20, 3), snapshot.Group);
        Assert.Equal("sweeping_and_mopping", snapshot.CleaningMode);
        Assert.Equal("high", snapshot.WaterLevelName);
    }

    [Theory]
    [InlineData(201728, true, 0, 20, 3)]
    [InlineData(0x020F02, true, 2, 15, 2)]
    [InlineData(0x010A03, true, 3, 10, 1)]
    [InlineData(0x030A03, false, 1, 10, 3)]
    public void The_grouped_cleaning_mode_splits_and_combines(int raw, bool lifting, int mode, int area, int humidity)
    {
        var group = CleaningModeGroup.Split(raw, lifting);

        Assert.Equal(new CleaningModeGroup(mode, area, humidity), group);
        if (lifting)
        {
            Assert.Equal(raw, group.Combine());
        }
    }

    [Theory]
    [InlineData(0, "sweeping_and_mopping")]
    [InlineData(1, "mopping")]
    [InlineData(2, "sweeping")]
    [InlineData(3, "mopping_after_sweeping")]
    public void Cleaning_mode_names_on_a_robot_that_lifts_its_mop(int mode, string expected)
    {
        var snapshot = Snapshot(
            (DreameCatalog.CleaningMode, new CleaningModeGroup(mode, 20, 2).Combine()),
            (DreameCatalog.SelfWashBaseStatus, 0), (DreameCatalog.DustCollection, 0));

        Assert.Equal(expected, snapshot.CleaningMode);
        Assert.Equal(4, snapshot.SettableCleaningModes.Count);
    }

    [Fact]
    public void Do_not_disturb_from_the_task_list()
    {
        var snapshot = Snapshot((DreameCatalog.DndTask,
            JsonValue.Create("[{\"id\":1,\"wk\":127,\"ss\":0,\"en\":true,\"st\":\"22:30\",\"et\":\"07:15\"},{\"id\":2,\"wk\":62,\"en\":false,\"st\":\"23:00\",\"et\":\"06:00\"}]")));

        Assert.Equal((true, "22:30", "07:15"), snapshot.Dnd);
    }

    [Fact]
    public void Do_not_disturb_without_a_task_list_uses_the_classic_properties()
    {
        var snapshot = Snapshot((DreameCatalog.Dnd, true), (DreameCatalog.DndStart, "21:00"), (DreameCatalog.DndEnd, "09:30"));

        Assert.Equal((true, "21:00", "09:30"), snapshot.Dnd);
    }

    [Fact]
    public void No_do_not_disturb_reported_is_null()
    {
        Assert.Null(Snapshot((DreameCatalog.BatteryLevel, 100)).Dnd);
    }

    [Fact]
    public void An_empty_task_list_shows_as_off_at_the_default_times()
    {
        var snapshot = Snapshot((DreameCatalog.DndTask, JsonValue.Create("[]")), (DreameCatalog.Dnd, false));

        Assert.Equal((false, "22:00", "08:00"), snapshot.Dnd);
    }

    [Fact]
    public void Unparsable_task_list_text_is_not_an_error()
    {
        Assert.Null(Snapshot((DreameCatalog.DndTask, JsonValue.Create("not json"))).Dnd);
        Assert.Null(Snapshot((DreameCatalog.AutoSwitchSettings, JsonValue.Create("not json"))).CleanGenius);
    }

    [Theory]
    [InlineData("[{\"k\":\"SmartHost\",\"v\":1},{\"k\":\"AI\",\"v\":1}]", "routine_cleaning")]
    [InlineData("{\"k\":\"SmartHost\",\"v\":2}", "deep_cleaning")]
    [InlineData("[{\"k\":\"AI\",\"v\":1}]", null)]
    public void CleanGenius_comes_from_the_switch_settings(string raw, string? expected)
    {
        Assert.Equal(expected, Snapshot((DreameCatalog.AutoSwitchSettings, JsonValue.Create(raw))).CleanGenius);
    }

    [Fact]
    public void The_dock_supplies_have_names_not_numbers()
    {
        var snapshot = Snapshot(
            (DreameCatalog.CleanWaterTankStatus, 2), (DreameCatalog.DirtyWaterTankStatus, 1),
            (DreameCatalog.DustBagStatus, 2), (DreameCatalog.DetergentStatus, 1));

        Assert.Equal("empty", DreameSnapshot.Name(DreameSnapshot.CleanWaterTankStatus, snapshot.Int(DreameCatalog.CleanWaterTankStatus)!.Value));
        Assert.Equal("full", DreameSnapshot.Name(DreameSnapshot.DirtyWaterTankStatus, snapshot.Int(DreameCatalog.DirtyWaterTankStatus)!.Value));
        Assert.Equal("full", DreameSnapshot.Name(DreameSnapshot.DustBagStatus, snapshot.Int(DreameCatalog.DustBagStatus)!.Value));
        Assert.Equal("missing", DreameSnapshot.Name(DreameSnapshot.DetergentStatus, snapshot.Int(DreameCatalog.DetergentStatus)!.Value));
    }

    [Fact]
    public void A_washing_dock_without_bin_emptying_has_two_modes()
    {
        var snapshot = Snapshot(
            (DreameCatalog.CleaningMode, new CleaningModeGroup(1, 20, 2).Combine()), (DreameCatalog.SelfWashBaseStatus, 0));

        Assert.False(snapshot.MopPadLifting);
        Assert.Equal("mopping", snapshot.CleaningMode);
        Assert.Equal(["mopping", "sweeping_and_mopping"], snapshot.SettableCleaningModes);
    }

    [Fact]
    public void A_plain_robot_reports_the_mode_as_it_is()
    {
        var snapshot = Snapshot((DreameCatalog.CleaningMode, 2), (DreameCatalog.WaterVolume, 1));

        Assert.Null(snapshot.Group);
        Assert.Equal("sweeping_and_mopping", snapshot.CleaningMode);
        Assert.Equal("low", snapshot.WaterLevelName);
    }

    [Fact]
    public void A_robot_without_the_property_has_no_modes_to_set()
    {
        Assert.Empty(Snapshot((DreameCatalog.State, 2)).SettableCleaningModes);
        Assert.Null(Snapshot((DreameCatalog.State, 2)).CleaningMode);
    }

    [Fact]
    public void Numbers_are_read_from_numbers_strings_and_booleans()
    {
        var snapshot = Snapshot(
            (DreameCatalog.BatteryLevel, 87), (DreameCatalog.Faults, "68"), (DreameCatalog.Dnd, true), (DreameCatalog.DndStart, "22:00"));

        Assert.Equal(87, snapshot.Int(DreameCatalog.BatteryLevel));
        Assert.Equal(68, snapshot.Int(DreameCatalog.Faults));
        Assert.Equal(1, snapshot.Int(DreameCatalog.Dnd));
        Assert.Null(snapshot.Int(DreameCatalog.DndStart));
        Assert.Equal("22:00", snapshot.Text(DreameCatalog.DndStart));
        Assert.Null(snapshot.Int(DreameCatalog.Volume));
    }

    [Theory]
    [InlineData("4.3.9_3407", 3407)]
    [InlineData("4.3.6_1037", 1037)]
    [InlineData("1156", 1156)]
    [InlineData("weird", null)]
    [InlineData(null, null)]
    public void Firmware_build_is_the_number_after_the_underscore(string? firmware, int? expected)
    {
        Assert.Equal(expected, DreameSnapshot.FirmwareBuild(firmware));
    }

    [Fact]
    public void Remove_the_mop_pads_is_a_warning_on_a_robot_without_a_washing_dock()
    {
        var snapshot = Snapshot((DreameCatalog.Error, 68), (DreameCatalog.WaterVolume, 2));

        Assert.Equal(68, snapshot.ErrorCode);
        Assert.Equal("remove_mop", snapshot.ErrorName);
        Assert.True(snapshot.ErrorIsWarning);
    }

    [Theory]
    [InlineData(20, 1, 0)]     // battery low while charging: of course it is
    [InlineData(20, 2, 20)]    // battery low off the dock: a warning
    [InlineData(84, 2, 0)]     // "unknown error"
    [InlineData(122, 2, 0)]    // "unknown warning"
    [InlineData(47, 2, 47)]
    public void Codes_that_are_not_a_problem_read_as_no_error(int reported, int charging, int expected)
    {
        var snapshot = Snapshot((DreameCatalog.Error, reported), (DreameCatalog.ChargingStatus, charging));

        Assert.Equal(reported, snapshot.RawErrorCode);
        Assert.Equal(expected, snapshot.ErrorCode);
    }

    [Theory]
    [InlineData("68,114", 68, 114)]   // a real warning next to one that is ignored
    [InlineData("68", 68, 0)]
    [InlineData("", 114, 114)]        // no list: the error property decides
    [InlineData("0", 0, 0)]
    [InlineData("68,99999", 68, 0)]   // a number this bridge has never heard of
    public void The_fault_list_is_read_before_the_error_property(string faults, int error, int expected)
    {
        var snapshot = Snapshot(
            (DreameCatalog.Faults, faults), (DreameCatalog.Error, error), (DreameCatalog.SelfWashBaseStatus, 0));

        Assert.Equal(expected, snapshot.ErrorCode);
        Assert.Equal(error, snapshot.RawErrorCode);
    }

    [Fact]
    public void An_unknown_error_code_still_has_a_name()
    {
        var snapshot = Snapshot((DreameCatalog.Error, 9999));

        Assert.Equal("error_9999", snapshot.ErrorName);
        Assert.False(snapshot.ErrorIsWarning);
    }

    [Fact]
    public void The_catalogue_has_no_duplicate_ids_or_keys()
    {
        Assert.Equal(DreameCatalog.Properties.Count, DreameCatalog.Properties.Select(p => p.Id).Distinct().Count());
        Assert.Equal(DreameCatalog.Properties.Count, DreameCatalog.Properties.Select(p => p.Key).Distinct().Count());
        Assert.Same(DreameCatalog.State, DreameCatalog.Find(2, 1));
        Assert.Same(DreameCatalog.CleaningMode, DreameCatalog.Find("cleaning_mode"));
    }
}
