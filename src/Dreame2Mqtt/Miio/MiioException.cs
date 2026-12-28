namespace Dreame2Mqtt.Miio;

/// <summary>Something went wrong talking miIO: no answer, a bad packet or a wrong token.</summary>
public class MiioException : Exception
{
    public MiioException(string message) : base(message)
    {
    }

    public MiioException(string message, Exception inner) : base(message, inner)
    {
    }

    /// <summary>The device answered, but not to this token.</summary>
    public bool IsTokenProblem { get; init; }

    /// <summary>Nothing came back at all.</summary>
    public bool IsTimeout { get; init; }

    /// <summary>The device answered the hello, and then stayed silent on the request.</summary>
    public bool AnsweredHello { get; init; }
}

/// <summary>The device answered the request with an error object.</summary>
public sealed class MiioDeviceErrorException(long code, string deviceMessage)
    : MiioException($"device error {code}: {deviceMessage}")
{
    public long Code { get; } = code;

    public string DeviceMessage { get; } = deviceMessage;
}
