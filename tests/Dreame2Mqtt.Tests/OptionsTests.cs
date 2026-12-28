using Dreame2Mqtt.Cli;
using Dreame2Mqtt.Dreame;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Tests;

public class OptionsTests
{
    private const string Token = "00112233445566778899aabbccddeeff";

    private static Func<string, string?> Env(params (string Key, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Key, v => v.Value);
        return key => map.GetValueOrDefault(key);
    }

    [Fact]
    public void The_addon_options_file_is_read()
    {
        var options = BridgeOptions.FromAddonOptions($$"""
            {
              "robots": [
                { "host": "192.168.1.20", "token": "{{Token}}", "name": "Dreame L10s Ultra", "rooms": "1=Kitchen, 2=Living room" },
                { "token": "{{Token}}", "device_id": "412345678" }
              ],
              "poll_seconds": 15,
              "debug_level": "debug",
              "subnets": "192.168.1.0/24"
            }
            """);

        Assert.Equal(2, options.Robots.Count);
        Assert.Equal("192.168.1.20", options.Robots[0].Host);
        Assert.Equal("Dreame L10s Ultra", options.Robots[0].Name);
        Assert.Equal("Living room", options.Robots[0].Rooms[2]);
        Assert.Null(options.Robots[1].Host);
        Assert.Equal(412345678u, options.Robots[1].DeviceId);
        Assert.Equal(15, options.PollSeconds);
        Assert.Equal(LogLevel.Debug, options.LogLevel);
        Assert.Equal(["192.168.1.0/24"], options.Subnets);
        Assert.Equal(BridgeOptions.DefaultHttpPort, options.HttpPort);
    }

    [Fact]
    public void The_addon_form_writes_numbers_as_numbers_and_empty_fields_as_empty_strings()
    {
        // What Home Assistant saves for the add-on's schema: device_id is an int, and a cleared field is "".
        var options = BridgeOptions.FromAddonOptions($$"""
            {
              "robots": [ { "host": "", "token": "{{Token}}", "name": "", "device_id": 412345678, "rooms": "" } ],
              "mqtt_host": "", "mqtt_port": 1884, "poll_seconds": 20
            }
            """);

        var robot = Assert.Single(options.Robots);
        Assert.Null(robot.Host);
        Assert.Null(robot.Name);
        Assert.Equal(412345678u, robot.DeviceId);
        Assert.Empty(robot.Rooms);
        Assert.Null(options.MqttHost);
        Assert.Equal(1884, options.MqttPort);
        Assert.Equal(20, options.PollSeconds);
    }

    [Fact]
    public void Environment_variables_configure_one_robot()
    {
        var options = BridgeOptions.FromEnvironment(Env(
            ("DREAME_HOST", "192.168.1.20"), ("DREAME_TOKEN", Token), ("DREAME_NAME", "Robot"), ("DREAME_ROOMS", "3=Hall"),
            ("DREAME_MQTT_HOST", "192.168.1.50"), ("DREAME_MQTT_PORT", "1884"), ("DREAME_MQTT_USER", "dreame"),
            ("DREAME_MQTT_PREFIX", "/vac/"), ("DREAME_LOG", "warn")));

        var robot = Assert.Single(options.Robots);
        Assert.Equal("Robot", robot.Name);
        Assert.Equal("Hall", robot.Rooms[3]);
        Assert.Equal("192.168.1.50", options.MqttHost);
        Assert.Equal(1884, options.MqttPort);
        Assert.Equal("vac", options.MqttPrefix);
        Assert.Equal(LogLevel.Warning, options.LogLevel);
        options.Validate();
    }

    [Fact]
    public void Environment_variables_win_over_the_options_file()
    {
        var fromFile = BridgeOptions.FromAddonOptions($$"""{ "robots": [ { "host": "192.168.1.20", "token": "{{Token}}" } ], "mqtt_host": "a", "poll_seconds": 30 }""");

        var options = BridgeOptions.FromEnvironment(Env(("DREAME_MQTT_HOST", "b")), fromFile);

        Assert.Equal("b", options.MqttHost);
        Assert.Equal(30, options.PollSeconds);
        Assert.Single(options.Robots);
    }

    [Fact]
    public void Several_robots_come_as_json()
    {
        var options = BridgeOptions.FromEnvironment(Env(
            ("DREAME_ROBOTS", $$$"""[{"host":"192.168.1.20","token":"{{{Token}}}","rooms":{"1":"Kitchen"}},{"host":"192.168.1.21","token":"{{{Token}}}"}]""")));

        Assert.Equal(2, options.Robots.Count);
        Assert.Equal("Kitchen", options.Robots[0].Rooms[1]);
    }

