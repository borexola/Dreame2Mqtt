# Setting up

Which way depends on the app the robot is paired with:

- **Xiaomi Home (Mi Home)**: the robot takes requests on the local network. Follow the steps below.
- **Dreamehome**: the robot takes no local requests. Without a reset it can only be used through the cloud stand-in:
  read [Robots paired with Dreamehome](#robots-paired-with-dreamehome), then steps 4 and 5.

One bridge can have robots of both kinds.

1. [Get the token](#1-get-the-token)
2. [Give the robot a fixed address](#2-give-the-robot-a-fixed-address)
3. [Check that the robot answers](#3-check-that-the-robot-answers)
4. [Install the bridge](#4-install-the-bridge)
5. [Rooms](#5-rooms)
6. [Blocking the robot's internet access](#6-blocking-the-robots-internet-access)
7. [Robots paired with Dreamehome](#robots-paired-with-dreamehome)
8. [Settings reference](#settings-reference)
9. [When it does not work](#when-it-does-not-work)

## 1. Get the token

If the robot is currently paired with Dreamehome, first check that Xiaomi Home offers your model in your region.
Factory reset the robot, then pair it with Xiaomi Home on 2.4 GHz Wi-Fi. A reset erases its maps, settings and
history. Keep internet access available for pairing and retrieving the new token. If you want to clean by room,
recreate the map and note the room numbers before disconnecting the robot from the internet.

Every Xiaomi-protocol device has a token: 16 bytes, written as 32 hexadecimal characters. The robot makes it up when it
is paired with the Xiaomi Home app and reports it to Xiaomi's cloud. Every local request is encrypted with it. The
robot does not reveal it on the network once it is set up, so it has to be read from the cloud **once**.

Ways to read it, any one of which is enough:

- **Xiaomi Cloud Tokens Extractor** ([PiotrMachowski/Xiaomi-cloud-tokens-extractor](https://github.com/PiotrMachowski/Xiaomi-cloud-tokens-extractor)):
  run it on any computer, log in with your Xiaomi account, and it lists each device with its address and token.
- **If Home Assistant already has the robot through the Xiaomi Miot integration** (`hass-xiaomi-miot`): Developer
  tools → Actions → `xiaomi_miot.get_token`, with part of the robot's name. The token is in the answer.

The token stays the same until the robot is paired again (for example after resetting its Wi-Fi). If you pair it
again, read the new token and put it in the settings.

Treat the token like a password. Do not post it in an issue or a forum.

## 2. Give the robot a fixed address

In your router, reserve the robot's address (a static DHCP lease) so it does not change.

If you would rather not, give the bridge the robot's `device_id` (step 3 shows it). The bridge then looks for the
robot on the network whenever it stops answering at its last address.

## 3. Check that the robot answers

**The host that runs the bridge must be on the robot's own subnet.** The robot drops requests that come from another
subnet, even when your router passes them. A host with a second network interface on the robot's network counts.

From such a host:

```bash
docker run --rm --network host ghcr.io/borexola/dreame2mqtt discover
```

```text
Asked 258 addresses, 1 miIO device(s) answered.
  192.168.1.20     device id 412345678
```

Other Xiaomi devices answer too. To see which is the robot, and what it can do:

```bash
docker run --rm --network host -e DREAME_TOKEN=<token> ghcr.io/borexola/dreame2mqtt probe --host 192.168.1.20
```

This reads only; the robot does not move. It prints the model, the firmware and every property the robot has.

If `discover` finds nothing, see [When it does not work](#when-it-does-not-work).

## 4. Install the bridge

### Home Assistant app

The [MQTT integration](https://www.home-assistant.io/integrations/mqtt/) and a broker (the Mosquitto app) must be
set up first.

1. **Settings → Apps → Install app → ⋮ → Repositories**, add `https://github.com/borexola/Dreame2Mqtt`.
2. Install **Dreame2Mqtt**.
3. On the **Configuration** tab, add the robot:

   ```yaml
   offline_only: true
   robots:
     - host: 192.168.1.20
       token: "0123456789abcdef0123456789abcdef"
       name: Dreame
       device_id: 412345678          # optional
       rooms: "1=Kitchen, 2=Living room, 3=Hall"   # optional, see step 5
   ```

4. Start the app and look at its **Log** tab. It should say that the robot is reachable, with its model.

The robot appears under **Settings → Devices & services → MQTT**. The app's status page is in the sidebar.

The app uses the broker Home Assistant provides. Set `mqtt_host` and the other `mqtt_` options only to use another
broker.

### Docker

```bash
cp .env.example .env     # fill in DREAME_HOST, DREAME_TOKEN and DREAME_MQTT_HOST
docker compose up -d
docker compose logs -f
```

Host networking is required, and the host must be on the robot's subnet.

## 5. Rooms

The robot knows its rooms by number, and it keeps their names and the map in the cloud. Over the local network it
cannot be asked for the list. So that rooms can be cleaned by name, tell the bridge once which number is which room:

```yaml
rooms: "1=Kitchen, 2=Living room, 3=Hall"
```

To find the numbers:

- If the robot is still in Home Assistant through a cloud integration, its map or room entities show the room numbers.
- Otherwise try them: send the robot to room 1 and see where it goes.

  ```yaml
  action: vacuum.send_command
  target:
    entity_id: vacuum.dreame
  data:
    command: clean_rooms
    params:
      rooms: [1]
  ```

  Numbers start at 1 and usually follow the order in which the robot split the map. Stop the robot with the vacuum
  card once you have seen where it heads.

Room numbers change when the robot makes a new map, or when rooms are merged or split in the Xiaomi Home app.

Without `rooms` everything else works; rooms can still be cleaned by number with `clean_rooms`.

## 6. Blocking the robot's internet access

For robots you want kept off the internet, set `offline_only: true` in the app (or `DREAME_OFFLINE_ONLY=true` in
Docker). The bridge then makes no cloud calls and the `cloud-listen` and `map-probe` commands are disabled. A
Dreamehome robot works too: the cloud stand-in is local. Use a local MQTT broker such as the Mosquitto app. This
setting does not change the robot's network access.

Confirm the app shows the robot online before cutting off internet access. If the robot reports its firmware,
the bridge remembers it across restarts. A robot may still answer ordinary local requests without reporting its
firmware; wash, dry and drain commands are unavailable until the bridge knows which dock commands the firmware uses.

To cut the robot off, add a rule in your router's firewall that **rejects** traffic from the robot's address to
anything outside your network, and leave traffic inside your network alone. Use *reject*, not *drop* or *block*:
a robot whose requests vanish without an answer may hang while it waits, and then stop answering locally.

What to expect, so that it does not surprise you:

- The Xiaomi Home app shows the robot as offline and cannot control it. Maps, cleaning history, schedules edited in
  the app, voice packs and firmware updates stop.
- Schedules already stored on the robot may keep running. Not verified.
- The robot sets its clock from the internet. Without it the clock may drift, which matters for do-not-disturb hours.
  Not verified.
- Some Xiaomi-protocol devices restart their Wi-Fi from time to time when they cannot reach the cloud. Whether Dreame
  robots do is not verified. If the robot keeps dropping off the network, that is the first thing to suspect; the
  bridge marks it unavailable and picks it up again by itself.

After applying the rule, confirm the status page and Home Assistant still get fresh state and battery readings.
Restart the bridge while the rule is active and confirm it reconnects. Watch for network dropouts before relying
on it.

## Robots paired with Dreamehome

> **Not yet tried on a real robot by this project.** It is built from what another project recorded on an L10s Ultra
> Gen 2 (`dreame.vacuum.r2469a`) and tested against a pretend robot. Whether your robot and firmware accept it is what
> the first try below finds out. [SUPPORT.md](SUPPORT.md#how-sure) says what is known and from where.

### What the cloud stand-in is

A robot paired with Dreamehome ignores requests on the local network. It keeps one connection open to Dreame's cloud
instead, reports its state there and takes its commands from there. With `connection: cloud` the bridge plays the part
of that cloud on your own network: your router tells the robot that the cloud's name is at Home Assistant's address,
the robot connects there, and the bridge talks to it.

The robot is not changed, its maps stay on it, and nothing is reset. No cloud takes part in controlling it.

What it costs, so that it does not surprise you:

- **The Dreamehome app shows the robot as offline** and cannot control it for as long as this is in use.
- **Firmware updates through the app stop.** So do edited schedules, voice packs and anything else from the app.
- There is **no room list and no cleaning history** yet. The robot uploads its map to the bridge's own file server
  (ports 8443 HTTPS and 19980 HTTP, under `data/uploads/`); drawing it in Home Assistant is still to come.
- The bridge only takes the place of the one server the robot gets its commands from. The robot may still contact
  other Dreame servers unless you block its internet access.

### What you need

1. **A DNS entry in your router** (or in the DNS server your robot uses, such as AdGuard Home or Pi-hole) that you can
   point at Home Assistant.
2. **A certificate and key that the robot trusts.** The robot only accepts a server whose certificate was signed by
   Dreame. Such a certificate, with its key, is inside the Dreamehome app's package. It is Dreame's, so this project
   does not include it, cannot give it to you, and does not explain how to get it out. Whether you may use it is for
   you to judge. What is needed are two text files:

   | File | Content |
   |---|---|
   | `certificate.pem` | Two certificates in PEM form (`-----BEGIN CERTIFICATE-----`): the one for `CN=client`, and the intermediate that signed it |
   | `key.pem` | The RSA key of the first one, without a password (`-----BEGIN RSA PRIVATE KEY-----` or `-----BEGIN PRIVATE KEY-----`) |

3. **Port 19973 on the bridge's host**, reachable from the robot. The Home Assistant app uses host networking, so there
   is no port to map. Unlike with a local connection, the robot may be on another subnet, if your router lets it
   through to this port.

### Set it up

1. Put the two files in the folder `dreame2mqtt` of Home Assistant's `share` folder, so that they are
   `/share/dreame2mqtt/certificate.pem` and `/share/dreame2mqtt/key.pem`. The app can read that folder and not write
   to it. In Docker, mount a folder to `/share/dreame2mqtt`; the user in the container (id 1654) must be able to read
   the files.
2. **Try it without driving the robot.** Set `cloud_listen: listen` and start the app. It then runs no bridge: it only
   waits for robots, gives them the answers they wait for, and writes what they say to the log. It sends no command.
   (With `read` instead of `listen` it also asks each robot once for its state and battery.) Robots with a local
   connection are not available while this is on.
3. **Find the name.** Look in your router's DNS log for the name the robot looks up. It looks like
   `10000.mt.<region>.iot.dreame.tech`, with `eu`, `us`, `cn` or another region.
4. **Add a DNS entry** for exactly that name, with the address of Home Assistant. Do not redirect all of `dreame.tech`:
   the other names are different servers.
5. Restart the robot, or wait until it connects again. The log should show `connect`, then `subscribe`, then `publish`
   with a `dev_start` message that contains the model. If it shows `refused` with a TLS failure, the robot did not
   accept the certificate; see [When it does not work](#when-it-does-not-work).
6. Take `cloud_listen` out again and add the robot. Its device id is the number in the log's `device_<number>`:

   ```yaml
   robots:
     - connection: cloud
       device_id: 412345678
       name: Upstairs
   ```

   A robot that connects without being in the settings is also listed on the status page, with its model and the lines
   to add. It gets no entities and no commands until you add them.

What the log shows in this mode includes your Dreame user id, and may include the name of your Wi-Fi. Passwords and
tokens are left out. Look it over before you post it anywhere.

From a computer instead of the app, this is `dreame2mqtt cloud-listen --certificate <file> --key <file>`, with the DNS
entry pointing at that computer. It also writes everything to `cloud-listen.jsonl`.

### Who can connect

The bridge lets in only clients that log in as a robot. For each robot in your settings it remembers a fingerprint of
the password the robot first logged in with, and afterwards refuses any other. If the robot was reset or paired again
it may have a new password, which the log then says; set `reset_password: true` for that robot, restart the app, and
take the setting out again. If you also give the robot's address as `host`, it is only let in from there.

### Undo it

Remove the DNS entry and restart the robot. It connects to Dreame's cloud again and shows up in the Dreamehome app. Then
remove the robot from the settings.

## Settings reference

App options and the matching environment variables for Docker. Environment variables win when both are set.

| App option | Environment variable | Meaning |
|---|---|---|
| `offline_only` | `DREAME_OFFLINE_ONLY` | `true` means the bridge makes no cloud calls (the local cloud stand-in still serves Dreamehome robots) and disables `cloud-listen` and `map-probe`. Default `false` for compatibility. It does not restrict the robot's internet access. |
| `robots[].connection` | `DREAME_CONNECTION` | `local` (default), or `cloud` for a robot paired with Dreamehome; see [above](#robots-paired-with-dreamehome) |
| `robots[].host` | `DREAME_HOST` | The robot's address. May be left out when `device_id` is given. With `cloud`: optional, one or more addresses separated by commas, and the robot is only let in from there |
| `robots[].token` | `DREAME_TOKEN` | The 32 character token. Not used with `cloud` |
| `robots[].name` | `DREAME_NAME` | The device name in Home Assistant. Entity ids are made from it. Default: `Dreame` and the model code |
| `robots[].device_id` | `DREAME_DEVICE_ID` | The robot's device id. Required with `cloud`. With `local` it lets the bridge find the robot after an address change, and refuse another device at the same address |
| `robots[].rooms` | `DREAME_ROOMS` | `1=Kitchen, 2=Living room` |
| `robots[].reset_password` | `DREAME_RESET_PASSWORD` | `true`: forget the password a `cloud` robot used so far, at every start. Take it out again afterwards |
| | `DREAME_ROBOTS` | Several robots, as a JSON list of objects with the keys above |
| `mqtt_host`, `mqtt_port`, `mqtt_username`, `mqtt_password` | `DREAME_MQTT_HOST`, `DREAME_MQTT_PORT`, `DREAME_MQTT_USER`, `DREAME_MQTT_PASSWORD` | The broker. The app fills these in by itself |
| | `DREAME_MQTT_PREFIX` | First level of the bridge's topics. Default `dreame2mqtt` |
| | `DREAME_DISCOVERY_PREFIX` | Home Assistant's discovery prefix. Default `homeassistant` |
| `poll_seconds` | `DREAME_POLL_SECONDS` | Seconds between reads while the robot is idle, 2 to 3600. Default 10. While it cleans or returns it is read every 5 seconds at most. A robot on the cloud stand-in reports changes by itself, and is read about once a minute while it does |
| `subnets` | `DREAME_SUBNETS` | Extra subnets to search for a robot whose address changed, such as `192.168.1.0/24`. The bridge's own networks are always searched |
| `http_port` | `DREAME_HTTP_PORT` | Port of the status page. Default 8757. The app's sidebar panel needs 8757 |
| `cloud_certificate`, `cloud_key` | `DREAME_CLOUD_CERTIFICATE`, `DREAME_CLOUD_KEY` | The PEM files for the cloud stand-in. Default `/share/dreame2mqtt/certificate.pem` and `/share/dreame2mqtt/key.pem` |
| `cloud_port` | `DREAME_CLOUD_PORT` | The port `cloud` robots connect to. Default 19973, which the robot expects; it is only open when such a robot is configured |
| `cloud_listen` | `DREAME_CLOUD_LISTEN` | `off` (default). `listen`: run no bridge, only write down what robots say to the cloud stand-in. `read`: the same, and read a few values once |
| `upload_port` | `DREAME_UPLOAD_PORT` | HTTPS port for map and log uploads. Default 8443; 0 disables it. Must be reachable by the robot |
| `upload_http_port` | `DREAME_UPLOAD_HTTP_PORT` | Plain HTTP port for uploads. Default 19980; 0 disables it |
| `upload_host` | `DREAME_UPLOAD_HOST` | Where upload URLs point. Default: the address the robot connected to |
| `upload_scheme` | `DREAME_UPLOAD_SCHEME` | `http` (default) or `https` for upload URLs |
| `debug_level` | `DREAME_LOG` | `trace`, `debug`, `info`, `warn` or `error` |
| | `DREAME_DATA_DIR` | Where the bridge remembers each robot's model and features. `/data` in the images |

The entity ids come from the name. A robot named `Dreame L10s Ultra` gets `vacuum.dreame_l10s_ultra`,
`sensor.dreame_l10s_ultra_battery` and so on. Home Assistant only uses these when the entity is first created;
renaming the robot later does not rename existing entities.

## When it does not work

**"no hello reply"**: the robot does not answer at all.

- Is the bridge's host on the robot's subnet? This is the usual cause.
- Is the robot switched on and on Wi-Fi? Does it answer `ping`?
- Is the address right? Run `discover`.
- Is the robot paired with the Dreamehome app instead of Xiaomi Home? See the next point.

**"answers the hello but not ..."**: the robot is there, and ignores the requests.

- **Is it paired with the Dreamehome app, or was it once?** Dreamehome switches local control off, and only a factory
  reset brings it back. To keep the pairing, see [Robots paired with Dreamehome](#robots-paired-with-dreamehome).
  Otherwise: A token that Xiaomi's cloud still shows is then from the old pairing and does not work. Reset
  the robot (this erases maps, settings and statistics), pair it with Xiaomi Home, and read the new token.
- Is the token current? It changes every time the robot is paired. Check that it is this robot's and not another
  device's.
- Has the robot been without internet for a while? See step 6: with traffic dropped instead of rejected it may hang.
  Restart it.

**The robot is found but most entities are missing**: an entity only appears when the robot has the property behind
it. Run `probe` to see what the robot answers.

**A command is refused**: every command's outcome is published to `dreame2mqtt/<device id>/result` and written to the
log, with the robot's reason code. A robot refuses, for example, to start while it has an error, or to wash the mop
pads when it is not in the dock.

**Entities are unavailable**: the robot stopped answering, or the bridge lost the broker. The status page shows which,
with the last error.

**A robot on the cloud stand-in does not connect** ("the robot is not connected to the bridge"):

- Does the log say that the cloud stand-in is waiting for robots, or that a file is missing? The status page shows it
  too. Missing files are looked for again every minute.
- Is the DNS entry for the name this robot looks up, and does the robot use that DNS server? Some routers answer from
  the internet first, or give robots another DNS server by DHCP.
- Has the robot been restarted since? It stays on its old connection until that ends.
- **"the TLS handshake failed"**: the robot reached the bridge and did not accept the certificate, or something else
  knocked on the port. Check that `certificate.pem` holds both certificates. If it does, the robot's firmware may
  not accept this certificate, and then there is nothing the bridge can do.
- **"its password is not the one this robot used before"**: see [Who can connect](#who-can-connect).

**"the robot is connected to the bridge but did not answer"**: it is there but busy or stuck. Restart it if it lasts.
