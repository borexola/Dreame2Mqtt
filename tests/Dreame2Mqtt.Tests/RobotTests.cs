using System.Net;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Miio;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dreame2Mqtt.Tests;

/// <summary>A robot wired to a simulator on the loopback interface.</summary>
internal sealed class Rig : IAsyncDisposable
{
    public static readonly RobotTimings Quick = new()
    {
        Poll = TimeSpan.FromMilliseconds(80),
        PollActive = TimeSpan.FromMilliseconds(80),
        Slow = TimeSpan.FromMilliseconds(300),
        Bulk = TimeSpan.FromSeconds(30),
        AfterCommand = TimeSpan.FromMilliseconds(40),
        OfflineRetryMax = TimeSpan.FromMilliseconds(200),
        OfflineAfter = 2,
    };

    private Rig(MiioSimulator simulator, MiioClient client, DreameRobot robot)
    {
        Simulator = simulator;
        Client = client;
        Robot = robot;
    }

    public MiioSimulator Simulator { get; }
    public MiioClient Client { get; }
    public DreameRobot Robot { get; }

    public static async Task<Rig> StartAsync(
        Action<MiioSimulator>? arrange = null,
        IReadOnlyDictionary<int, string>? rooms = null,
        string? name = "Dreame L10s Ultra",
        bool connect = true,
        Func<CancellationToken, Task<IReadOnlyList<MiioFound>>>? discover = null)
    {
        var simulator = new MiioSimulator(MiioClientTests.Token);
        arrange?.Invoke(simulator);
        var client = MiioClientTests.ClientFor(simulator);
        var config = new RobotConfig
        {
            Host = "127.0.0.1",
            Token = Convert.ToHexStringLower(MiioClientTests.Token),
            Name = name,
            Rooms = rooms ?? new Dictionary<int, string>(),
        };
        var robot = new DreameRobot(config, client, NullLogger.Instance, Quick, discover);
        if (connect)
        {
            await robot.ConnectAsync(CancellationToken.None);
        }

        return new Rig(simulator, client, robot);
    }

    public JsonObject LastAction => (JsonObject)Simulator.RequestsOf("action").Last()["params"]!;

    public JsonObject LastSet => (JsonObject)((JsonArray)Simulator.RequestsOf("set_properties").Last()["params"]!)[0]!;

    public static async Task UntilAsync(Func<bool> condition, int milliseconds = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the expected change did not happen in time");
            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await Simulator.DisposeAsync();
    }
}

/// <summary>
/// Passes everything on, and once, right after a read that includes the suction
/// level has come back, runs <see cref="AfterRead"/> before handing over the
/// answer: the answer is then older than whatever that did.
/// </summary>
internal sealed class InterruptingClient(IRobotLink inner) : IRobotLink
{
    public Func<Task>? AfterRead { get; set; }

    public IPEndPoint Endpoint => inner.Endpoint;

    public uint? DeviceId => inner.DeviceId;

    public Task<MiioIdentity> HandshakeAsync(CancellationToken cancellationToken) => inner.HandshakeAsync(cancellationToken);

    public async Task<JsonNode?> SendAsync(
        string method, JsonNode? parameters, MiioCallOptions? options, CancellationToken cancellationToken)
    {
        var result = await inner.SendAsync(method, parameters, options, cancellationToken);
        var readsSuction = method == "get_properties" && parameters is JsonArray wanted
            && wanted.OfType<JsonObject>().Any(p => p["siid"]!.GetValue<int>() == 4 && p["piid"]!.GetValue<int>() == 4);
        if (readsSuction && AfterRead is { } callback)
        {
            AfterRead = null;
            await callback();
        }

        return result;
    }

    public void MoveTo(IPAddress address) => inner.MoveTo(address);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public class RobotTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task Connect_learns_the_model_and_which_properties_exist()
    {
        await using var rig = await Rig.StartAsync();

        Assert.Equal("dreame.vacuum.r2228o", rig.Robot.Info!.Model);
        Assert.Equal(412345678u, rig.Robot.Info.DeviceId);
        Assert.Equal(3407, rig.Robot.Info.FirmwareBuild);
        Assert.True(rig.Robot.Online);

        var snapshot = rig.Robot.Snapshot;
        Assert.True(snapshot.Supports(DreameCatalog.State));
        Assert.True(snapshot.Supports(DreameCatalog.SelfWashBaseStatus));
        Assert.True(snapshot.Supports(DreameCatalog.MainBrushLeft));
        Assert.False(snapshot.Supports(DreameCatalog.DetergentLeft));
        Assert.False(snapshot.Supports(DreameCatalog.CleaningProgress));
        Assert.Equal("paused", snapshot.VacuumState);
    }

