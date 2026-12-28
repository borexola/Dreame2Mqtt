using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Dreame2Mqtt.Core;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Miio;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Hass;

/// <summary>The topics of one robot. Everything hangs off <c>prefix/deviceId</c>.</summary>
public sealed record RobotTopics(string Prefix, string DiscoveryPrefix, uint DeviceId)
{
    public string Base => string.Create(CultureInfo.InvariantCulture, $"{Prefix}/{DeviceId}");
    public string NodeId => string.Create(CultureInfo.InvariantCulture, $"dreame2mqtt_{DeviceId}");
    public string State => $"{Base}/state";
    public string Attributes => $"{Base}/attributes";
    public string Availability => $"{Base}/availability";
    public string Command => $"{Base}/command";
    public string SetFanSpeed => $"{Base}/set_fan_speed";
    public string SendCommand => $"{Base}/send_command";
    public string CleanSegments => $"{Base}/clean_segments";
    public string Result => $"{Base}/result";
    public string Map => $"{Base}/map";
    public string MapData => $"{Base}/map_data";
    public string MapDataAttributes => $"{Base}/map_data_attributes";
    public string LastClean => $"{Base}/last_clean";
    public string LastCleanAttributes => $"{Base}/last_clean_attributes";
    public string Set(string key) => $"{Base}/set/{key}";
    public string Press(string key) => $"{Base}/press/{key}";
    public string Discovery => $"{DiscoveryPrefix}/device/{NodeId}/config";
}

/// <summary>
/// The Home Assistant side: announces each robot through MQTT discovery, keeps
/// its state topic current, and turns what Home Assistant publishes into
/// commands for the robot.
/// </summary>
public sealed class HassBridge
{
    public const string Online = "online";
    public const string Offline = "offline";

