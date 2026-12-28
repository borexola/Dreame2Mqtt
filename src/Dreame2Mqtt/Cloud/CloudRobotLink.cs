using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Miio;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cloud;

/// <summary>
/// The link to a robot that is connected to the bridge's own broker. Commands
/// go out on <c>/ctrl/</c> and are answered on <c>/recv/</c> under the same id.
/// </summary>
public sealed class CloudRobotLink : IPushingLink
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    private readonly string _did;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _waiting = new();
    private readonly Lock _sync = new();
    private CloudSession? _session;
    private TaskCompletionSource _listening = NewSignal();
    private volatile RobotIdentity _identity = new();
    private volatile IPAddress _address;
    private string? _broken;

    // Starts anywhere, so that an answer meant for an earlier run of the bridge fits no request of this one.
    private long _id = Random.Shared.Next(100_000, 1_000_000_000);

    /// <param name="lastAddress">Where the robot was in an earlier run, to show until it connects.</param>
    public CloudRobotLink(uint deviceId, ILogger log, IPAddress? lastAddress = null)
    {
        Id = deviceId;
        _did = deviceId.ToString(CultureInfo.InvariantCulture);
        _log = log;
        _address = lastAddress ?? IPAddress.Any;
    }

    public uint Id { get; }

    public uint? DeviceId => Id;

    public IPEndPoint Endpoint => new(_address, 0);

    public RobotIdentity Identity => _identity;

    public DateTimeOffset? ConnectedSince
    {
        get
        {
            lock (_sync)
            {
                return _session?.Since;
            }
        }
    }

    public event Action? ConnectionChanged;

    public event Action? IdentityChanged;

    public event Action<IReadOnlyList<MiotValue>>? PropertiesPushed;

    /// <summary>Why no robot can connect at all, such as missing certificate files. Null while the broker runs.</summary>
    internal void SetBroken(string? reason)
    {
        lock (_sync)
        {
            if (_broken == reason)
            {
                return;
            }

            _broken = reason;
        }

        ConnectionChanged?.Invoke();
    }

    // ---- From the broker -------------------------------------------------------

    internal void Attach(CloudSession session)
    {
        lock (_sync)
        {
            _session = session;
            _address = session.Address;
            if (_listening.Task.IsCompleted)
            {
                _listening = NewSignal();
            }

            // A new connection replaces the old one: pending requests belong
            // to the old one and would wait out their timeout. Fail them now.
            foreach (var (_, request) in _waiting)
            {
                request.TrySetException(new MiioException(
                    "the robot reconnected before it answered; a command may or may not have been carried out")
                {
                    IsTimeout = true,
                });
            }

            _waiting.Clear();
        }
    }

    /// <summary>The robot listens for commands from now on. Only then is it any use to talk to.</summary>
    internal void Subscribed(CloudSession session)
    {
        lock (_sync)
        {
            if (_session != session || _listening.Task.IsCompleted || !session.IsSubscribed(CloudMessages.ControlTopic(_did)))
            {
                return;
            }

            _listening.TrySetResult();
        }

        ConnectionChanged?.Invoke();
    }

    internal void Detach()
    {
        lock (_sync)
        {
            _session = null;
            if (_listening.Task.IsCompleted)
            {
                _listening = NewSignal();
            }
        }

        foreach (var id in _waiting.Keys)
        {
            if (_waiting.TryRemove(id, out var request))
            {
                request.TrySetException(new MiioException(
                    "the robot disconnected before it answered; a command may or may not have been carried out")
                {
                    IsTimeout = true,
                });
            }
        }

        ConnectionChanged?.Invoke();
    }

    /// <summary>One message from the robot. Those that are questions to the cloud have been answered already.</summary>
    internal void Receive(CloudTopic topic, JsonObject? message)
    {
        var identity = CloudMessages.Learn(_identity, topic, message);
        if (identity != _identity)
        {
            _identity = identity;
            IdentityChanged?.Invoke();
        }

        if (message is null)
        {
            return;
        }

        switch (topic.Kind)
        {
            case "recv":
                var answer = message["data"] as JsonObject ?? message;
                if ((CloudMessages.Number(message["id"]) ?? CloudMessages.Number(answer["id"])) is { } id
                    && _waiting.TryRemove(id, out var request))
                {
                    request.TrySetResult(answer);
                }

                break;

            case "status":
                ReceiveStatus(message);
                break;
        }
    }

    private void ReceiveStatus(JsonObject message)
    {
        var parameters = (message["data"] as JsonObject)?["params"];
        switch (CloudMessages.MethodOf(message))
        {
            case "properties_changed" when parameters is JsonArray list:
                // An entry without a value says nothing about the property.
                var values = Miot.ParseValues(new JsonArray(
                    [.. list.OfType<JsonObject>().Where(item => item.ContainsKey("value")).Select(item => item.DeepClone())]));
                if (values.Count > 0)
                {
                    PropertiesPushed?.Invoke(values);
                }

                break;

            case "event_occured":
                // Such as a finished cleaning job. Nothing uses it yet.
                _log.LogDebug("{Did}: event {Event}", _did, Shorten(parameters?.ToJsonString()));
                break;

            case var method:
                _log.LogDebug("{Did}: status {Method} is not used", _did, Shorten(method));
                break;
        }
    }

    private static string Shorten(string? text) => text is null ? "-" : text.Length > 300 ? text[..300] + "…" : text;

    // ---- To the robot ----------------------------------------------------------

    public async Task<MiioIdentity> HandshakeAsync(CancellationToken cancellationToken)
    {
        await ListeningAsync(cancellationToken).ConfigureAwait(false);
        return new MiioIdentity(_address, Id, 0);
    }

    /// <summary>
    /// Sends one request and waits for its answer. Only reads are repeated when
    /// no answer comes: anything else may have been carried out all the same.
    /// </summary>
    public async Task<JsonNode?> SendAsync(
        string method, JsonNode? parameters, MiioCallOptions? options, CancellationToken cancellationToken)
    {
        var attempts = method is "get_properties" ? 1 + Math.Min(options?.Retries ?? 1, 1) : 1;

        // One at a time, as over miIO: the robot is small, and its answers stay in order.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                try
                {
                    return await RequestAsync(method, parameters, options?.Timeout ?? DefaultTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (MiioException ex) when (ex is { IsTimeout: true, AnsweredHello: true } && --attempts > 0)
                {
                    _log.LogDebug("{Did}: {Method} was not answered; asking once more", _did, method);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JsonNode?> RequestAsync(
        string method, JsonNode? parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var session = await ListeningAsync(cancellationToken).ConfigureAwait(false);
        var id = Interlocked.Increment(ref _id);
        var request = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = request;
        try
        {
            var command = CloudMessages.Command(_did, id, method, parameters);

            // QoS 1, as Dreame-local sends its commands.
            if (!await session.SendAsync(CloudMessages.ControlTopic(_did), command.ToJsonString(), 1, cancellationToken).ConfigureAwait(false))
            {
                throw NotConnected("the connection to the robot broke while sending to it");
            }

            var answer = await request.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (answer["error"] is JsonObject error)
            {
                throw new MiioDeviceErrorException(CloudMessages.Number(error["code"]) ?? 0, CloudMessages.Text(error["message"]) ?? "");
            }

            return answer["result"];
        }
        catch (TimeoutException)
        {
            // AnsweredHello: it is there, so asking for less, or again, may help.
            throw new MiioException($"the robot is connected to the bridge but did not answer {method}")
            {
                IsTimeout = true,
                AnsweredHello = true,
            };
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    /// <summary>The robot's connection, once it listens for commands. Just after connecting that takes a moment.</summary>
    private async Task<CloudSession> ListeningAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            Task listening;
            lock (_sync)
            {
                if (_session is null)
                {
                    throw NotConnected(_broken ?? "the robot is not connected to the bridge");
                }

                if (_listening.Task.IsCompleted)
                {
                    return _session;
                }

                listening = _listening.Task;
            }

            if (attempt == 2)
            {
                break;
            }

            try
            {
                await listening.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                break;
            }
        }

        throw NotConnected("the robot is connected to the bridge but has not subscribed to its commands");
    }

    private static MiioException NotConnected(string message) => new(message) { IsTimeout = true };

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Nothing to do: the robot comes to the bridge, from whatever address it has.</summary>
    public void MoveTo(IPAddress address)
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
