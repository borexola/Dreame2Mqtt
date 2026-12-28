using System.Globalization;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Dreame;

namespace Dreame2Mqtt.Hass;

/// <summary>
/// One Home Assistant entity of a robot, other than the vacuum itself.
/// </summary>
/// <param name="Key">Unique within the robot. Also the entity's key in the state message.</param>
/// <param name="Platform">sensor, binary_sensor, switch, select, number, button or text.</param>
/// <param name="Exists">Whether this robot has the entity at all.</param>
/// <param name="Value">The state, from a snapshot. Null for buttons.</param>
/// <param name="Command">Applies a payload from Home Assistant. Null for read-only entities.</param>
/// <param name="Configure">Adds the platform's discovery options.</param>
public sealed record EntityDef(
    string Key,
    string Platform,
    string Name,
    Func<DreameSnapshot, bool> Exists,
    Func<DreameSnapshot, JsonNode?>? Value = null,
    Func<DreameRobot, string, CancellationToken, Task>? Command = null,
    Action<JsonObject>? Configure = null);

/// <summary>
/// The catalogue of entities. An entity is announced for a robot only when the
/// robot has the property behind it, so one list serves every model.
/// </summary>
public static class Entities
{
    private const string Diagnostic = "diagnostic";
    private const string Config = "config";

    public static readonly IReadOnlyList<EntityDef> All = Build();

