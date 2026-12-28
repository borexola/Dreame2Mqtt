using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dreame2Mqtt.Dreame;

/// <summary>
/// The map a cloud robot uploads: a base64/zlib frame with a 27-byte header,
/// a pixel grid and a JSON info block. The header carries the map id (0–1),
/// the robot and charger positions (5–16), the grid size (17–18) and the
/// width and height (19–22). The grid starts at byte 27; after the last
/// pixel comes the JSON info, which holds the room names in <c>seg_inf</c>
/// and the path in <c>tr</c>. Inferred from Dreame-local (dwyschka), which
/// renders the same frames for its web page.
/// </summary>
public static class DreameMap
{
    private const int Header = 27;

    /// <summary>The largest width or height a frame may claim, so a corrupt header cannot ask for a huge picture.</summary>
    public const int MaxDimension = 4096;

    /// <summary>A decoded frame: its pixels, its info, and the room names it carries.</summary>
    public sealed record Frame(byte[] Raw, int Width, int Height, JsonObject Info)
    {
        /// <summary>The map id from the header.</summary>
        public int MapId => BinaryPrimitives.ReadUInt16LittleEndian(Raw.AsSpan(0, 2));

        /// <summary>The frame id from the header: each frame follows the last one.</summary>
        public int FrameId => BinaryPrimitives.ReadUInt16LittleEndian(Raw.AsSpan(2, 2));

        /// <summary>The pixel grid, one byte per cell, starting after the header.</summary>
        public ReadOnlySpan<byte> Pixels => Raw.AsSpan(Header, Width * Height);

        /// <summary>The grid size in millimetres (header, default 50).</summary>
        public int GridMm => BinaryPrimitives.ReadUInt16LittleEndian(Raw.AsSpan(17, 2)) is var grid and > 0 ? grid : 50;

        /// <summary>The map origin in millimetres: the bottom-left corner, from the info block or the header.</summary>
        public (int X, int Y) Origin => Info["origin"] is JsonArray origin && origin.Count >= 2
            && origin[0] is JsonValue ox && ox.TryGetValue<int>(out var x)
            && origin[1] is JsonValue oy && oy.TryGetValue<int>(out var y)
            ? (x, y)
            : (BinaryPrimitives.ReadInt16LittleEndian(Raw.AsSpan(23, 2)),
               BinaryPrimitives.ReadInt16LittleEndian(Raw.AsSpan(25, 2)));

        /// <summary>The robot's position and heading in millimetres (header bytes 5–10).</summary>
        public (int X, int Y, int Angle) Robot => (
            BinaryPrimitives.ReadInt16LittleEndian(Raw.AsSpan(5, 2)),
            BinaryPrimitives.ReadInt16LittleEndian(Raw.AsSpan(7, 2)),
            BinaryPrimitives.ReadInt16LittleEndian(Raw.AsSpan(9, 2)));

        /// <summary>The dock's position and heading in millimetres (header bytes 11–16).</summary>
        public (int X, int Y, int Angle) Charger => (
            BinaryPrimitives.ReadInt16LittleEndian(Raw.AsSpan(11, 2)),
            BinaryPrimitives.ReadInt16LittleEndian(Raw.AsSpan(13, 2)),
            BinaryPrimitives.ReadInt16LittleEndian(Raw.AsSpan(15, 2)));

        /// <summary>The cleaned path: a string of <c>M</c>/<c>S</c>/<c>W</c>/<c>L</c> tokens in millimetres.</summary>
        public string? Path => Info["tr"]?.ToString();

        /// <summary>
        /// The frame type: <c>I</c> for a full map, <c>P</c> for a partial
        /// update that only covers what changed. Other values mean unknown.
        /// </summary>
        public char Type => Raw.Length > 4 ? (char)Raw[4] : '?';
    }

    /// <summary>
    /// Lays a partial (P) frame over a full (I) one: the P-frame's pixels
    /// are copied onto the base at the offset its origin gives, and the
    /// robot position and path come from the P-frame. The base keeps its
    /// size, origin and grid. A full frame replaces the base outright.
    /// </summary>
    public static Frame Composite(Frame baseFrame, Frame update, bool overlayPixels = true, string? pathOverride = null,
        Frame? roomLayer = null)
    {
        if (update.Type == 'I' || update.Width == baseFrame.Width && update.Height == baseFrame.Height)
        {
            return update;
        }

        var pixels = baseFrame.Pixels.ToArray();
        if (overlayPixels)
        {
            // The composite keeps the base's info, so its pixels are read
            // in the base's encoding. A P-frame uses the live encoding
            // (fsm == 1); convert its pixels to the saved encoding when
            // the base is a saved map, or rooms get wrong colours.
            var baseLive = baseFrame.Info["fsm"] is JsonValue baseFsm && baseFsm.TryGetValue<int>(out var baseFlag) && baseFlag == 1;
            var updateLive = update.Info["fsm"] is JsonValue updateFsm && updateFsm.TryGetValue<int>(out var updateFlag) && updateFlag == 1;
            // Room colours come only from the saved map (roomLayer), never
            // from composites: once a composite becomes the base, a wrong
            // colour locked in early would be kept from then on. The layer
            // is checked in the saved encoding, at the saved frame's size.
            var layerLive = roomLayer is not null
                && roomLayer.Info["fsm"] is JsonValue layerFsm && layerFsm.TryGetValue<int>(out var layerFlag) && layerFlag == 1;
            byte Convert(byte value, int baseX, int baseY)
            {
                if (baseLive || !updateLive)
                {
                    return value;
                }

                // A live room id takes the saved map's colour for that cell
                // (or plain floor when the saved cell is not a room); wall
                // and floor changes always come from the live frame. The
                // saved map need not be the same size as the base (a new
                // run's I-frame can be 284x129 while the saved map is
                // 285x130), so the cell is scaled into the layer instead
                // of falling back to the base pixel.
                if ((value >> 2) is >= 1 and <= 60)
                {
                    if (roomLayer is not null)
                    {
                        // Aligned by position (origin and grid), not by
                        // stretching the layer to the base's size.
                        var layerX = (int)Math.Floor((baseFrame.Origin.X + baseX * baseFrame.GridMm + baseFrame.GridMm / 2.0
                            - roomLayer.Origin.X) / roomLayer.GridMm);
                        var layerY = (int)Math.Floor((baseFrame.Origin.Y + baseY * baseFrame.GridMm + baseFrame.GridMm / 2.0
                            - roomLayer.Origin.Y) / roomLayer.GridMm);
                        var savedPixel = layerX >= 0 && layerX < roomLayer.Width && layerY >= 0 && layerY < roomLayer.Height
                            ? roomLayer.Pixels[layerY * roomLayer.Width + layerX]
                            : (byte)0;
                        return Classify(savedPixel, layerLive) is { } savedKind
                            && savedKind.StartsWith("room:", StringComparison.Ordinal)
                            ? savedPixel
                            : (byte)249;
                    }

                    return Classify(pixels[baseY * baseFrame.Width + baseX], baseLive) is { } kind
                        && kind.StartsWith("room:", StringComparison.Ordinal)
                        ? pixels[baseY * baseFrame.Width + baseX]
                        : (byte)249;
                }

                return (value >> 2) switch
                {
                    63 => (byte)255, // wall
                    62 => (byte)249, // floor
                    _ => value,
                };
            }

            var (originX, originY) = update.Origin;
            // Pixel rows are stored bottom-up (row 0 at the origin), so the
            // base row is the y distance from the base origin, in grid units.
            for (var y = 0; y < update.Height; y++)
            {
                var baseY = (originY + y * update.GridMm - baseFrame.Origin.Y) / baseFrame.GridMm;
                if (baseY < 0 || baseY >= baseFrame.Height)
                {
                    continue;
                }

                for (var x = 0; x < update.Width; x++)
                {
                    var value = update.Pixels[y * update.Width + x];
                    if (value == 0)
                    {
                        continue; // 0 means "outside": the base already knows better
                    }

                    var baseX = (originX + x * update.GridMm - baseFrame.Origin.X) / baseFrame.GridMm;
                    if (baseX >= 0 && baseX < baseFrame.Width)
                    {
                        pixels[baseY * baseFrame.Width + baseX] = Convert(value, baseX, baseY);
                    }
                }
            }
        }

        var raw = baseFrame.Raw.ToArray();
        pixels.CopyTo(raw.AsSpan(Header));
        update.Raw.AsSpan(5, 12).CopyTo(raw.AsSpan(5)); // robot and dock positions
        // A P-frame may not carry a valid dock position: keep the base's.
        if (update.Charger.X == 0 && update.Charger.Y == 0)
        {
            baseFrame.Raw.AsSpan(11, 6).CopyTo(raw.AsSpan(11));
        }
        // The composite is a P-frame of the update: carry its map id and
        // frame id, or the sequence check compares every later frame
        // against the base's (the saved map may have a different map id).
        update.Raw.AsSpan(0, 4).CopyTo(raw.AsSpan(0));
        raw[4] = (byte)'P';
        var info = (JsonObject)baseFrame.Info.DeepClone();
        if (pathOverride is not null)
        {
            // The publisher accumulates the run's path itself: a P-frame's
            // tr holds only its newest segment, so taking it alone would
            // erase the trail drawn so far.
            if (pathOverride.Length > 0)
            {
                info["tr"] = pathOverride;
            }
        }
        else if (update.Path is { } path && path.Length >= (baseFrame.Path?.Length ?? 0))
        {
            info["tr"] = path;
        }

        return new Frame(raw, baseFrame.Width, baseFrame.Height, info);
    }

    /// <summary>
    /// A millimetre position to a pixel coordinate in the rendered PNG
    /// (top-left origin, y down), or null when it falls outside the map.
    /// </summary>
    public static (int X, int Y)? ToPixel(Frame frame, int xMm, int yMm, int scale)
    {
        var px = (xMm - frame.Origin.X) / frame.GridMm;
        var py = (frame.Origin.Y + frame.Height * frame.GridMm - yMm) / frame.GridMm;
        return px >= 0 && px < frame.Width && py >= 0 && py < frame.Height ? (px * scale, py * scale) : null;
    }

    /// <summary>
    /// A header heading (degrees, counter-clockwise from +x in the robot's
    /// millimetre frame, where +y is up) to the picture convention: 0 facing
    /// +x / right in the picture, clockwise positive, y growing downward.
    /// </summary>
    public static double HeadingToPicture(int angle) =>
        Math.Round((360 - ((angle % 360) + 360) % 360) % 360.0, 1);

    /// <summary>Decodes a frame from its uploaded text, or null when it is not a usable map.</summary>
    public static Frame? Decode(string text) => TryDecode(text, out var frame, out _) ? frame : null;

    /// <summary>
    /// Decodes a frame, reporting why it is not usable when it is not:
    /// not base64/zlib, too short, or a bad width/height.
    /// </summary>
    public static bool TryDecode(string text, out Frame? frame, out string? reason)
    {
        frame = null;
        reason = null;
        byte[] raw;
        try
        {
            var body = text.Trim().Split(',', 2)[0].Replace('_', '/').Replace('-', '+');
            var padding = (4 - body.Length % 4) % 4;
            if (padding > 0)
            {
                body += new string('=', padding);
            }

            using var input = new MemoryStream(Convert.FromBase64String(body));
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            raw = output.ToArray();
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException or ArgumentException)
        {
            reason = ex.Message;
            return false;
        }

        if (raw.Length < Header)
        {
            reason = $"decompressed to {raw.Length} bytes, shorter than the {Header}-byte header";
            return false;
        }

        var width = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(19, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(21, 2));
        // 0x0 is a position-only frame: header and info, no pixel window.
        // The robot sends these while returning and docking.
        if (width > MaxDimension || height > MaxDimension || (width == 0) != (height == 0)
            || raw.Length < Header + width * height)
        {
            reason = $"bad size {width}×{height} in {raw.Length} bytes";
            return false;
        }

        var info = new JsonObject();
        try
        {
            if (JsonNode.Parse(raw.AsSpan(Header + width * height)) is JsonObject parsed)
            {
                info = parsed;
            }
        }
        catch (JsonException)
        {
            // A frame without a readable info block still draws.
        }

        frame = new Frame(raw, width, height, info);
        return true;
    }

