using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Dreame;

namespace Dreame2Mqtt.Hass;

/// <summary>
/// The map as data, for a Home Assistant card that draws it in SVG instead of
/// showing the PNG. Where the PNG is a picture of the current frame, this is
/// a stable frame (the saved map's bounds plus a two-cell margin) with the
/// rooms as simplified shapes, the dock and robot in cell units, and the
/// run's track as an SVG path — so the card never rescales and can tap a
/// room, draw the robot moving, and keep the trail after the run.
///
/// The <c>Map data</c> sensor's state is <c>"&lt;map_id&gt;:&lt;counter&gt;"</c> and its
/// attributes carry the frame (<c>map_id</c>, <c>grid</c>, <c>w</c>, <c>h</c>,
/// <c>origin_mm</c>), the rooms, the dock, the robot, the path and the run.
/// The <c>Last clean</c> sensor is a timestamp of when the last completed
/// run ended, with the same frame and the finished run's path, times and
/// area. All coordinates are in frame cell units, top-down (y grows
/// downward, like the PNG), rounded to 0.1.
/// </summary>
public static class MapData
{
    /// <summary>The largest attributes JSON the card reads, in bytes.</summary>
    public const int MaxBytes = 14 * 1024;

    /// <summary>Douglas–Peucker tolerances tried, finest first, to fit the size cap.</summary>
    private static readonly double[] PathEpsilons = [0.3, 0.5, 0.8, 1.2, 1.8];

    /// <summary>One room for the card: id, name (configured wins), palette colour, area, shape and label point.</summary>
    public sealed record Room(int Id, string Name, (byte R, byte G, byte B) Colour, double AreaM2,
        string D, double Lx, double Ly);

    /// <summary>The state of one run: whether it is active, when it started, and when it ended (null while running).</summary>
    public sealed record Run(bool Active, DateTimeOffset Started, DateTimeOffset? Ended);

    /// <summary>
    /// The current picture as data, ready for the <c>Map data</c> sensor.
    /// <paramref name="Robot"/> is (x, y, angle) in cell units, angle in
    /// degrees, 0 facing +x / right, clockwise positive. <paramref name="Dock"/>
    /// is (x, y) in cell units or null. <paramref name="Path"/> is the raw
    /// cleaned path in millimetres, before fitting.
    /// </summary>
    public sealed record Current(
        int MapId, int Grid, int W, int H, (int X, int Y) OriginMm,
        IReadOnlyList<Room> Rooms, (double X, double Y)? Dock, (double X, double Y, double Angle)? Robot,
        string Path, Run? Run);

    /// <summary>
    /// A finished run for the <c>Last clean</c> sensor. <paramref name="RoomsCleaned"/>
    /// holds the room ids the run covered, if known.
    /// </summary>
    public sealed record LastClean(
        int MapId, int Grid, int W, int H, (int X, int Y) OriginMm, string Path,
        DateTimeOffset Started, DateTimeOffset Ended, int Minutes, double AreaM2,
        IReadOnlyList<int>? RoomsCleaned);

    /// <summary>
    /// Builds the <c>Map data</c> attributes JSON: the frame, the rooms,
    /// dock, robot, path and run. The path is simplified until the whole
    /// attributes — run included — fit under <see cref="MaxBytes"/>.
    /// </summary>
    public static JsonObject BuildCurrent(Current current)
    {
        Action<JsonObject> addRun = json => json["run"] = new JsonObject
        {
            // The run is always present, even before the first run is seen:
            // active false, started and ended null.
            ["active"] = current.Run?.Active ?? false,
            ["started"] = current.Run is { } run ? Iso(run.Started) : null,
            ["ended"] = current.Run?.Ended is { } ended ? Iso(ended) : null,
        };
        return BuildFrame(current.MapId, current.Grid, current.W, current.H, current.OriginMm,
            current.Rooms, current.Dock, current.Robot, current.Path, addRun);
    }