    private static List<EntityDef> Build()
    {
        var list = new List<EntityDef>
        {
            // ---- State ------------------------------------------------------
            Number("battery", "Battery", DreameCatalog.BatteryLevel, unit: "%", deviceClass: "battery", stateClass: "measurement"),
            // The raw 2.1 state, with the dock context the vacuum state
            // uses: a paused robot on the dock reads "paused, on the dock".
            new("status", "sensor", "Status", s => s.Supports(DreameCatalog.State),
                s => s.Int(DreameCatalog.State) is { } code
                    ? DreameSnapshot.Name(DreameCodes.State, code) + (s.VacuumState == "docked" && code != 6 && code != 13 ? ", on the dock" : "")
                    : null,
                Configure: o => o["icon"] = "mdi:robot-vacuum"),
            Named("task_status", "Task status", DreameCatalog.TaskStatus, DreameCodes.TaskStatus, "mdi:clipboard-list-outline"),
            Named("charging_status", "Charging status", DreameCatalog.ChargingStatus, DreameCodes.ChargingStatus, "mdi:battery-charging", Diagnostic),
            new("error", "sensor", "Error", s => s.Supports(DreameCatalog.Error),
                s => s.ErrorName,
                Configure: o =>
                {
                    o["icon"] = "mdi:alert-circle-outline";
                }),
            new("error_code", "sensor", "Error code", s => s.Supports(DreameCatalog.Error),
                s => s.RawErrorCode,
                Configure: o =>
                {
                    o["entity_category"] = Diagnostic;
                    o["icon"] = "mdi:numeric";
                }),
            new("problem", "binary_sensor", "Problem", s => s.Supports(DreameCatalog.Error),
                s => s.VacuumState == "error" || (s.ErrorCode != 0 && !s.ErrorIsWarning) ? "ON" : "OFF",
                Configure: o => o["device_class"] = "problem"),
            new("needs_attention", "binary_sensor", "Needs attention", s => s.Supports(DreameCatalog.Error),
                s => s.ErrorCode != 0 ? "ON" : "OFF",
                Configure: o => o["icon"] = "mdi:bell-alert-outline"),
            new("charging", "binary_sensor", "Charging", s => s.Supports(DreameCatalog.ChargingStatus),
                s => s.Charging ? "ON" : "OFF",
                Configure: o => o["device_class"] = "battery_charging"),
            Number("cleaning_time", "Cleaning time", DreameCatalog.CleaningTime, unit: "min", deviceClass: "duration", icon: "mdi:timer-outline"),
            Number("cleaned_area", "Cleaned area", DreameCatalog.CleanedArea, unit: "m²", icon: "mdi:texture-box"),
            Number("cleaning_progress", "Cleaning progress", DreameCatalog.CleaningProgress, unit: "%", icon: "mdi:progress-check"),
            Number("drying_progress", "Drying progress", DreameCatalog.DryingProgress, unit: "%", icon: "mdi:progress-clock"),
            Named("relocation_status", "Relocation status", DreameCatalog.RelocationStatus, DreameCodes.RelocationStatus, "mdi:crosshairs-gps", Diagnostic),

            // ---- Dock -------------------------------------------------------
            Named("dock_status", "Mop wash status", DreameCatalog.SelfWashBaseStatus, DreameCodes.SelfWashBaseStatus, "mdi:washing-machine"),
            Named("auto_empty_status", "Dust collection status", DreameCatalog.AutoEmptyStatus, DreameCodes.AutoEmptyStatus, "mdi:delete-variant"),
            Named("dust_collection", "Dust collection", DreameCatalog.DustCollection, DreameCodes.DustCollection, "mdi:delete-empty-outline", Diagnostic),
            Named("water_tank", "Water tank", DreameCatalog.WaterTank, DreameCodes.WaterTank, "mdi:water-outline"),
            Named("low_water_warning", "Low water warning", DreameCatalog.LowWaterWarning, DreameCodes.LowWaterWarning, "mdi:water-alert-outline"),
            Named("drainage_status", "Drainage status", DreameCatalog.DrainageStatus, DreameCodes.DrainageStatus, "mdi:pipe", Diagnostic),
            Named("clean_water_tank_status", "Clean water tank status", DreameCatalog.CleanWaterTankStatus, DreameSnapshot.CleanWaterTankStatus, "mdi:water", Diagnostic),
            Named("dirty_water_tank_status", "Dirty water tank status", DreameCatalog.DirtyWaterTankStatus, DreameSnapshot.DirtyWaterTankStatus, "mdi:water-off", Diagnostic),
            Named("dust_bag_status", "Dust bag status", DreameCatalog.DustBagStatus, DreameSnapshot.DustBagStatus, "mdi:sack", Diagnostic),
            Named("detergent_status", "Detergent status", DreameCatalog.DetergentStatus, DreameSnapshot.DetergentStatus, "mdi:bottle-tonic-outline", Diagnostic),

            // ---- Totals -----------------------------------------------------
            new("first_cleaning_date", "sensor", "First cleaning", s => s.Supports(DreameCatalog.FirstCleaningDate),
                s => s.Int(DreameCatalog.FirstCleaningDate) is { } seconds and > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                    : null,
                Configure: o =>
                {
                    o["device_class"] = "timestamp";
                    o["entity_category"] = Diagnostic;
                }),
            Number("total_cleaning_time", "Total cleaning time", DreameCatalog.TotalCleaningTime, unit: "min", deviceClass: "duration", stateClass: "total_increasing", category: Diagnostic),
            Number("cleaning_count", "Total cleanings", DreameCatalog.CleaningCount, stateClass: "total_increasing", icon: "mdi:counter", category: Diagnostic),
            Number("total_cleaned_area", "Total cleaned area", DreameCatalog.TotalCleanedArea, unit: "m²", stateClass: "total_increasing", icon: "mdi:texture-box", category: Diagnostic),
            new("serial_number", "sensor", "Serial number", s => s.Supports(DreameCatalog.SerialNumber),
                s => s.Text(DreameCatalog.SerialNumber),
                Configure: o =>
                {
                    o["entity_category"] = Diagnostic;
                    o["icon"] = "mdi:barcode";
                    o["enabled_by_default"] = false;
                }),

            // ---- Cleaning settings ------------------------------------------
            new("suction_level", "select", "Suction level", s => s.Supports(DreameCatalog.SuctionLevel),
                s => s.SuctionLevel,
                (robot, payload, ct) => robot.SetSuctionLevelAsync(payload, ct),
                o =>
                {
                    o["options"] = Array(DreameSnapshot.SuctionLevels);
                    o["icon"] = "mdi:fan";
                }),
            new("cleaning_mode", "select", "Cleaning mode", s => s.SettableCleaningModes.Count > 0,
                s => s.CleaningMode,
                (robot, payload, ct) => robot.SetCleaningModeAsync(payload, ct),
                o =>
                {
                    // Filled in per robot by the discovery builder.
                    o["icon"] = "mdi:broom";
                }),
            new("water_level", "select", "Water level", s => s.Supports(DreameCatalog.WaterVolume) || s.GroupedCleaningMode,
                s => s.WaterLevelName,
                (robot, payload, ct) => robot.SetWaterLevelAsync(payload, ct),
                o =>
                {
                    o["options"] = Array(DreameSnapshot.WaterLevels);
                    o["icon"] = "mdi:water-percent";
                }),
            new("self_clean_area", "number", "Mop wash interval", s => s.GroupedCleaningMode,
                s => s.Group?.SelfCleanArea,
                (robot, payload, ct) => robot.SetSelfCleanAreaAsync(ParseInt(payload), ct),
                o =>
                {
                    o["min"] = 5;
                    o["max"] = 50;
                    o["step"] = 1;
                    o["unit_of_measurement"] = "m²";
                    o["entity_category"] = Config;
                    o["icon"] = "mdi:texture-box";
                }),
            Choice("carpet_sensitivity", "Carpet sensitivity", DreameCatalog.CarpetSensitivity,
                [(1, "low"), (2, "medium"), (3, "high")], "mdi:rug"),
            Choice("carpet_cleaning", "Carpet cleaning", DreameCatalog.CarpetCleaning,
                [(1, "avoidance"), (2, "adaptation"), (3, "remove_mop"), (4, "adaptation_without_route"), (5, "vacuum_and_mop"), (6, "ignore"), (7, "cross")],
                "mdi:rug"),
            Setting("drying_time", "Drying time", DreameCatalog.DryingTime, 1, 12, "h", "mdi:hair-dryer-outline"),
            Setting("auto_empty_frequency", "Dust collection frequency", DreameCatalog.AutoEmptyFrequency, 1, 10, null, "mdi:delete-clock-outline"),
            Setting("volume", "Volume", DreameCatalog.Volume, 0, 100, "%", "mdi:volume-high"),

            Toggle("resume_cleaning", "Resume cleaning after charging", DreameCatalog.ResumeCleaning, "mdi:play-pause"),
            Toggle("carpet_boost", "Carpet boost", DreameCatalog.CarpetBoost, "mdi:rug"),
            Toggle("carpet_recognition", "Carpet recognition", DreameCatalog.CarpetRecognition, "mdi:rug"),
            Toggle("obstacle_avoidance", "Obstacle avoidance", DreameCatalog.ObstacleAvoidance, "mdi:shield-outline"),
            Toggle("customized_cleaning", "Customized room cleaning", DreameCatalog.CustomizedCleaning, "mdi:home-edit-outline"),
            Toggle("child_lock", "Child lock", DreameCatalog.ChildLock, "mdi:lock-outline"),
            Toggle("tight_mopping", "Tight mopping", DreameCatalog.TightMopping, "mdi:heat-wave"),
            Toggle("self_clean", "Mop washing", DreameCatalog.SelfClean, "mdi:washing-machine"),
            Toggle("auto_add_detergent", "Add detergent automatically", DreameCatalog.AutoAddDetergent, "mdi:bottle-tonic-plus-outline"),
            Toggle("auto_mount_mop", "Mount mop pads automatically", DreameCatalog.AutoMountMop, "mdi:autorenew"),
            Toggle("auto_water_refilling", "Refill water automatically", DreameCatalog.AutoWaterRefilling, "mdi:water-sync"),
            Toggle("auto_dust_collecting", "Dust collection", DreameCatalog.AutoDustCollecting, "mdi:delete-variant"),
            Toggle("multi_floor_map", "Multi-floor map", DreameCatalog.MultiFloorMap, "mdi:layers-outline"),
            Toggle("clean_carpets_first", "Clean carpets first", DreameCatalog.CleanCarpetsFirst, "mdi:rug"),
            // Do not disturb: the first task of 5.4 when the robot keeps one, else 5.1–5.3.
            // Shown from the property list, so the entities exist while the robot is off.
            new("dnd", "switch", "Do not disturb", s => s.Supports(DreameCatalog.Dnd) || s.Supports(DreameCatalog.DndTask),
                s => s.Dnd is { Enabled: true } ? "ON" : "OFF",
                (robot, payload, ct) => robot.SetDndAsync(payload.Trim().ToUpperInvariant() switch
                {
                    "ON" => true,
                    "OFF" => false,
                    _ => throw new DreameCommandException($"dnd: expected ON or OFF, got '{payload}'"),
                }, null, null, ct),
                o =>
                {
                    o["icon"] = "mdi:minus-circle-outline";
                    o["entity_category"] = Config;
                }),
            new("dnd_start", "text", "Do not disturb start", s => s.Supports(DreameCatalog.Dnd) || s.Supports(DreameCatalog.DndTask),
                s => s.Dnd?.Start,
                (robot, payload, ct) =>
                {
                    var text = payload.Trim();
                    if (!TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        throw new DreameCommandException($"dnd_start: expected a time such as 22:00, got '{payload}'");
                    }

                    return robot.SetDndAsync(null, text, null, ct);
                },
                o =>
                {
                    o["pattern"] = "^([01][0-9]|2[0-3]):[0-5][0-9]$";
                    o["icon"] = "mdi:clock-outline";
                    o["entity_category"] = Config;
                }),
            new("dnd_end", "text", "Do not disturb end", s => s.Supports(DreameCatalog.Dnd) || s.Supports(DreameCatalog.DndTask),
                s => s.Dnd?.End,
                (robot, payload, ct) =>
                {
                    var text = payload.Trim();
                    if (!TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        throw new DreameCommandException($"dnd_end: expected a time such as 22:00, got '{payload}'");
                    }

                    return robot.SetDndAsync(null, null, text, ct);
                },
                o =>
                {
                    o["pattern"] = "^([01][0-9]|2[0-3]):[0-5][0-9]$";
                    o["icon"] = "mdi:clock-outline";
                    o["entity_category"] = Config;
                }),
            // The map picture. Published separately on the map topic (see
            // MapPublisher); the entity exists for cloud robots only, since
            // only they upload maps. Value and Command stay null: a camera
            // has no state or command topic of its own. The Exists test is
            // replaced per robot in BuildDiscovery, where the connection is
            // known.
            // No image_encoding: Home Assistant only accepts "b64" there,
            // and raw bytes are expected when the key is missing.
            new("map", "camera", "Map", _ => false, Configure: o =>
            {
                o["icon"] = "mdi:map";
            }),

            // The map as data, for a card that draws it in SVG: the rooms as
            // shapes, the dock and robot in cell units, and the run's track.
            // Published on its own topics by the map publisher (state
            // "<map_id>:<counter>", attributes the whole frame); the Exists
            // test is replaced per robot in BuildDiscovery, like "map".
            new("map_data", "sensor", "Map data", _ => false, Configure: o =>
            {
                o["icon"] = "mdi:map-marker-path";
            }),

            // When the last completed run ended, with the finished run's
            // path, times and area as attributes. Published on its own
            // topics by the map publisher, retained and kept across restarts.
            new("last_clean", "sensor", "Last clean", _ => false, Configure: o =>
            {
                o["device_class"] = "timestamp";
                o["icon"] = "mdi:history";
            }),

            new("cleangenius", "select", "CleanGenius",
                s => s.Supports(DreameCatalog.AutoSwitchSettings)
                    && (s.Raw(DreameCatalog.AutoSwitchSettings) is null || s.SwitchSetting("SmartHost") is not null),
                s => s.CleanGenius,
                (robot, payload, ct) => robot.SetCleanGeniusAsync(payload, ct),
                o =>
                {
                    o["options"] = Array(DreameSnapshot.CleanGeniusLevels);
                    o["icon"] = "mdi:auto-fix";
                    o["entity_category"] = Config;
                }),

            // ---- Actions ----------------------------------------------------
            Button("locate", "Locate", s => s.Supports(DreameCatalog.Volume) || s.Supports(DreameCatalog.State),
                (robot, ct) => robot.LocateAsync(ct), "mdi:map-marker-radius-outline"),
            Button("clear_warning", "Clear warning", s => s.Supports(DreameCatalog.Error),
                (robot, ct) => robot.ClearWarningAsync(ct), "mdi:bell-off-outline"),
            Button("start_auto_empty", "Empty dust bin", s => s.AutoEmptyBase,
                (robot, ct) => robot.StartAutoEmptyAsync(ct), "mdi:delete-restore"),
            Button("start_washing", "Wash mop pads", s => s.SelfWashBase,
                (robot, ct) => robot.DockAsync(DreameDock.StartWashing, ct), "mdi:washing-machine"),
            Button("pause_washing", "Pause mop washing", s => s.SelfWashBase,
                (robot, ct) => robot.DockAsync(DreameDock.PauseWashing, ct), "mdi:pause"),
            Button("start_drying", "Dry mop pads", s => s.SelfWashBase,
                (robot, ct) => robot.DockAsync(DreameDock.StartDrying, ct), "mdi:hair-dryer-outline"),
            Button("stop_drying", "Stop mop drying", s => s.SelfWashBase,
                (robot, ct) => robot.DockAsync(DreameDock.StopDrying, ct), "mdi:stop"),
            Button("start_draining", "Drain dock", s => s.SelfWashBase && s.Supports(DreameCatalog.DrainageStatus),
                (robot, ct) => robot.DockAsync(DreameDock.StartDraining, ct), "mdi:pipe"),
        };

        Consumable(list, "main_brush", "Main brush", DreameCatalog.MainBrushLeft, DreameCatalog.MainBrushTimeLeft, DreameCatalog.ActionResetMainBrush);
        Consumable(list, "side_brush", "Side brush", DreameCatalog.SideBrushLeft, DreameCatalog.SideBrushTimeLeft, DreameCatalog.ActionResetSideBrush);
        Consumable(list, "filter", "Filter", DreameCatalog.FilterLeft, DreameCatalog.FilterTimeLeft, DreameCatalog.ActionResetFilter);
        Consumable(list, "sensor", "Sensors", DreameCatalog.SensorDirtyLeft, DreameCatalog.SensorDirtyTimeLeft, DreameCatalog.ActionResetSensor);
        Consumable(list, "tank_filter", "Water tank filter", DreameCatalog.TankFilterLeft, DreameCatalog.TankFilterTimeLeft, DreameCatalog.ActionResetTankFilter);
        Consumable(list, "mop_pad", "Mop pads", DreameCatalog.MopPadLeft, DreameCatalog.MopPadTimeLeft, DreameCatalog.ActionResetMopPad);
        Consumable(list, "silver_ion", "Silver ion", DreameCatalog.SilverIonLeft, DreameCatalog.SilverIonTimeLeft, DreameCatalog.ActionResetSilverIon, "d");
        Consumable(list, "detergent", "Detergent", DreameCatalog.DetergentLeft, DreameCatalog.DetergentTimeLeft, DreameCatalog.ActionResetDetergent, "d");
        Consumable(list, "squeegee", "Squeegee", DreameCatalog.SqueegeeLeft, DreameCatalog.SqueegeeTimeLeft, DreameCatalog.ActionResetSqueegee);
        Consumable(list, "dirty_water_channel", "Dirty water channel", DreameCatalog.DirtyWaterChannelDirtyLeft, DreameCatalog.DirtyWaterChannelDirtyTimeLeft, DreameCatalog.ActionResetDirtyWaterChannel);
        Consumable(list, "onboard_dirty_water_tank", "Onboard dirty water tank", DreameCatalog.OnboardDirtyWaterTankLeft, DreameCatalog.OnboardDirtyWaterTankTimeLeft, DreameCatalog.ActionResetOnboardDirtyWaterTank);
        Consumable(list, "deodorizer", "Deodorizer", DreameCatalog.DeodorizerLeft, DreameCatalog.DeodorizerTimeLeft, DreameCatalog.ActionResetDeodorizer, "d");
        Consumable(list, "wheel", "Wheels", DreameCatalog.WheelDirtyLeft, DreameCatalog.WheelDirtyTimeLeft, DreameCatalog.ActionResetWheel);
        Consumable(list, "scale_inhibitor", "Scale inhibitor", DreameCatalog.ScaleInhibitorLeft, DreameCatalog.ScaleInhibitorTimeLeft, DreameCatalog.ActionResetScaleInhibitor, "d");

        return list;
    }

