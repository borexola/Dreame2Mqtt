using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cloud;

public sealed record CloudBrokerOptions
{
    /// <summary>The port Dreame's own brokers use, and so the one a robot connects to.</summary>
    public const int DefaultPort = 19973;

    public IPAddress Bind { get; init; } = IPAddress.Any;

    /// <summary>0 picks a free port.</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>The largest packet taken from a robot. Map frames are tens of kilobytes.</summary>
    public int MaxPacket { get; init; } = 1024 * 1024;

    /// <summary>For the TLS handshake and the login together.</summary>
    public TimeSpan LoginTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Connections at the same time, those still logging in included.</summary>
    public int MaxConnections { get; init; } = 64;
}

/// <summary>Who wants to connect. A class, not a record: nothing may print the password by accident.</summary>
public sealed class CloudLogin
{
    public required string ClientId { get; init; }

    /// <summary>The device id in the client id.</summary>
    public required string Did { get; init; }

    public required IPAddress Address { get; init; }
    public string? Username { get; init; }

    /// <summary>A secret: never logged.</summary>
    public string? Password { get; init; }
}

/// <summary>
/// What the broker's owner does with its connections. <see cref="Connected"/>
/// and <see cref="Disconnected"/> are called one at a time, in the order things
/// happened, with the broker's lock held: they must be quick and must not wait.
/// </summary>
public interface ICloudBrokerHandler
{
    /// <summary>Returns null to let the robot in, or the reason to refuse it.</summary>
    Task<string?> AuthorizeAsync(CloudLogin login, CancellationToken cancellationToken);

    void Connected(CloudSession session);

    /// <summary>The robot has gone. Not called for a session that a newer one of the same robot replaced.</summary>
    void Disconnected(CloudSession session, string reason);

    void Subscribed(CloudSession session, string filter);

    Task PublishedAsync(CloudSession session, string topic, int qos, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);

    /// <summary>A connection that never became a session: TLS failed, or the login was refused.</summary>
    void Refused(IPAddress address, string? clientId, string reason);
}

/// <summary>
/// The MQTT 3.1.1 broker over TLS that robots connect to instead of Dreame's.
///
/// It is written out here instead of using MQTTnet's server, which since
/// version 5 is a package of its own. A general broker routes messages between
/// clients, keeps retained messages and queues for absent subscribers; this one
/// must do none of that. Each robot talks to the bridge and to nobody else, a
/// command must never be queued and carried out later, and packets over a limit
/// must be turned away before they are read. What is left is small, and the
/// tests drive it with MQTTnet's client, which is somebody else's reading of
/// the same standard.
/// </summary>
public sealed class CloudBroker : IAsyncDisposable
{
    private const string ClientPrefix = "device_";

    // A login is a few hundred bytes. Whoever has not logged in gets no megabyte.
    private const int MaxLoginPacket = 4096;

    private readonly CloudBrokerOptions _options;
    private readonly CloudCertificate _certificate;
    private readonly ICloudBrokerHandler _handler;
    private readonly ILogger _log;
    private readonly Socket _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, CloudSession> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _connections = [];
    private readonly Lock _sync = new();
    private readonly Task _accepting;

    /// <summary>Starts listening. Throws <see cref="SocketException"/> when the port cannot be had.</summary>
    public CloudBroker(CloudBrokerOptions options, CloudCertificate certificate, ICloudBrokerHandler handler, ILogger log)
    {
        _options = options;
        _certificate = certificate;
        _handler = handler;
        _log = log;
        _listener = new Socket(options.Bind.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            _listener.Bind(new IPEndPoint(options.Bind, options.Port));
            _listener.Listen(16);
        }
        catch
        {
            _listener.Dispose();
            _stop.Dispose();
            throw;
        }

        Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
        _accepting = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // Such as a client that was gone before it was accepted, or no file handles left.
                _log.LogDebug("Accepting a connection failed: {Message}", ex.Message);
                await Task.Delay(100).ConfigureAwait(false);
                continue;
            }

