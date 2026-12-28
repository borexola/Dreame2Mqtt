using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Dreame2Mqtt.Miio;

/// <summary>
/// A <see cref="SimulatedRobot"/> on the local network: a miIO device on a UDP
/// port that answers the hello, <c>miIO.info</c> and the three MIoT calls.
/// </summary>
public sealed class MiioSimulator : SimulatedRobot, IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly MiioCodec _codec;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly Queue<long> _recentIds = new();
    private readonly Lock _sync = new();

    public MiioSimulator(ReadOnlySpan<byte> token, int port = 0, uint deviceId = 412345678, IPAddress? bind = null)
        : base(deviceId, Convert.ToHexStringLower(token))
    {
        _codec = new MiioCodec(token);
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(bind ?? IPAddress.Loopback, port));
        _loop = Task.Run(RunAsync);
    }

    public IPEndPoint Endpoint => (IPEndPoint)_socket.LocalEndPoint!;

    /// <summary>Requests to swallow without answering, to stand in for lost packets.</summary>
    public int DropRequests { get; set; }

    /// <summary>Goes silent once this many requests have been answered: a robot that drops off Wi-Fi.</summary>
    public int? SilentAfter { get; set; }

    private uint Stamp => (uint)Stopwatch.GetElapsedTime(_startedAt).TotalSeconds + 1000;

    private async Task RunAsync()
    {
        var buffer = new byte[65535];
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var received = await _socket
                    .ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token)
                    .ConfigureAwait(false);
                var packet = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
                var reply = Handle(packet);
                if (reply is not null)
                {
                    await _socket.SendToAsync(reply, SocketFlags.None, received.RemoteEndPoint, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // A client went away mid-exchange.
            }
        }
    }

    private byte[]? Handle(byte[] packet)
    {
        if (Silent || !MiioCodec.TryReadHeader(packet, out var header))
        {
            return null;
        }

        if (header.IsHandshake)
        {
            // A set-up device answers with its id and clock, and hides its token.
            var hello = new byte[MiioCodec.HeaderLength];
            hello[0] = 0x21;
            hello[1] = 0x31;
            hello[3] = MiioCodec.HeaderLength;
            WriteUInt32(hello, 8, DeviceId);
            WriteUInt32(hello, 12, Stamp);
            return hello;
        }

        byte[] plain;
        try
        {
            plain = _codec.Decode(packet, out _);
        }
        catch (MiioException)
        {
            // A real device stays silent when the checksum is wrong.
            return null;
        }

        if (JsonNode.Parse(plain) is not JsonObject request || request["id"] is not JsonValue idValue
            || !idValue.TryGetValue<long>(out var id))
        {
            return null;
        }

        lock (_sync)
        {
            // Like the real thing: an id seen a moment ago is not answered again.
            if (_recentIds.Contains(id))
            {
                return null;
            }

            _recentIds.Enqueue(id);
            while (_recentIds.Count > 64)
            {
                _recentIds.Dequeue();
            }

            if (DropRequests > 0)
            {
                DropRequests--;
                return null;
            }
        }

        Requests.Enqueue(request);
        if (SilentAfter is { } limit && Requests.Count > limit)
        {
            Silent = true;
            return null;
        }

        if (NoInfo && request["method"]?.ToString() == "miIO.info")
        {
            return null;
        }

        var response = Answer(request, id);
        return _codec.Encode(DeviceId, Stamp, Encoding.UTF8.GetBytes(response.ToJsonString()));
    }

    private static void WriteUInt32(byte[] target, int offset, uint value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _socket.Dispose();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Already stopped.
        }

        _stop.Dispose();
    }
}
