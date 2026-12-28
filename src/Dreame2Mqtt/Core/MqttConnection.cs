using System.Buffers;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;

namespace Dreame2Mqtt.Core;

/// <summary>What the Home Assistant side needs from the broker link. Faked in tests.</summary>
public interface IMqttLink
{
    bool IsConnected { get; }

    Task PublishAsync(string topic, string payload, bool retain, CancellationToken cancellationToken);

    /// <summary>Publishes raw bytes, for the map picture.</summary>
    Task PublishBytesAsync(string topic, ReadOnlyMemory<byte> payload, bool retain, CancellationToken cancellationToken);
}

/// <summary>
/// An MQTT client that stays connected. MQTTnet's plain client does not
/// reconnect on its own, so this watches the link, reconnects with a growing
/// delay, subscribes again and tells the bridge to announce itself again.
///
/// Incoming messages are handled one at a time, in the order they arrived: a
/// pause followed by a start must reach the robot in that order.
/// </summary>
public sealed class MqttConnection : IMqttLink, IAsyncDisposable
{
    private readonly ILogger _log;
    private readonly MqttClientOptions _options;
    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Channel<(string Topic, string Payload)> _inbox =
        Channel.CreateBounded<(string, string)>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly List<string> _filters = [];
    private Task? _supervisor;
    private Task? _pump;

    public MqttConnection(
        ILogger log, string host, int port, string? user, string? password, string clientId, string willTopic)
    {
        _log = log;
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId(clientId)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithWillTopic(willTopic)
            .WithWillPayload("offline")
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

        if (!string.IsNullOrEmpty(user))
        {
            builder = builder.WithCredentials(user, password ?? "");
        }

        _options = builder.Build();
    }

    /// <summary>Runs after every connect, the first included: announce and publish everything.</summary>
    public Func<CancellationToken, Task>? OnConnected { get; set; }

    public Func<string, string, CancellationToken, Task>? OnMessage { get; set; }

    public bool IsConnected => _client.IsConnected;

    /// <summary>Topic filters to subscribe to on every connect.</summary>
    public void Subscribe(params string[] filters) => _filters.AddRange(filters);

    /// <summary>
    /// Connects and keeps the connection. Does not throw when the broker is
    /// down at start: a broker that restarts later than the bridge is normal on
    /// a Home Assistant host.
    /// </summary>
    public void Start()
    {
        _client.ApplicationMessageReceivedAsync += args =>
        {
            var payload = Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray());
            _inbox.Writer.TryWrite((args.ApplicationMessage.Topic, payload));
            return Task.CompletedTask;
        };

        _pump = Task.Run(() => PumpAsync(_shutdown.Token));
        _supervisor = Task.Run(() => SuperviseAsync(_shutdown.Token));
    }

    private async Task HandleAsync(
        Func<string, string, CancellationToken, Task> handler, string topic, string payload, CancellationToken cancellationToken)
    {
        try
        {
            await handler(topic, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.LogError("Handling {Topic}: {Message}", topic, ex.Message);
        }
    }

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var (topic, payload) in _inbox.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (OnMessage is not { } handler)
                {
                    continue;
                }

                // Commands run independently: a slow robot must not hold up a
                // command for the other one. Each robot's link serialises its
                // own requests, so two commands for the same robot stay in order.
                _ = HandleAsync(handler, topic, payload, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private async Task SuperviseAsync(CancellationToken cancellationToken)
    {
        var delay = TimeSpan.Zero;
        var maxDelay = TimeSpan.FromSeconds(60);
        var announced = false;

        // True once the subscriptions and the announcement have gone through on
        // the current connection. Until then both are tried again.
        var ready = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

                if (_client.IsConnected && ready)
                {
                    delay = TimeSpan.FromSeconds(5);
                    continue;
                }

                if (!_client.IsConnected)
                {
                    ready = false;
                    if (announced)
                    {
                        _log.LogWarning("The MQTT connection is down; reconnecting");
                    }

                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        cts.CancelAfter(TimeSpan.FromSeconds(15));
                        var connected = await _client.ConnectAsync(_options, cts.Token).ConfigureAwait(false);
                        if (connected.ResultCode != MqttClientConnectResultCode.Success)
                        {
                            throw new InvalidOperationException(
                                $"the broker refused the connection: {connected.ResultCode}. Check the MQTT user name and password");
                        }
                    }

                    _log.LogInformation("Connected to the MQTT broker");
                    announced = true;
                }

                if (_filters.Count > 0)
                {
                    var subscribe = new MqttClientSubscribeOptionsBuilder();
                    foreach (var filter in _filters)
                    {
                        subscribe.WithTopicFilter(f => f.WithTopic(filter).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce));
                    }

                    var subscribed = await _client.SubscribeAsync(subscribe.Build(), cancellationToken).ConfigureAwait(false);
                    foreach (var item in subscribed.Items.Where(i => i.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2))
                    {
                        // Without this subscription, commands on these topics never arrive.
                        _log.LogError(
                            "The broker refused the subscription to {Topic} ({Reason}). Check the MQTT user's permissions",
                            item.TopicFilter.Topic, item.ResultCode);
                    }
                }

                if (OnConnected is { } handler)
                {
                    await handler(cancellationToken).ConfigureAwait(false);
                }

                ready = true;
                delay = TimeSpan.FromSeconds(5);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogError("MQTT: {Message}", ex.Message);
                delay = delay == TimeSpan.Zero
                    ? TimeSpan.FromSeconds(5)
                    : delay * 2 > maxDelay ? maxDelay : delay * 2;
            }
        }
    }

    public async Task PublishBytesAsync(string topic, ReadOnlyMemory<byte> payload, bool retain, CancellationToken cancellationToken)
        => await PublishAsync(topic, payload, retain, cancellationToken).ConfigureAwait(false);

    public async Task PublishAsync(string topic, string payload, bool retain, CancellationToken cancellationToken)
        => await PublishAsync(topic, Encoding.UTF8.GetBytes(payload), retain, cancellationToken).ConfigureAwait(false);

    private async Task PublishAsync(string topic, ReadOnlyMemory<byte> payload, bool retain, CancellationToken cancellationToken)
    {
        if (!_client.IsConnected)
        {
            // Everything retained is published again on reconnect.
            return;
        }

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload.ToArray())
            .WithQualityOfServiceLevel(retain ? MqttQualityOfServiceLevel.AtLeastOnce : MqttQualityOfServiceLevel.AtMostOnce)
            .WithRetainFlag(retain)
            .Build();

        try
        {
            await _client.PublishAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            // MQTTnet reports a cancelled wait for the acknowledgement as a
            // timeout. Callers that are stopping look for a cancellation.
            throw new OperationCanceledException("publishing was cancelled", ex, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Also a cancellation nobody asked for: a connection that died mid-write.
            _log.LogDebug("Publishing {Topic} failed: {Message}", topic, ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        foreach (var task in new[] { _supervisor, _pump })
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }

        try
        {
            await _client.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best effort; the last will covers an ungraceful exit.
        }

        _client.Dispose();
        _shutdown.Dispose();
    }
}
