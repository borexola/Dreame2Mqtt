using System.Buffers;
using System.Globalization;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Miio;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace Dreame2Mqtt.Cloud;

public sealed record CloudSimulatorOptions
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = CloudBrokerOptions.DefaultPort;

    /// <summary>The only root the pretend robot trusts. Without it any certificate will do, which no real robot allows.</summary>
    public X509Certificate2? Root { get; init; }

    public string Password { get; init; } = "simulated-robot1";
    public string Uid { get; init; } = "SIM00001";
    public string Region { get; init; } = "eu";
    public uint DeviceId { get; init; } = 412345678;

    /// <summary>The time between status messages of an idle robot.</summary>
    public TimeSpan Status { get; init; } = TimeSpan.FromSeconds(14);

    public TimeSpan Heartbeat { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Reconnect { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// A <see cref="SimulatedRobot"/> paired with Dreamehome: it connects to what
/// it takes for Dreame's cloud, over TLS, and keeps coming back. It checks the
/// certificate as the real ones are said to: the chain has to end at its own
/// root, and the host name does not matter.
/// </summary>
public sealed class CloudSimulator : SimulatedRobot, IAsyncDisposable
{
    private readonly CloudSimulatorOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _sync = new();
    private IMqttClient? _client;
    private TaskCompletionSource? _lost;
    private int _id;
    private Task? _loop;

    public CloudSimulator(CloudSimulatorOptions options) : base(options.DeviceId, new string('0', 32))
    {
        _options = options;

        // As a real one is expected to, this does not answer over the cloud connection who it is.
        NoInfo = true;
        Changed += (siid, piid, value) => _ = PublishAsync("status", PropertiesChanged((siid, piid, value)));
    }

    private string Did => DeviceId.ToString(CultureInfo.InvariantCulture);

    public bool IsConnected => _client?.IsConnected == true;

    /// <summary>How often it has logged in successfully.</summary>
    public int Connects { get; private set; }

    /// <summary>Why the last attempt to connect failed.</summary>
    public string? LastError { get; private set; }

    /// <summary>What the "cloud" sent on <c>/result/</c>.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<JsonObject> Results { get; } = new();

    /// <summary>Whether it reports by itself. A test switches this off to see that polling goes on.</summary>
    public bool Reports { get; set; } = true;

    public void Start() => _loop = Task.Run(RunAsync);

    /// <summary>Drops the connection and comes back, as after a Wi-Fi hiccup.</summary>
    public void Reconnect()
    {
        lock (_sync)
        {
            _lost?.TrySetResult();
        }
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var client = new MqttClientFactory().CreateMqttClient();
                await ServeAsync(client).ConfigureAwait(false);
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested)
            {
                LastError = ex.InnerException?.Message ?? ex.Message;
            }
            catch (Exception)
            {
                return;
            }

            try
            {
                await Task.Delay(_options.Reconnect, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ServeAsync(IMqttClient client)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DisconnectedAsync += _ =>
        {
            lost.TrySetResult();
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += args =>
        {
            Receive(args.ApplicationMessage.Topic, args.ApplicationMessage.Payload.ToArray());
            return Task.CompletedTask;
        };

        var options = new MqttClientOptionsBuilder()
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithTcpServer(_options.Host, _options.Port)
            .WithClientId($"device_{Did}")
            .WithCredentials(Did, _options.Password)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTlsOptions(tls => tls
                .UseTls()
                .WithSslProtocols(SslProtocols.Tls12 | SslProtocols.Tls13)
                .WithTargetHost("10000.mt.eu.iot.dreame.tech")
                .WithCertificateValidationHandler(args => Trusts(args.Certificate, args.Chain)))
            .Build();

        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var login = await client.ConnectAsync(options, limit.Token).ConfigureAwait(false);
            if (login.ResultCode != MqttClientConnectResultCode.Success)
            {
                throw new InvalidOperationException($"the login was refused: {login.ResultCode}");
            }
        }

        lock (_sync)
        {
            _client = client;
            _lost = lost;
        }

        LastError = null;
        Connects++;
        await client.SubscribeAsync($"/ctrl/{Did}/", MqttQualityOfServiceLevel.AtLeastOnce, _stop.Token).ConfigureAwait(false);
        await client.SubscribeAsync($"/result/{Did}/", MqttQualityOfServiceLevel.AtLeastOnce, _stop.Token).ConfigureAwait(false);
        await PublishAsync("pair", new JsonObject
        {
            ["method"] = "dev_start",
            ["params"] = new JsonObject
            {
                ["ver"] = Firmware, ["uid"] = _options.Uid, ["model"] = Model, ["did"] = Did, ["domain"] = "10000.mt.eu.iot.dreame.tech:19973",
            },
        }).ConfigureAwait(false);
        await PublishAsync("query", new JsonObject { ["method"] = "local.query_time", ["params"] = new JsonObject() }).ConfigureAwait(false);

        var heartbeat = RepeatAsync(_options.Heartbeat, () => PublishAsync("w", new JsonObject { ["method"] = "heartbeat" }), lost.Task);
        var status = RepeatAsync(_options.Status, () => PublishAsync("status", Battery()), lost.Task);
        try
        {
            await lost.Task.WaitAsync(_stop.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                _client = null;
            }

            lost.TrySetResult();
            await Task.WhenAll(heartbeat, status).ConfigureAwait(false);

            // No goodbye: the client is disposed of, which cuts the connection.
        }
    }

    private async Task RepeatAsync(TimeSpan every, Func<Task> action, Task until)
    {
        while (!_stop.IsCancellationRequested && !until.IsCompleted)
        {
            await action().ConfigureAwait(false);
            await Task.WhenAny(until, Task.Delay(every, _stop.Token)).ConfigureAwait(false);
        }
    }

    private JsonObject Battery() => PropertiesChanged((3, 1, Properties.GetValueOrDefault((3, 1))));

    private JsonObject PropertiesChanged(params (int Siid, int Piid, JsonNode? Value)[] values) => new()
    {
        ["method"] = "properties_changed",
        ["params"] = new JsonArray([.. values.Select(v => (JsonNode)new JsonObject
        {
            ["did"] = Did, ["siid"] = v.Siid, ["piid"] = v.Piid, ["value"] = v.Value?.DeepClone(),
        })]),
    };

    private bool Trusts(X509Certificate? certificate, X509Chain? sent)
    {
        if (_options.Root is null)
        {
            return true;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_options.Root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        if (sent is not null)
        {
            chain.ChainPolicy.ExtraStore.AddRange(sent.ChainPolicy.ExtraStore);
        }

        return certificate is X509Certificate2 leaf && chain.Build(leaf);
    }

    private void Receive(string topic, byte[] payload)
    {
        if (CloudMessages.Parse(payload) is not { } message)
        {
            return;
        }

        if (topic == $"/result/{Did}/")
        {
            Results.Enqueue(message);
            return;
        }

        Requests.Enqueue(message);
        if (Silent || CloudMessages.Number(message["id"]) is not { } id
            || (NoInfo && message["method"]?.ToString() == "miIO.info"))
        {
            return;
        }

        // Not awaited: this runs on the client's receiving thread, which has to
        // take the acknowledgement of what is sent here.
        _ = PublishAsync("recv", Answer(message, id), id);
    }

    /// <summary>Publishes on one of the robot's own topics. Lost when it is not connected, as with the real one.</summary>
    public async Task PublishAsync(string kind, JsonObject data, long? id = null)
    {
        IMqttClient? client;
        lock (_sync)
        {
            client = _client;
        }

        if (client is null || (Silent && kind != "w") || (kind == "status" && !Reports))
        {
            return;
        }

        var topic = kind switch
        {
            "w" => $"/w/{Did}/",
            "pair" => $"/pair/{Did}/{_options.Uid}/{Model}/",
            _ => $"/{kind}/{Did}/{_options.Uid}/{Model}/{_options.Region}/",
        };
        var message = new JsonObject { ["id"] = id ?? Interlocked.Increment(ref _id), ["did"] = DeviceId, ["data"] = data };
        try
        {
            await client.PublishStringAsync(
                topic, message.ToJsonString(),
                kind == "w" ? MqttQualityOfServiceLevel.ExactlyOnce : MqttQualityOfServiceLevel.AtLeastOnce,
                cancellationToken: _stop.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection went while sending. The loop connects again.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }
    }
}
