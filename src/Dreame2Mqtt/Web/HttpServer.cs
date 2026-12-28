using System.Globalization;
using System.Text.Json.Nodes;
using Dreame2Mqtt.Cloud;
using Dreame2Mqtt.Core;
using Dreame2Mqtt.Dreame;
using Dreame2Mqtt.Hass;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Web;

/// <summary>
/// A small status page and JSON API. Read only on purpose: with host
/// networking the port is open to the whole LAN without a login, so nothing
/// here can move the robot or change a setting. Control goes through MQTT,
/// which has the broker's login in front of it. The token is never served.
/// </summary>
public sealed class HttpServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private HttpServer(WebApplication app) => _app = app;

    public static async Task<HttpServer> StartAsync(
        int port, IReadOnlyList<DreameRobot> robots, IMqttLink mqtt, ILoggerFactory loggers, CloudService? cloud = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(loggers);
        builder.WebHost.UseUrls(string.Create(CultureInfo.InvariantCulture, $"http://0.0.0.0:{port}"));

        var app = builder.Build();

        app.MapGet("/api/health", () =>
        {
            var body = new JsonObject
            {
                ["status"] = mqtt.IsConnected ? "ok" : "degraded",
                ["version"] = AppVersion.Current,
                ["mqtt"] = mqtt.IsConnected,
                ["robots"] = robots.Count,
                ["robots_online"] = robots.Count(r => r.Online),
            };
            return Results.Text(body.ToJsonString(), "application/json", statusCode: mqtt.IsConnected ? 200 : 503);
        });

        app.MapGet("/api/robots", () =>
            Results.Text(new JsonArray([.. robots.Select(Describe)]).ToJsonString(), "application/json"));

        // The cloud stand-in: whether it runs, and robots that connect without being configured.
        app.MapGet("/api/cloud", () => Results.Text(
            (cloud?.Describe() ?? new JsonObject { ["enabled"] = false, ["unknown_robots"] = new JsonArray() }).ToJsonString(), "application/json"));

        app.MapGet("/", () => Results.Text(Page, "text/html; charset=utf-8"));

        await app.StartAsync().ConfigureAwait(false);
        loggers.CreateLogger("http").LogInformation("Status page on port {Port}", port);
        return new HttpServer(app);
    }

    /// <summary>One robot as JSON: who it is, whether it answers, and every value it reported.</summary>
    public static JsonNode Describe(DreameRobot robot)
    {
        var snapshot = robot.Snapshot;
        var properties = new JsonObject();
        foreach (var ((siid, piid), value) in snapshot.Values.OrderBy(pair => pair.Key.Siid).ThenBy(pair => pair.Key.Piid))
        {
            var key = DreameCatalog.Find(siid, piid)?.Key ?? $"{siid}.{piid}";
            properties[key] = new JsonObject
            {
                ["id"] = $"{siid}.{piid}",
                ["value"] = value?.DeepClone(),
            };
        }

        return new JsonObject
        {
            ["name"] = HassBridge.DeviceName(robot),
            ["host"] = robot.Address.ToString(),
            ["online"] = robot.Online,
            ["last_seen"] = robot.LastSeen?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["last_error"] = robot.LastError,
            ["connection"] = robot.Config.Connection == RobotConnection.Cloud ? "cloud" : "local",
            ["connected_since"] = robot.ConnectedSince?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["last_push"] = robot.LastPush?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["device_id"] = robot.Info?.DeviceId,
            ["model"] = robot.Info?.Model,
            ["firmware"] = robot.Info?.Firmware,
            ["mac"] = robot.Info?.Mac,
            ["state"] = snapshot.Values.Count > 0 ? HassBridge.BuildState(robot, snapshot) : null,
            ["properties"] = properties,
        };
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _app.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Slow clients do not hold up the shutdown.
        }

        await _app.DisposeAsync().ConfigureAwait(false);
    }

    // Relative URLs throughout, so the page also works behind Home Assistant's ingress path.
    private const string Page = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Dreame2Mqtt</title>
        <style>
          :root { color-scheme: light dark; --line: #8884; --muted: #888; --ok: #2e9e5b; --bad: #d64545; }
          body { font: 15px/1.45 system-ui, sans-serif; margin: 0; padding: 20px; max-width: 980px; margin-inline: auto; }
          h1 { font-size: 20px; margin: 0 0 4px; }
          .sub { color: var(--muted); margin-bottom: 20px; }
          .robot { border: 1px solid var(--line); border-radius: 10px; padding: 16px; margin-bottom: 16px; }
          .head { display: flex; flex-wrap: wrap; gap: 10px; align-items: baseline; }
          .head h2 { font-size: 17px; margin: 0; }
          .pill { font-size: 12px; padding: 2px 9px; border-radius: 99px; color: #fff; background: var(--ok); }
          .pill.off { background: var(--bad); }
          .meta { color: var(--muted); font-size: 13px; }
          .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(190px, 1fr)); gap: 8px 16px; margin-top: 12px; }
          .grid div { overflow-wrap: anywhere; }
          .grid span { display: block; color: var(--muted); font-size: 12px; }
          .error { color: var(--bad); margin-top: 8px; }
          details { margin-top: 12px; }
          summary { cursor: pointer; color: var(--muted); }
          table { border-collapse: collapse; width: 100%; font-size: 13px; margin-top: 8px; }
          td { border-top: 1px solid var(--line); padding: 3px 6px; vertical-align: top; overflow-wrap: anywhere; }
          td:first-child { white-space: nowrap; color: var(--muted); }
        </style>
        </head>
        <body>
        <h1>Dreame2Mqtt</h1>
        <div class="sub" id="sub">Loading…</div>
        <div id="robots"></div>
        <div id="cloud"></div>
        <script>
        const text = (value) => value === null || value === undefined ? '–' : String(value).replaceAll('_', ' ');
        const esc = (value) => String(value).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
        async function load() {
          try {
            const [health, robots, cloud] = await Promise.all([
              fetch('api/health').then((r) => r.json()),
              fetch('api/robots').then((r) => r.json()),
              fetch('api/cloud').then((r) => r.json()),
            ]);
            document.getElementById('sub').textContent =
              `Version ${health.version} · MQTT ${health.mqtt ? 'connected' : 'not connected'} · local network only, read-only page`;
            document.getElementById('robots').innerHTML = robots.map((robot) => {
              const state = robot.state || {};
              const cells = Object.entries(state)
                .filter(([key, value]) => key !== 'segments' && typeof value !== 'object')
                .map(([key, value]) => `<div><span>${esc(text(key))}</span>${esc(text(value))}</div>`).join('');
              const rows = Object.entries(robot.properties || {})
                .map(([key, p]) => `<tr><td>${esc(p.id)}</td><td>${esc(key)}</td><td>${esc(JSON.stringify(p.value))}</td></tr>`).join('');
              return `<div class="robot">
                <div class="head"><h2>${esc(robot.name)}</h2>
                  <span class="pill ${robot.online ? '' : 'off'}">${robot.online ? 'reachable' : 'not reachable'}</span>
                  <span class="meta">${robot.connection === 'cloud'
                    ? 'cloud stand-in · ' + (robot.connected_since ? 'connected since ' + esc(robot.connected_since) : 'not connected') + ' · last report ' + esc(text(robot.last_push))
                    : 'local (miIO)'} · ${esc(text(robot.model))} · firmware ${esc(text(robot.firmware))} · ${esc(robot.host)} · last answer ${esc(text(robot.last_seen))}</span>
                </div>
                ${robot.last_error ? `<div class="error">${esc(robot.last_error)}</div>` : ''}
                <div class="grid">${cells}</div>
                <details><summary>All ${Object.keys(robot.properties || {}).length} properties the robot reports</summary><table>${rows}</table></details>
              </div>`;
            }).join('') || '<p>No robot is configured.</p>';
            document.getElementById('cloud').innerHTML =
              (cloud.problem ? `<div class="robot"><b>The cloud stand-in is not running</b><div class="error">${esc(cloud.problem)}</div></div>` : '') +
              cloud.unknown_robots.map((robot) => `<div class="robot">
                <div class="head"><h2>Not configured: ${esc(text(robot.model))}</h2>
                  <span class="pill ${robot.connected ? '' : 'off'}">${robot.connected ? 'connected' : 'not connected'}</span>
                  <span class="meta">device id ${esc(robot.device_id)} · firmware ${esc(text(robot.firmware))} · ${esc(robot.host)} · last heard ${esc(robot.last_seen)}</span>
                </div>
                ${robot.settings ? `<div>To use this robot, add it to the settings under <code>robots</code>:</div><pre>${esc(robot.settings)}</pre>`
                  : '<div>This bridge cannot use it yet: its device id is not of the expected kind.</div>'}
              </div>`).join('');
          } catch (error) {
            document.getElementById('sub').textContent = 'The bridge is not answering: ' + error;
          }
        }
        load();
        setInterval(load, 5000);
        </script>
        </body>
        </html>
        """;
}
