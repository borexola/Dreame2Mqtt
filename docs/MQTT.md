# MQTT topics, commands and entities

Topics, commands and entities are the same for a robot with a local connection and one on the cloud stand-in.

`<id>` is the robot's device id, a number such as `412345678`. The prefix `dreame2mqtt` can be changed with
`DREAME_MQTT_PREFIX`.

## Topics

| Topic | Direction | Retained | Content |
|---|---|---|---|
| `dreame2mqtt/bridge/status` | out | yes | `online` or `offline`. Also the bridge's last will |
| `dreame2mqtt/<id>/availability` | out | yes | `online` while the robot answers, else `offline` |
| `dreame2mqtt/<id>/state` | out | yes | One JSON object with every value; see below |
| `dreame2mqtt/<id>/attributes` | out | yes | A short summary shown as the vacuum entity's attributes |
| `dreame2mqtt/<id>/result` | out | no | The outcome of each command |
| `dreame2mqtt/<id>/map` | out | yes | The map picture, as a PNG, for the `camera` entity. Cloud robots only |
| `dreame2mqtt/<id>/map_data` | out | yes | The `Map data` sensor's state: `"<map_id>:<counter>"`. Cloud robots only |
| `dreame2mqtt/<id>/map_data_attributes` | out | yes | The `Map data` sensor's attributes: the whole map as data (see below). Cloud robots only |
| `dreame2mqtt/<id>/last_clean` | out | yes | The `Last clean` sensor's state: when the last completed run ended, as an ISO timestamp. Cloud robots only |
| `dreame2mqtt/<id>/last_clean_attributes` | out | yes | The `Last clean` sensor's attributes: the finished run's frame, path, times and area. Cloud robots only |
| `dreame2mqtt/<id>/command` | in | | `start`, `pause`, `stop`, `return_to_base`, `locate` |
| `dreame2mqtt/<id>/set_fan_speed` | in | | `quiet`, `standard`, `strong`, `turbo` |
| `dreame2mqtt/<id>/clean_segments` | in | | A JSON list of room numbers, such as `["1","3"]` |
| `dreame2mqtt/<id>/send_command` | in | | A command name, or JSON; see [Commands](#commands) |
| `dreame2mqtt/<id>/set/<key>` | in | | Sets the entity `<key>`: `ON`/`OFF`, an option, a number or a time |
| `dreame2mqtt/<id>/press/<key>` | in | | Presses the button `<key>` |
| `homeassistant/device/dreame2mqtt_<id>/config` | out | yes | Home Assistant discovery: the device and all its entities in one message |

The bridge announces everything again when it reconnects to the broker and when Home Assistant reports `online` on
`homeassistant/status`. A state message is only published when something changed.

A robot is unavailable in Home Assistant when either the bridge or the robot is offline. The bridge says a robot is
offline after three reads in a row went unanswered, about half a minute. A robot on the cloud stand-in that disconnects
is given some ten seconds to come back before it is reported offline.

The attributes include `connection`: `local`, or `cloud` for a robot on the cloud stand-in. The latter does not mean
that a cloud is involved; it names the `connection` setting.

### The state message

```json
{
  "state": "docked",
  "fan_speed": "turbo",
  "segments": { "1": "Kitchen", "2": "Living room" },
  "battery": 100,
  "status": "charging_completed",
  "task_status": "completed",
  "error": "no_error",
  "error_code": 0,
  "problem": "OFF",
  "needs_attention": "OFF",
  "cleaning_mode": "sweeping_and_mopping",
  "water_level": "high",
  "main_brush_left": 74,
  "dnd": "ON",
  "dnd_start": "22:00"
}
```

`state` is one of Home Assistant's vacuum states: `cleaning`, `docked`, `paused`, `idle`, `returning`, `error`.
`status` is the robot's own, finer state, such as `washing`, `drying`, `returning_to_wash` or `charging_completed`.
Every other key is an entity's key from the [list below](#entities). Keys of features the robot lacks are absent.

### The result message

```json
{ "command": "clean_rooms", "payload": "...", "ok": true }
{ "command": "set/volume", "payload": "250", "ok": false, "error": "volume: 250 is not between 0 and 100" }
```

`ok: true` means the robot accepted the command, not that it finished the job. Commands that ask the robot something
also carry its answer in `result`.

## Commands

Send these to `send_command`, as a bare name or as JSON with the arguments beside `command` or under `params`. From
Home Assistant that is the `vacuum.send_command` action:

```yaml
action: vacuum.send_command
target:
  entity_id: vacuum.dreame
data:
  command: clean_rooms
  params:
    rooms: [Kitchen, 3]
    repeats: 2
    suction_level: strong
    water_level: low
```

| Command | Arguments | What it does |
|---|---|---|
| `start` | | Starts or resumes. Resumes whatever was paused: cleaning, mapping, the way back to the dock, or a mop wash |
| `pause` | | Pauses. During a mop wash it pauses the wash |
| `stop` | | Stops the job. During drying it stops the drying; during mapping it sends the robot home |
| `return_to_base` | | Sends the robot to its dock |
| `locate` | | The robot says where it is |
| `clean_rooms` | `rooms`: numbers or configured names. Optional `repeats` (passes, 1 by default), `suction_level`, `water_level` | Cleans those rooms |
| `clean_zone` | `zone`: `[x0, y0, x1, y1]`, or `zones`: a list of them. Optional `repeats`, `suction_level`, `water_level` | Cleans rectangles, in the robot's map coordinates |
| `clean_spot` | `point`: `[x, y]`, or `points`: a list of them. Same options | Cleans around points |
| `start_washing`, `pause_washing` | | Mop pad washing, on docks that wash |
| `start_drying`, `stop_drying` | | Mop pad drying |
| `start_draining` | | Drains the dock, on docks with a drain |
| `start_auto_empty` | | Empties the dust bin into the dock |
| `clear_warning` | | Dismisses the current warning, such as "clean the mop pads" or a low-water notice. Refused when there is none, and for the ones that only go away with their cause |
| `start_fast_mapping` | | Makes the robot map the home without cleaning |
| `set_suction_level` | `level` | `quiet`, `standard`, `strong`, `turbo` |
| `set_cleaning_mode` | `mode` | `sweeping`, `mopping`, `sweeping_and_mopping`, `mopping_after_sweeping`, as far as the robot has them |
| `set_water_level` | `level` | `low`, `medium`, `high` |

Without `suction_level` and `water_level`, a room, zone or spot job uses the robot's current settings.

Map coordinates are the robot's own, in millimetres from where it started mapping. Without a map they are hard to
come by; if you noted zone coordinates from the app or from another integration, they can be used here.

### For anything else

These reach every property and action the robot has, including ones the bridge has no entity for. The robot's answer
comes back on `result`.

| Command | Arguments | |
|---|---|---|
| `get_properties` | `properties`: `[[siid, piid], ...]` | Reads properties |
| `set_property` | `property`: a name such as `volume`, or `siid` and `piid`; and `value` | Writes one property |
| `action` | `siid`, `aiid`, optional `in`: `[{"piid": 1, "value": 18}]` | Calls an action |
| `raw` | `method`, `params` | Sends any method the robot understands. A token in the answer is blanked |

```yaml
action: mqtt.publish
data:
  topic: dreame2mqtt/412345678/send_command
  payload: '{"command": "get_properties", "properties": [[4, 1], [4, 7]]}'
```

The names and numbers are in `src/Dreame2Mqtt/Dreame/DreameCatalog.g.cs`.

## Entities

Entity ids are `<type>.<robot name>_<key>`, such as `sensor.dreame_battery`. The vacuum itself is `vacuum.<robot name>`.
An entity exists only when the robot has the property behind it.

**The vacuum entity** supports start, pause, stop, return home, locate, fan speed, send command, and (when rooms are
configured) cleaning by room through Home Assistant's own room mapping.

**Sensors**

| Key | Shows |
|---|---|
| `battery` | Battery, % |
| `status` | The robot's own state |
| `task_status` | What the current job is doing |
| `error`, `error_code` | The current error or warning by name, and the number exactly as the robot reports it. A few numbers are not a problem and read as `no_error`: "remove the mop pads" (68) on a robot whose dock washes them, "battery low" (20) while charging, and the two "unknown" codes (84, 122). When the robot lists several faults at once, `error` is the first one that matters, so it can name a different fault than `error_code` |
| `problem` (binary) | On when the robot has an error that stops it |
| `needs_attention` (binary) | On for any error or warning, such as "clean the mop pads" |
| `charging` (binary), `charging_status` | Charging |
| `cleaning_time`, `cleaned_area` | Of the current or last job, in minutes and m² |
| `cleaning_progress`, `drying_progress` | %, on robots that report them |
| `relocation_status` | Whether the robot knows where it is |
| `dock_status` | Mop washing: idle, washing, drying, paused, and so on |
| `auto_empty_status`, `dust_collection` | Dust bin emptying |
| `water_tank`, `low_water_warning`, `drainage_status` | Water |
| `clean_water_tank_status`, `dirty_water_tank_status`, `dust_bag_status`, `detergent_status` | The dock's tanks and bag, by name (`ok`, `missing`, `empty`, `full`) |
| `first_cleaning_date`, `total_cleaning_time`, `cleaning_count`, `total_cleaned_area` | Lifetime totals |
| `serial_number` | Off by default |
| `<part>_left`, `<part>_time_left` | What is left of a part, in % and in time. Parts counted in hours: `main_brush`, `side_brush`, `filter`, `sensor`, `tank_filter`, `mop_pad`, `squeegee`, `dirty_water_channel`, `onboard_dirty_water_tank`, `wheel`. Supplies counted in days: `silver_ion`, `detergent`, `deodorizer`, `scale_inhibitor` |

**Settings**

| Key | Type | |
|---|---|---|
| `suction_level` | select | `quiet`, `standard`, `strong`, `turbo` |
| `cleaning_mode` | select | The modes this robot has |
| `water_level` | select | `low`, `medium`, `high` |
| `self_clean_area` | number | How many m² to mop before washing the pads, 5 to 50. Robots with a washing dock |
| `carpet_sensitivity` | select | `low`, `medium`, `high` |
| `carpet_cleaning` | select | What to do on carpet: `avoidance`, `adaptation`, `remove_mop`, and others |
| `drying_time` | number | Hours, 1 to 12 |
| `auto_empty_frequency` | number | Empty the bin every n cleanings |
| `volume` | number | 0 to 100 |
| `dnd`, `dnd_start`, `dnd_end` | switch, text | Do not disturb, with times as `HH:MM` |
| `cleangenius` | select | CleanGenius (Gen 2): `off`, `routine_cleaning`, `deep_cleaning`. Choosing a cleaning mode turns it off first. |
| `resume_cleaning`, `carpet_boost`, `carpet_recognition`, `obstacle_avoidance`, `customized_cleaning`, `child_lock`, `tight_mopping`, `self_clean`, `auto_add_detergent`, `auto_mount_mop`, `auto_water_refilling`, `auto_dust_collecting`, `multi_floor_map`, `clean_carpets_first` | switch | |

**Buttons**

`locate`, `clear_warning`, `start_auto_empty`, `start_washing`, `pause_washing`, `start_drying`, `stop_drying`,
`start_draining`, and `reset_<part>` for each part above.

**Camera**

`map`: the map picture, drawn from the files a cloud robot uploads. It appears only for robots with
`connection: cloud`; a Xiaomi-paired robot has no map to draw.

**Map data**

`map_data` (sensor): the map as data, for a card that draws it in SVG instead of showing the picture. Its state is
`"<map_id>:<counter>"` and its attributes carry the whole stable frame: the saved map's bounds plus a two-cell
margin (`map_id`, `grid`, `w`, `h`, `origin_mm`), the `rooms` (id, name, `colour` as `"r,g,b"`, `area_m2`, an SVG
`d` path of the simplified room shape plus furniture holes, and a label point `lx`, `ly`), the `dock` and `robot`
(x, y, and heading in degrees, 0 facing right, clockwise positive), the run's `path` as an SVG path, and the `run`
state (`active`, `started`, `ended`). All coordinates are in frame cell units, top-down (y grows downward, like the
picture), rounded to 0.1. The attributes stay under 14 KB and are published at most every 2 s. Configured room
names win over the map's.

`last_clean` (sensor, `timestamp`): when the last completed run ended, with the finished run's frame, `path`,
`started`, `ended`, `minutes`, `area_m2` and `rooms_cleaned` as attributes. Kept across app restarts.

Both appear only for robots with `connection: cloud`.
