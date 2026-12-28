using System.Net;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Miio;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dreame2Mqtt.Tests;

public class MiioClientTests
{
    internal static readonly byte[] Token = Convert.FromHexString("0123456789abcdef0123456789abcdef");

    internal static readonly MiioClientOptions Fast = new()
    {
        Timeout = TimeSpan.FromMilliseconds(400),
        HandshakeTimeout = TimeSpan.FromMilliseconds(300),
        Retries = 2,
    };

    internal static MiioClient ClientFor(MiioSimulator simulator, byte[]? token = null, MiioClientOptions? options = null) =>
        new(simulator.Endpoint, token ?? Token, NullLogger.Instance, options ?? Fast);

    [Fact]
    public async Task Handshake_learns_the_device_id()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);

        Assert.Null(client.DeviceId);
        var identity = await client.HandshakeAsync(CancellationToken.None);

        Assert.Equal(robot.DeviceId, identity.DeviceId);
        Assert.Equal(robot.DeviceId, client.DeviceId);
        Assert.Equal(IPAddress.Loopback, identity.Address);
    }

    [Fact]
    public async Task Info_round_trips()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);

        var info = await client.SendAsync("miIO.info", null, null, CancellationToken.None);

        Assert.Equal("dreame.vacuum.r2228o", info!["model"]!.ToString());
        Assert.Equal("4.3.9_3407", info["fw_ver"]!.ToString());
    }

    [Fact]
    public async Task Properties_are_asked_for_15_at_a_time()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);
        var wanted = Enumerable.Range(1, 40).Select(piid => (4, piid)).ToList();

        var values = await client.GetPropertiesAsync(wanted, null, CancellationToken.None);

        Assert.Equal(40, values.Count);
        Assert.Equal([15, 15, 10], robot.RequestsOf("get_properties").Select(r => ((JsonArray)r["params"]!).Count));
        Assert.Equal(201728, values.Single(v => v is { Siid: 4, Piid: 23 }).Value!.GetValue<int>());
        Assert.Equal(-1, values.Single(v => v is { Siid: 4, Piid: 39 }).Code);
    }

    [Fact]
    public async Task A_lost_request_is_repeated_with_another_id()
    {
        await using var robot = new MiioSimulator(Token) { DropRequests = 1 };
        await using var client = ClientFor(robot);

        var info = await client.SendAsync("miIO.info", null, null, CancellationToken.None);

        Assert.NotNull(info);
        // The dropped one was never recorded; the one that got through has a later id.
        Assert.Single(robot.Requests);
    }

    [Fact]
    public async Task Ids_grow_from_request_to_request()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);

        for (var i = 0; i < 3; i++)
        {
            await client.SendAsync("miIO.info", null, null, CancellationToken.None);
        }

        var ids = robot.Requests.Select(r => r["id"]!.GetValue<long>()).ToList();
        Assert.Equal(ids.OrderBy(id => id), ids);
        Assert.Equal(3, ids.Distinct().Count());
    }

    [Fact]
    public async Task Ids_start_small()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);

        await client.SendAsync("miIO.info", null, null, CancellationToken.None);

        Assert.InRange(robot.Requests.Single()["id"]!.GetValue<long>(), 1, 20_000);
    }

    [Fact]
    public async Task Ids_start_again_before_they_get_large()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);

        for (var i = 0; i < 10_050; i++)
        {
            await client.SendAsync("miIO.info", null, null, CancellationToken.None);
        }

        var ids = robot.Requests.Select(r => r["id"]!.GetValue<long>()).ToList();
        Assert.All(ids, id => Assert.InRange(id, 1, 9998));
        Assert.Contains(1, ids);
    }

    [Fact]
    public async Task A_wrong_token_is_named_as_the_likely_cause()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot, Convert.FromHexString("ffffffffffffffffffffffffffffffff"));

        var ex = await Assert.ThrowsAsync<MiioException>(
            () => client.SendAsync("miIO.info", null, null, CancellationToken.None));

        Assert.True(ex.IsTimeout);
        Assert.True(ex.AnsweredHello);
        Assert.Contains("token", ex.Message);
    }

    [Fact]
    public async Task Silence_after_a_good_answer_does_not_blame_the_token()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);
        await client.SendAsync("miIO.info", null, null, CancellationToken.None);
        robot.DropRequests = 100;

        var ex = await Assert.ThrowsAsync<MiioException>(
            () => client.SendAsync("miIO.info", null, null, CancellationToken.None));

        Assert.True(ex.AnsweredHello);
        Assert.DoesNotContain("token", ex.Message);
    }

    [Fact]
    public async Task A_device_that_is_gone_is_given_up_on_after_one_round_of_hellos()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);
        await client.SendAsync("miIO.info", null, null, CancellationToken.None);
        robot.Silent = true;
        var started = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAsync<MiioException>(() => client.SendAsync("miIO.info", null, null, CancellationToken.None));

        // One request timeout (0.4 s) and three hellos (0.3 s each), not three rounds of each.
        Assert.InRange(started.Elapsed.TotalSeconds, 1.0, 2.2);
    }

    [Fact]
    public async Task A_silent_device_times_out_and_mentions_the_subnet()
    {
        await using var robot = new MiioSimulator(Token) { Silent = true };
        await using var client = ClientFor(robot);

        var ex = await Assert.ThrowsAsync<MiioException>(
            () => client.SendAsync("miIO.info", null, null, CancellationToken.None));

        Assert.True(ex.IsTimeout);
        Assert.False(ex.AnsweredHello);
        Assert.Contains("subnet", ex.Message);
    }

    [Fact]
    public async Task A_device_error_becomes_an_exception_with_its_code()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);

        var ex = await Assert.ThrowsAsync<MiioDeviceErrorException>(
            () => client.SendAsync("no_such_method", null, null, CancellationToken.None));

        Assert.Equal(-32601, ex.Code);
    }

    [Fact]
    public async Task The_client_recovers_when_the_device_comes_back()
    {
        await using var robot = new MiioSimulator(Token) { Silent = true };
        await using var client = ClientFor(robot);

        await Assert.ThrowsAsync<MiioException>(() => client.SendAsync("miIO.info", null, null, CancellationToken.None));
        robot.Silent = false;

        Assert.NotNull(await client.SendAsync("miIO.info", null, null, CancellationToken.None));
    }

    [Fact]
    public async Task Set_and_action_use_the_miot_shapes()
    {
        await using var robot = new MiioSimulator(Token);
        await using var client = ClientFor(robot);

        var set = await client.SetPropertiesAsync([(7, 1, JsonValue.Create(55))], null, CancellationToken.None);
        var action = await client.ActionAsync(4, 1, [(1, JsonValue.Create(18)), (10, JsonValue.Create("{}"))], null, CancellationToken.None);

        Assert.Equal(0, Assert.Single(set).Code);
        Assert.Equal(55, robot.Properties[(7, 1)]!.GetValue<int>());
        Assert.True(action.Ok);

        var sent = (JsonObject)robot.RequestsOf("action").Single()["params"]!;
        Assert.Equal("4.1", sent["did"]!.ToString());
        Assert.Equal(4, sent["siid"]!.GetValue<int>());
        Assert.Equal(1, sent["aiid"]!.GetValue<int>());
        Assert.Equal("""[{"piid":1,"value":18},{"piid":10,"value":"{}"}]""", sent["in"]!.ToJsonString());
    }

    [Fact]
    public async Task Cancellation_stops_a_waiting_request()
    {
        await using var robot = new MiioSimulator(Token) { Silent = true };
        await using var client = ClientFor(robot, options: Fast with { Timeout = TimeSpan.FromSeconds(30), HandshakeTimeout = TimeSpan.FromSeconds(30) });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.SendAsync("miIO.info", null, null, cts.Token));
    }
}