    /// <summary>
    /// Renders the frame as a PNG, <paramref name="scale"/> pixels per cell.
    /// The cell grid is upscaled smoothly (a bilinear vote between the four
    /// nearest cells, so borders become anti-aliased diagonals and rounded
    /// corners instead of stairs). Rooms get soft colours for dark
    /// dashboards with a light outline where they meet a wall or the
    /// outside and a faint seam where two rooms meet; walls and obstacles
    /// are a dark slate; the outside is transparent. The path is a light
    /// line with a dark casing (readable on every room colour), the robot
    /// a round marker with a heading notch, the dock a blue disc. Named
    /// rooms get a small label. The picture is cropped to the map's
    /// bounding box with a one-cell margin, and flipped vertically, as the
    /// robot stores the first row at the bottom.
    /// </summary>
    public static byte[] Render(Frame frame, int scale = 4, bool overlays = true, IReadOnlyCollection<int>? knownRooms = null,
        Frame? roomLayer = null, string? pathOverride = null, bool labels = true, (int X, int Y)? chargerOverride = null,
        IReadOnlyDictionary<int, (byte, byte, byte)>? palette = null, IReadOnlyDictionary<int, string>? configuredNames = null)
    {
        scale = Math.Max(1, scale);
        var (width, height) = (frame.Width, frame.Height);
        var pixels = frame.Pixels;
        // Live frames (fsm == 1) and saved maps encode the pixel values
        // differently; see Classify.
        var frameMap = IsLive(frame);
        // Only room ids listed in the saved map's seg_inf get a palette
        // colour; any other id (a live frame's numbering may differ) is
        // plain floor. The caller passes the saved map's ids, so the guard
        // applies even when the base is a live upload with no seg_inf.
        var rooms = knownRooms as HashSet<int>
            ?? (knownRooms is not null ? new HashSet<int>(knownRooms) : null)
            ?? (frame.Info["seg_inf"] is JsonObject segInf
                ? [.. segInf.Select(kv => int.TryParse(kv.Key, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : -1).Where(id => id > 0)]
                : null);
        // The saved room layer, when supplied: every room pixel takes the
        // saved layer's room at that cell, whatever frame it came from. The
        // layer is aligned by position (origin and grid, in millimetres),
        // not stretched to the frame's size: a run's I-frame (284x129) and
        // the saved map (285x130) differ by a cell at one edge, and
        // stretching shifted the rooms against the walls by up to a cell.
        var layerOk = roomLayer is not null;
        var layerLive = roomLayer is not null && IsLive(roomLayer);
        var layerIndex = layerOk ? LayerIndex(frame, roomLayer!) : [];
        byte LayerPixel(int cellX, int cellY) =>
            layerIndex[cellY * width + cellX] is var at and >= 0 ? roomLayer!.Pixels[at] : (byte)0;
        string? LayerKind(int cellX, int cellY) =>
            Classify(LayerPixel(cellX, cellY), layerLive) is { } kind
            && kind.StartsWith("room:", StringComparison.Ordinal) ? kind : null;
        // Unknown cells inside rooms ("black holes" in the saved map):
        // fill them iteratively — a cell takes the first room colour among
        // its 4 neighbours once at least 3 of them are rooms or already
        // filled — so multi-cell holes disappear while the outside of the
        // map stays transparent.
        var filled = new string?[width * height];
        if (layerOk)
        {
            var changed = true;
            while (changed)
            {
                changed = false;
                for (var cy = 0; cy < height; cy++)
                {
                    for (var cx = 0; cx < width; cx++)
                    {
                        var at = cy * width + cx;
                        if (Classify(LayerPixel(cx, cy), layerLive) is not null || filled[at] is not null)
                        {
                            continue;
                        }

                        string? first = null;
                        var roomNeighbours = 0;
                        foreach (var (dx, dy) in Neighbours)
                        {
                            var nx = cx + dx;
                            var ny = cy + dy;
                            if (nx < 0 || nx >= width || ny < 0 || ny >= height)
                            {
                                continue;
                            }

                            var neighbour = filled[ny * width + nx] ?? LayerKind(nx, ny);
                            if (neighbour is not null)
                            {
                                roomNeighbours++;
                                first ??= neighbour;
                            }
                        }

                        if (roomNeighbours >= 3 && first is not null)
                        {
                            filled[at] = first;
                            changed = true;
                        }
                    }
                }
            }
        }

        // The class of every cell, in the frame's own rows (bottom-up): a
        // room number, "wall", "floor", or null (outside / unknown). Room
        // pixels take the saved layer's room; floor cells take a
        // neighbouring room's colour, or plain floor when none.
        string? CellKind(byte value, int cellX, int cellY)
        {
            var kind = Classify(value, frameMap);
            if (kind is { } room && room.StartsWith("room:", StringComparison.Ordinal))
            {
                if (layerOk)
                {
                    return LayerKind(cellX, cellY) ?? "floor";
                }

                return rooms is not null && !rooms.Contains(int.Parse(room.AsSpan(5), System.Globalization.CultureInfo.InvariantCulture))
                    ? "floor" : kind;
            }

            if (kind == "floor" && layerOk)
            {
                foreach (var (dx, dy) in Neighbours)
                {
                    var nx = cellX + dx;
                    var ny = cellY + dy;
                    if (nx >= 0 && nx < width && ny >= 0 && ny < height && LayerKind(nx, ny) is { } neighbour)
                    {
                        return neighbour;
                    }
                }

                return "floor";
            }

            return kind is null && layerOk && filled[cellY * width + cellX] is { } hole ? hole : kind;
        }

        var kinds = new string?[width * height];
        for (var cy = 0; cy < height; cy++)
        {
            for (var cx = 0; cx < width; cx++)
            {
                kinds[cy * width + cx] = CellKind(pixels[cy * width + cx], cx, cy);
            }
        }

        // Drop single-cell wall specks inside rooms: a wall cell with 3+
        // room neighbours is part of a room, not a wall.
        for (var cy = 0; cy < height; cy++)
        {
            for (var cx = 0; cx < width; cx++)
            {
                if (kinds[cy * width + cx] != "wall")
                {
                    continue;
                }

                var roomNeighbours = 0;
                string? first = null;
                foreach (var (dx, dy) in Neighbours)
                {
                    var nx = cx + dx;
                    var ny = cy + dy;
                    if (nx >= 0 && nx < width && ny >= 0 && ny < height
                        && kinds[ny * width + nx] is { } neighbour && neighbour.StartsWith("room:", StringComparison.Ordinal))
                    {
                        roomNeighbours++;
                        first ??= neighbour;
                    }
                }

                if (roomNeighbours >= 3 && first is not null)
                {
                    kinds[cy * width + cx] = first;
                }
            }
        }

        // The final kind of every cell as a small code: 0 outside, -1 wall,
        // -2 floor, N > 0 room N. An unknown live cell over a room in the
        // saved layer is still drawn as that room.
        var codes = new int[width * height];
        for (var cy = 0; cy < height; cy++)
        {
            for (var cx = 0; cx < width; cx++)
            {
                var at = cy * width + cx;
                codes[at] = Code(kinds[at] ?? (layerOk ? LayerKind(cx, cy) ?? filled[at] : null));
            }
        }

        // Crop to the bounding box of the known cells, with a one-cell
        // margin. Rows are bottom-up in the frame and top-down in the PNG:
        // the PNG's top row is cell row maxY, so a cell's PNG row is
        // maxY - cy (the old "height - 1 - cy - minY" was only right when
        // the margins above and below were equal).
        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;
        for (var cy = 0; cy < height; cy++)
        {
            for (var cx = 0; cx < width; cx++)
            {
                if (codes[cy * width + cx] == 0)
                {
                    continue;
                }

                minX = Math.Min(minX, cx);
                minY = Math.Min(minY, cy);
                maxX = Math.Max(maxX, cx);
                maxY = Math.Max(maxY, cy);
            }
        }

        if (maxX < 0)
        {
            minX = 0;
            minY = 0;
            maxX = Math.Max(0, width - 1);
            maxY = Math.Max(0, height - 1);
        }

        minX = Math.Max(0, minX - 1);
        minY = Math.Max(0, minY - 1);
        maxX = Math.Min(Math.Max(0, width - 1), maxX + 1);
        maxY = Math.Min(Math.Max(0, height - 1), maxY + 1);
        var crop = new Crop(minX, maxY, maxX - minX + 1, maxY - minY + 1, height);
        var canvas = new Canvas(crop.Width * scale, crop.Height * scale);
        int CodeAt(int col, int row) =>
            col < 0 || row < 0 || col >= crop.Width || row >= crop.Height || width == 0
                ? 0
                : codes[(crop.MaxY - row) * width + crop.MinX + col];

        // The base: a bilinear vote between the four nearest cell centres.
        // The kind with the most weight wins; the margin to the runner-up
        // is the distance to the border (in cells, times about 2), which
        // gives the anti-aliased edge and the outline. At scale 1 each
        // pixel is a cell centre, so the vote is that cell alone.
        var smooth = scale >= 2;
        // Shapes need something to outline: a map with only walls so far (no
        // room or floor cell) is drawn cell by cell, or it would be blank.
        var shapes = scale >= ShapeScale && codes.Any(code => code > 0 || code == -2);
        var voteCode = new int[4];
        var voteWeight = new double[4];
        var edgeHalf = Math.Max(0.6, scale * 0.22); // outline half-width, px
        var seamHalf = Math.Max(0.35, scale * 0.12);
        for (var oy = 0; !shapes && oy < canvas.Height; oy++)
        {
            var fy = (oy + 0.5) / scale - 0.5;
            var r0 = (int)Math.Floor(fy);
            var ty = fy - r0;
            for (var ox = 0; ox < canvas.Width; ox++)
            {
                var fx = (ox + 0.5) / scale - 0.5;
                var c0 = (int)Math.Floor(fx);
                var tx = fx - c0;
                var n = 0;
                for (var k = 0; k < 4; k++)
                {
                    var dc = k & 1;
                    var dr = k >> 1;
                    var w = (dc == 0 ? 1 - tx : tx) * (dr == 0 ? 1 - ty : ty);
                    if (w <= 0)
                    {
                        continue;
                    }

                    var code = CodeAt(c0 + dc, r0 + dr);
                    var found = false;
                    for (var j = 0; j < n; j++)
                    {
                        if (voteCode[j] == code)
                        {
                            voteWeight[j] += w;
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        voteCode[n] = code;
                        voteWeight[n] = w;
                        n++;
                    }
                }

                var best = 0;
                for (var j = 1; j < n; j++)
                {
                    if (voteWeight[j] > voteWeight[best])
                    {
                        best = j;
                    }
                }

                var colour = ColourOf(voteCode[best], palette);
                if (n > 1 && smooth)
                {
                    var second = best == 0 ? 1 : 0;
                    for (var j = 0; j < n; j++)
                    {
                        if (j != best && voteWeight[j] > voteWeight[second])
                        {
                            second = j;
                        }
                    }

                    var (k1, k2) = (voteCode[best], voteCode[second]);
                    var distance = (voteWeight[best] - voteWeight[second]) * scale / 2.0;
                    colour = Mix(ColourOf(k2, palette), colour, Math.Min(1.0, 0.5 + distance));
                    if (k1 > 0 || k2 > 0)
                    {
                        var roomRoom = k1 > 0 && k2 > 0;
                        var half = roomRoom ? seamHalf : edgeHalf;
                        var cover = Math.Clamp(half + 0.5 - distance, 0.0, 1.0) * (roomRoom ? 0.45 : 0.9);
                        if (cover > 0)
                        {
                            colour = Over(roomRoom ? Seam : Edge, cover, colour);
                        }
                    }
                }

                canvas.Set(ox, oy, colour);
            }
        }

        // From scale 3 up: rooms as simplified shapes with straight walls.
        if (shapes)
        {
            DrawRoomShapes(canvas, codes, width, scale, crop, palette);
        }

        if (overlays)
        {
            DrawPath(canvas, frame, scale, pathOverride, crop);
        }

        if (labels && scale >= 3)
        {
            DrawLabels(canvas, codes, width, scale, crop, roomLayer ?? frame, configuredNames);
        }

        if (overlays)
        {
            DrawMarkers(canvas, frame, scale, crop, chargerOverride);
        }

        return EncodePng(canvas.Rgba, canvas.Width, canvas.Height);
    }

    /// <summary>From this scale up, rooms are drawn as simplified shapes (<see cref="DrawRoomShapes"/>); below it, cell by cell.</summary>
    private const int ShapeScale = 3;

    /// <summary>
    /// Draws the rooms as simplified shapes with straight walls, the way the
    /// Dreame app shows them, instead of cell by cell:
    /// <list type="number">
    /// <item>a 3x3 mode filter (twice) removes specks and thin spurs, keeping square corners;</item>
    /// <item>a closing (grow then shrink by 3 cells, 15 cm) per room fills the bites that
    /// furniture along a wall takes out of the room, taking only cells that are no room;</item>
    /// <item>each room's outline is traced on the cell corners, simplified (Douglas–Peucker,
    /// 1.2 cells) and edges within about 19° of horizontal or vertical are made exact, so
    /// walls are straight and real diagonal walls stay diagonal;</item>
    /// <item>the outer outlines are filled with anti-aliasing (4 sub-rows per pixel, exact
    /// coverage along each row) and stroked with a light line;</item>
    /// <item>holes inside a room that survive the closing (furniture or obstacles wider than
    /// about 30 cm; smaller ones are absorbed) are not cut out: they are drawn as a faint
    /// darker patch of the room's colour.</item>
    /// </list>
    /// Plain floor that belongs to no room is a shape of its own in the floor colour, so a
    /// map with no rooms yet still shows the explored area. Walls are not drawn: the outside
    /// of the rooms stays transparent.
    /// </summary>
    private static void DrawRoomShapes(Canvas canvas, int[] codes, int mapWidth, int scale, Crop crop,
        IReadOnlyDictionary<int, (byte, byte, byte)>? palette = null)
    {
        var (w, h) = (crop.Width, crop.Height);
        // Region per cell, top-down: room id, FloorRegion for plain floor, 0 for
        // walls and the outside.
        var grid = new int[w * h];
        for (var row = 0; row < h; row++)
        {
            for (var col = 0; col < w; col++)
            {
                var code = mapWidth == 0 ? 0 : codes[(crop.MaxY - row) * mapWidth + crop.MinX + col];
                grid[row * w + col] = code > 0 ? code : code == -2 ? FloorRegion : 0;
            }
        }

        grid = ShapeRegions(grid, w, h);

        // 3.–5. Trace, simplify, fill, tint the holes, stroke.
        var outline = new Canvas.Mask(canvas);
        foreach (var (region, (outer, holes)) in TraceRegions(grid, w, h))
        {
            if (outer.Count == 0)
            {
                continue;
            }

            var colour = region == FloorRegion ? FloorFill : RoomFill(region, palette);
            FillPolygons(canvas, outer, scale, (colour.R, colour.G, colour.B), onlyOverPainted: false);
            FillPolygons(canvas, holes, scale, ((byte)(colour.R * 0.78), (byte)(colour.G * 0.78), (byte)(colour.B * 0.78)),
                onlyOverPainted: true);
            var radius = Math.Max(0.6, scale * 0.22);
            foreach (var loop in outer)
            {
                for (var i = 0; i < loop.Count; i++)
                {
                    var (a, b) = (loop[i], loop[(i + 1) % loop.Count]);
                    outline.Capsule(a.X * scale, a.Y * scale, b.X * scale, b.Y * scale, radius);
                }
            }
        }

        outline.Paint(Edge, 0.9);
    }

    /// <summary>Region for plain floor in a shape grid (room ids are positive, walls and outside are 0).</summary>
    private const int FloorRegion = int.MaxValue;

    /// <summary>
    /// Cleans a top-down region grid (room id, <see cref="FloorRegion"/>, or 0) for
    /// shape tracing: a 3x3 mode filter (twice) removes specks and thin spurs,
    /// then a closing (grow then shrink by 3 cells, 15 cm) per room fills the
    /// bites furniture along a wall takes out of it, taking only cells that
    /// are no room. Shared by the PNG shapes and the map-data room shapes.
    /// </summary>
    private static int[] ShapeRegions(int[] grid, int w, int h)
    {
        // 1. Mode filter: a cell takes the most common region of its 3x3
        // neighbourhood when that region clearly dominates it.
        var counts = new Dictionary<int, int>();
        for (var pass = 0; pass < 2; pass++)
        {
            var next = (int[])grid.Clone();
            for (var row = 0; row < h; row++)
            {
                for (var col = 0; col < w; col++)
                {
                    counts.Clear();
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            var (x, y) = (col + dx, row + dy);
                            if (x >= 0 && x < w && y >= 0 && y < h)
                            {
                                var region = grid[y * w + x];
                                counts[region] = counts.GetValueOrDefault(region) + 1;
                            }
                        }
                    }

                    var (bestRegion, bestCount) = (grid[row * w + col], 0);
                    foreach (var (region, count) in counts)
                    {
                        if (count > bestCount)
                        {
                            (bestRegion, bestCount) = (region, count);
                        }
                    }

                    // Square corners keep 4 of 9 and must stay; a speck or a
                    // thin spur (2 or fewer of its own) goes. One-cell bumps
                    // and notches on a straight wall are left to the
                    // simplification below.
                    var own = counts[grid[row * w + col]];
                    if (bestRegion != grid[row * w + col] && (bestCount >= 6 || own <= 2 && bestCount >= 5))
                    {
                        next[row * w + col] = bestRegion;
                    }
                }
            }

            grid = next;
        }

        var regions = grid.Where(region => region != 0).Distinct().OrderBy(region => region).ToArray();

        // 2. Closing per room: grow then shrink its mask by Close cells
        // (square), and give the cells the closing adds to the room when they
        // are no room (walls, furniture, outside between two parts of it).
        const int Close = 3;
        foreach (var region in regions)
        {
            if (region == FloorRegion)
            {
                continue;
            }

            var mask = new bool[w * h];
            for (var i = 0; i < mask.Length; i++)
            {
                mask[i] = grid[i] == region;
            }

            var closed = Erode(Dilate(mask, w, h, Close), w, h, Close);
            for (var i = 0; i < mask.Length; i++)
            {
                if (closed[i] && (grid[i] == 0 || grid[i] == FloorRegion))
                {
                    grid[i] = region;
                }
            }
        }

        return grid;
    }