    // ---- Builders ------------------------------------------------------------

    /// <summary>A read-only number.</summary>
    private static EntityDef Number(
        string key, string name, DreameProperty property, string? unit = null, string? deviceClass = null,
        string? stateClass = null, string? icon = null, string? category = null) =>
        new(key, "sensor", name, s => s.Supports(property), s => s.Int(property),
            Configure: o =>
            {
                Put(o, "unit_of_measurement", unit);
                Put(o, "device_class", deviceClass);
                Put(o, "state_class", stateClass);
                Put(o, "icon", icon);
                Put(o, "entity_category", category);
            });

    /// <summary>A code shown by its name.</summary>
    private static EntityDef Named(
        string key, string name, DreameProperty property, IReadOnlyDictionary<int, string> table, string icon,
        string? category = null) =>
        new(key, "sensor", name, s => s.Supports(property),
            s => s.Int(property) is { } code ? DreameSnapshot.Name(table, code) : null,
            Configure: o =>
            {
                o["icon"] = icon;
                Put(o, "entity_category", category);
            });

    /// <summary>An on/off setting stored as 1/0, or as true/false when <paramref name="boolean"/>.</summary>
    private static EntityDef Toggle(string key, string name, DreameProperty property, string icon, bool boolean = false) =>
        new(key, "switch", name, s => s.Supports(property),
            s => s.Int(property) is > 0 ? "ON" : "OFF",
            (robot, payload, ct) =>
            {
                var on = payload.Trim().ToUpperInvariant() switch
                {
                    "ON" => true,
                    "OFF" => false,
                    _ => throw new DreameCommandException($"{key}: expected ON or OFF, got '{payload}'"),
                };
                return robot.SetAsync(property, boolean ? JsonValue.Create(on) : JsonValue.Create(on ? 1 : 0), ct);
            },
            o =>
            {
                o["icon"] = icon;
                o["entity_category"] = Config;
            });

