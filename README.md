# Dreame2Mqtt

Controls Dreame robot vacuums over your own network and shows them in Home Assistant through MQTT. **No cloud is
involved while it runs**: the robot keeps working in Home Assistant with its internet access blocked. It runs as a
Home Assistant app or as a Docker container, and is written in C# (.NET 10).

There are two ways to a robot, and one bridge can use both:

| The robot is paired with | Setting | How |
|---|---|---|
| **Xiaomi Home** (Mi Home) | `connection: local` | The bridge talks to the robot on the local network, using its token |
| **Dreamehome** | `connection: cloud` | The "cloud stand-in": the bridge takes the place of Dreame's cloud on your network, and the robot connects to it. No reset, and nothing on the robot is changed. Needs a DNS entry and a certificate you supply |

> **Status: proven on real robots.** The owner's L10s Ultra Gen 2 has run on the cloud stand-in since 0.3.0
> (112 properties, DND, CleanGenius, dock supplies, live maps), and the downstairs L10s Ultra was re-paired with
> Dreamehome on 2026-12-28. [docs/SUPPORT.md](docs/SUPPORT.md) says exactly what is and is not verified.

## What works without the cloud

| | |
|---|---|
| Start, pause, stop, return to dock, locate | Yes |
| State, battery, error and warning, cleaning time and area | Yes, read every few seconds |
| Suction level, water level, cleaning mode (sweep, mop, both) | Yes |
| Clean chosen rooms, zones or spots | Yes. Room names come from the saved map for cloud robots; for a local robot you type the room numbers and names once — the robot cannot list them locally |
| Dock: wash and dry the mop pads, empty the dust bin, drain | Yes, on docks that have the feature |
| Consumables (brushes, filter, mop pads, sensors, and more) with reset buttons | Yes |
| Settings: do not disturb, volume, child lock, carpet handling, and more | Yes |
| **Map with live position and path** | **Yes, for cloud robots** — the bridge decodes the uploaded map frames and publishes a picture for a `camera` entity. A Xiaomi-paired (local) robot has no map: its map upload needs a root-only key. See [docs/SUPPORT.md](docs/SUPPORT.md#maps) |
| **Cleaning history** | No. The robot uploads a record after each job and keeps none to ask for |
| Schedules, voice packs, firmware updates | No. These are managed by the robot's app |

An entity appears in Home Assistant only when the robot has the feature behind it: at start the bridge asks the robot
which properties it has. One list of entities therefore serves every model.

## The map

Example pictures drawn by the bridge from made-up maps, as Home Assistant shows them. The bridge draws them from
the map frames the robot uploads, with the robot's position and the path it cleaned. Room names come from the saved
map, unless you set your own. **Cloud robots only.**

<img src="docs/images/map-gen2.png" width="720" alt="Example map: nine coloured rooms with their names, a cleaned path, the robot as a red dot and the dock as a blue dot">

<img src="docs/images/map-downstairs.png" width="480" alt="Example map: three stacked rooms with their names, a cleaned path, the robot as a red dot and the dock as a blue dot">

Coming in the next build: a `Map data` sensor, with the map as data for a card to draw, and a `Last clean` sensor,
with the time the last run ended.

## What you need

An MQTT broker that Home Assistant uses, such as the Mosquitto app, and:

**For a robot paired with Xiaomi Home**

- A Dreame robot **paired with the Xiaomi Home (Mi Home) app**. A robot paired with the Dreamehome app has local control
  switched off until it is reset to factory settings, or is used the other way; see [docs/SUPPORT.md](docs/SUPPORT.md#which-robots).
- The robot's **token**, a 32 character secret. Getting it takes one login to the Xiaomi cloud, once; after that the
  cloud is never needed again. [docs/SETUP.md](docs/SETUP.md#1-get-the-token) shows how.
- A host **on the same subnet as the robot** to run the bridge on. A robot ignores requests from any other subnet,
  even when the router would pass them.

**For a robot paired with Dreamehome** (tried on the owner's L10s Ultra Gen 2 since 0.3.0; the downstairs L10s Ultra is
now paired this way too)

- A **DNS entry** in your router that points the name of Dreame's broker, which looks like
  `10000.mt.<region>.iot.dreame.tech`, at the host the bridge runs on.
- A **certificate signed by Dreame, with its key**. They are in the Dreamehome app's package; this project cannot ship
  them. The same certificate works for every robot.
- To accept that the Dreamehome app shows the robot as offline meanwhile, and that firmware updates through it stop.
  Removing the DNS entry undoes all of it.

[docs/SETUP.md](docs/SETUP.md#robots-paired-with-dreamehome) has the steps, beginning with a first try that sends the
robot no command.

## Quick start

**Home Assistant app:** add `https://github.com/borexola/Dreame2Mqtt` under Settings → Apps → Install app →
⋮ → Repositories, install **Dreame2Mqtt**, and set:

```yaml
offline_only: true
robots:
  - connection: cloud
    device_id: 412345678
    name: Dreame
    rooms: "1=Kitchen, 2=Living room, 3=Hall"
```

A robot paired with Xiaomi Home uses `host` and `token` instead of `connection` and `device_id`. One bridge can
have both kinds at once.

**Docker:**

```bash
cp .env.example .env    # then fill in the robot's details and the broker
docker compose up -d
```

The robot then appears in Home Assistant as a device with a vacuum entity (`vacuum.dreame` for the name `Dreame`) and
its sensors, switches and buttons. A read-only status page is on port 8757.

Full instructions: [docs/SETUP.md](docs/SETUP.md). Topics, commands and entities: [docs/MQTT.md](docs/MQTT.md).

## Trying it without a robot

```bash
dotnet run --project src/Dreame2Mqtt -- simulate      # a pretend robot on 127.0.0.1, token of 32 zeros
DREAME_HOST=127.0.0.1 DREAME_TOKEN=00000000000000000000000000000000 DREAME_MQTT_HOST=<broker> \
  dotnet run --project src/Dreame2Mqtt -- serve
```

`simulate --cloud` is a pretend robot that connects to the cloud stand-in. `tools/e2e-cloud.sh <image>` runs it against
the Docker image, with throwaway certificates.

## Looking at a real robot

These only read, and never make the robot move:

```bash
dreame2mqtt discover                       # which miIO devices answer on this network
dreame2mqtt info  --host 192.168.1.20      # model and firmware
dreame2mqtt probe --host 192.168.1.20      # every property this robot answers, and the entities it would get
dreame2mqtt cloud-listen                   # for a Dreamehome robot: what it says to the cloud stand-in
```

The token comes from `DREAME_TOKEN` or `--token-file`. Run `dreame2mqtt help` for the rest.

## Building

```bash
dotnet build
dotnet test         # needs no robot
docker build -t dreame2mqtt .
```

## Privacy and security

- The bridge talks to the robot (UDP 54321) and to your MQTT broker. It makes no other connection, and none to any cloud.
- With a `connection: cloud` robot it also listens on TCP port 19973. Only robots get in there: each one's password is
  remembered from its first login, as a salted hash, and another one is refused.
- The token is a secret: with it, anyone who can reach the robot can drive it. The bridge never logs it, publishes it
  or serves it.
- The status page is read-only on purpose. With host networking it is reachable by your whole network without a
  login, so nothing on it can move the robot or change a setting.
- Anyone who can publish to your MQTT broker can drive the robot. Give the broker a password.

## Credits

- [Tasshack/dreame-vacuum](https://github.com/Tasshack/dreame-vacuum) (MIT) worked out Dreame's properties, actions
  and codes. The tables in `src/Dreame2Mqtt/Dreame/*.g.cs` are generated from it; see `tools/catalog/`.
- The [MIoT specification](https://home.miot-spec.com/) for the standard services.
- [python-miio](https://github.com/rytilahti/python-miio) for the description of the miIO protocol.
- [dwyschka/Dreame-local](https://github.com/dwyschka/Dreame-local) for finding out how a Dreamehome robot talks to its
  cloud, and that it can be answered locally. The cloud stand-in is based on its findings; no code is taken from it.
- [Valetudo](https://valetudo.cloud/) for showing how the robot's side of the cloud link works, and for being the way
  to a local map; see [docs/SUPPORT.md](docs/SUPPORT.md#maps).

This project is not affiliated with Dreame or Xiaomi, and nothing in it is
endorsed by them. The code in this repository is MIT-licensed
([LICENSE.md](LICENSE.md)); the Dreame certificate and key needed for
`connection: cloud` are Dreame's, are not included, and are not covered by
that licence.
