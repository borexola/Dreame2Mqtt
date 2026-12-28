using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Dreame2Mqtt.Cloud;
using Dreame2Mqtt.Dreame;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Tests;

/// <summary>
/// A throwaway root, intermediate and leaf, shaped like the chain a Dreame
/// robot accepts: the names, the thousand years, a leaf for "client" without a
/// host name or a stated purpose. Made anew for every test run.
/// </summary>
internal sealed class TestChain : IDisposable
{
    private static readonly DateTimeOffset From = new(1969, 12, 31, 16, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2969, 5, 2, 16, 0, 0, TimeSpan.Zero);

    public static readonly TestChain Shared = new();

    private readonly RSA _key = RSA.Create(2048);

    public TestChain()
    {
        using var rootKey = RSA.Create(2048);
        using var middleKey = RSA.Create(2048);

        var root = new CertificateRequest("CN=GlobalSign Root CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        root.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(root.PublicKey, false));
        using var rootWithKey = root.CreateSelfSigned(From, To);
        Root = X509CertificateLoader.LoadCertificate(rootWithKey.RawData);

        var middle = new CertificateRequest(
            "CN=GlobalSign Organization Validation CA", middleKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        middle.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        middle.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(middle.PublicKey, false));
        using var middlePublic = middle.Create(rootWithKey, From, To, [1]);
        using var middleWithKey = middlePublic.CopyWithPrivateKey(middleKey);

        var leaf = new CertificateRequest("CN=client", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leaf.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var leafPublic = leaf.Create(middleWithKey, From, To, [2]);

        Directory = System.IO.Directory.CreateTempSubdirectory("d2m-chain-").FullName;
        LeafPem = leafPublic.ExportCertificatePem();
        MiddlePem = middlePublic.ExportCertificatePem();
        CertificatePath = Write("certificate.pem", LeafPem + "\n" + MiddlePem + "\n");
        KeyPath = Write("key.pem", _key.ExportRSAPrivateKeyPem());
        Pkcs8KeyPath = Write("key8.pem", _key.ExportPkcs8PrivateKeyPem());
    }

    public X509Certificate2 Root { get; }
    public string Directory { get; }
    public string LeafPem { get; }
    public string MiddlePem { get; }
    public string CertificatePath { get; }
    public string KeyPath { get; }
    public string Pkcs8KeyPath { get; }

    public string Write(string name, string content)
    {
        var path = Path.Combine(Directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>The check a robot makes: the chain ends at its own root. The host name is not looked at.</summary>
    public bool Accepts(X509Certificate? certificate, X509Chain? sent)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(Root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ExtraStore.AddRange(sent!.ChainPolicy.ExtraStore);
        return chain.Build((X509Certificate2)certificate!);
    }

    public void Dispose()
    {
        _key.Dispose();
        System.IO.Directory.Delete(Directory, true);
    }
}

internal sealed class RecordingLogger : ILogger
{
    public ConcurrentQueue<(LogLevel Level, string Line)> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Enqueue((logLevel, formatter(state, exception)));

    public bool Has(string text) => Lines.Any(l => l.Line.Contains(text, StringComparison.Ordinal));
}

/// <summary>A client that sends exactly the bytes it is told to, for what a proper one would not do.</summary>
internal sealed class RawClient : IAsyncDisposable
{
    private readonly TcpClient _tcp = new();

    private RawClient()
    {
    }

    public SslStream Stream { get; private set; } = null!;

    public static async Task<RawClient> ConnectAsync(int port, SslProtocols protocols = SslProtocols.Tls12 | SslProtocols.Tls13)
    {
        var client = new RawClient();
        await client._tcp.ConnectAsync(IPAddress.Loopback, port);
        client.Stream = new SslStream(client._tcp.GetStream(), false, (_, certificate, chain, _) => TestChain.Shared.Accepts(certificate, chain));
        await client.Stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "10000.mt.eu.iot.dreame.tech",
            EnabledSslProtocols = protocols,
        });
        return client;
    }

    /// <summary>Connects and logs in; returns the client and the broker's return code.</summary>
    public static async Task<(RawClient Client, int Code)> LogInAsync(
        int port, string clientId = "device_412345678", string? password = "0123456789abcdef", int keepAlive = 30)
    {
        var client = await ConnectAsync(port);
        await client.SendAsync(0x10, [
            0, 4, (byte)'M', (byte)'Q', (byte)'T', (byte)'T', 4, (byte)(password is null ? 0x82 : 0xC2), 0, (byte)keepAlive,
            .. Text(clientId), .. Text("412345678"), .. password is null ? [] : Text(password)]);
        var (type, body) = await client.ReadAsync();
        Assert.Equal(0x20, type);
        return (client, body[1]);
    }

    public static byte[] Text(string text) => [(byte)(text.Length >> 8), (byte)text.Length, .. Encoding.UTF8.GetBytes(text)];

    public async Task SendAsync(byte head, byte[] body)
    {
        var packet = new List<byte> { head };
        var left = body.Length;
        do
        {
            packet.Add((byte)((left & 0x7F) | (left > 0x7F ? 0x80 : 0)));
            left >>= 7;
        }
        while (left > 0);
        await Stream.WriteAsync(packet.Concat(body).ToArray());
    }

    public async Task<(byte Type, byte[] Body)> ReadAsync(int milliseconds = 5000)
    {
        using var limit = new CancellationTokenSource(milliseconds);
        var one = new byte[1];
        await Stream.ReadExactlyAsync(one, limit.Token);
        var type = one[0];
        int length = 0, shift = 0;
        do
        {
            await Stream.ReadExactlyAsync(one, limit.Token);
            length |= (one[0] & 0x7F) << shift;
            shift += 7;
        }
        while ((one[0] & 0x80) != 0);

        var body = new byte[length];
        await Stream.ReadExactlyAsync(body, limit.Token);
        return (type, body);
    }

    public async Task ExpectAsync(byte type, byte[] body)
    {
        var (actualType, actualBody) = await ReadAsync();
        Assert.Equal(type, actualType);
        Assert.Equal(body, actualBody);
    }

    /// <summary>Waits until the broker has closed the connection.</summary>
    public async Task ClosedAsync(int milliseconds = 5000)
    {
        using var limit = new CancellationTokenSource(milliseconds);
        var buffer = new byte[1024];
        try
        {
            while (await Stream.ReadAsync(buffer, limit.Token) > 0)
            {
            }
        }
        catch (IOException)
        {
            // Closed, the hard way.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        _tcp.Dispose();
    }
}

/// <summary>The cloud stand-in with one configured robot, and a pretend robot to connect to it.</summary>
internal sealed class CloudRig : IAsyncDisposable
{
    public const uint DeviceId = 412345678;

    private readonly CancellationTokenSource _stop = new();
    private Task? _polling;

    private CloudRig(CloudService service, CloudRobotLink link, DreameRobot robot, CloudSimulator simulator, RecordingLogger log, string dataDir)
    {
        Service = service;
        Link = link;
        Robot = robot;
        Simulator = simulator;
        Log = log;
        DataDir = dataDir;
    }

    public CloudService Service { get; }
    public CloudRobotLink Link { get; }
    public DreameRobot Robot { get; }
    public CloudSimulator Simulator { get; }
    public RecordingLogger Log { get; }
    public string DataDir { get; }

    public static CloudService NewService(string dataDir, ILogger log, CloudBrokerOptions? broker = null) => new(
        new CloudSettings(
            (broker ?? new CloudBrokerOptions()) with { Bind = IPAddress.Loopback, Port = broker?.Port is { } p and not CloudBrokerOptions.DefaultPort ? p : 0 },
            TestChain.Shared.CertificatePath, TestChain.Shared.KeyPath, dataDir,
            new CloudUploadOptions { Bind = IPAddress.Loopback, Port = 0, HttpPort = 0 }),
        log);

    public static CloudSimulatorOptions Client(int port) => new()
    {
        Port = port,
        Root = TestChain.Shared.Root,
        Reconnect = TimeSpan.FromMilliseconds(50),
        Status = TimeSpan.FromMilliseconds(500),
    };

    public static async Task<CloudRig> StartAsync(
        Action<CloudSimulator>? arrange = null, RobotTimings? timings = null, RobotConfig? config = null, bool online = true)
    {
        var log = new RecordingLogger();
        var dataDir = Directory.CreateTempSubdirectory("d2m-cloud-").FullName;
        config ??= new RobotConfig { Connection = RobotConnection.Cloud, DeviceId = DeviceId, Name = "Upstairs" };
        var service = NewService(dataDir, log);
        var link = service.Add(config);
        var robot = new DreameRobot(config, link, log, timings ?? Rig.Quick);
        Assert.True(service.TryStart());

        var simulator = new CloudSimulator(Client(service.Port!.Value));
        arrange?.Invoke(simulator);
        var rig = new CloudRig(service, link, robot, simulator, log, dataDir);
        rig._polling = robot.RunAsync(rig._stop.Token);
        simulator.Start();
        if (online)
        {
            await Rig.UntilAsync(() => robot.Online, 10000);
        }

        return rig;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _polling!;
        await Simulator.DisposeAsync();
        await Service.DisposeAsync();
        Directory.Delete(DataDir, true);
    }
}
