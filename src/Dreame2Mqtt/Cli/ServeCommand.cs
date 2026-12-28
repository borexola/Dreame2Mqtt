using System.Net;
using Dreame2Mqtt.Cloud;
using Dreame2Mqtt.Core;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Hass;
using Dreame2Mqtt.Miio;
using Dreame2Mqtt.Web;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cli;

/// <summary>The bridge itself: robots on one side, the MQTT broker on the other.</summary>
public static class ServeCommand
{
    public static async Task<int> RunAsync(BridgeOptions options, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var log = loggers.CreateLogger("dreame2mqtt");
        options.Validate();

        log.LogInformation(
            "dreame2mqtt {Version}: {Count} robot(s), broker {Host}:{Port}, panel on port {HttpPort}",
            AppVersion.Current, options.Robots.Count, options.MqttHost, options.MqttPort, options.HttpPort);
        var cloudRobots = options.Robots.Count(r => r.Connection == RobotConnection.Cloud);
        log.LogInformation(options.OfflineOnly
            ? cloudRobots > 0
                ? "Offline-only mode: the bridge makes no cloud calls, and the cloud stand-in serves the Dreamehome robots"
                : "Offline-only mode: direct miIO connections; the Dreamehome listener is disabled"
            : "The robots are reached on the local network only; this bridge makes no cloud calls");

        var store = new RobotStore(options.DataDir, loggers.CreateLogger("store"));
        var timings = new RobotTimings
        {
            Poll = TimeSpan.FromSeconds(options.PollSeconds),
            PollActive = TimeSpan.FromSeconds(Math.Max(2, Math.Min(5, options.PollSeconds))),
        };

        // Only when a robot needs it: without one, nothing listens on the cloud port.
        await using var cloud = cloudRobots > 0
            ? new CloudService(CloudSettingsOf(options), loggers.CreateLogger("cloud"))
            : null;

        var clients = new List<IRobotLink>();
        var robots = new List<DreameRobot>();
        foreach (var config in options.Robots)
        {
            var stored = store.Load(config);
            if (config.Connection == RobotConnection.Cloud)
            {
                IPAddress.TryParse(stored?.Host, out var last);
                var link = cloud!.Add(config, last);
                clients.Add(link);
                AddRobot(new DreameRobot(config, link, loggers.CreateLogger("robot"), timings), stored);
                continue;
            }

            var address = await ResolveAsync(config.Host ?? stored?.Host, log, cancellationToken).ConfigureAwait(false);
            MiioCodec.TryParseToken(config.Token, out var token);

            var client = new MiioClient(new IPEndPoint(address, MiioClient.Port), token, loggers.CreateLogger("miio"));
            clients.Add(client);

            var robot = new DreameRobot(
                config, client, loggers.CreateLogger("robot"), timings,
                ct => MiioDiscovery.ScanAsync(DiscoveryTargets(options.Subnets), TimeSpan.FromSeconds(3), ct));
            AddRobot(robot, stored);
        }

        void AddRobot(DreameRobot robot, StoredRobot? stored)
        {
            if (stored is not null)
            {
                robot.Restore(stored.Info, stored.Supported);
            }

            robot.Ready += store.Save;
            robots.Add(robot);
        }

        var clientId = $"dreame2mqtt-{Environment.MachineName}";
        var willTopic = $"{options.MqttPrefix}/bridge/status";
        await using var mqtt = new MqttConnection(
            loggers.CreateLogger("mqtt"), options.MqttHost!, options.MqttPort, options.MqttUser, options.MqttPassword,
            clientId, willTopic);

        var bridge = new HassBridge(mqtt, loggers.CreateLogger("hass"), options.MqttPrefix, options.DiscoveryPrefix, AppVersion.Current);
        foreach (var robot in robots)
        {
            bridge.Add(robot);
        }

        // Maps: only cloud robots upload them. The publisher draws them and
        // publishes the room names its saved map carries, so the vacuum's
        // segments come from the map once one has arrived. Created before
        // Start, so a reconnect can resend the last picture too.
        var mapPublisher = new MapPublisher(
            mqtt, loggers.CreateLogger("map"), options.MqttPrefix, options.DataDir,
            robots.Where(r => r.MapAvailable).Select(r => r.Config.DeviceId!.Value),
            options.MapScale, options.MapLabels,
            robots.Where(r => r.MapAvailable && r.Config.Rooms.Count > 0)
                .ToDictionary(r => r.Config.DeviceId!.Value, r => r.Config.Rooms));
        // Live map frames (6.1) pushed during a clean: the robot uploads
        // files only at the start and the end of a run, so these are what
        // move the robot mark while it cleans.
        foreach (var robot in robots.Where(r => r.MapAvailable))
        {
            robot.MapFrame += (r, frame) => mapPublisher.Pushed(r.Config.DeviceId!.Value, frame);
        }

        mapPublisher.RoomsChanged += (deviceId, rooms) =>
        {
            var robot = robots.FirstOrDefault(r => r.Info?.DeviceId == deviceId);
            if (robot is null)
            {
                return false;
            }

            robot.MapRooms = rooms;
            log.LogInformation("{Name}: room names from its map: {Rooms}", robot.DisplayName,
                string.Join(", ", rooms.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}")));
            robot.NoteChanged();
            return true;
        };

        mqtt.Subscribe(bridge.Subscriptions);
        mqtt.OnConnected = async ct =>
        {
            await bridge.AnnounceAllAsync(ct).ConfigureAwait(false);
            await mapPublisher.AnnounceAsync(ct).ConfigureAwait(false);
        };
        mqtt.OnMessage = bridge.HandleMessageAsync;
        mqtt.Start();

        await using var http = await HttpServer.StartAsync(options.HttpPort, robots, mqtt, loggers, cloud).ConfigureAwait(false);

        var tasks = robots.Select(robot => robot.RunAsync(cancellationToken)).ToList();
        tasks.Add(bridge.RunAsync(cancellationToken));
        tasks.Add(mapPublisher.RunAsync(cancellationToken));
        if (cloud is not null)
        {
            tasks.Add(cloud.RunAsync(cancellationToken));
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Asked to stop.
        }

        log.LogInformation("Stopping");
        using (var grace = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            try
            {
                await bridge.ShutdownAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The broker did not take the goodbye in time; its last will covers it.
            }
        }

        foreach (var client in clients)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }

        return 0;
    }

