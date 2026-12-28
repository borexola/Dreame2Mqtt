using System.Collections.Concurrent;
using System.Net;
using System.Security.Authentication;
using System.Text;
using Dreame2Mqtt.Cloud;

namespace Dreame2Mqtt.Tests;

public class CloudBrokerTests
{
    private sealed class Handler : ICloudBrokerHandler
    {
        public ConcurrentQueue<string> Events { get; } = new();
        public ConcurrentQueue<(string Topic, int Qos, string Payload)> Published { get; } = new();
        public CloudSession? Session { get; private set; }

        public Task<string?> AuthorizeAsync(CloudLogin login, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public void Connected(CloudSession session)
        {
            Session = session;
            Events.Enqueue("connected");
        }

        public void Disconnected(CloudSession session, string reason) => Events.Enqueue($"disconnected: {reason}");

        public void Subscribed(CloudSession session, string filter) => Events.Enqueue($"subscribed {filter}");

        public Task PublishedAsync(CloudSession session, string topic, int qos, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            Published.Enqueue((topic, qos, Encoding.UTF8.GetString(payload.Span)));
            return Task.CompletedTask;
        }

        public void Refused(IPAddress address, string? clientId, string reason) => Events.Enqueue($"refused: {reason}");
    }

    private readonly Handler _handler = new();

    private CloudBroker Start(int maxPacket = 1024 * 1024, TimeSpan? login = null) => new(
        new CloudBrokerOptions { Bind = IPAddress.Loopback, Port = 0, MaxPacket = maxPacket, LoginTimeout = login ?? TimeSpan.FromSeconds(10) },
        CloudCertificate.Load(TestChain.Shared.CertificatePath, TestChain.Shared.KeyPath), _handler, new RecordingLogger());

    [Theory]
    [InlineData(SslProtocols.Tls12)]
    [InlineData(SslProtocols.Tls13)]
    public async Task A_client_that_trusts_only_the_root_accepts_the_chain(SslProtocols version)
    {
        await using var broker = Start();

        // The client checks the chain against the throwaway root, so the intermediate must have been sent along.
        await using var client = await RawClient.ConnectAsync(broker.Port, version);

        Assert.Equal(version, client.Stream.SslProtocol);
        Assert.Equal("CN=client", client.Stream.RemoteCertificate!.Subject);
    }

    [Fact]
    public async Task Without_the_intermediate_the_client_refuses()
    {
        var alone = TestChain.Shared.Write("alone.pem", TestChain.Shared.LeafPem);
        using var certificate = CloudCertificate.Load(alone, TestChain.Shared.KeyPath);
        Assert.Contains("intermediate", certificate.Warning);
        await using var broker = new CloudBroker(
            new CloudBrokerOptions { Bind = IPAddress.Loopback, Port = 0 }, certificate, _handler, new RecordingLogger());

        await Assert.ThrowsAsync<AuthenticationException>(() => RawClient.ConnectAsync(broker.Port));
    }

    [Fact]
    public async Task A_message_with_qos_2_is_acknowledged_twice_and_handed_on_once()
    {
        await using var broker = Start();
        var (client, code) = await RawClient.LogInAsync(broker.Port);
        await using var _ = client;
        Assert.Equal(0, code);

        byte[] message = [.. RawClient.Text("/w/412345678/"), 0, 7, .. "{}"u8];
        await client.SendAsync(0x34, message);
        await client.ExpectAsync(0x50, [0, 7]);

        // The same again, marked as a repeat: the first acknowledgement got lost.
        await client.SendAsync(0x3C, message);
        await client.ExpectAsync(0x50, [0, 7]);
        await client.SendAsync(0x62, [0, 7]);
        await client.ExpectAsync(0x70, [0, 7]);
        Assert.Single(_handler.Published);

        // Released, so the id may be used for something new.
        await client.SendAsync(0x34, message);
        await client.ReadAsync();
        await Rig.UntilAsync(() => _handler.Published.Count == 2);
    }

