using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Cloud;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Hass;
using Dreame2Mqtt.Miio;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cli;

/// <summary>
/// One-shot commands for setting up and for finding out what a robot answers.
/// Everything except <c>set</c> and <c>action</c> only reads. No command ever
/// prints a token.
/// </summary>
public static class DiagnosticCommands
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // For the terminal: quotes inside strings as \" instead of \u0022.
    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> DiscoverAsync(Arguments args, BridgeOptions options, CancellationToken ct)
    {
        var wait = double.Parse(args.Value("wait") ?? "4", CultureInfo.InvariantCulture);
        var targets = ServeCommand.DiscoveryTargets([.. options.Subnets, .. args.Values("subnet")]);
        var found = await MiioDiscovery.ScanAsync(targets, TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);

        if (args.Has("json"))
        {
            var array = new JsonArray([.. found.Select(f => (JsonNode)new JsonObject
            {
                ["address"] = f.Address.ToString(),
                ["device_id"] = f.DeviceId,
                ["token_exposed"] = f.TokenExposed,
            })]);
            Console.WriteLine(array.ToJsonString(Indented));
            return 0;
        }

        Console.WriteLine($"Asked {targets.Count} addresses, {found.Count} miIO device(s) answered.");
        foreach (var device in found)
        {
            Console.WriteLine(
                $"  {device.Address,-15}  device id {device.DeviceId}" +
                (device.TokenExposed ? "  (not set up yet: it shows its token)" : ""));
        }

        if (found.Count == 0)
        {
            Console.WriteLine("A device only answers hosts on its own subnet. Run this on the robot's network,");
            Console.WriteLine("and check that the robot is switched on and connected to Wi-Fi.");
        }

        return 0;
    }

    public static async Task<int> InfoAsync(Arguments args, BridgeOptions options, ILoggerFactory loggers, CancellationToken ct)
    {
        await using var client = await OpenAsync(args, options, loggers, ct).ConfigureAwait(false);
        var identity = await client.HandshakeAsync(ct).ConfigureAwait(false);
        var info = await client.SendAsync("miIO.info", null, null, ct).ConfigureAwait(false) as JsonObject ?? [];

        Console.WriteLine($"address    {identity.Address}");
        Console.WriteLine($"device id  {identity.DeviceId}");
        Console.WriteLine($"model      {info["model"]}");
        Console.WriteLine($"firmware   {info["fw_ver"]}");
        Console.WriteLine($"hardware   {info["hw_ver"]}");
        Console.WriteLine($"mac        {info["mac"]}");
        if (info["ap"] is JsonObject ap)
        {
            Console.WriteLine($"wifi       {ap["ssid"]} (signal {ap["rssi"]})");
        }

        return 0;
    }

    /// <summary>The feasibility check: which properties does this robot answer locally, and with what.</summary>
    public static async Task<int> ProbeAsync(Arguments args, BridgeOptions options, ILoggerFactory loggers, CancellationToken ct)
    {
        await using var client = await OpenAsync(args, options, loggers, ct).ConfigureAwait(false);
        var config = new RobotConfig { Token = new string('0', 32), Host = client.Endpoint.Address.ToString() };
        var robot = new DreameRobot(config, client, loggers.CreateLogger("robot"));

        await robot.ConnectAsync(ct).ConfigureAwait(false);
        if (args.Has("all"))
        {
            await robot.ProbeAsync(ct, includeSkipped: true).ConfigureAwait(false);
        }

        var info = robot.Info!;
        var snapshot = robot.Snapshot;

        if (args.Has("json"))
        {
            Console.WriteLine(Web.HttpServer.Describe(robot).ToJsonString(Indented));
            return 0;
        }

        Console.WriteLine($"{info.Model}, firmware {info.Firmware}, device id {info.DeviceId}, at {robot.Address}");
        Console.WriteLine($"Answers {snapshot.Supported.Count} of the {DreameCatalog.Properties.Count} known properties locally.");
        Console.WriteLine();
        Console.WriteLine($"  state           {snapshot.VacuumState} ({snapshot.StateName})");
        Console.WriteLine($"  battery         {snapshot.Int(DreameCatalog.BatteryLevel)}%{(snapshot.Charging ? ", charging" : "")}");
        Console.WriteLine($"  error           {snapshot.ErrorName} (the robot reports {snapshot.RawErrorCode})");
        Console.WriteLine($"  suction         {snapshot.SuctionLevel}");
        Console.WriteLine($"  cleaning mode   {snapshot.CleaningMode}");
        Console.WriteLine($"  water level     {snapshot.WaterLevelName}");
        Console.WriteLine($"  washing dock    {(snapshot.SelfWashBase ? "yes" : "no")}");
        Console.WriteLine($"  emptying dock   {(snapshot.AutoEmptyBase ? "yes" : "no")}");
        Console.WriteLine($"  entities        {1 + Entities.All.Count(e => e.Exists(snapshot))} in Home Assistant");
        Console.WriteLine();

        foreach (var property in DreameCatalog.Properties.Where(p => snapshot.Supports(p)))
        {
            var value = snapshot.Raw(property)?.ToJsonString() ?? "null";
            if (value.Length > 100)
            {
                value = value[..100] + $"… ({value.Length} characters)";
            }

            Console.WriteLine($"  {property.Siid,3}.{property.Piid,-4} {property.Key,-34} {value}");
        }

        return 0;
    }

    public static async Task<int> GetAsync(Arguments args, BridgeOptions options, ILoggerFactory loggers, CancellationToken ct)
    {
        var ids = args.Positional.Skip(1).Select(ParseId).ToList();
        if (ids.Count == 0)
        {
            throw new ArgumentException("get needs at least one property, such as 2.1");
        }

        await using var client = await OpenAsync(args, options, loggers, ct).ConfigureAwait(false);
        foreach (var value in await client.GetPropertiesAsync(ids, null, ct).ConfigureAwait(false))
        {
            var name = DreameCatalog.Find(value.Siid, value.Piid)?.Key ?? "";
            Console.WriteLine(value.Code == 0
                ? $"{value.Siid}.{value.Piid} {name} = {value.Value?.ToJsonString() ?? "null"}"
                : $"{value.Siid}.{value.Piid} {name}: code {value.Code}");
        }

        return 0;
    }

    public static async Task<int> SetAsync(Arguments args, BridgeOptions options, ILoggerFactory loggers, CancellationToken ct)
    {
        if (args.Positional.Count != 3)
        {
            throw new ArgumentException("set needs a property and a value, such as: set 7.1 60");
        }

        var (siid, piid) = ParseId(args.Positional[1]);
        await using var client = await OpenAsync(args, options, loggers, ct).ConfigureAwait(false);
        var result = await client.SetPropertiesAsync([(siid, piid, ParseValue(args.Positional[2]))], null, ct).ConfigureAwait(false);
        var code = result.Count > 0 ? result[0].Code : -1;
        Console.WriteLine(code == 0 ? "ok" : $"refused: code {code}");
        return code == 0 ? 0 : 1;
    }

    public static async Task<int> ActionAsync(Arguments args, BridgeOptions options, ILoggerFactory loggers, CancellationToken ct)
    {
        if (args.Positional.Count < 2)
        {
            throw new ArgumentException("action needs a service and action id, such as: action 7.1");
        }

        var (siid, aiid) = ParseId(args.Positional[1]);
        var input = new List<(int, JsonNode?)>();
        foreach (var pair in args.Positional.Skip(2))
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0 || !int.TryParse(pair[..equals], NumberStyles.None, CultureInfo.InvariantCulture, out var piid))
            {
                throw new ArgumentException($"'{pair}' is not an argument such as 1=18");
            }

            input.Add((piid, ParseValue(pair[(equals + 1)..])));
        }

        await using var client = await OpenAsync(args, options, loggers, ct).ConfigureAwait(false);
        var result = await client.ActionAsync(siid, aiid, input, new MiioCallOptions(TimeSpan.FromSeconds(8), 1), ct).ConfigureAwait(false);
        Console.WriteLine(result.Ok ? "ok" : $"refused: code {result.Code}");
        foreach (var value in result.Out)
        {
            Console.WriteLine($"  out {value.Piid} = {Shorten(value.Value?.ToJsonString() ?? "null")}");
        }

        return result.Ok ? 0 : 1;
    }

    /// <summary>
    /// Asks the robot for a full map frame, the way the app does, and reports
    /// what comes back: map data in the answer itself, or only the name of a
    /// file the robot would upload to the cloud. The robot does not move.
    /// </summary>
    public static async Task<int> MapProbeAsync(Arguments args, BridgeOptions options, ILoggerFactory loggers, CancellationToken ct)
    {
        if (options.OfflineOnly)
        {
            throw new OptionsException("map-probe is disabled in offline_only mode because the robot may try to upload its map");
        }

        await using var client = await OpenAsync(args, options, loggers, ct).ConfigureAwait(false);
        var request = new JsonObject { ["req_type"] = 1, ["frame_type"] = "I", ["force_type"] = 1 };

        // First something every robot answers, so that silence on the map
        // request is known to be about the map and not about the token.
        await client.GetPropertiesAsync([DreameCatalog.State.Id], null, ct).ConfigureAwait(false);

        MiotActionResult result;
        try
        {
            result = await client.ActionAsync(
                DreameCatalog.ActionRequestMap.Siid,
                DreameCatalog.ActionRequestMap.Aiid,
                [(DreameCatalog.FrameInfo.Piid, JsonValue.Create(request.ToJsonString()))],
                new MiioCallOptions(TimeSpan.FromSeconds(10), 0),
                ct).ConfigureAwait(false);
        }
        catch (MiioException ex)
        {
            Console.WriteLine($"The map request was not answered: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"Map request: code {result.Code}");
        var inline = false;
        foreach (var value in result.Out)
        {
            var text = value.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.Value?.ToJsonString() ?? "";
            var name = DreameCatalog.Find(DreameCatalog.ActionRequestMap.Siid, value.Piid)?.Key ?? "?";
            Console.WriteLine($"  out {value.Piid} ({name}): {text.Length} characters{(text.Length is > 0 and <= 80 ? $": {text}" : "")}");
            if (value.Piid == DreameCatalog.MapData.Piid && text.Length > 15)
            {
                inline = true;
            }
        }

        Console.WriteLine(inline
            ? "The robot sent map data in the answer: a local map may be possible on this model."
            : "No map data in the answer. On this model the map only leaves the robot as a cloud upload.");
        return 0;
    }

    public static async Task<int> HealthAsync(BridgeOptions options, CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(5),
        };
        try
        {
            using var response = await http
                .GetAsync(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{options.HttpPort}/api/health"), ct)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return 1;
        }
    }

    /// <summary>
    /// The cloud stand-in without the bridge: takes connections, gives robots
    /// the answers they wait for, and writes everything down until interrupted.
    /// </summary>
    public static async Task<int> CloudListenAsync(Arguments args, BridgeOptions options, ILoggerFactory loggers, CancellationToken ct)
    {
        if (options.OfflineOnly)
        {
            throw new OptionsException("cloud-listen is disabled in offline_only mode");
        }

        var read = args.Has("read") || options.CloudListen == CloudListenMode.Read;
        var path = args.Value("out") ?? Path.Combine(options.DataDir, "cloud-listen.jsonl");
        using var certificate = CloudCertificate.Load(
            args.Value("certificate") ?? options.CloudCertificate, args.Value("key") ?? options.CloudKey);
        if (certificate.Warning is { } warning)
        {
            Console.WriteLine(warning);
        }

        var port = int.Parse(args.Value("port") ?? options.CloudPort.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        try
        {
            if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } folder)
            {
                Directory.CreateDirectory(folder);
            }

            await using var file = new StreamWriter(path, append: true);
            await using var broker = new CloudBroker(
                new CloudBrokerOptions { Port = port }, certificate, new CloudListener(Console.Out, file, read), loggers.CreateLogger("cloud"));
            Console.WriteLine(
                $"Waiting for robots on port {broker.Port}. Writing to {path}. " +
                (read ? "Each robot is asked once for a few state values; no other command is sent." : "No command is sent to any robot."));
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Interrupted, which is how this ends.
        }
        catch (SocketException ex)
        {
            Console.Error.WriteLine($"Cannot listen on port {port}: {ex.Message}");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Cannot write to {path}: {ex.Message}");
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// A pretend L10s Ultra paired with Dreamehome, until interrupted. It takes
    /// orders on its standard input: <c>set 3.1 55</c>, <c>reconnect</c>,
    /// <c>silent</c> (stops answering) and <c>talk</c>.
    /// </summary>
    private static async Task<int> SimulateCloudAsync(Arguments args, CancellationToken ct)
    {
        X509Certificate2? root = null;
        if (args.Value("ca") is { } ca)
        {
            try
            {
                root = X509Certificate2.CreateFromPem(File.ReadAllText(ca));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                throw new ArgumentException($"--ca: cannot read a certificate from {ca}: {ex.Message}");
            }
        }

        await using var simulator = new CloudSimulator(new CloudSimulatorOptions
        {
            Host = args.Value("host") ?? "127.0.0.1",
            Port = int.Parse(args.Value("port") ?? "19973", CultureInfo.InvariantCulture),
            DeviceId = uint.Parse(args.Value("device-id") ?? "412345678", CultureInfo.InvariantCulture),
            Root = root,
        });
        simulator.Start();
        Console.WriteLine(
            $"Pretend {simulator.Model} (device id {simulator.DeviceId}), connecting to the cloud stand-in. " +
            (root is null ? "It takes any certificate, unlike a real robot; see --ca. " : "") + "Ctrl+C stops it.");

        // A thread of its own: reading the console cannot be cancelled.
        var orders = new Thread(() =>
        {
            while (Console.In.ReadLine() is { } line)
            {
                try
                {
                    switch (line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries))
                    {
                        case ["set", var id, var value]:
                            var (siid, piid) = ParseId(id);
                            simulator.Set(siid, piid, ParseValue(value));
                            break;
                        case ["reconnect"]:
                            simulator.Reconnect();
                            break;
                        case ["silent"]:
                            simulator.Silent = true;
                            break;
                        case ["talk"]:
                            simulator.Silent = false;
                            break;
                        case []:
                            continue;
                        default:
                            Console.WriteLine("Orders: set <s.p> <value>, reconnect, silent, talk");
                            continue;
                    }

                    Console.WriteLine($"{DateTime.Now:HH:mm:ss} {line}: done");
                }
                catch (ArgumentException ex)
                {
                    Console.WriteLine(ex.Message);
                }
            }
        })
        {
            IsBackground = true,
        };
        orders.Start();

        string? shown = null;
        return await ShowRequestsAsync(
            simulator,
            () =>
            {
                var state = simulator.IsConnected ? "connected" : $"not connected{(simulator.LastError is { } error ? $": {error}" : "")}";
                if (state != shown)
                {
                    shown = state;
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss} {state}");
                }
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>A pretend L10s Ultra, until interrupted. The token is DREAME_TOKEN, or 32 zeros.</summary>
    public static async Task<int> SimulateAsync(Arguments args, CancellationToken ct)
    {
        if (args.Has("cloud"))
        {
            return await SimulateCloudAsync(args, ct).ConfigureAwait(false);
        }

        var tokenText = args.Value("token-file") is { } file
            ? File.ReadAllText(file)
            : Environment.GetEnvironmentVariable("DREAME_TOKEN") ?? new string('0', 32);
        if (!MiioCodec.TryParseToken(tokenText, out var token))
        {
            throw new ArgumentException("the token must be 32 hexadecimal characters");
        }

        var bind = IPAddress.Parse(args.Value("bind") ?? "127.0.0.1");
        var port = int.Parse(args.Value("port") ?? "54321", CultureInfo.InvariantCulture);
        await using var simulator = new MiioSimulator(token, port, bind: bind);
        Console.WriteLine($"Pretend {simulator.Model} (device id {simulator.DeviceId}) on {simulator.Endpoint}. Ctrl+C stops it.");

        return await ShowRequestsAsync(simulator, () => { }, ct).ConfigureAwait(false);
    }

    /// <summary>Prints what the pretend robot is told to do, until interrupted.</summary>
    private static async Task<int> ShowRequestsAsync(SimulatedRobot simulator, Action everyRound, CancellationToken ct)
    {
        try
        {
            var seen = 0;
            while (true)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                everyRound();
                foreach (var request in simulator.Requests.Skip(seen))
                {
                    seen++;
                    if (request["method"]?.ToString() is "action" or "set_properties")
                    {
                        Console.WriteLine($"{DateTime.Now:HH:mm:ss} {request["method"]} {request["params"]?.ToJsonString(Readable)}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
    }

    /// <summary>The robot from --host and --token, or from the configuration.</summary>
    private static async Task<MiioClient> OpenAsync(
        Arguments args, BridgeOptions options, ILoggerFactory loggers, CancellationToken ct)
    {
        var index = int.Parse(args.Value("robot") ?? "1", CultureInfo.InvariantCulture) - 1;
        var configured = index >= 0 && index < options.Robots.Count ? options.Robots[index] : null;

        if (configured?.Connection == RobotConnection.Cloud && !args.Has("host"))
        {
            throw new ArgumentException(
                "this robot connects to the bridge (connection: cloud) and cannot be asked from outside it. " +
                "Use the status page, or 'cloud-listen --read' while the bridge is stopped");
        }

        var host = args.Value("host") ?? configured?.Host
            ?? throw new ArgumentException("no robot address: give --host, or configure a robot");

        var tokenText = args.Value("token");
        if (args.Value("token-file") is { } file)
        {
            tokenText = File.ReadAllText(file);
        }

        tokenText ??= Environment.GetEnvironmentVariable("DREAME_TOKEN") ?? configured?.Token;
        if (!MiioCodec.TryParseToken(tokenText, out var token))
        {
            throw new ArgumentException("no usable token: give --token-file, set DREAME_TOKEN, or configure a robot");
        }

        var address = await ServeCommand.ResolveAsync(host, loggers.CreateLogger("cli"), ct).ConfigureAwait(false);
        if (address.Equals(IPAddress.Any))
        {
            throw new ArgumentException($"'{host}' is not an address this host can resolve");
        }

        return new MiioClient(new IPEndPoint(address, MiioClient.Port), token, loggers.CreateLogger("miio"));
    }

    private static (int, int) ParseId(string text)
    {
        var parts = text.Split('.');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var second)
            ? (first, second)
            : throw new ArgumentException($"'{text}' is not an id such as 2.1");
    }

    /// <summary>A number, true, false or JSON as such; anything else as a string.</summary>
    private static JsonNode? ParseValue(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    private static string Shorten(string text) => text.Length > 120 ? text[..120] + $"… ({text.Length} characters)" : text;
}
