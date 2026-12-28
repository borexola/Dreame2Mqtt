using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Dreame2Mqtt.Miio;

/// <summary>A device that answered a hello.</summary>
/// <param name="TokenExposed">
/// True when the reply carries a token instead of filler. Only a device that
/// has not been set up yet (still its own access point) does that.
/// </param>
public sealed record MiioFound(IPAddress Address, uint DeviceId, uint Stamp, bool TokenExposed);

/// <summary>
/// Finds miIO devices by sending the hello packet to broadcast addresses and,
/// optionally, to every address of a subnet. A device only answers senders on
/// its own subnet, so this has to run on the same network as the devices.
/// </summary>
public static class MiioDiscovery
{
    /// <summary>The largest subnet that is swept address by address.</summary>
    public const int MaxSweepHosts = 4096;

    public static async Task<IReadOnlyList<MiioFound>> ScanAsync(
        IEnumerable<IPAddress> targets, TimeSpan wait, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.EnableBroadcast = true;
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));

        var hello = MiioCodec.Hello();
        var found = new Dictionary<IPAddress, MiioFound>();
        var list = targets.Distinct().ToList();

        using var listening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var receiver = ReceiveAsync(socket, found, listening.Token, cancellationToken);

        // Twice: UDP to a sleeping Wi-Fi device is often lost the first time.
        for (var round = 0; round < 2; round++)
        {
            foreach (var target in list)
            {
                try
                {
                    await socket.SendToAsync(hello, SocketFlags.None, new IPEndPoint(target, MiioClient.Port), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // No route to that address, or broadcast refused on this interface.
                }

                if (list.Count > 16)
                {
                    await Task.Delay(2, cancellationToken).ConfigureAwait(false);
                }
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        // The wait counts from the last hello, however long the sweep took.
        listening.CancelAfter(wait);
        await receiver.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return [.. found.Values.OrderBy(f => f.Address.ToString(), StringComparer.Ordinal)];
    }

    private static async Task ReceiveAsync(
        Socket socket, Dictionary<IPAddress, MiioFound> found, CancellationToken listening, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        while (!listening.IsCancellationRequested)
        {
            try
            {
                var result = await socket
                    .ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), listening)
                    .ConfigureAwait(false);

                var packet = buffer.AsSpan(0, result.ReceivedBytes);
                if (result.RemoteEndPoint is not IPEndPoint from
                    || !MiioCodec.TryReadHeader(packet, out var header)
                    || !header.IsHandshake
                    || header.DeviceId == 0xffffffff)
                {
                    // 0xffffffff is our own hello, seen again through a broadcast.
                    continue;
                }

                var token = packet.Slice(16, 16);
                var exposed = token.ContainsAnyExcept((byte)0xff) && token.ContainsAnyExcept((byte)0x00);
                found[from.Address] = new MiioFound(from.Address, header.DeviceId, header.Stamp, exposed);
            }
            catch (OperationCanceledException)
            {
                // The listening time is over, or the caller gave up.
                return;
            }
            catch (SocketException)
            {
                // An ICMP error for one of the sends. Keep listening.
            }
        }
    }

    /// <summary>The broadcast address of every IPv4 network this host is on, plus the global one.</summary>
    public static IReadOnlyList<IPAddress> LocalBroadcasts()
    {
        var result = new List<IPAddress> { IPAddress.Broadcast };
        foreach (var (address, prefix) in LocalNetworks())
        {
            result.Add(BroadcastOf(address, prefix));
        }

        return [.. result.Distinct()];
    }

    /// <summary>Every IPv4 address and prefix length of this host's active, non-loopback interfaces.</summary>
    public static IReadOnlyList<(IPAddress Address, int Prefix)> LocalNetworks()
    {
        var result = new List<(IPAddress, int)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && unicast.PrefixLength is > 0 and < 32)
                    {
                        result.Add((unicast.Address, unicast.PrefixLength));
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Without interface information only the global broadcast is left.
        }

        return result;
    }

    public static IPAddress BroadcastOf(IPAddress address, int prefix)
    {
        var value = ToUInt32(address);
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return FromUInt32(value | ~mask);
    }

    /// <summary>
    /// Expands "192.168.1.0/24" to its host addresses. A bare address is returned
    /// as it is. Throws <see cref="FormatException"/> for anything else, or for
    /// a subnet larger than <see cref="MaxSweepHosts"/>.
    /// </summary>
    public static IReadOnlyList<IPAddress> ExpandSubnet(string text)
    {
        text = text.Trim();
        var slash = text.IndexOf('/');
        if (slash < 0)
        {
            return IPAddress.TryParse(text, out var single) && single.AddressFamily == AddressFamily.InterNetwork
                ? [single]
                : throw new FormatException($"'{text}' is not an IPv4 address or subnet");
        }

        if (!IPAddress.TryParse(text[..slash], out var address)
            || address.AddressFamily != AddressFamily.InterNetwork
            || !int.TryParse(text[(slash + 1)..], out var prefix)
            || prefix is < 1 or > 32)
        {
            throw new FormatException($"'{text}' is not an IPv4 subnet such as 192.168.1.0/24");
        }

        var count = prefix == 32 ? 1 : 1L << (32 - prefix);
        if (count > MaxSweepHosts)
        {
            throw new FormatException($"'{text}' has more than {MaxSweepHosts} addresses; use a smaller subnet");
        }

        var mask = uint.MaxValue << (32 - prefix);
        var network = ToUInt32(address) & mask;
        if (prefix >= 31)
        {
            return [.. Enumerable.Range(0, (int)count).Select(i => FromUInt32(network + (uint)i))];
        }

        // Skip the network and broadcast addresses.
        return [.. Enumerable.Range(1, (int)count - 2).Select(i => FromUInt32(network + (uint)i))];
    }

    private static uint ToUInt32(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private static IPAddress FromUInt32(uint value) =>
        new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
}
