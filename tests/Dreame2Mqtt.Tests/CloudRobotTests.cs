using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Cli;
using Dreame2Mqtt.Cloud;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Hass;
using Dreame2Mqtt.Miio;
using Dreame2Mqtt.Web;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dreame2Mqtt.Tests;

/// <summary>A robot reached through the cloud stand-in, from the pretend robot's TLS connection up to the snapshot.</summary>
public class CloudRobotTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>Polls so rarely that whatever changes within a test came by itself.</summary>
    private static readonly RobotTimings Rare = Rig.Quick with { Poll = TimeSpan.FromMinutes(5), PollActive = TimeSpan.FromMinutes(5) };

    [Fact]
    public async Task A_robot_connects_says_who_it_is_and_is_read()
    {
        await using var rig = await CloudRig.StartAsync();

        Assert.Equal(new RobotInfo(CloudRig.DeviceId, "dreame.vacuum.r2228o", "4.3.9_3407", null, null), rig.Robot.Info);
        Assert.Equal(IPAddress.Loopback, rig.Robot.Address);
        Assert.NotNull(rig.Robot.ConnectedSince);
        Assert.Equal("paused", rig.Robot.Snapshot.VacuumState);
        Assert.True(rig.Robot.Snapshot.Supports(DreameCatalog.SelfWashBaseStatus));
        Assert.False(rig.Robot.Snapshot.Supports(DreameCatalog.DetergentLeft));

        // miIO.info is not known to be answered this way, so no time is spent on it.
        Assert.Empty(rig.Simulator.RequestsOf("miIO.info"));

        var request = rig.Simulator.RequestsOf("get_properties").First();
        Assert.Equal("412345678", request["did"]!.GetValue<string>());
        Assert.Equal("userIot", request["from"]!.GetValue<string>());
        Assert.All((JsonArray)request["params"]!, p => Assert.Equal("412345678", p!["did"]!.GetValue<string>()));
    }

    [Fact]
    public async Task The_robots_own_questions_are_answered()
    {
        await using var rig = await CloudRig.StartAsync();
        await rig.Simulator.PublishAsync("query", new JsonObject
        {
            ["method"] = "_sync.gen_tmp_presigned_url", ["params"] = new JsonObject { ["indexes"] = new JsonArray(0, 1) },
        }, 77);
        await rig.Simulator.PublishAsync("query", new JsonObject
        {
            ["method"] = "_sync.gen_presigned_url", ["params"] = new JsonObject { ["suffix"] = "tar.gz" },
        }, 78);
        await rig.Simulator.PublishAsync("query", new JsonObject { ["method"] = "_sync.something_new" }, 79);
        await rig.Simulator.PublishAsync("query", new JsonObject { ["method"] = "_sync.something_new" }, 80);

        JsonObject? Result(int id) => rig.Simulator.Results.FirstOrDefault(r => r["id"]!.GetValue<int>() == id);
        await Rig.UntilAsync(() => Result(78) is not null && rig.Log.Has("_sync.something_new"));

        // The start was acknowledged with its id alone, and the clock was given.
        Assert.Contains(rig.Simulator.Results, r => r.Count == 1);
        var time = rig.Simulator.Results.First(r => r["method"]?.ToString() == "local.time")["params"]!.GetValue<long>();
        Assert.InRange(time, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);

        // The upload server is running, so the answers carry real presigned URLs,
        // each with its index, so the robot can match them to its map files.
        var urls = (JsonArray)Result(77)!["result"]!["urls"]!;
        Assert.Equal(2, urls.Count);
        foreach (var (entry, index) in urls.Zip([0, 1]))
        {
            var url = (JsonObject)entry!;
            Assert.True(url["ok"]!.GetValue<bool>());
            Assert.Equal(index, url["index"]!.GetValue<int>());
            Assert.Equal("PUT", url["method"]!.GetValue<string>());
            Assert.Equal($"ali_dreame/SIM00001/412345678/{index}", url["obj_name"]!.GetValue<string>());
            Assert.Contains("Expires=", url["url"]!.GetValue<string>());
        }

        var pack = (JsonObject)Result(78)!["result"]!["tar.gz"]!;
        Assert.True(pack["ok"]!.GetValue<bool>());
        Assert.EndsWith(".tar.gz", pack["obj_name"]!.GetValue<string>());
        Assert.DoesNotContain("index", pack);

        await Task.Delay(100);
        Assert.Null(Result(79));
        Assert.Single(rig.Log.Lines, l => l.Level == LogLevel.Information && l.Line.Contains("_sync.something_new", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_upload_server_stores_map_files()
    {
        await using var rig = await CloudRig.StartAsync();
        var http = rig.Service.Describe()["upload_http_port"]!.GetValue<int>();
        var https = rig.Service.Describe()["upload_port"]!.GetValue<int>();
        Assert.NotEqual(0, http);
        Assert.NotEqual(0, https);

        // The robot probes the URL first; a 405 would make it give up.
        using (var probe = new HttpClient())
        {
            var head = await probe.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"http://127.0.0.1:{http}/iot/tmp/000000/ali_dreame/SIM00001/412345678/0"));
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        }

        using (var client = new HttpClient())
        {
            var put = await client.PutAsync(
                $"http://127.0.0.1:{http}/iot/tmp/000000/ali_dreame/SIM00001/412345678/0?Expires=1&OSSAccessKeyId=local&Signature=local",
                new ByteArrayContent("map-frame-0"u8.ToArray()));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        }

        var stored = Path.Combine(rig.DataDir, "uploads", "iot", "tmp", "000000", "ali_dreame", "SIM00001", "412345678", "0");
        await Rig.UntilAsync(() => File.Exists(stored));
        Assert.Equal("map-frame-0", await File.ReadAllTextAsync(stored));

        // HTTPS works with the same certificate the broker uses.
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, chain, _) =>
                certificate is not null && chain is not null && TestChain.Shared.Accepts(certificate, chain),
        };
        using var secure = new HttpClient(handler);
        var securePut = await secure.PutAsync(
            $"https://127.0.0.1:{https}/iot/tmp/000000/ali_dreame/SIM00001/412345678/1",
            new ByteArrayContent("map-frame-1"u8.ToArray()));
        Assert.Equal(HttpStatusCode.OK, securePut.StatusCode);
        var storedSecure = Path.Combine(rig.DataDir, "uploads", "iot", "tmp", "000000", "ali_dreame", "SIM00001", "412345678", "1");
        await Rig.UntilAsync(() => File.Exists(storedSecure));
        Assert.Equal("map-frame-1", await File.ReadAllTextAsync(storedSecure));
    }

    [Fact]
    public async Task A_truncated_upload_keeps_the_last_good_file()
    {
        await using var rig = await CloudRig.StartAsync();
        var http = rig.Service.Describe()["upload_http_port"]!.GetValue<int>();
        var path = "/iot/tmp/000000/ali_dreame/SIM00001/412345678/7";
        var stored = Path.Combine(rig.DataDir, "uploads", "iot", "tmp", "000000", "ali_dreame", "SIM00001", "412345678", "7");

        using (var client = new HttpClient())
        {
            var put = await client.PutAsync($"http://127.0.0.1:{http}{path}", new ByteArrayContent("complete"u8.ToArray()));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        }

        await Rig.UntilAsync(() => File.Exists(stored));
        Assert.Equal("complete", await File.ReadAllTextAsync(stored));

        // Half a file, then the connection closes: the old file stays.
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, http);
            await using var stream = tcp.GetStream();
            var head = Encoding.ASCII.GetBytes($"PUT {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 10\r\n\r\nshort");
            await stream.WriteAsync(head);
            await stream.FlushAsync();
        }

        await Task.Delay(300);
        Assert.Equal("complete", await File.ReadAllTextAsync(stored));
        Assert.False(File.Exists(stored + ".part"));
    }

    [Fact]
    public async Task Disabled_upload_listeners_give_no_urls()
    {
        var log = new RecordingLogger();
        var dataDir = Directory.CreateTempSubdirectory("d2m-no-upload-").FullName;
        try
        {
            var service = new CloudService(
                new CloudSettings(
                    new CloudBrokerOptions { Bind = IPAddress.Loopback, Port = 0 },
                    TestChain.Shared.CertificatePath, TestChain.Shared.KeyPath, dataDir,
                    new CloudUploadOptions { Bind = IPAddress.Loopback, Port = -1, HttpPort = -1 }),
                log);
            service.Add(new RobotConfig { Connection = RobotConnection.Cloud, DeviceId = 412345678, Name = "Upstairs" });
            Assert.True(service.TryStart());
            await using var simulator = new CloudSimulator(CloudRig.Client(service.Port!.Value));
            simulator.Start();
            await Rig.UntilAsync(() => simulator.IsConnected, 10000);
            await simulator.PublishAsync("query", new JsonObject
            {
                ["method"] = "_sync.gen_tmp_presigned_url", ["params"] = new JsonObject { ["indexes"] = new JsonArray(0) },
            }, 77);
            await Rig.UntilAsync(() => simulator.Results.Any(r => r["id"]!.GetValue<int>() == 77), 5000);
            var entry = (JsonObject)((JsonArray)simulator.Results.First(r => r["id"]!.GetValue<int>() == 77)["result"]!["urls"]!)[0]!;
            Assert.False(entry["ok"]!.GetValue<bool>());
            await service.DisposeAsync();
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    [Fact]
    public async Task A_Gen_2_is_read_with_its_task_list_and_CleanGenius()
    {
        await using var rig = await CloudRig.StartAsync(arrange: simulator => simulator.AsGen2());

        Assert.Equal("dreame.vacuum.r2469a", rig.Robot.Info!.Model);
        Assert.Equal("4.3.9_1642", rig.Robot.Info.Firmware);
        Assert.Equal((true, "22:00", "08:00"), rig.Robot.Snapshot.Dnd);
        Assert.Equal("routine_cleaning", rig.Robot.Snapshot.CleanGenius);

        // The Gen 2 reports the dock's supplies as numbers; the bridge names them.
        Assert.Equal("ok", DreameSnapshot.Name(DreameSnapshot.CleanWaterTankStatus, rig.Robot.Snapshot.Int(DreameCatalog.CleanWaterTankStatus)!.Value));
        Assert.True(rig.Robot.Snapshot.Supports(DreameCatalog.DndTask));
        Assert.True(rig.Robot.Snapshot.Supports(DreameCatalog.Dnd));
    }

    [Fact]
    public async Task Do_not_disturb_writes_the_first_task_only()
    {
        await using var rig = await CloudRig.StartAsync(arrange: simulator => simulator.AsGen2());
        rig.Simulator.Set(DreameCatalog.DndTask.Siid, DreameCatalog.DndTask.Piid,
            JsonValue.Create("[{\"id\":1,\"wk\":127,\"ss\":0,\"en\":true,\"st\":\"22:00\",\"et\":\"08:00\"},{\"id\":2,\"wk\":62,\"en\":false,\"st\":\"23:00\",\"et\":\"06:00\"}]"));
        await Rig.UntilAsync(() => rig.Simulator.Properties[(5, 4)]!.GetValue<string>().Contains("\"id\":2"));

        await rig.Robot.SetDndAsync(false, "21:30", null, None);

        var tasks = JsonNode.Parse(rig.Simulator.Properties[(5, 4)]!.GetValue<string>())!.AsArray();
        Assert.Equal(2, tasks.Count);
        Assert.False(tasks[0]!["en"]!.GetValue<bool>());
        Assert.Equal("21:30", tasks[0]!["st"]!.GetValue<string>());
        Assert.Equal("08:00", tasks[0]!["et"]!.GetValue<string>());
        Assert.Equal("23:00", tasks[1]!["st"]!.GetValue<string>());
        Assert.Equal((false, "21:30", "08:00"), rig.Robot.Snapshot.Dnd);
    }

    [Fact]
    public async Task A_single_switch_setting_report_keeps_the_others()
    {
        await using var rig = await CloudRig.StartAsync(arrange: simulator => simulator.AsGen2());

        await rig.Robot.SetCleanGeniusAsync("deep_cleaning", None);
        Assert.Equal("deep_cleaning", rig.Robot.Snapshot.CleanGenius);

        // A report of some other entry alone must not make CleanGenius unknown.
        rig.Simulator.Set(DreameCatalog.AutoSwitchSettings.Siid, DreameCatalog.AutoSwitchSettings.Piid,
            JsonValue.Create("{\"k\":\"AI\",\"v\":0}"));
        await Rig.UntilAsync(() => rig.Robot.Snapshot.SwitchSetting("AI") == 0, 2000);
        Assert.Equal("deep_cleaning", rig.Robot.Snapshot.CleanGenius);
        Assert.Equal(0, rig.Robot.Snapshot.SwitchSetting("AI"));
    }

    [Fact]
    public async Task Choosing_a_mode_turns_CleanGenius_off_first()
    {
        await using var rig = await CloudRig.StartAsync(arrange: simulator => simulator.AsGen2());

        await rig.Robot.SetCleaningModeAsync("mopping", None);

        // The 4.50 write comes before the 4.23 write.
        var order = rig.Simulator.RequestsOf("set_properties")
            .SelectMany(r => (JsonArray)r["params"]!)
            .Select(p => (p!["siid"]!.GetValue<int>(), p!["piid"]!.GetValue<int>()))
            .ToList();
        Assert.True(order.IndexOf((4, 50)) >= 0 && order.IndexOf((4, 50)) < order.IndexOf((4, 23)));
        Assert.Equal(1, rig.Simulator.Properties[(4, 23)]!.GetValue<int>() & 0x03);
        Assert.Equal("off", rig.Robot.Snapshot.CleanGenius);
    }

    [Fact]
    public async Task Settings_and_actions_reach_the_robot_and_are_checked()
    {
        await using var rig = await CloudRig.StartAsync();

        await rig.Robot.SetSuctionLevelAsync("quiet", None);
        Assert.Equal(0, rig.Simulator.Properties[(4, 4)]!.GetValue<int>());
        Assert.Equal("quiet", rig.Robot.Snapshot.SuctionLevel);

        await rig.Robot.CleanSegmentsAsync([3], 1, null, null, None);
        var action = (JsonObject)rig.Simulator.RequestsOf("action").Last()["params"]!;
        Assert.Equal("412345678", action["did"]!.GetValue<string>());
        Assert.Equal(4, action["siid"]!.GetValue<int>());
        Assert.Equal(DreameTask.SegmentCleaning, action["in"]![0]!["value"]!.GetValue<int>());
        await Rig.UntilAsync(() => rig.Robot.Snapshot.VacuumState == "cleaning");

        rig.Simulator.ActionCode = -5;
        Assert.Contains("code -5", (await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.LocateAsync(None))).Message);
        await Assert.ThrowsAsync<MiioDeviceErrorException>(() => rig.Robot.RawAsync("no_such_method", null, None));
    }

    [Fact]
    public async Task What_the_robot_reports_shows_at_once()
    {
        await using var rig = await CloudRig.StartAsync(timings: Rare);
        var reads = rig.Simulator.RequestsOf("get_properties").Count();

        rig.Simulator.Set(3, 1, 41);
        await Rig.UntilAsync(() => rig.Robot.Snapshot.Int(DreameCatalog.BatteryLevel) == 41, 2000);

        // A property it did not have when it was first looked at.
        Assert.False(rig.Robot.Snapshot.Supports(DreameCatalog.DetergentLeft));
        rig.Simulator.Set(DreameCatalog.DetergentLeft.Siid, DreameCatalog.DetergentLeft.Piid, 60);
        await Rig.UntilAsync(() => rig.Robot.Snapshot.Int(DreameCatalog.DetergentLeft) == 60, 2000);
        Assert.True(rig.Robot.Snapshot.Supports(DreameCatalog.DetergentLeft));

        Assert.NotNull(rig.Robot.LastPush);
        Assert.Equal(reads, rig.Simulator.RequestsOf("get_properties").Count());
    }

    [Fact]
    public async Task Map_data_and_reports_without_a_value_are_left_alone()
    {
        await using var rig = await CloudRig.StartAsync(timings: Rare);

        await rig.Simulator.PublishAsync("status", new JsonObject
        {
            ["method"] = "properties_changed",
            ["params"] = new JsonArray(
                new JsonObject { ["did"] = "412345678", ["siid"] = 6, ["piid"] = 1, ["value"] = new string('A', 60_000) },
                new JsonObject { ["did"] = "412345678", ["siid"] = 2, ["piid"] = 1 },
                new JsonObject { ["did"] = "412345678", ["siid"] = 3, ["piid"] = 1, ["value"] = 12 }),
        });
        await Rig.UntilAsync(() => rig.Robot.Snapshot.Int(DreameCatalog.BatteryLevel) == 12, 2000);

        Assert.False(rig.Robot.Snapshot.Values.ContainsKey((6, 1)));
        Assert.Equal(3, rig.Robot.Snapshot.State);
    }

    [Fact]
    public async Task A_push_before_the_first_probe_does_not_publish_a_partial_state()
    {
        // A stored robot already has a supported list; a push arriving before
        // the first probe used to publish a nearly empty snapshot as retained
        // state. Now it waits for the probe.
        var log = new RecordingLogger();
        var dataDir = Directory.CreateTempSubdirectory("d2m-push-").FullName;
        try
        {
            var config = new RobotConfig { Connection = RobotConnection.Cloud, DeviceId = 412345678, Name = "Upstairs" };
            var service = CloudRig.NewService(dataDir, log);
            var link = service.Add(config);
            var robot = new DreameRobot(config, link, log, Rare);
            robot.Restore(new RobotInfo(412345678, "dreame.vacuum.r2469a", "4.3.9_1642", null, null), [(2, 1), (3, 1), (4, 4)]);
            Assert.True(service.TryStart());
            var simulator = new CloudSimulator(CloudRig.Client(service.Port!.Value));
            simulator.Start();

            // Push before the poll loop has probed: the value is kept, but no
            // partial snapshot is published.
            simulator.Set(DreameCatalog.BatteryLevel.Siid, DreameCatalog.BatteryLevel.Piid, 55);
            await Task.Delay(200);
            Assert.Null(robot.Snapshot.Int(DreameCatalog.BatteryLevel));

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var polling = robot.RunAsync(stop.Token);
            await Rig.UntilAsync(() => robot.Online, 10000);
            Assert.Equal(55, robot.Snapshot.Int(DreameCatalog.BatteryLevel));
            stop.Cancel();
            await polling;
            await service.DisposeAsync();
            await simulator.DisposeAsync();
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    [Fact]
    public async Task Two_cloud_robots_keep_their_own_passwords()
    {
        // Two robots on one stand-in: each keeps its own first password, and a
        // password of one is refused for the other.
        var log = new RecordingLogger();
        var dataDir = Directory.CreateTempSubdirectory("d2m-two-").FullName;
        try
        {
            var service = CloudRig.NewService(dataDir, log);
            var upstairs = service.Add(new RobotConfig { Connection = RobotConnection.Cloud, DeviceId = 412345678, Name = "Upstairs" });
            var downstairs = service.Add(new RobotConfig { Connection = RobotConnection.Cloud, DeviceId = 987654321, Name = "Downstairs" });
            Assert.True(service.TryStart());
            var port = service.Port!.Value;

            await using var first = new CloudSimulator(CloudRig.Client(port));
            await using var second = new CloudSimulator(CloudRig.Client(port) with { DeviceId = 987654321, Password = "second-robot" });
            first.Start();
            second.Start();
            await Rig.UntilAsync(() => first.IsConnected && second.IsConnected, 10000);

            var upstairsRobot = new DreameRobot(
                new RobotConfig { Connection = RobotConnection.Cloud, DeviceId = 412345678, Name = "Upstairs" }, upstairs, log, Rig.Quick);
            var downstairsRobot = new DreameRobot(
                new RobotConfig { Connection = RobotConnection.Cloud, DeviceId = 987654321, Name = "Downstairs" }, downstairs, log, Rig.Quick);
            using var stop = new CancellationTokenSource();
            var polling = Task.WhenAll(upstairsRobot.RunAsync(stop.Token), downstairsRobot.RunAsync(stop.Token));
            await Rig.UntilAsync(() => upstairsRobot.Online && downstairsRobot.Online, 10000);
            Assert.Equal("dreame.vacuum.r2228o", upstairsRobot.Info!.Model);
            Assert.Equal("dreame.vacuum.r2228o", downstairsRobot.Info!.Model);
            await stop.CancelAsync();
            await polling;

            // A third login with the first robot's id but the second's password is refused.
            await using var intruder = new CloudSimulator(CloudRig.Client(port) with { Password = "second-robot" });
            intruder.Start();
            await Rig.UntilAsync(() => intruder.LastError is not null, 10000);
            Assert.Contains("refused", intruder.LastError, StringComparison.OrdinalIgnoreCase);
            await service.DisposeAsync();
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    [Fact]
    public async Task Polling_slows_down_while_the_robot_reports_and_picks_up_when_it_stops()
    {
        await using var rig = await CloudRig.StartAsync(
            timings: Rig.Quick with { PollWithPushes = TimeSpan.FromSeconds(30), PushesLast = TimeSpan.FromSeconds(1.2) });
        await Task.Delay(300);
        int Reads() => rig.Simulator.RequestsOf("get_properties").Count();

        // It reports its battery twice a second.
        var before = Reads();
        await Task.Delay(1500);
        Assert.InRange(Reads() - before, 0, 1);

        rig.Simulator.Reports = false;
        rig.Simulator.Set(3, 1, 55);
        await Rig.UntilAsync(() => rig.Robot.Snapshot.Int(DreameCatalog.BatteryLevel) == 55);
        before = Reads();
        await Task.Delay(1000);
        Assert.True(Reads() - before >= 4, "polling did not go back to normal");
    }

    [Fact]
    public async Task A_robot_that_drops_out_for_a_moment_is_not_reported_gone()
    {
        // The drop-out lasts 50 ms (the simulator's reconnect delay); the
        // offline threshold needs room above it, because on a busy runner
        // the gap can stretch past two 80 ms polls.
        await using var rig = await CloudRig.StartAsync(
            timings: Rig.Quick with { PollActive = TimeSpan.FromSeconds(1), OfflineAfter = 4 });
        var offline = 0;
        rig.Robot.Changed += r => offline += r.Online ? 0 : 1;

        rig.Simulator.Reconnect();
        await Rig.UntilAsync(() => rig.Simulator.Connects == 2);
        await rig.Robot.SetSuctionLevelAsync("quiet", None);
        await Task.Delay(500);

        Assert.True(rig.Robot.Online);
        Assert.Equal(0, offline);
    }

    [Fact]
    public async Task A_robot_that_stays_away_goes_offline_with_the_reason_and_comes_back()
    {
        await using var rig = await CloudRig.StartAsync();
        var port = rig.Service.Port!.Value;

        await rig.Simulator.DisposeAsync();
        await Rig.UntilAsync(() => !rig.Robot.Online);
        Assert.Contains("not connected to the bridge", rig.Robot.LastError);
        Assert.Null(rig.Robot.ConnectedSince);
        var ex = await Assert.ThrowsAsync<MiioException>(() => rig.Robot.LocateAsync(None));
        Assert.Contains("not connected to the bridge", ex.Message);

        await using var again = new CloudSimulator(CloudRig.Client(port));
        again.Start();
        await Rig.UntilAsync(() => rig.Robot.Online);
    }

    [Fact]
    public async Task A_command_without_an_answer_is_sent_once_and_a_read_twice()
    {
        await using var rig = await CloudRig.StartAsync(timings: Rare);
        var link = new CloudRobotLink(1, NullLogger.Instance);
        await Assert.ThrowsAsync<MiioException>(() => link.HandshakeAsync(None));

        rig.Simulator.Silent = true;
        var quick = new MiioCallOptions(TimeSpan.FromMilliseconds(300), 5);
        var client = rig.Link;
        var before = rig.Simulator.Requests.Count;

        var ex = await Assert.ThrowsAsync<MiioException>(() => client.ActionAsync(2, 1, null, quick, None));
        Assert.Contains("connected to the bridge but did not answer", ex.Message);
        Assert.Equal(before + 1, rig.Simulator.Requests.Count);

        await Assert.ThrowsAsync<MiioException>(() => client.SetPropertiesAsync([(4, 4, 1)], quick, None));
        Assert.Equal(before + 2, rig.Simulator.Requests.Count);

        await Assert.ThrowsAsync<MiioException>(() => client.GetPropertiesAsync([(4, 4)], quick, None));
        Assert.Equal(before + 4, rig.Simulator.Requests.Count);
    }

    [Fact]
    public async Task A_command_under_way_when_the_robot_drops_out_fails_at_once()
    {
        await using var rig = await CloudRig.StartAsync(timings: Rare);
        rig.Simulator.Silent = true;

        var command = rig.Link.ActionAsync(2, 1, null, new MiioCallOptions(TimeSpan.FromSeconds(60)), None);
        await Rig.UntilAsync(() => rig.Simulator.RequestsOf("action").Any());
        rig.Simulator.Reconnect();

        var ex = await Assert.ThrowsAsync<MiioException>(() => command.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("may or may not", ex.Message);
    }

    [Fact]
    public async Task New_firmware_is_announced_and_stored()
    {
        await using var rig = await CloudRig.StartAsync();
        var store = new RobotStore(rig.DataDir, NullLogger.Instance);
        rig.Robot.Ready += store.Save;

        rig.Simulator.Firmware = "4.3.9_4000";
        rig.Simulator.Reconnect();
        await Rig.UntilAsync(() => store.Load(rig.Robot.Config)?.Info.Firmware == "4.3.9_4000");

        // What a later run starts from, before the robot has said a word.
        var stored = store.Load(rig.Robot.Config)!;
        Assert.Equal("dreame.vacuum.r2228o", stored.Info.Model);
        Assert.Equal("127.0.0.1", stored.Host);
        Assert.Contains((2, 1), stored.Supported);
    }

    [Fact]
    public async Task The_model_is_learned_from_the_topics_when_the_robot_does_not_introduce_itself()
    {
        // The bridge restarted while the robot was running: no dev_start comes.
        var known = CloudMessages.Learn(
            new RobotIdentity(), CloudTopic.Parse("/recv/412345678/SIM00001/dreame.vacuum.r2469a/eu/")!, null);
        Assert.Equal(new RobotIdentity("dreame.vacuum.r2469a"), known);

        var info = (JsonObject)JsonNode.Parse("""{"id":1,"data":{"method":"_otc.info","params":{"fw_ver":"4.3.9_1642","mac":"AA:BB:CC:00:00:02"}}}""")!;
        known = CloudMessages.Learn(known, CloudTopic.Parse("/status/412345678/SIM00001/dreame.vacuum.r2469a/eu/")!, info);
        Assert.Equal(new RobotIdentity("dreame.vacuum.r2469a", "4.3.9_1642", "AA:BB:CC:00:00:02"), known);

        // Live (2026-12-27): _otc.info keeps "method" at the top level, and
        // "params" one level down inside data. The firmware must still be learned.
        var live = (JsonObject)JsonNode.Parse(
            """{"id":0,"did":987654321,"data":{"partner_id":"","params":{"hw_ver":"Linux","fw_ver":"4.3.9_1642","model":"dreame.vacuum.r2469a"}},"method":"_otc.info"}""")!;
        known = CloudMessages.Learn(
            new RobotIdentity(), CloudTopic.Parse("/status/987654321/AB123456/dreame.vacuum.r2469a/us/")!, live);
        Assert.Equal("dreame.vacuum.r2469a", known.Model);
        Assert.Equal("4.3.9_1642", known.Firmware);

        // And dev_start (method and "ver" inside data) teaches model and firmware at once.
        var start = (JsonObject)JsonNode.Parse(
            """{"id":0,"did":987654321,"data":{"method":"dev_start","params":{"ver":"4.3.9_1642","model":"dreame.vacuum.r2469a","uid":"AB123456"}}}""")!;
        known = CloudMessages.Learn(
            new RobotIdentity(), CloudTopic.Parse("/pair/987654321/AB123456/dreame.vacuum.r2469a/")!, start);
        Assert.Equal(new RobotIdentity("dreame.vacuum.r2469a", "4.3.9_1642"), known);

        Assert.Null(CloudTopic.Parse("/status/412345678/SIM00001/<script>/eu/")!.Model);
        Assert.Null(CloudTopic.Parse("status/1"));
        await Task.CompletedTask;
    }

    // ---- Who may connect -------------------------------------------------------

    [Fact]
    public async Task The_first_password_is_kept_and_another_one_refused_also_after_a_restart()
    {
        await using var rig = await CloudRig.StartAsync();
        var port = rig.Service.Port!.Value;

        var (stranger, code) = await RawClient.LogInAsync(port, password: "somebody-else-99");
        await stranger.DisposeAsync();
        Assert.Equal(5, code);
        Assert.True(rig.Simulator.IsConnected);
        Assert.Contains(rig.Log.Lines, l => l.Level == LogLevel.Warning && l.Line.Contains("reset_password", StringComparison.Ordinal));

        var file = Path.Combine(rig.DataDir, "cloud-login-412345678.json");
        Assert.DoesNotContain("simulated-robot1", File.ReadAllText(file));
        Assert.DoesNotContain(rig.Log.Lines, l => l.Line.Contains("simulated-robot1", StringComparison.Ordinal) || l.Line.Contains("somebody-else-99", StringComparison.Ordinal));

        // Another run of the bridge, with the same data folder.
        var config = rig.Robot.Config;
        await using (var second = CloudRig.NewService(rig.DataDir, NullLogger.Instance))
        {
            second.Add(config);
            Assert.True(second.TryStart());
            Assert.Equal(5, await CodeAsync(second, "somebody-else-99"));
            Assert.Equal(5, await CodeAsync(second, null));
            Assert.Equal(0, await CodeAsync(second, "simulated-robot1"));
        }

        await using (var third = CloudRig.NewService(rig.DataDir, NullLogger.Instance))
        {
            third.Add(config with { ResetPassword = true });
            Assert.True(third.TryStart());
            Assert.Equal(0, await CodeAsync(third, "somebody-else-99"));
            Assert.Equal(5, await CodeAsync(third, "simulated-robot1"));
        }

        // A damaged file lets nobody in.
        File.WriteAllText(file, "{");
        await using var fourth = CloudRig.NewService(rig.DataDir, NullLogger.Instance);
        fourth.Add(config);
        Assert.True(fourth.TryStart());
        Assert.Equal(5, await CodeAsync(fourth, "somebody-else-99"));
    }

    private static async Task<int> CodeAsync(CloudService service, string? password)
    {
        var (client, code) = await RawClient.LogInAsync(service.Port!.Value, password: password);
        await client.DisposeAsync();
        return code;
    }

    [Theory]
    [InlineData("192.168.1.20", 5)]
    [InlineData("192.168.1.20, 127.0.0.1", 0)]
    [InlineData("localhost", 0)]
    public async Task A_robot_with_a_host_may_only_connect_from_there(string host, int expected)
    {
        var folder = Directory.CreateTempSubdirectory("d2m-cloud-");
        await using (var service = CloudRig.NewService(folder.FullName, NullLogger.Instance))
        {
            service.Add(new RobotConfig { Connection = RobotConnection.Cloud, DeviceId = CloudRig.DeviceId, Host = host });
            Assert.True(service.TryStart());
            Assert.Equal(expected, await CodeAsync(service, "0123456789abcdef"));
        }

        folder.Delete(true);
    }

    [Fact]
    public async Task A_robot_that_is_not_configured_is_listed_and_left_alone()
    {
        await using var rig = await CloudRig.StartAsync();
        await using var other = new CloudSimulator(CloudRig.Client(rig.Service.Port!.Value) with { DeviceId = 498765432, Uid = "SIM00002" })
        {
            Model = "dreame.vacuum.r2469a", Firmware = "4.3.9_1642",
        };
        other.Start();
        await Rig.UntilAsync(() => rig.Service.Unknown.Any(r => r.Identity.Firmware is not null));
        await Task.Delay(300);

        var unknown = Assert.Single(rig.Service.Unknown);
        Assert.Equal(("498765432", true), (unknown.Did, unknown.Connected));
        Assert.Equal(new RobotIdentity("dreame.vacuum.r2469a", "4.3.9_1642"), unknown.Identity);
        Assert.True(rig.Log.Has("{ device_id: 498765432, connection: cloud }"));

        // It gets the answers it waits for, and nothing to do.
        Assert.NotEmpty(other.Results);
        Assert.Empty(other.Requests);
        Assert.False(File.Exists(Path.Combine(rig.DataDir, "cloud-login-498765432.json")));

        var shown = rig.Service.Describe()["unknown_robots"]![0]!;
        Assert.Equal("dreame.vacuum.r2469a", shown["model"]!.ToString());
        Assert.Contains("connection: cloud", shown["settings"]!.ToString());
    }

    [Fact]
    public async Task A_robot_speaks_only_for_itself()
    {
        await using var rig = await CloudRig.StartAsync(timings: Rare);
        var (client, _) = await RawClient.LogInAsync(rig.Service.Port!.Value, "device_498765432");
        await using var __ = client;

        await client.SendAsync(0x30, [.. RawClient.Text("/status/412345678/SIM00001/dreame.vacuum.r2228o/eu/"),
            .. """{"data":{"method":"properties_changed","params":[{"siid":3,"piid":1,"value":1}]}}"""u8]);
        await Rig.UntilAsync(() => rig.Log.Has("not its own"));

        Assert.NotEqual(1, rig.Robot.Snapshot.Int(DreameCatalog.BatteryLevel));
    }

    // ---- Together with everything else -----------------------------------------

    [Fact]
    public async Task Without_certificate_files_only_the_cloud_robot_suffers()
    {
        var log = new RecordingLogger();
        var config = new RobotConfig { Connection = RobotConnection.Cloud, DeviceId = CloudRig.DeviceId };
        var folder = Directory.CreateTempSubdirectory("d2m-cloud-");
        var missing = Path.Combine(folder.FullName, "certificate.pem");
        await using var service = new CloudService(
            new CloudSettings(new CloudBrokerOptions { Bind = IPAddress.Loopback, Port = 0 }, missing, TestChain.Shared.KeyPath, folder.FullName), log);
        var cloudRobot = new DreameRobot(config, service.Add(config), log, Rig.Quick);
        await using var local = await Rig.StartAsync(connect: false);

        using var stop = new CancellationTokenSource();
        Task[] running = [service.RunAsync(stop.Token), cloudRobot.RunAsync(stop.Token), local.Robot.RunAsync(stop.Token)];
        await Rig.UntilAsync(() => local.Robot.Online && cloudRobot.LastError?.Contains(missing, StringComparison.Ordinal) == true);

        Assert.False(cloudRobot.Online);
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Line.Contains($"there is no file {missing}", StringComparison.Ordinal));
        Assert.Contains(missing, service.Describe()["problem"]!.ToString());

        // The files turn up: the next try takes them.
        File.Copy(TestChain.Shared.CertificatePath, missing);
        Assert.True(service.TryStart());
        Assert.Null(service.Problem);
        await using (var simulator = new CloudSimulator(CloudRig.Client(service.Port!.Value)))
        {
            simulator.Start();
            await Rig.UntilAsync(() => cloudRobot.Online, 10000);
        }

        await stop.CancelAsync();
        await Task.WhenAll(running);
        folder.Delete(true);
    }

    [Fact]
    public async Task A_local_and_a_cloud_robot_share_one_home_assistant()
    {
        await using var cloud = await CloudRig.StartAsync(s => s.Set(3, 1, 80), config: new RobotConfig
        {
            Connection = RobotConnection.Cloud, DeviceId = CloudRig.DeviceId, Name = "Upstairs",
        });
        await using var simulator = new MiioSimulator(MiioClientTests.Token, deviceId: 498765432);
        await using var client = MiioClientTests.ClientFor(simulator);
        var local = new DreameRobot(
            new RobotConfig { Host = "127.0.0.1", Token = new string('0', 32), Name = "Downstairs" }, client, NullLogger.Instance, Rig.Quick);
        await local.ConnectAsync(None);

        var mqtt = new FakeMqtt();
        var bridge = new HassBridge(mqtt, NullLogger.Instance, "dreame2mqtt", "homeassistant", "1.2.3");
        bridge.Add(cloud.Robot);
        bridge.Add(local);
        await bridge.AnnounceAllAsync(None);

        Assert.Equal("cloud", mqtt.LastJson("dreame2mqtt/412345678/attributes")["connection"]!.ToString());
        Assert.Equal("local", mqtt.LastJson("dreame2mqtt/498765432/attributes")["connection"]!.ToString());
        var one = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!.AsObject();
        var two = mqtt.LastJson("homeassistant/device/dreame2mqtt_498765432/config")["components"]!.AsObject();
        // Same entities, except the cloud robot's map camera and data sensors.
        Assert.Equal(two.Select(c => c.Key), one.Where(c => c.Key is not ("map" or "map_data" or "last_clean")).Select(c => c.Key));
        Assert.Equal("camera", one["map"]!["platform"]!.ToString());
        Assert.Equal("sensor", one["map_data"]!["platform"]!.ToString());
        Assert.Equal("sensor", one["last_clean"]!["platform"]!.ToString());

        // Each command goes to its own robot.
        await bridge.HandleMessageAsync("dreame2mqtt/412345678/set/volume", "33", None);
        await bridge.HandleMessageAsync("dreame2mqtt/498765432/set/volume", "44", None);
        Assert.Equal(33, cloud.Simulator.Properties[(7, 1)]!.GetValue<int>());
        Assert.Equal(44, simulator.Properties[(7, 1)]!.GetValue<int>());

        // A report goes out to Home Assistant without anybody asking.
        using var stop = new CancellationTokenSource();
        var publishing = bridge.RunAsync(stop.Token);
        cloud.Simulator.Set(3, 1, 79);
        await Rig.UntilAsync(() => mqtt.LastJson("dreame2mqtt/412345678/state")["battery"]!.GetValue<int>() == 79);
        await stop.CancelAsync();
        await publishing;

        var described = HttpServer.Describe(cloud.Robot);
        Assert.Equal("cloud", described["connection"]!.ToString());
        Assert.NotNull(described["connected_since"]);
        Assert.NotNull(described["last_push"]);
        Assert.Equal("local", HttpServer.Describe(local)["connection"]!.ToString());
        Assert.Null(HttpServer.Describe(local)["last_push"]);
    }

    // ---- Listening only ---------------------------------------------------------

    private static async Task<(CloudSimulator Robot, List<JsonObject> Lines, string Console)> ListenAsync(bool read)
    {
        var console = new StringWriter();
        var file = new StringWriter();
        using var certificate = CloudCertificate.Load(TestChain.Shared.CertificatePath, TestChain.Shared.KeyPath);
        CloudSimulator simulator;
        await using (var broker = new CloudBroker(
            new CloudBrokerOptions { Bind = IPAddress.Loopback, Port = 0 }, certificate,
            new CloudListener(console, file, read, TimeSpan.FromMilliseconds(50)), NullLogger.Instance))
        {
            simulator = new CloudSimulator(CloudRig.Client(broker.Port));
            simulator.Start();
            await Rig.UntilAsync(() => simulator.Results.Count >= 2);
            await simulator.PublishAsync("status", new JsonObject
            {
                ["method"] = "properties_changed",
                ["params"] = new JsonArray(new JsonObject { ["siid"] = 6, ["piid"] = 1, ["value"] = new string('M', 40_000), ["token"] = "sesame" }),
            });
            var (stranger, _) = await RawClient.LogInAsync(broker.Port, "somebody");
            await stranger.DisposeAsync();
            await Task.Delay(500);
            await simulator.DisposeAsync();
        }

        var lines = file.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
        return (simulator, lines, console.ToString());
    }

    [Fact]
    public async Task Listening_writes_everything_down_and_sends_no_command()
    {
        var (robot, lines, console) = await ListenAsync(read: false);

        Assert.Empty(robot.Requests);
        Assert.DoesNotContain(lines, l => l["event"]!.ToString().Contains("sent") && l["topic"]!.ToString().StartsWith("/ctrl/", StringComparison.Ordinal));

        string[] Topics(string happened) => [.. lines.Where(l => l["event"]!.ToString() == happened).Select(l => l["topic"]!.ToString())];
        Assert.Equal(["/ctrl/412345678/", "/result/412345678/"], Topics("subscribe"));
        Assert.Contains("/w/412345678/", Topics("publish"));
        Assert.Contains("/pair/412345678/SIM00001/dreame.vacuum.r2228o/", Topics("publish"));
        Assert.All(Topics("sent"), t => Assert.Equal("/result/412345678/", t));
        Assert.Contains(lines, l => l["event"]!.ToString() == "connect" && l["server_name"]!.ToString() == "10000.mt.eu.iot.dreame.tech");
        Assert.Contains(lines, l => l["event"]!.ToString() == "refused" && l["client"]!.ToString() == "somebody");

        var frame = lines.Single(l => l["size"]?.GetValue<int>() > 40_000);
        Assert.True(frame.ToJsonString().Length < 1000);
        Assert.DoesNotContain("sesame", frame.ToJsonString());
        Assert.DoesNotContain("simulated-robot1", console + string.Join('\n', lines.Select(l => l.ToJsonString())));
        Assert.Contains("dev_start", console);
    }

    [Fact]
    public async Task Listening_with_read_only_reads()
    {
        var (robot, lines, _) = await ListenAsync(read: true);

        var request = Assert.Single(robot.Requests);
        Assert.Equal("get_properties", request["method"]!.ToString());
        Assert.Contains(lines, l => l["event"]!.ToString() == "publish" && l["topic"]!.ToString().StartsWith("/recv/", StringComparison.Ordinal));
    }
}
