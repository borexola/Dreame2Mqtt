using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dreame2Mqtt.Cloud;

/// <summary>
/// Listens to what robots say to the cloud and writes it down, to find out
/// whether a robot accepts the stand-in before anything relies on it.
///
/// It sends a robot only the answers it waits for (<see cref="CloudMessages.Answer"/>),
/// on <c>/result/</c>. Nothing goes out on <c>/ctrl/</c>, where commands go,
/// unless <paramref name="read"/> is set; then one request to read a few state
/// properties does, per connection. There is no code here that sends anything else.
/// </summary>
/// <param name="console">Gets a readable line per event.</param>
/// <param name="file">Gets a JSON object per event, on a line of its own.</param>
public sealed class CloudListener(TextWriter console, TextWriter file, bool read = false, TimeSpan? readDelay = null) : ICloudBrokerHandler
{
    private const int LongText = 200;

    /// <summary>State, error, battery, charging, status, suction level, task: what to read with <c>--read</c>.</summary>
    private static readonly (int Siid, int Piid)[] ToRead = [(2, 1), (2, 2), (3, 1), (3, 2), (4, 1), (4, 4), (4, 7)];

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Lock _sync = new();
    private long _id = Random.Shared.Next(100_000, 1_000_000_000);

    public Task<string?> AuthorizeAsync(CloudLogin login, CancellationToken cancellationToken)
    {
        Write("login", login.ClientId, login.Address, new JsonObject
        {
            ["username"] = login.Username,
            ["password"] = login.Password is null ? "none" : $"{login.Password.Length} characters, not shown",
        });
        return Task.FromResult<string?>(null);
    }

    public void Connected(CloudSession session) => Write("connect", session.ClientId, session.Address, new JsonObject
    {
        ["server_name"] = session.ServerName,
        ["tls"] = session.Tls,
        ["keepalive"] = (int)session.KeepAlive.TotalSeconds,
        ["clean_session"] = session.CleanSession,
    });

    public void Disconnected(CloudSession session, string reason) =>
        Write("disconnect", session.ClientId, session.Address, new JsonObject { ["reason"] = reason });

    public void Refused(IPAddress address, string? clientId, string reason) =>
        Write("refused", clientId is null ? null : CloudService.Clean(clientId), address, new JsonObject { ["reason"] = reason + CloudService.Hint(reason) });

    public void Subscribed(CloudSession session, string filter)
    {
        Write("subscribe", session.ClientId, session.Address, new JsonObject { ["topic"] = filter });
        if (read && filter == CloudMessages.ControlTopic(session.Did))
        {
            _ = ReadOnceAsync(session);
        }
    }

    private async Task ReadOnceAsync(CloudSession session)
    {
        // The robot may still be busy starting its connection.
        await Task.Delay(readDelay ?? TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        var wanted = new JsonArray([.. ToRead.Select(p => (JsonNode)new JsonObject { ["siid"] = p.Siid, ["piid"] = p.Piid })]);
        var request = CloudMessages.Command(session.Did, Interlocked.Increment(ref _id), "get_properties", wanted);
        await SendAsync(session, CloudMessages.ControlTopic(session.Did), request, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task PublishedAsync(
        CloudSession session, string topic, int qos, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var message = CloudMessages.Parse(payload);
        var details = new JsonObject { ["topic"] = topic, ["qos"] = qos, ["size"] = payload.Length };
        if (message is not null)
        {
            details["payload"] = Presentable(message);
        }
        else if (payload.Length > 0)
        {
            details["payload_text"] = Shorten(Encoding.Latin1.GetString(payload.Span[..Math.Min(payload.Length, 1000)]), payload.Length);
        }

        Write("publish", session.ClientId, session.Address, details);

        if (message is not null && CloudTopic.Parse(topic) is { } parsed && parsed.Did == session.Did
            && CloudMessages.Answer(parsed, message, DateTimeOffset.UtcNow) is { } answer)
        {
            await SendAsync(session, CloudMessages.ResultTopic(session.Did), answer, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendAsync(CloudSession session, string topic, JsonObject message, CancellationToken cancellationToken)
    {
        var sent = await session.SendAsync(topic, message.ToJsonString(), 1, cancellationToken).ConfigureAwait(false);
        Write(sent ? "sent" : "not sent", session.ClientId, session.Address, new JsonObject { ["topic"] = topic, ["payload"] = Presentable(message) });
    }

    /// <summary>A copy to write down: long texts, such as map frames, cut short, and secrets left out.</summary>
    internal static JsonNode? Presentable(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject map:
                var copy = new JsonObject();
                foreach (var (key, value) in map)
                {
                    copy[key] = IsSecret(key) ? "REDACTED" : Presentable(value);
                }

                return copy;

            case JsonArray list:
                return new JsonArray([.. list.Select(Presentable)]);

            case JsonValue value when value.TryGetValue<string>(out var text):
                return Shorten(text, text.Length);

            default:
                return node?.DeepClone();
        }
    }

    private static bool IsSecret(string key) =>
        key.Contains("token", StringComparison.OrdinalIgnoreCase)
        || key.Contains("passw", StringComparison.OrdinalIgnoreCase)
        || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || key.ToLowerInvariant() is "pwd" or "psk" or "key";

    private static string Shorten(string text, int length) =>
        text.Length > LongText ? $"{text[..60]}… ({length} characters)" : text;

    private void Write(string happened, string? clientId, IPAddress address, JsonObject details)
    {
        var now = DateTimeOffset.UtcNow;
        var text = string.Join(' ', details.Select(pair => $"{pair.Key}={pair.Value?.ToJsonString(Readable) ?? "null"}"));
        var line = new JsonObject
        {
            ["time"] = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["event"] = happened,
            ["client"] = clientId,
            ["address"] = address.ToString(),
        };
        foreach (var (key, value) in details)
        {
            line[key] = value?.DeepClone();
        }

        lock (_sync)
        {
            console.WriteLine($"{now:HH:mm:ss} {address} {clientId ?? "-"} {happened} {(text.Length > 600 ? text[..600] + "…" : text)}");
            console.Flush();
            file.WriteLine(line.ToJsonString(Readable));
            file.Flush();
        }
    }
}
