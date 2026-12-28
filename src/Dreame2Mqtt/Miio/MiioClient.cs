using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Miio;

public sealed record MiioClientOptions
{
    /// <summary>How long to wait for one answer.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long to wait for a hello reply.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Extra attempts after the first one times out.</summary>
    public int Retries { get; init; } = 2;

    /// <summary>A handshake older than this is repeated before the next request.</summary>
    public TimeSpan HandshakeLifetime { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// A miIO client for one device. Requests are sent one at a time: the protocol
/// has no way to tell two outstanding requests apart other than the id, and the
/// devices are small.
///
/// Before the first request, and whenever the last contact is too old, it sends
/// a hello to learn the device id and the device's clock, because both go into
/// the header of every request. A request that gets no answer is repeated after
/// a fresh hello, with the id moved up by 100: a device ignores an id it has
/// already seen, so repeating the same id would never be answered.
/// </summary>
public sealed class MiioClient : IRobotLink
{
    public const int Port = 54321;

    // Where python-miio, which is known to work with these robots, starts again at 1.
    private const int MaxId = 9999;

    private readonly MiioCodec _codec;
    private readonly ILogger _log;
    private readonly MiioClientOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly byte[] _buffer = new byte[65535];

    private Socket _socket;
    private IPEndPoint _endpoint;
    private uint _deviceId;
    private uint _stamp;
    private long _stampAt;
    private bool _handshaken;

    // Set by the first answer that decodes with this token. After that, silence
    // is the device's doing and no longer points at the token.
    private bool _everAnswered;
    private int _id;

    public MiioClient(IPEndPoint endpoint, ReadOnlySpan<byte> token, ILogger log, MiioClientOptions? options = null)
    {
        _endpoint = endpoint;
        _codec = new MiioCodec(token);
        _log = log;
        _options = options ?? new MiioClientOptions();
        _socket = NewSocket();

        // Small, like the clients known to work with these robots. A device can
        // ignore an id it saw a moment ago, so two runs should not start from
        // the same number; a request that is ignored is repeated 100 higher.
        _id = Random.Shared.Next(1, 9_000);
    }

    public IPEndPoint Endpoint => _endpoint;

    public uint? DeviceId => _handshaken ? _deviceId : null;

    public void MoveTo(IPAddress address)
    {
        _endpoint = new IPEndPoint(address, _endpoint.Port);
        _handshaken = false;
        _everAnswered = false;
    }

    public async Task<MiioIdentity> HandshakeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await HandshakeCoreAsync(cancellationToken).ConfigureAwait(false);
            return new MiioIdentity(_endpoint.Address, _deviceId, _stamp);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<JsonNode?> SendAsync(
        string method, JsonNode? parameters, MiioCallOptions? options, CancellationToken cancellationToken)
    {
        var timeout = options?.Timeout ?? _options.Timeout;
        var retries = options?.Retries ?? _options.Retries;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MiioException? last = null;
            for (var attempt = 0; attempt <= retries; attempt++)
            {
                if (attempt > 0)
                {
                    _handshaken = false;
                    _id = NextId(100);
                }

                try
                {
                    if (!_handshaken || Stopwatch.GetElapsedTime(_stampAt) > _options.HandshakeLifetime)
                    {
                        await HandshakeCoreAsync(cancellationToken).ConfigureAwait(false);
                    }

                    return await RequestAsync(method, parameters, timeout, cancellationToken).ConfigureAwait(false);
                }
                catch (MiioException ex) when (ex.IsTimeout)
                {
                    last = ex;
                    _log.LogDebug("{Host}: {Method} attempt {Attempt} timed out", _endpoint.Address, method, attempt + 1);
                    if (!ex.AnsweredHello)
                    {
                        // Three hellos went unanswered: the device is not there.
                        // Asking again right away only delays saying so.
                        break;
                    }
                }
            }

            if (last is { AnsweredHello: true } && !_everAnswered)
            {
                // Devices drop requests they cannot verify instead of refusing
                // them, so a wrong token and a stuck device look the same.
                throw new MiioException(
                    $"{_endpoint.Address} answers the hello but not {method}. Either the token is not this device's " +
                    "current one (pairing makes a new one), or the device is not taking requests. A Dreame robot that " +
                    "was paired with the Dreamehome app takes none until it is reset and paired with Xiaomi Home")
                {
                    IsTimeout = true,
                    AnsweredHello = true,
                };
            }

            throw last ?? new MiioException("no answer") { IsTimeout = true };
        }
        finally
        {
            _gate.Release();
        }
    }

    private int NextId(int step = 1)
    {
        var next = _id + step;
        return next >= MaxId || next <= 0 ? 1 : next;
    }

    private async Task HandshakeCoreAsync(CancellationToken cancellationToken)
    {
        var hello = MiioCodec.Hello();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await SendPacketAsync(hello, cancellationToken).ConfigureAwait(false);

            var deadline = Stopwatch.GetTimestamp() + (long)(_options.HandshakeTimeout.TotalSeconds * Stopwatch.Frequency);
            while (true)
            {
                var packet = await ReceiveAsync(deadline, cancellationToken).ConfigureAwait(false);
                if (packet is null)
                {
                    break;
                }

                if (MiioCodec.TryReadHeader(packet, out var header) && header.IsHandshake)
                {
                    NoteStamp(header);
                    _deviceId = header.DeviceId;
                    _handshaken = true;
                    return;
                }
            }
        }

        throw new MiioException(
            $"no hello reply from {_endpoint.Address}. The device is off, has another address, " +
            "or this host is not on the device's own subnet (miIO devices ignore other subnets)")
        {
            IsTimeout = true,
        };
    }

