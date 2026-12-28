using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Dreame2Mqtt.Miio;

/// <summary>
/// A pretend Dreame robot, without the way it is reached: it answers
/// <c>miIO.info</c> and the three MIoT calls from a table of properties, and
/// changes its state when told to start, pause, stop or go home.
///
/// It exists so the bridge can be tested, and tried against a real broker and
/// Home Assistant, without a robot. Its properties are the ones a DreameBot
/// L10s Ultra (dreame.vacuum.r2228o) reports. It is not a model of the robot's
/// behaviour: an action is accepted and the state flips, nothing more.
/// </summary>
/// <param name="token">What <c>miIO.info</c> gives away as the robot's token.</param>
public abstract class SimulatedRobot(uint deviceId, string token)
{
    public uint DeviceId { get; } = deviceId;

    public string Model { get; set; } = "dreame.vacuum.r2228o";

    public string Firmware { get; set; } = "4.3.9_3407";

    /// <summary>
    /// The Gen 2 shape Dreame-local's testbed reports: a newer firmware, a
    /// do-not-disturb task list (5.4) alongside 5.1–5.3, 4.50 switch settings
    /// with CleanGenius, and the dock's supplies as named states. No
    /// <c>miIO.info</c> answer, as cloud robots do not give one.
    /// </summary>
    public void AsGen2()
    {
        Model = "dreame.vacuum.r2469a";
        Firmware = "4.3.9_1642";
        NoInfo = true;
        Properties.Clear();
        foreach (var (key, value) in Gen2())
        {
            Properties[key] = value;
        }
    }

    private static Dictionary<(int, int), JsonNode?> Gen2() => new()
    {
        [(2, 1)] = 3, [(2, 2)] = 68, [(3, 1)] = 100, [(3, 2)] = 2,
        [(4, 1)] = 1, [(4, 2)] = 0, [(4, 3)] = 0, [(4, 4)] = 3, [(4, 5)] = 2, [(4, 6)] = 1, [(4, 7)] = 11,
        [(4, 11)] = 1, [(4, 12)] = 1, [(4, 14)] = "R2469A000000000000000", [(4, 16)] = 0, [(4, 17)] = 0,
        [(4, 18)] = "68", [(4, 19)] = "1", [(4, 20)] = 0, [(4, 21)] = 1, [(4, 22)] = 30, [(4, 23)] = 201728,
        [(4, 25)] = 0, [(4, 26)] = 0, [(4, 27)] = 0, [(4, 28)] = 2, [(4, 29)] = 0, [(4, 30)] = 0,
        [(4, 33)] = 1, [(4, 34)] = 1, [(4, 35)] = 101, [(4, 36)] = 2, [(4, 37)] = 1, [(4, 40)] = 2, [(4, 41)] = 0,
        [(4, 50)] = "[{\"k\":\"SmartHost\",\"v\":1},{\"k\":\"AI\",\"v\":1}]",
        [(5, 1)] = true, [(5, 2)] = "22:00", [(5, 3)] = "08:00",
        [(5, 4)] = "[{\"id\":1,\"wk\":127,\"ss\":0,\"en\":true,\"st\":\"22:00\",\"et\":\"08:00\"}]",
        [(6, 7)] = 0, [(6, 8)] = "",
        [(7, 1)] = 90, [(7, 2)] = "EN", [(7, 3)] = "",
        [(8, 1)] = "Etc/UTC", [(8, 2)] = "",
        [(9, 1)] = 223, [(9, 2)] = 74, [(10, 1)] = 123, [(10, 2)] = 61, [(11, 1)] = 49, [(11, 2)] = 73,
        [(12, 1)] = 1700000000, [(12, 2)] = 5400, [(12, 3)] = 130, [(12, 4)] = 4200,
        [(15, 1)] = 1, [(15, 2)] = 1, [(15, 3)] = 0, [(15, 5)] = 0,
        [(16, 1)] = 80, [(16, 2)] = 24,
        [(18, 1)] = 6, [(18, 2)] = 4, [(19, 1)] = 300, [(19, 2)] = 83,
        [(27, 1)] = 0, [(27, 2)] = 0, [(27, 3)] = 0, [(27, 4)] = 0,
    };

    /// <summary>The robot's properties. Tests change them to stage a situation.</summary>
    public ConcurrentDictionary<(int Siid, int Piid), JsonNode?> Properties { get; } = new(L10sUltra());