    /// <summary>A setting with a fixed list of values.</summary>
    private static EntityDef Choice(
        string key, string name, DreameProperty property, (int Value, string Name)[] options, string icon) =>
        new(key, "select", name, s => s.Supports(property),
            s => s.Int(property) is { } value ? options.FirstOrDefault(o => o.Value == value).Name : null,
            (robot, payload, ct) =>
            {
                var match = options.FirstOrDefault(o => string.Equals(o.Name, payload.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match.Name is null)
                {
                    throw new DreameCommandException($"{key}: '{payload}' is not one of: {string.Join(", ", options.Select(o => o.Name))}");
                }

                return robot.SetAsync(property, JsonValue.Create(match.Value), ct);
            },
            o =>
            {
                o["options"] = Array(options.Select(option => option.Name));
                o["icon"] = icon;
                o["entity_category"] = Config;
            });

    /// <summary>A numeric setting.</summary>
    private static EntityDef Setting(
        string key, string name, DreameProperty property, int min, int max, string? unit, string icon) =>
        new(key, "number", name, s => s.Supports(property), s => s.Int(property),
            (robot, payload, ct) =>
            {
                var value = ParseInt(payload);
                if (value < min || value > max)
                {
                    throw new DreameCommandException($"{key}: {value} is not between {min} and {max}");
                }

                return robot.SetAsync(property, JsonValue.Create(value), ct);
            },
            o =>
            {
                o["min"] = min;
                o["max"] = max;
                o["step"] = 1;
                Put(o, "unit_of_measurement", unit);
                o["icon"] = icon;
                o["entity_category"] = Config;
            });

    private static EntityDef Button(
        string key, string name, Func<DreameSnapshot, bool> exists,
        Func<DreameRobot, CancellationToken, Task> press, string icon, string? category = null) =>
        new(key, "button", name, exists, null,
            (robot, _, ct) => press(robot, ct),
            o =>
            {
                o["icon"] = icon;
                Put(o, "entity_category", category);
            });

    /// <summary>
    /// What is left of a part, in percent and in time, and the button that resets
    /// it. The robot counts most parts in hours and the dock's supplies in days.
    /// </summary>
    private static void Consumable(
        List<EntityDef> list, string key, string name, DreameProperty percent, DreameProperty hours, DreameAction reset,
        string timeUnit = "h")
    {
        list.Add(Number($"{key}_left", $"{name} left", percent, unit: "%", stateClass: "measurement", icon: "mdi:percent-outline", category: Diagnostic));
        list.Add(Number($"{key}_time_left", $"{name} time left", hours, unit: timeUnit, deviceClass: "duration", icon: "mdi:timer-sand", category: Diagnostic));
        list.Add(Button($"reset_{key}", $"Reset {name.ToLowerInvariant()}", s => s.Supports(percent) || s.Supports(hours),
            (robot, ct) => robot.ActionAsync(reset, null, ct), "mdi:restore", Config));
    }

    private static void Put(JsonObject target, string key, string? value)
    {
        if (value is not null)
        {
            target[key] = value;
        }
    }

    public static JsonArray Array(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);

    private static int ParseInt(string payload) =>
        double.TryParse(payload.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value) && Math.Abs(value) < int.MaxValue
            ? (int)Math.Round(value)
            : throw new DreameCommandException($"expected a number, got '{payload}'");
}
