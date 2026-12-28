# What is supported, and how sure that is

## How sure

This bridge was written from the published protocol and from other projects' working code, before it could be tried on
a robot. Read the claims below with that in mind.

| Claim | How it was checked |
|---|---|
| The miIO packet format (header, checksum, encryption) | Unit tests compare the bridge's packets byte for byte with ones made by an independent implementation (Node's `crypto`) |
| Handshake, retries, timeouts, batching of 15 properties | Tests against a pretend robot over real UDP sockets |
| State mapping, cleaning modes, room, zone and spot commands, dock commands | Tests, with the expected values taken from Tasshack/dreame-vacuum's code |
| Home Assistant discovery, state, commands, availability | Tests, plus a run of the Docker image against a real Mosquitto broker with the pretend robot |
| The cloud stand-in (`connection: cloud`): TLS with a chain shaped like Dreame's, MQTT with all three qualities of service, commands, reports, reconnects | Tests over real TLS sockets against a pretend robot built on another MQTT implementation, plus a run of the Docker image (`tools/e2e-cloud.sh`) |
| What a Dreamehome robot says to its cloud, and that it accepts the certificate from the Dreamehome app | **Taken from others, not checked here.** [Dreame-local](https://github.com/dwyschka/Dreame-local) recorded it on an L10s Ultra Gen 2 and controls that robot this way; [Tasshack/dreame-vacuum](https://github.com/Tasshack/dreame-vacuum) knows the app's side |
| **Anything about how a real robot behaves** | **Not checked yet** |

So the open questions are of the kind "does a real robot answer the way the reference code expects": whether your
model has each property, whether a firmware refuses an action, how fast it answers. The `probe` command exists to
answer the first of these on your robot without moving it.

If you run this on a real robot, the output of `dreame2mqtt probe` (it contains no token) is the most useful thing to
attach to an issue.

## Which robots

There are two ways to a robot. Either way its model name starts with `dreame.vacuum.` (also `mova.vacuum.` and
`trouver.vacuum.`, which share the firmware family).

### Paired with Xiaomi Home: `connection: local`

The robot has to be **paired with the Xiaomi Home (Mi Home) app**, and then speaks miIO on the local network. According
to the dreame-vacuum project's documentation, a robot paired with the Dreamehome app talks to Dreame's own cloud over a
different protocol and offers no local connection. The same robot can often be paired with either app, but **a robot
that was ever paired with Dreamehome keeps local control switched off until it is reset to factory settings**; pairing
it with Xiaomi Home alone does not bring it back. A reset erases maps, settings and statistics.

`dreame2mqtt info` shows the model name.

### Paired with Dreamehome: `connection: cloud`

The bridge takes the place of Dreame's cloud on your own network and the robot connects to it, without a reset and
without a change to the robot. It needs a DNS entry in your router and a certificate that you have to supply;
[SETUP.md](SETUP.md#robots-paired-with-dreamehome) says what that involves and what it costs.

**Tried on the owner's robots:** the L10s Ultra Gen 2 (`dreame.vacuum.r2469a`, firmware 4.3.9_1642) has connected to
the stand-in since 0.3.0 (112 properties, DND, CleanGenius, dock supplies, live maps), and the downstairs L10s Ultra
(`dreame.vacuum.r2228o`, firmware 4.3.9_3407) was re-paired with Dreamehome on 2026-12-28. What others report:

| Model | Reported by | |
|---|---|---|
| L10s Ultra Gen 2 (`dreame.vacuum.r2469a`), firmware 4.3.9_1642 | [Dreame-local](https://github.com/dwyschka/Dreame-local) | Connects, reports its state, takes settings and commands |

For any other model or firmware nothing is known. A firmware
may refuse the certificate. `cloud_listen` finds out without sending the robot a command.

### Models

The bridge does not keep a list of models. It knows 361 properties and 45 actions that Dreame robots can have, asks
your robot once which of them it answers, and creates entities for those. A model released after this was written
works as far as it uses the same properties.

The model this was written around is the DreameBot L10s Ultra (`dreame.vacuum.r2228o`). The **L10s Ultra Gen 2** is a
different robot: its owners use it with Dreamehome, and it is not in Xiaomi's public device list (checked December
2026), so `connection: cloud` is the only way to it.

Models with a camera, a robot arm, a detachable mop station and other newer hardware have features the bridge has no
entity for. They can still be reached with the `set_property` and `action` commands in [MQTT.md](MQTT.md#for-anything-else).

## What does not work without the cloud

With a local connection these are limits of the robot, which only does them through its cloud connection. The cloud
stand-in does not offer them either, except push updates:

- **The map.** See below.
- **Room names and the list of rooms.** They are part of the map. You type them into the settings instead.
- **Live position and the cleaned path.** Part of the map.
- **Cleaning history.** The robot uploads a record after each job and keeps none to ask for.
- **Push updates.** With a local connection the robot reports changes to the cloud by itself, and to nobody else. The
  bridge asks it every few seconds instead, so Home Assistant is a few seconds behind. On the cloud stand-in the
  reports come to the bridge and show at once; it still reads everything about once a minute, because the reports are
  not known to be complete.
- **Schedules, voice packs, firmware updates.** Managed from the app.

<a id="maps"></a>
## Maps

When asked for its map, the robot does not send it: it uploads the map to the cloud's file storage and answers with
the name of the uploaded file. There is nothing on the local network to fetch. `dreame2mqtt map-probe` asks your robot
for a map and reports what comes back, in case a model or firmware behaves differently; no case of that is known.

For a robot paired with Xiaomi Home, the upload cannot be redirected to a local stand-in for the cloud either. The robot
checks the cloud's identity with a key that is stored inside the robot and is separate from the token, and that key can
only be read with root access.

A robot on the cloud stand-in asks the bridge where to upload its map, and the bridge answers with a presigned URL
on its own upload server (ports 8443 HTTPS and 19980 HTTP). The files land under
`data/uploads/iot/tmp/000000/ali_dreame/<uid>/<did>/` (map files) and
`data/uploads/device-log/pack/000000/ali_dreame/...` (log packs). This is inferred from Dreame-local's
recordings. The bridge decodes the uploaded frames (base64/zlib, a 27-byte header and a pixel grid) and draws
them as a PNG, published retained on `dreame2mqtt/<id>/map` for a `camera` entity in Home Assistant. Room names
come from the saved map's `seg_inf` (configured `rooms:` names win over them), and the robot's live position,
dock and cleaned path are drawn from the newest live frame. Live-verified on the Gen 2 since 0.4.0.

That leaves three choices:

| | Map | Cloud | Robot |
|---|---|---|---|
| **This bridge only** | None. Everything else works, and rooms are cleaned by number | Blocked, or replaced by the stand-in | Untouched |
| **Bridge for control, cloud for the map** (local connection only) | In the app, or in a cloud integration | Allowed | Untouched |
| **[Valetudo](https://valetudo.cloud/)** | Local, with rooms and live position | Not needed | Rooted and reflashed |

Valetudo replaces the cloud link on the robot itself. It needs root access, which on most Dreame models means opening
the robot and connecting to a debug port. That can go wrong, it voids the warranty, and it is not something this
project does or helps with; it is named here because it is a way to a local map that needs no cloud and no certificate. A robot running Valetudo has
its own MQTT support and does not need this bridge.

## Known gaps

- A Dreamehome robot whose device id is not a plain positive number (up to 4294967295) can be seen on the status page
  but not used yet. Whether such robots exist is not known.
- Zone and spot cleaning need map coordinates, and there is no local map to read them from.
- The bridge has no entities for per-room settings (suction, water, repeats per room, cleaning order), because they are
  stored in the map.
- The dock's tank and bag sensors (`clean_water_tank_status` and similar) are shown by name (`ok`, `missing`,
  `empty`, `full`), taken from Dreame-local's Valetudo mode. What each number means differs between docks, so
  the names are inferred and not yet checked on the owner's robots.
- Do not disturb uses the task list (property 5.4) when the robot reports one — only the first entry is changed —
  and the three classic properties (on/off, start, end) otherwise. Gen 2 models report both (inferred from
  Dreame-local).
- Robots on firmware build 1037 or older can start a mop wash and pause or resume it, and nothing else on the dock:
  their dock command takes no arguments.
- Which cleaning modes a robot offers is worked out from its dock: with a washing dock and bin emptying, four modes;
  with a washing dock only, two; otherwise the robot's own three. This rule is from the reference code, and a model
  may differ.