            lock (_sync)
            {
                if (_connections.Count >= _options.MaxConnections)
                {
                    _log.LogDebug("Too many connections; one from {Address} is turned away", socket.RemoteEndPoint);
                    socket.Dispose();
                    continue;
                }

                var connection = Task.Run(() => ServeAsync(socket));
                _connections.Add(connection);
                _ = connection.ContinueWith(
                    done =>
                    {
                        lock (_sync)
                        {
                            _connections.Remove(done);
                        }
                    },
                    TaskScheduler.Default);
            }
        }
    }

    private async Task ServeAsync(Socket socket)
    {
        using var _ = socket;
        IPAddress address, local;
        try
        {
            socket.NoDelay = true;
            address = ((IPEndPoint)socket.RemoteEndPoint!).Address;
            local = ((IPEndPoint)socket.LocalEndPoint!).Address;
        }
        catch (SocketException)
        {
            return;
        }

        await using var tls = new SslStream(new NetworkStream(socket, false), false);
        CloudSession? session = null;
        try
        {
            session = await LogInAsync(tls, address, local).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException or SocketException
                                       or MqttProtocolException or ObjectDisposedException)
        {
            if (!_stop.IsCancellationRequested)
            {
                _handler.Refused(address, null, ex switch
                {
                    OperationCanceledException => "it did not log in in time",
                    AuthenticationException => $"the TLS handshake failed: {ex.InnerException?.Message ?? ex.Message}",
                    _ when !tls.IsAuthenticated => $"the connection ended during the TLS handshake: {ex.Message}",
                    _ => ex.Message,
                });
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Logging in a connection from {Address} failed", address);
        }

        if (session is null)
        {
            return;
        }

        var reason = "the bridge is stopping";
        try
        {
            reason = await session.RunAsync(_handler, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // The reason is already the right one.
        }
        catch (MqttProtocolException ex)
        {
            reason = ex.Message;
            _log.LogWarning("Dropping {ClientId} at {Address}: {Message}", session.ClientId, address, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            reason = "the connection was lost";
        }
        catch (Exception ex)
        {
            reason = "a fault in the bridge";
            _log.LogError(ex, "{ClientId}: serving the connection failed", session.ClientId);
        }
        finally
        {
            session.Close();
            lock (_sync)
            {
                // A robot that reconnects is often back before its old connection
                // is noticed to be dead. The end of the old one is then no news.
                if (_sessions.GetValueOrDefault(session.ClientId) == session)
                {
                    _sessions.Remove(session.ClientId);
                    _handler.Disconnected(session, reason);
                }
            }
        }
    }

    /// <summary>TLS, then CONNECT. Returns null when the login was refused.</summary>
    private async Task<CloudSession?> LogInAsync(SslStream tls, IPAddress address, IPAddress local)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(_options.LoginTimeout);

        await tls.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificateContext = _certificate.Context,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            },
            limit.Token).ConfigureAwait(false);

        var packet = await MqttPacket.ReadAsync(tls, MaxLoginPacket, limit.Token).ConfigureAwait(false);
        if (packet.Type != MqttPacketType.Connect)
        {
            throw new MqttProtocolException("the first packet is not a login");
        }

        var connect = MqttConnect.Parse(packet.Body);
        async Task<CloudSession?> RefuseAsync(byte code, string reason)
        {
            _handler.Refused(address, connect.ClientId.Length > 0 ? connect.ClientId : null, reason);
            await tls.WriteAsync(MqttPacket.Write(MqttPacketType.ConnAck, 0, [0, code]), limit.Token).ConfigureAwait(false);
            await tls.ShutdownAsync().ConfigureAwait(false);
            return null;
        }

        if (connect.ProtocolLevel != 4)
        {
            return await RefuseAsync(1, "it does not speak MQTT 3.1.1").ConfigureAwait(false);
        }

        if (DidOf(connect.ClientId) is not { } did)
        {
            return await RefuseAsync(2, "it is not a robot (robots log in as device_<device id>)").ConfigureAwait(false);
        }

        var login = new CloudLogin
        {
            ClientId = connect.ClientId,
            Did = did,
            Address = address,
            Username = connect.Username,
            Password = connect.Password,
        };
        if (await _handler.AuthorizeAsync(login, limit.Token).ConfigureAwait(false) is { } refusal)
        {
            return await RefuseAsync(5, refusal).ConfigureAwait(false);
        }

        var session = new CloudSession(tls, connect, did, address, local, _options);
        await session.AcceptAsync(limit.Token).ConfigureAwait(false);

        CloudSession? old;
        lock (_sync)
        {
            old = _sessions.GetValueOrDefault(session.ClientId);
            _sessions[session.ClientId] = session;
            _handler.Connected(session);
        }

        if (old is not null)
        {
            _log.LogDebug("{ClientId} connected again from {Address}; the old connection is closed", session.ClientId, address);
            old.Close();
        }

        return session;
    }

    /// <summary>The device id in <c>device_&lt;did&gt;</c>, or null when it is not such a client id.</summary>
    internal static string? DidOf(string clientId)
    {
        // Inferred: the device ids seen are plain numbers (Dreame-local's findings).
        // A minus sign is let through too, so that such a robot at least shows up.
        if (!clientId.StartsWith(ClientPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var did = clientId[ClientPrefix.Length..];
        return long.TryParse(did, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            && number.ToString(CultureInfo.InvariantCulture) == did
            ? did
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Dispose();
        await _accepting.ConfigureAwait(false);

        Task[] open;
        lock (_sync)
        {
            foreach (var session in _sessions.Values)
            {
                session.Close();
            }

            open = [.. _connections];
        }

        await Task.WhenAll(open).ConfigureAwait(false);
        _stop.Dispose();
    }
}

/// <summary>One logged-in robot's connection.</summary>
public sealed class CloudSession
{
    private readonly SslStream _stream;
    private readonly CloudBrokerOptions _options;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private readonly Lock _sync = new();
    private readonly List<string> _filters = [];
    private readonly HashSet<ushort> _received = [];
    private ushort _lastId;

    internal CloudSession(SslStream stream, MqttConnect connect, string did, IPAddress address, IPAddress local, CloudBrokerOptions options)
    {
        _stream = stream;
        _options = options;
        ClientId = connect.ClientId;
        Did = did;
        Address = address;
        LocalAddress = local;
        KeepAlive = TimeSpan.FromSeconds(connect.KeepAliveSeconds);
        CleanSession = connect.CleanSession;
        Tls = $"{stream.SslProtocol} {stream.NegotiatedCipherSuite}";
        ServerName = stream.TargetHostName;
    }

    public string ClientId { get; }

    public string Did { get; }

    public IPAddress Address { get; }

    /// <summary>The address this end of the connection is on: where upload URLs point.</summary>
    public IPAddress LocalAddress { get; }

    public DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;

    public TimeSpan KeepAlive { get; }

    public bool CleanSession { get; }

    /// <summary>The TLS version and cipher agreed on.</summary>
    public string Tls { get; }

    /// <summary>The host name the robot asked for (SNI).</summary>
    public string ServerName { get; }

    public bool IsSubscribed(string topic)
    {
        lock (_sync)
        {
            return _filters.Exists(filter => Matches(filter, topic));
        }
    }

    internal Task AcceptAsync(CancellationToken cancellationToken) =>
        // Never "session present": nothing is kept for a robot that is away, so it has to subscribe again.
        WriteAsync(MqttPacket.Write(MqttPacketType.ConnAck, 0, [0, 0]), cancellationToken);

    /// <summary>Serves the connection until it ends, and says why it did.</summary>
    internal async Task<string> RunAsync(ICloudBrokerHandler handler, CancellationToken cancellationToken)
    {
        // The standard: gone when silent for one and a half times the keepalive.
        // A client may ask for none (0), and is then given ten minutes.
        var patience = KeepAlive > TimeSpan.Zero ? KeepAlive * 1.5 : TimeSpan.FromMinutes(10);

        while (true)
        {
            MqttPacket packet;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token))
            {
                limit.CancelAfter(patience);
                try
                {
                    packet = await MqttPacket.ReadAsync(_stream, _options.MaxPacket, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_closed.IsCancellationRequested)
                {
                    return $"nothing came from the robot for {patience.TotalSeconds:0} seconds";
                }
            }

            switch (packet.Type)
            {
                case MqttPacketType.Publish:
                    await ReceiveAsync(packet, handler, cancellationToken).ConfigureAwait(false);
                    break;

                case MqttPacketType.PubRel:
                    var released = new MqttReader(packet.Body).UInt16();
                    _received.Remove(released);
                    await WriteAsync(MqttPacket.WriteId(MqttPacketType.PubComp, 0, released), cancellationToken).ConfigureAwait(false);
                    break;

                case MqttPacketType.PubRec:
                    // The second half of a QoS 2 message to the robot.
                    var taken = new MqttReader(packet.Body).UInt16();
                    await WriteAsync(MqttPacket.WriteId(MqttPacketType.PubRel, 2, taken), cancellationToken).ConfigureAwait(false);
                    break;

                case MqttPacketType.PubAck or MqttPacketType.PubComp:
                    // Whether a command arrived is told by the robot's answer to it.
                    break;

                case MqttPacketType.Subscribe:
                    await SubscribeAsync(packet, handler, cancellationToken).ConfigureAwait(false);
                    break;

                case MqttPacketType.Unsubscribe:
                    await UnsubscribeAsync(packet, cancellationToken).ConfigureAwait(false);
                    break;

                case MqttPacketType.PingReq:
                    await WriteAsync(MqttPacket.Write(MqttPacketType.PingResp, 0, []), cancellationToken).ConfigureAwait(false);
                    break;

                case MqttPacketType.Disconnect:
                    return "the robot disconnected";

                default:
                    throw new MqttProtocolException($"an unexpected packet of type {(int)packet.Type}");
            }
        }
    }

    private async Task ReceiveAsync(MqttPacket packet, ICloudBrokerHandler handler, CancellationToken cancellationToken)
    {
        // The retain flag (bit 0) is ignored: there is nobody to keep a message for.
        var qos = (packet.Flags >> 1) & 3;
        var (topic, id, offset) = Head(packet.Body, qos);

        if (qos == 1)
        {
            await WriteAsync(MqttPacket.WriteId(MqttPacketType.PubAck, 0, id), cancellationToken).ConfigureAwait(false);
        }
        else if (qos == 2)
        {
            // Handed on when it first arrives; the id is remembered until the
            // robot releases it, so that a repeat is acknowledged and no more.
            var first = _received.Add(id);
            await WriteAsync(MqttPacket.WriteId(MqttPacketType.PubRec, 0, id), cancellationToken).ConfigureAwait(false);
            if (!first)
            {
                return;
            }
        }

        await handler.PublishedAsync(this, topic, qos, packet.Body.AsMemory(offset), cancellationToken).ConfigureAwait(false);

        static (string Topic, ushort Id, int Offset) Head(byte[] body, int qos)
        {
            if (qos == 3)
            {
                throw new MqttProtocolException("a message with QoS 3");
            }

            var reader = new MqttReader(body);
            var topic = reader.Text();
            if (topic.Length == 0 || topic.AsSpan().ContainsAny('+', '#'))
            {
                throw new MqttProtocolException("a message without a proper topic");
            }

            var id = qos > 0 ? reader.UInt16() : (ushort)0;
            return (topic, id, body.Length - reader.Rest.Length);
        }
    }

    private async Task SubscribeAsync(MqttPacket packet, ICloudBrokerHandler handler, CancellationToken cancellationToken)
    {
        var (id, filters) = Read(packet.Body);
        lock (_sync)
        {
            _filters.AddRange(filters.Select(f => f.Filter).Except(_filters).ToList());
            if (_filters.Count > 64)
            {
                throw new MqttProtocolException("too many subscriptions");
            }
        }

        byte[] answer = [(byte)(id >> 8), (byte)id, .. filters.Select(f => f.Qos)];
        await WriteAsync(MqttPacket.Write(MqttPacketType.SubAck, 0, answer), cancellationToken).ConfigureAwait(false);
        foreach (var (filter, _) in filters)
        {
            handler.Subscribed(this, filter);
        }

        static (ushort Id, List<(string Filter, byte Qos)> Filters) Read(byte[] body)
        {
            var reader = new MqttReader(body);
            var id = reader.UInt16();
            var filters = new List<(string, byte)>();
            while (!reader.AtEnd)
            {
                var filter = reader.Text();
                var qos = reader.Byte();
                if (filter.Length == 0 || qos > 2 || filters.Count == 64)
                {
                    throw new MqttProtocolException("a malformed subscription");
                }

                filters.Add((filter, qos));
            }

            return filters.Count > 0 ? (id, filters) : throw new MqttProtocolException("a subscription to nothing");
        }
    }

    private Task UnsubscribeAsync(MqttPacket packet, CancellationToken cancellationToken)
    {
        var reader = new MqttReader(packet.Body);
        var id = reader.UInt16();
        while (!reader.AtEnd)
        {
            var filter = reader.Text();
            lock (_sync)
            {
                _filters.Remove(filter);
            }
        }

        return WriteAsync(MqttPacket.WriteId(MqttPacketType.UnsubAck, 0, id), cancellationToken);
    }

    /// <summary>
    /// Sends a message to the robot. False when it has not subscribed to the
    /// topic or the connection broke; the message is then not kept for later.
    /// It is sent once: MQTT only repeats a message on a resumed session, and
    /// there are none here, so a command cannot arrive twice.
    /// </summary>
    public async Task<bool> SendAsync(string topic, string payload, int qos, CancellationToken cancellationToken)
    {
        if (!IsSubscribed(topic))
        {
            return false;
        }

        ushort id = 0;
        if (qos > 0)
        {
            lock (_sync)
            {
                id = _lastId = (ushort)(_lastId % ushort.MaxValue + 1);
            }
        }

        try
        {
            await WriteAsync(MqttPacket.WritePublish(topic, Encoding.UTF8.GetBytes(payload), qos, id), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    private async Task WriteAsync(byte[] packet, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Not the caller's token: a packet cut off half way would garble
            // everything after it. A robot that takes nothing any more is dropped.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(_options.WriteTimeout);
            try
            {
                await _stream.WriteAsync(packet, limit.Token).ConfigureAwait(false);
            }
            catch
            {
                Close();
                throw;
            }
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>Ends the connection. The loop that serves it notices and cleans up.</summary>
    internal void Close() => _ = _closed.CancelAsync();

    /// <summary>MQTT's topic filters: <c>+</c> is one level, <c>#</c> the rest.</summary>
    internal static bool Matches(string filter, string topic)
    {
        var wanted = filter.Split('/');
        var levels = topic.Split('/');
        for (var i = 0; i < wanted.Length; i++)
        {
            if (wanted[i] == "#")
            {
                return true;
            }

            if (i >= levels.Length || (wanted[i] != "+" && wanted[i] != levels[i]))
            {
                return false;
            }
        }

        return wanted.Length == levels.Length;
    }
}
