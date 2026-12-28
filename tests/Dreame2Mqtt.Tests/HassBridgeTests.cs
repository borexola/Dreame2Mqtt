using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Core;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Hass;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dreame2Mqtt.Tests;

internal sealed class FakeMqtt : IMqttLink
{
    public ConcurrentQueue<(string Topic, string Payload, bool Retain)> Published { get; } = new();

    public bool IsConnected { get; set; } = true;

    /// <summary>Awaited before a message is taken, to stand in for a slow broker.</summary>
    public Func<string, Task>? Before { get; set; }

    public async Task PublishAsync(string topic, string payload, bool retain, CancellationToken cancellationToken)
    {
        if (Before is { } before)
        {
            await before(topic);
        }

        Published.Enqueue((topic, payload, retain));
    }

    public async Task PublishBytesAsync(string topic, ReadOnlyMemory<byte> payload, bool retain, CancellationToken cancellationToken)
    {
        if (Before is { } before)
        {
            await before(topic);
        }

        Published.Enqueue((topic, Convert.ToBase64String(payload.Span), retain));
        Bytes.Enqueue((topic, payload.ToArray()));
    }

    public ConcurrentQueue<(string Topic, byte[] Payload)> Bytes { get; } = new();

    public string? Last(string topic) => Published.LastOrDefault(p => p.Topic == topic).Payload;

    public JsonObject LastJson(string topic) => (JsonObject)JsonNode.Parse(Last(topic) ?? throw new InvalidOperationException($"nothing on {topic}"))!;
}

public class HassBridgeTests
{
    private const string Base = "dreame2mqtt/412345678";
    private static readonly CancellationToken None = CancellationToken.None;

    private static readonly Dictionary<int, string> Rooms = new() { [1] = "Kitchen", [2] = "Living room", [5] = "Hall" };

    private static async Task<(Rig Rig, FakeMqtt Mqtt, HassBridge Bridge)> StartAsync(
        Action<Miio.MiioSimulator>? arrange = null, bool rooms = true, string? name = "Dreame L10s Ultra")
    {
        var rig = await Rig.StartAsync(arrange, rooms ? Rooms : null, name);
        var mqtt = new FakeMqtt();
        var bridge = new HassBridge(mqtt, NullLogger.Instance, "dreame2mqtt", "homeassistant", "1.2.3");
        bridge.Add(rig.Robot);
        await bridge.AnnounceAllAsync(None);
        return (rig, mqtt, bridge);
    }

