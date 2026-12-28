using System.Text.Json.Nodes;

namespace Dreame2Mqtt.Miio;

/// <summary>One property in a MIoT answer. <c>Code</c> 0 means the value is valid.</summary>
public sealed record MiotValue(int Siid, int Piid, int Code, JsonNode? Value);

/// <summary>The answer to a MIoT action. <c>Code</c> 0 means the device accepted it.</summary>
public sealed record MiotActionResult(int Code, IReadOnlyList<MiotValue> Out)
{
    public bool Ok => Code == 0;
}

/// <summary>
/// MIoT over miIO: the three calls every MIoT device understands. A property is
/// addressed by service id and property id, an action by service id and action
/// id. The <c>did</c> field is free text the device echoes back.
/// </summary>
public static class Miot
{
    /// <summary>
    /// The most properties asked for in one request. A local answer has to fit
    /// in one UDP packet, and 15 is what works across Dreame firmwares.
    /// </summary>
    public const int MaxBatch = 15;

    public static async Task<IReadOnlyList<MiotValue>> GetPropertiesAsync(
        this IRobotLink client,
        IReadOnlyList<(int Siid, int Piid)> properties,
        MiioCallOptions? options,
        CancellationToken cancellationToken)
    {
        var all = new List<MiotValue>(properties.Count);
        foreach (var batch in properties.Chunk(MaxBatch))
        {
            var parameters = new JsonArray();
            foreach (var (siid, piid) in batch)
            {
                parameters.Add(new JsonObject { ["did"] = $"{siid}.{piid}", ["siid"] = siid, ["piid"] = piid });
            }

            var result = await client.SendAsync("get_properties", parameters, options, cancellationToken).ConfigureAwait(false);
            all.AddRange(ParseValues(result));
        }

        return all;
    }

    public static async Task<IReadOnlyList<MiotValue>> SetPropertiesAsync(
        this IRobotLink client,
        IReadOnlyList<(int Siid, int Piid, JsonNode? Value)> properties,
        MiioCallOptions? options,
        CancellationToken cancellationToken)
    {
        var parameters = new JsonArray();
        foreach (var (siid, piid, value) in properties)
        {
            parameters.Add(new JsonObject
            {
                ["did"] = $"{siid}.{piid}",
                ["siid"] = siid,
                ["piid"] = piid,
                ["value"] = value?.DeepClone(),
            });
        }

        var result = await client.SendAsync("set_properties", parameters, options, cancellationToken).ConfigureAwait(false);
        return ParseValues(result);
    }

    public static async Task<MiotActionResult> ActionAsync(
        this IRobotLink client,
        int siid,
        int aiid,
        IReadOnlyList<(int Piid, JsonNode? Value)>? input,
        MiioCallOptions? options,
        CancellationToken cancellationToken)
    {
        var arguments = new JsonArray();
        foreach (var (piid, value) in input ?? [])
        {
            arguments.Add(new JsonObject { ["piid"] = piid, ["value"] = value?.DeepClone() });
        }

        var parameters = new JsonObject
        {
            ["did"] = $"{siid}.{aiid}",
            ["siid"] = siid,
            ["aiid"] = aiid,
            ["in"] = arguments,
        };

        var result = await client.SendAsync("action", parameters, options, cancellationToken).ConfigureAwait(false);
        if (result is not JsonObject body)
        {
            throw new MiioException($"action {siid}.{aiid}: unexpected answer");
        }

        return new MiotActionResult(ReadInt(body["code"]) ?? -1, ParseValues(body["out"], siid));
    }

    /// <summary>Reads a list of <c>{siid, piid, code, value}</c>, as answers and pushes carry it.</summary>
    internal static List<MiotValue> ParseValues(JsonNode? result, int defaultSiid = 0)
    {
        var values = new List<MiotValue>();
        if (result is not JsonArray array)
        {
            return values;
        }

        foreach (var item in array)
        {
            if (item is not JsonObject entry)
            {
                continue;
            }

            var siid = ReadInt(entry["siid"]) ?? defaultSiid;
            var piid = ReadInt(entry["piid"]);
            if (piid is null)
            {
                continue;
            }

            // An action's out list has no code; a present value is a good one.
            var code = ReadInt(entry["code"]) ?? 0;
            values.Add(new MiotValue(siid, piid.Value, code, entry["value"]?.DeepClone()));
        }

        return values;
    }

    private static int? ReadInt(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
