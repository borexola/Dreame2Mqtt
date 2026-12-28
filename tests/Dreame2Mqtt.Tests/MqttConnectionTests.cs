using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Dreame2Mqtt.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dreame2Mqtt.Tests;

/// <summary>A broker that answers a connection request, one way or the other, and never acknowledges anything else.</summary>
internal sealed class StubBroker : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly bool _refuse;
    private readonly Task _loop;
    private int _connects;
    private int _publishes;

    public StubBroker(bool refuse = false)
    {
        _refuse = refuse;
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Connects => Volatile.Read(ref _connects);

    public int Publishes => Volatile.Read(ref _publishes);

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
        }
        catch (OperationCanceledException)
        {
            // The test is over.
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var one = new byte[1];
            while (true)
            {
                await stream.ReadExactlyAsync(one, _stop.Token);
                var type = one[0] >> 4;
                int length = 0, shift = 0;
                do
                {
                    await stream.ReadExactlyAsync(one, _stop.Token);
                    length |= (one[0] & 0x7F) << shift;
                    shift += 7;
                }
                while ((one[0] & 0x80) != 0);

                var body = new byte[length];
                await stream.ReadExactlyAsync(body, _stop.Token);
                if (type == 1)
                {
                    Interlocked.Increment(ref _connects);

                    // Byte 6 is the protocol version. MQTT 5 answers have a property length at the end.
                    byte[] answer = body[6] == 5
                        ? [0x20, 3, 0, (byte)(_refuse ? 0x87 : 0), 0]
                        : [0x20, 2, 0, (byte)(_refuse ? 5 : 0)];
                    await stream.WriteAsync(answer, _stop.Token);
                }
                else if (type == 3)
                {
                    Interlocked.Increment(ref _publishes);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The client went away or the test is over.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }
}

public class MqttConnectionTests
{
    private sealed class ListLogger : ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception));
    }

    private static MqttConnection ConnectionTo(StubBroker broker, ILogger? log = null) =>
        new(log ?? NullLogger.Instance, "127.0.0.1", broker.Port, null, null, "test", "dreame2mqtt/bridge/status");

    [Fact]
    public async Task A_publish_cancelled_while_it_waits_for_the_broker_is_a_cancellation()
    {
        await using var broker = new StubBroker();
        await using var mqtt = ConnectionTo(broker);
        mqtt.Start();
        await Rig.UntilAsync(() => mqtt.IsConnected);

        using var stop = new CancellationTokenSource();
        var publish = mqtt.PublishAsync("dreame2mqtt/test", "x", true, stop.Token);
        await Rig.UntilAsync(() => broker.Publishes == 1);
        Assert.False(publish.IsCompleted);
        await stop.CancelAsync();

        // Anything else would end the bridge before it can say that it is offline.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);
    }

    [Fact]
    public async Task A_refused_login_is_reported_and_tried_again()
    {
        var log = new ListLogger();
        await using var broker = new StubBroker(refuse: true);
        await using var mqtt = ConnectionTo(broker, log);
        mqtt.Start();

        await Rig.UntilAsync(() => broker.Connects >= 2, 10000);

        Assert.False(mqtt.IsConnected);
        Assert.Contains(log.Lines, line => line.Contains("refused the connection", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, line => line.Contains("Connected to the MQTT broker", StringComparison.Ordinal));
    }
}
