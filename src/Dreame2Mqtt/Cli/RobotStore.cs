using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Dreame;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cli;

/// <summary>What is remembered about a robot between runs. No token: that stays in the settings.</summary>
public sealed record StoredRobot(RobotInfo Info, IReadOnlyList<(int Siid, int Piid)> Supported, string? Host);

/// <summary>
/// Keeps each robot's model, firmware and property list in the data folder, so
/// that a robot that is switched off when the bridge starts is still announced
/// to Home Assistant (as unavailable) instead of disappearing, and so that a
/// robot configured by device id alone is found at its last address first.
/// </summary>
public sealed class RobotStore(string directory, ILogger log)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly Lock _writing = new();

    private string PathFor(RobotConfig config)
    {
        var key = config.DeviceId?.ToString(CultureInfo.InvariantCulture) ?? config.Host ?? "robot";
        var safe = new string([.. key.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' ? ch : '_')]);
        return Path.Combine(directory, $"robot-{safe}.json");
    }

    public StoredRobot? Load(RobotConfig config)
    {
        var path = PathFor(config);
        try
        {
            if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root)
            {
                return null;
            }

            var supported = new List<(int, int)>();
            foreach (var item in root["supported"] as JsonArray ?? [])
            {
                var parts = item?.ToString().Split('.') ?? [];
                if (parts.Length == 2
                    && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var siid)
                    && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var piid))
                {
                    supported.Add((siid, piid));
                }
            }

            var info = new RobotInfo(
                root["device_id"]!.GetValue<uint>(),
                root["model"]?.ToString() ?? "unknown",
                root["firmware"]?.ToString() ?? "",
                root["mac"]?.ToString(),
                root["hardware"]?.ToString());

            return new StoredRobot(info, supported, root["host"]?.ToString());
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or NullReferenceException
                                       or FormatException or UnauthorizedAccessException)
        {
            log.LogWarning("Ignoring {Path}: {Message}", path, ex.Message);
            return null;
        }
    }

    public void Save(DreameRobot robot)
    {
        if (robot.Info is not { } info)
        {
            return;
        }

        var root = new JsonObject
        {
            ["device_id"] = info.DeviceId,
            ["model"] = info.Model,
            ["firmware"] = info.Firmware,
            ["mac"] = info.Mac,
            ["hardware"] = info.Hardware,
            ["host"] = robot.Address.ToString(),
            ["supported"] = new JsonArray([.. robot.Snapshot.Supported
                .OrderBy(id => id.Siid).ThenBy(id => id.Piid)
                .Select(id => (JsonNode?)JsonValue.Create($"{id.Siid}.{id.Piid}"))]),
        };

        var path = PathFor(robot.Config);
        try
        {
            lock (_writing)
            {
                Directory.CreateDirectory(directory);
                var temp = path + ".tmp";
                File.WriteAllText(temp, root.ToJsonString(Indented));
                File.Move(temp, path, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Cannot write {Path}: {Message}", path, ex.Message);
        }
    }
}
