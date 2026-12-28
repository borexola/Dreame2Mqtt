using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Hass;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dreame2Mqtt.Tests;

/// <summary>
/// The map frame format, as Dreame-local reads it: a base64/zlib blob with
/// a 27-byte header, a pixel grid and a JSON info block.
/// </summary>
public class MapTests
{
    /// <summary>
    /// Decodes a palette PNG into RGBA rows, top-down, so tests can read
    /// pixels without knowing the palette layout.
    /// </summary>
    private static (int Width, int Height, byte[] Rgba) DecodePng(byte[] png)
    {
        var pos = 8;
        var palette = new List<(byte R, byte G, byte B)>();
        var alpha = new List<byte>();
        byte[]? idat = null;
        var width = 0;
        var height = 0;
        var colourType = 3;
        while (pos + 8 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            var type = Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, length).ToArray();
            switch (type)
            {
                case "IHDR":
                    width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(0, 4));
                    height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4, 4));
                    colourType = data[9];
                    break;
                case "PLTE":
                    for (var i = 0; i + 2 < data.Length; i += 3)
                    {
                        palette.Add((data[i], data[i + 1], data[i + 2]));
                    }

                    break;
                case "tRNS":
                    alpha = [.. data];
                    break;
                case "IDAT":
                    idat = data;
                    break;
            }

            pos += 12 + length;
        }

        using var input = new MemoryStream(idat!);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        zlib.CopyTo(decoded);
        var rows = decoded.ToArray();
        var rgba = new byte[height * width * 4];
        if (colourType == 6)
        {
            var stride = width * 4;
            for (var y = 0; y < height; y++)
            {
                var filter = rows[y * (stride + 1)];
                for (var i = 0; i < stride; i++)
                {
                    var a = i >= 4 ? rgba[y * stride + i - 4] : 0;
                    var b = y > 0 ? rgba[(y - 1) * stride + i] : 0;
                    var c = i >= 4 && y > 0 ? rgba[(y - 1) * stride + i - 4] : 0;
                    var p = a + b - c;
                    var paeth = Math.Abs(p - a) <= Math.Abs(p - b) && Math.Abs(p - a) <= Math.Abs(p - c) ? a
                        : Math.Abs(p - b) <= Math.Abs(p - c) ? b : c;
                    var predictor = filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => paeth };
                    rgba[y * stride + i] = (byte)(rows[y * (stride + 1) + 1 + i] + predictor);
                }
            }

            return (width, height, rgba);
        }

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var index = rows[y * (width + 1) + 1 + x];
                var at = (y * width + x) * 4;
                rgba[at] = palette[index].R;
                rgba[at + 1] = palette[index].G;
                rgba[at + 2] = palette[index].B;
                rgba[at + 3] = index < alpha.Count ? alpha[index] : (byte)255;
            }
        }

        return (width, height, rgba);
    }

    /// <summary>Builds a frame: a header, a pixel grid, and an info block.</summary>
    private static string Blob(int mapId, int width, int height, byte[] pixels, JsonObject? info = null,
        char type = 'I', int originX = 0, int originY = 0, int robotX = 0, int robotY = 0, int frameId = 0,
        int chargerX = 0, int chargerY = 0)
    {
        var raw = new byte[27 + pixels.Length + (info is null ? 0 : 0)];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(0, 2), (ushort)mapId);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(2, 2), (ushort)frameId);
        raw[4] = (byte)type;
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(5, 2), (short)robotX);
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(7, 2), (short)robotY);
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(11, 2), (short)chargerX);
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(13, 2), (short)chargerY);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(17, 2), 50); // grid, mm
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(19, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(21, 2), (ushort)height);
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(23, 2), (short)originX);
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(25, 2), (short)originY);
        pixels.CopyTo(raw, 27);
        var infoBytes = info is null ? [] : Encoding.UTF8.GetBytes(info.ToJsonString());
        var whole = new byte[raw.Length + infoBytes.Length];
        raw.CopyTo(whole, 0);
        infoBytes.CopyTo(whole, raw.Length);
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(whole);
        }

        return Convert.ToBase64String(output.ToArray());
    }

    [Fact]
    public void Decode_reads_the_header_and_pixels()
    {
        var frame = DreameMap.Decode(Blob(5, 2, 2, [0, 255, 1, 252], new JsonObject { ["fsm"] = 1 }));

        Assert.NotNull(frame);
        Assert.Equal(5, frame!.MapId);
        Assert.Equal(2, frame.Width);
        Assert.Equal(2, frame.Height);
        Assert.Equal(new byte[] { 0, 255, 1, 252 }, frame.Pixels.ToArray());
        Assert.Equal(1, frame.Info["fsm"]!.GetValue<int>());
    }

    [Fact]
    public void Decode_rejects_garbage_and_truncated_frames()
    {
        Assert.Null(DreameMap.Decode("not base64!"));
        Assert.Null(DreameMap.Decode(Blob(1, 2, 2, [0, 255, 1]))); // one pixel short
        Assert.Null(DreameMap.Decode(Blob(1, 0, 2, []))); // zero width
    }

    [Fact]
    public void Decode_accepts_url_safe_base64_and_missing_padding()
    {
        var blob = Blob(7, 2, 1, [0, 255]).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        Assert.Equal(7, DreameMap.Decode(blob)!.MapId);
    }

    [Fact]
    public void Composite_lays_a_P_frame_over_the_full_map()
    {
        // Full map: 4x2, all room 1 (pixel value 1), origin (0, 0).
        var full = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1], frameId: 7))!;
        // P-frame: a 2x1 window at x = 100 mm, y = 50 mm (base cells
        // (2..3, row 1 from the bottom)), covering cells with room 2.
        var update = DreameMap.Decode(Blob(5, 2, 1, [2, 2], type: 'P', originX: 100, originY: 50,
            robotX: 150, robotY: 50, frameId: 8, info: new JsonObject { ["tr"] = "M150,50" }))!;

        var merged = DreameMap.Composite(full, update);

        Assert.Equal(4, merged.Width);
        Assert.Equal(2, merged.Height);
        // Row 0 (bottom) unchanged; row 1: cells 0-1 room 1, cells 2-3 room 2.
        Assert.Equal(new byte[] { 1, 1, 1, 1, 1, 1, 2, 2 }, merged.Pixels.ToArray());
        Assert.Equal((150, 50, 0), merged.Robot);
        Assert.Equal("M150,50", merged.Path);
        // The composite is a P-frame of the update, so the next one
        // is compared against frame 8, not the base's 7.
        Assert.Equal('P', merged.Type);
        Assert.Equal(8, merged.FrameId);
    }

    [Fact]
    public void Frame_reads_the_frame_id_from_the_header()
    {
        var frame = DreameMap.Decode(Blob(5, 2, 1, [1, 2], frameId: 42))!;

        Assert.Equal(42, frame.FrameId);
        Assert.Equal('I', frame.Type);
    }

    [Fact]
    public void Composite_without_pixels_keeps_the_base_and_moves_the_robot()
    {
        var full = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1], frameId: 7))!;
        var update = DreameMap.Decode(Blob(5, 2, 1, [2, 2], type: 'P', originX: 100, originY: 50,
            robotX: 150, robotY: 50, frameId: 99, info: new JsonObject { ["tr"] = "M150,50" }))!;

        var merged = DreameMap.Composite(full, update, overlayPixels: false);

        Assert.Equal(new byte[] { 1, 1, 1, 1, 1, 1, 1, 1 }, merged.Pixels.ToArray());
        Assert.Equal((150, 50, 0), merged.Robot);
        Assert.Equal(99, merged.FrameId);
    }

    [Fact]
    public void Composite_with_a_path_override_keeps_the_accumulated_path()
    {
        var full = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1], frameId: 7))!;
        var update = DreameMap.Decode(Blob(5, 2, 1, [2, 2], type: 'P', originX: 100, originY: 50,
            robotX: 150, robotY: 50, frameId: 8, info: new JsonObject { ["tr"] = "M150,50" }))!;

        var merged = DreameMap.Composite(full, update, pathOverride: "M0,0L100,0M150,50");

        Assert.Equal("M0,0L100,0M150,50", merged.Path);
    }

    [Fact]
    public void Composite_converts_live_pixels_to_the_saved_encoding()
    {
        // Base: saved map (no fsm), all room 1 except cell (3,1) which is
        // outside (0). P-frame (fsm == 1) covers two cells with live
        // values: 8 (= room 2) and 252 (= wall).
        var full = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 0]))!;
        var update = DreameMap.Decode(Blob(5, 2, 1, [8, 252], type: 'P', originX: 100, originY: 50,
            info: new JsonObject { ["fsm"] = 1 }))!;

        var merged = DreameMap.Composite(full, update, roomLayer: full);

        // Row 1, cell 2: saved room 1, so the live room 2 is ignored and
        // the saved colour kept. Cell 3: saved outside, live wall -> 255.
        Assert.Equal(new byte[] { 1, 1, 1, 1, 1, 1, 1, 255 }, merged.Pixels.ToArray());
    }

    [Fact]
    public void Composite_keeps_room_colours_from_the_saved_layer_over_many_composites()
    {
        // Saved map: all room 1. A first P-frame paints cell (2,1) with
        // live room 5 (value 20); a second P-frame over the composite
        // paints it with live room 3 (value 12). Both must keep room 1.
        var saved = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1]))!;
        var first = DreameMap.Decode(Blob(5, 1, 1, [20], type: 'P', originX: 100, originY: 50,
            info: new JsonObject { ["fsm"] = 1 }))!;
        var second = DreameMap.Decode(Blob(5, 1, 1, [12], type: 'P', originX: 100, originY: 50,
            info: new JsonObject { ["fsm"] = 1 }))!;

        var once = DreameMap.Composite(saved, first, roomLayer: saved);
        var twice = DreameMap.Composite(once, second, roomLayer: saved);

        Assert.Equal((byte)1, once.Pixels[6]);
        Assert.Equal((byte)1, twice.Pixels[6]);
    }

    [Fact]
    public void Composite_draws_a_live_room_id_as_floor_on_a_non_room_base_cell()
    {
        // Base cell (2,1) is floor (249) in the saved map. A live room id
        // (8 = room 2) over it must become plain floor, not room 2.
        var full = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 249, 1]))!;
        var update = DreameMap.Decode(Blob(5, 1, 1, [8], type: 'P', originX: 100, originY: 50,
            info: new JsonObject { ["fsm"] = 1 }))!;

        var merged = DreameMap.Composite(full, update);

        Assert.Equal((byte)249, merged.Pixels[6]);
    }

    [Fact]
    public void Render_treats_a_leading_lowercase_l_as_absolute_with_the_pen_down()
    {
        // 4x4 map, grid 50, origin (0,0): "l150,150L0,-50" is an absolute
        // point at cell (3,1) from the top with the pen down (a line from
        // the previous point, here none), then a relative line to
        // (150,100) = cell (3,2).
        var raw = new byte[27];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(17, 2), 50);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(19, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(21, 2), 4);
        var frame = new DreameMap.Frame(
            [.. raw, .. Enumerable.Repeat((byte)1, 16).ToArray()],
            4, 4, new JsonObject { ["tr"] = "l150,150L0,-50" });
        var png = DreameMap.Render(frame, scale: 1);

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x, int y)
        {
            var at = (y * pngW + x) * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }

        static bool IsPath((byte, byte, byte) p) => p.Item1 > 180 && p.Item2 > 180 && p.Item3 > 180;

        // The L segment covers x=3, y=1..2.
        Assert.True(IsPath(Pixel(3, 1)));
        Assert.True(IsPath(Pixel(3, 2)));
        // Cell (0,3) must be room colour: no line from the corner.
        Assert.False(IsPath(Pixel(0, 3)));
    }

    [Fact]
    public void Render_joins_single_point_l_segments_into_one_track()
    {
        // 4x4 map, grid 50, origin (0,0): "l50,50l150,50" is two absolute
        // points with the pen down: a line from cell (1,3) to cell (3,3)
        // from the top.
        var raw = new byte[27];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(17, 2), 50);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(19, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(21, 2), 4);
        var frame = new DreameMap.Frame(
            [.. raw, .. Enumerable.Repeat((byte)1, 16).ToArray()],
            4, 4, new JsonObject { ["tr"] = "l50,50l150,50" });
        var png = DreameMap.Render(frame, scale: 1);

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x, int y)
        {
            var at = (y * pngW + x) * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }

        static bool IsPath((byte, byte, byte) p) => p.Item1 > 180 && p.Item2 > 180 && p.Item3 > 180;

        Assert.True(IsPath(Pixel(1, 3)));
        Assert.True(IsPath(Pixel(2, 3)));
        Assert.True(IsPath(Pixel(3, 3)));
    }

    [Fact]
    public void Composite_replaces_the_base_for_a_full_frame()
    {
        var full = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1]))!;
        var newer = DreameMap.Decode(Blob(5, 3, 3, [2, 2, 2, 2, 2, 2, 2, 2, 2]))!;

        var merged = DreameMap.Composite(full, newer);

        Assert.Same(newer, merged);
    }

    [Fact]
    public void Render_draws_a_png_of_the_right_size_and_flips_rows()
    {
        // Stored rows: [255, 0] then [0, 255]. The PNG's top row must show
        // the last stored row, so its first pixel is 0 (light).
        var png = DreameMap.Render(DreameMap.Decode(Blob(1, 2, 2, [255, 0, 0, 255]))!, scale: 2);

        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 }, png[..8]);
        // IHDR at offset 8: length, "IHDR", width, height.
        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(4, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(4, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
        // First image row: the second stored row (0 = outside, transparent).
        var (pngW, pngH, rgba) = DecodePng(png);
        Assert.Equal(4, pngW);
        Assert.Equal(4, pngH);
        Assert.Equal((byte)0, rgba[3]); // first pixel of the top row: transparent
    }

    [Fact]
    public void TryDecode_reports_why_a_frame_is_not_usable()
    {
        Assert.False(DreameMap.TryDecode("not base64!", out _, out var why));
        Assert.NotNull(why);

        Assert.False(DreameMap.TryDecode(Blob(1, 2, 2, [0, 255, 1]), out _, out var shortWhy));
        Assert.Contains("bad size", shortWhy);

        Assert.True(DreameMap.TryDecode(Blob(1, 2, 1, [0, 255]), out var frame, out _));
        Assert.NotNull(frame);
    }

    [Fact]
    public void TryDecode_accepts_a_position_only_frame()
    {
        // A 0x0 frame: header and info, no pixel window — robot position
        // and path only, as sent while returning and docking.
        var frame = DreameMap.Decode(Blob(5, 0, 0, [], robotX: 150, robotY: 50,
            info: new JsonObject { ["tr"] = "M150,50" }))!;

        Assert.Equal(0, frame.Width);
        Assert.Equal(0, frame.Height);
        Assert.Equal((150, 50, 0), frame.Robot);
        Assert.Equal("M150,50", frame.Path);
    }

    [Fact]
    public void Render_lifts_the_pen_on_moves()
    {
        // Path on a 4x4 map, grid 50, origin (0,0) (y=0 is one cell below
        // the bottom row): M(0,50) then L(100,0) — a line along the bottom
        // row — then M(150,150) (a move, no line) then L(0,-50). If the
        // pen were not lifted, the move from (100,50) to (150,150) would
        // draw a diagonal through cell (2,2) from the top.
        var raw = new byte[27];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(17, 2), 50);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(19, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(21, 2), 4);
        var frame = new DreameMap.Frame(
            [.. raw, .. Enumerable.Repeat((byte)1, 16).ToArray()],
            4, 4, new JsonObject { ["tr"] = "M0,50L100,0M150,150L0,-50" });
        var png = DreameMap.Render(frame, scale: 1);

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x, int y)
        {
            var at = (y * pngW + x) * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }

        static bool IsPath((byte, byte, byte) p) => p.Item1 > 180 && p.Item2 > 180 && p.Item3 > 180;

        // Bottom row (y=3 from the top): the L(100,0) line covers x=0..2.
        Assert.True(IsPath(Pixel(0, 3)));
        Assert.True(IsPath(Pixel(1, 3)));
        Assert.True(IsPath(Pixel(2, 3)));
        // The last L(0,-50) covers the vertical at x=3, y=1..2.
        Assert.True(IsPath(Pixel(3, 1)));
        Assert.True(IsPath(Pixel(3, 2)));
        // Cell (2,2) must be room colour, not path: the M150,150 move
        // lifted the pen instead of drawing a diagonal.
        Assert.False(IsPath(Pixel(2, 2)));
    }

    [Fact]
    public void Render_colours_only_room_ids_listed_in_seg_inf()
    {
        // A 4x1 saved map: room 1, room 4 (not in seg_inf), room 2, wall.
        // seg_inf lists only rooms 1 and 2, so room 4 must render as
        // plain floor (78,84,96), not pink.
        var raw = new byte[27];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(17, 2), 50);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(19, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(21, 2), 1);
        var frame = new DreameMap.Frame(
            [.. raw, 1, 4, 2, 255],
            4, 1, new JsonObject
            {
                ["seg_inf"] = new JsonObject
                {
                    ["1"] = new JsonObject { ["name"] = "Living Room" },
                    ["2"] = new JsonObject { ["name"] = "Kitchen" },
                },
            });
        var png = DreameMap.Render(frame, scale: 1, overlays: false);

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x)
        {
            var at = x * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }

        Assert.Equal(((byte)91, (byte)133, (byte)181), Pixel(0)); // room 1: blue
        Assert.Equal(((byte)78, (byte)84, (byte)96), Pixel(1)); // room 4: plain floor, not pink
        Assert.Equal(((byte)204, (byte)146, (byte)84), Pixel(2)); // room 2: orange
        Assert.Equal(((byte)62, (byte)68, (byte)80), Pixel(3)); // wall
    }

    [Fact]
    public void Render_takes_room_colours_from_the_saved_layer()
    {
        // Saved layer: room 1, room 2, floor, wall. The live frame (fsm
        // == 1) has room 6 (value 24) at cell 0, room 2 at cell 1, floor
        // at cell 2, wall at cell 3. Cell 0 must be room 1's blue (from
        // the saved layer), cell 1 room 2's orange, cell 2 the colour of
        // a neighbouring saved room (room 2), cell 3 the wall.
        var saved = new DreameMap.Frame(
            new byte[27 + 4], 4, 1, new JsonObject());
        saved.Raw[27] = 1;
        saved.Raw[28] = 2;
        saved.Raw[29] = 249;
        saved.Raw[30] = 255;
        var live = new DreameMap.Frame(
            new byte[27 + 4], 4, 1, new JsonObject { ["fsm"] = 1 });
        live.Raw[27] = 24;
        live.Raw[28] = 8;
        live.Raw[29] = 248;
        live.Raw[30] = 252;

        var png = DreameMap.Render(live, scale: 1, overlays: false, roomLayer: saved);

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x)
        {
            var at = x * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }

        Assert.Equal(((byte)91, (byte)133, (byte)181), Pixel(0)); // saved room 1
        Assert.Equal(((byte)204, (byte)146, (byte)84), Pixel(1)); // saved room 2
        Assert.Equal(((byte)204, (byte)146, (byte)84), Pixel(2)); // neighbour room 2
        Assert.Equal(((byte)62, (byte)68, (byte)80), Pixel(3)); // wall
    }

    [Fact]
    public void Render_fills_unknown_cells_inside_rooms_with_the_neighbour_colour()
    {
        // 3x3 saved layer: room 1 everywhere except the centre (0,
        // unknown). The live frame is all unknown. The centre must take
        // room 1's blue (3+ room neighbours), the corners stay dark.
        var saved = new DreameMap.Frame(new byte[27 + 9], 3, 3, new JsonObject());
        for (var i = 0; i < 9; i++)
        {
            saved.Raw[27 + i] = 1;
        }

        saved.Raw[27 + 4] = 0;
        var live = new DreameMap.Frame(new byte[27 + 9], 3, 3, new JsonObject { ["fsm"] = 1 });

        var png = DreameMap.Render(live, scale: 1, overlays: false, roomLayer: saved);

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x, int y)
        {
            var at = (y * pngW + x) * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }


        // Rows are flipped: the centre is (1,1) either way. Every cell
        // takes the saved layer's room, including the corners.
        Assert.Equal(((byte)91, (byte)133, (byte)181), Pixel(1, 1)); // filled hole
        Assert.Equal(((byte)91, (byte)133, (byte)181), Pixel(0, 0)); // corner room
    }

    [Fact]
    public void Render_draws_the_path_override_when_the_frame_has_no_tr()
    {
        // 4x4 map, grid 50, origin (0,0): the frame itself has no tr, but
        // the override "M50,50L50,50" is a line from cell (1,3) to cell
        // (2,2) from the top. Path pixels are (20,20,20).
        var raw = new byte[27];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(17, 2), 50);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(19, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(21, 2), 4);
        var frame = new DreameMap.Frame(
            [.. raw, .. Enumerable.Repeat((byte)1, 16).ToArray()],
            4, 4, new JsonObject());
        var png = DreameMap.Render(frame, scale: 1, overlays: true, pathOverride: "M50,50L50,50");

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x, int y)
        {
            var at = (y * pngW + x) * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }

        static bool IsPath((byte, byte, byte) p) => p.Item1 > 180 && p.Item2 > 180 && p.Item3 > 180;

        Assert.True(IsPath(Pixel(1, 3)));
        Assert.True(IsPath(Pixel(2, 2)));
    }

    [Fact]
    public void Render_fills_a_multi_cell_hole_inside_a_room()
    {
        // 5x3 saved layer: room 1 everywhere except a 2x1 hole in the
        // middle (cells (2,1) and (3,1) unknown). The live frame is all
        // unknown. Both hole cells must take room 1's blue.
        var saved = new DreameMap.Frame(new byte[27 + 15], 5, 3, new JsonObject());
        for (var i = 0; i < 15; i++)
        {
            saved.Raw[27 + i] = 1;
        }

        saved.Raw[27 + 7] = 0;
        saved.Raw[27 + 8] = 0;
        var live = new DreameMap.Frame(new byte[27 + 15], 5, 3, new JsonObject { ["fsm"] = 1 });

        var png = DreameMap.Render(live, scale: 1, overlays: false, roomLayer: saved);

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x, int y)
        {
            var at = (y * pngW + x) * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }


        Assert.Equal(((byte)91, (byte)133, (byte)181), Pixel(2, 1));
        Assert.Equal(((byte)91, (byte)133, (byte)181), Pixel(3, 1));
    }

    [Fact]
    public void Render_aligns_the_saved_layer_by_origin_not_by_size()
    {
        // Saved layer: 2x1 at origin (100, 0), room 1 then room 2. The live
        // frame is 4x1 at origin (0, 0) (fsm == 1) with room 6 everywhere.
        // Cells 0-1 are not covered by the layer (plain floor); cells 2-3
        // sit on the layer's rooms 1 and 2. Stretching the layer to the
        // frame's size would have put room 1 on cells 0-1 instead.
        var saved = new DreameMap.Frame(new byte[27 + 2], 2, 1, new JsonObject { ["origin"] = new JsonArray(100, 0) });
        saved.Raw[27] = 1;
        saved.Raw[28] = 2;
        var live = new DreameMap.Frame(new byte[27 + 4], 4, 1, new JsonObject { ["fsm"] = 1 });
        for (var i = 0; i < 4; i++)
        {
            live.Raw[27 + i] = 24; // room 6
        }

        var png = DreameMap.Render(live, scale: 1, overlays: false, roomLayer: saved);

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x)
        {
            var at = x * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }

        Assert.Equal(((byte)78, (byte)84, (byte)96), Pixel(0)); // not covered: plain floor
        Assert.Equal(((byte)78, (byte)84, (byte)96), Pixel(1));
        Assert.Equal(((byte)91, (byte)133, (byte)181), Pixel(2)); // layer room 1
        Assert.Equal(((byte)204, (byte)146, (byte)84), Pixel(3)); // layer room 2
    }

    [Fact]
    public void Render_draws_rooms_with_straight_walls_from_scale_3()
    {
        // A 12x12 room 1 with a one-cell bump on its right wall (cell 12 of
        // row 5 is room, the frame is 14 wide) and a one-cell notch in its
        // top wall. At scale 4 the shape style smooths both away: the bump
        // area is transparent and the notch is filled with room colour.
        const int W = 14;
        const int H = 14;
        var raw = new byte[27 + W * H];
        for (var y = 1; y <= 12; y++)
        {
            for (var x = 1; x <= 12; x++)
            {
                raw[27 + y * W + x] = 1;
            }
        }

        raw[27 + 6 * W + 13] = 1; // bump on the right wall
        raw[27 + 12 * W + 6] = 0; // notch in the top row (stored rows are bottom-up)
        var frame = new DreameMap.Frame(raw, W, H, new JsonObject());
        var png = DreameMap.Render(frame, scale: 4, overlays: false, labels: false);
        var (pngW, pngH, rgba) = DecodePng(png);
        (byte R, byte G, byte B, byte A) Pixel(int x, int y)
        {
            var at = (y * pngW + x) * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2], rgba[at + 3]);
        }

        // The crop keeps the whole 14x14 frame (the bump touches its edge).
        Assert.Equal(W * 4, pngW);
        // Bump: cell (13, 6) from the bottom = PNG row 14-1-6 = 7; its centre pixel.
        Assert.Equal(0, Pixel(13 * 4 + 2, 7 * 4 + 2).A);
        // Notch: cell (6, 12) from the bottom = PNG row 1; its centre is room colour.
        Assert.Equal(((byte)91, (byte)133, (byte)181, (byte)255), Pixel(6 * 4 + 2, 1 * 4 + 2));
    }

    [Fact]
    public void Render_shows_furniture_inside_a_room_as_a_darker_patch_not_a_hole()
    {
        // A 20x20 room 1 with an 8x8 wall block (a 40 cm cupboard; smaller
        // ones are absorbed by the closing) in the middle. At scale 4 the
        // block's centre is a darker shade of the room's blue, fully opaque,
        // not the transparent outside.
        const int W = 22;
        var raw = new byte[27 + W * W];
        for (var y = 1; y <= 20; y++)
        {
            for (var x = 1; x <= 20; x++)
            {
                raw[27 + y * W + x] = (byte)(x is >= 7 and <= 14 && y is >= 7 and <= 14 ? 255 : 1);
            }
        }

        var frame = new DreameMap.Frame(raw, W, W, new JsonObject());
        var png = DreameMap.Render(frame, scale: 4, overlays: false, labels: false);
        var (pngW, pngH, rgba) = DecodePng(png);
        var at = (11 * 4 * pngW + 11 * 4) * 4; // the block's centre (cell corner 11,11)
        Assert.Equal(255, rgba[at + 3]);
        Assert.True(rgba[at + 2] < 181 && rgba[at + 2] > 100, $"blue {rgba[at + 2]}: a darker room blue");
    }

    [Fact]
    public void Render_draws_a_map_with_only_walls_cell_by_cell()
    {
        // Shapes need a room or floor to outline; a map with only walls so
        // far must still show its walls at scale 4.
        var frame = new DreameMap.Frame([.. new byte[27], 255, 255, 255, 255], 2, 2, new JsonObject());
        var png = DreameMap.Render(frame, scale: 4, overlays: false, labels: false);
        var (pngW, pngH, rgba) = DecodePng(png);
        var centre = (4 * pngW + 4) * 4; // the middle of the 8x8 picture: wall on every side
        Assert.Equal(((byte)62, (byte)68, (byte)80, (byte)255), (rgba[centre], rgba[centre + 1], rgba[centre + 2], rgba[centre + 3]));
    }

    [Fact]
    public void Render_writes_a_valid_truecolour_png_when_there_are_more_than_256_colours()
    {
        // A 40x40 map of 8 rooms in a scattered pattern at scale 4: the
        // anti-aliased borders between every pair of rooms give far more
        // than 256 colours, which a palette PNG cannot hold (PLTE allows
        // 256). The PNG must be colour type 6 and decode to the right size.
        var raw = new byte[27 + 1600];
        var random = new Random(7);
        for (var i = 0; i < 1600; i++)
        {
            raw[27 + i] = (byte)random.Next(1, 9);
        }

        var frame = new DreameMap.Frame(raw, 40, 40, new JsonObject());
        var png = DreameMap.Render(frame, scale: 4, overlays: false, labels: false);

        Assert.Equal(6, png[25]); // IHDR colour type
        var (pngW, pngH, rgba) = DecodePng(png);
        Assert.Equal(160, pngW);
        Assert.Equal(160, pngH);
        Assert.True(rgba.Chunk(4).Select(p => (p[0], p[1], p[2], p[3])).Distinct().Count() > 256);
    }

    [Fact]
    public void Render_keeps_the_whole_map_when_the_crop_margins_differ()
    {
        // A 3x6 frame whose only known cells are the bottom row (stored
        // row 0). The crop keeps rows 0-1 (one-cell margin above), so the
        // picture is 2 rows high and the room must be in its bottom row.
        // The old row formula put it 3 rows lower, outside the picture.
        var raw = new byte[27 + 18];
        raw[27] = raw[28] = raw[29] = 1;
        var frame = new DreameMap.Frame(raw, 3, 6, new JsonObject());
        var png = DreameMap.Render(frame, scale: 1, overlays: false, labels: false);

        var (pngW, pngH, rgba) = DecodePng(png);
        Assert.Equal(3, pngW);
        Assert.Equal(2, pngH);
        var bottom = (1 * pngW + 1) * 4;
        Assert.Equal(((byte)91, (byte)133, (byte)181, (byte)255), (rgba[bottom], rgba[bottom + 1], rgba[bottom + 2], rgba[bottom + 3]));
        Assert.Equal((byte)0, rgba[(0 * pngW + 1) * 4 + 3]); // the margin row above: transparent
    }

    [Fact]
    public void Render_does_not_label_rooms_that_only_have_the_fallback_name()
    {
        // The same 6x6 room as the label test, but seg_inf has no name or
        // type: the "Room 1" fallback is not drawn.
        var saved = new DreameMap.Frame(new byte[27 + 36], 6, 6, new JsonObject
        {
            ["seg_inf"] = new JsonObject { ["1"] = new JsonObject() },
        });
        for (var i = 0; i < 36; i++)
        {
            saved.Raw[27 + i] = 1;
        }

        var png = DreameMap.Render(saved, scale: 4, overlays: false, labels: true);
        var (pngW, pngH, rgba) = DecodePng(png);
        // Only the light outline at the room's edge, no label in the middle.
        for (var y = 8; y < 16; y++)
        {
            for (var x = 8; x < 16; x++)
            {
                var at = (y * pngW + x) * 4;
                Assert.False(rgba[at] > 230 && rgba[at + 1] > 230 && rgba[at + 2] > 230, $"label pixel at {x},{y}");
            }
        }
    }

    [Fact]
    public void Render_draws_the_robot_and_dock_markers()
    {
        // A 4x4 map, grid 50 mm, origin (0, 0): the robot at (50, 50) mm
        // is cell (1, 2) from the top; the dock at (150, 150) is cell (3, 0).
        var raw = new byte[27];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(17, 2), 50);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(19, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(21, 2), 4);
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(5, 2), 50);   // robot x
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(7, 2), 50);   // robot y
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(11, 2), 150); // dock x
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(13, 2), 150); // dock y
        var frame = new DreameMap.Frame(
            [.. raw, .. Enumerable.Repeat((byte)1, 16).ToArray()],
            4, 4, new JsonObject());
        var png = DreameMap.Render(frame, scale: 2);

        var (pngW, pngH, rgba) = DecodePng(png);
        (byte, byte, byte) Pixel(int x, int y)
        {
            var at = (y * pngW + x) * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }

        // The dock ring (cell (3,0) from the top) and the robot disc
        // (cell (1,2)) are light markers over the room fill; the robot
        // disc is red at its centre.
        var fill = Pixel(0, 0);
        Assert.NotEqual(fill, Pixel(7, 1)); // dock ring
        var robot = Pixel(3, 5);
        Assert.True(robot.Item1 > 150 && robot.Item2 < 140 && robot.Item3 < 140); // red fill
    }

    [Fact]
    public void RoomPalette_gives_touching_rooms_different_colours()
    {
        // 4x1 saved map: rooms 1, 2, 3, 9 in a row. Id 9 must not repeat
        // id 1's blue, and no two neighbours may share a colour.
        var saved = new DreameMap.Frame(new byte[27 + 4], 4, 1, new JsonObject());
        saved.Raw[27] = 1;
        saved.Raw[28] = 2;
        saved.Raw[29] = 3;
        saved.Raw[30] = 9;
        var palette = DreameMap.RoomPalette(saved);
        Assert.Equal(4, palette.Count);
        Assert.NotEqual(palette[1], palette[9]);
        Assert.NotEqual(palette[1], palette[2]);
        Assert.NotEqual(palette[2], palette[3]);
        Assert.NotEqual(palette[3], palette[9]);
    }

    [Fact]
    public void RoomPalette_spreads_all_eight_colours_over_nine_rooms()
    {
        // Nine rooms in a row (1..9): the least-used rule must use all
        // eight colours, not just the first three, and neighbours differ.
        var saved = new DreameMap.Frame(new byte[27 + 9], 9, 1, new JsonObject());
        for (var i = 0; i < 9; i++)
        {
            saved.Raw[27 + i] = (byte)(i + 1);
        }

        var palette = DreameMap.RoomPalette(saved);
        Assert.Equal(9, palette.Count);
        Assert.Equal(8, palette.Values.Distinct().Count());
        for (var i = 1; i < 9; i++)
        {
            Assert.NotEqual(palette[i], palette[i + 1]);
        }
    }

    [Fact]
    public void Render_labels_configured_names_even_without_seg_inf_names()
    {
        // A 6x6 room-1 saved map with no seg_inf name: the configured
        // name "Kitchen" is labelled at scale 4.
        var saved = new DreameMap.Frame(new byte[27 + 36], 6, 6, new JsonObject());
        for (var i = 0; i < 36; i++)
        {
            saved.Raw[27 + i] = 1;
        }

        var png = DreameMap.Render(saved, scale: 4, overlays: false, labels: true,
            configuredNames: new Dictionary<int, string> { [1] = "Kitchen" });
        var (pngW, pngH, rgba) = DecodePng(png);
        var white = 0;
        for (var y = 8; y < 16; y++)
        {
            for (var x = 0; x < pngW; x++)
            {
                var at = (y * pngW + x) * 4;
                if (rgba[at] > 230 && rgba[at + 1] > 230 && rgba[at + 2] > 230)
                {
                    white++;
                }
            }
        }

        Assert.True(white > 10, $"expected label pixels, found {white}");
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(32767, 32767, false)]
    [InlineData(32767, 100, false)]
    [InlineData(-32768, 100, false)]
    [InlineData(100, -32768, false)]
    [InlineData(150, 150, true)]
    [InlineData(-450, 2250, true)]
    public void KnownCharger_treats_the_sentinels_as_missing(int x, int y, bool expected) =>
        Assert.Equal(expected, DreameMap.KnownCharger(x, y));

    [Fact]
    public void Render_uses_the_charger_override_when_the_frame_has_none()
    {
        // A frame with charger (0, 0) — the base after a restart, with the
        // robot paused — draws the remembered dock position instead of
        // skipping the dock.
        var raw = new byte[27];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(17, 2), 50);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(19, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(21, 2), 4);
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(5, 2), 50); // robot x
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(7, 2), 50); // robot y
        // charger stays (0, 0)
        var frame = new DreameMap.Frame(
            [.. raw, .. Enumerable.Repeat((byte)1, 16).ToArray()],
            4, 4, new JsonObject());

        var (pngW, _, rgba) = DecodePng(DreameMap.Render(frame, scale: 2, chargerOverride: (150, 150)));
        (byte, byte, byte) Pixel(int x, int y)
        {
            var at = (y * pngW + x) * 4;
            return (rgba[at], rgba[at + 1], rgba[at + 2]);
        }

        var fill = Pixel(0, 0);
        var dockPixel = Pixel(7, 1);
        Assert.NotEqual(fill, dockPixel); // dock ring at cell (3, 0) from the top
        var (_, _, noDock) = DecodePng(DreameMap.Render(frame, scale: 2));
        var withoutDock = (noDock[1 * pngW * 4 + 7 * 4], noDock[1 * pngW * 4 + 7 * 4 + 1], noDock[1 * pngW * 4 + 7 * 4 + 2]);
        Assert.NotEqual(dockPixel, withoutDock); // the dock is drawn only with the override
    }

    [Fact]
    public void Render_draws_room_labels_at_scale_4()
    {
        // A 6x6 room-1 saved map with a seg_inf name: at scale 4 the label
        // "KITCHEN" appears in white pixels near the centre, and the
        // picture is 6*4 pixels wide (no crop margin needed).
        var saved = new DreameMap.Frame(new byte[27 + 36], 6, 6, new JsonObject
        {
            ["seg_inf"] = new JsonObject { ["1"] = new JsonObject { ["name"] = "Kitchen" } },
        });
        for (var i = 0; i < 36; i++)
        {
            saved.Raw[27 + i] = 1;
        }

        var png = DreameMap.Render(saved, scale: 4, overlays: false, labels: true);
        var (pngW, pngH, rgba) = DecodePng(png);
        Assert.Equal(24, pngW);
        Assert.Equal(24, pngH);
        // Some near-white label pixels exist in the middle band.
        var white = 0;
        for (var y = 8; y < 16; y++)
        {
            for (var x = 0; x < pngW; x++)
            {
                var at = (y * pngW + x) * 4;
                if (rgba[at] > 230 && rgba[at + 1] > 230 && rgba[at + 2] > 230)
                {
                    white++;
                }
            }
        }

        Assert.True(white > 10, $"expected label pixels, found {white}");
    }

    [Theory]
    [InlineData(0, null, null)]       // outside
    [InlineData(65, false, "room:1")] // saved: bit 6 is carpet, room 1
    [InlineData(101, false, "room:37")] // saved: 101 < 128, so low bits decide
    [InlineData(150, false, "wall")]  // saved: wall range
    [InlineData(128, false, "wall")]
    [InlineData(249, false, "floor")]
    [InlineData(255, false, "wall")]
    [InlineData(61, false, "wall")]   // saved: low bits 61
    [InlineData(4, true, "room:1")]   // live: top six bits
    [InlineData(7, true, "room:1")]
    [InlineData(248, true, "floor")]
    [InlineData(252, true, "wall")]
    [InlineData(244, true, null)]     // live: unknown
    public void Classify_reads_saved_and_live_pixels(byte value, bool frameMap, string? expected) =>
        Assert.Equal(expected, DreameMap.Classify(value, frameMap));

    [Fact]
    public void RoomNames_reads_seg_inf_names_types_and_base64()
    {
        var frame = DreameMap.Decode(Blob(1, 1, 1, [0], new JsonObject
        {
            ["seg_inf"] = new JsonObject
            {
                ["1"] = new JsonObject { ["name"] = "Living Room" },
                ["2"] = new JsonObject { ["name"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("Bath")) },
                ["6"] = new JsonObject { ["name"] = "Room" }, // plain, but also valid base64
                ["3"] = new JsonObject { ["type"] = 4 },
                ["4"] = new JsonObject { ["type"] = 2, ["index"] = 2 },
                ["5"] = new JsonObject { ["name"] = "  " },
            },
        }))!;

        var names = DreameMap.RoomNames(frame);
        Assert.Equal("Living Room", names[1]);
        Assert.Equal("Bath", names[2]);
        Assert.Equal("Room", names[6]);
        Assert.Equal("Kitchen", names[3]);
        Assert.Equal("Bedroom 2", names[4]);
        // A segment with neither a name nor a type is still a room.
        Assert.Equal("Room 5", names[5]);
    }

    [Fact]
    public void MapList_marks_the_current_map_active()
    {
        var first = Blob(5, 1, 1, [0]);
        var second = Blob(6, 1, 1, [0]);
        var text = new JsonObject
        {
            ["curr_id"] = "6",
            ["mapstr"] = new JsonArray
            {
                new JsonObject { ["id"] = 1, ["name"] = "Downstairs", ["map"] = first },
                new JsonObject { ["id"] = 2, ["name"] = "Upstairs", ["map"] = second },
            },
        }.ToJsonString();

        var maps = DreameMap.MapList(text);
        Assert.Equal(2, maps.Count);
        Assert.False(maps[0].Active);
        Assert.True(maps[1].Active);
        Assert.Equal(6, maps[1].MapId);
        Assert.Equal("Upstairs", maps[1].Name);
    }

    [Fact]
    public void MapList_defaults_to_the_first_map_when_curr_id_is_missing()
    {
        var text = new JsonObject
        {
            ["mapstr"] = new JsonArray { new JsonObject { ["map"] = Blob(9, 1, 1, [0]) } },
        }.ToJsonString();

        Assert.True(DreameMap.MapList(text)[0].Active);
    }

    private static string UploadDir(string dataDir, string uid, string did) =>
        Path.Combine(dataDir, "uploads", "iot", "tmp", "000000", "ali_dreame", uid, did);

    private static async Task WriteMapListAsync(string dir, string map, string name, string room)
    {
        await File.WriteAllTextAsync(Path.Combine(dir, "9"), new JsonObject
        {
            ["curr_id"] = "5",
            ["mapstr"] = new JsonArray
            {
                new JsonObject { ["id"] = 1, ["name"] = name, ["map"] = map },
            },
        }.ToJsonString());
    }

    [Fact]
    public async Task Publisher_draws_the_saved_map_and_reports_room_names()
    {
        var dataDir = Directory.CreateTempSubdirectory("d2m-map-").FullName;
        try
        {
            var dir = UploadDir(dataDir, "AB123456", "987654321");
            Directory.CreateDirectory(dir);
            await WriteMapListAsync(dir, Blob(5, 2, 1, [255, 0], new JsonObject
            {
                ["seg_inf"] = new JsonObject { ["1"] = new JsonObject { ["name"] = "Living Room" } },
            }), "Home", "Living Room");

            var mqtt = new FakeMqtt();
            var publisher = new MapPublisher(mqtt, NullLogger.Instance, "dreame2mqtt", dataDir, [987654321]);
            IReadOnlyDictionary<int, string>? rooms = null;
            publisher.RoomsChanged += (_, names) =>
            {
                rooms = names;
                return true;
            };

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var run = publisher.RunAsync(stop.Token);
            await Rig.UntilAsync(() => mqtt.Bytes.Any(b => b.Topic == "dreame2mqtt/987654321/map"), 25000);
            await stop.CancelAsync();
            await run;

            var png = mqtt.Bytes.Last(b => b.Topic == "dreame2mqtt/987654321/map").Payload;
            Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 }, png[..8]);
            Assert.NotNull(rooms);
            Assert.Equal("Living Room", rooms![1]);
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    [Fact]
    public async Task Publisher_redraws_when_file_9_is_overwritten()
    {
        var dataDir = Directory.CreateTempSubdirectory("d2m-map-").FullName;
        try
        {
            var dir = UploadDir(dataDir, "AB123456", "987654321");
            Directory.CreateDirectory(dir);
            await WriteMapListAsync(dir, Blob(5, 2, 1, [255, 0], new JsonObject
            {
                ["seg_inf"] = new JsonObject { ["1"] = new JsonObject { ["name"] = "Living Room" } },
            }), "Home", "Living Room");

            var mqtt = new FakeMqtt();
            var publisher = new MapPublisher(mqtt, NullLogger.Instance, "dreame2mqtt", dataDir, [987654321]);
            var seen = new List<IReadOnlyDictionary<int, string>>();
            publisher.RoomsChanged += (_, names) =>
            {
                seen.Add(names);
                return true;
            };

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var run = publisher.RunAsync(stop.Token);
            await Rig.UntilAsync(() => mqtt.Bytes.Count(b => b.Topic == "dreame2mqtt/987654321/map") >= 1, 25000);

            // The robot uploads a new map to the same path.
            await WriteMapListAsync(dir, Blob(5, 2, 1, [0, 255], new JsonObject
            {
                ["seg_inf"] = new JsonObject { ["1"] = new JsonObject { ["name"] = "Kitchen" } },
            }), "Home", "Kitchen");
            await Rig.UntilAsync(() => mqtt.Bytes.Count(b => b.Topic == "dreame2mqtt/987654321/map") >= 2, 25000);
            await stop.CancelAsync();
            await run;

            Assert.Equal("Kitchen", seen.Last()[1]);
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    [Fact]
    public async Task Publisher_draws_a_live_frame_and_takes_room_names_from_the_saved_map()
    {
        var dataDir = Directory.CreateTempSubdirectory("d2m-map-").FullName;
        try
        {
            var dir = UploadDir(dataDir, "AB123456", "987654321");
            Directory.CreateDirectory(dir);
            await WriteMapListAsync(dir, Blob(5, 2, 1, [255, 0], new JsonObject
            {
                ["seg_inf"] = new JsonObject { ["1"] = new JsonObject { ["name"] = "Living Room" } },
            }), "Home", "Living Room");
            // A live frame, newer than the list: it must be drawn instead.
            await File.WriteAllTextAsync(Path.Combine(dir, "0"), Blob(5, 2, 1, [255, 0], new JsonObject { ["fsm"] = 1 }));

            var mqtt = new FakeMqtt();
            var publisher = new MapPublisher(mqtt, NullLogger.Instance, "dreame2mqtt", dataDir, [987654321]);
            IReadOnlyDictionary<int, string>? rooms = null;
            publisher.RoomsChanged += (_, names) =>
            {
                rooms = names;
                return true;
            };

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var run = publisher.RunAsync(stop.Token);
            await Rig.UntilAsync(() => mqtt.Bytes.Any(b => b.Topic == "dreame2mqtt/987654321/map") && rooms is not null, 25000);
            await stop.CancelAsync();
            await run;

            Assert.Equal("Living Room", rooms![1]);
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    [Fact]
    public async Task A_pushed_map_frame_raises_MapFrame()
    {
        await using var rig = await CloudRig.StartAsync();
        var frames = new List<string>();
        rig.Robot.MapFrame += (_, frame) => frames.Add(frame);

        // A 6.1 push, as the robot sends during a clean.
        rig.Simulator.Set(6, 1, JsonValue.Create(Blob(5, 2, 1, [255, 0], new JsonObject { ["fsm"] = 1 })));
        await Rig.UntilAsync(() => frames.Count > 0, 5000);

        Assert.Single(frames);
        Assert.Equal(5, DreameMap.Decode(frames[0])!.MapId);
    }

    [Fact]
    public async Task Publisher_holds_the_picture_when_a_P_frame_has_no_base()
    {
        var dataDir = Directory.CreateTempSubdirectory("d2m-map-").FullName;
        try
        {
            var mqtt = new FakeMqtt();
            var publisher = new MapPublisher(mqtt, NullLogger.Instance, "dreame2mqtt", dataDir, [987654321]);
            publisher.Pushed(987654321, Blob(5, 2, 1, [2, 2], type: 'P', originX: 100, originY: 50));

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var run = publisher.RunAsync(stop.Token);
            await Task.Delay(3000, stop.Token);
            await stop.CancelAsync();
            await run;

            // No full frame ever arrived: nothing is published, not a fragment.
            Assert.Empty(mqtt.Bytes.Where(b => b.Topic == "dreame2mqtt/987654321/map"));
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    [Fact]
    public async Task Publisher_falls_back_to_a_live_frame_when_the_list_is_empty()
    {
        var dataDir = Directory.CreateTempSubdirectory("d2m-map-").FullName;
        try
        {
            var dir = UploadDir(dataDir, "AB123456", "987654321");
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "9"), """{"curr_id": "5", "mapstr": []}""");
            await File.WriteAllTextAsync(Path.Combine(dir, "1"), Blob(5, 2, 1, [255, 0], new JsonObject { ["fsm"] = 1 }));

            var mqtt = new FakeMqtt();
            var publisher = new MapPublisher(mqtt, NullLogger.Instance, "dreame2mqtt", dataDir, [987654321]);

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var run = publisher.RunAsync(stop.Token);
            await Rig.UntilAsync(() => mqtt.Bytes.Any(b => b.Topic == "dreame2mqtt/987654321/map"), 25000);
            await stop.CancelAsync();
            await run;

            Assert.True(mqtt.Bytes.Any(b => b.Topic == "dreame2mqtt/987654321/map"));
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    // ---- Map data (the stable frame, the transform, the size cap) --------

    [Fact]
    public void DataFrame_is_the_saved_map_grown_by_two_cells()
    {
        // 4x2 saved map at origin (-100, 50), grid 50 mm.
        var saved = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1], originX: -100, originY: 50))!;
        var (originX, originY, w, h) = DreameMap.DataFrame(saved);
        Assert.Equal(-200, originX);
        Assert.Equal(-50, originY);
        Assert.Equal(8, w);
        Assert.Equal(6, h);
    }

    [Theory]
    [InlineData(-200, 250, 0.0, 0.0)]   // the frame's top-left corner
    [InlineData(-150, 250, 1.0, 0.0)]   // one cell right of the top-left corner
    [InlineData(-200, 200, 0.0, 1.0)]   // one cell below the top-left corner
    [InlineData(0, 100, 4.0, 3.0)]      // the middle of the frame
    [InlineData(200, -50, 8.0, 6.0)]    // the frame's bottom-right corner
    public void MmToCell_maps_mm_to_frame_cells_top_down(int xMm, int yMm, double cellX, double cellY)
    {
        // Frame: origin (-200, -50), 8x6 cells, grid 50 mm. Top edge at
        // -50 + 6 * 50 = 250 mm.
        var (cx, cy) = DreameMap.MmToCell(xMm, yMm, -200, -50, 8, 6, 50);
        Assert.Equal(cellX, cx);
        Assert.Equal(cellY, cy);
    }

    [Fact]
    public void MmToCell_agrees_with_ToPixel_at_scale_1()
    {
        // A mm point maps to the same cell in the PNG at scale 1 as in the
        // data frame: the frame's margin only shifts both by 2 cells.
        // Frame: 4x2 cells at origin (-100, 50), grid 50 mm. The point
        // (50, 100) is cell (3, 1) from the bottom in the frame, i.e.
        // PNG pixel (3, 1); in the data frame (8x6 at (-200, -50)) it is
        // cell (5, 3) — two cells further right and down, for the margin.
        var frame = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1], originX: -100, originY: 50, robotX: 50, robotY: 100))!;
        var (originX, originY, w, h) = DreameMap.DataFrame(frame);
        var pixel = DreameMap.ToPixel(frame, 50, 100, 1);
        var (cx, cy) = DreameMap.MmToCell(50, 100, originX, originY, w, h, frame.GridMm);
        Assert.Equal((3, 1), pixel);
        Assert.Equal(5.0, cx);
        Assert.Equal(3.0, cy);
    }

    [Fact]
    public void CellToMm_is_the_inverse_of_MmToCell_for_whole_cells()
    {
        var (xMm, yMm) = DreameMap.CellToMm(3, 1, -200, -50, 8, 6, 50);
        var (cx, cy) = DreameMap.MmToCell(xMm, yMm, -200, -50, 8, 6, 50);
        Assert.Equal(3.5, cx);
        Assert.Equal(1.5, cy);
    }

    [Theory]
    [InlineData(0, 0.0)]    // facing +x in the robot frame: right in the picture
    [InlineData(90, 270.0)] // facing +y (up in the robot frame): up in the picture
    [InlineData(180, 180.0)]
    [InlineData(270, 90.0)] // facing -y (down in the robot frame): down in the picture
    [InlineData(-90, 90.0)]
    public void HeadingToPicture_flips_the_y_axis(int angle, double picture)
    {
        Assert.Equal(picture, DreameMap.HeadingToPicture(angle));
    }

    [Fact]
    public void PathToSvg_converts_relative_and_absolute_tokens()
    {
        // Frame: origin (-200, -50), 8x6 cells, grid 50 mm. M moves the pen
        // up; L is relative; l is absolute with the pen down.
        var svg = DreameMap.PathToSvg("M0,100L50,-50l150,100", -200, -50, 8, 6, 50);
        Assert.Equal("M 4.0 3.0 5.0 4.0 7.0 3.0", svg);
    }

    [Fact]
    public void PathToSvg_starts_a_new_segment_on_a_pen_up_token()
    {
        var svg = DreameMap.PathToSvg("M0,100L50,0S100,100", -200, -50, 8, 6, 50);
        Assert.Equal("M 4.0 3.0 5.0 3.0 M 6.0 3.0", svg);
    }

    [Fact]
    public void PathToSvg_drops_points_outside_the_frame()
    {
        var svg = DreameMap.PathToSvg("M0,100L400,0", -200, -50, 8, 6, 50);
        Assert.Equal("M 4.0 3.0", svg);
    }

    [Fact]
    public void RoomShapes_reports_a_room_shape_and_a_label_point_inside_it()
    {
        // 4x2 saved map, all room 1 (pixel value 1), origin (0, 0).
        var saved = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1]))!;
        var shapes = DreameMap.RoomShapes(saved);
        Assert.Single(shapes);
        Assert.Equal(1, shapes[0].Id);
        Assert.Equal(8, shapes[0].Cells);
        Assert.StartsWith("M", shapes[0].Path);
        Assert.Contains("Z", shapes[0].Path);
        // The deepest cell of a 4x2 room sits inside it, in frame cells.
        Assert.InRange(shapes[0].Lx, 2.0, 5.0);
        Assert.InRange(shapes[0].Ly, 2.0, 3.0);
    }

    [Fact]
    public void BuildCurrent_fits_under_the_size_cap()
    {
        // A long zig-zag track inside the frame: the cap must force a
        // coarser simplification. Frame 40x30 cells at (-1000, -750),
        // grid 50 mm: the track stays inside by bouncing between x = 0
        // and x = 1950 mm.
        var path = new StringBuilder("M0,0");
        for (var i = 0; i < 3000; i++)
        {
            path.Append(i % 2 == 0 ? "L50,50" : "L50,-50");
        }

        var json = MapData.BuildCurrent(new MapData.Current(
            5, 50, 40, 30, (-1000, -750), [], (1.0, 1.0), (2.0, 2.0, 90.0), path.ToString(),
            new MapData.Run(true, DateTimeOffset.UnixEpoch, null)));
        var bytes = Encoding.UTF8.GetByteCount(json.ToJsonString());
        Assert.True(bytes <= MapData.MaxBytes, $"expected <= {MapData.MaxBytes} bytes, got {bytes}");
        Assert.NotEqual("", json["path"]!.GetValue<string>());
        Assert.Equal(5, json["map_id"]!.GetValue<int>());
        Assert.Equal(50, json["grid"]!.GetValue<int>());
        Assert.Equal(40, json["w"]!.GetValue<int>());
        Assert.Equal(30, json["h"]!.GetValue<int>());
        Assert.Equal("[-1000,-750]", json["origin_mm"]!.ToJsonString());
        Assert.Equal("1", ((JsonArray)json["dock"]!)[0]!.ToJsonString());
        Assert.Equal("90", ((JsonArray)json["robot"]!)[2]!.ToJsonString());
        Assert.True(json["run"]!["active"]!.GetValue<bool>());
        Assert.Null(json["run"]!["ended"]);

        // No run yet: the run is still present, inactive, with no times.
        var idle = MapData.BuildCurrent(new MapData.Current(
            5, 50, 8, 6, (-200, -50), [], null, null, "", null));
        Assert.False(idle["run"]!["active"]!.GetValue<bool>());
        Assert.Null(idle["run"]!["started"]);
        Assert.Null(idle["run"]!["ended"]);
    }

    [Fact]
    public void BuildCurrent_keeps_the_cap_with_a_run_present()
    {
        // The run fields count against the cap too: a frame just under it
        // without the run must still fit with it.
        var path = new StringBuilder("M0,0");
        for (var i = 0; i < 1200; i++)
        {
            path.Append(i % 2 == 0 ? "L50,50" : "L50,-50");
        }

        var json = MapData.BuildCurrent(new MapData.Current(
            5, 50, 40, 30, (-1000, -750), [], null, null, path.ToString(),
            new MapData.Run(true, DateTimeOffset.UnixEpoch, null)));
        Assert.True(Encoding.UTF8.GetByteCount(json.ToJsonString()) <= MapData.MaxBytes);
        Assert.True(json["run"]!["active"]!.GetValue<bool>());
    }

    [Fact]
    public void PathCoverage_counts_cells_and_rooms_from_the_track()
    {
        // 4x2 saved map, origin (0, 0): left half room 1, right half room 2.
        var saved = DreameMap.Decode(Blob(5, 4, 2, [1, 1, 2, 2, 1, 1, 2, 2]))!;
        var (area, rooms) = DreameMap.PathCoverage("M0,0L50,0L50,50", saved);
        // Cells (0,0), (1,0), (2,1): 3 cells at 50 mm = 0.0075 m², rooms 1 and 2.
        Assert.Equal(0.01, area);
        Assert.Equal([1, 2], rooms);
        var (areaAll, roomsAll) = DreameMap.PathCoverage("M150,50L50,0", saved);
        // Cell (3,1) only; the next point (200, 50) is past the map's edge.
        // 1 cell at 50 mm = 0.0025 m², room 2.
        Assert.Equal(0.0, areaAll);
        Assert.Equal([2], roomsAll);
    }

    /// <summary>
    /// Builds a saved-map pixel grid from room rectangles (x, y from the
    /// bottom-left, in cells), with 255 walls around them. Used to render
    /// the README's example pictures from made-up data.
    /// </summary>
    private static byte[] RectMap(int width, int height, params (int Id, int X0, int Y0, int X1, int Y1)[] rooms)
    {
        var pixels = new byte[width * height];
        foreach (var (id, x0, y0, x1, y1) in rooms)
        {
            for (var y = y0; y <= y1; y++)
            {
                for (var x = x0; x <= x1; x++)
                {
                    pixels[y * width + x] = (byte)id;
                }
            }
        }

        // Walls: the border and the lines between rooms.
        for (var x = 0; x < width; x++)
        {
            pixels[x] = 255;
            pixels[(height - 1) * width + x] = 255;
        }

        for (var y = 0; y < height; y++)
        {
            pixels[y * width] = 255;
            pixels[y * width + width - 1] = 255;
        }

        return pixels;
    }

    /// <summary>A serpentine cleaned path (mm) filling a rectangle, as M then relative L tokens.</summary>
    private static string SnakePath(int x0, int y0, int x1, int y1, int step = 50)
    {
        var builder = new StringBuilder("M" + x0 + "," + y0);
        var (px, py) = (x0, y0);
        var right = true;
        for (var y = y0; y <= y1; y += step)
        {
            var target = right ? x1 : x0;
            if (target != px)
            {
                builder.Append('L').Append(target - px).Append(',').Append(0);
                px = target;
            }

            right = !right;
            if (y + step <= y1)
            {
                builder.Append('L').Append(0).Append(',').Append(step);
                py += step;
            }
        }

        return builder.ToString();
    }

    [Fact]
    public void Render_writes_the_README_example_pictures()
    {
        // Writes the example pictures into docs/images/ when
        // D2M_README_IMAGES is set; otherwise just checks the renderer
        // produces valid PNGs from made-up maps.
        // A made-up upstairs flat: nine rooms, a serpentine path, the robot
        // and the dock. No real layout, no names from any home.
        var upstairs = RectMap(120, 54,
            (9, 3, 3, 34, 12), (6, 37, 3, 73, 12), (7, 76, 3, 115, 12),
            (3, 3, 15, 58, 29), (5, 61, 15, 83, 29), (4, 86, 15, 115, 29),
            (1, 3, 32, 17, 50), (2, 20, 32, 58, 50), (8, 61, 32, 83, 50));
        var upstairsInfo = new JsonObject
        {
            ["seg_inf"] = new JsonObject
            {
                ["1"] = new JsonObject { ["name"] = "Bathroom" },
                ["2"] = new JsonObject { ["name"] = "Office" },
                ["3"] = new JsonObject { ["name"] = "Family Room" },
                ["4"] = new JsonObject { ["name"] = "Closet" },
                ["5"] = new JsonObject { ["name"] = "Master Bathroom" },
                ["6"] = new JsonObject { ["name"] = "Master Bedroom" },
                ["7"] = new JsonObject { ["name"] = "Master Bedroom 2" },
                ["8"] = new JsonObject { ["name"] = "Stairs" },
                ["9"] = new JsonObject { ["name"] = "Kids Room" },
            },
            ["tr"] = SnakePath(150, 150, 5950, 2650),
        };
        var upstairsFrame = DreameMap.Decode(Blob(5, 120, 54, upstairs, upstairsInfo,
            robotX: 3000, robotY: 1600, chargerX: 150, chargerY: 150))!;
        var upstairsPng = DreameMap.Render(upstairsFrame, scale: 6, palette: DreameMap.RoomPalette(upstairsFrame));

        // A made-up downstairs flat: three stacked rooms.
        var downstairs = RectMap(80, 140,
            (1, 3, 3, 76, 45), (2, 3, 48, 76, 90), (3, 3, 93, 76, 137));
        var downstairsInfo = new JsonObject
        {
            ["seg_inf"] = new JsonObject
            {
                ["1"] = new JsonObject { ["name"] = "Living Room" },
                ["2"] = new JsonObject { ["name"] = "Dining Room" },
                ["3"] = new JsonObject { ["name"] = "Kitchen" },
            },
            ["tr"] = SnakePath(150, 150, 3850, 6850),
        };
        var downstairsFrame = DreameMap.Decode(Blob(5, 80, 140, downstairs, downstairsInfo,
            robotX: 2000, robotY: 3500, chargerX: 150, chargerY: 150))!;
        var downstairsPng = DreameMap.Render(downstairsFrame, scale: 6, palette: DreameMap.RoomPalette(downstairsFrame));

        var outDir = Environment.GetEnvironmentVariable("D2M_README_IMAGES") ?? "/tmp/opencode/readme-images";
        Directory.CreateDirectory(outDir);
        File.WriteAllBytes(Path.Combine(outDir, "map-gen2.png"), upstairsPng);
        File.WriteAllBytes(Path.Combine(outDir, "map-downstairs.png"), downstairsPng);
        Assert.True(upstairsPng.Length > 1000);
        Assert.True(downstairsPng.Length > 1000);
    }

    [Fact]
    public void BuildLastClean_carries_the_finished_run()
    {
        var json = MapData.BuildLastClean(new MapData.LastClean(
            5, 50, 8, 6, (-200, -50), "M0,0L50,50", DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddMinutes(37), 37, 12.5, [1, 2]));
        Assert.Equal("1970-01-01T00:00:00Z", json["started"]!.GetValue<string>());
        Assert.Equal("1970-01-01T00:37:00Z", json["ended"]!.GetValue<string>());
        Assert.Equal(37, json["minutes"]!.GetValue<int>());
        Assert.Equal(12.5, json["area_m2"]!.GetValue<double>());
        Assert.Equal("[1,2]", json["rooms_cleaned"]!.ToJsonString());
        Assert.Equal("M 4.0 5.0 5.0 4.0", json["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task Publisher_publishes_map_data_and_last_clean()
    {
        var dataDir = Directory.CreateTempSubdirectory("d2m-map-").FullName;
        try
        {
            var dir = UploadDir(dataDir, "AB123456", "987654321");
            Directory.CreateDirectory(dir);
            await WriteMapListAsync(dir, Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1], new JsonObject
            {
                ["seg_inf"] = new JsonObject { ["1"] = new JsonObject { ["name"] = "Living Room" } },
            }), "Home", "Living Room");

            var mqtt = new FakeMqtt();
            var publisher = new MapPublisher(mqtt, NullLogger.Instance, "dreame2mqtt", dataDir, [987654321]);
            publisher.RoomsChanged += (_, _) => true;

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var run = publisher.RunAsync(stop.Token);
            await Rig.UntilAsync(() => mqtt.Published.Any(p => p.Topic == "dreame2mqtt/987654321/map_data_attributes"), 25000);
            await stop.CancelAsync();
            await run;

            var attributes = mqtt.LastJson("dreame2mqtt/987654321/map_data_attributes");
            Assert.Equal(5, attributes["map_id"]!.GetValue<int>());
            Assert.Equal(50, attributes["grid"]!.GetValue<int>());
            Assert.Equal(8, attributes["w"]!.GetValue<int>());
            Assert.Equal(6, attributes["h"]!.GetValue<int>());
            Assert.Equal("[-100,-100]", attributes["origin_mm"]!.ToJsonString());
            var rooms = (JsonArray)attributes["rooms"]!;
            Assert.Single(rooms);
            var room = (JsonObject)rooms[0]!;
            Assert.Equal(1, room["id"]!.GetValue<int>());
            Assert.Equal("Living Room", room["name"]!.GetValue<string>());
            Assert.Equal("91,133,181", room["colour"]!.GetValue<string>());
            Assert.Equal(0.02, room["area_m2"]!.GetValue<double>()); // 8 cells at 50 mm
            Assert.Contains("M", room["d"]!.GetValue<string>());
            Assert.StartsWith("5:", mqtt.Last("dreame2mqtt/987654321/map_data"));
            // No run has ended yet: no last-clean sensor.
            Assert.DoesNotContain(mqtt.Published, p => p.Topic == "dreame2mqtt/987654321/last_clean");
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    [Fact]
    public async Task Publisher_publishes_last_clean_when_a_run_ends()
    {
        var dataDir = Directory.CreateTempSubdirectory("d2m-map-").FullName;
        try
        {
            var dir = UploadDir(dataDir, "AB123456", "987654321");
            Directory.CreateDirectory(dir);
            // Saved map: 4x2, all room 1, dock at (100, 50) mm.
            await WriteMapListAsync(dir, Blob(5, 4, 2, [1, 1, 1, 1, 1, 1, 1, 1], new JsonObject
            {
                ["seg_inf"] = new JsonObject { ["1"] = new JsonObject { ["name"] = "Living Room" } },
            }, chargerX: 100, chargerY: 50), "Home", "Living Room");

            var mqtt = new FakeMqtt();
            var publisher = new MapPublisher(mqtt, NullLogger.Instance, "dreame2mqtt", dataDir, [987654321]);
            publisher.RoomsChanged += (_, _) => true;

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var run = publisher.RunAsync(stop.Token);
            await Rig.UntilAsync(() => mqtt.Published.Any(p => p.Topic == "dreame2mqtt/987654321/map_data_attributes"), 25000);

            // The robot leaves the dock and cleans, then comes back.
            publisher.Pushed(987654321, Blob(5, 2, 1, [2, 2], type: 'P', originX: 100, originY: 50,
                robotX: 300, robotY: 50, frameId: 1, chargerX: 100, chargerY: 50,
                info: new JsonObject { ["tr"] = "M100,50L200,0" }));
            await Rig.UntilAsync(() => mqtt.Published.Any(p => p.Topic == "dreame2mqtt/987654321/map_data_attributes"
                && ((JsonObject)JsonNode.Parse(p.Payload)!).ToJsonString().Contains("\"active\":true")), 25000);
            for (var i = 0; i < 3; i++)
            {
                publisher.Pushed(987654321, Blob(5, 2, 1, [2, 2], type: 'P', originX: 100, originY: 50,
                    robotX: 100, robotY: 50, frameId: 2 + i, chargerX: 100, chargerY: 50,
                    info: new JsonObject { ["tr"] = "M300,50L-200,0" }));
                await Task.Delay(5200, stop.Token);
            }

            await Rig.UntilAsync(() => mqtt.Published.Any(p => p.Topic == "dreame2mqtt/987654321/last_clean"), 25000);
            await stop.CancelAsync();
            await run;

            var lastClean = mqtt.LastJson("dreame2mqtt/987654321/last_clean_attributes");
            Assert.Equal(5, lastClean["map_id"]!.GetValue<int>());
            Assert.Contains("M", lastClean["path"]!.GetValue<string>());
            Assert.True(lastClean["minutes"]!.GetValue<int>() >= 0);
            Assert.True(File.Exists(Path.Combine(dataDir, "map-lastclean-987654321.txt")));
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }
}
