using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Miio;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cloud;

/// <summary>Where the cloud stand-in listens, and with what.</summary>
public sealed record CloudSettings(
    CloudBrokerOptions Broker, string CertificatePath, string KeyPath, string DataDir,
    CloudUploadOptions? Upload = null)
{
    public CloudUploadOptions UploadOptions => Upload ?? new CloudUploadOptions();
}

/// <summary>A robot that connects but is not in the settings. It is listed, and gets no commands.</summary>
public sealed class UnknownRobot(string did)
{
    public string Did { get; } = did;

    public RobotIdentity Identity { get; internal set; } = new();

    public IPAddress Address { get; internal set; } = IPAddress.Any;

    public bool Connected { get; internal set; }

    public DateTimeOffset ConnectedSince { get; internal set; }

    public DateTimeOffset LastSeen { get; internal set; }

    internal string? Announced { get; set; }
}

/// <summary>
/// The cloud stand-in: runs the broker, tells the robots apart, answers what
/// they ask of the cloud, and passes the rest to the link of the robot it is from.
/// </summary>
public sealed class CloudService : ICloudBrokerHandler, IAsyncDisposable
{
    private const int MaxUnknown = 20;
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(60);

    private readonly CloudSettings _settings;
    private readonly ILogger _log;
    private readonly CloudPasswords _passwords;
    private readonly LogLimiter _limiter;
    private readonly Dictionary<string, (RobotConfig Config, CloudRobotLink Link)> _robots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UnknownRobot> _unknown = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unanswered = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private CloudBroker? _broker;
    private CloudCertificate? _certificate;
    private CloudUploadServer? _uploads;

    public CloudService(CloudSettings settings, ILogger log)
    {
        _settings = settings;
        _log = log;
        _passwords = new CloudPasswords(settings.DataDir, log);
        _limiter = new LogLimiter(log);
    }

    /// <summary>The port robots can connect to, or null while there is none.</summary>
    public int? Port => _broker?.Port;

    /// <summary>Why robots cannot connect, or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>Makes the link for a configured robot. Call for each before <see cref="RunAsync"/>.</summary>
    public CloudRobotLink Add(RobotConfig config, IPAddress? lastAddress = null)
    {
        var id = config.DeviceId ?? throw new ArgumentException("a cloud robot needs a device id", nameof(config));
        var did = id.ToString(CultureInfo.InvariantCulture);
        var link = new CloudRobotLink(id, _log, lastAddress);
        _robots.Add(did, (config, link));

        if (config.ResetPassword)
        {
            _passwords.Forget(did);
            _log.LogWarning(
                "Robot {Did}: its stored password is forgotten, as reset_password asks. Take the setting out again: " +
                "while it is there, every restart accepts a new password", did);
        }

        return link;
    }