    [Fact]
    public async Task The_probe_never_asks_for_more_than_15_properties_and_skips_map_transport()
    {
        await using var rig = await Rig.StartAsync();

        var asked = rig.Simulator.RequestsOf("get_properties").Select(r => (JsonArray)r["params"]!).ToList();

        Assert.All(asked, batch => Assert.InRange(batch.Count, 1, Miot.MaxBatch));
        Assert.DoesNotContain(asked.SelectMany(b => b), p => p!["siid"]!.GetValue<int>() == 6 && p["piid"]!.GetValue<int>() == 1);
    }

    [Fact]
    public async Task A_device_of_another_id_than_configured_is_refused()
    {
        await using var simulator = new MiioSimulator(MiioClientTests.Token);
        await using var client = MiioClientTests.ClientFor(simulator);
        var config = new RobotConfig { Host = "127.0.0.1", Token = new string('0', 32), DeviceId = 42 };
        var robot = new DreameRobot(config, client, NullLogger.Instance, Rig.Quick);

        var ex = await Assert.ThrowsAsync<MiioException>(() => robot.ConnectAsync(None));

        Assert.Contains("not the configured 42", ex.Message);
    }

    [Fact]
    public async Task The_basic_commands_call_the_right_actions()
    {
        // Idle, with no job waiting to be resumed, and a warning to clear.
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 1, 2);
            s.Set(4, 7, 0);
            s.Set(2, 2, 114);
        });

        await rig.Robot.StartAsync(None);
        Assert.Equal("2.1", rig.LastAction["did"]!.ToString());

        await rig.Robot.PauseAsync(None);
        Assert.Equal("2.2", rig.LastAction["did"]!.ToString());

        await rig.Robot.StopAsync(None);
        Assert.Equal("4.2", rig.LastAction["did"]!.ToString());

        await rig.Robot.ReturnToBaseAsync(None);
        Assert.Equal("3.1", rig.LastAction["did"]!.ToString());

        await rig.Robot.LocateAsync(None);
        Assert.Equal("7.1", rig.LastAction["did"]!.ToString());

        await rig.Robot.StartAutoEmptyAsync(None);
        Assert.Equal("15.1", rig.LastAction["did"]!.ToString());

        await rig.Robot.ClearWarningAsync(None);
        Assert.Equal("4.3", rig.LastAction["did"]!.ToString());
    }

    [Fact]
    public async Task Start_resumes_the_way_home_when_paused_while_docking()
    {
        // State paused, task "docking paused": the pretend robot's starting state.
        await using var rig = await Rig.StartAsync();

        await rig.Robot.StartAsync(None);

        Assert.Equal("3.1", rig.LastAction["did"]!.ToString());
    }

    [Fact]
    public async Task Start_resumes_paused_mapping_by_asking_for_it_again()
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 1, 3);
            s.Set(4, 7, 10);
        });

        await rig.Robot.StartAsync(None);

        Assert.Equal("4.1", rig.LastAction["did"]!.ToString());
        Assert.Equal("""[{"piid":1,"value":21}]""", rig.LastAction["in"]!.ToJsonString());
    }

    [Fact]
    public async Task Start_resumes_the_way_to_a_mop_wash()
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 1, 3);
            s.Set(4, 7, 6);
            s.Set(4, 25, 3);
        });

        await rig.Robot.StartAsync(None);

        Assert.Equal("4.4", rig.LastAction["did"]!.ToString());
        Assert.Equal("""[{"piid":10,"value":"2,1"}]""", rig.LastAction["in"]!.ToJsonString());
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    public async Task Start_resumes_the_way_home_from_any_kind_of_job(int task)
    {
        await using var rig = await Rig.StartAsync(s => s.Set(4, 7, task));

        await rig.Robot.StartAsync(None);

        Assert.Equal("3.1", rig.LastAction["did"]!.ToString());
    }

    [Fact]
    public async Task Stop_while_mapping_sends_the_robot_home()
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 1, 11);
            s.Set(4, 1, 21);
            s.Set(4, 7, 5);
        });

        await rig.Robot.StopAsync(None);

        Assert.Equal("3.1", rig.LastAction["did"]!.ToString());
    }

    [Fact]
    public async Task Stop_ends_a_paused_task_on_the_dock()
    {
        // Paused on the dock, with a task still open (the Gen 2 this
        // morning): "stop" is the plain stop action, ending the task.
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 1, 3);
            s.Set(4, 1, 14);
            s.Set(3, 2, 1);
            s.Set(4, 7, 1);
        });

        Assert.Equal("docked", rig.Robot.Snapshot.VacuumState);

        await rig.Robot.StopAsync(None);

        Assert.Equal("4.2", rig.LastAction["did"]!.ToString());
    }

    [Fact]
    public async Task Clearing_a_warning_names_its_code()
    {
        await using var rig = await Rig.StartAsync(s => s.Set(2, 2, 114));

        await rig.Robot.ClearWarningAsync(None);

        Assert.Equal("4.3", rig.LastAction["did"]!.ToString());
        Assert.Equal("""[{"piid":10,"value":"[114]"}]""", rig.LastAction["in"]!.ToJsonString());
    }

    [Fact]
    public async Task Code_68_on_a_washing_dock_does_not_hide_a_low_water_notice()
    {
        // The pretend robot reports 68, as a washing-dock robot does with its pads on.
        await using var rig = await Rig.StartAsync(s => s.Set(4, 41, 2));

        await rig.Robot.ClearWarningAsync(None);

        Assert.Equal("4.41", rig.LastSet["did"]!.ToString());
    }

    [Fact]
    public async Task A_warning_the_app_cannot_dismiss_is_not_sent()
    {
        // 47, "blocked", goes away when the robot is freed.
        await using var rig = await Rig.StartAsync(s => s.Set(2, 2, 47));
        var requests = rig.Simulator.Requests.Count;

        var ex = await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.ClearWarningAsync(None));

        Assert.Contains("blocked", ex.Message);
        Assert.Equal(requests, rig.Simulator.Requests.Count);
    }

    [Fact]
    public async Task A_low_water_notice_is_cleared_by_writing_its_property()
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 2, 0);
            s.Set(4, 41, 2);
        });
        var actions = rig.Simulator.RequestsOf("action").Count();

        await rig.Robot.ClearWarningAsync(None);

        Assert.Equal("4.41", rig.LastSet["did"]!.ToString());
        Assert.Equal(1, rig.LastSet["value"]!.GetValue<int>());
        Assert.Equal(actions, rig.Simulator.RequestsOf("action").Count());
    }

    [Fact]
    public async Task With_nothing_to_clear_no_warning_is_cleared()
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 2, 0);
            s.Set(4, 41, 1);
        });
        var requests = rig.Simulator.Requests.Count;

        await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.ClearWarningAsync(None));

        Assert.Equal(requests, rig.Simulator.Requests.Count);
    }

    [Fact]
    public async Task Old_firmware_pauses_and_resumes_a_wash_with_the_plain_actions()
    {
        await using var rig = await Rig.StartAsync(s => s.Firmware = "4.3.6_1037");

        // Not washing: the plain pause would pause a cleaning job, so it is not sent.
        var none = rig.Simulator.RequestsOf("action").Count();
        await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.DockAsync(DreameDock.PauseWashing, None));
        Assert.Equal(none, rig.Simulator.RequestsOf("action").Count());

        rig.Simulator.Set(4, 25, 1);
        await rig.Robot.ProbeAsync(None);
        await rig.Robot.DockAsync(DreameDock.PauseWashing, None);
        Assert.Equal("2.2", rig.LastAction["did"]!.ToString());

        await rig.Robot.DockAsync(DreameDock.ResumeWashing, None);
        Assert.Equal("2.1", rig.LastAction["did"]!.ToString());

        // Anything else would arrive as a bare dock action, which starts a wash.
        var before = rig.Simulator.RequestsOf("action").Count();
        await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.DockAsync(DreameDock.StartDrying, None));
        Assert.Equal(before, rig.Simulator.RequestsOf("action").Count());
    }

    [Fact]
    public async Task A_property_the_robot_chokes_on_does_not_stop_it_connecting()
    {
        // Cleaned area is among the first properties asked for.
        await using var rig = await Rig.StartAsync(s => s.PoisonProperty = (4, 3));

        Assert.True(rig.Robot.Online);
        Assert.False(rig.Robot.Snapshot.Supports(DreameCatalog.CleanedArea));
        Assert.True(rig.Robot.Snapshot.Supports(DreameCatalog.State));
        Assert.True(rig.Robot.Snapshot.Supports(DreameCatalog.BatteryLevel));
        Assert.True(rig.Robot.Snapshot.Supports(DreameCatalog.CleaningTime));
    }

    [Theory]
    [InlineData(2)] // among the state properties
    [InlineData(5)] // among the settings
    public async Task A_robot_that_drops_off_during_the_first_look_is_not_taken_as_known(int silentAfter)
    {
        // It answers the hello, who it is and the first batches, then nothing more.
        await using var rig = await Rig.StartAsync(s => s.SilentAfter = silentAfter, connect: false);

        await Assert.ThrowsAsync<MiioException>(() => rig.Robot.ConnectAsync(None));

        // Half a list of properties must not become the robot's feature list.
        Assert.Empty(rig.Robot.Snapshot.Supported);
        Assert.False(rig.Robot.Online);
    }

    [Fact]
    public async Task A_robot_that_does_not_say_what_it_is_can_still_be_used()
    {
        await using var rig = await Rig.StartAsync(s => s.NoInfo = true);

        Assert.True(rig.Robot.Online);
        Assert.Equal(412345678u, rig.Robot.Info!.DeviceId);
        Assert.Equal("unknown", rig.Robot.Info.Model);
        Assert.True(rig.Robot.Snapshot.Supports(DreameCatalog.State));
        Assert.Single(rig.Simulator.RequestsOf("miIO.info"));

        var error = await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.DockAsync(DreameDock.StopDrying, None));
        Assert.Contains("known firmware version", error.Message);
        Assert.Empty(rig.Simulator.RequestsOf("action"));

        await rig.Robot.ReturnToBaseAsync(None);
        Assert.Equal(DreameCatalog.ActionCharge.Aiid, rig.LastAction["aiid"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_an_earlier_run_learned_is_kept_when_info_is_missing_or_incomplete(bool noInfo)
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.NoInfo = noInfo;
            s.Firmware = "";
        }, connect: false);
        rig.Robot.Restore(new RobotInfo(412345678, "dreame.vacuum.r2228o", "4.3.9_3407", null, null), []);

        await rig.Robot.ConnectAsync(None);

        Assert.Equal("dreame.vacuum.r2228o", rig.Robot.Info!.Model);
        Assert.Equal(3407, rig.Robot.Info.FirmwareBuild);
    }

    [Theory]
    [InlineData(1)]   // from the start
    [InlineData(5)]   // once the state properties are read
    public async Task A_robot_that_is_still_starting_up_is_not_taken_as_known(int busyFrom)
    {
        // It answers the hello and says who it is, but refuses every read from here on.
        await using var rig = await Rig.StartAsync(s => s.BusyOn = n => n >= busyFrom, connect: false);

        await Assert.ThrowsAnyAsync<MiioException>(() => rig.Robot.ConnectAsync(None));

        Assert.Empty(rig.Robot.Snapshot.Supported);
        Assert.False(rig.Robot.Online);
    }

    [Fact]
    public async Task A_robot_that_was_busy_for_a_moment_keeps_all_its_features()
    {
        await using var healthy = await Rig.StartAsync();
        await using var rig = await Rig.StartAsync(s => s.BusyOn = n => n is >= 5 and <= 60);

        Assert.Equal(healthy.Robot.Snapshot.Supported.Order(), rig.Robot.Snapshot.Supported.Order());
    }

    [Fact]
    public async Task Stop_ends_a_job_that_is_waiting_while_the_mops_dry()
    {
        // Drying on the dock (state 8, base status 2) in the middle of a room job (task 8, paused).
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 1, 8);
            s.Set(4, 25, 2);
            s.Set(3, 2, 1);
            s.Set(4, 7, 8);
        });

        await rig.Robot.StopAsync(None);

        Assert.Equal("4.2", rig.LastAction["did"]!.ToString());
    }

    [Fact]
    public async Task Pause_while_the_dock_adds_water_pauses_the_wash()
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 1, 6);
            s.Set(4, 25, 5);
        });

        await rig.Robot.PauseAsync(None);

        Assert.Equal("4.4", rig.LastAction["did"]!.ToString());
        Assert.Equal("""[{"piid":10,"value":"1,0"}]""", rig.LastAction["in"]!.ToJsonString());
    }

    [Fact]
    public async Task A_poll_that_was_under_way_does_not_undo_a_setting()
    {
        await using var simulator = new MiioSimulator(MiioClientTests.Token);
        await using var inner = MiioClientTests.ClientFor(simulator);
        var client = new InterruptingClient(inner);
        var config = new RobotConfig { Host = "127.0.0.1", Token = new string('0', 32) };
        var robot = new DreameRobot(config, client, NullLogger.Instance, Rig.Quick);
        await robot.ConnectAsync(None);
        Assert.Equal("turbo", robot.Snapshot.SuctionLevel);

        var seen = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        robot.Changed += r => seen.Enqueue(r.Snapshot.SuctionLevel);

        // While a poll has read "turbo" and not yet applied it, the level is set to "quiet".
        client.AfterRead = () => robot.SetSuctionLevelAsync("quiet", None);
        using var stop = new CancellationTokenSource();
        var loop = robot.RunAsync(stop.Token);

        await Rig.UntilAsync(() => seen.Contains("quiet"));
        await Task.Delay(300);
        await stop.CancelAsync();
        await loop;

        Assert.DoesNotContain("turbo", seen);
        Assert.Equal("quiet", robot.Snapshot.SuctionLevel);
    }

    [Fact]
    public async Task Washing_is_paused_and_resumed_through_the_dock_action()
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 1, 9);
            s.Set(4, 25, 1);
        });

        await rig.Robot.PauseAsync(None);
        Assert.Equal("4.4", rig.LastAction["did"]!.ToString());
        Assert.Equal("""[{"piid":10,"value":"1,0"}]""", rig.LastAction["in"]!.ToJsonString());

        rig.Simulator.Set(2, 1, 21);
        rig.Simulator.Set(4, 25, 4);
        await Rig.UntilAsync(() => rig.Simulator.Properties[(2, 1)]!.GetValue<int>() == 21);
        await rig.Robot.ProbeAsync(None);

        await rig.Robot.StartAsync(None);
        Assert.Equal("""[{"piid":10,"value":"1,1"}]""", rig.LastAction["in"]!.ToJsonString());
    }

    [Fact]
    public async Task Stop_while_drying_stops_the_drying()
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Set(2, 1, 8);
            s.Set(4, 25, 2);
            s.Set(3, 2, 1);
        });

        await rig.Robot.StopAsync(None);

        Assert.Equal("4.4", rig.LastAction["did"]!.ToString());
        Assert.Equal("""[{"piid":10,"value":"3,0"}]""", rig.LastAction["in"]!.ToJsonString());
    }

    [Fact]
    public async Task Old_firmware_gets_the_dock_action_without_arguments()
    {
        await using var rig = await Rig.StartAsync(s => s.Firmware = "4.3.6_1037");

        await rig.Robot.DockAsync(DreameDock.StartWashing, None);

        Assert.Equal("[]", rig.LastAction["in"]!.ToJsonString());
    }

    [Fact]
    public async Task Rooms_are_cleaned_with_the_selects_parameter()
    {
        await using var rig = await Rig.StartAsync();

        await rig.Robot.CleanSegmentsAsync([3, 1], 2, null, null, None);

        var input = (JsonArray)rig.LastAction["in"]!;
        Assert.Equal("4.1", rig.LastAction["did"]!.ToString());
        Assert.Equal(DreameTask.SegmentCleaning, input[0]!["value"]!.GetValue<int>());
        Assert.Equal(10, input[1]!["piid"]!.GetValue<int>());
        // room, repeats, suction (the current one: turbo), water (the current one: high), order.
        Assert.Equal("""{"selects":[[3,2,3,3,1],[1,2,3,3,1]]}""", input[1]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_robot_without_per_room_settings_gets_the_rooms_numbered()
    {
        await using var rig = await Rig.StartAsync(s => s.Properties.TryRemove((4, 26), out _));

        await rig.Robot.CleanSegmentsAsync([3, 1], 1, "quiet", "low", None);

        Assert.Equal("""{"selects":[[3,1,0,1,1],[1,1,0,1,2]]}""", ((JsonArray)rig.LastAction["in"]!)[1]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Zones_and_spots_carry_their_coordinates()
    {
        await using var rig = await Rig.StartAsync();

        await rig.Robot.CleanZonesAsync([[-1500, 200, 800, 2600]], 1, "strong", "medium", None);
        var zone = (JsonArray)rig.LastAction["in"]!;
        Assert.Equal(DreameTask.ZoneCleaning, zone[0]!["value"]!.GetValue<int>());
        Assert.Equal("""{"areas":[[-1500,200,800,2600,1,2,2]]}""", zone[1]!["value"]!.GetValue<string>());

        await rig.Robot.CleanSpotsAsync([[100, -250]], 3, null, null, None);
        var spot = (JsonArray)rig.LastAction["in"]!;
        Assert.Equal(DreameTask.SpotCleaning, spot[0]!["value"]!.GetValue<int>());
        Assert.Equal("""{"points":[[100,-250,3,3,3]]}""", spot[1]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Malformed_tasks_are_refused_before_anything_is_sent()
    {
        await using var rig = await Rig.StartAsync();
        var before = rig.Simulator.RequestsOf("action").Count();

        await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.CleanSegmentsAsync([], 1, null, null, None));
        await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.CleanZonesAsync([[1, 2, 3]], 1, null, null, None));
        await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.CleanSegmentsAsync([1], 1, "hurricane", null, None));
        await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.SetSuctionLevelAsync("max", None));

        Assert.Equal(before, rig.Simulator.RequestsOf("action").Count());
    }

    [Fact]
    public async Task Suction_level_is_written_and_shown_at_once()
    {
        await using var rig = await Rig.StartAsync();

        await rig.Robot.SetSuctionLevelAsync("standard", None);

        Assert.Equal(4, rig.LastSet["siid"]!.GetValue<int>());
        Assert.Equal(4, rig.LastSet["piid"]!.GetValue<int>());
        Assert.Equal(1, rig.LastSet["value"]!.GetValue<int>());
        Assert.Equal("standard", rig.Robot.Snapshot.SuctionLevel);
    }

    [Fact]
    public async Task Cleaning_mode_changes_only_its_bits_of_the_grouped_value()
    {
        await using var rig = await Rig.StartAsync();

        await rig.Robot.SetCleaningModeAsync("sweeping", None);

        // 201728 is mode 0, 20 m², humidity 3. Mode 2 is sweeping.
        Assert.Equal(new CleaningModeGroup(2, 20, 3).Combine(), rig.LastSet["value"]!.GetValue<int>());
        Assert.Equal("4.23", rig.LastSet["did"]!.ToString());
        Assert.Equal("sweeping", rig.Robot.Snapshot.CleaningMode);
    }

    [Fact]
    public async Task Water_level_and_wash_interval_change_only_their_bytes()
    {
        await using var rig = await Rig.StartAsync();

        await rig.Robot.SetWaterLevelAsync("low", None);
        Assert.Equal(new CleaningModeGroup(0, 20, 1).Combine(), rig.LastSet["value"]!.GetValue<int>());

        await rig.Robot.SetSelfCleanAreaAsync(15, None);
        Assert.Equal(new CleaningModeGroup(0, 15, 1).Combine(), rig.LastSet["value"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_robot_with_a_water_tank_gets_the_water_volume_property()
    {
        await using var rig = await Rig.StartAsync(s =>
        {
            s.Properties.TryRemove((4, 25), out _);
            s.Properties.TryRemove((15, 3), out _);
            s.Set(4, 23, 2);
        });

        await rig.Robot.SetWaterLevelAsync("high", None);

        Assert.Equal("4.5", rig.LastSet["did"]!.ToString());
        Assert.Equal(3, rig.LastSet["value"]!.GetValue<int>());
        await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.DockAsync(DreameDock.StartWashing, None));
        await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.StartAutoEmptyAsync(None));
    }

    [Fact]
    public async Task A_refused_action_is_an_error()
    {
        await using var rig = await Rig.StartAsync(s => s.ActionCode = -1);

        var ex = await Assert.ThrowsAsync<DreameCommandException>(() => rig.Robot.StartAsync(None));

        Assert.Contains("code -1", ex.Message);
    }

    [Fact]
    public async Task A_refused_setting_is_an_error_and_is_not_shown()
    {
        await using var rig = await Rig.StartAsync();

        await Assert.ThrowsAsync<DreameCommandException>(
            () => rig.Robot.SetAsync(DreameCatalog.DetergentLeft, JsonValue.Create(5), None));

        Assert.Null(rig.Robot.Snapshot.Int(DreameCatalog.DetergentLeft));
    }

    [Fact]
    public async Task The_poll_loop_picks_up_changes_and_reports_them()
    {
        await using var rig = await Rig.StartAsync(connect: false);
        using var stop = new CancellationTokenSource();
        var changes = 0;
        var ready = 0;
        rig.Robot.Changed += _ => Interlocked.Increment(ref changes);
        rig.Robot.Ready += _ => Interlocked.Increment(ref ready);
        var loop = rig.Robot.RunAsync(stop.Token);

        await Rig.UntilAsync(() => rig.Robot.Online);
        Assert.Equal(1, ready);

        rig.Simulator.Set(3, 1, 64);
        await Rig.UntilAsync(() => rig.Robot.Snapshot.Int(DreameCatalog.BatteryLevel) == 64);

        // A setting, which is only read on the slow round.
        rig.Simulator.Set(7, 1, 20);
        await Rig.UntilAsync(() => rig.Robot.Snapshot.Int(DreameCatalog.Volume) == 20);

        Assert.True(changes >= 3);
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_command_is_followed_by_a_prompt_read()
    {
        await using var rig = await Rig.StartAsync(
            s =>
            {
                s.Set(2, 1, 2);
                s.Set(4, 7, 0);
            },
            connect: false);
        using var stop = new CancellationTokenSource();
        var loop = rig.Robot.RunAsync(stop.Token);
        await Rig.UntilAsync(() => rig.Robot.Online);
        Assert.Equal("idle", rig.Robot.Snapshot.VacuumState);

        await rig.Robot.StartAsync(None);

        await Rig.UntilAsync(() => rig.Robot.Snapshot.VacuumState == "cleaning");
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_robot_that_stops_answering_goes_offline_and_comes_back()
    {
        await using var rig = await Rig.StartAsync(connect: false);
        using var stop = new CancellationTokenSource();
        var loop = rig.Robot.RunAsync(stop.Token);
        await Rig.UntilAsync(() => rig.Robot.Online);

        rig.Simulator.Silent = true;
        await Rig.UntilAsync(() => !rig.Robot.Online, 15000);
        Assert.NotNull(rig.Robot.LastError);

        rig.Simulator.Silent = false;
        await Rig.UntilAsync(() => rig.Robot.Online, 15000);
        Assert.Null(rig.Robot.LastError);

        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_robot_that_changed_address_is_found_again_by_its_device_id()
    {
        var discoveries = 0;
        await using var rig = await Rig.StartAsync(
            connect: false,
            discover: _ =>
            {
                Interlocked.Increment(ref discoveries);
                return Task.FromResult<IReadOnlyList<MiioFound>>(
                    [new MiioFound(IPAddress.Parse("127.0.0.2"), 1, 0, false), new MiioFound(IPAddress.Loopback, 412345678, 0, false)]);
            });
        using var stop = new CancellationTokenSource();
        var loop = rig.Robot.RunAsync(stop.Token);
        await Rig.UntilAsync(() => rig.Robot.Online);

        // The robot "moves": the client is pointed at an address nothing answers on.
        rig.Client.MoveTo(IPAddress.Parse("127.0.0.3"));
        await Rig.UntilAsync(() => !rig.Robot.Online, 20000);

        await Rig.UntilAsync(() => rig.Robot.Online, 30000);
        Assert.True(discoveries >= 1);
        Assert.Equal(IPAddress.Loopback, rig.Robot.Address);

        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_restored_robot_is_ready_before_it_answers()
    {
        await using var rig = await Rig.StartAsync(s => s.Silent = true, connect: false);
        rig.Robot.Restore(new RobotInfo(412345678, "dreame.vacuum.r2228o", "4.3.9_3407", null, null), [(2, 1), (3, 1)]);
        using var stop = new CancellationTokenSource();
        var ready = 0;
        rig.Robot.Ready += _ => Interlocked.Increment(ref ready);

        var loop = rig.Robot.RunAsync(stop.Token);
        await Rig.UntilAsync(() => ready == 1);

        Assert.False(rig.Robot.Online);
        Assert.True(rig.Robot.Snapshot.Supports(DreameCatalog.State));
        await stop.CancelAsync();
        await loop;
    }
}