    private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };

    private readonly IMqttLink _mqtt;
    private readonly ILogger _log;
    private readonly string _prefix;
    private readonly string _discoveryPrefix;
    private readonly string _version;
    private readonly List<DreameRobot> _robots = [];
    private readonly Channel<DreameRobot> _dirty = Channel.CreateUnbounded<DreameRobot>();
    private readonly Dictionary<string, string> _lastPublished = new(StringComparer.Ordinal);
    private readonly Lock _publishedLock = new();
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private readonly Dictionary<uint, SemaphoreSlim> _commandGates = new();

    public HassBridge(IMqttLink mqtt, ILogger log, string prefix, string discoveryPrefix, string version)
    {
        _mqtt = mqtt;
        _log = log;
        _prefix = prefix;
        _discoveryPrefix = discoveryPrefix;
        _version = version;
    }

    public string BridgeStatusTopic => $"{_prefix}/bridge/status";

    /// <summary>Home Assistant announces itself here after a restart.</summary>
    public string HassStatusTopic => $"{_discoveryPrefix}/status";

    /// <summary>The topic filters the bridge listens to.</summary>
    public string[] Subscriptions => [$"{_prefix}/+/command", $"{_prefix}/+/set_fan_speed", $"{_prefix}/+/send_command",
        $"{_prefix}/+/clean_segments", $"{_prefix}/+/set/+", $"{_prefix}/+/press/+", HassStatusTopic];

    public void Add(DreameRobot robot)
    {
        _robots.Add(robot);
        robot.Ready += r => _dirty.Writer.TryWrite(r);
        robot.Changed += r => _dirty.Writer.TryWrite(r);
    }

    public RobotTopics? TopicsOf(DreameRobot robot) =>
        robot.Info is { } info ? new RobotTopics(_prefix, _discoveryPrefix, info.DeviceId) : null;

    /// <summary>Publishes changes as they come, a moment after the first one so a poll's changes go out together.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var first in _dirty.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                var pending = new HashSet<DreameRobot> { first };
                while (_dirty.Reader.TryRead(out var more))
                {
                    pending.Add(more);
                }

                foreach (var robot in pending)
                {
                    try
                    {
                        await PublishRobotAsync(robot, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        // One robot's trouble must not stop the others being published.
                        // That includes a cancellation nobody asked for: the MQTT
                        // library reports a connection that died mid-write that way.
                        _log.LogError(ex, "{Name}: publishing failed", robot.DisplayName);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>Everything again: after connecting to the broker, and when Home Assistant restarts.</summary>
    public async Task AnnounceAllAsync(CancellationToken cancellationToken)
    {
        lock (_publishedLock)
        {
            _lastPublished.Clear();
        }

        await _mqtt.PublishAsync(BridgeStatusTopic, Online, true, cancellationToken).ConfigureAwait(false);
        Exception? failure = null;
        foreach (var robot in _robots)
        {
            try
            {
                await PublishRobotAsync(robot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The other robots are still announced; the caller hears of it and tries again.
                _log.LogError(ex, "{Name}: announcing failed", robot.DisplayName);
                failure ??= ex;
            }
        }

        if (failure is not null)
        {
            throw new InvalidOperationException($"announcing failed: {failure.Message}", failure);
        }
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        foreach (var robot in _robots)
        {
            if (TopicsOf(robot) is { } topics)
            {
                await _mqtt.PublishAsync(topics.Availability, Offline, true, cancellationToken).ConfigureAwait(false);
            }
        }

        await _mqtt.PublishAsync(BridgeStatusTopic, Offline, true, cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishRobotAsync(DreameRobot robot, CancellationToken cancellationToken)
    {
        if (TopicsOf(robot) is not { } topics || !_mqtt.IsConnected)
        {
            return;
        }

        // One at a time, and the snapshot taken inside: an announcement and a
        // change published side by side could otherwise leave the older state
        // as the retained one.
        await _publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = robot.Snapshot;
            await PublishIfChangedAsync(topics.Discovery, BuildDiscovery(robot, topics).ToJsonString(Compact), cancellationToken).ConfigureAwait(false);
            await PublishIfChangedAsync(topics.Availability, robot.Online ? Online : Offline, cancellationToken).ConfigureAwait(false);

            if (snapshot.Values.Count > 0)
            {
                await PublishIfChangedAsync(topics.State, BuildState(robot, snapshot).ToJsonString(Compact), cancellationToken).ConfigureAwait(false);
                await PublishIfChangedAsync(topics.Attributes, BuildAttributes(robot, snapshot).ToJsonString(Compact), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _publishGate.Release();
        }
    }

    private async Task PublishIfChangedAsync(string topic, string payload, CancellationToken cancellationToken)
    {
        lock (_publishedLock)
        {
            if (_lastPublished.TryGetValue(topic, out var last) && last == payload)
            {
                return;
            }

            _lastPublished[topic] = payload;
        }

        await _mqtt.PublishAsync(topic, payload, true, cancellationToken).ConfigureAwait(false);
    }

    // ---- Payloads --------------------------------------------------------------

    public static string Slug(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text.ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                builder.Append(ch);
            }
            else if (builder.Length > 0 && builder[^1] != '_')
            {
                builder.Append('_');
            }
        }

        return builder.ToString().Trim('_');
    }

    /// <summary>The name Home Assistant shows for the robot.</summary>
    public static string DeviceName(DreameRobot robot)
    {
        if (robot.Config.Name is { } name)
        {
            return name;
        }

        // dreame.vacuum.r2228o -> Dreame r2228o
        var model = robot.Info?.Model ?? "vacuum";
        return "Dreame " + model[(model.LastIndexOf('.') + 1)..];
    }

    /// <summary>The device discovery message: the robot and all its entities in one retained payload.</summary>
    public JsonObject BuildDiscovery(DreameRobot robot, RobotTopics topics)
    {
        var info = robot.Info!;
        var snapshot = robot.Snapshot;
        var name = DeviceName(robot);
        var slug = Slug(name);

        var device = new JsonObject
        {
            ["identifiers"] = new JsonArray(topics.NodeId),
            ["name"] = name,
            ["manufacturer"] = "Dreame",
            ["model"] = info.Model,
            ["sw_version"] = info.Firmware,
        };
        if (!string.IsNullOrEmpty(info.Hardware))
        {
            device["hw_version"] = info.Hardware;
        }

        if (!string.IsNullOrEmpty(info.Mac))
        {
            device["connections"] = new JsonArray(new JsonArray("mac", info.Mac.ToLowerInvariant()));
        }

        var vacuum = new JsonObject
        {
            ["platform"] = "vacuum",
            ["name"] = null,
            ["unique_id"] = $"{topics.NodeId}_vacuum",
            ["default_entity_id"] = $"vacuum.{slug}",
            ["command_topic"] = topics.Command,
            ["send_command_topic"] = topics.SendCommand,
            ["json_attributes_topic"] = topics.Attributes,
            ["supported_features"] = new JsonArray("start", "pause", "stop", "return_home", "status", "locate", "send_command"),
        };

        if (snapshot.Supports(DreameCatalog.SuctionLevel))
        {
            ((JsonArray)vacuum["supported_features"]!).Add("fan_speed");
            vacuum["set_fan_speed_topic"] = topics.SetFanSpeed;
            vacuum["fan_speed_list"] = Entities.Array(DreameSnapshot.SuctionLevels);
        }

        if (robot.Rooms.Count > 0)
        {
            vacuum["clean_segments_command_topic"] = topics.CleanSegments;
        }

        var components = new JsonObject { ["vacuum"] = vacuum };
        foreach (var entity in Entities.All.Where(e => e.Key is "map" or "map_data" or "last_clean"
            ? robot.MapAvailable : e.Exists(snapshot)))
        {
            var config = new JsonObject
            {
                ["platform"] = entity.Platform,
                ["name"] = entity.Name,
                ["unique_id"] = $"{topics.NodeId}_{entity.Key}",
                ["default_entity_id"] = $"{entity.Platform}.{slug}_{entity.Key}",
            };

            if (entity.Platform == "camera")
            {
                // The picture is published on its own topic, not in the state.
                config["topic"] = topics.Map;
                config["availability"] = new JsonArray(
                    new JsonObject { ["topic"] = BridgeStatusTopic },
                    new JsonObject { ["topic"] = topics.Availability });
            }
            else if (entity.Key is "map_data" or "last_clean")
            {
                // Published on their own topics by the map publisher, not in
                // the state: the attributes carry the whole map as data.
                config["state_topic"] = entity.Key == "map_data" ? topics.MapData : topics.LastClean;
                config["json_attributes_topic"] = entity.Key == "map_data" ? topics.MapDataAttributes : topics.LastCleanAttributes;
                config["availability"] = new JsonArray(
                    new JsonObject { ["topic"] = BridgeStatusTopic },
                    new JsonObject { ["topic"] = topics.Availability });
            }
            else if (entity.Value is not null)
            {
                config["value_template"] = $"{{{{ value_json.{entity.Key} }}}}";
            }

            if (entity.Command is not null)
            {
                config["command_topic"] = entity.Platform == "button" ? topics.Press(entity.Key) : topics.Set(entity.Key);
            }

            entity.Configure?.Invoke(config);

            if (entity.Key == "cleaning_mode")
            {
                config["options"] = Entities.Array(snapshot.SettableCleaningModes);
            }

            components[entity.Key] = config;
        }

        return new JsonObject
        {
            ["device"] = device,
            ["origin"] = new JsonObject
            {
                ["name"] = "dreame2mqtt",
                ["sw_version"] = _version,
            },
            ["availability"] = new JsonArray(
                new JsonObject { ["topic"] = BridgeStatusTopic },
                new JsonObject { ["topic"] = topics.Availability }),
            ["availability_mode"] = "all",
            ["state_topic"] = topics.State,
            ["components"] = components,
        };
    }

    /// <summary>The state message every entity of the robot reads from.</summary>
    public static JsonObject BuildState(DreameRobot robot, DreameSnapshot snapshot)
    {
        var state = new JsonObject { ["state"] = snapshot.VacuumState };
        if (snapshot.SuctionLevel is { } fan)
        {
            state["fan_speed"] = fan;
        }

        if (robot.Rooms.Count > 0)
        {
            var segments = new JsonObject();
            foreach (var (id, name) in robot.Rooms.OrderBy(pair => pair.Key))
            {
                segments[id.ToString(CultureInfo.InvariantCulture)] = name;
            }

            state["segments"] = segments;
        }

        foreach (var entity in Entities.All)
        {
            if (entity.Value is not null && entity.Exists(snapshot))
            {
                state[entity.Key] = entity.Value(snapshot);
            }
        }

        return state;
    }

    /// <summary>What the vacuum entity carries as attributes: the readable summary, not every raw value.</summary>
    public static JsonObject BuildAttributes(DreameRobot robot, DreameSnapshot snapshot)
    {
        var attributes = new JsonObject
        {
            ["status"] = snapshot.StateName,
            ["error"] = snapshot.ErrorName,
            ["error_code"] = snapshot.RawErrorCode,
            ["docked"] = snapshot.Docked,
            ["charging"] = snapshot.Charging,
            ["host"] = robot.Address.ToString(),
            ["connection"] = robot.Config.Connection == RobotConnection.Cloud ? "cloud" : "local",
        };

        if (snapshot.Int(DreameCatalog.TaskStatus) is { } task)
        {
            attributes["task_status"] = DreameSnapshot.Name(DreameCodes.TaskStatus, task);
        }

        if (snapshot.CleaningMode is { } mode)
        {
            attributes["cleaning_mode"] = mode;
        }

        if (snapshot.WaterLevelName is { } water)
        {
            attributes["water_level"] = water;
        }

        if (snapshot.Int(DreameCatalog.CleaningTime) is { } minutes)
        {
            attributes["cleaning_time"] = minutes;
        }

        if (snapshot.Int(DreameCatalog.CleanedArea) is { } area)
        {
            attributes["cleaned_area"] = area;
        }

        if (robot.Rooms.Count > 0)
        {
            var published = new JsonObject();
            foreach (var (id, name) in robot.Rooms.OrderBy(pair => pair.Key))
            {
                published[id.ToString(CultureInfo.InvariantCulture)] = name;
            }

            attributes["rooms"] = published;
        }

        return attributes;
    }

    // ---- Commands --------------------------------------------------------------

    public async Task HandleMessageAsync(string topic, string payload, CancellationToken cancellationToken)
    {
        if (topic == HassStatusTopic)
        {
            if (payload.Trim() == Online)
            {
                _log.LogInformation("Home Assistant came online; announcing again");
                await AnnounceAllAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (!topic.StartsWith(_prefix + "/", StringComparison.Ordinal))
        {
            return;
        }

        var parts = topic[(_prefix.Length + 1)..].Split('/');
        if (parts.Length < 2
            || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var deviceId)
            || _robots.FirstOrDefault(r => r.Info?.DeviceId == deviceId) is not { } robot)
        {
            return;
        }

        var topics = TopicsOf(robot)!;
        var label = parts.Length == 3 ? $"{parts[1]}/{parts[2]}" : parts[1];
        var result = new JsonObject { ["command"] = label, ["payload"] = payload };

        // One gate per robot: commands for the same robot stay in order, while
        // a slow robot does not hold up a command for the other one.
        SemaphoreSlim gate;
        lock (_publishedLock)
        {
            if (!_commandGates.TryGetValue(deviceId, out gate!))
            {
                gate = new SemaphoreSlim(1, 1);
                _commandGates[deviceId] = gate;
            }
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await HandleRobotCommandAsync(robot, parts, label, result, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        return;
    }

    private async Task HandleRobotCommandAsync(
        DreameRobot robot, string[] parts, string label, JsonObject result, string payload, CancellationToken cancellationToken)
    {
        var topics = TopicsOf(robot)!;

        try
        {
            JsonNode? answer = null;
            switch (parts)
            {
                case [_, "command"]:
                    await RunCommandAsync(robot, payload.Trim(), [], cancellationToken).ConfigureAwait(false);
                    break;

                case [_, "set_fan_speed"]:
                    await robot.SetSuctionLevelAsync(payload.Trim(), cancellationToken).ConfigureAwait(false);
                    break;

                case [_, "clean_segments"]:
                    await robot.CleanSegmentsAsync(
                        ReadSegments(JsonNode.Parse(payload), robot.Rooms), 1, null, null, cancellationToken).ConfigureAwait(false);
                    break;

                case [_, "send_command"]:
                    var (name, arguments) = ParseSendCommand(payload);
                    result["command"] = name;
                    answer = await RunCommandAsync(robot, name, arguments, cancellationToken).ConfigureAwait(false);
                    break;

                case [_, "set" or "press", var key] when Entities.All.FirstOrDefault(e => e.Key == key) is { Command: { } command } entity:
                    if (!entity.Exists(robot.Snapshot))
                    {
                        throw new DreameCommandException($"this robot has no {key}");
                    }

                    await command(robot, payload, cancellationToken).ConfigureAwait(false);
                    break;

                default:
                    return;
            }

            result["ok"] = true;
            if (answer is not null)
            {
                result["result"] = answer;
            }

            _log.LogInformation("{Name}: {Command} done", robot.DisplayName, result["command"]);
        }
        catch (Exception ex) when (ex is DreameCommandException or MiioException or JsonException or FormatException)
        {
            result["ok"] = false;
            result["error"] = ex.Message;
            _log.LogWarning("{Name}: {Command} failed: {Message}", robot.DisplayName, result["command"], ex.Message);
        }

        await _mqtt.PublishAsync(topics.Result, result.ToJsonString(Compact), false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A bare command name, or JSON with a <c>command</c> key and its arguments beside it.</summary>
    public static (string Name, JsonObject Arguments) ParseSendCommand(string payload)
    {
        var text = payload.Trim();
        if (!text.StartsWith('{'))
        {
            return (text, []);
        }

        var body = JsonNode.Parse(text) as JsonObject ?? throw new FormatException("the command must be a JSON object");
        var name = body["command"]?.ToString() ?? throw new FormatException("the command JSON has no 'command'");

        // Home Assistant puts a command's parameters under "params". The raw
        // command has a "params" of its own, which is the robot's and stays put.
        if (body["params"] is JsonObject nested && !body.ContainsKey("method"))
        {
            return (name, (JsonObject)nested.DeepClone());
        }

        var arguments = (JsonObject)body.DeepClone();
        arguments.Remove("command");
        return (name, arguments);
    }

    /// <summary>Runs a named command. Returns what the robot answered, for the commands that have an answer.</summary>
    public static async Task<JsonNode?> RunCommandAsync(
        DreameRobot robot, string name, JsonObject args, CancellationToken ct)
    {
        var repeats = Int(args["repeats"]) ?? 1;
        var suction = args["suction_level"]?.ToString();
        var water = args["water_level"]?.ToString();

        switch (name.ToLowerInvariant())
        {
            case "start":
                await robot.StartAsync(ct).ConfigureAwait(false);
                return null;
            case "pause":
                await robot.PauseAsync(ct).ConfigureAwait(false);
                return null;
            case "stop":
                await robot.StopAsync(ct).ConfigureAwait(false);
                return null;
            case "return_to_base" or "return_home" or "dock":
                await robot.ReturnToBaseAsync(ct).ConfigureAwait(false);
                return null;
            case "locate":
                await robot.LocateAsync(ct).ConfigureAwait(false);
                return null;
            case "clean_segment" or "clean_segments" or "clean_room" or "clean_rooms":
                var segments = ReadSegments(args["segments"] ?? args["rooms"] ?? args["segment"] ?? args["room"], robot.Rooms);
                await robot.CleanSegmentsAsync(segments, repeats, suction, water, ct).ConfigureAwait(false);
                return null;
            case "clean_zone" or "clean_zones":
                await robot.CleanZonesAsync(ReadLists(args["zones"] ?? args["zone"], 4), repeats, suction, water, ct).ConfigureAwait(false);
                return null;
            case "clean_spot" or "clean_spots":
                await robot.CleanSpotsAsync(ReadLists(args["points"] ?? args["point"], 2), repeats, suction, water, ct).ConfigureAwait(false);
                return null;
            case "split_room" or "split_segment":
            {
                // Splits a room along a line in map millimetres, locally
                // (update_map_data): the robot creates a new segment id.
                var points = ReadLists(args["line"] ?? args["points"], 2);
                if (points.Count != 2)
                {
                    throw new DreameCommandException("split_room needs a line of two points in mm");
                }

                await robot.SplitRoomAsync(RequiredInt(args, "map_id"), RequiredInt(args, "segment"),
                    points[0][0], points[0][1], points[1][0], points[1][1], ct).ConfigureAwait(false);
                return null;
            }
            case "merge_rooms" or "merge_segments":
            {
                var pair = ReadLists(args["segments"] ?? args["rooms"], 1);
                if (pair.Count != 2)
                {
                    throw new DreameCommandException("merge_rooms needs two segment ids");
                }

                await robot.MergeRoomsAsync(RequiredInt(args, "map_id"), pair[0][0], pair[1][0], ct).ConfigureAwait(false);
                return null;
            }
            case "start_washing":
                await robot.DockAsync(DreameDock.StartWashing, ct).ConfigureAwait(false);
                return null;
            case "pause_washing":
                await robot.DockAsync(DreameDock.PauseWashing, ct).ConfigureAwait(false);
                return null;
            case "start_drying":
                await robot.DockAsync(DreameDock.StartDrying, ct).ConfigureAwait(false);
                return null;
            case "stop_drying":
                await robot.DockAsync(DreameDock.StopDrying, ct).ConfigureAwait(false);
                return null;
            case "start_draining":
                await robot.DockAsync(DreameDock.StartDraining, ct).ConfigureAwait(false);
                return null;
            case "start_auto_empty":
                await robot.StartAutoEmptyAsync(ct).ConfigureAwait(false);
                return null;
            case "clear_warning":
                await robot.ClearWarningAsync(ct).ConfigureAwait(false);
                return null;
            case "start_fast_mapping":
                await robot.StartFastMappingAsync(ct).ConfigureAwait(false);
                return null;
            case "set_suction_level":
                await robot.SetSuctionLevelAsync(Required(args, "level"), ct).ConfigureAwait(false);
                return null;
            case "set_cleaning_mode":
                await robot.SetCleaningModeAsync(Required(args, "mode"), ct).ConfigureAwait(false);
                return null;
            case "set_water_level":
                await robot.SetWaterLevelAsync(Required(args, "level"), ct).ConfigureAwait(false);
                return null;

            // The escape hatches: anything the robot understands.
            case "set_property":
                var property = FindProperty(args);
                await robot.SetAsync(property, args["value"]?.DeepClone(), ct).ConfigureAwait(false);
                return null;
            case "get_properties":
                var wanted = new JsonArray();
                foreach (var pair in ReadLists(args["properties"], 2))
                {
                    wanted.Add(new JsonObject { ["did"] = $"{pair[0]}.{pair[1]}", ["siid"] = pair[0], ["piid"] = pair[1] });
                }

                return (await robot.RawAsync("get_properties", wanted, ct).ConfigureAwait(false))?.DeepClone();
            case "action":
                var call = new JsonObject
                {
                    ["did"] = $"{Required(args, "siid")}.{Required(args, "aiid")}",
                    ["siid"] = Int(args["siid"]),
                    ["aiid"] = Int(args["aiid"]),
                    ["in"] = args["in"]?.DeepClone() ?? new JsonArray(),
                };
                return (await robot.RawAsync("action", call, ct).ConfigureAwait(false))?.DeepClone();
            case "raw":
                return WithoutTokens(
                    (await robot.RawAsync(Required(args, "method"), args["params"]?.DeepClone(), ct).ConfigureAwait(false))?.DeepClone());

            default:
                throw new DreameCommandException($"unknown command '{name}'");
        }
    }

    /// <summary>Blanks every "token" in an answer: some devices put theirs in miIO.info.</summary>
    internal static JsonNode? WithoutTokens(JsonNode? node)
    {
        if (node is JsonObject map)
        {
            foreach (var key in map.Select(pair => pair.Key).ToList())
            {
                if (key.Contains("token", StringComparison.OrdinalIgnoreCase))
                {
                    map[key] = "REDACTED";
                }
                else
                {
                    WithoutTokens(map[key]);
                }
            }
        }
        else if (node is JsonArray list)
        {
            foreach (var item in list)
            {
                WithoutTokens(item);
            }
        }

        return node;
    }

    private static DreameProperty FindProperty(JsonObject args)
    {
        if (args["property"]?.ToString() is { } key)
        {
            return DreameCatalog.Find(key) ?? throw new DreameCommandException($"unknown property '{key}'");
        }

        var siid = Int(args["siid"]) ?? throw new DreameCommandException("set_property needs 'property', or 'siid' and 'piid'");
        var piid = Int(args["piid"]) ?? throw new DreameCommandException("set_property needs 'piid'");
        return DreameCatalog.Find(siid, piid) ?? new DreameProperty($"{siid}.{piid}", siid, piid, PollTier.Skip);
    }

    /// <summary>Room ids from a list of numbers, of number strings, or of configured room names.</summary>
    public static IReadOnlyList<int> ReadSegments(JsonNode? node, IReadOnlyDictionary<int, string> rooms)
    {
        var items = node switch
        {
            JsonArray array => array.ToList(),
            null => throw new DreameCommandException("no rooms given"),
            var single => [single],
        };

        var result = new List<int>();
        foreach (var item in items)
        {
            if (Int(item) is { } id)
            {
                result.Add(id);
                continue;
            }

            var text = item?.ToString().Trim() ?? "";
            var match = rooms.FirstOrDefault(pair => string.Equals(pair.Value, text, StringComparison.OrdinalIgnoreCase));
            if (match.Value is null)
            {
                throw new DreameCommandException($"'{text}' is not a room id or a configured room name");
            }

            result.Add(match.Key);
        }

        return result;
    }

    /// <summary>A list of fixed-size number lists, or one such list on its own.</summary>
    private static List<IReadOnlyList<int>> ReadLists(JsonNode? node, int size)
    {
        if (node is not JsonArray array || array.Count == 0)
        {
            throw new DreameCommandException($"expected a list of {size} numbers, or a list of such lists");
        }

        var groups = array[0] is JsonArray ? array.OfType<JsonArray>().ToList() : [array];
        var result = new List<IReadOnlyList<int>>();
        foreach (var group in groups)
        {
            var numbers = group.Select(n => Int(n) ?? throw new DreameCommandException("coordinates must be numbers")).ToList();
            if (numbers.Count != size)
            {
                throw new DreameCommandException($"expected {size} numbers, got {numbers.Count}");
            }

            result.Add(numbers);
        }

        return result;
    }

    private static string Required(JsonObject args, string key) =>
        args[key]?.ToString() ?? throw new DreameCommandException($"missing '{key}'");

    private static int RequiredInt(JsonObject args, string key) =>
        Int(args[key]) ?? throw new DreameCommandException($"'{key}' must be a number");

    private static int? Int(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        if (value.TryGetValue<double>(out var real))
        {
            return double.IsFinite(real) && Math.Abs(real) < int.MaxValue ? (int)Math.Round(real) : null;
        }

        return value.TryGetValue<string>(out var text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }
}
