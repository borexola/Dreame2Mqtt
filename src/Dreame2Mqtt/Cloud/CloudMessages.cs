using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Miio;

namespace Dreame2Mqtt.Cloud;

/// <summary>
/// A topic a robot publishes on: <c>/kind/did/</c>, followed by
/// <c>uid/model/region/</c> except for the heartbeat.
/// </summary>
internal sealed record CloudTopic(string Kind, string Did, string? Model, string Uid = "unknown")
{
    public static CloudTopic? Parse(string topic)
    {
        var parts = topic.Split('/');
        return parts.Length >= 3 && parts[0].Length == 0 && parts[1].Length > 0 && parts[2].Length > 0
            ? new CloudTopic(
                parts[1], parts[2],
                parts.Length > 4 ? CloudMessages.CleanModel(parts[4]) : null,
                parts.Length > 3 && parts[3].Length > 0 ? parts[3] : "unknown")
            : null;
    }
}

/// <summary>
/// The messages between a robot and Dreame's cloud, as far as they are known.
///
/// Inferred, all of it, from two projects: Dreame-local (dwyschka), which
/// recorded an L10s Ultra Gen 2 talking to the cloud, and Tasshack's
/// dreame-vacuum, which speaks the app's side. Not yet seen on the robot this
/// bridge was written for.
/// </summary>
internal static class CloudMessages
{
    public static string ControlTopic(string did) => $"/ctrl/{did}/";

    public static string ResultTopic(string did) => $"/result/{did}/";

    /// <summary>A command as the cloud sends it. The parameters of the MIoT calls carry the robot's own id.</summary>
    public static JsonObject Command(string did, long id, string method, JsonNode? parameters)
    {
        var body = parameters?.DeepClone() ?? new JsonArray();
        if (method is "get_properties" or "set_properties" or "action")
        {
            // Over miIO this field is free text that comes back in the answer; here it names the robot.
            if (body is JsonObject single)
            {
                single["did"] = did;
            }
            else if (body is JsonArray list)
            {
                foreach (var item in list.OfType<JsonObject>())
                {
                    item["did"] = did;
                }
            }
        }

        return new JsonObject
        {
            ["mid"] = id,
            ["did"] = did,
            ["id"] = id,
            ["method"] = method,
            ["from"] = "userIot",
            ["params"] = body,
        };
    }

    /// <summary>
    /// The method of a message. Most messages keep it inside <c>data</c>; the
    /// `_otc.info` report keeps it at the top level instead (live, 2026-12-27).
    /// </summary>
    public static string? MethodOf(JsonObject message) =>
        Text((message["data"] as JsonObject)?["method"]) ?? Text(message["method"]);

    /// <summary>
    /// What the cloud answers on <c>/result/</c> to the things a robot asks of
    /// it by itself, or null when there is no known answer. <paramref name="uploadBase"/>
    /// is where presigned upload URLs point; empty means there is no upload server.
    /// </summary>
    public static JsonObject? Answer(CloudTopic topic, JsonObject message, DateTimeOffset now, string uploadBase = "")
    {
        var data = message["data"] as JsonObject;
        var id = (message["id"] ?? data?["id"])?.DeepClone() ?? 0;
        var parameters = data?["params"] as JsonObject;

        switch (topic.Kind, MethodOf(message))
        {
            case ("pair", "dev_start"):
                return new JsonObject { ["id"] = id };

            case ("query", "local.query_time"):
                return new JsonObject { ["id"] = id, ["method"] = "local.time", ["params"] = now.ToUnixTimeSeconds() };

            // The robot wants to upload its map or its log and asks where to.
            case ("query", "_sync.gen_tmp_presigned_url"):
                var urls = new JsonArray();
                foreach (var index in (parameters?["indexes"] as JsonArray ?? []).Take(64))
                {
                    urls.Add(Presigned(uploadBase, $"ali_dreame/{topic.Uid}/{topic.Did}/{index}", "iot/tmp/000000", Number(index), now));
                }

                return new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["urls"] = urls } };

