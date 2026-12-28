using System.Net;
using System.Text.Json.Nodes;

namespace Dreame2Mqtt.Miio;

/// <summary>What a device says about itself in a hello reply.</summary>
public sealed record MiioIdentity(IPAddress Address, uint DeviceId, uint Stamp);

public sealed record MiioCallOptions(TimeSpan? Timeout = null, int? Retries = null);

/// <summary>
/// The request/response surface the rest of the bridge needs from a robot. The
/// methods and their parameters are MIoT's, whichever way they travel: miIO
/// over UDP (<see cref="MiioClient"/>), or the robot's own cloud connection
/// taken over by this bridge (<c>CloudRobotLink</c>).
/// </summary>
public interface IRobotLink : IAsyncDisposable
{
    /// <summary>Where the device is right now. Changes when it is found again on another address.</summary>
    IPEndPoint Endpoint { get; }

    /// <summary>Known after the first handshake.</summary>
    uint? DeviceId { get; }

    /// <summary>Checks that the device is there.</summary>
    Task<MiioIdentity> HandshakeAsync(CancellationToken cancellationToken);

    /// <summary>Sends one request and returns its <c>result</c>.</summary>
    Task<JsonNode?> SendAsync(string method, JsonNode? parameters, MiioCallOptions? options, CancellationToken cancellationToken);

    /// <summary>Points the client at another address, after the device changed its lease.</summary>
    void MoveTo(IPAddress address);
}

/// <summary>What a robot told about itself without being asked. A field is null until it did.</summary>
public sealed record RobotIdentity(string? Model = null, string? Firmware = null, string? Mac = null);

/// <summary>
/// A link the robot opens itself, and over which it reports changes without
/// being asked. The events come from the connection's own thread; handlers
/// must be quick.
/// </summary>
public interface IPushingLink : IRobotLink
{
    RobotIdentity Identity { get; }

    /// <summary>Since when the robot has been connected, or null while it is not.</summary>
    DateTimeOffset? ConnectedSince { get; }

    /// <summary>The robot connected (or connected anew), or its connection ended.</summary>
    event Action? ConnectionChanged;

    /// <summary><see cref="Identity"/> has something new.</summary>
    event Action? IdentityChanged;

    /// <summary>Property values the robot sent by itself.</summary>
    event Action<IReadOnlyList<MiotValue>>? PropertiesPushed;
}