    [Fact]
    public async Task Messages_to_the_robot_carry_the_qos_and_finish_its_handshake()
    {
        await using var broker = Start();
        var (client, _) = await RawClient.LogInAsync(broker.Port);
        await using var __ = client;

        Assert.False(await _handler.Session!.SendAsync("/ctrl/412345678/", "{}", 1, CancellationToken.None));
        await client.SendAsync(0x82, [0, 1, .. RawClient.Text("/ctrl/412345678/"), 2]);
        await client.ExpectAsync(0x90, [0, 1, 2]);

        for (var qos = 0; qos <= 2; qos++)
        {
            Assert.True(await _handler.Session!.SendAsync("/ctrl/412345678/", "{}", qos, CancellationToken.None));
            var (type, body) = await client.ReadAsync();
            Assert.Equal(0x30 | (qos << 1), type);
            Assert.EndsWith("{}", Encoding.UTF8.GetString(body));
            var id = body[18..20];
            if (qos == 1)
            {
                await client.SendAsync(0x40, id);
            }
            else if (qos == 2)
            {
                await client.SendAsync(0x50, id);
                await client.ExpectAsync(0x62, id);
                await client.SendAsync(0x70, id);
            }
        }

        // Nothing left over: the next thing to come is the answer to a ping.
        await client.SendAsync(0xC0, []);
        await client.ExpectAsync(0xD0, []);
    }

    [Fact]
    public async Task A_silent_client_is_dropped_after_one_and_a_half_keepalives()
    {
        await using var broker = Start();
        var (client, _) = await RawClient.LogInAsync(broker.Port, keepAlive: 1);
        await using var __ = client;

        // Pings keep it alive well past the limit.
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(500);
            await client.SendAsync(0xC0, []);
            await client.ReadAsync();
        }

        Assert.DoesNotContain(_handler.Events, e => e.StartsWith("disconnected", StringComparison.Ordinal));