    /// <summary>Every request received, oldest first.</summary>
    public ConcurrentQueue<JsonObject> Requests { get; } = new();

    /// <summary>When true nothing is answered at all, as if the robot were switched off.</summary>
    public bool Silent { get; set; }

    /// <summary>
    /// A property this robot chokes on: a <c>get_properties</c> that includes it is
    /// answered with an error for the whole batch, as some firmware does.
    /// </summary>
    public (int Siid, int Piid)? PoisonProperty { get; set; }

    /// <summary>
    /// Says for each <c>get_properties</c>, by its number (1 is the first), whether to
    /// answer it with an error: a robot whose main program is not ready.
    /// </summary>
    public Func<int, bool>? BusyOn { get; set; }

    /// <summary>Leaves <c>miIO.info</c> unanswered, as some robots do while they have no internet.</summary>
    public bool NoInfo { get; set; }

    /// <summary>The code to answer the next actions with. 0 accepts them.</summary>
    public int ActionCode { get; set; }

    public IEnumerable<JsonObject> RequestsOf(string method) =>
        Requests.Where(r => r["method"]?.ToString() == method);

    /// <summary>Changes a property the way the robot itself does, so that <see cref="Changed"/> tells of it.</summary>
    public void Set(int siid, int piid, JsonNode? value)
    {
        var known = Properties.TryGetValue((siid, piid), out var old);
        Properties[(siid, piid)] = value;
        if (!known || !JsonNode.DeepEquals(old, value))
        {
            Changed?.Invoke(siid, piid, value);
        }
    }

    /// <summary>A property got another value through <see cref="Set"/>, a request or an action.</summary>
    public event Action<int, int, JsonNode?>? Changed;