    private async Task<JsonNode?> RequestAsync(
        string method, JsonNode? parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        _id = NextId();
        var id = _id;

        var request = new JsonObject
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters?.DeepClone() ?? new JsonArray(),
        };

        var json = Encoding.UTF8.GetBytes(request.ToJsonString());
        var elapsed = (uint)Stopwatch.GetElapsedTime(_stampAt).TotalSeconds;
        var packet = _codec.Encode(_deviceId, _stamp + elapsed, json);

        _log.LogTrace("{Host} >> {Method} #{Id}", _endpoint.Address, method, id);
        await SendPacketAsync(packet, cancellationToken).ConfigureAwait(false);

        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            var reply = await ReceiveAsync(deadline, cancellationToken).ConfigureAwait(false);
            if (reply is null)
            {
                throw new MiioException($"no answer to {method} from {_endpoint.Address}") { IsTimeout = true, AnsweredHello = true };
            }

            if (!MiioCodec.TryReadHeader(reply, out var peek))
            {
                continue;
            }

            if (peek.IsHandshake)
            {
                // A late hello reply. It still carries the current clock.
                NoteStamp(peek);
                continue;
            }

            var plain = _codec.Decode(reply, out var header);
            NoteStamp(header);
            _everAnswered = true;

            JsonNode? message;
            try
            {
                message = JsonNode.Parse(plain);
            }
            catch (JsonException ex)
            {
                throw new MiioException($"{method}: the answer is not JSON", ex);
            }

            if (message is not JsonObject body || !TryGetId(body, out var replyId) || replyId != id)
            {
                // The answer to a request that was already given up on.
                continue;
            }

            _log.LogTrace("{Host} << {Method} #{Id}", _endpoint.Address, method, id);

            if (body["error"] is JsonObject error)
            {
                var code = error["code"] is JsonValue c && c.TryGetValue<long>(out var parsed) ? parsed : 0;
                throw new MiioDeviceErrorException(code, error["message"]?.ToString() ?? "");
            }

            return body["result"];
        }
    }

    private static bool TryGetId(JsonObject body, out long id)
    {
        id = 0;
        return body["id"] is JsonValue value && value.TryGetValue(out id);
    }

    private void NoteStamp(MiioHeader header)
    {
        _stamp = header.Stamp;
        _stampAt = Stopwatch.GetTimestamp();
    }

    private async Task SendPacketAsync(byte[] packet, CancellationToken cancellationToken)
    {
        try
        {
            await _socket.SendToAsync(packet, SocketFlags.None, _endpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            ResetSocket();
            throw new MiioException($"cannot send to {_endpoint.Address}: {ex.Message}", ex) { IsTimeout = true };
        }
    }

    /// <summary>Returns the next packet from the device, or null once the deadline has passed.</summary>
    private async Task<byte[]?> ReceiveAsync(long deadline, CancellationToken cancellationToken)
    {
        while (true)
        {
            var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
            if (left <= TimeSpan.Zero)
            {
                return null;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(left);

            try
            {
                var result = await _socket
                    .ReceiveFromAsync(_buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token)
                    .ConfigureAwait(false);

                if (result.RemoteEndPoint is IPEndPoint from && from.Address.Equals(_endpoint.Address))
                {
                    return _buffer.AsSpan(0, result.ReceivedBytes).ToArray();
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (SocketException ex)
            {
                // Linux reports an ICMP "port unreachable" for an earlier send here.
                _log.LogDebug("{Host}: receive failed: {Message}", _endpoint.Address, ex.Message);
                ResetSocket();
                return null;
            }
        }
    }

    private static Socket NewSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return socket;
    }

    private void ResetSocket()
    {
        _socket.Dispose();
        _socket = NewSocket();
        _handshaken = false;
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
