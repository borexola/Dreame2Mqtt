namespace Dreame2Mqtt.Dreame;

/// <summary>How often a property is read from the robot.</summary>
public enum PollTier
{
    /// <summary>Every poll: what the vacuum state is made of.</summary>
    Fast,

    /// <summary>Every few minutes: settings, consumables, totals.</summary>
    Slow,

    /// <summary>Like <see cref="Slow"/>, but large, so asked for alone.</summary>
    Bulk,

    /// <summary>Never polled: write only, map transport, factory and debug switches.</summary>
    Skip,
}

/// <summary>A MIoT property of a Dreame robot: service id and property id.</summary>
public sealed record DreameProperty(string Key, int Siid, int Piid, PollTier Tier)
{
    public (int Siid, int Piid) Id => (Siid, Piid);

    public override string ToString() => $"{Key} ({Siid}.{Piid})";
}

/// <summary>A MIoT action of a Dreame robot: service id and action id.</summary>
public sealed record DreameAction(string Key, int Siid, int Aiid)
{
    public override string ToString() => $"{Key} ({Siid}.{Aiid})";
}

public static partial class DreameCatalog
{
    private static readonly Lazy<Dictionary<(int, int), DreameProperty>> ById =
        new(() => Properties.ToDictionary(p => p.Id));

    private static readonly Lazy<Dictionary<string, DreameProperty>> ByKey =
        new(() => Properties.ToDictionary(p => p.Key, StringComparer.Ordinal));

    public static DreameProperty? Find(int siid, int piid) => ById.Value.GetValueOrDefault((siid, piid));

    public static DreameProperty? Find(string key) => ByKey.Value.GetValueOrDefault(key);
}

/// <summary>
/// The status values (property 4.1) that start a task through the
/// "start custom" action (4.1), with the task's parameters as its second argument.
/// </summary>
public static class DreameTask
{
    public const int SegmentCleaning = 18;
    public const int ZoneCleaning = 19;
    public const int SpotCleaning = 20;
    public const int FastMapping = 21;
}

/// <summary>
/// The arguments of the dock action (4.4): "what,on". Firmwares up to 1037 take
/// the action without arguments.
/// </summary>
public static class DreameDock
{
    public const string ResumeWashing = "1,1";
    public const string PauseWashing = "1,0";
    public const string StartWashing = "2,1";
    public const string StartDrying = "3,1";
    public const string StopDrying = "3,0";
    public const string StartDraining = "7,1";
}