    /// <summary>
    /// Traces and simplifies every region's outlines on the cell corners
    /// (top-down, like the grid), in region-id order: the outer outlines and
    /// the holes, Douglas–Peucker 1.2 / 0.8 cells with axis snapping.
    /// </summary>
    private static SortedDictionary<int, (List<List<(double X, double Y)>> Outer, List<List<(double X, double Y)>> Holes)>
        TraceRegions(int[] grid, int w, int h)
    {
        var traced = new SortedDictionary<int, (List<List<(double X, double Y)>>, List<List<(double X, double Y)>> )>();
        foreach (var region in grid.Where(region => region != 0).Distinct().OrderBy(region => region))
        {
            var loops = TraceLoops(grid, w, h, region);
            if (loops.Count == 0)
            {
                continue;
            }

            var outerSign = Math.Sign(SignedArea(loops.MaxBy(loop => Math.Abs(SignedArea(loop)))!));
            var outer = new List<List<(double X, double Y)>>();
            var holes = new List<List<(double X, double Y)>>();
            foreach (var loop in loops)
            {
                if (Math.Sign(SignedArea(loop)) == outerSign)
                {
                    outer.Add(Simplify(loop, 1.2, 0.35));
                }
                else
                {
                    holes.Add(Simplify(loop, 0.8, 0.35));
                }
            }

            traced[region] = (outer, holes);
        }

        return traced;
    }

    /// <summary>A square dilation of a mask by <paramref name="r"/> cells (separable: rows, then columns).</summary>
    private static bool[] Dilate(bool[] mask, int w, int h, int r)
    {
        var rows = new bool[mask.Length];
        for (var y = 0; y < h; y++)
        {
            var count = 0;
            for (var x = -r; x < w + r; x++)
            {
                if (x + r < w && x + r >= 0 && mask[y * w + x + r])
                {
                    count++;
                }

                if (x - r - 1 >= 0 && x - r - 1 < w && mask[y * w + x - r - 1])
                {
                    count--;
                }

                if (x >= 0 && x < w)
                {
                    rows[y * w + x] = count > 0;
                }
            }
        }

        var result = new bool[mask.Length];
        for (var x = 0; x < w; x++)
        {
            var count = 0;
            for (var y = -r; y < h + r; y++)
            {
                if (y + r < h && y + r >= 0 && rows[(y + r) * w + x])
                {
                    count++;
                }

                if (y - r - 1 >= 0 && y - r - 1 < h && rows[(y - r - 1) * w + x])
                {
                    count--;
                }

                if (y >= 0 && y < h)
                {
                    result[y * w + x] = count > 0;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// A square erosion by <paramref name="r"/> cells: the dilation of the
    /// complement, complemented. Everything beyond the grid counts as empty,
    /// so a region at the grid's edge shrinks there too (without the padding
    /// the closing would let rooms creep up to r cells along the map's edge).
    /// </summary>
    private static bool[] Erode(bool[] mask, int w, int h, int r)
    {
        var (pw, ph) = (w + 2 * r, h + 2 * r);
        var inverse = new bool[pw * ph];
        for (var y = 0; y < ph; y++)
        {
            for (var x = 0; x < pw; x++)
            {
                var (gx, gy) = (x - r, y - r);
                inverse[y * pw + x] = gx < 0 || gy < 0 || gx >= w || gy >= h || !mask[gy * w + gx];
            }
        }

        var grown = Dilate(inverse, pw, ph, r);
        var result = new bool[mask.Length];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                result[y * w + x] = !grown[(y + r) * pw + x + r];
            }
        }

        return result;
    }

    /// <summary>
    /// The outlines of a region on the cell corners: directed edges with the
    /// region on their left, shared edges cancelled, chained into closed
    /// loops (outer outlines and holes run in opposite directions).
    /// </summary>
    private static List<List<(int X, int Y)>> TraceLoops(int[] grid, int w, int h, int region)
    {
        var edges = new Dictionary<(int X, int Y), List<(int X, int Y)>>();
        bool Inside(int x, int y) => x >= 0 && x < w && y >= 0 && y < h && grid[y * w + x] == region;
        void Add((int X, int Y) from, (int X, int Y) to)
        {
            if (!edges.TryGetValue(from, out var list))
            {
                edges[from] = list = [];
            }

            list.Add(to);
        }

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (!Inside(x, y))
                {
                    continue;
                }

                if (!Inside(x, y - 1))
                {
                    Add((x, y), (x + 1, y));
                }

                if (!Inside(x + 1, y))
                {
                    Add((x + 1, y), (x + 1, y + 1));
                }

                if (!Inside(x, y + 1))
                {
                    Add((x + 1, y + 1), (x, y + 1));
                }

                if (!Inside(x - 1, y))
                {
                    Add((x, y + 1), (x, y));
                }
            }
        }

        var loops = new List<List<(int X, int Y)>>();
        while (edges.Count > 0)
        {
            var start = edges.Keys.First();
            var loop = new List<(int X, int Y)> { start };
            var current = start;
            while (edges.TryGetValue(current, out var outgoing))
            {
                var next = outgoing[^1];
                outgoing.RemoveAt(outgoing.Count - 1);
                if (outgoing.Count == 0)
                {
                    edges.Remove(current);
                }

                if (next == start)
                {
                    break;
                }

                loop.Add(next);
                current = next;
            }

            if (loop.Count >= 4)
            {
                loops.Add(loop);
            }
        }

        return loops;
    }

