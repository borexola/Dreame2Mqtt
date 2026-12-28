using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Core;
using Dreame2Mqtt.Dreame;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Hass;

/// <summary>
/// Turns the map files a cloud robot uploads into a picture on MQTT.
///
/// The robot uploads its maps to the stand-in's upload server (see
/// <c>CloudUploadServer</c>): the saved map list as file <c>9</c>, the live
/// frames as files <c>0</c> and <c>1</c>. This publisher picks the newest
/// usable frame for each cloud robot, draws it as a PNG and publishes it
/// retained on <c>&lt;prefix&gt;/&lt;device id&gt;/map</c>, where the
/// <c>camera</c> entity in the discovery message reads it. The room names
/// from the saved map's <c>seg_inf</c> go back through <see cref="RoomsChanged"/>
/// so the vacuum's <c>segments</c> can come from the map instead of the
/// <c>rooms:</c> setting.
///
/// Inferred from Dreame-local's web page, which decodes the same files.
/// Only cloud robots upload maps: a Xiaomi-paired robot's map needs a
/// root-only key, so it never reaches the stand-in.
/// </summary>
public sealed class MapPublisher
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);

    private readonly IMqttLink _mqtt;
    private readonly ILogger _log;
    private readonly string _prefix;
    private readonly string _uploadsRoot;
    private readonly IReadOnlyList<uint> _deviceIds;
    private readonly Dictionary<uint, (string Path, DateTime Written, long Length)> _lastLive = new();
    private readonly Dictionary<uint, (string Path, DateTime Written, long Length)> _lastList = new();
    private readonly Dictionary<uint, DreameMap.Frame> _lastSaved = new();
    private readonly Dictionary<uint, HashSet<int>> _knownRooms = new();
    private readonly Dictionary<uint, IReadOnlyDictionary<int, (byte, byte, byte)>> _palette = new();
    private readonly Dictionary<uint, IReadOnlyDictionary<int, string>> _configuredNames = new();
    private readonly HashSet<uint> _roomBoundsLogged = new();
    private readonly Dictionary<uint, DreameMap.Frame> _lastFull = new();
    private readonly Dictionary<uint, int> _lastFrameId = new();
    private readonly Dictionary<uint, DateTimeOffset> _lastPublished = new();
    private readonly Dictionary<uint, string> _runPath = new();
    private readonly Dictionary<uint, int> _runMapId = new();
    private readonly Dictionary<uint, (int MapId, int X, int Y)> _lastCharger = new();
    private readonly HashSet<uint> _chargerLogged = new();
    private readonly Dictionary<uint, byte[]> _lastPng = new();
    private readonly Dictionary<uint, IReadOnlyDictionary<int, string>> _lastRooms = new();
    private readonly Dictionary<uint, System.Collections.Generic.Queue<string>> _pushed = new();
    private readonly Dictionary<uint, DreameMap.Frame> _pushedFrame = new();
    private readonly HashSet<uint> _renderLogged = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<uint, IReadOnlyList<DreameMap.RoomShape>> _roomShapes = new();
    private readonly Dictionary<uint, DateTimeOffset> _lastDataPublished = new();
    private readonly Dictionary<uint, int> _dataCounter = new();
    private readonly Dictionary<uint, DateTimeOffset> _runStarted = new();
    private readonly Dictionary<uint, string> _lastDataJson = new();
    private readonly Dictionary<uint, string> _lastDataState = new();
    private readonly Dictionary<uint, string> _lastCleanJson = new();
    private readonly Dictionary<uint, string> _lastCleanState = new();
    private readonly Dictionary<uint, DateTimeOffset?> _lastCleanEnded = new();
    private readonly Dictionary<uint, bool> _runActive = new();
    private readonly Dictionary<uint, FinishedRun> _finishedRun = new();
    private readonly Dictionary<uint, int> _dockVisits = new();
    private readonly HashSet<uint> _lastCleanPending = new();
    private readonly HashSet<uint> _lastCleanLoaded = new();

    /// <summary>A finished run, kept in memory until published and stored in <c>data</c>.</summary>
    private sealed record FinishedRun(DateTimeOffset Started, DateTimeOffset Ended, int MapId, string Path);

    public MapPublisher(IMqttLink mqtt, ILogger log, string prefix, string dataDir, IEnumerable<uint> cloudDeviceIds,
        int mapScale = 4, bool mapLabels = true,
        IReadOnlyDictionary<uint, IReadOnlyDictionary<int, string>>? configuredNames = null)
    {
        _mqtt = mqtt;
        _log = log;
        _prefix = prefix;
        _uploadsRoot = Path.Combine(dataDir, "uploads");
        _deviceIds = [.. cloudDeviceIds];
        MapScale = mapScale;
        MapLabels = mapLabels;
        if (configuredNames is not null)
        {
            foreach (var (deviceId, names) in configuredNames)
            {
                _configuredNames[deviceId] = names;
            }
        }
    }

    /// <summary>Pixels per map cell in the published picture.</summary>
    public int MapScale { get; }

    /// <summary>Whether room names are drawn on the picture.</summary>
    public bool MapLabels { get; }

    /// <summary>
    /// Raised when a robot's room names from its map change. Returns whether
    /// the names were taken on a robot: at startup the map check can run
    /// before the robot's first probe, and the names must be offered again
    /// rather than cached away unseen.
    /// </summary>
    public event Func<uint, IReadOnlyDictionary<int, string>, bool>? RoomsChanged;

    /// <summary>
    /// A live map frame pushed by the robot (property 6.1). Queued so every
    /// frame reaches the base in order — the robot pushes several per 15 s,
    /// and keeping only the last one left frame-id gaps. The picture is
    /// throttled in <see cref="DrawAsync"/>, not here.
    /// </summary>
    public void Pushed(uint deviceId, string frame)
    {
        if (!_pushed.TryGetValue(deviceId, out var queue))
        {
            queue = new System.Collections.Generic.Queue<string>();
            _pushed[deviceId] = queue;
        }

        queue.Enqueue(frame);
        _pushedFrame.Remove(deviceId);
    }

    /// <summary>The map topic of a robot.</summary>
    public string MapTopic(uint deviceId) => string.Create(CultureInfo.InvariantCulture, $"{_prefix}/{deviceId}/map");

    /// <summary>The map-data state topic of a robot (<c>"&lt;map_id&gt;:&lt;counter&gt;"</c>).</summary>
    public string MapDataTopic(uint deviceId) => string.Create(CultureInfo.InvariantCulture, $"{_prefix}/{deviceId}/map_data");

    /// <summary>The map-data attributes topic of a robot (the whole frame as JSON).</summary>
    public string MapDataAttributesTopic(uint deviceId) => string.Create(CultureInfo.InvariantCulture, $"{_prefix}/{deviceId}/map_data_attributes");

    /// <summary>The last-clean state topic of a robot (an ISO timestamp).</summary>
    public string LastCleanTopic(uint deviceId) => string.Create(CultureInfo.InvariantCulture, $"{_prefix}/{deviceId}/last_clean");

    /// <summary>The last-clean attributes topic of a robot (the finished run's frame and path).</summary>
    public string LastCleanAttributesTopic(uint deviceId) => string.Create(CultureInfo.InvariantCulture, $"{_prefix}/{deviceId}/last_clean_attributes");

    /// <summary>Checks the uploads folder about every 15 seconds and publishes what changed.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(CheckEvery, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                foreach (var deviceId in _deviceIds)
                {
                    await RefreshAsync(deviceId, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogDebug("Map check failed: {Message}", ex.Message);
            }
        }
    }

    /// <summary>
    /// Republishes every cached map picture and data payload: after a
    /// reconnect, when the broker may have lost the retained ones.
    /// </summary>
    public async Task AnnounceAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var (deviceId, png) in _lastPng)
            {
                await _mqtt.PublishBytesAsync(MapTopic(deviceId), png, true, cancellationToken).ConfigureAwait(false);
            }

            foreach (var deviceId in _deviceIds)
            {
                if (_lastDataJson.TryGetValue(deviceId, out var json) && _lastDataState.TryGetValue(deviceId, out var state))
                {
                    await _mqtt.PublishAsync(MapDataAttributesTopic(deviceId), json, true, cancellationToken).ConfigureAwait(false);
                    await _mqtt.PublishAsync(MapDataTopic(deviceId), state, true, cancellationToken).ConfigureAwait(false);
                }

                if (_lastCleanJson.TryGetValue(deviceId, out var cleanJson) && _lastCleanState.TryGetValue(deviceId, out var cleanState))
                {
                    await _mqtt.PublishAsync(LastCleanAttributesTopic(deviceId), cleanJson, true, cancellationToken).ConfigureAwait(false);
                    await _mqtt.PublishAsync(LastCleanTopic(deviceId), cleanState, true, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshAsync(uint deviceId, CancellationToken cancellationToken)
    {
        // A pushed frame (6.1) is drawn first: it carries the robot's
        // position and cleaned path while it cleans, and the robot uploads
        // files only at the start and the end of a run. The saved map
        // (upload 9) supplies the room names live frames lack. Uploaded
        // live frames (0/1) come next, then the saved map itself.
        var saved = await SavedFrameAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (saved is not null)
        {
            ReportRooms(deviceId, saved);
        }

        if (_pushed.TryGetValue(deviceId, out var queue) && queue.Count > 0)
        {
            // Apply every queued frame in order, then draw once. DrawAsync
            // throttles the publish, but every frame still advances the base.
            while (queue.Count > 0)
            {
                var pushed = queue.Dequeue();
                if (!DreameMap.TryDecode(pushed, out var frame, out var why))
                {
                    _log.LogInformation("Map for {Did}: pushed frame is not usable: {Why}", deviceId, why);
                    continue;
                }

                if (frame is null)
                {
                    continue;
                }

                _pushedFrame[deviceId] = frame;
                _lastFrameId.TryGetValue(deviceId, out var lastId);
                _log.LogInformation(
                    "Map for {Did}: pushed frame type {Type}, map {MapId}, frame {FrameId} (last {LastId}), origin ({OriginX}, {OriginY}), {Width}×{Height}",
                    deviceId, frame.Type, frame.MapId, frame.FrameId, lastId, frame.Origin.X, frame.Origin.Y, frame.Width, frame.Height);
                var baseFrame = _lastFull.TryGetValue(deviceId, out var full) ? full : saved;
                if (baseFrame is null)
                {
                    // No full frame yet: a fragment alone is not the floor
                    // plan, so keep whatever picture is already shown.
                    _log.LogInformation("Map for {Did}: no full frame to lay the pushed frame on", deviceId);
                    continue;
                }

                // A P-frame overlays when it is newer than the last one of
                // the same map; the robot may skip ids, so "greater than"
                // is enough — an exact "+1" missed every frame on hardware.
                var follows = frame.Type != 'P' || frame.MapId == baseFrame.MapId
                    && (!_lastFrameId.TryGetValue(deviceId, out var seen) || frame.FrameId > seen);
                // A P-frame's tr holds only its newest segment, so the run's
                // path is accumulated here, as Dreame-local does. A full
                // frame starts a new run's path with its own tr.
                var path = frame.Type == 'I' ? frame.Path ?? "" : AccumulatePath(deviceId, frame.Path, frame.MapId);
                _log.LogInformation(
                    "Map for {Did}: path segment {Segment} ({SegmentLength} chars) accumulated to {PathLength} chars",
                    deviceId, frame.Path ?? "(none)", frame.Path?.Length ?? 0, path.Length);
                if (!follows || frame.Width == 0)
                {
                    // Not a newer frame of this map, or a position-only
                    // frame: its pixel window belongs to another base (or
                    // there is none). Still move the robot and the path
                    // from this frame, so the picture stays live.
                    _log.LogInformation(
                        "Map for {Did}: pushed frame {Reason} (map {MapId}, frame {FrameId}, last {LastId}, base map {BaseMap}, base frame {BaseFrameId}); moving the robot only",
                        deviceId, follows ? "is position-only" : "does not follow the last one",
                        frame.MapId, frame.FrameId, lastId, baseFrame.MapId, baseFrame.FrameId);
                    _lastFrameId[deviceId] = frame.FrameId;
                    await DrawAsync(deviceId, DreameMap.Composite(baseFrame, frame, overlayPixels: false, pathOverride: path, roomLayer: saved), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                _lastFrameId[deviceId] = frame.FrameId;
                await DrawAsync(deviceId, DreameMap.Composite(baseFrame, frame, pathOverride: path, roomLayer: saved), cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        foreach (var source in LiveSources(deviceId))
        {
            var info = new FileInfo(source.Path);
            var stamp = (source.Path, info.LastWriteTimeUtc, info.Length);
            if (_lastLive.TryGetValue(deviceId, out var seen) && seen.Equals(stamp))
            {
                return; // the newest live frame was already drawn
            }

            var frame = DreameMap.Decode(await File.ReadAllTextAsync(source.Path, cancellationToken).ConfigureAwait(false));
            _lastLive[deviceId] = stamp; // only after a successful read, so a failure retries
            if (frame is null)
            {
                _log.LogDebug("Map for {Did}: live frame in {Path} is not usable", deviceId, source.Path);
                continue;
            }

            _log.LogInformation("Map for {Did}: uploaded frame in {Path} (type {Type}, map {MapId}, frame {FrameId}) carries a path of {PathLength} chars",
                deviceId, Path.GetFileName(source.Path), frame.Type, frame.MapId, frame.FrameId, frame.Path?.Length ?? 0);
            await DrawAsync(deviceId, frame, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (saved is not null)
        {
            await DrawAsync(deviceId, saved, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Appends a P-frame's path segment to the run's accumulated path. Each
    /// segment starts with an absolute M/S/W token, so concatenation works;
    /// a segment already at the end is not added twice. The path is kept
    /// in <c>data</c> so a restart mid-run resumes the track instead of
    /// starting from nothing.
    /// </summary>
    private string AccumulatePath(uint deviceId, string? segment, int mapId)
    {
        var accumulated = _runPath.TryGetValue(deviceId, out var current) ? current : "";
        // A new run has a new map id: the previous run's track must not
        // be drawn in it. Only a stored path with the same map id is
        // resumed after a restart.
        if (!string.IsNullOrEmpty(accumulated) && _runMapId.TryGetValue(deviceId, out var kept) && kept != mapId)
        {
            _log.LogInformation("Map for {Did}: new run (map {MapId}, was map {KeptMapId}); clearing the accumulated path",
                deviceId, mapId, kept);
            accumulated = "";
        }

        if (string.IsNullOrEmpty(accumulated))
        {
            // First accumulation after a restart: resume the stored path
            // if it belongs to the same map (the same run).
            accumulated = LoadStoredPath(deviceId, mapId);
        }

        if (!string.IsNullOrEmpty(segment) && !accumulated.EndsWith(segment, StringComparison.Ordinal))
        {
            accumulated += segment;
        }

        _runPath[deviceId] = accumulated;
        _runMapId[deviceId] = mapId;
        StorePath(deviceId, mapId, accumulated, "a P-frame accumulated", first: false);

        return accumulated;
    }

    /// <summary>
    /// Loads the stored path for a map id from <c>data</c>, if it belongs
    /// to that map (the same run). Returns "" when there is none. Used on
    /// the first accumulation after a restart and on the first render of a
    /// base frame with no <c>tr</c>, so a paused robot keeps its track.
    /// </summary>
    private string LoadStoredPath(uint deviceId, int mapId)
    {
        try
        {
            var stored = File.ReadAllText(Path.Combine(_uploadsRoot, "..", "map-path-" + deviceId + ".txt"));
            var newline = stored.IndexOf('\n');
            if (newline > 0 && int.TryParse(stored[..newline], out var keptMapId) && keptMapId == mapId)
            {
                var path = stored[(newline + 1)..];
                _runPath[deviceId] = path;
                _runMapId[deviceId] = mapId;
                _log.LogInformation("Map for {Did}: reloaded the stored path for map {MapId}: {Length} chars, from \"{Head}\" to \"{Tail}\"",
                    deviceId, mapId, path.Length,
                    path[..Math.Min(20, path.Length)],
                    path[^Math.Min(20, path.Length)..]);
                return path;
            }

            _log.LogInformation(
                "Map for {Did}: stored path skipped (stored map {KeptMapId}, this frame's map {MapId})",
                deviceId, newline > 0 && int.TryParse(stored[..newline], out var storedMap) ? storedMap.ToString() : "(unreadable)", mapId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogInformation("Map for {Did}: no stored path to reload ({Reason})", deviceId, ex.Message);
        }

        return "";
    }

    /// <summary>
    /// Loads the stored dock position for a map id from <c>data</c>, if it
    /// belongs to that map. Used after a restart, when the base frame may
    /// carry charger (0, 0) and the robot is paused.
    /// </summary>
    private void LoadStoredCharger(uint deviceId, int mapId)
    {
        try
        {
            var stored = File.ReadAllText(Path.Combine(_uploadsRoot, "..", "map-charger-" + deviceId + ".txt"));
            var parts = stored.Split('\n');
            if (parts.Length >= 3 && int.TryParse(parts[0], out var keptMapId) && keptMapId == mapId
                && int.TryParse(parts[1], out var x) && int.TryParse(parts[2], out var y)
                && DreameMap.KnownCharger(x, y))
            {
                _lastCharger[deviceId] = (mapId, x, y);
                _log.LogInformation("Map for {Did}: reloaded the stored dock position for map {MapId}: ({X}, {Y})",
                    deviceId, mapId, x, y);
            }
            else
            {
                _log.LogInformation(
                    "Map for {Did}: stored dock position skipped (stored map {KeptMapId}, this frame's map {MapId})",
                    deviceId, parts.Length > 0 ? parts[0] : "(unreadable)", mapId);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No stored dock position yet.
        }
    }

    /// <summary>Stores the last valid dock position for a map id in <c>data</c>.</summary>
    private void StoreCharger(uint deviceId, int mapId, int x, int y)
    {
        try
        {
            File.WriteAllText(Path.Combine(_uploadsRoot, "..", "map-charger-" + deviceId + ".txt"),
                mapId + "\n" + x + "\n" + y);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Storing the dock position is a nicety, not a requirement.
        }
    }

    /// <summary>
    /// Writes the run's accumulated path to <c>data</c>, so a restart mid-run
    /// resumes the track instead of starting from nothing. Logged the first
    /// time in a run, so the store can be checked without a restart.
    /// </summary>
    private void StorePath(uint deviceId, int mapId, string path, string why, bool first)
    {
        try
        {
            File.WriteAllText(Path.Combine(_uploadsRoot, "..", "map-path-" + deviceId + ".txt"), mapId + "\n" + path);
            if (first)
            {
                _log.LogInformation("Map for {Did}: stored the run's path for map {MapId} ({Length} chars, {Why})",
                    deviceId, mapId, path.Length, why);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Storing the path is a nicety, not a requirement.
        }
    }

    /// <summary>Decodes the active map from the saved map list (upload 9), if it has one.</summary>
    private async Task<DreameMap.Frame?> SavedFrameAsync(uint deviceId, CancellationToken cancellationToken)
    {
        var list = Sources(deviceId).FirstOrDefault(s => s.Kind == SourceKind.MapList);
        if (list is null)
        {
            return null;
        }

        var info = new FileInfo(list.Path);
        var stamp = (list.Path, info.LastWriteTimeUtc, info.Length);
        if (_lastList.TryGetValue(deviceId, out var seen) && seen.Equals(stamp) && _lastSaved.TryGetValue(deviceId, out var cached))
        {
            return cached;
        }

        var frame = ActiveFrame(await File.ReadAllTextAsync(list.Path, cancellationToken).ConfigureAwait(false));
        _lastList[deviceId] = stamp;
        if (frame is not null)
        {
            _lastSaved[deviceId] = frame;
            // The room shapes (simplified outlines in the stable frame) are
            // stable for this map, so they are computed once here.
            _roomShapes[deviceId] = DreameMap.RoomShapes(frame);
            // The room palette (greedy colouring over the room adjacency)
            // is stable for this map, so it is computed once here.
            _palette[deviceId] = DreameMap.RoomPalette(frame);
            if (_roomBoundsLogged.Add(deviceId))
            {
                // Each room id's bounding box in cells, once: tells which
                // palette colour sits where (the palette repeats after 8).
                var bounds = new Dictionary<int, (int MinX, int MinY, int MaxX, int MaxY)>();
                var pixels = frame.Pixels;
                var live = frame.Info["fsm"] is System.Text.Json.Nodes.JsonValue fsm && fsm.TryGetValue<int>(out var flag) && flag == 1;
                for (var y = 0; y < frame.Height; y++)
                {
                    for (var x = 0; x < frame.Width; x++)
                    {
                        if (DreameMap.Classify(pixels[y * frame.Width + x], live) is { } kind
                            && kind.StartsWith("room:", StringComparison.Ordinal)
                            && int.TryParse(kind.AsSpan(5), System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out var id))
                        {
                            if (bounds.TryGetValue(id, out var b))
                            {
                                bounds[id] = (Math.Min(b.MinX, x), Math.Min(b.MinY, y), Math.Max(b.MaxX, x), Math.Max(b.MaxY, y));
                            }
                            else
                            {
                                bounds[id] = (x, y, x, y);
                            }
                        }
                    }
                }

                _log.LogInformation("Map for {Did}: rooms (map {MapId}, origin {OriginX},{OriginY}, grid {Grid} mm): {Rooms}",
                    deviceId, frame.MapId, frame.Origin.X, frame.Origin.Y, frame.GridMm,
                    string.Join("; ", bounds.OrderBy(p => p.Key).Select(p =>
                        $"{p.Key}: x {p.Value.MinX}-{p.Value.MaxX}, y {p.Value.MinY}-{p.Value.MaxY}")));
            }
            // The saved map is a full frame: it is the base for P-frames
            // until a fresher full frame arrives.
            _lastFull[deviceId] = frame;
            // Its seg_inf is the robot's room list, kept for the whole run
            // and applied to every render, whichever frame is the base.
            if (frame.Info["seg_inf"] is System.Text.Json.Nodes.JsonObject segInf)
            {
                _knownRooms[deviceId] = [.. segInf.Select(kv => int.TryParse(kv.Key,
                    System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : -1)
                    .Where(id => id > 0)];
                _log.LogInformation("Map for {Did}: base is the saved map (map {MapId}, frame {FrameId}, {RoomCount} rooms in seg_inf)",
                    deviceId, frame.MapId, frame.FrameId, _knownRooms[deviceId].Count);
            }
        }

        return frame;
    }

    private void ReportRooms(uint deviceId, DreameMap.Frame saved)
    {
        var rooms = DreameMap.RoomNames(saved);
        if (rooms.Count == 0 || _lastRooms.TryGetValue(deviceId, out var known) && SameRooms(known, rooms))
        {
            return;
        }

        // Only cache the names once a robot actually took them: the first
        // check can run before the robot's first probe, when there is no
        // robot to set them on yet.
        if (RoomsChanged?.Invoke(deviceId, rooms) == true)
        {
            _lastRooms[deviceId] = rooms;
        }
    }

    private async Task DrawAsync(uint deviceId, DreameMap.Frame frame, CancellationToken cancellationToken)
    {
        // A full frame is the base the next P-frame merges onto. A composite
        // already carries the update's frame id, so it becomes the base too;
        // it is never a fresh full frame, so the sequence check stays put.
        if (frame.Type != 'P')
        {
            _lastFull[deviceId] = frame;
            _lastFrameId[deviceId] = frame.FrameId;
            // A full frame starts a new run's path with its own tr. The
            // saved map (upload 9) is drawn on every start and has no tr:
            // do not reset the stored path for it, or a restart mid-run
            // loses the track before the next P-frame accumulates. An
            // uploaded I-frame may also carry no tr (the Gen 2's uploads
            // 0/1): keep the accumulated live path and draw that instead.
            var freshRun = frame.Info["seg_inf"] is null && !string.IsNullOrEmpty(frame.Path);
            if (freshRun)
            {
                _runPath[deviceId] = frame.Path ?? "";
                _runMapId[deviceId] = frame.MapId;
                StorePath(deviceId, frame.MapId, _runPath[deviceId], "a full frame started a new run", first: true);
            }
            _log.LogInformation(
                "Map for {Did}: base changed to a full frame (type {Type}, map {MapId}, frame {FrameId}, {Width}×{Height}, seg_inf {HasSegInf})",
                deviceId, frame.Type, frame.MapId, frame.FrameId, frame.Width, frame.Height,
                frame.Info["seg_inf"] is not null ? "yes" : "no");
        }
        else if (_lastFull.TryGetValue(deviceId, out var baseFrame) && baseFrame.Width == frame.Width && baseFrame.Height == frame.Height)
        {
            _lastFull[deviceId] = frame;
        }

        _knownRooms.TryGetValue(deviceId, out var knownRooms);
        _lastSaved.TryGetValue(deviceId, out var roomLayer);
        // A paused robot sends no frames, so after a restart the first
        // render of the base (the saved map, or an uploaded I-frame) has
        // no in-memory path yet. Load the stored path now, when the map
        // id matches, so the track shows until the robot moves again.
        if (string.IsNullOrEmpty(frame.Path) && !_runPath.ContainsKey(deviceId))
        {
            LoadStoredPath(deviceId, frame.MapId);
        }

        // Remember the last valid dock position for this map, and use it
        // whenever a frame reports an unknown charger — the base after a
        // restart may carry none, and a paused robot brings no P-frame.
        // (0, 0) and the int16 sentinels 32767 / -32768 mean "unknown".
        if (DreameMap.KnownCharger(frame.Charger.X, frame.Charger.Y))
        {
            _lastCharger[deviceId] = (frame.MapId, frame.Charger.X, frame.Charger.Y);
            StoreCharger(deviceId, frame.MapId, frame.Charger.X, frame.Charger.Y);
        }
        else if (!_lastCharger.TryGetValue(deviceId, out var remembered) || remembered.MapId != frame.MapId)
        {
            // No charger remembered for this map yet: read the stored one
            // (persisted like the path), so a paused robot after a restart
            // keeps its dock even if the first frame has no charger.
            LoadStoredCharger(deviceId, frame.MapId);
        }

        // Last resort: the saved map's header carries the dock position
        // in its own coordinate space, so use it when no remembered or
        // stored position is available for this frame's map.
        if (!_lastCharger.TryGetValue(deviceId, out var have) || have.MapId != frame.MapId)
        {
            if (roomLayer is not null && DreameMap.KnownCharger(roomLayer.Charger.X, roomLayer.Charger.Y))
            {
                _lastCharger[deviceId] = (frame.MapId, roomLayer.Charger.X, roomLayer.Charger.Y);
                _log.LogInformation("Map for {Did}: using the saved map's dock position ({X}, {Y}) for map {MapId}",
                    deviceId, roomLayer.Charger.X, roomLayer.Charger.Y, frame.MapId);
            }
        }

        // Once per render: which source supplied the dock, and why.
        if (_chargerLogged.Add(deviceId))
        {
            var (memId, memX, memY) = _lastCharger.TryGetValue(deviceId, out var mem) ? mem : (-1, 0, 0);
            string stored;
            try
            {
                stored = File.ReadAllText(Path.Combine(_uploadsRoot, "..", "map-charger-" + deviceId + ".txt")).Replace('\n', ',');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                stored = "(no file)";
            }

            _log.LogInformation(
                "Map for {Did}: charger source: frame ({FrameX},{FrameY}) map {FrameMap}; memory ({MemX},{MemY}) map {MemMap}; stored file '{Stored}'; using {Using}",
                deviceId, frame.Charger.X, frame.Charger.Y, frame.MapId, memX, memY, memId, stored,
                _lastCharger.TryGetValue(deviceId, out var use) && use.MapId == frame.MapId
                    ? $"memory ({use.X},{use.Y})" : "none");
        }

        // A full frame with no tr of its own (an uploaded I-frame) draws
        // the accumulated live path instead of no path at all — but only
        // when it belongs to this frame's map, not the previous run's.
        var pathOverride = string.IsNullOrEmpty(frame.Path)
            && _runPath.TryGetValue(deviceId, out var accumulated)
            && (!_runMapId.TryGetValue(deviceId, out var kept) || kept == frame.MapId)
            ? accumulated
            : null;

        // The map as data goes out from every frame batch, at most once
        // every 2 s (the picture below is throttled to 5 s). A run is
        // active while the robot is off the dock, and ends when it comes
        // back to it with a track — the robot only uploads at the start
        // and end of a run, so the track is the tell.
        var runPathNow = pathOverride ?? frame.Path ?? "";
        // Null when the dock or robot position is unknown: neither a start
        // nor an end can be told from a frame that does not place the robot.
        bool? robotOffDock = frame.Width > 0 && DreameMap.KnownCharger(frame.Robot.X, frame.Robot.Y)
            && _lastCharger.TryGetValue(deviceId, out var dockHere) && dockHere.MapId == frame.MapId
            ? Math.Abs(frame.Robot.X - dockHere.X) > frame.GridMm || Math.Abs(frame.Robot.Y - dockHere.Y) > frame.GridMm
            : null;
        NoteRun(deviceId, robotOffDock, !string.IsNullOrEmpty(runPathNow));
        if (!_lastDataPublished.TryGetValue(deviceId, out var lastData) || DateTimeOffset.UtcNow - lastData >= TimeSpan.FromSeconds(2))
        {
            _lastDataPublished[deviceId] = DateTimeOffset.UtcNow;
            await PublishDataAsync(deviceId, frame, pathOverride, runPathNow, cancellationToken).ConfigureAwait(false);
        }

        // The robot pushes several frames per 15 s; the picture only needs
        // one per 5 s. Every frame still updates the base above.
        if (_lastPublished.TryGetValue(deviceId, out var published) && DateTimeOffset.UtcNow - published < TimeSpan.FromSeconds(5))
        {
            return;
        }

        _lastPublished[deviceId] = DateTimeOffset.UtcNow;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        _palette.TryGetValue(deviceId, out var palette);
        _configuredNames.TryGetValue(deviceId, out var configuredNames);
        var png = DreameMap.Render(frame, scale: MapScale, knownRooms: knownRooms, roomLayer: roomLayer,
            pathOverride: pathOverride, labels: MapLabels,
            chargerOverride: _lastCharger.TryGetValue(deviceId, out var charger) && charger.MapId == frame.MapId
                ? (charger.X, charger.Y)
                : null,
            palette: palette, configuredNames: configuredNames);
        stopwatch.Stop();
        if (!_renderLogged.Contains(deviceId))
        {
            _renderLogged.Add(deviceId);
            _log.LogInformation("Map for {Did}: rendered {Width}×{Height} cells at scale {Scale} to {Bytes} bytes in {Ms} ms",
                deviceId, frame.Width, frame.Height, MapScale, png.Length, stopwatch.ElapsedMilliseconds);
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_lastPng.TryGetValue(deviceId, out var last) || !last.SequenceEqual(png))
            {
                // Cache first: AnnounceAsync resends it on reconnect if the
                // broker was away when this picture was drawn.
                _lastPng[deviceId] = png;
                if (_mqtt.IsConnected)
                {
                    await _mqtt.PublishBytesAsync(MapTopic(deviceId), png, true, cancellationToken).ConfigureAwait(false);
                    _log.LogInformation("Map for {Did} published ({Width}×{Height}, {Bytes} bytes)", deviceId, frame.Width, frame.Height, png.Length);
                }
            }
        }
        finally
        {
            _gate.Release();
        }

    }

    /// <summary>
    /// Tracks one run from the frames: it starts when the robot leaves the
    /// dock and ends when it comes back with a track, staying docked for a
    /// while — a mop wash or recharge visit mid-clean is not the end. The
    /// finished run is kept in memory (and stored in <c>data</c> like the
    /// stored path) until it is published as the last clean. A frame that
    /// places neither the dock nor the robot says nothing.
    /// </summary>
    private void NoteRun(uint deviceId, bool? robotOffDock, bool hasTrack)
    {
        if (robotOffDock is null)
        {
            return;
        }

        if (robotOffDock.Value)
        {
            _dockVisits[deviceId] = 0;
            if (!_runActive.TryGetValue(deviceId, out var active) || !active)
            {
                _runActive[deviceId] = true;
                _runStarted[deviceId] = DateTimeOffset.UtcNow;
            }

            return;
        }

        if (_runActive.TryGetValue(deviceId, out var wasActive) && wasActive && hasTrack)
        {
            // The robot is on the dock. A single docked frame may be a
            // wash visit: count consecutive docked draws, and only end
            // the run after several (about 15 s at the 5 s draw rate).
            var visits = _dockVisits.TryGetValue(deviceId, out var counted) ? counted + 1 : 1;
            _dockVisits[deviceId] = visits;
            if (visits < 3)
            {
                return;
            }

            _runActive[deviceId] = false;
            var ended = DateTimeOffset.UtcNow;
            _lastCleanEnded[deviceId] = ended;
            var finished = new FinishedRun(
                _runStarted.TryGetValue(deviceId, out var started) ? started : ended,
                ended,
                _runMapId.TryGetValue(deviceId, out var mapId) ? mapId : 0,
                _runPath.TryGetValue(deviceId, out var track) ? track : "");
            _finishedRun[deviceId] = finished;
            _lastCleanPending.Add(deviceId);
            StoreLastClean(deviceId, finished);
            _log.LogInformation("Map for {Did}: run ended (last clean stored)", deviceId);
        }
    }

    /// <summary>
    /// Publishes the map as data: the <c>Map data</c> sensor's attributes
    /// and state, from the stable frame of the saved map, and the
    /// <c>Last clean</c> sensor when a finished run has been stored and not
    /// yet published. A robot without a saved map yet publishes nothing:
    /// there is no stable frame to put the rooms in.
    /// </summary>
    private async Task PublishDataAsync(uint deviceId, DreameMap.Frame frame, string? pathOverride, string runPath,
        CancellationToken cancellationToken)
    {
        if (!_lastSaved.TryGetValue(deviceId, out var saved) || !_roomShapes.TryGetValue(deviceId, out var shapes))
        {
            return;
        }

        var (originX, originY, w, h) = DreameMap.DataFrame(saved);
        var grid = saved.GridMm;
        _palette.TryGetValue(deviceId, out var palette);
        var rooms = shapes.Select(shape => new MapData.Room(
                shape.Id,
                EffectiveName(deviceId, saved, shape.Id),
                DreameMap.RoomColour(shape.Id, palette),
                shape.AreaM2(grid),
                shape.Path, shape.Lx, shape.Ly))
            .OrderBy(room => room.Id)
            .ToList();

        // The dock: the remembered position for this map, else the frame's
        // charger, else the saved map's. Same sentinel rules as the picture.
        (double X, double Y)? dock = null;
        if (_lastCharger.TryGetValue(deviceId, out var remembered) && remembered.MapId == frame.MapId
            && DreameMap.KnownCharger(remembered.X, remembered.Y))
        {
            dock = DreameMap.MmToCell(remembered.X, remembered.Y, originX, originY, w, h, grid);
        }
        else if (DreameMap.KnownCharger(frame.Charger.X, frame.Charger.Y))
        {
            dock = DreameMap.MmToCell(frame.Charger.X, frame.Charger.Y, originX, originY, w, h, grid);
        }
        else if (DreameMap.KnownCharger(saved.Charger.X, saved.Charger.Y))
        {
            dock = DreameMap.MmToCell(saved.Charger.X, saved.Charger.Y, originX, originY, w, h, grid);
        }

        // The robot: only when the frame carries a position. A position-only
        // frame moves it; a frame with no charger still has a robot.
        (double X, double Y, double Angle)? robot = null;
        if (frame.Width > 0 && DreameMap.KnownCharger(frame.Robot.X, frame.Robot.Y))
        {
            var (rx, ry) = DreameMap.MmToCell(frame.Robot.X, frame.Robot.Y, originX, originY, w, h, grid);
            if (rx >= 0 && rx <= w && ry >= 0 && ry <= h)
            {
                robot = (rx, ry, DreameMap.HeadingToPicture(frame.Robot.Angle));
            }
        }

        var run = _runActive.TryGetValue(deviceId, out var active) && active
            ? new MapData.Run(true, _runStarted.TryGetValue(deviceId, out var started) ? started : DateTimeOffset.UtcNow, null)
            : _lastCleanEnded.TryGetValue(deviceId, out var ended) && ended is not null
                ? new MapData.Run(false, _runStarted.TryGetValue(deviceId, out var wasStarted) ? wasStarted : ended.Value, ended)
                : null;

        var json = MapData.BuildCurrent(new MapData.Current(
            frame.MapId, grid, w, h, (originX, originY), rooms, dock, robot, runPath, run)).ToJsonString();
        // Identical attributes (a parked robot, the saved map redrawn every
        // 5 s) need no new state: keep the counter, as the PNG does with
        // SequenceEqual.
        if (_lastDataJson.TryGetValue(deviceId, out var cached) && cached == json)
        {
            await PublishLastCleanAsync(deviceId, cancellationToken).ConfigureAwait(false);
            return;
        }

        var counter = _dataCounter.TryGetValue(deviceId, out var previous) ? previous + 1 : 1;
        _dataCounter[deviceId] = counter;
        var state = string.Create(CultureInfo.InvariantCulture, $"{frame.MapId}:{counter}");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Cache first, like the PNG: AnnounceAsync resends it on
            // reconnect if the broker was away when this frame was drawn.
            _lastDataJson[deviceId] = json;
            _lastDataState[deviceId] = state;
            if (_mqtt.IsConnected)
            {
                await _mqtt.PublishAsync(MapDataAttributesTopic(deviceId), json, true, cancellationToken).ConfigureAwait(false);
                await _mqtt.PublishAsync(MapDataTopic(deviceId), state, true, cancellationToken).ConfigureAwait(false);
                _log.LogInformation("Map data for {Did} published ({MapId}:{Counter}, {Bytes} bytes)", deviceId, frame.MapId, counter, json.Length);
            }
        }
        finally
        {
            _gate.Release();
        }

        await PublishLastCleanAsync(deviceId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes the <c>Last clean</c> sensor from the finished run in
    /// memory, whenever one is pending (a run just ended, or the stored
    /// one was loaded at startup). The pending flag clears only after a
    /// successful publish, so a disconnected broker loses nothing.
    /// </summary>
    private async Task PublishLastCleanAsync(uint deviceId, CancellationToken cancellationToken)
    {
        if (!_lastSaved.TryGetValue(deviceId, out var saved))
        {
            return;
        }

        LoadLastClean(deviceId);
        if (!_lastCleanPending.Contains(deviceId) || !_finishedRun.TryGetValue(deviceId, out var finished)
            || string.IsNullOrEmpty(finished.Path))
        {
            return;
        }

        var (originX, originY, w, h) = DreameMap.DataFrame(saved);
        var grid = saved.GridMm;
        var (area, rooms) = DreameMap.PathCoverage(finished.Path, saved);
        var clean = new MapData.LastClean(
            saved.MapId, grid, w, h, (originX, originY), finished.Path,
            finished.Started, finished.Ended,
            Math.Max(0, (int)Math.Round((finished.Ended - finished.Started).TotalMinutes)), area, rooms);
        var json = MapData.BuildLastClean(clean).ToJsonString();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _lastCleanJson[deviceId] = json;
            _lastCleanState[deviceId] = finished.Ended.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            if (_mqtt.IsConnected)
            {
                await _mqtt.PublishAsync(LastCleanAttributesTopic(deviceId), json, true, cancellationToken).ConfigureAwait(false);
                await _mqtt.PublishAsync(LastCleanTopic(deviceId), _lastCleanState[deviceId], true, cancellationToken).ConfigureAwait(false);
                _lastCleanPending.Remove(deviceId);
                _log.LogInformation("Last clean for {Did} published ({Ended})", deviceId, _lastCleanState[deviceId]);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The room name the card shows: the configured name wins over the map's.</summary>
    private string EffectiveName(uint deviceId, DreameMap.Frame saved, int id)
    {
        if (_configuredNames.TryGetValue(deviceId, out var configured) && configured.TryGetValue(id, out var name))
        {
            return name;
        }

        return DreameMap.RoomNames(saved).TryGetValue(id, out var mapName) ? mapName : "Room " + id.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Stores the finished run (start, end, map id, track) in <c>data</c>,
    /// like the stored path, so the last clean survives a restart.
    /// </summary>
    private void StoreLastClean(uint deviceId, FinishedRun finished)
    {
        try
        {
            File.WriteAllText(Path.Combine(_uploadsRoot, "..", "map-lastclean-" + deviceId + ".txt"),
                finished.Started.ToUnixTimeSeconds() + "\n" + finished.Ended.ToUnixTimeSeconds() + "\n"
                + finished.MapId + "\n" + finished.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Storing the last clean is a nicety, not a requirement.
        }
    }

    /// <summary>
    /// Loads the stored finished run once, at startup, into memory.
    /// </summary>
    private void LoadLastClean(uint deviceId)
    {
        if (!_lastCleanLoaded.Add(deviceId))
        {
            return;
        }

        try
        {
            var stored = File.ReadAllText(Path.Combine(_uploadsRoot, "..", "map-lastclean-" + deviceId + ".txt"));
            var parts = stored.Split('\n', 4);
            if (parts.Length >= 4
                && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var startedSeconds)
                && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var endedSeconds)
                && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mapId))
            {
                var finished = new FinishedRun(
                    DateTimeOffset.FromUnixTimeSeconds(startedSeconds),
                    DateTimeOffset.FromUnixTimeSeconds(endedSeconds), mapId, parts[3]);
                _finishedRun[deviceId] = finished;
                _lastCleanEnded[deviceId] = finished.Ended;
                _lastCleanPending.Add(deviceId);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No last clean stored yet.
        }
    }

    private enum SourceKind { MapList, LiveFrame }

    private sealed record Source(SourceKind Kind, string Path);

    /// <summary>
    /// Every uploaded file for a robot, newest first: the saved map list
    /// (<c>9</c>), then live frames (<c>0</c>, <c>1</c>, and <c>9.frame</c>,
    /// which Dreame-local reads as a single frame, not a list).
    /// </summary>
    private IEnumerable<Source> Sources(uint deviceId)
    {
        var did = deviceId.ToString(CultureInfo.InvariantCulture);
        var candidates = new List<(DateTime Written, Source Source)>();
        foreach (var dir in DirectoriesFor(did))
        {
            foreach (var (name, kind) in new[]
            {
                ("9", SourceKind.MapList),
                ("9.frame", SourceKind.LiveFrame),
                ("0", SourceKind.LiveFrame),
                ("1", SourceKind.LiveFrame),
            })
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path))
                {
                    candidates.Add((File.GetLastWriteTimeUtc(path), new Source(kind, path)));
                }
            }
        }

        return candidates.OrderByDescending(c => c.Written).Select(c => c.Source);
    }

    /// <summary>The live frames for a robot, newest first.</summary>
    private IEnumerable<Source> LiveSources(uint deviceId) =>
        Sources(deviceId).Where(s => s.Kind == SourceKind.LiveFrame);

    private IEnumerable<string> DirectoriesFor(string did)
    {
        var baseDir = Path.Combine(_uploadsRoot, "iot", "tmp", "000000", "ali_dreame");
        if (!Directory.Exists(baseDir))
        {
            return [];
        }

        return Directory.EnumerateDirectories(baseDir, "*", SearchOption.AllDirectories)
            .Where(dir => Path.GetFileName(dir) == did);
    }

    private static DreameMap.Frame? ActiveFrame(string mapListText)
    {
        var maps = DreameMap.MapList(mapListText);
        var active = maps.FirstOrDefault(map => map.Active) ?? (maps.Count > 0 ? maps[0] : null);
        return active is null ? null : DreameMap.Decode(active.Blob);
    }

    private static bool SameRooms(IReadOnlyDictionary<int, string> left, IReadOnlyDictionary<int, string> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var name) && name == pair.Value);
}