        await client.ClosedAsync();
        await Rig.UntilAsync(() => _handler.Events.Any(e => e.StartsWith("disconnected: nothing came", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_new_connection_of_the_same_robot_replaces_the_old_one_without_reporting_it_gone()
    {
        await using var broker = Start();
        var (first, _) = await RawClient.LogInAsync(broker.Port);
        await using var one = first;
        var (second, _) = await RawClient.LogInAsync(broker.Port);
        await using var two = second;

        await first.ClosedAsync();
        await Task.Delay(200);
        Assert.Equal(["connected", "connected"], _handler.Events);

        // The end of the current one is news.
        await second.SendAsync(0xE0, []);
        await Rig.UntilAsync(() => _handler.Events.Contains("disconnected: the robot disconnected"));
    }

    [Fact]
    public async Task A_packet_over_the_limit_ends_the_connection_and_one_under_it_does_not()
    {
        await using var broker = Start(maxPacket: 100_000);
        var (client, _) = await RawClient.LogInAsync(broker.Port);
        await using var __ = client;

        await client.SendAsync(0x30, [.. RawClient.Text("/status/412345678/"), .. new byte[90_000]]);
        await Rig.UntilAsync(() => _handler.Published.Count == 1);

        // Only the length is sent: it must be turned away before anything is kept for it.
        await client.Stream.WriteAsync(new byte[] { 0x30, 0xFF, 0xFF, 0x7F });
        await client.ClosedAsync();

        Assert.Single(_handler.Published);
        await Rig.UntilAsync(() => _handler.Events.Any(e => e.Contains("over the limit", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("p_VB000000_abcdef")]
    [InlineData("dreame2mqtt")]
    [InlineData("device_")]
    [InlineData("device_../../etc")]
    [InlineData("")]
    public async Task Only_robots_may_connect(string clientId)
    {
        await using var broker = Start();

        var (client, code) = await RawClient.LogInAsync(broker.Port, clientId);
        await using var _ = client;

        Assert.Equal(2, code);
        await client.ClosedAsync();
        Assert.DoesNotContain("connected", _handler.Events);
    }

    [Fact]
    public async Task Whoever_does_not_log_in_is_shown_out()
    {
        await using var broker = Start(login: TimeSpan.FromMilliseconds(500));
        await using var client = await RawClient.ConnectAsync(broker.Port);

        await client.ClosedAsync();

        await Rig.UntilAsync(() => _handler.Events.Contains("refused: it did not log in in time"));
    }

    [Theory]
    [InlineData(new byte[] { 0x36, 5, 0, 1, 97, 0, 1 })]    // QoS 3
    [InlineData(new byte[] { 0x30, 3, 0, 9, 97 })]          // a topic longer than the packet
    [InlineData(new byte[] { 0x30, 3, 0, 1, 35 })]          // the topic "#"
    [InlineData(new byte[] { 0x82, 2, 0, 1 })]              // a subscription to nothing
    [InlineData(new byte[] { 0x30, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 })] // a length of five bytes
    [InlineData(new byte[] { 0x10, 0 })]                    // a second login
    public async Task Malformed_packets_end_the_connection_and_nothing_else(byte[] packet)
    {
        await using var broker = Start();
        var (client, _) = await RawClient.LogInAsync(broker.Port);
        await using var one = client;

        await client.Stream.WriteAsync(packet);
        await client.ClosedAsync();

        var (next, code) = await RawClient.LogInAsync(broker.Port);
        await using var two = next;
        Assert.Equal(0, code);
        Assert.Empty(_handler.Published);
    }

    [Theory]
    [InlineData("/ctrl/1/", "/ctrl/1/", true)]
    [InlineData("/ctrl/+/", "/ctrl/1/", true)]
    [InlineData("/ctrl/#", "/ctrl/1/", true)]
    [InlineData("#", "/ctrl/1/", true)]
    [InlineData("/ctrl/2/", "/ctrl/1/", false)]
    [InlineData("/ctrl/1", "/ctrl/1/", false)]
    [InlineData("/ctrl/1/x", "/ctrl/1/", false)]
    public void Topic_filters_match_as_the_standard_says(string filter, string topic, bool matches) =>
        Assert.Equal(matches, CloudSession.Matches(filter, topic));

    [Fact]
    public void Both_key_forms_load_in_any_order()
    {
        var turned = TestChain.Shared.Write("turned.pem", TestChain.Shared.MiddlePem + "\n" + TestChain.Shared.LeafPem);

        using var first = CloudCertificate.Load(turned, TestChain.Shared.KeyPath);
        using var second = CloudCertificate.Load(TestChain.Shared.CertificatePath, TestChain.Shared.Pkcs8KeyPath);

        Assert.Equal("CN=client", first.Subject);
        Assert.Null(first.Warning);
        Assert.Equal("CN=client", second.Subject);
    }

    [Fact]
    public void Unusable_certificate_files_say_what_is_wrong_and_never_quote_the_key()
    {
        using var other = new TestChain();
        var chain = TestChain.Shared;
        var half = chain.Write("half.pem", File.ReadAllText(chain.KeyPath)[..400]);

        string Problem(string certificate, string key) =>
            Assert.Throws<CloudCertificateException>(() => CloudCertificate.Load(certificate, key)).Message;

        Assert.Contains("there is no file", Problem(Path.Combine(chain.Directory, "none.pem"), chain.KeyPath));
        Assert.Contains("cloud_key: there is no file", Problem(chain.CertificatePath, "/nowhere/key.pem"));
        Assert.Contains("no certificate in PEM form", Problem(chain.KeyPath, chain.KeyPath));
        Assert.Contains("no usable RSA key", Problem(chain.CertificatePath, chain.CertificatePath));
        Assert.Contains("does not belong", Problem(chain.CertificatePath, other.KeyPath));
        var message = Problem(chain.CertificatePath, half);
        Assert.Contains("no usable RSA key", message);
        Assert.DoesNotContain(File.ReadAllText(chain.KeyPath)[40..80].Trim(), message);
    }
}