    [Theory]
    [InlineData("""{ "robots": [ { "host": "192.168.1.20", "token": "short" } ] }""", "32 hexadecimal")]
    [InlineData("""{ "robots": [ { "token": "00112233445566778899aabbccddeeff" } ] }""", "host")]
    [InlineData("""{ "robots": [ { "host": "h", "token": "00112233445566778899aabbccddeeff", "device_id": "abc" } ] }""", "device_id")]
    [InlineData("""{ "robots": [ { "host": "h", "token": "00112233445566778899aabbccddeeff", "rooms": "Kitchen" } ] }""", "rooms")]
    [InlineData("""[1, 2]""", "JSON object")]
    [InlineData("""{ nope""", "valid JSON")]
    public void Bad_options_say_what_is_wrong(string json, string expected)
    {
        var ex = Assert.Throws<OptionsException>(() => BridgeOptions.FromAddonOptions(json));

        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void An_error_about_a_robot_never_repeats_its_token()
    {
        var ex = Assert.Throws<OptionsException>(
            () => BridgeOptions.MakeRobot("192.168.1.20", "0011223344556677-not-a-token", null, null, (string?)null));

        Assert.DoesNotContain("0011223344556677", ex.Message);
    }

    [Fact]
    public void Validation_needs_a_robot_a_broker_and_sane_numbers()
    {
        var robot = BridgeOptions.MakeRobot("192.168.1.20", Token, null, null, (string?)null);

        Assert.Contains("no robot", Assert.Throws<OptionsException>(() => new BridgeOptions { MqttHost = "h" }.Validate()).Message);
        Assert.Contains("MQTT", Assert.Throws<OptionsException>(() => new BridgeOptions { Robots = [robot] }.Validate()).Message);
        Assert.Contains("poll_seconds", Assert.Throws<OptionsException>(
            () => new BridgeOptions { Robots = [robot], MqttHost = "h", PollSeconds = 0 }.Validate()).Message);
        Assert.Contains("addresses", Assert.Throws<OptionsException>(
            () => new BridgeOptions { Robots = [robot], MqttHost = "h", Subnets = ["10.0.0.0/8"] }.Validate()).Message);
    }

    [Theory]
    [InlineData("1=Kitchen,2=Living room", 2)]
    [InlineData("1 = Kitchen ; 2 = Hall\n3=Bath", 3)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    public void Rooms_parse(string? text, int count)
    {
        Assert.Equal(count, BridgeOptions.ParseRooms(text).Count);
    }

    [Fact]
    public void Upload_ports_must_not_clash_with_the_cloud_or_status_ports()
    {
        var cloud = BridgeOptions.MakeRobot(null, "", "Upstairs", "987654321", (string?)null, "cloud");
        var options = new BridgeOptions
        {
            MqttHost = "broker", Robots = [cloud], UploadPort = 19973,
        };
        Assert.Contains("upload_port", Assert.Throws<OptionsException>(() => options.Validate()).Message);

        options = options with { UploadPort = 8443, UploadHttpPort = 8757 };
        Assert.Contains("upload_port", Assert.Throws<OptionsException>(() => options.Validate()).Message);
    }

    [Fact]
    public void Duplicate_device_ids_are_rejected_for_local_robots_too()
    {
        var first = BridgeOptions.MakeRobot("192.168.1.20", Token, "Downstairs", "123456789", (string?)null);
        var second = BridgeOptions.MakeRobot("192.168.1.21", Token, "Copy", "123456789", (string?)null);
        var options = new BridgeOptions { MqttHost = "broker", Robots = [first, second] };
        Assert.Contains("123456789", Assert.Throws<OptionsException>(() => options.Validate()).Message);
    }

    [Fact]
    public void A_rooms_map_keeps_names_with_commas()
    {
        var options = BridgeOptions.FromAddonOptions("""
            {"robots":[{"host":"192.168.1.20","token":"00112233445566778899aabbccddeeff",
            "rooms":{"1":"Kitchen, big","2":"Hall"}}]}
            """);
        Assert.Equal("Kitchen, big", options.Robots[0].Rooms[1]);
        Assert.Equal("Hall", options.Robots[0].Rooms[2]);
    }

    [Fact]
    public void Arguments_split_words_options_and_flags()
    {
        var args = new Arguments(["probe", "--host", "192.168.1.20", "--all", "--subnet=192.168.1.0/24", "--subnet", "192.168.2.0/24", "2.1"]);

        Assert.Equal(["probe", "2.1"], args.Positional);
        Assert.Equal("192.168.1.20", args.Value("host"));
        Assert.True(args.Has("all"));
        Assert.Equal(["192.168.1.0/24", "192.168.2.0/24"], args.Values("subnet"));
        Assert.Null(args.Value("token"));
        Assert.Throws<ArgumentException>(() => new Arguments(["probe", "--host"]));
    }

    [Fact]
    public void A_cloud_robot_in_the_app_form_needs_no_token()
    {
        // As Home Assistant saves it: the empty token field is left in.
        var options = BridgeOptions.FromAddonOptions($$"""
            {
              "robots": [
                { "host": "192.168.1.20", "token": "{{Token}}" },
                { "device_id": 412345678, "connection": "cloud", "name": "Upstairs", "token": "", "reset_password": true }
              ],
              "mqtt_host": "h", "cloud_port": 8883, "cloud_certificate": "/share/a.pem", "cloud_key": "/share/b.pem", "cloud_listen": "read"
            }
            """);
        options.Validate();

        Assert.Equal((RobotConnection.Local, false), (options.Robots[0].Connection, options.Robots[0].ResetPassword));
        Assert.Equal((RobotConnection.Cloud, true), (options.Robots[1].Connection, options.Robots[1].ResetPassword));
        Assert.Equal(412345678u, options.Robots[1].DeviceId);
        Assert.Equal("", options.Robots[1].Token);
        Assert.Equal((8883, "/share/a.pem", "/share/b.pem"), (options.CloudPort, options.CloudCertificate, options.CloudKey));
        Assert.Equal(CloudListenMode.Read, options.CloudListen);
    }

    [Fact]
    public void Settings_from_0_1_stay_as_they_were()
    {
        var options = BridgeOptions.FromAddonOptions($$"""{ "robots": [ { "host": "192.168.1.20", "token": "{{Token}}" } ], "mqtt_host": "h" }""");
        options.Validate();

        Assert.Equal(RobotConnection.Local, Assert.Single(options.Robots).Connection);
        Assert.Equal(19973, options.CloudPort);
        Assert.Equal("/share/dreame2mqtt/certificate.pem", options.CloudCertificate);
        Assert.Equal("/share/dreame2mqtt/key.pem", options.CloudKey);
        Assert.Equal(CloudListenMode.Off, options.CloudListen);
        Assert.False(options.OfflineOnly);
    }

    [Fact]
    public void Offline_only_uses_the_existing_local_robot_settings()
    {
        var options = BridgeOptions.FromAddonOptions($$"""
            { "offline_only": true, "robots": [{ "host": "192.168.1.20", "token": "{{Token}}" }],
              "mqtt_host": "core-mosquitto", "cloud_port": 8757 }
            """);

        Assert.True(options.OfflineOnly);
        options.Validate();
        Assert.False(BridgeOptions.FromEnvironment(Env(("DREAME_OFFLINE_ONLY", "false")), options).OfflineOnly);
        Assert.Throws<OptionsException>(() => BridgeOptions.FromEnvironment(Env(("DREAME_OFFLINE_ONLY", "maybe")), options));
    }

    [Theory]
    [InlineData("""{ "cloud_listen": "listen" }""")]
    [InlineData("""{ "cloud_listen": "read" }""")]
    public void Offline_only_rejects_the_listener(string json)
    {
        var fromFile = BridgeOptions.FromAddonOptions(json);
        var options = BridgeOptions.FromEnvironment(Env(("DREAME_OFFLINE_ONLY", "true")), fromFile);
        Assert.Contains("offline_only", Assert.Throws<OptionsException>(options.Validate).Message);
    }

    [Fact]
    public void Offline_only_allows_a_cloud_robot()
    {
        // The stand-in is local, so a Dreamehome robot works in offline-only mode too.
        var options = BridgeOptions.FromAddonOptions(
            """{ "offline_only": true, "robots": [{ "connection": "cloud", "device_id": 412345678 }], "mqtt_host": "h" }""");
        options.Validate();
        Assert.True(options.OfflineOnly);
        Assert.Equal(RobotConnection.Cloud, Assert.Single(options.Robots).Connection);
    }

    [Fact]
    public void Environment_variables_configure_a_cloud_robot()
    {
        var options = BridgeOptions.FromEnvironment(Env(
            ("DREAME_CONNECTION", "cloud"), ("DREAME_DEVICE_ID", "412345678"), ("DREAME_MQTT_HOST", "h"),
            ("DREAME_CLOUD_PORT", "20000"), ("DREAME_CLOUD_CERTIFICATE", "/c.pem"), ("DREAME_CLOUD_KEY", "/k.pem"), ("DREAME_CLOUD_LISTEN", "listen")));
        options.Validate();

        Assert.Equal(RobotConnection.Cloud, Assert.Single(options.Robots).Connection);
        Assert.Equal((20000, "/c.pem", "/k.pem"), (options.CloudPort, options.CloudCertificate, options.CloudKey));
        Assert.Equal(CloudListenMode.Listen, options.CloudListen);
    }

    [Theory]
    [InlineData("""{ "robots": [ { "connection": "cloud", "host": "192.168.1.20" } ] }""", "device_id")]
    [InlineData("""{ "robots": [ { "connection": "remote", "device_id": 1 } ] }""", "'local' or 'cloud'")]
    [InlineData("""{ "robots": [ { "device_id": 1 } ] }""", "32 hexadecimal")]
    [InlineData("""{ "robots": [ { "connection": "cloud", "device_id": 1 }, { "connection": "cloud", "device_id": 1 } ], "mqtt_host": "h" }""", "two robots")]
    [InlineData("""{ "robots": [ { "connection": "cloud", "device_id": 1 } ], "mqtt_host": "h", "cloud_port": 8757 }""", "cloud_port")]
    [InlineData("""{ "cloud_listen": "maybe" }""", "cloud_listen")]
    public void Bad_cloud_options_say_what_is_wrong(string json, string expected) =>
        Assert.Contains(expected, Assert.Throws<OptionsException>(() => BridgeOptions.FromAddonOptions(json).Validate()).Message);
}