    private static double SignedArea(List<(int X, int Y)> loop)
    {
        double sum = 0;
        for (var i = 0; i < loop.Count; i++)
        {
            var (a, b) = (loop[i], loop[(i + 1) % loop.Count]);
            sum += (double)a.X * b.Y - (double)b.X * a.Y;
        }

        return sum / 2;
    }

    /// <summary>
    /// Simplifies a closed outline: Douglas–Peucker with tolerance
    /// <paramref name="epsilon"/> cells (split at the point farthest from the
    /// start), then every edge whose slope is within <paramref name="snap"/>
    /// of horizontal or vertical is made exact (twice round, which keeps the
    /// outline closed).
    /// </summary>
    private static List<(double X, double Y)> Simplify(List<(int X, int Y)> loop, double epsilon, double snap)
    {
        var points = loop.Select(p => ((double)p.X, (double)p.Y)).ToList();
        var far = 0;
        for (var i = 1; i < points.Count; i++)
        {
            if (Distance2(points[i], points[0]) > Distance2(points[far], points[0]))
            {
                far = i;
            }
        }

        var first = DouglasPeucker(points.GetRange(0, far + 1), epsilon);
        var second = DouglasPeucker([.. points.GetRange(far, points.Count - far), points[0]], epsilon);
        var simplified = first.Take(first.Count - 1).Concat(second.Take(second.Count - 1)).ToList();
        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < simplified.Count; i++)
            {
                var j = (i + 1) % simplified.Count;
                var (a, b) = (simplified[i], simplified[j]);
                var (dx, dy) = (b.X - a.X, b.Y - a.Y);
                if (dx != 0 && Math.Abs(dy) <= Math.Abs(dx) * snap)
                {
                    var middle = (a.Y + b.Y) / 2;
                    simplified[i] = (a.X, middle);
                    simplified[j] = (b.X, middle);
                }
                else if (dy != 0 && Math.Abs(dx) <= Math.Abs(dy) * snap)
                {
                    var middle = (a.X + b.X) / 2;
                    simplified[i] = (middle, a.Y);
                    simplified[j] = (middle, b.Y);
                }
            }
        }

        return simplified;

        static double Distance2((double X, double Y) a, (double X, double Y) b) =>
            (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);
    }

    private static List<(double X, double Y)> DouglasPeucker(List<(double X, double Y)> points, double epsilon)
    {
        if (points.Count < 3)
        {
            return points;
        }

        var (a, b) = (points[0], points[^1]);
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        var length = Math.Sqrt(dx * dx + dy * dy);
        var (farthest, index) = (-1.0, 0);
        for (var i = 1; i < points.Count - 1; i++)
        {
            var p = points[i];
            var distance = length > 0
                ? Math.Abs(dy * (p.X - a.X) - dx * (p.Y - a.Y)) / length
                : Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
            if (distance > farthest)
            {
                (farthest, index) = (distance, i);
            }
        }

        if (farthest <= epsilon)
        {
            return [a, b];
        }

        var left = DouglasPeucker(points.GetRange(0, index + 1), epsilon);
        var right = DouglasPeucker(points.GetRange(index, points.Count - index), epsilon);
        return [.. left.Take(left.Count - 1), .. right];
    }

    /// <summary>
    /// Fills closed outlines (cell-corner coordinates) with anti-aliasing:
    /// 4 sub-rows per pixel row, even-odd spans, exact coverage along each
    /// row. With <paramref name="onlyOverPainted"/>, only pixels already
    /// drawn are tinted (furniture patches stay inside their room).
    /// </summary>
    private static void FillPolygons(Canvas canvas, List<List<(double X, double Y)>> loops, int scale,
        (byte R, byte G, byte B) colour, bool onlyOverPainted)
    {
        const int Sub = 4;
        var edges = new List<(double X0, double Y0, double X1, double Y1)>();
        var (top, bottom) = (double.MaxValue, double.MinValue);
        foreach (var loop in loops)
        {
            for (var i = 0; i < loop.Count; i++)
            {
                var (a, b) = (loop[i], loop[(i + 1) % loop.Count]);
                if (a.Y != b.Y)
                {
                    edges.Add((a.X * scale, a.Y * scale, b.X * scale, b.Y * scale));
                }

                top = Math.Min(top, a.Y * scale);
                bottom = Math.Max(bottom, a.Y * scale);
            }
        }

        if (edges.Count == 0)
        {
            return;
        }

        var cover = new float[canvas.Width];
        var crossings = new List<double>();
        for (var py = Math.Max(0, (int)Math.Floor(top)); py <= Math.Min(canvas.Height - 1, (int)Math.Ceiling(bottom)); py++)
        {
            Array.Clear(cover);
            var (left, right) = (canvas.Width, -1);
            for (var s = 0; s < Sub; s++)
            {
                var y = py + (s + 0.5) / Sub;
                crossings.Clear();
                foreach (var (x0, y0, x1, y1) in edges)
                {
                    if (y0 <= y && y < y1 || y1 <= y && y < y0)
                    {
                        crossings.Add(x0 + (y - y0) * (x1 - x0) / (y1 - y0));
                    }
                }

                crossings.Sort();
                for (var k = 0; k + 1 < crossings.Count; k += 2)
                {
                    var (a, b) = (Math.Max(0, crossings[k]), Math.Min(canvas.Width, crossings[k + 1]));
                    for (var px = (int)a; px < Math.Min(canvas.Width, (int)Math.Ceiling(b)); px++)
                    {
                        var overlap = Math.Min(b, px + 1) - Math.Max(a, px);
                        if (overlap > 0)
                        {
                            cover[px] += (float)(overlap / Sub);
                            left = Math.Min(left, px);
                            right = Math.Max(right, px);
                        }
                    }
                }
            }

            for (var px = left; px <= right; px++)
            {
                if (cover[px] <= 0 || onlyOverPainted && canvas.Get(px, py).A == 0)
                {
                    continue;
                }

                canvas.Set(px, py, Over(colour, Math.Min(1.0, cover[px]), canvas.Get(px, py)));
            }
        }
    }

    private static readonly (int Dx, int Dy)[] Neighbours = [(-1, 0), (1, 0), (0, -1), (0, 1)];

    private static bool IsLive(Frame frame) =>
        frame.Info["fsm"] is JsonValue fsm && fsm.TryGetValue<int>(out var flag) && flag == 1;

    /// <summary>
    /// For every cell of <paramref name="frame"/>, the index of the cell of
    /// <paramref name="layer"/> at the same position (by origin and grid, in
    /// millimetres), or -1 when the layer does not cover it.
    /// </summary>
    private static int[] LayerIndex(Frame frame, Frame layer)
    {
        var index = new int[frame.Width * frame.Height];
        var (originX, originY) = frame.Origin;
        var (layerX0, layerY0) = layer.Origin;
        var grid = frame.GridMm;
        var layerGrid = layer.GridMm;
        for (var cy = 0; cy < frame.Height; cy++)
        {
            var ly = (int)Math.Floor((originY + cy * grid + grid / 2.0 - layerY0) / layerGrid);
            for (var cx = 0; cx < frame.Width; cx++)
            {
                var lx = (int)Math.Floor((originX + cx * grid + grid / 2.0 - layerX0) / layerGrid);
                index[cy * frame.Width + cx] = lx >= 0 && lx < layer.Width && ly >= 0 && ly < layer.Height
                    ? ly * layer.Width + lx
                    : -1;
            }
        }

        return index;
    }

    private static int Code(string? kind) => kind switch
    {
        null => 0,
        "wall" => -1,
        "floor" => -2,
        _ when kind.StartsWith("room:", StringComparison.Ordinal)
            && int.TryParse(kind.AsSpan(5), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0 => id,
        _ => -2,
    };

    // Colours, straight (not premultiplied) RGBA.
    private static readonly (byte R, byte G, byte B, byte A) Transparent = (0, 0, 0, 0);
    private static readonly (byte R, byte G, byte B, byte A) WallFill = (62, 68, 80, 255);
    private static readonly (byte R, byte G, byte B, byte A) FloorFill = (78, 84, 96, 255);
    private static readonly (byte R, byte G, byte B) Edge = (226, 232, 240);
    private static readonly (byte R, byte G, byte B) Seam = (24, 26, 32);

    private static (byte R, byte G, byte B, byte A) ColourOf(int code, IReadOnlyDictionary<int, (byte, byte, byte)>? palette) => code switch
    {
        0 => Transparent,
        -1 => WallFill,
        -2 => FloorFill,
        _ => RoomFill(code, palette),
    };

    /// <summary>
    /// The room fill colour: the palette's colour for the room when one is
    /// supplied (greedy colouring, so touching rooms never share), else
    /// the fixed palette by id.
    /// </summary>
    private static (byte R, byte G, byte B, byte A) RoomFill(int id, IReadOnlyDictionary<int, (byte, byte, byte)>? palette = null)
    {
        var (r, g, b) = RoomColour(id, palette);
        return (r, g, b, 255);
    }

    /// <summary>
    /// The room's colour as RGB: the palette's colour when one is supplied
    /// and lists the room, else the fixed palette by id. A room that
    /// touches no other room gets no palette entry, so it falls back to
    /// the fixed palette — the same colour the picture draws.
    /// </summary>
    public static (byte R, byte G, byte B) RoomColour(int id, IReadOnlyDictionary<int, (byte, byte, byte)>? palette = null) =>
        palette is not null && palette.TryGetValue(id, out var colour)
            ? colour
            : RoomColours[(id - 1) % RoomColours.Length];

    /// <summary>
    /// A room-id → colour palette for a saved map, by greedy colouring
    /// over the room adjacency: rooms are taken in id order and each gets
    /// the colour not used by any touching room that has been used least
    /// so far (ties: palette order), so all eight colours spread out.
    /// Stable for the map, so the same rooms keep the same colours on
    /// every frame. With 9 rooms, id 9 no longer repeats id 1's blue.
    /// </summary>
    public static IReadOnlyDictionary<int, (byte, byte, byte)> RoomPalette(Frame savedMap)
    {
        var neighbours = new Dictionary<int, HashSet<int>>();
        var pixels = savedMap.Pixels.ToArray();
        var live = savedMap.Info["fsm"] is JsonValue fsm && fsm.TryGetValue<int>(out var flag) && flag == 1;
        int? RoomAt(int x, int y)
        {
            if (x < 0 || x >= savedMap.Width || y < 0 || y >= savedMap.Height)
            {
                return null;
            }

            return Classify(pixels[y * savedMap.Width + x], live) is { } kind && kind.StartsWith("room:", StringComparison.Ordinal)
                ? int.Parse(kind.AsSpan(5), System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }

        for (var y = 0; y < savedMap.Height; y++)
        {
            for (var x = 0; x < savedMap.Width; x++)
            {
                var id = RoomAt(x, y);
                if (id is null)
                {
                    continue;
                }

                foreach (var (dx, dy) in Neighbours)
                {
                    if (RoomAt(x + dx, y + dy) is { } other && other != id)
                    {
                        (neighbours.TryGetValue(id.Value, out var set) ? set : neighbours[id.Value] = []).Add(other);
                    }
                }
            }
        }

        var palette = new SortedDictionary<int, (byte, byte, byte)>();
        var usedCount = new Dictionary<(byte, byte, byte), int>();
        foreach (var id in neighbours.Keys.OrderBy(id => id))
        {
            var touching = new HashSet<(byte, byte, byte)>();
            foreach (var other in neighbours[id])
            {
                if (palette.TryGetValue(other, out var colour))
                {
                    touching.Add(colour);
                }
            }

            // Least-used colour not used by a touching room; palette order
            // breaks ties. With only 8 colours and 9 rooms, some room must
            // repeat a colour — just not one of its neighbours'.
            var picked = RoomColours
                .OrderBy(c => usedCount.TryGetValue(c, out var n) ? n : 0)
                .First(c => !touching.Contains(c));
            palette[id] = picked;
            usedCount[picked] = usedCount.TryGetValue(picked, out var count) ? count + 1 : 1;
        }

        return palette;
    }

    /// <summary>
    /// The stable frame for the map-data sensors: the saved map's bounds
    /// grown by <paramref name="margin"/> cells on every side, in the saved
    /// map's own origin and grid. Live frames come and go; this frame does
    /// not move, so a card drawn from it never rescales.
    /// </summary>
    public static (int OriginX, int OriginY, int W, int H) DataFrame(Frame savedMap, int margin = 2) =>
        (savedMap.Origin.X - margin * savedMap.GridMm, savedMap.Origin.Y - margin * savedMap.GridMm,
            savedMap.Width + 2 * margin, savedMap.Height + 2 * margin);

    /// <summary>
    /// A millimetre position to a cell of the stable frame (top-down: row 0
    /// at the frame's top edge, which is the saved map's top row plus the
    /// margin). The frame's top edge sits at origin.Y + H * grid in
    /// millimetres, so a cell is the fractional position from that edge,
    /// rounded to 0.1. A point outside the frame still maps; callers decide
    /// whether it belongs.
    /// </summary>
    public static (double X, double Y) MmToCell(double xMm, double yMm, int originX, int originY, int w, int h, int gridMm)
    {
        var topMm = originY + h * gridMm;
        return (Math.Round((xMm - originX) / (double)gridMm, 1),
            Math.Round((topMm - yMm) / (double)gridMm, 1));
    }

    /// <summary>
    /// A stable-frame cell to millimetres: the cell's centre. The inverse of
    /// <see cref="MmToCell"/> for whole cells, up to the 0.1 rounding.
    /// </summary>
    public static (double X, double Y) CellToMm(double xCell, double yCell, int originX, int originY, int w, int h, int gridMm)
    {
        var topMm = originY + h * gridMm;
        return (originX + (xCell + 0.5) * gridMm, topMm - (yCell + 0.5) * gridMm);
    }

    /// <summary>
    /// The rooms of a saved map as SVG paths in stable-frame cell units,
    /// top-down (y grows downward, like the PNG): the simplified shape
    /// outlines from <see cref="TraceRegions"/>, outer outlines and furniture
    /// holes, so a card fills them with <c>fill-rule="evenodd"</c> and gets
    /// the darker furniture patches from the holes. Each entry carries the
    /// room's cell count, its area, and a label point: the cell farthest from
    /// the room's border (the deepest cell, so an L-shaped room's label sits
    /// inside it). Coordinates are rounded to 0.1.
    /// </summary>
    public static IReadOnlyList<RoomShape> RoomShapes(Frame savedMap)
    {
        var (originX, originY, w, h) = DataFrame(savedMap);
        var gridMm = savedMap.GridMm;
        var live = IsLive(savedMap);
        var counts = new Dictionary<int, int>();
        var grid = new int[w * h];
        for (var row = 0; row < h; row++)
        {
            // Top-down row: the saved map's row from the top is the frame row
            // minus the margin; rows outside the saved map stay 0.
            var mapRow = savedMap.Height - 1 - (row - 2);
            for (var col = 0; col < w; col++)
            {
                var mapCol = col - 2;
                if (mapRow < 0 || mapRow >= savedMap.Height || mapCol < 0 || mapCol >= savedMap.Width)
                {
                    continue;
                }

                if (Classify(savedMap.Pixels[mapRow * savedMap.Width + mapCol], live) is { } kind
                    && kind.StartsWith("room:", StringComparison.Ordinal)
                    && int.TryParse(kind.AsSpan(5), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var id))
                {
                    grid[row * w + col] = id;
                    counts[id] = counts.GetValueOrDefault(id) + 1;
                }
            }
        }

        var cleaned = ShapeRegions(grid, w, h);
        var shapes = new List<RoomShape>();
        foreach (var (region, (outer, holes)) in TraceRegions(cleaned, w, h))
        {
            if (region == FloorRegion || outer.Count == 0)
            {
                continue;
            }

            var path = new StringBuilder();
            foreach (var loop in outer.Concat(holes))
            {
                path.Append("M");
                foreach (var (x, y) in loop)
                {
                    path.Append(' ')
                        .Append(Math.Round(x, 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
                        .Append(' ')
                        .Append(Math.Round(y, 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                path.Append("Z");
            }

            var (lx, ly) = DeepestCell(cleaned, w, h, region);
            shapes.Add(new RoomShape(region, counts.GetValueOrDefault(region), lx, ly, path.ToString()));
        }

        return shapes.OrderBy(shape => shape.Id).ToList();
    }

    /// <summary>
    /// The cell of a region farthest from its border (chamfer distance, the
    /// same measure the PNG labels use), as a cell-unit point in the grid's
    /// own top-down coordinates.
    /// </summary>
    private static (double X, double Y) DeepestCell(int[] grid, int w, int h, int region)
    {
        var distance = new int[w * h];
        for (var row = 0; row < h; row++)
        {
            for (var col = 0; col < w; col++)
            {
                if (grid[row * w + col] != region)
                {
                    continue;
                }

                var d = int.MaxValue / 2;
                d = Math.Min(d, col == 0 || grid[row * w + col - 1] != region ? 1 : distance[row * w + col - 1] + 1);
                d = Math.Min(d, row == 0 || grid[(row - 1) * w + col] != region ? 1 : distance[(row - 1) * w + col] + 1);
                distance[row * w + col] = d;
            }
        }

        for (var row = h - 1; row >= 0; row--)
        {
            for (var col = w - 1; col >= 0; col--)
            {
                if (grid[row * w + col] != region)
                {
                    continue;
                }

                var d = distance[row * w + col];
                d = Math.Min(d, col == w - 1 || grid[row * w + col + 1] != region ? 1 : distance[row * w + col + 1] + 1);
                d = Math.Min(d, row == h - 1 || grid[(row + 1) * w + col] != region ? 1 : distance[(row + 1) * w + col] + 1);
                distance[row * w + col] = d;
            }
        }

        var best = (0, 0, -1);
        for (var row = 0; row < h; row++)
        {
            for (var col = 0; col < w; col++)
            {
                if (grid[row * w + col] == region && distance[row * w + col] > best.Item3)
                {
                    best = (col, row, distance[row * w + col]);
                }
            }
        }

        return (best.Item1 + 0.5, best.Item2 + 0.5);
    }

    /// <summary>
    /// A cleaned path as an SVG path in stable-frame cell units: one segment
    /// per pen-up start, <c>M</c> to the first point then <c>L</c> to each
    /// next, simplified with Douglas–Peucker at <paramref name="epsilon"/>
    /// cells. A segment is a new <c>M</c> where the robot jumped or the
    /// track was a mop-wash trip (a pen-up token), and where a point falls
    /// outside the frame. The cleaned path's tokens are <c>M</c>/<c>S</c>/
    /// <c>W</c> (absolute, pen up), <c>L</c> (relative) and <c>l</c>
    /// (absolute, pen down), in millimetres.
    /// </summary>
    public static string PathToSvg(string? path, int originX, int originY, int w, int h, int gridMm, double epsilon = 0.3)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }

        var segments = new List<List<(double X, double Y)>>();
        var current = new List<(double X, double Y)>();
        var (px, py) = (0, 0);
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
            path, @"([MWSLl])(-?\d+),(-?\d+)"))
        {
            var op = match.Groups[1].Value;
            var a = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            var b = int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            (px, py) = op == "L" ? (px + a, py + b) : (a, b);
            if (op is "M" or "S" or "W")
            {
                if (current.Count > 0)
                {
                    segments.Add(current);
                }

                current = [];
            }

            var (cx, cy) = MmToCell(px, py, originX, originY, w, h, gridMm);
            if (cx < 0 || cx > w || cy < 0 || cy > h)
            {
                if (current.Count > 0)
                {
                    segments.Add(current);
                    current = [];
                }

                continue;
            }

            current.Add((cx, cy));
        }

        if (current.Count > 0)
        {
            segments.Add(current);
        }

        var builder = new StringBuilder();
        foreach (var segment in segments)
        {
            var points = segment.Count > 2 ? DouglasPeucker(segment, epsilon) : segment;
            if (points.Count == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append('M');
            foreach (var (x, y) in points)
            {
                builder.Append(' ')
                    .Append(x.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(' ')
                    .Append(y.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The area a cleaned path covers and the rooms it passes through, in
    /// the saved map's own cells: the distinct cells the path visits, their
    /// area, and the room ids among them. Cells outside the saved map count
    /// toward the area but belong to no room.
    /// </summary>
    public static (double AreaM2, IReadOnlyList<int> Rooms) PathCoverage(string? path, Frame savedMap)
    {
        if (string.IsNullOrEmpty(path))
        {
            return (0, []);
        }

        var cells = new HashSet<(int X, int Y)>();
        var (px, py) = (0, 0);
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
            path, @"([MWSLl])(-?\d+),(-?\d+)"))
        {
            var op = match.Groups[1].Value;
            var a = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            var b = int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            (px, py) = op == "L" ? (px + a, py + b) : (a, b);
            var col = (px - savedMap.Origin.X) / savedMap.GridMm;
            var row = (py - savedMap.Origin.Y) / savedMap.GridMm;
            if (col >= 0 && col < savedMap.Width && row >= 0 && row < savedMap.Height)
            {
                cells.Add((col, row));
            }
        }

        var live = IsLive(savedMap);
        var rooms = new SortedSet<int>();
        foreach (var (col, row) in cells)
        {
            if (Classify(savedMap.Pixels[row * savedMap.Width + col], live) is { } kind
                && kind.StartsWith("room:", StringComparison.Ordinal)
                && int.TryParse(kind.AsSpan(5), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var id))
            {
                rooms.Add(id);
            }
        }

        var area = Math.Round(cells.Count * (savedMap.GridMm / 1000.0) * (savedMap.GridMm / 1000.0), 2);
        return (area, [.. rooms]);
    }

    /// <summary>
    /// One room's shape in the stable frame: its id, cell count, label point
    /// (deepest cell), and SVG path of the simplified outline plus holes.
    /// </summary>
    public sealed record RoomShape(int Id, int Cells, double Lx, double Ly, string Path)
    {
        /// <summary>The room's area in square metres, at <paramref name="gridMm"/> per cell.</summary>
        public double AreaM2(int gridMm) => Math.Round(Cells * (gridMm / 1000.0) * (gridMm / 1000.0), 2);
    }

    /// <summary><paramref name="high"/> weighted <paramref name="t"/> against <paramref name="low"/>, alpha-correct.</summary>
    private static (byte R, byte G, byte B, byte A) Mix((byte R, byte G, byte B, byte A) low,
        (byte R, byte G, byte B, byte A) high, double t)
    {
        if (t >= 1.0)
        {
            return high;
        }

        var ah = high.A / 255.0 * t;
        var al = low.A / 255.0 * (1 - t);
        var a = ah + al;
        if (a <= 0)
        {
            return Transparent;
        }

        return ((byte)Math.Round((high.R * ah + low.R * al) / a), (byte)Math.Round((high.G * ah + low.G * al) / a),
            (byte)Math.Round((high.B * ah + low.B * al) / a), (byte)Math.Round(a * 255));
    }

    /// <summary>A colour at coverage <paramref name="cover"/> (0–1) over <paramref name="under"/> (the "over" operator).</summary>
    private static (byte R, byte G, byte B, byte A) Over((byte R, byte G, byte B) colour, double cover,
        (byte R, byte G, byte B, byte A) under)
    {
        if (cover <= 0)
        {
            return under;
        }

        var au = under.A / 255.0 * (1 - cover);
        var a = cover + au;
        return ((byte)Math.Round((colour.R * cover + under.R * au) / a), (byte)Math.Round((colour.G * cover + under.G * au) / a),
            (byte)Math.Round((colour.B * cover + under.B * au) / a), (byte)Math.Round(a * 255));
    }

    /// <summary>The crop: first column, top row (as a bottom-up cell row), size, and the frame's height.</summary>
    private readonly record struct Crop(int MinX, int MaxY, int Width, int Height, int FrameHeight)
    {
        /// <summary>
        /// A millimetre position to canvas pixels (floating point, top-left
        /// origin): the centre of the cell whose bottom-left corner is at or
        /// below the position, moving smoothly in between. Null when the
        /// position is outside the crop.
        /// </summary>
        public (double X, double Y)? ToCanvas(Frame frame, int xMm, int yMm, int scale)
        {
            var col = (xMm - frame.Origin.X) / (double)frame.GridMm - MinX;
            // Top-down row, the same convention as before: (origin.y +
            // height * grid - y) / grid, then moved to the crop's top row.
            var row = (frame.Origin.Y + frame.Height * frame.GridMm - yMm) / (double)frame.GridMm - (FrameHeight - 1 - MaxY);
            return col >= 0 && col < Width && row >= 0 && row < Height
                ? ((col + 0.5) * scale, (row + 0.5) * scale)
                : null;
        }
    }

    /// <summary>An RGBA canvas (straight alpha, top-down rows) with coverage masks for anti-aliased shapes.</summary>
    private sealed class Canvas(int width, int height)
    {
        public int Width { get; } = width;

        public int Height { get; } = height;

        public byte[] Rgba { get; } = new byte[width * height * 4];

        public (byte R, byte G, byte B, byte A) Get(int x, int y)
        {
            var at = (y * Width + x) * 4;
            return (Rgba[at], Rgba[at + 1], Rgba[at + 2], Rgba[at + 3]);
        }

        public void Set(int x, int y, (byte R, byte G, byte B, byte A) colour)
        {
            var at = (y * Width + x) * 4;
            Rgba[at] = colour.R;
            Rgba[at + 1] = colour.G;
            Rgba[at + 2] = colour.B;
            Rgba[at + 3] = colour.A;
        }

        /// <summary>A coverage mask: the highest coverage per pixel, never added up, so overlapping shapes keep an even opacity.</summary>
        public sealed class Mask(Canvas canvas)
        {
            private readonly float[] _cover = new float[canvas.Width * canvas.Height];
            private int _minX = int.MaxValue;
            private int _minY = int.MaxValue;
            private int _maxX = -1;
            private int _maxY = -1;

            /// <summary>A capsule (a line with round ends) of radius <paramref name="radius"/> pixels.</summary>
            public void Capsule(double x0, double y0, double x1, double y1, double radius)
            {
                var left = Math.Max(0, (int)Math.Floor(Math.Min(x0, x1) - radius - 1));
                var right = Math.Min(canvas.Width - 1, (int)Math.Ceiling(Math.Max(x0, x1) + radius + 1));
                var top = Math.Max(0, (int)Math.Floor(Math.Min(y0, y1) - radius - 1));
                var bottom = Math.Min(canvas.Height - 1, (int)Math.Ceiling(Math.Max(y0, y1) + radius + 1));
                var (dx, dy) = (x1 - x0, y1 - y0);
                var lengthSquared = dx * dx + dy * dy;
                for (var y = top; y <= bottom; y++)
                {
                    for (var x = left; x <= right; x++)
                    {
                        var (px, py) = (x + 0.5 - x0, y + 0.5 - y0);
                        var t = lengthSquared > 0 ? Math.Clamp((px * dx + py * dy) / lengthSquared, 0.0, 1.0) : 0.0;
                        var (ex, ey) = (px - t * dx, py - t * dy);
                        var cover = (float)Math.Clamp(radius - Math.Sqrt(ex * ex + ey * ey) + 0.5, 0.0, 1.0);
                        if (cover <= 0)
                        {
                            continue;
                        }

                        var at = y * canvas.Width + x;
                        if (cover > _cover[at])
                        {
                            _cover[at] = cover;
                            _minX = Math.Min(_minX, x);
                            _minY = Math.Min(_minY, y);
                            _maxX = Math.Max(_maxX, x);
                            _maxY = Math.Max(_maxY, y);
                        }
                    }
                }
            }

            /// <summary>A filled disc.</summary>
            public void Disc(double x, double y, double radius) => Capsule(x, y, x, y, radius);

            /// <summary>A rounded rectangle.</summary>
            public void RoundedRect(double left, double top, double right, double bottom, double radius)
            {
                var (innerL, innerT, innerR, innerB) = (left + radius, top + radius, right - radius, bottom - radius);
                for (var y = Math.Max(0, (int)Math.Floor(top)); y <= Math.Min(canvas.Height - 1, (int)Math.Ceiling(bottom)); y++)
                {
                    for (var x = Math.Max(0, (int)Math.Floor(left)); x <= Math.Min(canvas.Width - 1, (int)Math.Ceiling(right)); x++)
                    {
                        var ex = Math.Max(0, Math.Max(innerL - (x + 0.5), x + 0.5 - innerR));
                        var ey = Math.Max(0, Math.Max(innerT - (y + 0.5), y + 0.5 - innerB));
                        var cover = (float)Math.Clamp(radius - Math.Sqrt(ex * ex + ey * ey) + 0.5, 0.0, 1.0);
                        var at = y * canvas.Width + x;
                        if (cover > _cover[at])
                        {
                            _cover[at] = cover;
                            _minX = Math.Min(_minX, x);
                            _minY = Math.Min(_minY, y);
                            _maxX = Math.Max(_maxX, x);
                            _maxY = Math.Max(_maxY, y);
                        }
                    }
                }
            }

            /// <summary>A single pixel at full coverage (bitmap text).</summary>
            public void Pixel(int x, int y)
            {
                if (x < 0 || y < 0 || x >= canvas.Width || y >= canvas.Height)
                {
                    return;
                }

                _cover[y * canvas.Width + x] = 1f;
                _minX = Math.Min(_minX, x);
                _minY = Math.Min(_minY, y);
                _maxX = Math.Max(_maxX, x);
                _maxY = Math.Max(_maxY, y);
            }

            /// <summary>Paints the mask onto the canvas in one colour at <paramref name="opacity"/>.</summary>
            public void Paint((byte R, byte G, byte B) colour, double opacity)
            {
                for (var y = _minY; y <= _maxY; y++)
                {
                    for (var x = _minX; x <= _maxX; x++)
                    {
                        var cover = _cover[y * canvas.Width + x];
                        if (cover > 0)
                        {
                            canvas.Set(x, y, Over(colour, cover * opacity, canvas.Get(x, y)));
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Draws the cleaned path: a light line with a dark casing, so it reads
    /// on every room colour. The path is a string of <c>M</c>/<c>S</c>/
    /// <c>W</c> (absolute, pen up), <c>L</c> (relative) and <c>l</c>
    /// (absolute, pen down) tokens in millimetres; positions outside the
    /// crop lift the pen.
    /// </summary>
    private static void DrawPath(Canvas canvas, Frame frame, int scale, string? pathOverride, Crop crop)
    {
        var core = new Canvas.Mask(canvas);
        var casing = new Canvas.Mask(canvas);
        var coreRadius = Math.Max(0.6, scale * 0.3);
        var casingRadius = scale >= 2 ? coreRadius + Math.Max(0.6, scale * 0.25) : 0;
        (double X, double Y)? previous = null;
        var (px, py) = (0, 0);
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
            pathOverride ?? frame.Path ?? "", @"([MWSLl])(-?\d+),(-?\d+)"))
        {
            var op = match.Groups[1].Value;
            var a = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            var b = int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            (px, py) = op == "L" ? (px + a, py + b) : (a, b);
            var point = crop.ToCanvas(frame, px, py, scale);
            if (op is "L" or "l" && point is { } here && previous is { } from)
            {
                core.Capsule(from.X, from.Y, here.X, here.Y, coreRadius);
                if (casingRadius > 0)
                {
                    casing.Capsule(from.X, from.Y, here.X, here.Y, casingRadius);
                }
            }

            previous = point;
        }

        if (casingRadius > 0)
        {
            casing.Paint((16, 18, 22), 0.45);
        }

        core.Paint((246, 248, 252), 0.92);
    }

    /// <summary>
    /// Draws the dock (a blue disc with a light ring and a bar) and the
    /// robot (a red disc with a light ring, a soft shadow and a heading
    /// notch). When the robot sits on the dock, its ring turns blue, so the
    /// dock still shows.
    /// </summary>
    /// <summary>
    /// Whether a charger position is a real one. The robot reports
    /// "unknown" as (0, 0) or the int16 sentinels 32767 / -32768 in
    /// either coordinate.
    /// </summary>
    public static bool KnownCharger(int x, int y) =>
        (x, y) != (0, 0) && x is not (32767 or -32768) && y is not (32767 or -32768);

    private static void DrawMarkers(Canvas canvas, Frame frame, int scale, Crop crop, (int X, int Y)? chargerOverride = null)
    {
        var robotRadius = Math.Max(3.0, scale * 2.0);
        var dockRadius = Math.Max(2.5, scale * 1.4);
        var ring = Math.Max(1.0, scale * 0.3);
        // A frame with an unknown charger falls back to the last valid
        // dock position remembered for this map, if any.
        var charger = KnownCharger(frame.Charger.X, frame.Charger.Y)
            ? (frame.Charger.X, frame.Charger.Y)
            : chargerOverride ?? (0, 0);
        (double X, double Y)? dock = KnownCharger(charger.X, charger.Y) ? crop.ToCanvas(frame, charger.X, charger.Y, scale) : null;
        var robot = crop.ToCanvas(frame, frame.Robot.X, frame.Robot.Y, scale);
        var docked = dock is { } at && robot is { } near
            && Math.Sqrt((at.X - near.X) * (at.X - near.X) + (at.Y - near.Y) * (at.Y - near.Y)) < robotRadius;
        if (dock is { } d && docked)
        {
            // On the dock: the robot's blue ring marks it, so the dock disc
            // underneath is not drawn separately.
            Shape(m => m.Disc(d.X, d.Y, dockRadius + ring), (250, 251, 253), 1.0);
            Shape(m => m.Disc(d.X, d.Y, dockRadius), (56, 140, 232), 1.0);
        }

        if (robot is { } r)
        {
            Shape(m => m.Disc(r.X, r.Y + ring * 0.6, robotRadius + ring * 2), (10, 12, 16), 0.3); // shadow
            Shape(m => m.Disc(r.X, r.Y, robotRadius + ring), docked ? ((byte)56, (byte)140, (byte)232) : ((byte)250, (byte)251, (byte)253), 1.0);
            Shape(m => m.Disc(r.X, r.Y, robotRadius), (236, 84, 72), 1.0);
            var radians = frame.Robot.Angle * Math.PI / 180.0;
            Shape(m => m.Disc(r.X + Math.Cos(radians) * robotRadius * 0.55, r.Y - Math.Sin(radians) * robotRadius * 0.55,
                Math.Max(1.0, robotRadius * 0.28)), (250, 251, 253), 0.95);
        }

        if (dock is { } nearDock && !docked)
        {
            // Near but not on it: draw the dock as a ring on top of the
            // robot, so both stay visible instead of the robot disc
            // swallowing the dock disc.
            Shape(m => m.Disc(nearDock.X, nearDock.Y, dockRadius + ring), (250, 251, 253), 1.0);
            Shape(m => m.Disc(nearDock.X, nearDock.Y, dockRadius), (56, 140, 232), 1.0);
            Shape(m => m.Capsule(nearDock.X - dockRadius * 0.45, nearDock.Y, nearDock.X + dockRadius * 0.45, nearDock.Y,
                Math.Max(0.6, scale * 0.25)), (250, 251, 253), 1.0);
        }

        void Shape(Action<Canvas.Mask> draw, (byte R, byte G, byte B) colour, double opacity)
        {
            var mask = new Canvas.Mask(canvas);
            draw(mask);
            mask.Paint(colour, opacity);
        }
    }

    /// <summary>
    /// Draws the name of every named room (not the "Room N" fallback) on a
    /// dark rounded label, at the room cell farthest from its border (so an
    /// L-shaped room's label sits inside it, unlike its centroid). Text is a
    /// 5x7 pixel font at 2 pixels per dot from scale 3 (3 from scale 6).
    /// </summary>
    private static void DrawLabels(Canvas canvas, int[] codes, int mapWidth, int scale, Crop crop, Frame namesSource,
        IReadOnlyDictionary<int, string>? configuredNames = null)
    {
        var names = new SortedDictionary<int, string>();
        foreach (var (id, name) in LabelNames(namesSource))
        {
            names[id] = name;
        }
        // The owner's configured names are labelled too, even when the
        // map itself only has the "Room N" fallback.
        if (configuredNames is not null)
        {
            foreach (var (id, name) in configuredNames)
            {
                names[id] = name;
            }
        }
        if (names.Count == 0 || mapWidth == 0)
        {
            return;
        }

        // Chamfer distance (in cells) from every room cell to the nearest
        // cell of another kind, inside the crop.
        var (w, h) = (crop.Width, crop.Height);
        var distance = new int[w * h];
        int CodeAt(int col, int row) => codes[(crop.MaxY - row) * mapWidth + crop.MinX + col];
        for (var row = 0; row < h; row++)
        {
            for (var col = 0; col < w; col++)
            {
                var code = CodeAt(col, row);
                var d = code <= 0 ? 0 : int.MaxValue / 2;
                if (code > 0)
                {
                    d = Math.Min(d, col == 0 || CodeAt(col - 1, row) != code ? 1 : distance[row * w + col - 1] + 1);
                    d = Math.Min(d, row == 0 || CodeAt(col, row - 1) != code ? 1 : distance[(row - 1) * w + col] + 1);
                }

                distance[row * w + col] = d;
            }
        }

        for (var row = h - 1; row >= 0; row--)
        {
            for (var col = w - 1; col >= 0; col--)
            {
                var code = CodeAt(col, row);
                if (code <= 0)
                {
                    continue;
                }

                var d = distance[row * w + col];
                d = Math.Min(d, col == w - 1 || CodeAt(col + 1, row) != code ? 1 : distance[row * w + col + 1] + 1);
                d = Math.Min(d, row == h - 1 || CodeAt(col, row + 1) != code ? 1 : distance[(row + 1) * w + col] + 1);
                distance[row * w + col] = d;
            }
        }

        // Plates already placed, as (left, top, right, bottom) of the plate
        // including padding, so later labels can avoid earlier ones.
        var placed = new List<(int Left, int Top, int Right, int Bottom)>();
        foreach (var (id, name) in names.OrderBy(pair => pair.Key))
        {
            // The room's cells, innermost first: the label tries them in
            // order until one fits without overlapping a placed plate.
            var spots = new List<(int Col, int Row, int Distance)>();
            for (var row = 0; row < h; row++)
            {
                for (var col = 0; col < w; col++)
                {
                    if (CodeAt(col, row) == id)
                    {
                        spots.Add((col, row, distance[row * w + col]));
                    }
                }
            }

            spots.Sort((a, b) => b.Distance.CompareTo(a.Distance));
            if (spots.Count == 0 || spots[0].Distance < 2)
            {
                continue; // too small a room for a label
            }

            // Try one line, then two lines split at the space nearest the
            // middle, then a smaller dot: the plate must stay inside the
            // canvas and clear of plates already placed.
            var text = name.ToUpperInvariant();
            var layouts = new List<(string[] Lines, int Dot)>
            {
                ([text], scale >= 6 ? 3 : 2),
            };
            var mid = text.Length / 2;
            var splitAt = -1;
            var splitCost = int.MaxValue;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == ' ' && Math.Abs(i - mid) < splitCost)
                {
                    splitAt = i;
                    splitCost = Math.Abs(i - mid);
                }
            }

            if (splitAt > 0)
            {
                layouts.Add(([text[..splitAt], text[(splitAt + 1)..]], scale >= 6 ? 3 : 2));
            }

            if (scale >= 6)
            {
                layouts.Add((splitAt > 0 ? [text[..splitAt], text[(splitAt + 1)..]] : [text], 2));
            }
            else
            {
                layouts.Add((splitAt > 0 ? [text[..splitAt], text[(splitAt + 1)..]] : [text], 1));
            }

            var drawn = false;
            foreach (var (lines, dot) in layouts)
            {
                if (drawn)
                {
                    break;
                }

                var textW = lines.Max(line => line.Length) * 6 * dot - dot;
                var textH = lines.Length * 7 * dot + (lines.Length - 1) * dot;
                var pad = dot * 2;
                foreach (var (col, row, _) in spots.Take(12))
                {
                    var left = (int)Math.Round((col + 0.5) * scale - textW / 2.0);
                    var top = (int)Math.Round((row + 0.5) * scale - textH / 2.0);
                    // Keep the whole plate inside the canvas.
                    left = Math.Clamp(left, pad, Math.Max(pad, canvas.Width - textW - pad));
                    top = Math.Clamp(top, pad, Math.Max(pad, canvas.Height - textH - pad));
                    var rect = (left - pad, top - pad, left + textW + pad, top + textH + pad);
                    if (placed.Any(p => rect.Item1 < p.Right && rect.Item3 > p.Left && rect.Item2 < p.Bottom && rect.Item4 > p.Top))
                    {
                        continue;
                    }

                    placed.Add(rect);
                    var plate = new Canvas.Mask(canvas);
                    plate.RoundedRect(rect.Item1, rect.Item2, rect.Item3, rect.Item4, pad + dot);
                    plate.Paint((14, 16, 20), 0.55);
                    var ink = new Canvas.Mask(canvas);
                    for (var li = 0; li < lines.Length; li++)
                    {
                        var line = lines[li];
                        for (var i = 0; i < line.Length; i++)
                        {
                            if (!Glyph(line[i], out var bits))
                            {
                                continue;
                            }

                            for (var gy = 0; gy < 7; gy++)
                            {
                                for (var gx = 0; gx < 5; gx++)
                                {
                                    if ((bits[gy] & (1 << (4 - gx))) == 0)
                                    {
                                        continue;
                                    }

                                    for (var sy = 0; sy < dot; sy++)
                                    {
                                        for (var sx = 0; sx < dot; sx++)
                                        {
                                            ink.Pixel(left + i * 6 * dot + gx * dot + sx,
                                                top + li * (7 * dot + dot) + gy * dot + sy);
                                        }
                                    }
                                }
                            }
                        }
                    }

                    ink.Paint((246, 248, 252), 1.0);
                    drawn = true;
                    break;
                }
            }
        }
    }

    /// <summary>The names worth a label: rooms named in the app or with a known type, not the "Room N" fallback.</summary>
    private static IReadOnlyDictionary<int, string> LabelNames(Frame frame)
    {
        var names = RoomNames(frame);
        if (frame.Info["seg_inf"] is not JsonObject segments)
        {
            return names;
        }

        return names
            .Where(pair => segments[pair.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)] is JsonObject meta
                && (DecodeName(meta["name"]?.ToString()) is not null
                    || meta["type"] is JsonValue type && type.TryGetValue<int>(out var kind) && TypeName(kind) is not null))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>A 5x7 pixel glyph for A–Z, 0–9 and a little punctuation, as seven 5-bit rows.</summary>
    private static bool Glyph(char ch, out int[] bits)
    {
        bits = ch switch
        {
            'A' => [0b01110, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
            'B' => [0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110],
            'C' => [0b01110, 0b10001, 0b10000, 0b10000, 0b10000, 0b10001, 0b01110],
            'D' => [0b11100, 0b10010, 0b10001, 0b10001, 0b10001, 0b10010, 0b11100],
            'E' => [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111],
            'F' => [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b10000],
            'G' => [0b01110, 0b10001, 0b10000, 0b10111, 0b10001, 0b10001, 0b01111],
            'H' => [0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
            'I' => [0b01110, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
            'J' => [0b00111, 0b00010, 0b00010, 0b00010, 0b00010, 0b10010, 0b01100],
            'K' => [0b10001, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010, 0b10001],
            'L' => [0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b11111],
            'M' => [0b10001, 0b11011, 0b10101, 0b10101, 0b10001, 0b10001, 0b10001],
            'N' => [0b10001, 0b10001, 0b11001, 0b10101, 0b10011, 0b10001, 0b10001],
            'O' => [0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
            'P' => [0b11110, 0b10001, 0b10001, 0b11110, 0b10000, 0b10000, 0b10000],
            'Q' => [0b01110, 0b10001, 0b10001, 0b10001, 0b10101, 0b10010, 0b01101],
            'R' => [0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001],
            'S' => [0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110],
            'T' => [0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100],
            'U' => [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
            'V' => [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01010, 0b00100],
            'W' => [0b10001, 0b10001, 0b10001, 0b10101, 0b10101, 0b10101, 0b01010],
            'X' => [0b10001, 0b10001, 0b01010, 0b00100, 0b01010, 0b10001, 0b10001],
            'Y' => [0b10001, 0b10001, 0b10001, 0b01010, 0b00100, 0b00100, 0b00100],
            'Z' => [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b10000, 0b11111],
            '0' => [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110],
            '1' => [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
            '2' => [0b01110, 0b10001, 0b00001, 0b00010, 0b00100, 0b01000, 0b11111],
            '3' => [0b11111, 0b00010, 0b00100, 0b00010, 0b00001, 0b10001, 0b01110],
            '4' => [0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010],
            '5' => [0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110],
            '6' => [0b00110, 0b01000, 0b10000, 0b11110, 0b10001, 0b10001, 0b01110],
            '7' => [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000],
            '8' => [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110],
            '9' => [0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b01100],
            '-' => [0, 0, 0, 0b11111, 0, 0, 0],
            '\'' => [0b01100, 0b00100, 0b01000, 0, 0, 0, 0],
            '&' => [0b01100, 0b10010, 0b10100, 0b01000, 0b10101, 0b10010, 0b01101],
            '/' => [0b00001, 0b00010, 0b00010, 0b00100, 0b01000, 0b01000, 0b10000],
            '.' => [0, 0, 0, 0, 0, 0b01100, 0b01100],
            _ => [0, 0, 0, 0, 0, 0, 0],
        };
        return bits.Any(b => b != 0);
    }

    /// <summary>
    /// Encodes an RGBA canvas (straight alpha, top-down) as a PNG: a palette
    /// PNG when it has at most 256 colours (PLTE allows no more), else a
    /// truecolour-with-alpha PNG with per-row adaptive filtering. Fully
    /// transparent pixels are stored as (0,0,0,0) so they share one entry.
    /// </summary>
    private static byte[] EncodePng(byte[] rgba, int width, int height)
    {
        for (var at = 0; at < rgba.Length; at += 4)
        {
            if (rgba[at + 3] == 0)
            {
                rgba[at] = rgba[at + 1] = rgba[at + 2] = 0;
            }
        }

        var palette = new List<uint>();
        var indexOf = new Dictionary<uint, byte>();
        var fits = true;
        for (var at = 0; at < rgba.Length && fits; at += 4)
        {
            var colour = BinaryPrimitives.ReadUInt32BigEndian(rgba.AsSpan(at, 4));
            if (!indexOf.ContainsKey(colour))
            {
                if (palette.Count == 256)
                {
                    fits = false;
                    break;
                }

                indexOf[colour] = (byte)palette.Count;
                palette.Add(colour);
            }
        }

        using var output = new MemoryStream();
        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), height);
        header[8] = 8; // bit depth
        if (fits)
        {
            header[9] = 3; // indexed colour
            WriteChunk(output, "IHDR", header);
            var plte = new byte[palette.Count * 3];
            var trns = new byte[palette.Count];
            for (var i = 0; i < palette.Count; i++)
            {
                plte[i * 3] = (byte)(palette[i] >> 24);
                plte[i * 3 + 1] = (byte)(palette[i] >> 16);
                plte[i * 3 + 2] = (byte)(palette[i] >> 8);
                trns[i] = (byte)palette[i];
            }

            var rows = new byte[height * (width + 1)];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    rows[y * (width + 1) + 1 + x] = indexOf[BinaryPrimitives.ReadUInt32BigEndian(rgba.AsSpan((y * width + x) * 4, 4))];
                }
            }

            WriteChunk(output, "PLTE", plte);
            WriteChunk(output, "tRNS", trns);
            WriteChunk(output, "IDAT", Compress(rows));
        }
        else
        {
            header[9] = 6; // truecolour with alpha
            WriteChunk(output, "IHDR", header);
            WriteChunk(output, "IDAT", Compress(FilterRows(rgba, width, height)));
        }

        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    /// <summary>
    /// PNG rows for an RGBA image, each with the filter (None, Sub, Up,
    /// Average, Paeth) that gives the smallest sum of absolute values: the
    /// usual heuristic, which shrinks flat map areas a lot.
    /// </summary>
    private static byte[] FilterRows(byte[] rgba, int width, int height)
    {
        const int Bpp = 4;
        var stride = width * Bpp;
        var rows = new byte[height * (stride + 1)];
        var candidate = new byte[5][];
        for (var f = 0; f < 5; f++)
        {
            candidate[f] = new byte[stride];
        }

        for (var y = 0; y < height; y++)
        {
            var row = rgba.AsSpan(y * stride, stride);
            var above = y > 0 ? rgba.AsSpan((y - 1) * stride, stride) : new byte[stride];
            var bestFilter = 0;
            var bestSum = long.MaxValue;
            for (var f = 0; f < 5; f++)
            {
                long sum = 0;
                for (var i = 0; i < stride; i++)
                {
                    var a = i >= Bpp ? row[i - Bpp] : 0;
                    var b = above[i];
                    var c = i >= Bpp ? above[i - Bpp] : 0;
                    var predictor = f switch
                    {
                        0 => 0,
                        1 => a,
                        2 => b,
                        3 => (a + b) / 2,
                        _ => Paeth(a, b, c),
                    };
                    var value = (byte)(row[i] - predictor);
                    candidate[f][i] = value;
                    sum += Math.Abs((int)(sbyte)value); // int: |-128| fits
                }

                if (sum < bestSum)
                {
                    bestSum = sum;
                    bestFilter = f;
                }
            }

            rows[y * (stride + 1)] = (byte)bestFilter;
            candidate[bestFilter].CopyTo(rows, y * (stride + 1) + 1);
        }

        return rows;

        static int Paeth(int a, int b, int c)
        {
            var p = a + b - c;
            var (pa, pb, pc) = (Math.Abs(p - a), Math.Abs(p - b), Math.Abs(p - c));
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }
    }

    /// <summary>
    /// The room names a frame carries: the saved map's <c>seg_inf</c>. A
    /// name is either a plain string or base64; a missing name falls back
    /// to the standard type names Dreame uses.
    /// </summary>
    public static IReadOnlyDictionary<int, string> RoomNames(Frame frame)
    {
        var names = new Dictionary<int, string>();
        if (frame.Info["seg_inf"] is not JsonObject segments)
        {
            return names;
        }

        foreach (var (key, value) in segments)
        {
            if (!int.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
                || value is not JsonObject meta)
            {
                continue;
            }

            var name = DecodeName(meta["name"]?.ToString());
            if (name is null && meta["type"] is JsonValue type && type.TryGetValue<int>(out var kind))
            {
                name = TypeName(kind);
                if (name is not null && meta["index"] is JsonValue index && index.TryGetValue<int>(out var number) && number > 0)
                {
                    name += " " + number;
                }
            }

            // Every segment in seg_inf is a room the robot can clean, even
            // when the owner never named it in the app: fall back to
            // "Room N" so the ids are always published.
            names[id] = name ?? "Room " + id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return names;
    }

    /// <summary>One map of a saved-map list (upload file 9).</summary>
    public sealed record SavedMap(int MapId, string Name, string Blob, bool Active);

    /// <summary>Parses a saved-map list (upload file 9): its maps, and which one is active.</summary>
    public static IReadOnlyList<SavedMap> MapList(string text)
    {
        JsonObject? data;
        try
        {
            data = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return [];
        }

        if (data?["mapstr"] is not JsonArray entries)
        {
            return [];
        }

        var maps = new List<SavedMap>();
        foreach (var entry in entries.OfType<JsonObject>())
        {
            if (entry["map"]?.ToString() is not { } blob || Decode(blob) is not { } frame)
            {
                continue;
            }

            maps.Add(new SavedMap(frame.MapId, entry["name"]?.ToString()?.Trim() ?? "", blob, false));
        }

        var current = data["curr_id"]?.ToString();
        var active = maps.FindIndex(map => map.MapId.ToString(System.Globalization.CultureInfo.InvariantCulture) == current);
        if (active < 0 && maps.Count > 0)
        {
            active = 0;
        }

        if (active >= 0)
        {
            maps[active] = maps[active] with { Active = true };
        }

        return maps;
    }

    private static string? DecodeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        if (text.Length % 4 == 0)
        {
            try
            {
                // Strict: a plain name like "Room" is also valid base64, but
                // decodes to bytes that are not UTF-8, and must stay "Room".
                var decoded = new UTF8Encoding(false, throwOnInvalidBytes: true)
                    .GetString(Convert.FromBase64String(text)).Trim();
                if (decoded.Length > 0 && decoded.All(ch => !char.IsControl(ch)))
                {
                    return decoded;
                }
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
            {
            }
        }

        return text.All(ch => !char.IsControl(ch)) ? text : null;
    }

    private static string? TypeName(int kind) => kind switch
    {
        1 => "Living Room",
        2 => "Bedroom",
        3 => "Study",
        4 => "Kitchen",
        5 => "Dining Hall",
        6 => "Bathroom",
        7 => "Balcony",
        8 => "Corridor",
        9 => "Utility Room",
        10 => "Closet",
        11 => "Meeting Room",
        12 => "Office",
        13 => "Fitness Area",
        14 => "Recreation Area",
        15 => "Secondary Bedroom",
        _ => null,
    };

    // Muted room colours of similar lightness that read well on dark
    // dashboards (Ember theme), used as they are.
    private static readonly (byte R, byte G, byte B)[] RoomColours =
    [
        (91, 133, 181), (204, 146, 84), (102, 158, 112), (170, 122, 170),
        (96, 166, 164), (196, 112, 112), (160, 128, 108), (150, 146, 160),
    ];

    /// <summary>
    /// A pixel value to what it means: a room number, <c>"wall"</c>,
    /// <c>"floor"</c>, or null (outside / unknown). Ported from
    /// Dreame-local's <c>_classify_pixel</c>: live frames (<c>fsm == 1</c>)
    /// keep the room in the top six bits and walls and floors at 248–255;
    /// saved maps keep the room in the low six bits (bit 6 marks carpet)
    /// and walls in 101–199, 128, 251 and 255.
    /// </summary>
    public static string? Classify(byte value, bool frameMap)
    {
        if (value == 0)
        {
            return null;
        }

        if (frameMap)
        {
            return (value >> 2) switch
            {
                >= 1 and <= 60 => "room:" + (value >> 2),
                61 => null,
                62 => "floor",
                63 => "wall",
                _ => null,
            };
        }

        if (value < 0x80)
        {
            var segment = value & 0x3F;
            return segment switch
            {
                >= 1 and <= 60 => "room:" + segment,
                >= 61 => "wall",
                _ => null,
            };
        }

        return value is > 100 and < 200 or 128 or 251 or 255 ? "wall"
            : value is 249 or 250 or 253 or 254 ? "floor"
            : null;
    }

    private static byte[] Compress(byte[] rows)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(rows);
        }

        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        output.Write(length);
        output.Write(Encoding.ASCII.GetBytes(type));
        output.Write(data);
        var crcInput = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type).CopyTo(crcInput);
        data.CopyTo(crcInput, 4);
        var crc = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(crc, unchecked((int)Crc32(crcInput)));
        output.Write(crc);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
