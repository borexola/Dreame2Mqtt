using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Miio;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Dreame;

/// <summary>What the robot says about itself in <c>miIO.info</c>, plus its device id.</summary>
public sealed record RobotInfo(uint DeviceId, string Model, string Firmware, string? Mac, string? Hardware)
{
    public int? FirmwareBuild => DreameSnapshot.FirmwareBuild(Firmware);
}

/// <summary>How a robot is reached.</summary>
public enum RobotConnection
{
    /// <summary>miIO on the local network: the bridge asks the robot. For robots paired with Xiaomi Home.</summary>
    Local,

    /// <summary>
    /// The cloud stand-in: the robot connects to the bridge, taking it for
    /// Dreame's cloud. For robots paired with Dreamehome. No cloud is involved.
    /// </summary>
    Cloud,
}

/// <summary>One robot from the configuration.</summary>
public sealed record RobotConfig
{
    public RobotConnection Connection { get; init; }

    /// <summary>
    /// The robot's address. May be empty when <see cref="DeviceId"/> is set.
    /// With <see cref="RobotConnection.Cloud"/>: the only addresses it may connect from, separated by commas.
    /// </summary>
    public string? Host { get; init; }

    /// <summary>The 32 character hex token. A secret: never logged. Empty for a cloud robot, which has none.</summary>
    public string Token { get; init; } = "";

    public string? Name { get; init; }

    /// <summary>The device id, to find the robot again when its address changes, or to know it by when it connects.</summary>
    public uint? DeviceId { get; init; }

    /// <summary>Accept a new cloud password for this robot at the next start.</summary>
    public bool ResetPassword { get; init; }

    /// <summary>Room (segment) id to name. The local API does not list rooms, so they are configured.</summary>
    public IReadOnlyDictionary<int, string> Rooms { get; init; } = new Dictionary<int, string>();
}

