using System.Text;
using Dreame2Mqtt.Miio;

namespace Dreame2Mqtt.Tests;

public class MiioCodecTests
{
    private static readonly byte[] Token = Convert.FromHexString("00112233445566778899aabbccddeeff");

    // Produced by tools/protocol-vectors/vector.js with Node's crypto,
    // independently of this code: device 412345678, stamp 123456.
    private const string ReferencePacket =
        "21310050000000001893e54e0001e240fdf13b549aff0d077a80a8044abfba81a5516ec6151955dc2bb2d43e7c84c183" +
        "52a39a7f22fd2903d282a5783c6d56ac8c9c7629130a25fac17d38175c1a7799";

    private const string ReferenceJson = "{\"id\":1,\"method\":\"miIO.info\",\"params\":[]}";

    [Fact]
    public void Encode_matches_the_reference_packet()
    {
        var packet = new MiioCodec(Token).Encode(412345678, 123456, Encoding.UTF8.GetBytes(ReferenceJson));

        Assert.Equal(ReferencePacket, Convert.ToHexStringLower(packet));
    }

    [Fact]
    public void Decode_reads_the_reference_packet()
    {
        var plain = new MiioCodec(Token).Decode(Convert.FromHexString(ReferencePacket), out var header);

        Assert.Equal(ReferenceJson, Encoding.UTF8.GetString(plain));
        Assert.Equal(412345678u, header.DeviceId);
        Assert.Equal(123456u, header.Stamp);
        Assert.Equal(80, header.Length);
        Assert.False(header.IsHandshake);
    }

    [Fact]
    public void Decode_strips_the_nul_some_firmwares_append()
    {
        var codec = new MiioCodec(Token);
        var packet = codec.Encode(1, 2, Encoding.UTF8.GetBytes("{\"id\":7,\"result\":[\"ok\"]}\0"));

        Assert.Equal("{\"id\":7,\"result\":[\"ok\"]}", Encoding.UTF8.GetString(codec.Decode(packet, out _)));
    }

    [Fact]
    public void Decode_with_another_token_is_a_token_problem()
    {
        var other = new MiioCodec(Convert.FromHexString("ffeeddccbbaa99887766554433221100"));

        var ex = Assert.Throws<MiioException>(() => other.Decode(Convert.FromHexString(ReferencePacket), out _));

        Assert.True(ex.IsTokenProblem);
    }

    [Fact]
    public void Decode_rejects_a_tampered_payload()
    {
        var packet = Convert.FromHexString(ReferencePacket);
        packet[40] ^= 0x01;

        Assert.Throws<MiioException>(() => new MiioCodec(Token).Decode(packet, out _));
    }

    [Fact]
    public void Hello_is_the_documented_32_bytes()
    {
        Assert.Equal("21310020" + new string('f', 56), Convert.ToHexStringLower(MiioCodec.Hello()));
        Assert.True(MiioCodec.TryReadHeader(MiioCodec.Hello(), out var header));
        Assert.True(header.IsHandshake);
    }

    [Theory]
    [InlineData(new byte[] { 0x21, 0x31, 0x00, 0x20 })]
    [InlineData(new byte[0])]
    public void TryReadHeader_refuses_short_packets(byte[] packet)
    {
        Assert.False(MiioCodec.TryReadHeader(packet, out _));
    }

    [Fact]
    public void TryReadHeader_refuses_a_length_beyond_the_packet()
    {
        var packet = MiioCodec.Hello();
        packet[3] = 0x40;

        Assert.False(MiioCodec.TryReadHeader(packet, out _));
    }

    [Theory]
    [InlineData("00112233445566778899aabbccddeeff", true)]
    [InlineData("  00112233445566778899AABBCCDDEEFF\n", true)]
    [InlineData("00112233445566778899aabbccddee", false)]
    [InlineData("zz112233445566778899aabbccddeeff", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TryParseToken_takes_32_hex_characters_only(string? text, bool expected)
    {
        Assert.Equal(expected, MiioCodec.TryParseToken(text, out var token));
        Assert.Equal(expected ? 16 : 0, token.Length);
    }

    [Fact]
    public void A_token_of_the_wrong_size_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new MiioCodec(new byte[8]));
    }
}
