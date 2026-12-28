using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Dreame2Mqtt.Miio;

/// <summary>The 32-byte header that starts every miIO packet.</summary>
public readonly record struct MiioHeader(int Length, uint Unknown, uint DeviceId, uint Stamp)
{
    /// <summary>A hello or hello reply: a header with nothing after it.</summary>
    public bool IsHandshake => Length == MiioCodec.HeaderLength;
}

/// <summary>
/// Packs and unpacks miIO packets, the protocol Xiaomi-ecosystem devices speak
/// on UDP port 54321.
///
/// Layout, all big endian:
///   2 bytes  magic 0x2131
///   2 bytes  total length, header included
///   4 bytes  unknown, 0 in requests
///   4 bytes  device id
///   4 bytes  stamp: the device's own clock, in seconds
///  16 bytes  MD5(first 16 bytes + token + encrypted payload)
///   n bytes  payload: JSON, AES-128-CBC with PKCS#7 padding
///
/// The AES key is MD5(token) and the IV is MD5(key + token). A hello is the
/// magic and length followed by 0xff up to 32 bytes.
/// </summary>
public sealed class MiioCodec
{
    public const int HeaderLength = 32;
    public const int TokenLength = 16;
    public const ushort Magic = 0x2131;

    private readonly byte[] _token;
    private readonly byte[] _key;
    private readonly byte[] _iv;

    public MiioCodec(ReadOnlySpan<byte> token)
    {
        if (token.Length != TokenLength)
        {
            throw new ArgumentException($"a miIO token is {TokenLength} bytes, got {token.Length}", nameof(token));
        }

        _token = token.ToArray();
        _key = MD5.HashData(_token);

        Span<byte> keyAndToken = stackalloc byte[_key.Length + _token.Length];
        _key.CopyTo(keyAndToken);
        _token.CopyTo(keyAndToken[_key.Length..]);
        _iv = MD5.HashData(keyAndToken);
    }

    /// <summary>The discovery packet. Any miIO device answers it with its id and clock.</summary>
    public static byte[] Hello()
    {
        var packet = new byte[HeaderLength];
        packet.AsSpan().Fill(0xff);
        BinaryPrimitives.WriteUInt16BigEndian(packet, Magic);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), HeaderLength);
        return packet;
    }

    /// <summary>Parses a 32 character hex token. Returns false for anything else.</summary>
    public static bool TryParseToken(string? text, out byte[] token)
    {
        token = [];
        text = text?.Trim();
        if (text is null || text.Length != TokenLength * 2)
        {
            return false;
        }

        try
        {
            token = Convert.FromHexString(text);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> packet, out MiioHeader header)
    {
        header = default;
        if (packet.Length < HeaderLength || BinaryPrimitives.ReadUInt16BigEndian(packet) != Magic)
        {
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (length < HeaderLength || length > packet.Length)
        {
            return false;
        }

        header = new MiioHeader(
            length,
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(packet[8..]),
            BinaryPrimitives.ReadUInt32BigEndian(packet[12..]));
        return true;
    }

    /// <summary>Builds an encrypted packet around a JSON payload.</summary>
    public byte[] Encode(uint deviceId, uint stamp, ReadOnlySpan<byte> json)
    {
        byte[] encrypted;
        using (var aes = Aes.Create())
        {
            aes.Key = _key;
            encrypted = aes.EncryptCbc(json, _iv, PaddingMode.PKCS7);
        }

        var packet = new byte[HeaderLength + encrypted.Length];
        BinaryPrimitives.WriteUInt16BigEndian(packet, Magic);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), checked((ushort)packet.Length));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), deviceId);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), stamp);
        encrypted.CopyTo(packet, HeaderLength);

        Checksum(packet).CopyTo(packet, 16);
        return packet;
    }

    /// <summary>
    /// Checks and decrypts a packet. Returns the JSON bytes, without the NUL
    /// some firmwares append. Throws <see cref="MiioException"/> when the
    /// checksum does not match, which in practice means a wrong token.
    /// </summary>
    public byte[] Decode(ReadOnlySpan<byte> packet, out MiioHeader header)
    {
        if (!TryReadHeader(packet, out header))
        {
            throw new MiioException("not a miIO packet");
        }

        packet = packet[..header.Length];
        if (header.IsHandshake)
        {
            return [];
        }

        if (!CryptographicOperations.FixedTimeEquals(Checksum(packet), packet.Slice(16, 16)))
        {
            throw new MiioException("checksum mismatch: the token does not belong to this device") { IsTokenProblem = true };
        }

        byte[] plain;
        try
        {
            using var aes = Aes.Create();
            aes.Key = _key;
            plain = aes.DecryptCbc(packet[HeaderLength..], _iv, PaddingMode.PKCS7);
        }
        catch (CryptographicException ex)
        {
            throw new MiioException("payload could not be decrypted", ex) { IsTokenProblem = true };
        }

        var end = plain.Length;
        while (end > 0 && plain[end - 1] == 0)
        {
            end--;
        }

        return end == plain.Length ? plain : plain[..end];
    }

    private byte[] Checksum(ReadOnlySpan<byte> packet)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(packet[..16]);
        md5.AppendData(_token);
        md5.AppendData(packet[HeaderLength..]);
        return md5.GetHashAndReset();
    }
}