    [Fact]
    public async Task Announcing_publishes_status_discovery_availability_and_state_retained()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        Assert.Equal("online", mqtt.Last("dreame2mqtt/bridge/status"));
        Assert.Equal("online", mqtt.Last($"{Base}/availability"));
        Assert.NotNull(mqtt.Last("homeassistant/device/dreame2mqtt_412345678/config"));
        Assert.NotNull(mqtt.Last($"{Base}/state"));
        Assert.NotNull(mqtt.Last($"{Base}/attributes"));
        Assert.All(mqtt.Published, p => Assert.True(p.Retain));
    }

    [Fact]
    public async Task The_discovery_message_describes_the_device()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        var discovery = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config");

        var device = discovery["device"]!;
        Assert.Equal("""["dreame2mqtt_412345678"]""", device["identifiers"]!.ToJsonString());
        Assert.Equal("Dreame L10s Ultra", device["name"]!.ToString());
        Assert.Equal("Dreame", device["manufacturer"]!.ToString());
        Assert.Equal("dreame.vacuum.r2228o", device["model"]!.ToString());
        Assert.Equal("4.3.9_3407", device["sw_version"]!.ToString());
        Assert.Equal("""[["mac","aa:bb:cc:00:00:01"]]""", device["connections"]!.ToJsonString());
        Assert.Equal("dreame2mqtt", discovery["origin"]!["name"]!.ToString());
        Assert.Equal("1.2.3", discovery["origin"]!["sw_version"]!.ToString());
        Assert.Equal($"{Base}/state", discovery["state_topic"]!.ToString());
        Assert.Equal("all", discovery["availability_mode"]!.ToString());
        Assert.Equal(
            ["dreame2mqtt/bridge/status", $"{Base}/availability"],
            ((JsonArray)discovery["availability"]!).Select(a => a!["topic"]!.ToString()));
    }

    [Fact]
    public async Task A_local_robot_has_no_map_camera()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        var components = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!;
        Assert.Null(components["map"]);
    }

    [Fact]
    public async Task A_cloud_robot_gets_a_map_camera_on_the_map_topic()
    {
        await using var rig = await CloudRig.StartAsync();
        var mqtt = new FakeMqtt();
        var bridge = new HassBridge(mqtt, NullLogger.Instance, "dreame2mqtt", "homeassistant", "1.2.3");
        bridge.Add(rig.Robot);
        await bridge.AnnounceAllAsync(None);

        var camera = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!["map"]!;
        Assert.Equal("camera", camera["platform"]!.ToString());
        Assert.Equal("camera.upstairs_map", camera["default_entity_id"]!.ToString());
        Assert.Equal($"{Base}/map", camera["topic"]!.ToString());
        Assert.Null(camera["image_encoding"]);
        Assert.Null(camera["value_template"]);
    }

    [Fact]
    public async Task A_cloud_robot_gets_map_data_and_last_clean_sensors()
    {
        await using var rig = await CloudRig.StartAsync();
        var mqtt = new FakeMqtt();
        var bridge = new HassBridge(mqtt, NullLogger.Instance, "dreame2mqtt", "homeassistant", "1.2.3");
        bridge.Add(rig.Robot);
        await bridge.AnnounceAllAsync(None);

        var components = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!;
        var data = components["map_data"]!;
        Assert.Equal("sensor", data["platform"]!.ToString());
        Assert.Equal("sensor.upstairs_map_data", data["default_entity_id"]!.ToString());
        Assert.Equal($"{Base}/map_data", data["state_topic"]!.ToString());
        Assert.Equal($"{Base}/map_data_attributes", data["json_attributes_topic"]!.ToString());
        Assert.Null(data["value_template"]);

        var lastClean = components["last_clean"]!;
        Assert.Equal("sensor", lastClean["platform"]!.ToString());
        Assert.Equal("sensor.upstairs_last_clean", lastClean["default_entity_id"]!.ToString());
        Assert.Equal($"{Base}/last_clean", lastClean["state_topic"]!.ToString());
        Assert.Equal($"{Base}/last_clean_attributes", lastClean["json_attributes_topic"]!.ToString());
        Assert.Equal("timestamp", lastClean["device_class"]!.ToString());
    }

    [Fact]
    public async Task A_local_robot_has_no_map_data_or_last_clean()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        var components = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!;
        Assert.Null(components["map_data"]);
        Assert.Null(components["last_clean"]);
    }

    [Fact]
    public async Task The_vacuum_entity_has_its_topics_features_and_a_predictable_entity_id()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        var vacuum = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!["vacuum"]!;

        Assert.Equal("vacuum", vacuum["platform"]!.ToString());
        Assert.Equal("dreame2mqtt_412345678_vacuum", vacuum["unique_id"]!.ToString());
        Assert.Equal("vacuum.dreame_l10s_ultra", vacuum["default_entity_id"]!.ToString());
        Assert.Null(vacuum["name"]);
        Assert.Equal($"{Base}/command", vacuum["command_topic"]!.ToString());
        Assert.Equal($"{Base}/send_command", vacuum["send_command_topic"]!.ToString());
        Assert.Equal($"{Base}/set_fan_speed", vacuum["set_fan_speed_topic"]!.ToString());
        Assert.Equal($"{Base}/clean_segments", vacuum["clean_segments_command_topic"]!.ToString());
        Assert.Equal($"{Base}/attributes", vacuum["json_attributes_topic"]!.ToString());
        Assert.Equal("""["quiet","standard","strong","turbo"]""", vacuum["fan_speed_list"]!.ToJsonString());
        Assert.Equal(
            """["start","pause","stop","return_home","status","locate","send_command","fan_speed"]""",
            vacuum["supported_features"]!.ToJsonString());
    }

    [Fact]
    public async Task Without_rooms_there_is_no_segment_topic()
    {
        var (rig, mqtt, _) = await StartAsync(rooms: false);
        await using var _rig = rig;

        var vacuum = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!["vacuum"]!.AsObject();

        Assert.False(vacuum.ContainsKey("clean_segments_command_topic"));
        Assert.False(mqtt.LastJson($"{Base}/state").ContainsKey("segments"));
    }

    [Fact]
    public async Task Entities_follow_what_the_robot_has()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        var components = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!.AsObject();

        // An L10s Ultra: washing and emptying dock, brushes, filter, mop pads, silver ion.
        foreach (var key in new[]
                 {
                     "battery", "status", "error", "problem", "suction_level", "cleaning_mode", "water_level", "self_clean_area",
                     "start_washing", "start_drying", "start_auto_empty", "main_brush_left", "reset_main_brush", "filter_left",
                     "mop_pad_left", "silver_ion_left", "dnd", "dnd_start", "volume", "child_lock", "total_cleaned_area",
                 })
        {
            Assert.True(components.ContainsKey(key), $"missing {key}");
        }

        // Things this model does not report.
        foreach (var key in new[] { "detergent_left", "reset_detergent", "squeegee_left", "cleaning_progress", "start_draining", "auto_mount_mop" })
        {
            Assert.False(components.ContainsKey(key), $"unexpected {key}");
        }

        Assert.Equal("""["sweeping","mopping","sweeping_and_mopping","mopping_after_sweeping"]""", components["cleaning_mode"]!["options"]!.ToJsonString());
    }

    [Fact]
    public async Task Every_entity_is_well_formed()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        var components = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!.AsObject();
        var state = mqtt.LastJson($"{Base}/state");
        var ids = new HashSet<string>();

        foreach (var (key, node) in components)
        {
            var entity = node!.AsObject();
            var platform = entity["platform"]!.ToString();
            Assert.True(ids.Add(entity["unique_id"]!.ToString()), $"duplicate unique_id for {key}");
            Assert.StartsWith($"{platform}.dreame_l10s_ultra", entity["default_entity_id"]!.ToString());

            if (key == "vacuum")
            {
                continue;
            }

            if (platform == "button")
            {
                Assert.Equal($"{Base}/press/{key}", entity["command_topic"]!.ToString());
                Assert.False(entity.ContainsKey("value_template"));
            }
            else
            {
                Assert.Equal($"{{{{ value_json.{key} }}}}", entity["value_template"]!.ToString());
                Assert.True(state.ContainsKey(key), $"{key} has no value in the state message");
            }

            if (platform is "switch" or "select" or "number" or "text")
            {
                Assert.Equal($"{Base}/set/{key}", entity["command_topic"]!.ToString());
            }

            if (platform is "sensor" or "binary_sensor")
            {
                Assert.False(entity.ContainsKey("command_topic"));
            }
        }
    }

    [Fact]
    public void Entity_keys_are_unique_and_safe_for_topics_and_templates()
    {
        Assert.Equal(Entities.All.Count, Entities.All.Select(e => e.Key).Distinct().Count());
        Assert.All(Entities.All, e => Assert.Matches("^[a-z][a-z0-9_]*$", e.Key));
        Assert.DoesNotContain(Entities.All, e => e.Key is "state" or "fan_speed" or "segments" or "vacuum");
    }

    [Fact]
    public async Task A_paused_robot_on_the_dock_reports_docked_with_the_open_task()
    {
        var (rig, _, _) = await StartAsync();
        await using var _rig = rig;
        var snapshot = SnapshotTests.Snapshot(
            (DreameCatalog.State, 3), (DreameCatalog.Status, 14),
            (DreameCatalog.ChargingStatus, 1), (DreameCatalog.BatteryLevel, 100),
            (DreameCatalog.TaskStatus, 1));

        var state = HassBridge.BuildState(rig.Robot, snapshot);
        var attributes = HassBridge.BuildAttributes(rig.Robot, snapshot);

        Assert.Equal("docked", state["state"]!.ToString());
        Assert.Equal("paused, on the dock", state["status"]!.ToString());
        Assert.Equal("auto_cleaning", state["task_status"]!.ToString());
        Assert.True(attributes["docked"]!.GetValue<bool>());
        Assert.Equal("auto_cleaning", attributes["task_status"]!.ToString());
    }

    [Fact]
    public async Task The_state_message_carries_the_vacuum_state_and_every_value()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        var state = mqtt.LastJson($"{Base}/state");

        Assert.Equal("paused", state["state"]!.ToString());
        Assert.Equal("turbo", state["fan_speed"]!.ToString());
        Assert.Equal("""{"1":"Kitchen","2":"Living room","5":"Hall"}""", state["segments"]!.ToJsonString());
        Assert.Equal(100, state["battery"]!.GetValue<int>());
        Assert.Equal("paused", state["status"]!.ToString());
        Assert.Equal("docking_paused", state["task_status"]!.ToString());
        // 68 on a washing dock is not a problem: the name says so, the number stays as reported.
        Assert.Equal("no_error", state["error"]!.ToString());
        Assert.Equal(68, state["error_code"]!.GetValue<int>());
        Assert.Equal("OFF", state["problem"]!.ToString());
        Assert.Equal("OFF", state["needs_attention"]!.ToString());
        Assert.Equal("OFF", state["charging"]!.ToString());
        Assert.Equal("sweeping_and_mopping", state["cleaning_mode"]!.ToString());
        Assert.Equal("high", state["water_level"]!.ToString());
        Assert.Equal(20, state["self_clean_area"]!.GetValue<int>());
        Assert.Equal("medium", state["carpet_sensitivity"]!.ToString());
        Assert.Equal("ON", state["dnd"]!.ToString());
        Assert.Equal("22:00", state["dnd_start"]!.ToString());
        Assert.Equal(74, state["main_brush_left"]!.GetValue<int>());
        Assert.Equal("2023-11-14T22:13:20Z", state["first_cleaning_date"]!.ToString());
    }

    [Fact]
    public async Task A_warning_asks_for_attention_without_being_a_problem()
    {
        var (rig, mqtt, _) = await StartAsync(s => s.Set(2, 2, 114));
        await using var _rig = rig;

        var state = mqtt.LastJson($"{Base}/state");

        Assert.Equal("clean_mop_pad", state["error"]!.ToString());
        Assert.Equal("ON", state["needs_attention"]!.ToString());
        Assert.Equal("OFF", state["problem"]!.ToString());
    }

    [Fact]
    public async Task An_error_is_a_problem()
    {
        var (rig, mqtt, _) = await StartAsync(s =>
        {
            s.Set(2, 1, 4);
            s.Set(2, 2, 47);
        });
        await using var _rig = rig;

        var state = mqtt.LastJson($"{Base}/state");

        Assert.Equal("error", state["state"]!.ToString());
        Assert.Equal("ON", state["needs_attention"]!.ToString());
        Assert.Equal("ON", state["problem"]!.ToString());
    }

    [Fact]
    public async Task The_attributes_stay_a_short_summary()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        var attributes = mqtt.LastJson($"{Base}/attributes");

        Assert.Equal("local", attributes["connection"]!.ToString());
        Assert.Equal("127.0.0.1", attributes["host"]!.ToString());
        Assert.Equal("no_error", attributes["error"]!.ToString());
        Assert.Equal(68, attributes["error_code"]!.GetValue<int>());
        Assert.InRange(attributes.Count, 5, 20);
        Assert.DoesNotContain("token", attributes.ToJsonString());
    }

    [Fact]
    public async Task Nothing_published_contains_the_token()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;
        await bridge.HandleMessageAsync($"{Base}/send_command", """{"command":"raw","method":"miIO.info"}""", None);

        var token = Convert.ToHexStringLower(MiioClientTests.Token);
        Assert.All(mqtt.Published, p => Assert.DoesNotContain(token, p.Payload, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("start", "3.1")]            // paused while docking: start resumes the way home
    [InlineData("pause", "2.2")]
    [InlineData("stop", "4.2")]
    [InlineData("return_to_base", "3.1")]
    [InlineData("locate", "7.1")]
    public async Task The_vacuum_command_topic_drives_the_robot(string payload, string action)
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync($"{Base}/command", payload, None);

        Assert.Equal(action, rig.LastAction["did"]!.ToString());
        var result = mqtt.LastJson($"{Base}/result");
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.False(mqtt.Published.Last(p => p.Topic == $"{Base}/result").Retain);
    }

    [Fact]
    public async Task Fan_speed_and_entity_topics_write_settings()
    {
        var (rig, _, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync($"{Base}/set_fan_speed", "quiet", None);
        Assert.Equal(("4.4", 0), (rig.LastSet["did"]!.ToString(), rig.LastSet["value"]!.GetValue<int>()));

        await bridge.HandleMessageAsync($"{Base}/set/child_lock", "ON", None);
        Assert.Equal(("4.27", 1), (rig.LastSet["did"]!.ToString(), rig.LastSet["value"]!.GetValue<int>()));

        await bridge.HandleMessageAsync($"{Base}/set/dnd", "OFF", None);
        Assert.Equal("5.1", rig.LastSet["did"]!.ToString());
        Assert.False(rig.LastSet["value"]!.GetValue<bool>());

        await bridge.HandleMessageAsync($"{Base}/set/dnd_start", "21:30", None);
        Assert.Equal("21:30", rig.LastSet["value"]!.ToString());

        await bridge.HandleMessageAsync($"{Base}/set/volume", "35.0", None);
        Assert.Equal(("7.1", 35), (rig.LastSet["did"]!.ToString(), rig.LastSet["value"]!.GetValue<int>()));

        await bridge.HandleMessageAsync($"{Base}/set/carpet_cleaning", "avoidance", None);
        Assert.Equal(("4.36", 1), (rig.LastSet["did"]!.ToString(), rig.LastSet["value"]!.GetValue<int>()));

        await bridge.HandleMessageAsync($"{Base}/set/cleaning_mode", "mopping", None);
        Assert.Equal(new CleaningModeGroup(1, 20, 3).Combine(), rig.LastSet["value"]!.GetValue<int>());
    }

    [Fact]
    public async Task Buttons_press_actions()
    {
        var (rig, _, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync($"{Base}/press/start_washing", "PRESS", None);
        Assert.Equal("4.4", rig.LastAction["did"]!.ToString());
        Assert.Equal("""[{"piid":10,"value":"2,1"}]""", rig.LastAction["in"]!.ToJsonString());

        await bridge.HandleMessageAsync($"{Base}/press/start_drying", "PRESS", None);
        Assert.Equal("""[{"piid":10,"value":"3,1"}]""", rig.LastAction["in"]!.ToJsonString());

        await bridge.HandleMessageAsync($"{Base}/press/start_auto_empty", "PRESS", None);
        Assert.Equal("15.1", rig.LastAction["did"]!.ToString());

        await bridge.HandleMessageAsync($"{Base}/press/reset_filter", "PRESS", None);
        Assert.Equal("11.1", rig.LastAction["did"]!.ToString());
    }

    [Fact]
    public async Task Bad_input_is_reported_and_nothing_is_sent()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;
        var sets = rig.Simulator.RequestsOf("set_properties").Count();
        var actions = rig.Simulator.RequestsOf("action").Count();

        foreach (var (topic, payload) in new[]
                 {
                     ($"{Base}/set/child_lock", "maybe"),
                     ($"{Base}/set/volume", "250"),
                     ($"{Base}/set/volume", "NaN"),
                     ($"{Base}/set/volume", "1e400"),
                     ($"{Base}/set/dnd_start", "25:99"),
                     ($"{Base}/set/carpet_sensitivity", "extreme"),
                     ($"{Base}/set_fan_speed", "hurricane"),
                     ($"{Base}/command", "dance"),
                     ($"{Base}/send_command", "{not json"),
                     ($"{Base}/clean_segments", """["Attic"]"""),
                 })
        {
            await bridge.HandleMessageAsync(topic, payload, None);
            var result = mqtt.LastJson($"{Base}/result");
            Assert.False(result["ok"]!.GetValue<bool>(), $"{topic} {payload} should fail");
            Assert.False(string.IsNullOrEmpty(result["error"]!.ToString()));
        }

        Assert.Equal(sets, rig.Simulator.RequestsOf("set_properties").Count());
        Assert.Equal(actions, rig.Simulator.RequestsOf("action").Count());
    }

    [Fact]
    public async Task Topics_of_missing_entities_and_other_robots_are_ignored()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;
        var before = mqtt.Published.Count;
        var requests = rig.Simulator.Requests.Count;

        await bridge.HandleMessageAsync("dreame2mqtt/123/command", "start", None);
        await bridge.HandleMessageAsync($"{Base}/set/no_such_entity", "ON", None);
        await bridge.HandleMessageAsync($"{Base}/state", "{}", None);
        await bridge.HandleMessageAsync("elsewhere/412345678/command", "start", None);

        Assert.Equal(before, mqtt.Published.Count);
        Assert.Equal(requests, rig.Simulator.Requests.Count);
    }

    [Fact]
    public async Task An_entity_the_robot_lacks_cannot_be_commanded()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync($"{Base}/press/reset_detergent", "PRESS", None);

        Assert.False(mqtt.LastJson($"{Base}/result")["ok"]!.GetValue<bool>());
        Assert.DoesNotContain(rig.Simulator.RequestsOf("action"), r => r["params"]!["did"]!.ToString() == "20.1");
    }

    [Fact]
    public async Task Home_assistants_clean_segments_topic_takes_ids_as_strings()
    {
        var (rig, _, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync($"{Base}/clean_segments", """["2","5"]""", None);

        Assert.Equal("""{"selects":[[2,1,3,3,1],[5,1,3,3,1]]}""", ((JsonArray)rig.LastAction["in"]!)[1]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Send_command_takes_rooms_by_name_with_options()
    {
        var (rig, _, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync(
            $"{Base}/send_command",
            """{"command":"clean_rooms","rooms":["kitchen",5],"repeats":2,"suction_level":"quiet","water_level":"low"}""",
            None);

        Assert.Equal("""{"selects":[[1,2,0,1,1],[5,2,0,1,1]]}""", ((JsonArray)rig.LastAction["in"]!)[1]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Send_command_takes_home_assistants_params_wrapper_and_bare_names()
    {
        var (rig, _, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync(
            $"{Base}/send_command", """{"command":"clean_zone","params":{"zone":[0,0,1500,1500],"repeats":2}}""", None);
        Assert.Equal("""{"areas":[[0,0,1500,1500,2,3,3]]}""", ((JsonArray)rig.LastAction["in"]!)[1]!["value"]!.GetValue<string>());

        await bridge.HandleMessageAsync($"{Base}/send_command", "start_auto_empty", None);
        Assert.Equal("15.1", rig.LastAction["did"]!.ToString());
    }

    [Fact]
    public async Task The_escape_hatches_reach_any_property_or_action_and_answer()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync($"{Base}/send_command", """{"command":"get_properties","properties":[[3,1],[2,1]]}""", None);
        var read = mqtt.LastJson($"{Base}/result");
        Assert.True(read["ok"]!.GetValue<bool>());
        Assert.Equal(100, read["result"]![0]!["value"]!.GetValue<int>());

        await bridge.HandleMessageAsync($"{Base}/send_command", """{"command":"set_property","property":"volume","value":10}""", None);
        Assert.Equal(("7.1", 10), (rig.LastSet["did"]!.ToString(), rig.LastSet["value"]!.GetValue<int>()));

        await bridge.HandleMessageAsync($"{Base}/send_command", """{"command":"set_property","siid":4,"piid":12,"value":0}""", None);
        Assert.Equal("4.12", rig.LastSet["did"]!.ToString());

        await bridge.HandleMessageAsync($"{Base}/send_command", """{"command":"action","siid":7,"aiid":2}""", None);
        Assert.Equal("7.2", rig.LastAction["did"]!.ToString());
        Assert.Equal(0, mqtt.LastJson($"{Base}/result")["result"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Raw_keeps_its_own_params_also_when_they_are_an_object()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync(
            $"{Base}/send_command", """{"command":"raw","method":"action","params":{"did":"7.1","siid":7,"aiid":1,"in":[]}}""", None);

        Assert.True(mqtt.LastJson($"{Base}/result")["ok"]!.GetValue<bool>());
        Assert.Equal(7, rig.LastAction["siid"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_token_in_a_raw_answer_is_blanked()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.HandleMessageAsync($"{Base}/send_command", """{"command":"raw","method":"miIO.info"}""", None);

        var result = mqtt.LastJson($"{Base}/result");
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("REDACTED", result["result"]!["token"]!.ToString());
        Assert.Equal("dreame.vacuum.r2228o", result["result"]!["model"]!.ToString());
    }

    [Fact]
    public async Task Supplies_are_counted_in_days_and_parts_in_hours()
    {
        var (rig, mqtt, _) = await StartAsync();
        await using var _rig = rig;

        var components = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!;

        Assert.Equal("d", components["silver_ion_time_left"]!["unit_of_measurement"]!.ToString());
        Assert.Equal("h", components["main_brush_time_left"]!["unit_of_measurement"]!.ToString());
        Assert.Equal("h", components["mop_pad_time_left"]!["unit_of_measurement"]!.ToString());
    }

    [Fact]
    public async Task An_announcement_does_not_overwrite_a_newer_state()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;
        using var stop = new CancellationTokenSource();
        var loop = bridge.RunAsync(stop.Token);

        // The broker is slow to take the discovery message of an announcement...
        var release = new TaskCompletionSource();
        mqtt.Before = topic => topic.EndsWith("/config", StringComparison.Ordinal) ? release.Task : Task.CompletedTask;
        var announcement = bridge.AnnounceAllAsync(None);

        // ...and meanwhile something changes.
        await rig.Robot.SetSuctionLevelAsync("quiet", None);
        await Task.Delay(400);
        release.SetResult();
        await announcement;
        await Rig.UntilAsync(() => mqtt.Last($"{Base}/state") is { } state && state.Contains("\"fan_speed\":\"quiet\""));
        await Task.Delay(300);

        Assert.Equal("quiet", mqtt.LastJson($"{Base}/state")["fan_speed"]!.ToString());
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_publish_that_is_cancelled_by_the_library_does_not_end_publishing()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;
        using var stop = new CancellationTokenSource();
        var loop = bridge.RunAsync(stop.Token);

        // The connection dies in the middle of the next message. Nobody asked the bridge to stop.
        var failed = 0;
        mqtt.Before = _ => Interlocked.Exchange(ref failed, 1) == 0
            ? Task.FromCanceled(new CancellationToken(true))
            : Task.CompletedTask;
        await rig.Robot.SetSuctionLevelAsync("quiet", None);
        await Rig.UntilAsync(() => Volatile.Read(ref failed) == 1);
        await Task.Delay(50);
        Assert.False(loop.IsCompleted);

        await rig.Robot.SetSuctionLevelAsync("strong", None);
        await Rig.UntilAsync(() => mqtt.Last($"{Base}/state") is { } state && state.Contains("\"fan_speed\":\"strong\""));

        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_robot_that_refuses_is_reported()
    {
        var (rig, mqtt, bridge) = await StartAsync(s => s.ActionCode = -1);
        await using var _rig = rig;

        await bridge.HandleMessageAsync($"{Base}/command", "pause", None);

        var result = mqtt.LastJson($"{Base}/result");
        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.Contains("refused", result["error"]!.ToString());
    }

    [Fact]
    public async Task Home_assistant_coming_online_triggers_a_full_announcement()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;
        var before = mqtt.Published.Count(p => p.Topic.EndsWith("/config", StringComparison.Ordinal));

        await bridge.HandleMessageAsync("homeassistant/status", "offline", None);
        Assert.Equal(before, mqtt.Published.Count(p => p.Topic.EndsWith("/config", StringComparison.Ordinal)));

        await bridge.HandleMessageAsync("homeassistant/status", "online", None);
        Assert.Equal(before + 1, mqtt.Published.Count(p => p.Topic.EndsWith("/config", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Changes_are_published_once_and_unchanged_payloads_are_not_repeated()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;
        using var stop = new CancellationTokenSource();
        var loop = bridge.RunAsync(stop.Token);
        var states = () => mqtt.Published.Count(p => p.Topic == $"{Base}/state");
        var discoveries = () => mqtt.Published.Count(p => p.Topic.EndsWith("/config", StringComparison.Ordinal));
        var (statesBefore, discoveriesBefore) = (states(), discoveries());

        await rig.Robot.SetSuctionLevelAsync("quiet", None);
        await Rig.UntilAsync(() => states() == statesBefore + 1);
        Assert.Equal("quiet", mqtt.LastJson($"{Base}/state")["fan_speed"]!.ToString());

        // The same value again changes nothing, so nothing goes out.
        await rig.Robot.SetSuctionLevelAsync("quiet", None);
        await Task.Delay(300);
        Assert.Equal(statesBefore + 1, states());
        Assert.Equal(discoveriesBefore, discoveries());

        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task Shutdown_marks_everything_offline()
    {
        var (rig, mqtt, bridge) = await StartAsync();
        await using var _rig = rig;

        await bridge.ShutdownAsync(None);

        Assert.Equal("offline", mqtt.Last($"{Base}/availability"));
        Assert.Equal("offline", mqtt.Last("dreame2mqtt/bridge/status"));
    }

    [Fact]
    public async Task Nothing_is_published_while_the_broker_is_away()
    {
        var rig = await Rig.StartAsync();
        await using var _rig = rig;
        var mqtt = new FakeMqtt { IsConnected = false };
        var bridge = new HassBridge(mqtt, NullLogger.Instance, "dreame2mqtt", "homeassistant", "1.2.3");
        bridge.Add(rig.Robot);
        using var stop = new CancellationTokenSource();
        var loop = bridge.RunAsync(stop.Token);

        await rig.Robot.SetSuctionLevelAsync("quiet", None);
        await Task.Delay(300);
        Assert.DoesNotContain(mqtt.Published, p => p.Topic.StartsWith(Base, StringComparison.Ordinal));

        // On reconnect everything goes out, with the value that was missed.
        mqtt.IsConnected = true;
        await bridge.AnnounceAllAsync(None);
        Assert.Equal("quiet", mqtt.LastJson($"{Base}/state")["fan_speed"]!.ToString());

        await stop.CancelAsync();
        await loop;
    }

    [Theory]
    [InlineData("Dreame L10s Ultra", "dreame_l10s_ultra")]
    [InlineData("  Robot #2 (upstairs)  ", "robot_2_upstairs")]
    [InlineData("Staubsauger Küche", "staubsauger_k_che")]
    public void Slugs(string name, string expected)
    {
        Assert.Equal(expected, HassBridge.Slug(name));
    }

    [Fact]
    public async Task An_unnamed_robot_is_named_after_its_model()
    {
        var (rig, mqtt, _) = await StartAsync(name: null);
        await using var _rig = rig;

        var discovery = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config");

        Assert.Equal("Dreame r2228o", discovery["device"]!["name"]!.ToString());
        Assert.Equal("vacuum.dreame_r2228o", discovery["components"]!["vacuum"]!["default_entity_id"]!.ToString());
    }

    [Fact]
    public async Task An_offline_robot_known_from_before_is_announced_as_unavailable()
    {
        var rig = await Rig.StartAsync(s => s.Silent = true, connect: false);
        await using var _rig = rig;
        rig.Robot.Restore(new RobotInfo(412345678, "dreame.vacuum.r2228o", "4.3.9_3407", null, null), [(2, 1), (3, 1), (4, 4)]);
        var mqtt = new FakeMqtt();
        var bridge = new HassBridge(mqtt, NullLogger.Instance, "dreame2mqtt", "homeassistant", "1.2.3");
        bridge.Add(rig.Robot);

        await bridge.AnnounceAllAsync(None);

        var components = mqtt.LastJson("homeassistant/device/dreame2mqtt_412345678/config")["components"]!.AsObject();
        Assert.True(components.ContainsKey("vacuum"));
        Assert.True(components.ContainsKey("battery"));
        Assert.Equal("offline", mqtt.Last($"{Base}/availability"));
        Assert.Null(mqtt.Last($"{Base}/state"));
    }
}