    /// <summary>
    /// Builds the <c>Last clean</c> attributes JSON: the frame, the finished
    /// run's path (fitted to the cap), and the run's times and area. The
    /// finished run's path is the one shown in the popup, so it is kept as
    /// fine as the cap allows.
    /// </summary>
    public static JsonObject BuildLastClean(LastClean clean)
    {
        Action<JsonObject> addTimes = json =>
        {
            json.Remove("rooms");
            json.Remove("dock");
            json.Remove("robot");
            json["started"] = Iso(clean.Started);
            json["ended"] = Iso(clean.Ended);
            json["minutes"] = clean.Minutes;
            json["area_m2"] = clean.AreaM2;
            if (clean.RoomsCleaned is not null)
            {
                json["rooms_cleaned"] = new JsonArray([.. clean.RoomsCleaned.Select(id => JsonValue.Create(id))]);
            }
        };
        return BuildFrame(clean.MapId, clean.Grid, clean.W, clean.H, clean.OriginMm,
            [], null, null, clean.Path, addTimes);
    }

    /// <summary>
    /// The frame, rooms, dock, robot and path, with the path simplified
    /// until the whole attributes fit under <see cref="MaxBytes"/>. The
    /// caller's extra fields are added before measuring, so they count
    /// against the cap too. The tolerance doubles past the last entry
    /// until the payload fits, and the path is dropped if even that is
    /// not enough — the rooms are the stable part, the path the live one.
    /// </summary>
    private static JsonObject BuildFrame(int mapId, int grid, int w, int h, (int X, int Y) originMm,
        IReadOnlyList<Room> rooms, (double X, double Y)? dock, (double X, double Y, double Angle)? robot,
        string path, Action<JsonObject> extra)
    {
        var epsilon = PathEpsilons[0];
        while (true)
        {
            var json = new JsonObject
            {
                ["map_id"] = mapId,
                ["grid"] = grid,
                ["w"] = w,
                ["h"] = h,
                ["origin_mm"] = new JsonArray(originMm.X, originMm.Y),
                ["rooms"] = RoomsJson(rooms),
                ["dock"] = dock is { } at ? new JsonArray(Num(at.X), Num(at.Y)) : null,
                ["robot"] = robot is { } mark ? new JsonArray(Num(mark.X), Num(mark.Y), Num(mark.Angle)) : null,
                ["path"] = DreameMap.PathToSvg(path, originMm.X, originMm.Y, w, h, grid, epsilon),
            };
            extra(json);
            if (Utf8Length(json) <= MaxBytes)
            {
                return json;
            }

            if (epsilon > 100)
            {
                json["path"] = "";
                return json;
            }

            var next = PathEpsilons.FirstOrDefault(e => e > epsilon, epsilon * 2);
            epsilon = next > epsilon ? next : epsilon * 2;
        }
    }

    /// <summary>The rooms as JSON.</summary>
    private static JsonArray RoomsJson(IReadOnlyList<Room> rooms) => new(
        [.. rooms.Select(room => (JsonNode)new JsonObject
        {
            ["id"] = room.Id,
            ["name"] = room.Name,
            ["colour"] = FormattableString.Invariant($"{room.Colour.R},{room.Colour.G},{room.Colour.B}"),
            ["area_m2"] = room.AreaM2,
            ["d"] = room.D,
            ["lx"] = Num(room.Lx),
            ["ly"] = Num(room.Ly),
        })]);

    /// <summary>A coordinate rounded to 0.1, as a JSON number.</summary>
    private static JsonNode Num(double value) => JsonValue.Create(Math.Round(value, 1));

    /// <summary>An instant as an ISO 8601 UTC timestamp.</summary>
    private static string Iso(DateTimeOffset instant) =>
        instant.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>The UTF-8 length of a JSON node's compact serialisation.</summary>
    private static int Utf8Length(JsonNode node) => Encoding.UTF8.GetByteCount(node.ToJsonString());
}