public sealed record RobotTimings
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan PollActive { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan Slow { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan Bulk { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan AfterCommand { get; init; } = TimeSpan.FromSeconds(1.5);
    public TimeSpan OfflineRetryMax { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The time between polls while the robot reports changes by itself. They
    /// are not known to cover everything, so polling never stops altogether.
    /// </summary>
    public TimeSpan PollWithPushes { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long after its last report a robot still counts as reporting by
    /// itself. Inferred: a robot is said to report about every 14 seconds when
    /// idle (Dreame-local's recordings), so this allows for two missed ones.
    /// </summary>
    public TimeSpan PushesLast { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Failed polls in a row before the robot is reported unavailable.</summary>
    public int OfflineAfter { get; init; } = 3;
}

/// <summary>The robot refused a command, or the command makes no sense for it.</summary>
public sealed class DreameCommandException(string message) : Exception(message);

/// <summary>
/// One Dreame robot, however it is reached.
///
/// miIO on the local network does not push changes, so the robot is polled: the
/// properties that make up its state every few seconds, the rest every few
/// minutes. A robot on an <see cref="IPushingLink"/> reports changes by itself;
/// they are taken over at once, and it is polled less often. Which properties a
/// model has is found out by asking for all of them once.
/// </summary>
public sealed class DreameRobot
{
    private static readonly MiioCallOptions ActionCall = new(TimeSpan.FromSeconds(8), 1);
    private static readonly MiioCallOptions ProbeCall = new(TimeSpan.FromSeconds(4), 1);
    private static readonly MiioCallOptions InfoCall = new(Retries: 0);

    private readonly IRobotLink _client;
    private readonly IPushingLink? _pushing;
    private readonly ILogger _log;
    private readonly RobotTimings _timings;
    private readonly Func<CancellationToken, Task<IReadOnlyList<MiioFound>>>? _discover;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _sync = new();

    private Dictionary<(int, int), JsonNode?> _values = [];
    private HashSet<(int, int)> _supported = [];
    private volatile DreameSnapshot _snapshot = DreameSnapshot.Empty;
    private bool _probed;
    private uint? _announcedId;
    private DateTimeOffset _refreshAllAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastPush;

    // Which write last touched a property, so that a poll that was already under
    // way when the write happened cannot put the old value back.
    private readonly Dictionary<(int, int), long> _writtenAt = [];
    private long _writes;

    /// <param name="discover">
    /// Looks for miIO devices on the local network. Used to find the robot
    /// again by its device id after its address changed. Optional.
    /// </param>
    public DreameRobot(
        RobotConfig config,
        IRobotLink client,
        ILogger log,
        RobotTimings? timings = null,
        Func<CancellationToken, Task<IReadOnlyList<MiioFound>>>? discover = null)
    {
        Config = config;
        _client = client;
        _log = log;
        _timings = timings ?? new RobotTimings();
        _discover = discover;

        _pushing = client as IPushingLink;
        if (_pushing is not null)
        {
            _pushing.PropertiesPushed += TakePush;
            _pushing.IdentityChanged += TakeIdentity;
            _pushing.ConnectionChanged += () =>
            {
                // Read a robot that is back at once, and everything: it may have
                // missed the bridge for a while. One that has gone is noticed at
                // once as well, and given a few polls' time to come back.
                lock (_sync)
                {
                    _refreshAllAt = DateTimeOffset.UtcNow;
                }

                Wake();
            };
        }
    }

    public RobotConfig Config { get; }

    public RobotInfo? Info { get; private set; }

    public DreameSnapshot Snapshot => _snapshot;

    /// <summary>
    /// Whether this robot has a map picture: only cloud robots upload maps.
    /// A Xiaomi-paired robot's map needs a root-only key.
    /// </summary>
    public bool MapAvailable => Config.Connection == RobotConnection.Cloud;

    /// <summary>
    /// Room names read from this robot's saved map (<c>seg_inf</c>), when it
    /// has uploaded one. Empty until then; the configured <c>rooms:</c>
    /// setting is used instead.
    /// </summary>
    public IReadOnlyDictionary<int, string> MapRooms { get; internal set; } = new Dictionary<int, string>();

    /// <summary>
    /// The room names in use. The owner's <c>rooms:</c> names win — they
    /// are the truth, so they override the map's <c>seg_inf</c> names
    /// (including the "Room N" fallbacks); map names fill in only the
    /// ids the options do not name.
    /// </summary>
    public IReadOnlyDictionary<int, string> Rooms
    {
        get
        {
            if (MapRooms.Count == 0)
            {
                return Config.Rooms;
            }

            var merged = new SortedDictionary<int, string>();
            foreach (var (id, name) in MapRooms)
            {
                merged[id] = name;
            }

            foreach (var (id, name) in Config.Rooms)
            {
                merged[id] = name;
            }

            return merged;
        }
    }

    /// <summary>Marks the robot changed, so its state is published again. For the map publisher.</summary>
    public void NoteChanged() => Changed?.Invoke(this);

    public bool Online { get; private set; }

    public DateTimeOffset? LastSeen { get; private set; }

    /// <summary>Why the robot cannot be reached, in words for the log and the panel.</summary>
    public string? LastError { get; private set; }

    public IPAddress Address => _client.Endpoint.Address;

    /// <summary>Since when the robot has been connected to the bridge. Null while it is not, and for a local robot.</summary>
    public DateTimeOffset? ConnectedSince => _pushing?.ConnectedSince;

    /// <summary>When the robot last reported a value by itself. Null for a local robot, which never does.</summary>
    public DateTimeOffset? LastPush
    {
        get
        {
            lock (_sync)
            {
                return _lastPush;
            }
        }
    }

    /// <summary>The model and its properties are known: time to announce the robot.</summary>
    public event Action<DreameRobot>? Ready;

    /// <summary>A value changed, or the robot came or went.</summary>
    public event Action<DreameRobot>? Changed;

    /// <summary>
    /// A live map frame (property 6.1) arrived in a push: the frame text,
    /// as uploaded. Only cloud robots push; the publisher draws it.
    /// </summary>
    public event Action<DreameRobot, string>? MapFrame;

    /// <summary>Restores what an earlier run learned, so the robot can be announced while it is off.</summary>
    public void Restore(RobotInfo info, IEnumerable<(int, int)> supported)
    {
        lock (_sync)
        {
            Info = info;
            _supported = [.. supported];
            Publish();
        }
    }

    // ---- Connection and polling ----------------------------------------------

    /// <summary>Handshake, <c>miIO.info</c> if the robot answers it, then one read of every known property.</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var identity = await _client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
        if (Config.DeviceId is { } expected && expected != identity.DeviceId)
        {
            // Some other device has the old address: the robot has moved. Say
            // so as a timeout, so the caller searches the network for it.
            throw new MiioException(
                $"{identity.Address} is device {identity.DeviceId}, not the configured {expected}")
            {
                IsTimeout = true,
                AnsweredHello = true,
            };
        }

        if (_pushing is null && _announcedId != identity.DeviceId)
        {
            _announcedId = identity.DeviceId;
            _log.LogInformation("{Host} answers the hello: device {DeviceId}", identity.Address, identity.DeviceId);
        }

        if (_pushing is not null)
        {
            // A robot connected to the bridge says who it is by itself, and is
            // not known to answer miIO.info. Its answers to the reads below
            // carry the model, so that is known by the end of them.
            TakeIdentity(new RobotInfo(identity.DeviceId, "unknown", "", null, null));
            await ProbeAsync(cancellationToken).ConfigureAwait(false);
            MarkSeen();
            return;
        }

        JsonObject? info = null;
        try
        {
            // Metadata is optional. Do not spend the whole retry budget on it
            // when the robot can still answer ordinary requests offline.
            info = await _client.SendAsync("miIO.info", null, InfoCall, cancellationToken).ConfigureAwait(false) as JsonObject;
        }
        catch (MiioException ex) when (!ex.IsTokenProblem && (!ex.IsTimeout || ex.AnsweredHello))
        {
            // Some robots leave this one request unanswered while they have no
            // internet, and answer the rest. Reading the state settles it: if
            // that fails too, the robot is not usable and the error goes up.
            _log.LogDebug("{Host}: miIO.info: {Message}", identity.Address, ex.Message);
            await _client.GetPropertiesAsync([DreameCatalog.State.Id], null, cancellationToken).ConfigureAwait(false);
        }

        if (info is not null)
        {
            var previous = Info?.DeviceId == identity.DeviceId ? Info : null;
            string? Read(string key, string? fallback) =>
                info[key]?.ToString() is { } value && !string.IsNullOrWhiteSpace(value) ? value : fallback;

            Info = new RobotInfo(
                identity.DeviceId,
                Read("model", previous?.Model) ?? "unknown",
                Read("fw_ver", previous?.Firmware) ?? "",
                Read("mac", previous?.Mac),
                Read("hw_ver", previous?.Hardware));

            if (!Info.Model.StartsWith("dreame.", StringComparison.Ordinal)
                && !Info.Model.StartsWith("mova.", StringComparison.Ordinal)
                && !Info.Model.StartsWith("trouver.", StringComparison.Ordinal)
                && !Info.Model.Contains(".vacuum.", StringComparison.Ordinal))
            {
                _log.LogWarning("{Host} is a {Model}, which does not look like a Dreame vacuum", Address, Info.Model);
            }
        }
        else if (Info?.DeviceId != identity.DeviceId)
        {
            // What an earlier run learned about this robot is kept.
            _log.LogWarning("{Host} does not say which model it is; carrying on without", Address);
            Info = new RobotInfo(identity.DeviceId, "unknown", "", null, null);
        }

        await ProbeAsync(cancellationToken).ConfigureAwait(false);
        MarkSeen();
    }

    /// <summary>
    /// Runs until cancelled: connects, announces the robot, then polls. A robot
    /// that does not answer is retried forever, at a growing interval.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Info is not null)
        {
            // Known from an earlier run: announce it now, as unavailable.
            Ready?.Invoke(this);
        }

        var failures = 0;
        var nextSlow = DateTimeOffset.MinValue;
        var nextBulk = DateTimeOffset.MinValue;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!_probed)
                {
                    await ConnectAsync(cancellationToken).ConfigureAwait(false);
                    _log.LogInformation(
                        "{Name}: {Model}, firmware {Firmware}, device {DeviceId} at {Host}, {Count} properties",
                        DisplayName, Info!.Model, Info.Firmware, Info.DeviceId, Address, _snapshot.Supported.Count);
                    Ready?.Invoke(this);
                    nextSlow = DateTimeOffset.UtcNow + _timings.Slow;
                    nextBulk = DateTimeOffset.UtcNow + _timings.Bulk;
                }
                else
                {
                    var now = DateTimeOffset.UtcNow;
                    bool everything;
                    lock (_sync)
                    {
                        everything = _refreshAllAt != DateTimeOffset.MinValue && now >= _refreshAllAt;
                        if (everything)
                        {
                            _refreshAllAt = DateTimeOffset.MinValue;
                        }
                    }

                    var slow = everything || now >= nextSlow;
                    await PollAsync(slow, cancellationToken).ConfigureAwait(false);
                    if (slow)
                    {
                        nextSlow = now + _timings.Slow;
                    }

                    if (now >= nextBulk)
                    {
                        nextBulk = now + _timings.Bulk;
                        await PollBulkAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                failures = 0;
                MarkSeen();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (MiioException ex)
            {
                failures++;
                NoteFailure(ex, failures);

                if (ex.IsTimeout && (failures % 3 == 0 || Address.Equals(IPAddress.Any)))
                {
                    // At 0.0.0.0 (no host, or a failed DNS lookup) search at
                    // once instead of waiting for three failures.
                    await TryRediscoverAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A fault in this program, such as an answer in a shape nobody
                // expected. Say so and carry on: polling must not end quietly.
                failures++;
                _log.LogError(ex, "{Name}: reading the robot failed", DisplayName);
                NoteFailure(new MiioException(ex.Message), failures);
            }

            // A robot that was answering a moment ago is asked again soon, so that
            // it is reported as gone within about half a minute and one lost
            // exchange costs nothing. One that is gone is asked ever more rarely.
            TimeSpan delay;
            if (failures == 0)
            {
                delay = _snapshot.VacuumState is "cleaning" or "returning" ? _timings.PollActive : _timings.Poll;
            }
            else if (Online)
            {
                delay = _timings.PollActive < _timings.Poll ? _timings.PollActive : _timings.Poll;
            }
            else
            {
                var rounds = Math.Max(1, failures - _timings.OfflineAfter + 1);
                delay = TimeSpan.FromSeconds(Math.Min(_timings.OfflineRetryMax.TotalSeconds, _timings.Poll.TotalSeconds * rounds));
            }

            try
            {
                // While the robot reports changes by itself, the wait is made
                // longer one step at a time, so that polling is back to normal
                // soon after the reports stop.
                var waited = Stopwatch.StartNew();
                while (!await _wake.WaitAsync(delay, cancellationToken).ConfigureAwait(false)
                    && failures == 0 && Pushes && waited.Elapsed + delay <= _timings.PollWithPushes)
                {
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>The robot is reporting changes by itself at the moment.</summary>
    private bool Pushes => LastPush is { } last && DateTimeOffset.UtcNow - last < _timings.PushesLast;

    // ---- What the robot says by itself ---------------------------------------

    private void TakePush(IReadOnlyList<MiotValue> values)
    {
        // A live map frame (6.1) arrives this way during a clean. It is not
        // a value to store, but the map publisher draws it, so it goes out
        // before the tier filter drops it. Every frame goes out: the frame
        // ids must follow one another for the P-frame overlay to apply, and
        // a throttled frame leaves a gap. The publisher throttles the
        // picture itself.
        if (_probed)
        {
            foreach (var value in values)
            {
                if (value.Siid == DreameCatalog.MapData.Siid && value.Piid == DreameCatalog.MapData.Piid
                    && value.Value is JsonValue text && text.TryGetValue<string>(out var frame) && frame.Length > 15)
                {
                    MapFrame?.Invoke(this, frame);
                    break;
                }
            }
        }

        lock (_sync)
        {
            _lastPush = LastSeen = DateTimeOffset.UtcNow;

            // Map data and the like also comes this way. It is left alone, as it is when polling.
            var known = values.Where(v => DreameCatalog.Find(v.Siid, v.Piid) is { } p && p.Tier != PollTier.Skip).ToList();
            foreach (var value in known)
            {
                // As with a setting: a poll that was already under way must not undo this.
                _writtenAt[(value.Siid, value.Piid)] = ++_writes;
            }

            if (!_probed)
            {
                // The first look at the robot has not finished yet. Announcing
                // it with the few properties in this report would be wrong: a
                // stored robot already has a supported list, but the values
                // are still mostly missing. The probe takes them along.
                foreach (var value in known)
                {
                    _values[(value.Siid, value.Piid)] = value.Value;
                }

                return;
            }

            var isNew = known.Count(v => _supported.Add((v.Siid, v.Piid))) > 0;
            if (!Apply(known) && isNew)
            {
                Publish();
            }
        }
    }

    private void TakeIdentity()
    {
        RobotInfo? info;
        lock (_sync)
        {
            info = Info;
        }

        if (info is not null)
        {
            TakeIdentity(info);
        }
    }

    /// <summary>What the robot said about itself, over what was known, over <paramref name="fallback"/>.</summary>
    private void TakeIdentity(RobotInfo fallback)
    {
        RobotInfo? before;
        lock (_sync)
        {
            before = Info;
            var said = _pushing!.Identity;
            var start = before?.DeviceId == fallback.DeviceId ? before : fallback;
            Info = start with
            {
                Model = said.Model ?? start.Model,
                Firmware = said.Firmware ?? start.Firmware,
                Mac = said.Mac ?? start.Mac,
            };
        }

        // Announced already, and now something is different, such as the
        // firmware from a cloud robot's boot report, which can arrive
        // while the first probe is still running.
        if (Info != before)
        {
            Ready?.Invoke(this);
        }
    }

    public string DisplayName => Config.Name ?? Info?.Model ?? Config.Host ?? "robot";

    private void MarkSeen()
    {
        LastSeen = DateTimeOffset.UtcNow;
        LastError = null;
        if (!Online)
        {
            Online = true;
            _log.LogInformation("{Name} is reachable at {Host}", DisplayName, Address);
            Changed?.Invoke(this);
        }
    }

    private void NoteFailure(MiioException ex, int failures)
    {
        LastError = ex.Message;
        if (failures == 1 || failures % 30 == 0)
        {
            _log.LogWarning("{Name}: {Message}", DisplayName, ex.Message);
        }

        if (Online && (failures >= _timings.OfflineAfter || ex.IsTokenProblem))
        {
            Online = false;
            _log.LogWarning("{Name} is not reachable", DisplayName);
            Changed?.Invoke(this);
        }
        else if (!Online && failures == 1)
        {
            // Lets the panel show the reason straight away.
            Changed?.Invoke(this);
        }
    }

    /// <summary>
    /// Looks for the robot's device id on the local network and follows it to a
    /// new address. The cloud is not there to say where the robot went.
    /// </summary>
    private async Task TryRediscoverAsync(CancellationToken cancellationToken)
    {
        var deviceId = Info?.DeviceId ?? Config.DeviceId;
        if (_discover is null || deviceId is null)
        {
            return;
        }

        try
        {
            var found = await _discover(cancellationToken).ConfigureAwait(false);
            var match = found.FirstOrDefault(f => f.DeviceId == deviceId);
            if (match is not null && !match.Address.Equals(Address))
            {
                _log.LogInformation("{Name} moved from {Old} to {New}", DisplayName, Address, match.Address);
                _client.MoveTo(match.Address);
                // Save the new address, so a restart starts there instead of
                // at the old one (or at 0.0.0.0 after a failed DNS lookup).
                Ready?.Invoke(this);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug("{Name}: discovery failed: {Message}", DisplayName, ex.Message);
        }
    }

    /// <summary>
    /// Asks for every property in the catalogue once. A property the robot
    /// answers with code 0 exists on this model. A batch the robot refuses or
    /// ignores is split in two and tried again, down to single properties.
    /// A property that could not be read is asked for once more at the end.
    /// </summary>
    public async Task ProbeAsync(CancellationToken cancellationToken, bool includeSkipped = false)
    {
        var since = WritesSoFar();
        var wanted = DreameCatalog.Properties.Where(p => includeSkipped || p.Tier != PollTier.Skip).ToList();
        var answers = new Dictionary<(int, int), JsonNode?>();
        var failed = new List<DreameProperty>();

        async Task ReadAsync(IReadOnlyList<DreameProperty> batch, bool first)
        {
            try
            {
                var values = await _client
                    .GetPropertiesAsync([.. batch.Select(p => p.Id)], first ? null : ProbeCall, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var value in values.Where(v => v.Code == 0))
                {
                    answers[(value.Siid, value.Piid)] = value.Value;
                }
            }
            catch (MiioException ex) when (!ex.IsTokenProblem && (!ex.IsTimeout || ex.AnsweredHello))
            {
                // Refused, or ignored although the robot still answers the hello:
                // one property in the batch may be to blame. A robot that is gone
                // altogether ends the probe instead, at whichever batch, so that
                // half a list of properties is never taken for the whole.
                if (batch.Count == 1)
                {
                    _log.LogDebug("{Name}: {Property} is not answered: {Message}", DisplayName, batch[0], ex.Message);
                    failed.Add(batch[0]);
                    return;
                }

                var half = batch.Count / 2;
                await ReadAsync([.. batch.Take(half)], false).ConfigureAwait(false);
                await ReadAsync([.. batch.Skip(half)], false).ConfigureAwait(false);
            }
        }

        MiioException NothingReadable() => new(
            "the robot answers the hello but none of its properties can be read; it may still be starting up");

        // The state properties first, with the normal retries: if this fails the
        // robot is not reachable and there is no point in going through the rest.
        var fast = wanted.Where(p => p.Tier == PollTier.Fast).ToList();
        foreach (var batch in fast.Chunk(Miot.MaxBatch))
        {
            await ReadAsync(batch, true).ConfigureAwait(false);

            if (answers.Count == 0 && failed.Count > 0)
            {
                throw NothingReadable();
            }
        }

        foreach (var batch in wanted.Where(p => p.Tier is PollTier.Slow or PollTier.Skip).Chunk(Miot.MaxBatch))
        {
            await ReadAsync(batch, false).ConfigureAwait(false);
        }

        foreach (var bulk in wanted.Where(p => p.Tier == PollTier.Bulk))
        {
            await ReadAsync([bulk], false).ConfigureAwait(false);
        }

        // A failed read may mean that the property does not exist, or that the
        // robot was busy just then. Ask again, between two reads of a property
        // it does have: if one of those fails, the list cannot be trusted and
        // the probe ends here, to be repeated later.
        if (failed.Count > 0)
        {
            if (answers.Count == 0)
            {
                throw NothingReadable();
            }

            var known = wanted.First(p => answers.ContainsKey(p.Id));
            var again = failed.ToList();
            failed.Clear();
            await _client.GetPropertiesAsync([known.Id], null, cancellationToken).ConfigureAwait(false);
            foreach (var property in again)
            {
                await ReadAsync([property], false).ConfigureAwait(false);
            }

            await _client.GetPropertiesAsync([known.Id], null, cancellationToken).ConfigureAwait(false);
        }

        lock (_sync)
        {
            // What was set or reported while the reading went on is newer than what was read.
            foreach (var (id, _) in _writtenAt.Where(pair => pair.Value > since))
            {
                if (_values.TryGetValue(id, out var newer))
                {
                    // A single-entry report of 4.50 merges into the full list just read.
                    answers[id] = id == DreameCatalog.AutoSwitchSettings.Id && answers.TryGetValue(id, out var read)
                        && read is not null && newer is not null
                        ? MergeSwitchSettings(read, newer)
                        : newer;
                }
            }

            _values = answers;
            _supported = [.. answers.Keys];
            _probed = true;
            Publish();
        }
    }

    private async Task PollAsync(bool includeSlow, CancellationToken cancellationToken)
    {
        var supported = _snapshot.Supported;
        var wanted = DreameCatalog.Properties
            .Where(p => supported.Contains(p.Id) && (p.Tier == PollTier.Fast || (includeSlow && p.Tier == PollTier.Slow)))
            .Select(p => p.Id)
            .ToList();

        if (wanted.Count == 0)
        {
            // A robot that answered nothing useful. Keep the link checked.
            await _client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var since = WritesSoFar();
        Apply(await _client.GetPropertiesAsync(wanted, null, cancellationToken).ConfigureAwait(false), since);
    }

    private async Task PollBulkAsync(CancellationToken cancellationToken)
    {
        // One request for all of them, as in PollAsync: the bulk tier has a
        // dozen-odd properties, and asking one by one wastes round-trips.
        var wanted = DreameCatalog.Properties
            .Where(p => p.Tier == PollTier.Bulk && _snapshot.Supported.Contains(p.Id))
            .Select(p => p.Id)
            .ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        try
        {
            var since = WritesSoFar();
            Apply(await _client.GetPropertiesAsync(wanted, ProbeCall, cancellationToken).ConfigureAwait(false), since);
        }
        catch (MiioException ex) when (!ex.IsTokenProblem)
        {
            if (ex.IsTimeout && !ex.AnsweredHello)
            {
                // The robot is gone, not just slow: say so, so the poll loop
                // counts a failure instead of recording it as just seen.
                throw;
            }

            _log.LogDebug("{Name}: bulk poll: {Message}", DisplayName, ex.Message);
        }
    }

    private long WritesSoFar()
    {
        lock (_sync)
        {
            return _writes;
        }
    }

    /// <param name="since">
    /// For values read from the robot: <see cref="WritesSoFar"/> from before the
    /// read began. A property written after that is left alone, because the
    /// value read may be from before the write. The next poll has the real one.
    /// </param>
    /// <returns>Whether anything changed.</returns>
    private bool Apply(IReadOnlyList<MiotValue> values, long since = long.MaxValue)
    {
        lock (_sync)
        {
            var changed = false;
            Dictionary<(int, int), JsonNode?>? next = null;
            foreach (var value in values)
            {
                if (value.Code != 0)
                {
                    continue;
                }

                var id = (value.Siid, value.Piid);
                if (_writtenAt.TryGetValue(id, out var written) && written > since)
                {
                    continue;
                }

                // 4.50 reports a changed entry alone, not the whole list (inferred from
                // Dreame-local); merging keeps the other settings from looking unknown.
                JsonNode? incoming = value.Value;
                if (id == DreameCatalog.AutoSwitchSettings.Id && incoming is not null
                    && _values.TryGetValue(id, out var previous) && previous is not null)
                {
                    incoming = MergeSwitchSettings(previous, incoming);
                    if (JsonNode.DeepEquals(previous, incoming))
                    {
                        continue;
                    }
                }
                else if (_values.TryGetValue(id, out var old) && JsonNode.DeepEquals(old, incoming))
                {
                    continue;
                }

                next ??= new Dictionary<(int, int), JsonNode?>(_values);
                next[id] = incoming;
                changed = true;
            }

            if (changed)
            {
                _values = next!;
                Publish();
            }

            return changed;
        }
    }

    /// <summary>Parses a value that may be JSON text or already an array or object.</summary>
    private static JsonNode? AsJson(JsonNode? node)
    {
        try
        {
            return node switch
            {
                null => null,
                JsonValue value when value.TryGetValue<string>(out var text) =>
                    string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text),
                _ => node.DeepClone(),
            };
        }
        catch (JsonException)
        {
            // Text that is not JSON: the robot said something unparsable; say nothing.
            return null;
        }
    }

    /// <summary>
    /// Merges a single-entry report of 4.50 into the list kept so far, as a list
    /// of <c>{k, v}</c> entries. A stored single object counts as a one-entry
    /// list. A report that cannot be read replaces the stored one as it stands.
    /// </summary>
    private static JsonNode MergeSwitchSettings(JsonNode previous, JsonNode reported)
    {
        var oldParsed = AsJson(previous);
        var oldEntries = oldParsed as JsonArray ?? (oldParsed as JsonObject is { } stored ? [stored] : null);
        var newParsed = AsJson(reported);
        var newEntries = newParsed as JsonArray ?? (newParsed as JsonObject is { } single ? [single] : null);
        if (oldEntries is null || newEntries is null)
        {
            return reported.DeepClone();
        }

        var merged = new JsonArray();
        foreach (var entry in oldEntries)
        {
            if (entry is JsonObject item && item["k"] is JsonValue key && key.TryGetValue<string>(out var name)
                && newEntries.OfType<JsonObject>().Any(n => n["k"] is JsonValue nk && nk.TryGetValue<string>(out var nn) && nn == name))
            {
                continue;
            }

            merged.Add(entry?.DeepClone());
        }

        foreach (var entry in newEntries)
        {
            merged.Add(entry?.DeepClone());
        }

        return merged;
    }

    /// <summary>Call with <see cref="_sync"/> held.</summary>
    private void Publish()
    {
        _snapshot = new DreameSnapshot(_values.ToFrozenDictionary(), _supported.ToFrozenSet());
        Changed?.Invoke(this);
    }

    /// <summary>Reads again soon: right after a command, and everything a little later.</summary>
    private void RefreshSoon()
    {
        lock (_sync)
        {
            _refreshAllAt = DateTimeOffset.UtcNow + _timings.AfterCommand;
        }

        _ = Task.Delay(_timings.AfterCommand).ContinueWith(_ => Wake(), TaskScheduler.Default);
    }

    /// <summary>Ends the wait for the next poll.</summary>
    private void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // A poll is already due.
        }
    }

    // ---- Commands ------------------------------------------------------------

    public Task StartAsync(CancellationToken ct)
    {
        var s = _snapshot;

        // Mapping that was paused cannot be resumed by "start"; it is asked for again.
        if (FastMappingPaused(s))
        {
            return StartFastMappingAsync(ct);
        }

        // A paused wash is resumed through the dock action, not by "start".
        if (s.SelfWashBase && (s.State == 21 || s.Int(DreameCatalog.SelfWashBaseStatus) == 4))
        {
            return DockAsync(DreameDock.ResumeWashing, ct);
        }

        // Paused on the way to the dock for a wash (3), a drain (6) or drying (7): carry on to the wash.
        if (s.SelfWashBase && s.Int(DreameCatalog.SelfWashBaseStatus) is 3 or 6 or 7
            && (s.State == 3 || s.Int(DreameCatalog.Status) == 1))
        {
            return DockAsync(DreameDock.StartWashing, ct);
        }

        // Paused on the way home, from any kind of job: carry on going home.
        if (!s.Docked && s.Int(DreameCatalog.TaskStatus) is 11 or 16 or 17 or 18)
        {
            return ActionAsync(DreameCatalog.ActionCharge, null, ct);
        }

        return ActionAsync(DreameCatalog.ActionStart, null, ct);
    }

    public Task PauseAsync(CancellationToken ct)
    {
        var s = _snapshot;
        if (s.SelfWashBase && (s.State == 9 || s.Int(DreameCatalog.SelfWashBaseStatus) is 1 or 5))
        {
            return DockAsync(DreameDock.PauseWashing, ct);
        }

        return ActionAsync(DreameCatalog.ActionPause, null, ct);
    }

    public Task StopAsync(CancellationToken ct)
    {
        var s = _snapshot;

        // Mapping is ended by sending the robot home, not by "stop".
        if (s.Int(DreameCatalog.TaskStatus) == 5 || s.Int(DreameCatalog.Status) == DreameTask.FastMapping || FastMappingPaused(s))
        {
            return ReturnToBaseAsync(ct);
        }

        // Drying is stopped only when no job is waiting to carry on afterwards;
        // with one, "stop" ends the job.
        var jobWaiting = s.Int(DreameCatalog.TaskStatus) is not (null or 0 or 11) || s.Int(DreameCatalog.CleaningPaused) is > 0;
        if (s.SelfWashBase && !jobWaiting && s.VacuumState is not ("cleaning" or "paused" or "returning")
            && (s.State == 8 || s.Int(DreameCatalog.SelfWashBaseStatus) == 2) && DockTakesArguments)
        {
            return DockAsync(DreameDock.StopDrying, ct);
        }

        return ActionAsync(DreameCatalog.ActionStop, null, ct);
    }

    /// <summary>The warnings the app can dismiss; the robot ignores the request for any other.</summary>
    private static readonly HashSet<int> ClearableWarnings = [20, 68, 70, 82, 84, 114, 117, 121, 123, 213, 214];

    /// <summary>Making a new map (task 5), or that paused (task 10), while the robot stands still.</summary>
    private static bool FastMappingPaused(DreameSnapshot s) =>
        s.Int(DreameCatalog.TaskStatus) is 5 or 10 && s.State is 2 or 3 or 4;

    /// <summary>
    /// Splits a room along a straight line (in millimetres, map
    /// coordinates) with a map edit, the way the app does: an
    /// <c>update_map_data</c> action (6.2) carrying
    /// <c>{"dsrid": [x1, y1, x2, y2, segment], "mapid": mapId}</c>.
    /// The robot creates a new segment id for one side.
    /// </summary>
    public Task SplitRoomAsync(int mapId, int segment, int x1, int y1, int x2, int y2, CancellationToken ct)
    {
        var edit = new JsonObject
        {
            ["dsrid"] = new JsonArray(x1, y1, x2, y2, segment),
            ["mapid"] = mapId,
        };
        return MapEditAsync(edit, ct);
    }

    /// <summary>
    /// Merges two rooms back into one with a map edit:
    /// <c>{"msr": [first, second], "mapid": mapId}</c>.
    /// </summary>
    public Task MergeRoomsAsync(int mapId, int first, int second, CancellationToken ct)
    {
        var edit = new JsonObject
        {
            ["msr"] = new JsonArray(first, second),
            ["mapid"] = mapId,
        };
        return MapEditAsync(edit, ct);
    }

    private Task MapEditAsync(JsonObject edit, CancellationToken ct) =>
        ActionAsync(DreameCatalog.ActionUpdateMapData,
            [(DreameCatalog.MapExtendData.Piid, JsonValue.Create(edit.ToJsonString()))], ct);

    public Task ReturnToBaseAsync(CancellationToken ct) => ActionAsync(DreameCatalog.ActionCharge, null, ct);

    public Task LocateAsync(CancellationToken ct) => ActionAsync(DreameCatalog.ActionLocate, null, ct);

    /// <summary>
    /// Dismisses the current warning. The robot wants to be told which one: its
    /// code, as a list in a string. A low-water notice is not an error code and
    /// is dismissed by writing its own property.
    /// </summary>
    public Task ClearWarningAsync(CancellationToken ct)
    {
        var s = _snapshot;
        if (s.ErrorCode != 0)
        {
            Require(
                ClearableWarnings.Contains(s.ErrorCode),
                $"'{s.ErrorName}' cannot be dismissed from here; it goes away when its cause does");
            var code = string.Create(CultureInfo.InvariantCulture, $"[{s.ErrorCode}]");
            return ActionAsync(
                DreameCatalog.ActionClearWarning,
                [(DreameCatalog.CleaningProperties.Piid, JsonValue.Create(code))],
                ct);
        }

        // 1 is "no warning"; anything above it is a notice that can be dismissed.
        Require(s.Int(DreameCatalog.LowWaterWarning) is > 1, "there is no warning to clear");
        return SetAsync(DreameCatalog.LowWaterWarning, JsonValue.Create(1), ct);
    }

    public Task StartAutoEmptyAsync(CancellationToken ct)
    {
        Require(_snapshot.AutoEmptyBase, "this robot has no dock that empties the dust bin");
        return ActionAsync(DreameCatalog.ActionStartAutoEmpty, null, ct);
    }

    public Task StartFastMappingAsync(CancellationToken ct) =>
        StartCustomAsync(DreameTask.FastMapping, null, ct);

    /// <summary>Washing and drying the mop pads. <paramref name="arguments"/> is one of <see cref="DreameDock"/>.</summary>
    public Task DockAsync(string arguments, CancellationToken ct)
    {
        Require(_snapshot.SelfWashBase, "this robot has no dock that washes the mop pads");
        Require(Config.Connection != RobotConnection.Local || Info?.FirmwareBuild is not null,
            "dock wash, dry and drain commands need a known firmware version");

        // Old firmware has one dock action without arguments, which starts a
        // wash. Pausing and resuming a wash go through the plain actions there.
        if (!DockTakesArguments && arguments == DreameDock.PauseWashing)
        {
            // The plain pause would pause a cleaning job just as well.
            var s = _snapshot;
            Require(s.State == 9 || s.Int(DreameCatalog.SelfWashBaseStatus) is 1 or 5, "no mop wash is running");
            return ActionAsync(DreameCatalog.ActionPause, null, ct);
        }

        if (!DockTakesArguments && arguments == DreameDock.ResumeWashing)
        {
            return ActionAsync(DreameCatalog.ActionStart, null, ct);
        }

        Require(
            DockTakesArguments || arguments == DreameDock.StartWashing,
            "this robot's firmware can only start a mop wash from here");

        IReadOnlyList<(int, JsonNode?)>? input = DockTakesArguments
            ? [(DreameCatalog.CleaningProperties.Piid, JsonValue.Create(arguments))]
            : null;
        return ActionAsync(DreameCatalog.ActionStartWashing, input, ct);
    }

    private bool DockTakesArguments => Info?.FirmwareBuild is not <= 1037;

    public Task SetSuctionLevelAsync(string name, CancellationToken ct)
    {
        var level = IndexOf(DreameSnapshot.SuctionLevels, name, "suction level");
        return SetAsync(DreameCatalog.SuctionLevel, JsonValue.Create(level), ct);
    }

    /// <summary>
    /// Do not disturb, from the task list (5.4) when the robot keeps one, else
    /// from the classic 5.1–5.3. With a task list only the first entry changes;
    /// weekdays and further entries stay.
    /// </summary>
    /// <summary>
    /// Reads one property now, rather than trusting the last poll: 5.4 and 4.50
    /// are Bulk tier, so the stored value can be minutes old, and a change made
    /// in the app meanwhile would be overwritten. Falls back to the stored
    /// value when the read fails, so a write still goes through.
    /// </summary>
    private async Task<JsonNode?> ReadFreshAsync(DreameProperty property, CancellationToken ct)
    {
        try
        {
            var values = await _client.GetPropertiesAsync([property.Id], ProbeCall, ct).ConfigureAwait(false);
            foreach (var value in values)
            {
                if (value.Code == 0)
                {
                    return value.Value;
                }
            }
        }
        catch (MiioException ex) when (!ex.IsTokenProblem)
        {
            _log.LogDebug("{Name}: fresh read of {Property} failed, using the stored value: {Message}", DisplayName, property, ex.Message);
        }

        return _snapshot.Raw(property);
    }

    public async Task SetDndAsync(bool? enabled, string? start, string? end, CancellationToken ct)
    {
        var fresh = await ReadFreshAsync(DreameCatalog.DndTask, ct).ConfigureAwait(false);
        var current = _snapshot.Dnd
            ?? throw new DreameCommandException("this robot reports no do not disturb setting");
        var next = (Enabled: enabled ?? current.Enabled, Start: start ?? current.Start, End: end ?? current.End);
        if (next.Start == next.End)
        {
            throw new DreameCommandException("the do not disturb start and end must not be the same");
        }

        var tasks = AsJson(fresh) as JsonArray;
        if (tasks is not null && _snapshot.Supports(DreameCatalog.DndTask))
        {
            var first = tasks.Count > 0 && tasks[0] is JsonObject existing
                ? existing
                : new JsonObject { ["id"] = 1, ["wk"] = 127, ["ss"] = 0 };
            first["en"] = JsonValue.Create(next.Enabled);
            first["st"] = JsonValue.Create(next.Start);
            first["et"] = JsonValue.Create(next.End);
            if (tasks.Count == 0 || tasks[0] is not JsonObject)
            {
                tasks.Insert(0, first);
            }

            await SetAsync(DreameCatalog.DndTask, JsonValue.Create(tasks.ToJsonString()), ct).ConfigureAwait(false);
            return;
        }

        if (enabled is { } on)
        {
            await SetAsync(DreameCatalog.Dnd, JsonValue.Create(on), ct).ConfigureAwait(false);
        }

        if (start is not null)
        {
            await SetAsync(DreameCatalog.DndStart, JsonValue.Create(start), ct).ConfigureAwait(false);
        }

        if (end is not null)
        {
            await SetAsync(DreameCatalog.DndEnd, JsonValue.Create(end), ct).ConfigureAwait(false);
        }
    }

    /// <summary>CleanGenius (<c>SmartHost</c> in 4.50): off, routine cleaning, or deep cleaning. Inferred from Dreame-local.</summary>
    public Task SetCleanGeniusAsync(string name, CancellationToken ct)
    {
        var level = IndexOf(DreameSnapshot.CleanGeniusLevels, name, "CleanGenius");
        return SetAsync(
            DreameCatalog.AutoSwitchSettings,
            JsonValue.Create($"{{\"k\":\"SmartHost\",\"v\":{level}}}"),
            ct);
    }

    public async Task SetCleaningModeAsync(string name, CancellationToken ct)
    {
        var s = _snapshot;
        var allowed = s.SettableCleaningModes;
        Require(allowed.Count > 0, "this robot's cleaning mode follows the fitted mop and cannot be set");
        if (!allowed.Contains(name, StringComparer.Ordinal))
        {
            throw new DreameCommandException($"cleaning mode '{name}' is not one of: {string.Join(", ", allowed)}");
        }

        // CleanGenius overrides mode, suction and water at the next start; turn it
        // off first, so the mode chosen here is the one the robot keeps. Read 4.50
        // fresh: the stored value can be minutes old.
        var switchSettings = AsJson(await ReadFreshAsync(DreameCatalog.AutoSwitchSettings, ct).ConfigureAwait(false));
        var entries = switchSettings as JsonArray ?? (switchSettings as JsonObject is { } single ? [single] : []);
        var genius = entries.OfType<JsonObject>().FirstOrDefault(item =>
            item["k"] is JsonValue k && k.TryGetValue<string>(out var name) && name == "SmartHost"
            && item["v"] is JsonValue v && v.TryGetValue<int>(out _));
        if (genius?["v"] is JsonValue gv && gv.TryGetValue<int>(out var level) && level > 0)
        {
            await SetCleanGeniusAsync("off", ct).ConfigureAwait(false);
        }

        if (s.Group is { } group)
        {
            var mode = name switch
            {
                "mopping_after_sweeping" => 3,
                "mopping" => 1,
                "sweeping" => 2,
                _ => 0,
            };
            await SetAsync(DreameCatalog.CleaningMode, JsonValue.Create((group with { Mode = mode }).Combine()), ct).ConfigureAwait(false);
            return;
        }

        Require(!s.GroupedCleaningMode, "the current cleaning mode is not known yet");
        var raw = IndexOf(DreameSnapshot.CleaningModes, name, "cleaning mode");
        await SetAsync(DreameCatalog.CleaningMode, JsonValue.Create(raw), ct).ConfigureAwait(false);
    }

    /// <summary>Water volume, or mop pad humidity on robots with a washing dock: low, medium or high.</summary>
    public Task SetWaterLevelAsync(string name, CancellationToken ct)
    {
        var level = IndexOf(DreameSnapshot.WaterLevels, name, "water level") + 1;
        var s = _snapshot;
        if (s.Group is { } group)
        {
            return SetAsync(DreameCatalog.CleaningMode, JsonValue.Create((group with { Humidity = level }).Combine()), ct);
        }

        Require(!s.GroupedCleaningMode, "the current mop settings are not known yet");
        return SetAsync(DreameCatalog.WaterVolume, JsonValue.Create(level), ct);
    }

    /// <summary>The area mopped before the robot goes back to wash its pads, in m².</summary>
    public Task SetSelfCleanAreaAsync(int area, CancellationToken ct)
    {
        var group = _snapshot.Group
            ?? throw new DreameCommandException("this robot has no mop washing interval, or it is not known yet");
        Require(area is >= 0 and <= 255, "the area must be between 0 and 255 m²");
        return SetAsync(DreameCatalog.CleaningMode, JsonValue.Create((group with { SelfCleanArea = area }).Combine()), ct);
    }

    /// <summary>Cleans rooms by their segment ids.</summary>
    public Task CleanSegmentsAsync(
        IReadOnlyList<int> segments, int repeats, string? suction, string? water, CancellationToken ct)
    {
        Require(segments.Count > 0, "no rooms given");
        var (fan, level) = Levels(suction, water);
        var s = _snapshot;

        // Robots with per-room settings take 1 as the order of every room; the
        // older ones take the position in the list.
        var customized = s.Supports(DreameCatalog.CustomizedCleaning);
        var selects = new JsonArray();
        for (var i = 0; i < segments.Count; i++)
        {
            selects.Add(new JsonArray(segments[i], Math.Max(1, repeats), fan, level, customized ? 1 : i + 1));
        }

        return StartCustomAsync(DreameTask.SegmentCleaning, new JsonObject { ["selects"] = selects }, ct);
    }

    /// <summary>Cleans rectangles given in map coordinates: x0, y0, x1, y1 in millimetres.</summary>
    public Task CleanZonesAsync(
        IReadOnlyList<IReadOnlyList<int>> zones, int repeats, string? suction, string? water, CancellationToken ct)
    {
        Require(zones.Count > 0, "no zones given");
        var (fan, level) = Levels(suction, water);
        var areas = new JsonArray();
        foreach (var zone in zones)
        {
            Require(zone.Count == 4, "a zone is four numbers: x0, y0, x1, y1");
            areas.Add(new JsonArray(zone[0], zone[1], zone[2], zone[3], Math.Max(1, repeats), fan, level));
        }

        return StartCustomAsync(DreameTask.ZoneCleaning, new JsonObject { ["areas"] = areas }, ct);
    }

    /// <summary>Cleans around points given in map coordinates: x, y in millimetres.</summary>
    public Task CleanSpotsAsync(
        IReadOnlyList<IReadOnlyList<int>> points, int repeats, string? suction, string? water, CancellationToken ct)
    {
        Require(points.Count > 0, "no points given");
        var (fan, level) = Levels(suction, water);
        var list = new JsonArray();
        foreach (var point in points)
        {
            Require(point.Count == 2, "a point is two numbers: x, y");
            list.Add(new JsonArray(point[0], point[1], Math.Max(1, repeats), fan, level));
        }

        return StartCustomAsync(DreameTask.SpotCleaning, new JsonObject { ["points"] = list }, ct);
    }

    private (int Fan, int Water) Levels(string? suction, string? water)
    {
        var s = _snapshot;
        var fan = suction is null
            ? s.Int(DreameCatalog.SuctionLevel) ?? 1
            : IndexOf(DreameSnapshot.SuctionLevels, suction, "suction level");
        var level = water is null
            ? s.WaterLevel ?? 2
            : IndexOf(DreameSnapshot.WaterLevels, water, "water level") + 1;
        return (fan, level);
    }

    private Task StartCustomAsync(int status, JsonObject? parameters, CancellationToken ct)
    {
        var input = new List<(int, JsonNode?)> { (DreameCatalog.Status.Piid, JsonValue.Create(status)) };
        if (parameters is not null)
        {
            // The robot expects the parameters as a string of compact JSON.
            input.Add((DreameCatalog.CleaningProperties.Piid, JsonValue.Create(parameters.ToJsonString())));
        }

        return ActionAsync(DreameCatalog.ActionStartCustom, input, ct);
    }

    /// <summary>Writes one property and checks that the robot took it.</summary>
    public async Task SetAsync(DreameProperty property, JsonNode? value, CancellationToken ct)
    {
        var result = await _client.SetPropertiesAsync([(property.Siid, property.Piid, value)], null, ct).ConfigureAwait(false);
        var code = result.Count > 0 ? result[0].Code : -1;
        if (code != 0)
        {
            throw new DreameCommandException($"the robot refused {property.Key} = {value?.ToJsonString() ?? "null"} (code {code})");
        }

        lock (_sync)
        {
            _writtenAt[property.Id] = ++_writes;
        }

        // Show the new value at once; the next poll confirms it.
        Apply([new MiotValue(property.Siid, property.Piid, 0, value?.DeepClone())]);
        RefreshSoon();
    }

    public async Task<MiotActionResult> ActionAsync(
        DreameAction action, IReadOnlyList<(int, JsonNode?)>? input, CancellationToken ct)
    {
        var result = await _client.ActionAsync(action.Siid, action.Aiid, input, ActionCall, ct).ConfigureAwait(false);
        RefreshSoon();
        if (!result.Ok)
        {
            throw new DreameCommandException($"the robot refused {action.Key} (code {result.Code})");
        }

        return result;
    }

    /// <summary>Any call the robot understands, for the things this bridge has no command for.</summary>
    public async Task<JsonNode?> RawAsync(string method, JsonNode? parameters, CancellationToken ct)
    {
        var result = await _client.SendAsync(method, parameters, ActionCall, ct).ConfigureAwait(false);
        if (method is not ("get_properties" or "miIO.info"))
        {
            RefreshSoon();
        }

        return result;
    }

    private static int IndexOf(IReadOnlyList<string> names, string name, string what)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new DreameCommandException($"{what} '{name}' is not one of: {string.Join(", ", names)}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new DreameCommandException(message);
        }
    }
}