    /// <summary>Carries out one request and returns the whole answer, <c>id</c> included.</summary>
    protected JsonObject Answer(JsonObject request, long id)
    {
        var response = new JsonObject { ["id"] = id };
        switch (request["method"]?.ToString())
        {
            case "miIO.info":
                response["result"] = new JsonObject
                {
                    ["model"] = Model,
                    ["fw_ver"] = Firmware,
                    ["hw_ver"] = "Linux",
                    ["mac"] = "AA:BB:CC:00:00:01",
                    ["ap"] = new JsonObject { ["ssid"] = "simulated", ["rssi"] = -48 },

                    // Some miIO devices report their own token here. The bridge
                    // must never pass it on, so the pretend robot does it too.
                    ["token"] = token,
                };
                break;

            case "get_properties" when BusyOn is { } busy && busy(RequestsOf("get_properties").Count()):
                response["error"] = new JsonObject { ["code"] = -9999, ["message"] = "user ack timeout" };
                break;

            case "get_properties" when PoisonProperty is { } poison
                && (request["params"] as JsonArray ?? []).OfType<JsonObject>().Any(
                    item => item["siid"]?.GetValue<int>() == poison.Siid && item["piid"]?.GetValue<int>() == poison.Piid):
                response["error"] = new JsonObject { ["code"] = -9999, ["message"] = "user ack timeout" };
                break;

            case "get_properties":
                var values = new JsonArray();
                foreach (var item in (request["params"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var key = (item["siid"]!.GetValue<int>(), item["piid"]!.GetValue<int>());
                    var answer = new JsonObject { ["did"] = item["did"]?.DeepClone(), ["siid"] = key.Item1, ["piid"] = key.Item2 };
                    if (Properties.TryGetValue(key, out var value))
                    {
                        answer["code"] = 0;
                        answer["value"] = value?.DeepClone();
                    }
                    else
                    {
                        answer["code"] = -1;
                    }

                    values.Add(answer);
                }

                response["result"] = values;
                break;

            case "set_properties":
                var results = new JsonArray();
                foreach (var item in (request["params"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var key = (item["siid"]!.GetValue<int>(), item["piid"]!.GetValue<int>());
                    var known = Properties.ContainsKey(key);
                    if (known)
                    {
                        Set(key.Item1, key.Item2, item["value"]?.DeepClone());
                    }

                    results.Add(new JsonObject
                    {
                        ["did"] = item["did"]?.DeepClone(),
                        ["siid"] = key.Item1,
                        ["piid"] = key.Item2,
                        ["code"] = known ? 0 : -4003,
                    });
                }

                response["result"] = results;
                break;

            case "action":
                var call = request["params"] as JsonObject ?? [];
                var siid = call["siid"]?.GetValue<int>() ?? 0;
                var aiid = call["aiid"]?.GetValue<int>() ?? 0;
                if (ActionCode == 0)
                {
                    Act(siid, aiid);
                }

                response["result"] = new JsonObject
                {
                    ["did"] = call["did"]?.DeepClone(),
                    ["siid"] = siid,
                    ["aiid"] = aiid,
                    ["code"] = ActionCode,
                    ["out"] = siid == 6 && aiid == 1
                        ? new JsonArray(
                            new JsonObject { ["piid"] = 1, ["value"] = "" },
                            new JsonObject { ["piid"] = 3, ["value"] = "0/0/1" },
                            new JsonObject { ["piid"] = 5, ["value"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) })
                        : new JsonArray(),
                };
                break;

            default:
                response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found." };
                break;
        }

        return response;
    }

    /// <summary>The visible effect of the main actions: state (2.1), status (4.1), task (4.7), charging (3.2).</summary>
    private void Act(int siid, int aiid)
    {
        switch (siid, aiid)
        {
            case (2, 1) or (4, 1):
                Set(2, 1, 12);
                Set(4, 1, 2);
                Set(4, 7, 1);
                Set(3, 2, 2);
                break;
            case (2, 2):
                Set(2, 1, 3);
                Set(4, 1, 1);
                Set(4, 7, 6);
                break;
            case (4, 2):
                Set(2, 1, 2);
                Set(4, 1, 0);
                Set(4, 7, 0);
                break;
            case (3, 1):
                Set(2, 1, 6);
                Set(4, 1, 6);
                Set(4, 7, 0);
                Set(3, 2, 1);
                break;
        }
    }

    /// <summary>
    /// The readable properties of dreame.vacuum.r2228o, firmware 4.3.9_3407,
    /// from the model's MIoT specification, with values of the kind such a
    /// robot reports through the cloud: paused on its way to the dock, with
    /// the "remove the mop pads" warning. Not read from a robot directly.
    /// </summary>
    private static Dictionary<(int, int), JsonNode?> L10sUltra() => new()
    {
        [(2, 1)] = 3, [(2, 2)] = 68, [(3, 1)] = 100, [(3, 2)] = 2,
        [(4, 1)] = 1, [(4, 2)] = 0, [(4, 3)] = 0, [(4, 4)] = 3, [(4, 5)] = 2, [(4, 6)] = 1, [(4, 7)] = 11,
        [(4, 11)] = 1, [(4, 12)] = 1, [(4, 14)] = "R2228O000000000000000", [(4, 16)] = 0, [(4, 17)] = 0,
        [(4, 18)] = "68", [(4, 19)] = "1", [(4, 20)] = 0, [(4, 21)] = 1, [(4, 22)] = 30, [(4, 23)] = 201728,
        [(4, 25)] = 0, [(4, 26)] = 0, [(4, 27)] = 0, [(4, 28)] = 2, [(4, 29)] = 0, [(4, 30)] = 0,
        [(4, 33)] = 1, [(4, 34)] = 1, [(4, 35)] = 101, [(4, 36)] = 2, [(4, 37)] = 1, [(4, 40)] = 2, [(4, 41)] = 0,
        [(5, 1)] = true, [(5, 2)] = "22:00", [(5, 3)] = "08:00",
        [(6, 7)] = 0, [(6, 8)] = "",
        [(7, 1)] = 90, [(7, 2)] = "EN", [(7, 3)] = "",
        [(8, 1)] = "Etc/UTC", [(8, 2)] = "",
        [(9, 1)] = 223, [(9, 2)] = 74, [(10, 1)] = 123, [(10, 2)] = 61, [(11, 1)] = 49, [(11, 2)] = 73,
        [(12, 1)] = 1700000000, [(12, 2)] = 5400, [(12, 3)] = 130, [(12, 4)] = 4200,
        [(15, 1)] = 1, [(15, 2)] = 1, [(15, 3)] = 0, [(15, 5)] = 0,
        [(16, 1)] = 80, [(16, 2)] = 24,
        [(18, 1)] = 6, [(18, 2)] = 4, [(19, 1)] = 300, [(19, 2)] = 83,
    };
}
