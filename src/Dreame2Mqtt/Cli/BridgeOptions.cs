using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Cloud;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Miio;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cli;

/// <summary>The settings are wrong in a way the user has to fix.</summary>
public sealed class OptionsException(string message) : Exception(message);

/// <summary>Whether the app runs the bridge, or only listens to what robots say to the cloud stand-in.</summary>
public enum CloudListenMode
{
    Off,

    /// <summary>Listen and write down; send robots nothing but the answers they wait for.</summary>
    Listen,

    /// <summary>The same, and read a few state properties once.</summary>
    Read,
}

/// <summary>
/// Everything the bridge is configured with. Read from the Home Assistant
/// app's options file when there is one, then from <c>DREAME_*</c>
/// environment variables, which win.
/// </summary>
public sealed record BridgeOptions
{
    public const int DefaultHttpPort = 8757;

    public IReadOnlyList<RobotConfig> Robots { get; init; } = [];

    public bool OfflineOnly { get; init; }

    public string? MqttHost { get; init; }
    public int MqttPort { get; init; } = 1883;
    public string? MqttUser { get; init; }
    public string? MqttPassword { get; init; }

    /// <summary>The first level of every topic this bridge owns.</summary>
    public string MqttPrefix { get; init; } = "dreame2mqtt";

    /// <summary>Home Assistant's discovery prefix.</summary>
    public string DiscoveryPrefix { get; init; } = "homeassistant";

    public int HttpPort { get; init; } = DefaultHttpPort;

    public int PollSeconds { get; init; } = 10;

    /// <summary>Where what was learned about each robot is kept between runs.</summary>
    public string DataDir { get; init; } = "data";

    public LogLevel LogLevel { get; init; } = LogLevel.Information;

    /// <summary>Extra subnets to sweep when looking for a robot, such as 192.168.1.0/24.</summary>
    public IReadOnlyList<string> Subnets { get; init; } = [];

    /// <summary>The port robots connect to when they take the bridge for Dreame's cloud.</summary>
    public int CloudPort { get; init; } = CloudBrokerOptions.DefaultPort;

    /// <summary>A PEM file with a certificate the robots trust, and its intermediate. The owner supplies it.</summary>
    public string CloudCertificate { get; init; } = "/share/dreame2mqtt/certificate.pem";

    /// <summary>A PEM file with that certificate's RSA key.</summary>
    public string CloudKey { get; init; } = "/share/dreame2mqtt/key.pem";

    /// <summary>HTTPS port for map and log uploads. 0 disables the HTTPS listener.</summary>
    public int UploadPort { get; init; } = 8443;

    /// <summary>Plain HTTP port for map and log uploads. 0 disables the HTTP listener.</summary>
    public int UploadHttpPort { get; init; } = 19980;

    /// <summary>Where upload URLs point. Empty: the address the robot connected to.</summary>
    public string UploadHost { get; init; } = "";

    /// <summary>http or https for upload URLs.</summary>
    public string UploadScheme { get; init; } = "http";

    /// <summary>Pixels per map cell in the published picture (2-6).</summary>
    public int MapScale { get; init; } = 4;

    /// <summary>Whether room names are drawn on the map picture.</summary>
    public bool MapLabels { get; init; } = true;

    public CloudListenMode CloudListen { get; init; }

    public static BridgeOptions Load(Func<string, string?>? env = null, string? optionsFile = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        optionsFile ??= env("DREAME_OPTIONS_FILE") ?? "/data/options.json";

        var options = new BridgeOptions();
        if (File.Exists(optionsFile))
        {
            options = FromAddonOptions(File.ReadAllText(optionsFile), options) with { DataDir = "/data" };
        }

        return FromEnvironment(env, options);
    }

    /// <summary>Reads the options file Home Assistant writes for an app.</summary>
    public static BridgeOptions FromAddonOptions(string json, BridgeOptions? start = null)
    {
        var options = start ?? new BridgeOptions();
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject ?? throw new OptionsException("the options file is not a JSON object");
        }
        catch (JsonException ex)
        {
            throw new OptionsException($"the options file is not valid JSON: {ex.Message}");
        }

