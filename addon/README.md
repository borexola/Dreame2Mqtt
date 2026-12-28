# Home Assistant App: Dreame2Mqtt

Brings Dreame robot vacuums into Home Assistant through the MQTT integration, over your own network. No cloud is
involved while it runs, so the robot keeps working with its internet access blocked.

New, and not yet proven on a real robot: see
<https://github.com/borexola/Dreame2Mqtt/blob/main/docs/SUPPORT.md>.

## Before you start

A robot is reached in one of two ways, depending on the app it is paired with. This list is for a robot paired with
**Xiaomi Home**. One paired with **Dreamehome** can be used without a reset through the cloud stand-in, which needs a
DNS entry and a certificate you have to supply (tried on the owner's L10s Ultra Gen 2 since 0.3.0):
<https://github.com/borexola/Dreame2Mqtt/blob/main/docs/SETUP.md#robots-paired-with-dreamehome>

- The robot must be paired with the **Xiaomi Home** app. If it was ever paired with Dreamehome, it does not take local
  commands until it is reset to factory settings.
- You need the robot's **token**, read once from the Xiaomi cloud:
  <https://github.com/borexola/Dreame2Mqtt/blob/main/docs/SETUP.md#1-get-the-token>
- Home Assistant must be **on the same subnet as the robot**. A robot ignores requests from other subnets.
- The [MQTT integration](https://www.home-assistant.io/integrations/mqtt/) must be set up; the app will not start
  without a broker.

## Installation

1. **Settings → Apps → Install app**.
2. ⋮ menu → **Repositories** → add `https://github.com/borexola/Dreame2Mqtt`.
3. Install **Dreame2Mqtt**.
4. Configure it, then start it.

## Configuration

```yaml
offline_only: true
robots:
  - host: 192.168.1.20
    token: "0123456789abcdef0123456789abcdef"
    name: Dreame
    rooms: "1=Kitchen, 2=Living room, 3=Hall"
```

| Option | Purpose |
|---|---|
| `offline_only` | `true` means the bridge makes no cloud calls (the local cloud stand-in still serves Dreamehome robots) and disables the Dreamehome listener and map probe. The router still controls the robot's internet access. |
| `robots[].connection` | `local` (default) for a robot paired with Xiaomi Home, `cloud` for one paired with Dreamehome. |
| `robots[].host` | The robot's address. Reserve it in your router so it does not change. With `connection: cloud` it is optional, and the robot is then only let in from there. |
| `robots[].token` | The robot's 32 character token. Not used with `connection: cloud`. |
| `robots[].name` | The device name in Home Assistant. Entity ids are made from it. |
| `robots[].device_id` | The robot's device id. Required with `connection: cloud`; otherwise optional, so the bridge can find the robot again after an address change. |
| `robots[].rooms` | Optional. Room numbers and names, for cleaning by room. |
| `robots[].reset_password` | With `connection: cloud`: accept a new password from the robot at the next start, after it was reset. Turn it off again afterwards. |
| `mqtt_host` / `mqtt_port` / `mqtt_username` / `mqtt_password` | Override the broker Home Assistant already provides. |
| `poll_seconds` | Seconds between reads while the robot is idle. Default 10. |
| `subnets` | Extra subnets to search for a robot whose address changed. |
| `debug_level` | `trace`, `debug`, `info`, `warn`, `error`. |
| `http_port` | Status page port. Default 8757. Leave it at 8757 to keep the sidebar panel. |
| `cloud_certificate` / `cloud_key` | The files for `connection: cloud`. Default `/share/dreame2mqtt/certificate.pem` and `/share/dreame2mqtt/key.pem`. |
| `cloud_port` | The port those robots connect to. Default 19973, which is what they expect. |
| `cloud_listen` | `off` (default), `listen` or `read`. Anything but `off` runs no bridge and only writes to the log what robots say to the cloud stand-in. |
| `upload_port` / `upload_http_port` | Ports for map and log uploads (HTTPS 8443, HTTP 19980 by default). 0 disables a listener. The robot needs to reach them. |
| `upload_host` / `upload_scheme` | Where upload URLs point (default: the address the robot connected to) and whether they use `http` or `https`. |

Full documentation: <https://github.com/borexola/Dreame2Mqtt/blob/main/docs/SETUP.md>

## Notes

* The app uses host networking, because a robot only answers hosts on its own subnet. The cloud stand-in's port
  therefore needs no mapping.
* The status page is read-only: it shows the robot and what it reports, and cannot control it.
* There is no map and no cleaning history, with either connection:
  <https://github.com/borexola/Dreame2Mqtt/blob/main/docs/SUPPORT.md#maps>
