using System.Buffers.Binary;
using System.Text;

namespace Dreame2Mqtt.Cloud;

/// <summary>The MQTT 3.1.1 control packets the broker reads or writes.</summary>
internal enum MqttPacketType
{
    Connect = 1,
    ConnAck = 2,
    Publish = 3,
    PubAck = 4,
    PubRec = 5,
    PubRel = 6,
    PubComp = 7,
    Subscribe = 8,
    SubAck = 9,
    Unsubscribe = 10,
    UnsubAck = 11,
    PingReq = 12,
    PingResp = 13,
    Disconnect = 14,
}

/// <summary>The peer sent something MQTT does not allow, or more than is accepted.</summary>
internal sealed class MqttProtocolException(string message) : Exception(message);

/// <summary>One packet as it came: the type, the four flag bits, and everything after the length.</summary>
internal readonly record struct MqttPacket(MqttPacketType Type, int Flags, byte[] Body)
{
    /// <summary>Reads one packet. Throws <see cref="EndOfStreamException"/> when the peer has gone.</summary>
    public static async Task<MqttPacket> ReadAsync(Stream stream, int maxLength, CancellationToken cancellationToken)
    {
        var one = new byte[1];
        await stream.ReadExactlyAsync(one, cancellationToken).ConfigureAwait(false);
        var first = one[0];

        int length = 0, shift = 0;
        do
        {
            if (shift > 21)
            {
                throw new MqttProtocolException("the packet length is malformed");
            }

            await stream.ReadExactlyAsync(one, cancellationToken).ConfigureAwait(false);
            length |= (one[0] & 0x7F) << shift;
            shift += 7;
        }
        while ((one[0] & 0x80) != 0);

        // Checked before anything is allocated for it.
        if (length > maxLength)
        {
            throw new MqttProtocolException($"a packet of {length} bytes is over the limit of {maxLength}");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        return new MqttPacket((MqttPacketType)(first >> 4), first & 0x0F, body);
    }

    public static byte[] Write(MqttPacketType type, int flags, ReadOnlySpan<byte> body)
    {
        Span<byte> length = stackalloc byte[4];
        var count = 0;
        var left = body.Length;
        do
        {
            var digit = (byte)(left & 0x7F);
            left >>= 7;
            length[count++] = (byte)(left > 0 ? digit | 0x80 : digit);
        }
        while (left > 0);

        var packet = new byte[1 + count + body.Length];
        packet[0] = (byte)(((int)type << 4) | flags);
        length[..count].CopyTo(packet.AsSpan(1));
        body.CopyTo(packet.AsSpan(1 + count));
        return packet;
    }

    /// <summary>An acknowledgement: a packet that is only a packet id.</summary>
    public static byte[] WriteId(MqttPacketType type, int flags, ushort id) => Write(type, flags, [(byte)(id >> 8), (byte)id]);

    public static byte[] WritePublish(string topic, ReadOnlySpan<byte> payload, int qos, ushort id)
    {
        var name = Encoding.UTF8.GetBytes(topic);
        var body = new byte[2 + name.Length + (qos > 0 ? 2 : 0) + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(body, (ushort)name.Length);
        name.CopyTo(body.AsSpan(2));
        var at = 2 + name.Length;
        if (qos > 0)
        {
            BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(at), id);
            at += 2;
        }

        payload.CopyTo(body.AsSpan(at));
        return Write(MqttPacketType.Publish, qos << 1, body);
    }
}

/// <summary>Walks through a packet's body. Running past its end is a protocol error, not a crash.</summary>
internal ref struct MqttReader(ReadOnlySpan<byte> body)
{
    private static readonly UTF8Encoding Strict = new(false, true);

    private ReadOnlySpan<byte> _left = body;

    public readonly bool AtEnd => _left.IsEmpty;

    public readonly ReadOnlySpan<byte> Rest => _left;

    public byte Byte() => Take(1)[0];

    public ushort UInt16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));

    public ReadOnlySpan<byte> Binary() => Take(UInt16());

    public string Text()
    {
        try
        {
            return Strict.GetString(Binary());
        }
        catch (DecoderFallbackException)
        {
            throw new MqttProtocolException("a text field is not UTF-8");
        }
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count > _left.Length)
        {
            throw new MqttProtocolException("a packet ends before its content does");
        }

        var taken = _left[..count];
        _left = _left[count..];
        return taken;
    }
}

/// <summary>What a CONNECT packet says. A class, not a record: nothing may print the password by accident.</summary>
internal sealed class MqttConnect
{
    public required int ProtocolLevel { get; init; }
    public required string ClientId { get; init; }
    public required int KeepAliveSeconds { get; init; }
    public required bool CleanSession { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }

    public static MqttConnect Parse(byte[] body)
    {
        var reader = new MqttReader(body);
        var protocol = reader.Text();
        int level = reader.Byte();
        if (protocol != "MQTT" || level != 4)
        {
            // Only 3.1.1 has the layout read below.
            return new MqttConnect { ProtocolLevel = protocol == "MQTT" && level != 4 ? level : 0, ClientId = "", KeepAliveSeconds = 0, CleanSession = true };
        }

        int flags = reader.Byte();
        int keepAlive = reader.UInt16();
        var clientId = reader.Text();
        if ((flags & 0x04) != 0)
        {
            // The last will. Nobody but this bridge listens, and it sees for itself when the robot goes.
            reader.Text();
            reader.Binary();
        }

        return new MqttConnect
        {
            ProtocolLevel = level,
            ClientId = clientId,
            KeepAliveSeconds = keepAlive,
            CleanSession = (flags & 0x02) != 0,
            Username = (flags & 0x80) != 0 ? reader.Text() : null,

            // MQTT allows any bytes here; Latin-1 keeps them all apart.
            Password = (flags & 0x40) != 0 ? Encoding.Latin1.GetString(reader.Binary()) : null,
        };
    }
}