            // The downstairs robot asks this at every connect; the exact
            // shape of its answer is not yet known, so a presigned URL is
            // offered. The caller logs the answer once for inspection.
            case ("query", "oss_upload_url"):
                var name = Text(parameters?["name"]) ?? Text(parameters?["obj_name"]) ?? "upload.bin";
                return new JsonObject
                {
                    ["id"] = id,
                    ["result"] = new JsonObject { ["url"] = Presigned(uploadBase, $"ali_dreame/{topic.Uid}/{topic.Did}/{name}", "iot/tmp/000000", null, now) },
                };

            case ("query", "_sync.gen_presigned_url"):
                var suffix = Text(parameters?["suffix"]) ?? "upload.bin";
                var pack = $"ali_dreame/{now:yyyy}/{now:MM}/{now:dd}/{topic.Uid}/{topic.Did}_{now:HHmmss}.{suffix}";
                return new JsonObject
                {
                    ["id"] = id,
                    ["result"] = new JsonObject { [suffix] = Presigned(uploadBase, pack, "device-log/pack/000000", null, now) },
                };

            default:
                return null;
        }
    }

    /// <summary>
    /// One presigned upload URL, as the real cloud answers. The robot matches
    /// the URLs to its map files by the <c>index</c> field; without it the
    /// URLs are dropped and no upload happens (Dreame-local's finding).
    /// </summary>
    private static JsonObject Presigned(string uploadBase, string name, string prefix, long? index, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(uploadBase))
        {
            return new JsonObject { ["ok"] = false, ["obj_name"] = name };
        }

        var expires = now.AddHours(1).ToUnixTimeSeconds();
        var entry = new JsonObject
        {
            ["url"] = $"{uploadBase}/{prefix}/{name}?Expires={expires}&OSSAccessKeyId=local&Signature=local",
            ["method"] = "PUT",
            ["ok"] = true,
            ["obj_name"] = name,
            ["expires_time"] = expires,
            ["pwd"] = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
        };
        if (index is { } i)
        {
            entry["index"] = i;
        }

        return entry;
    }

    /// <summary>Adds what a message says about the robot to what is already known.</summary>
    public static RobotIdentity Learn(RobotIdentity known, CloudTopic topic, JsonObject? message)
    {
        // The model is in the topic of nearly every message, the firmware only
        // in these two: at boot, and in the report about its connection.
        var parameters = (message?["data"] as JsonObject)?["params"] as JsonObject;
        var (model, firmware, mac) = message is null ? (null, null, null) : (topic.Kind, MethodOf(message)) switch
        {
            ("pair", "dev_start") => (Text(parameters?["model"]), Text(parameters?["ver"]), Text(parameters?["mac"])),

            // Dreame-local reads the version one level further down than the
            // recorded message suggests; both places are looked at.
            (_, "_otc.info") => (
                null,
                Text(parameters?["fw_ver"]) ?? Text((parameters?["params"] as JsonObject)?["fw_ver"]),
                Text(parameters?["mac"]) ?? Text((parameters?["params"] as JsonObject)?["mac"])),
            _ => (null, null, null),
        };

        return new RobotIdentity(
            CleanModel(model) ?? topic.Model ?? known.Model,
            Short(firmware) ?? known.Firmware,
            Short(mac) ?? known.Mac);
    }

    /// <summary>A model name, or null when the text is not one. It ends up in names and on a web page.</summary>
    public static string? CleanModel(string? text) =>
        text is { Length: > 0 and <= 64 } && text.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') ? text : null;

    private static string? Short(string? text) => text is { Length: > 0 and <= 64 } ? text : null;

    public static JsonObject? Parse(ReadOnlyMemory<byte> payload)
    {
        try
        {
            return JsonNode.Parse(payload.Span) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? Text(JsonNode? node) =>
        node is JsonValue value ? value.TryGetValue<string>(out var text) ? text : value.ToJsonString() : null;

    public static long? Number(JsonNode? node) =>
        node is not JsonValue value ? null
        : value.TryGetValue<long>(out var number) ? number
        : value.TryGetValue<string>(out var text)
            && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number) ? number
        : null;
}