        var robots = new List<RobotConfig>();
        if (root["robots"] is JsonArray list)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                robots.Add(ParseRobot(item));
            }
        }

        return options with
        {
            Robots = robots,
            OfflineOnly = ParseOfflineOnly(Text(root["offline_only"]), "offline_only") ?? options.OfflineOnly,
            MqttHost = Text(root["mqtt_host"]) ?? options.MqttHost,
            MqttPort = Number(root["mqtt_port"]) ?? options.MqttPort,
            MqttUser = Text(root["mqtt_username"]) ?? options.MqttUser,
            MqttPassword = Text(root["mqtt_password"]) ?? options.MqttPassword,
            HttpPort = Number(root["http_port"]) ?? options.HttpPort,
            PollSeconds = Number(root["poll_seconds"]) ?? options.PollSeconds,
            LogLevel = ParseLogLevel(Text(root["debug_level"])) ?? options.LogLevel,
            Subnets = SplitList(Text(root["subnets"])) is { Count: > 0 } subnets ? subnets : options.Subnets,
            CloudPort = Number(root["cloud_port"]) ?? options.CloudPort,
            CloudCertificate = Text(root["cloud_certificate"]) ?? options.CloudCertificate,
            CloudKey = Text(root["cloud_key"]) ?? options.CloudKey,
            UploadPort = Number(root["upload_port"]) ?? options.UploadPort,
            UploadHttpPort = Number(root["upload_http_port"]) ?? options.UploadHttpPort,
            UploadHost = Text(root["upload_host"]) ?? options.UploadHost,
            UploadScheme = Text(root["upload_scheme"]) ?? options.UploadScheme,
            MapScale = Number(root["map_scale"]) ?? options.MapScale,
            MapLabels = Text(root["map_labels"]) is { } labels ? IsTrue(labels) : options.MapLabels,
            CloudListen = ParseListenMode(Text(root["cloud_listen"]), "cloud_listen") ?? options.CloudListen,
        };
    }

    public static BridgeOptions FromEnvironment(Func<string, string?> env, BridgeOptions? start = null)
    {
        var options = start ?? new BridgeOptions();
        string? Get(string name) => env(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

        var robots = options.Robots.ToList();
        if (Get("DREAME_ROBOTS") is { } robotsJson)
        {
            try
            {
                var array = JsonNode.Parse(robotsJson) as JsonArray
                    ?? throw new OptionsException("DREAME_ROBOTS must be a JSON list");
                robots = [.. array.OfType<JsonObject>().Select(ParseRobot)];
            }
            catch (JsonException ex)
            {
                throw new OptionsException($"DREAME_ROBOTS is not valid JSON: {ex.Message}");
            }
        }
        else if (Get("DREAME_TOKEN") is not null || Get("DREAME_CONNECTION")?.ToLowerInvariant() == "cloud")
        {
            robots =
            [
                MakeRobot(
                    Get("DREAME_HOST"), Get("DREAME_TOKEN") ?? "", Get("DREAME_NAME"), Get("DREAME_DEVICE_ID"), Get("DREAME_ROOMS"),
                    Get("DREAME_CONNECTION"), IsTrue(Get("DREAME_RESET_PASSWORD"))),
            ];
        }

        return options with
        {
            Robots = robots,
            OfflineOnly = ParseOfflineOnly(Get("DREAME_OFFLINE_ONLY"), "DREAME_OFFLINE_ONLY") ?? options.OfflineOnly,
            MqttHost = Get("DREAME_MQTT_HOST") ?? options.MqttHost,
            MqttPort = Integer(Get("DREAME_MQTT_PORT"), "DREAME_MQTT_PORT") ?? options.MqttPort,
            MqttUser = Get("DREAME_MQTT_USER") ?? options.MqttUser,
            MqttPassword = Get("DREAME_MQTT_PASSWORD") ?? options.MqttPassword,
            MqttPrefix = Get("DREAME_MQTT_PREFIX")?.Trim('/') ?? options.MqttPrefix,
            DiscoveryPrefix = Get("DREAME_DISCOVERY_PREFIX")?.Trim('/') ?? options.DiscoveryPrefix,
            HttpPort = Integer(Get("DREAME_HTTP_PORT"), "DREAME_HTTP_PORT") ?? options.HttpPort,
            PollSeconds = Integer(Get("DREAME_POLL_SECONDS"), "DREAME_POLL_SECONDS") ?? options.PollSeconds,
            DataDir = Get("DREAME_DATA_DIR") ?? options.DataDir,
            LogLevel = ParseLogLevel(Get("DREAME_LOG")) ?? options.LogLevel,
            Subnets = SplitList(Get("DREAME_SUBNETS")) is { Count: > 0 } subnets ? subnets : options.Subnets,
            CloudPort = Integer(Get("DREAME_CLOUD_PORT"), "DREAME_CLOUD_PORT") ?? options.CloudPort,
            CloudCertificate = Get("DREAME_CLOUD_CERTIFICATE") ?? options.CloudCertificate,
            CloudKey = Get("DREAME_CLOUD_KEY") ?? options.CloudKey,
            UploadPort = Integer(Get("DREAME_UPLOAD_PORT"), "DREAME_UPLOAD_PORT") ?? options.UploadPort,
            UploadHttpPort = Integer(Get("DREAME_UPLOAD_HTTP_PORT"), "DREAME_UPLOAD_HTTP_PORT") ?? options.UploadHttpPort,
            UploadHost = Get("DREAME_UPLOAD_HOST") ?? options.UploadHost,
            UploadScheme = Get("DREAME_UPLOAD_SCHEME") ?? options.UploadScheme,
            MapScale = Integer(Get("DREAME_MAP_SCALE"), "DREAME_MAP_SCALE") ?? options.MapScale,
            MapLabels = Get("DREAME_MAP_LABELS") is { } envLabels ? IsTrue(envLabels) : options.MapLabels,
            CloudListen = ParseListenMode(Get("DREAME_CLOUD_LISTEN"), "DREAME_CLOUD_LISTEN") ?? options.CloudListen,
        };
    }

    /// <summary>Throws <see cref="OptionsException"/> when the bridge cannot run with these settings.</summary>
    public void Validate()
    {
        // The stand-in is local, so a Dreamehome robot works in offline-only mode too;
        // only the listener, which talks to robots that are not configured, is ruled out.
        if (OfflineOnly && CloudListen != CloudListenMode.Off)
        {
            throw new OptionsException("offline_only requires cloud_listen: off");
        }

        if (Robots.Count == 0)
        {
            throw new OptionsException(
                "no robot is configured. Add one under 'robots' in the app options, or set DREAME_HOST and DREAME_TOKEN " +
                "(DREAME_CONNECTION=cloud and DREAME_DEVICE_ID for a robot that uses the cloud stand-in)");
        }

        if (string.IsNullOrWhiteSpace(MqttHost))
        {
            throw new OptionsException("no MQTT broker is configured. Set mqtt_host, or DREAME_MQTT_HOST");
        }

        if (PollSeconds is < 2 or > 3600)
        {
            throw new OptionsException("poll_seconds must be between 2 and 3600");
        }

        if (Robots.Any(r => r.Connection == RobotConnection.Cloud) && (CloudPort is < 1 or > 65535 || CloudPort == HttpPort))
        {
            throw new OptionsException("cloud_port must be between 1 and 65535, and not the status page's port");
        }

        if (!UploadScheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !UploadScheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            throw new OptionsException("upload_scheme must be http or https");
        }

        if (UploadPort is < 0 or > 65535 || UploadHttpPort is < 0 or > 65535)
        {
            throw new OptionsException("upload_port and upload_http_port must be between 0 and 65535 (0 disables that listener)");
        }

        if (UploadPort > 0 && UploadPort == UploadHttpPort)
        {
            throw new OptionsException("upload_port and upload_http_port must be different");
        }

        if (MapScale is < 2 or > 6)
        {
            throw new OptionsException("map_scale must be between 2 and 6");
        }

        if (Robots.Any(r => r.Connection == RobotConnection.Cloud)
            && (UploadPort == CloudPort || UploadPort == HttpPort || UploadHttpPort == CloudPort || UploadHttpPort == HttpPort))
        {
            throw new OptionsException("upload_port and upload_http_port must not be the cloud port or the status page's port");
        }

        foreach (var robot in Robots)
        {
            if (robot.DeviceId is not null && Robots.Count(r => r.DeviceId == robot.DeviceId) > 1)
            {
                throw new OptionsException($"two robots have the device_id {robot.DeviceId}");
            }
        }

        foreach (var subnet in Subnets)
        {
            try
            {
                MiioDiscovery.ExpandSubnet(subnet);
            }
            catch (FormatException ex)
            {
                throw new OptionsException(ex.Message);
            }
        }
    }

    private static RobotConfig ParseRobot(JsonObject item)
    {
        if (item["rooms"] is JsonObject map)
        {
            // A map keeps names with commas intact; joining and re-splitting
            // would break them.
            var rooms = new SortedDictionary<int, string>();
            foreach (var pair in map)
            {
                if (!int.TryParse(pair.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    || pair.Value?.ToString() is not { Length: > 0 } name)
                {
                    throw new OptionsException(
                        $"{Text(item["name"]) ?? "robot"}: rooms must look like {{\"1\": \"Kitchen\"}}, got '{pair.Key}': '{pair.Value}'");
                }

                rooms[id] = name;
            }

            return MakeRobot(
                Text(item["host"]), Text(item["token"]) ?? "", Text(item["name"]), Text(item["device_id"]),
                rooms, Text(item["connection"]), IsTrue(Text(item["reset_password"])));
        }

        return MakeRobot(
            Text(item["host"]), Text(item["token"]) ?? "", Text(item["name"]), Text(item["device_id"]),
            Text(item["rooms"]), Text(item["connection"]), IsTrue(Text(item["reset_password"])));
    }

    public static RobotConfig MakeRobot(
        string? host, string token, string? name, string? deviceId, string? rooms,
        string? connection = null, bool resetPassword = false) =>
        MakeRobot(host, token, name, deviceId, rooms is null ? null : ParseRooms(rooms, name ?? host ?? deviceId ?? "robot"),
            connection, resetPassword);

    public static RobotConfig MakeRobot(
        string? host, string token, string? name, string? deviceId, IReadOnlyDictionary<int, string>? rooms,
        string? connection = null, bool resetPassword = false)
    {
        var label = name ?? host ?? deviceId ?? "robot";
        var kind = connection?.Trim().ToLowerInvariant() switch
        {
            null or "" or "local" => RobotConnection.Local,
            "cloud" => RobotConnection.Cloud,
            _ => throw new OptionsException($"{label}: connection must be 'local' or 'cloud'"),
        };

        if (kind == RobotConnection.Cloud)
        {
            // It has no use for a token, right or wrong.
            token = "";
        }
        else if (!MiioCodec.TryParseToken(token, out _))
        {
            throw new OptionsException($"{label}: the token must be 32 hexadecimal characters");
        }

        uint? did = null;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            did = uint.TryParse(deviceId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : throw new OptionsException($"{label}: device_id must be a number");
        }

        if (kind == RobotConnection.Cloud && did is null)
        {
            throw new OptionsException(
                $"{label}: a robot with 'connection: cloud' needs its device_id. " +
                "A robot that connects without being configured is shown with its device_id on the status page and in the log");
        }

        if (string.IsNullOrWhiteSpace(host) && did is null)
        {
            throw new OptionsException($"{label}: give the robot's host, or its device_id so it can be looked for");
        }

        return new RobotConfig
        {
            Connection = kind,
            ResetPassword = resetPassword,
            Host = string.IsNullOrWhiteSpace(host) ? null : host.Trim(),
            Token = token.Trim(),
            Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            DeviceId = did,
            Rooms = rooms ?? new SortedDictionary<int, string>(),
        };
    }

    /// <summary>Parses "1=Kitchen, 2=Living room".</summary>
    public static IReadOnlyDictionary<int, string> ParseRooms(string? text, string label = "robot")
    {
        var rooms = new SortedDictionary<int, string>();
        foreach (var part in (text ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0
                || !int.TryParse(part[..equals].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || part[(equals + 1)..].Trim() is not { Length: > 0 } roomName)
            {
                throw new OptionsException($"{label}: rooms must look like '1=Kitchen, 2=Living room', got '{part}'");
            }

            rooms[id] = roomName;
        }

        return rooms;
    }

    internal static CloudListenMode? ParseListenMode(string? text, string name) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "off" or "false" => CloudListenMode.Off,
        "listen" or "true" => CloudListenMode.Listen,
        "read" => CloudListenMode.Read,
        _ => throw new OptionsException($"{name} must be 'off', 'listen' or 'read'"),
    };

    private static bool? ParseOfflineOnly(string? text, string name) => text?.ToLowerInvariant() switch
    {
        null => null,
        "true" => true,
        "false" => false,
        _ => throw new OptionsException($"{name} must be true or false"),
    };

    private static bool IsTrue(string? text) => text?.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on";

    internal static List<string> SplitList(string? text) =>
        [.. (text ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static string? Text(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim(),
        JsonValue value => value.ToJsonString(),
        _ => null,
    };

    private static int? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static int? Integer(string? text, string name)
    {
        if (text is null)
        {
            return null;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new OptionsException($"{name} must be a number");
    }

    public static LogLevel? ParseLogLevel(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "trace" => LogLevel.Trace,
        "debug" => LogLevel.Debug,
        "info" or "information" => LogLevel.Information,
        "warn" or "warning" => LogLevel.Warning,
        "error" => LogLevel.Error,
        _ => null,
    };
}