    /// <summary>
    /// Starts the broker and keeps it until cancelled. When it cannot start, for
    /// want of the certificate files or of the port, it says so and tries again
    /// every minute; robots with a local connection are not affected.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!TryStart())
        {
            try
            {
                await Task.Delay(RetryEvery, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal bool TryStart()
    {
        string problem;
        try
        {
            _certificate = CloudCertificate.Load(_settings.CertificatePath, _settings.KeyPath);
            if (_certificate.Warning is { } warning)
            {
                _log.LogWarning("{Warning}", warning);
            }

            // Uploads first, so a robot never gets ok: false while they are starting.
            try
            {
                var uploads = new CloudUploadServer(_settings.UploadOptions, _certificate, _settings.DataDir, _log);
                uploads.Start();
                _uploads = uploads;
            }
            catch (SocketException ex)
            {
                _log.LogWarning("Cloud stand-in: upload server did not start: {Message}. Maps will not be received.", ex.Message);
            }

            // Before a robot can connect: a robot's link must not be told otherwise afterwards.
            SetProblem(null);
            _broker = new CloudBroker(_settings.Broker, _certificate, this, _log);
            _log.LogInformation(
                "Cloud stand-in: waiting for robots on port {Port}, certificate {Subject}", _broker.Port, _certificate.Subject);
            return true;
        }
        catch (CloudCertificateException ex)
        {
            problem = ex.Message;
        }
        catch (SocketException ex)
        {
            problem = $"cannot listen on port {_settings.Broker.Port}: {ex.Message}";
        }

        if (_uploads is not null)
        {
            // The broker did not start: stop the uploads too, or the next retry
            // collides with them and warns "Maps will not be received" wrongly.
            _uploads.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _uploads = null;
        }

        _certificate?.Dispose();
        _certificate = null;
        SetProblem(problem);
        return false;
    }

    private void SetProblem(string? problem)
    {
        if (problem is not null)
        {
            _limiter.Warn(
                $"start {problem}", $"The cloud stand-in cannot start, so robots with 'connection: cloud' cannot connect: {problem}. Trying again every minute");
        }

        Problem = problem;
        foreach (var (_, link) in _robots.Values)
        {
            link.SetBroken(problem is null ? null : $"the cloud stand-in is not running: {problem}");
        }
    }

    public IReadOnlyList<UnknownRobot> Unknown
    {
        get
        {
            lock (_sync)
            {
                return [.. _unknown.Values.OrderBy(r => r.Did, StringComparer.Ordinal)];
            }
        }
    }

    // ---- From the broker -------------------------------------------------------

    public async Task<string?> AuthorizeAsync(CloudLogin login, CancellationToken cancellationToken)
    {
        if (!_robots.TryGetValue(login.Did, out var robot))
        {
            // Let in to learn what it is. Its password is not stored: it is not known to be anybody's robot.
            lock (_sync)
            {
                return _unknown.ContainsKey(login.Did) || _unknown.Count < MaxUnknown || _unknown.Values.Any(r => !r.Connected)
                    ? null
                    : "too many robots that are not configured are connected already";
            }
        }

        if (robot.Config.Host is { } hosts && !await IsAllowedAsync(hosts, login.Address, cancellationToken).ConfigureAwait(false))
        {
            return $"the robot's 'host' setting allows only {hosts}";
        }

        return _passwords.Check(login.Did, login.Password);
    }

    private static async Task<bool> IsAllowedAsync(string hosts, IPAddress address, CancellationToken cancellationToken)
    {
        foreach (var host in hosts.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (IPAddress.TryParse(host, out var allowed))
            {
                if (allowed.Equals(address))
                {
                    return true;
                }

                continue;
            }

            try
            {
                if ((await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false)).Contains(address))
                {
                    return true;
                }
            }
            catch (SocketException)
            {
                // A name that cannot be looked up allows nobody.
            }
        }

        return false;
    }

    public void Connected(CloudSession session)
    {
        if (_robots.TryGetValue(session.Did, out var robot))
        {
            _log.LogInformation("Robot {Did} connected from {Address} ({Tls})", session.Did, session.Address, session.Tls);
            robot.Link.Attach(session);
            return;
        }

        lock (_sync)
        {
            if (!_unknown.TryGetValue(session.Did, out var unknown))
            {
                if (_unknown.Count >= MaxUnknown && _unknown.Values.Where(r => !r.Connected).MinBy(r => r.LastSeen) is { } oldest)
                {
                    _unknown.Remove(oldest.Did);
                }

                _unknown[session.Did] = unknown = new UnknownRobot(session.Did);
            }

            unknown.Connected = true;
            unknown.Address = session.Address;
            unknown.ConnectedSince = unknown.LastSeen = session.Since;
        }

        _limiter.Info(
            $"unknown {session.Did}", $"A robot that is not configured connected from {session.Address}: device id {session.Did}. Waiting to hear which model it is");
    }

    public void Disconnected(CloudSession session, string reason)
    {
        if (_robots.TryGetValue(session.Did, out var robot))
        {
            _log.LogInformation("Robot {Did} disconnected: {Reason}", session.Did, reason);
            robot.Link.Detach();
            return;
        }

        lock (_sync)
        {
            if (_unknown.TryGetValue(session.Did, out var unknown))
            {
                unknown.Connected = false;
            }
        }
    }

    public void Subscribed(CloudSession session, string filter)
    {
        _log.LogDebug("Robot {Did} subscribed to {Filter}", session.Did, filter);
        if (_robots.TryGetValue(session.Did, out var robot))
        {
            robot.Link.Subscribed(session);
        }
    }

    public async Task PublishedAsync(
        CloudSession session, string text, int qos, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (CloudTopic.Parse(text) is not { } topic || topic.Did != session.Did)
        {
            // A robot speaks for itself only.
            _limiter.Warn($"topic {session.Did}", $"Robot {session.Did} published on a topic that is not its own; ignored");
            return;
        }

        _log.LogTrace("Robot {Did}: {Topic}, {Size} bytes", session.Did, text, payload.Length);
        var message = CloudMessages.Parse(payload);
        if (message is not null)
        {
            var uploadBase = _uploads?.BaseFor(session.LocalAddress) ?? "";
            if (CloudMessages.Answer(topic, message, DateTimeOffset.UtcNow, uploadBase) is { } answer)
            {
                await session.SendAsync(CloudMessages.ResultTopic(session.Did), answer.ToJsonString(), 1, cancellationToken).ConfigureAwait(false);
                if (CloudMessages.MethodOf(message) == "oss_upload_url")
                {
                    NoteAnsweredOss(session.Did, message);
                }
            }
            else if (topic.Kind is "query" or "pair")
            {
                NoteUnanswered(session.Did, topic.Kind, CloudMessages.MethodOf(message) ?? "(no method)", message);
            }
        }

        if (_robots.TryGetValue(session.Did, out var robot))
        {
            robot.Link.Receive(topic, message);
        }
        else
        {
            LearnUnknown(session.Did, topic, message);
        }
    }

    /// <summary>Once, so the answer to <c>oss_upload_url</c> can be confirmed in the log.</summary>
    private void NoteAnsweredOss(string did, JsonObject message)
    {
        lock (_sync)
        {
            if (!_unanswered.Add("oss_upload_url answered"))
            {
                return;
            }
        }

        _log.LogInformation("Robot {Did} asked for oss_upload_url (params: {Params}); answered with a presigned URL",
            did, message["data"]?["params"]?.ToJsonString() ?? "(none)");
    }

    /// <summary>Once per method, so that it becomes known what robots ask for, and with what.</summary>
    private void NoteUnanswered(string did, string kind, string method, JsonObject? message)
    {
        method = method.Length > 100 ? method[..100] : method;
        lock (_sync)
        {
            if (_unanswered.Count >= 200 || !_unanswered.Add($"{kind} {method}"))
            {
                return;
            }
        }

        _log.LogInformation("Robot {Did} asked the cloud for something this bridge has no answer to: {Kind} {Method} (params: {Params})",
            did, kind, method, message?["data"]?["params"]?.ToJsonString() ?? "(none)");
    }

    private void LearnUnknown(string did, CloudTopic topic, JsonObject? message)
    {
        string? line;
        lock (_sync)
        {
            if (!_unknown.TryGetValue(did, out var unknown))
            {
                return;
            }

            unknown.LastSeen = DateTimeOffset.UtcNow;
            unknown.Identity = CloudMessages.Learn(unknown.Identity, topic, message);
            if (unknown.Identity.Model is null)
            {
                return;
            }

            line = $"Robot {did} is a {unknown.Identity.Model}, firmware {unknown.Identity.Firmware ?? "not known yet"}. {HowToAdd(did)}";
            if (line == unknown.Announced)
            {
                return;
            }

            unknown.Announced = line;
        }

        _log.LogInformation("{Line}", line);
    }

    /// <summary>The settings that turn an unknown robot into a configured one.</summary>
    internal static string? SettingsFor(string did) =>
        uint.TryParse(did, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? $"- device_id: {did}\n  connection: cloud" : null;

    private static string HowToAdd(string did) => SettingsFor(did) is null
        ? "This bridge cannot use it yet: its device id is not a number of the expected kind. Please report this"
        : $"To use it, add under 'robots': {{ device_id: {did}, connection: cloud }}";

    public void Refused(IPAddress address, string? clientId, string reason)
    {
        // A robot that is refused tries again every few seconds.
        var who = clientId is null ? "A connection" : $"'{Clean(clientId)}'";
        _limiter.Warn($"refused {address} {clientId} {reason}", $"{who} from {address} was refused: {reason}{Hint(reason)}");
    }

    internal static string Clean(string clientId) =>
        new([.. clientId.Take(64).Select(ch => char.IsControl(ch) ? '?' : ch)]);

    internal static string Hint(string reason) =>
        reason.Contains("TLS", StringComparison.Ordinal)
            ? ". If this is a robot, it did not accept the certificate: check that cloud_certificate holds the Dreame-signed certificate and its intermediate"
            : "";

    /// <summary>The state of the stand-in, for the status page.</summary>
    public JsonObject Describe()
    {
        static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["enabled"] = true,
            ["listening"] = Port is not null,
            ["port"] = Port ?? _settings.Broker.Port,
            ["upload_port"] = _uploads?.Port ?? _settings.UploadOptions.Port,
            ["upload_http_port"] = _uploads?.HttpPort ?? _settings.UploadOptions.HttpPort,
            ["problem"] = Problem,
            ["unknown_robots"] = new JsonArray([.. Unknown.Select(robot => (JsonNode)new JsonObject
            {
                ["device_id"] = robot.Did,
                ["model"] = robot.Identity.Model,
                ["firmware"] = robot.Identity.Firmware,
                ["host"] = robot.Address.ToString(),
                ["connected"] = robot.Connected,
                ["connected_since"] = robot.Connected ? Time(robot.ConnectedSince) : null,
                ["last_seen"] = Time(robot.LastSeen),
                ["settings"] = SettingsFor(robot.Did),
            })]),
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_uploads is not null)
        {
            await _uploads.DisposeAsync().ConfigureAwait(false);
        }

        if (_broker is not null)
        {
            await _broker.DisposeAsync().ConfigureAwait(false);
        }

        _certificate?.Dispose();
    }
}

/// <summary>Writes a line that may repeat every few seconds once in ten minutes, and otherwise only at debug level.</summary>
internal sealed class LogLimiter(ILogger log)
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, DateTimeOffset> _last = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();

    public void Warn(string key, string line) => Write(LogLevel.Warning, key, line);

    public void Info(string key, string line) => Write(LogLevel.Information, key, line);

    private void Write(LogLevel level, string key, string line)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (_last.TryGetValue(key, out var last) && now - last < Quiet)
            {
                level = LogLevel.Debug;
            }
            else
            {
                if (_last.Count >= 200)
                {
                    _last.Clear();
                }

                _last[key] = now;
            }
        }

        log.Log(level, "{Line}", line);
    }
}