    internal static CloudSettings CloudSettingsOf(BridgeOptions options) => new(
        new CloudBrokerOptions { Port = options.CloudPort }, options.CloudCertificate, options.CloudKey, options.DataDir,
        new CloudUploadOptions
        {
            // 0 disables a listener (the upload server treats a negative port as off).
            Port = options.UploadPort == 0 ? -1 : options.UploadPort,
            HttpPort = options.UploadHttpPort == 0 ? -1 : options.UploadHttpPort,
            Host = options.UploadHost,
            Scheme = options.UploadScheme.ToLowerInvariant(),
        });

    /// <summary>
    /// Turns a configured host into an address. A robot known only by device id
    /// starts at 0.0.0.0 and is looked for on the network by the poll loop.
    /// </summary>
    internal static async Task<IPAddress> ResolveAsync(string? host, ILogger log, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return IPAddress.Any;
        }

        if (IPAddress.TryParse(host, out var address))
        {
            return address;
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, System.Net.Sockets.AddressFamily.InterNetwork, cancellationToken)
                .ConfigureAwait(false);
            if (addresses.Length > 0)
            {
                return addresses[0];
            }
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
        {
            log.LogWarning("Cannot resolve {Host}: {Message}", host, ex.Message);
        }

        return IPAddress.Any;
    }

    /// <summary>Broadcast addresses, every address of the local networks, and the configured subnets.</summary>
    internal static IReadOnlyList<IPAddress> DiscoveryTargets(IReadOnlyList<string> subnets)
    {
        var targets = new List<IPAddress>(MiioDiscovery.LocalBroadcasts());
        foreach (var (address, prefix) in MiioDiscovery.LocalNetworks())
        {
            // Access points often drop broadcasts to sleeping clients, so also
            // knock on every door of the networks this host is on, up to a /22.
            if (prefix >= 22)
            {
                targets.AddRange(MiioDiscovery.ExpandSubnet($"{address}/{prefix}"));
            }
        }

        foreach (var subnet in subnets)
        {
            targets.AddRange(MiioDiscovery.ExpandSubnet(subnet));
        }

        return [.. targets.Distinct()];
    }
}
