using System.Net;
using Dreame2Mqtt.Miio;

namespace Dreame2Mqtt.Tests;

public class MiioDiscoveryTests
{
    [Fact]
    public void A_subnet_expands_to_its_hosts()
    {
        var hosts = MiioDiscovery.ExpandSubnet("192.168.1.0/24");

        Assert.Equal(254, hosts.Count);
        Assert.Equal(IPAddress.Parse("192.168.1.1"), hosts[0]);
        Assert.Equal(IPAddress.Parse("192.168.1.254"), hosts[^1]);
    }

    [Fact]
    public void Any_address_of_the_subnet_names_it()
    {
        Assert.Equal(MiioDiscovery.ExpandSubnet("192.168.4.0/30"), MiioDiscovery.ExpandSubnet("192.168.4.2/30"));
        Assert.Equal([IPAddress.Parse("192.168.4.1"), IPAddress.Parse("192.168.4.2")], MiioDiscovery.ExpandSubnet("192.168.4.0/30"));
    }

    [Fact]
    public void A_bare_address_is_itself()
    {
        Assert.Equal([IPAddress.Parse("192.168.1.20")], MiioDiscovery.ExpandSubnet(" 192.168.1.20 "));
        Assert.Equal([IPAddress.Parse("192.168.1.20")], MiioDiscovery.ExpandSubnet("192.168.1.20/32"));
    }

    [Theory]
    [InlineData("10.0.0.0/8")]
    [InlineData("192.168.1.0/33")]
    [InlineData("192.168.1.0/x")]
    [InlineData("robot.local")]
    [InlineData("fe80::1/64")]
    public void Bad_or_huge_subnets_are_refused(string text)
    {
        Assert.Throws<FormatException>(() => MiioDiscovery.ExpandSubnet(text));
    }

    [Theory]
    [InlineData("192.168.1.50", 24, "192.168.1.255")]
    [InlineData("172.30.33.4", 23, "172.30.33.255")]
    [InlineData("192.168.0.9", 16, "192.168.255.255")]
    public void Broadcast_addresses(string address, int prefix, string expected)
    {
        Assert.Equal(IPAddress.Parse(expected), MiioDiscovery.BroadcastOf(IPAddress.Parse(address), prefix));
    }

    [Fact]
    public async Task A_sweep_that_takes_longer_than_the_wait_still_finds_the_last_address()
    {
        // The scan always asks port 54321, so the pretend robot has to be on it.
        await using var robot = new MiioSimulator(MiioClientTests.Token, MiioClient.Port, bind: IPAddress.Parse("127.0.2.1"));
        var targets = Enumerable.Range(1, 40).Select(i => IPAddress.Parse($"127.0.1.{i}")).Append(IPAddress.Parse("127.0.2.1"));

        var found = await MiioDiscovery.ScanAsync(targets, TimeSpan.FromMilliseconds(20), CancellationToken.None);

        var device = Assert.Single(found);
        Assert.Equal(robot.DeviceId, device.DeviceId);
        Assert.Equal(IPAddress.Parse("127.0.2.1"), device.Address);
        Assert.False(device.TokenExposed);
    }

    [Fact]
    public async Task A_scan_finds_a_device_that_answers()
    {
        // The simulator listens on a port of its own, so the scan is done by hand here:
        // what is under test is that a hello reply is recognised and parsed.
        await using var robot = new MiioSimulator(MiioClientTests.Token);
        await using var client = MiioClientTests.ClientFor(robot);

        var identity = await client.HandshakeAsync(CancellationToken.None);

        Assert.Equal(412345678u, identity.DeviceId);
        Assert.True(identity.Stamp >= 1000);
    }
}
