using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dreame2Mqtt.Dreame;

/// <summary>
/// Three settings that robots with a washing dock keep in one number, property
/// 4.23: the cleaning mode in the low bits, the area mopped between two mop
/// washes in the second byte, and the mop pad humidity in the third.
/// </summary>
public readonly record struct CleaningModeGroup(int Mode, int SelfCleanArea, int Humidity)
{
    /// <param name="value">The raw property value.</param>
    /// <param name="mopPadLifting">
    /// Robots that can lift their mop pads use two bits for the mode
    /// (0 sweep and mop, 1 mop, 2 sweep, 3 mop after sweeping); the others one
    /// (0 sweep and mop, 1 mop).
    /// </param>
    public static CleaningModeGroup Split(int value, bool mopPadLifting) =>
        new(mopPadLifting ? value & 0x03 : value & 0x01, (value >> 8) & 0xff, (value >> 16) & 0xff);

    public int Combine() => ((Humidity & 0xff) << 16) | ((SelfCleanArea & 0xff) << 8) | (Mode & 0xff);
}

/// <summary>
/// Everything known about a robot at one moment: the last value of each
/// property it answered, and what follows from them. Immutable; the robot
/// replaces it after every poll.
/// </summary>
public sealed class DreameSnapshot
{
    public static readonly DreameSnapshot Empty = new(
        FrozenDictionary<(int, int), JsonNode?>.Empty, FrozenSet<(int, int)>.Empty);

    public static readonly IReadOnlyList<string> SuctionLevels = ["quiet", "standard", "strong", "turbo"];
    public static readonly IReadOnlyList<string> WaterLevels = ["low", "medium", "high"];
    public static readonly IReadOnlyList<string> CleaningModes =
        ["sweeping", "mopping", "sweeping_and_mopping", "mopping_after_sweeping"];

    /// <summary>CleanGenius (<c>SmartHost</c> in 4.50): off, routine, thorough. Inferred from Dreame-local.</summary>
    public static readonly IReadOnlyList<string> CleanGeniusLevels = ["off", "routine_cleaning", "deep_cleaning"];

    /// <summary>What the dock's supplies (27.1–27.4) stand for, as Dreame-local's Valetudo mode shows them.</summary>
    public static readonly IReadOnlyDictionary<int, string> CleanWaterTankStatus = new Dictionary<int, string>
    {
        [0] = "ok", [1] = "missing", [2] = "empty", [3] = "ok",
    };

    public static readonly IReadOnlyDictionary<int, string> DirtyWaterTankStatus = new Dictionary<int, string>
    {
        [0] = "ok", [1] = "full",
    };

    public static readonly IReadOnlyDictionary<int, string> DustBagStatus = new Dictionary<int, string>
    {
        [0] = "ok", [1] = "missing", [2] = "full",
    };

    public static readonly IReadOnlyDictionary<int, string> DetergentStatus = new Dictionary<int, string>
    {
        [0] = "ok", [1] = "missing", [2] = "empty",
    };

    // Property 2.1, grouped by what Home Assistant calls it.
    private static readonly FrozenSet<int> CleaningStates = new[]
    {
        1, 7, 11, 12, 15, 20, 23, 25, 26, 27, 37, 38, 96, 97, 98, 101, 103, 104, 105, 107, 109, 113, 114, 120, 122,
        140, 141, 142, 143, 144, 145, 147,
    }.ToFrozenSet();

    private static readonly FrozenSet<int> PausedStates = new[] { 3, 21, 36, 95, 99, 102, 106, 108, 115 }.ToFrozenSet();

    private static readonly FrozenSet<int> ReturningStates = new[] { 5, 10, 17, 18, 28, 31, 118, 121 }.ToFrozenSet();

    private static readonly FrozenSet<int> DockedStates = new[]
    {
        6, 8, 9, 13, 14, 16, 19, 22, 24, 30, 32, 33, 34, 35, 116, 117, 146,
    }.ToFrozenSet();

    public DreameSnapshot(
        IReadOnlyDictionary<(int, int), JsonNode?> values, IReadOnlySet<(int, int)> supported)
    {
        Values = values;
        Supported = supported;
    }

    public IReadOnlyDictionary<(int Siid, int Piid), JsonNode?> Values { get; }

    /// <summary>The properties this robot has answered at least once.</summary>
    public IReadOnlySet<(int Siid, int Piid)> Supported { get; }

    public bool Supports(DreameProperty property) => Supported.Contains(property.Id);

    public JsonNode? Raw(DreameProperty property) => Values.GetValueOrDefault(property.Id);

    public int? Int(DreameProperty property)
    {
        if (Raw(property) is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag ? 1 : 0;
        }

        if (value.TryGetValue<double>(out var real) && real is >= int.MinValue and <= int.MaxValue)
        {
            return (int)real;
        }

        return value.TryGetValue<string>(out var text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }

    public string? Text(DreameProperty property) => Raw(property) switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        var other => other.ToJsonString(),
    };

    /// <summary>Parses a value that may be JSON text or already an array or object.</summary>
    private static JsonNode? AsJson(JsonNode? node)
    {
        try
        {
            return node switch
            {
                null => null,
                JsonValue value when value.TryGetValue<string>(out var text) =>
                    string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text),
                _ => node.DeepClone(),
            };
        }
        catch (JsonException)
        {
            // Text that is not JSON: the robot said something unparsable; say nothing.
            return null;
        }
    }

    /// <summary>
    /// Do not disturb, from the task list (5.4) when the robot keeps one — an
    /// empty list counts, and shows as off, 22:00 to 08:00 — else from the
    /// classic 5.1–5.3. Only the first task is shown; the others are left
    /// alone. Null when the robot reports no do-not-disturb at all.
    /// </summary>
    public (bool Enabled, string Start, string End)? Dnd
    {
        get
        {
            if (AsJson(Raw(DreameCatalog.DndTask)) is JsonArray tasks)
            {
                if (tasks.Count == 0 || tasks[0] is not JsonObject first)
                {
                    return (false, "22:00", "08:00");
                }

                var enabled = first["en"] is JsonValue en &&
                    (en.TryGetValue<bool>(out var flag) ? flag : en.TryGetValue<int>(out var number) && number != 0);
                var start = first["st"] is JsonValue s && s.TryGetValue<string>(out var startText) ? startText : "22:00";
                var end = first["et"] is JsonValue e && e.TryGetValue<string>(out var endText) ? endText : "08:00";
                return (enabled, start, end);
            }

            if (Int(DreameCatalog.Dnd) is { } on)
            {
                return (on != 0, Text(DreameCatalog.DndStart) ?? "22:00", Text(DreameCatalog.DndEnd) ?? "08:00");
            }

            return null;
        }
    }

    /// <summary>One entry of 4.50 (<c>AUTO_SWITCH_SETTINGS</c>), which the robot reports as a list or as one entry.</summary>
    public int? SwitchSetting(string key)
    {
        var parsed = AsJson(Raw(DreameCatalog.AutoSwitchSettings));
        var entries = parsed as JsonArray ?? (parsed as JsonObject is { } single ? [single] : []);
        foreach (var entry in entries)
        {
            if (entry is JsonObject item && item["k"] is JsonValue k && k.TryGetValue<string>(out var name)
                && name == key && item["v"] is JsonValue v && v.TryGetValue<int>(out var number))
            {
                return number;
            }
        }

        return null;
    }

    /// <summary>CleanGenius: off, routine cleaning, or deep cleaning.</summary>
    public string? CleanGenius => SwitchSetting("SmartHost") is { } level and >= 0 && level < CleanGeniusLevels.Count
        ? CleanGeniusLevels[level]
        : null;

    // ---- What the robot has -------------------------------------------------

    /// <summary>A dock that washes the mop pads.</summary>
    public bool SelfWashBase => Supports(DreameCatalog.SelfWashBaseStatus);

    /// <summary>A dock that empties the dust bin.</summary>
    public bool AutoEmptyBase => Supports(DreameCatalog.DustCollection);

    /// <summary>
    /// The robot can lift its mop pads, so it can vacuum with them on. There is
    /// no property that says so; a dock that both washes and empties is how the
    /// Tasshack integration recognises these models, and the same rule is used here.
    /// </summary>
    public bool MopPadLifting => SelfWashBase && AutoEmptyBase;

    /// <summary>Property 4.23 holds three settings rather than the mode alone.</summary>
    public bool GroupedCleaningMode => SelfWashBase && Supports(DreameCatalog.CleaningMode);

    // ---- What follows from the values ---------------------------------------

    public int? State => Int(DreameCatalog.State);

    /// <summary>The error number exactly as the robot reports it.</summary>
    public int RawErrorCode => Int(DreameCatalog.Error) ?? 0;

    /// <summary>
    /// The error that matters. Some numbers a robot reports are not a problem
    /// and are read as "no error", as the reference integration does: the two
    /// "unknown" codes (84, 122), "battery low" (20) while it is charging, and
    /// "remove the mop pads" (68) on a robot whose dock washes them, which
    /// reports it whenever the pads are on. The fault list (4.18) is read first,
    /// because it can hold a second fault next to one that is ignored.
    /// </summary>
    public int ErrorCode
    {
        get
        {
            foreach (var part in (Text(DreameCatalog.Faults) ?? "")
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fault)
                    && DreameCodes.Error.ContainsKey(fault)
                    && !IsIgnored(fault))
                {
                    return fault;
                }
            }

            return IsIgnored(RawErrorCode) ? 0 : RawErrorCode;
        }
    }

    private bool IsIgnored(int code) => code switch
    {
        0 or 84 or 122 => true,
        20 => Charging,
        68 => SelfWashBase,
        _ => false,
    };

    public string ErrorName =>
        DreameCodes.Error.GetValueOrDefault(ErrorCode) ?? string.Create(CultureInfo.InvariantCulture, $"error_{ErrorCode}");

    /// <summary>The error code asks for attention but does not stop the robot.</summary>
    public bool ErrorIsWarning => DreameCodes.Warnings.Contains(ErrorCode);

    public bool Charging => Int(DreameCatalog.ChargingStatus) == 1;

    /// <summary>On the dock: charging, charged, or busy with the dock.</summary>
    public bool Docked =>
        Int(DreameCatalog.ChargingStatus) is 1 or 3
        || (State is { } state && DockedStates.Contains(state))
        || (State is null && Int(DreameCatalog.Status) == 6);

    /// <summary>
    /// One of Home Assistant's vacuum states, from the whole picture and
    /// not from 2.1 alone: a robot that is charging or charged on the
    /// dock (3.2 charging/charge completed, or 4.1 charging/sleeping
    /// with <see cref="Docked"/>) reports "docked", even if 2.1 says
    /// paused and a task is still open. "paused" is kept for a robot
    /// that is paused off the dock.
    /// </summary>
    public string VacuumState
    {
        get
        {
            if (State is { } state)
            {
                if (state == 4)
                {
                    return "error";
                }

                if (CleaningStates.Contains(state))
                {
                    return "cleaning";
                }

                if (PausedStates.Contains(state))
                {
                    // Paused on the dock (charging, or sleeping with the
                    // dock flag): the dock, not the pause, is the state.
                    return OnDock ? "docked" : "paused";
                }

                if (ReturningStates.Contains(state))
                {
                    return "returning";
                }

                return Docked ? "docked" : "idle";
            }

            // Robots that do not report 2.1 in the current numbering: go by 4.1.
            return Int(DreameCatalog.Status) switch
            {
                1 => OnDock ? "docked" : "paused",
                2 or 4 or 5 or 13 or (>= 18 and <= 30) => "cleaning",
                3 => "returning",
                12 => "error",
                6 or 14 => Docked ? "docked" : "idle",
                _ => Docked ? "docked" : "idle",
            };
        }
    }

    /// <summary>On the dock, by charging status or by the dock flag (4.1 charging/sleeping).</summary>
    private bool OnDock =>
        Int(DreameCatalog.ChargingStatus) is 1 or 3
        || (Docked && Int(DreameCatalog.Status) is 6 or 14);

    public string? StateName => State is { } state ? Name(DreameCodes.State, state) : null;

    public string? SuctionLevel => Int(DreameCatalog.SuctionLevel) is { } level and >= 0 && level < SuctionLevels.Count
        ? SuctionLevels[level]
        : null;

    public CleaningModeGroup? Group => GroupedCleaningMode && Int(DreameCatalog.CleaningMode) is { } value
        ? CleaningModeGroup.Split(value, MopPadLifting)
        : null;

    public string? CleaningMode
    {
        get
        {
            if (Group is { } group)
            {
                if (group.Mode == 3)
                {
                    return "mopping_after_sweeping";
                }

                if (MopPadLifting)
                {
                    return group.Mode switch { 2 => "sweeping", 1 => "mopping", _ => "sweeping_and_mopping" };
                }

                return group.Mode == 1 ? "mopping" : "sweeping_and_mopping";
            }

            return Int(DreameCatalog.CleaningMode) is { } raw and >= 0 && raw < CleaningModes.Count
                ? CleaningModes[raw]
                : null;
        }
    }

    /// <summary>The cleaning modes this robot can be switched to. Empty when it follows the fitted mop instead.</summary>
    public IReadOnlyList<string> SettableCleaningModes
    {
        get
        {
            if (!Supports(DreameCatalog.CleaningMode))
            {
                return [];
            }

            if (!GroupedCleaningMode)
            {
                return ["sweeping", "mopping", "sweeping_and_mopping"];
            }

            return MopPadLifting ? CleaningModes : ["mopping", "sweeping_and_mopping"];
        }
    }

    /// <summary>
    /// Water volume on robots with a water tank, mop pad humidity on robots with
    /// a washing dock: 1 low, 2 medium, 3 high.
    /// </summary>
    public int? WaterLevel
    {
        get
        {
            if (Group is { Humidity: > 0 } group)
            {
                return group.Humidity;
            }

            return Int(DreameCatalog.WaterVolume);
        }
    }

    public string? WaterLevelName => WaterLevel is { } level and >= 1 && level <= WaterLevels.Count
        ? WaterLevels[level - 1]
        : null;

    /// <summary>The number after the underscore of a version such as 4.3.9_3407.</summary>
    public static int? FirmwareBuild(string? firmware)
    {
        if (firmware is null)
        {
            return null;
        }

        var tail = firmware[(firmware.LastIndexOf('_') + 1)..];
        return int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out var build) ? build : null;
    }

    public static string Name(IReadOnlyDictionary<int, string> table, int code) =>
        table.GetValueOrDefault(code) ?? code.ToString(CultureInfo.InvariantCulture);
}
