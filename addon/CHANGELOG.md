# Changelog

## 0.0.1

First release. Local control of Dreame robot vacuums through MQTT for Home Assistant:
miIO (local) and Dreamehome (cloud stand-in) connections, map drawing from uploaded
frames, and discovery for both. No cloud calls at run time; cloud robots use a
Dreame-signed certificate supplied by the owner. (The 0.4.x numbers were local
development builds; release numbering starts here.)

## 0.4.31

- Map as data, for a card that draws it in SVG: a `Map data` sensor per cloud robot
  (state `"<map_id>:<counter>"`, attributes the whole stable frame — saved-map bounds
  plus a two-cell margin — with rooms as simplified SVG paths, dock and robot in cell
  units, the run's track and the run state; under 14 KB, at most every 2 s) and a
  `Last clean` timestamp sensor (when the last completed run ended, with the finished
  run's path, times and area; persisted across app restarts). Configured room names
  win over the map's in the data too. The camera entity is unchanged.

## 0.4.30

- Vacuum state from the whole picture, not 2.1 alone: a robot charging or charged on the dock
  (3.2 charging/charge completed, or 4.1 charging/sleeping with the dock flag) reports "docked",
  even if 2.1 says paused and a task is still open; "paused" stays for a robot paused off the
  dock. The status sensor shows the raw state with the dock context ("paused, on the dock"); the
  open task stays visible in the attributes and the task_status sensor. `vacuum.stop` ends such a
  paused task (plain stop, 4.2).

## 0.4.29

- The downstairs Living Room split is dropped (the owner decided against it: `split_room` /
  `merge_rooms` are untested on hardware and the split cannot be truly undone). The per-column
  split-line diagnostic logging is removed; the commands themselves stay. The Gen 2 dock fix
  from 0.4.28 is unchanged.

## 0.4.28

- Charger "unknown" is now (0, 0) or the int16 sentinels 32767 / -32768 in either coordinate,
  everywhere (frame, memory, stored file): a sentinel is never stored and a stored sentinel is
  ignored. As a further fallback the dock position is taken from the saved map's header, in its
  own coordinate space, and the source used is logged once. The Gen 2's (32767, 32767) marker was
  previously drawn far off the canvas and persisted into the stored file.
- The saved-map logs now name the active map id (rooms log and "base is the saved map"), so the
  `map_id` for `split_room` can be confirmed from the log.

## 0.4.27

- Charger diagnostic: once per render, logs which source supplied the dock (frame, memory, stored
  file) with each map id, and which one was used — the Gen 2 dock was still missing after a restart
  with no charger line in the log.
- Split-line check now scans columns 70–95 (one line each: column, x mm, rows in segment 1,
  boundary crossings, cells left/right) with crossings counted along the line, so a clean cut
  (exactly 2) can be picked.

## 0.4.26

- Palette: each room now gets the colour not used by any touching room that has been used least so
  far (ties: palette order), so all 8 colours spread out instead of 3.
- Labels: plates are kept inside the canvas; a label wider than its room tries two lines split at
  the space nearest the middle, then a smaller dot, and moves along the room's inner cells if a
  plate already placed is in the way.
- The stored dock position is reloaded whenever the frame has no charger and the remembered one
  is for a different map, so the dock shows after a restart even when paused.
- The first saved map for the downstairs robot logs a split-line check for the proposed line
  (x = -450 mm, y 2250–3600): segment-1 cells on each side and boundary crossings.

## 0.4.25

- Configured room names (`robots[].rooms`) now win over the map's `seg_inf` names — including the
  "Room N" fallbacks — in the `rooms` attribute, in `clean_rooms` by name, and in the map labels.
- Room colours are greedy-coloured over the saved map's room adjacency, so no two touching rooms
  share a colour (with 9 rooms, id 9 no longer repeats id 1's blue); the palette is stable per map.
- New commands `split_room` (segment id plus a line of two points in mm) and `merge_rooms` (two
  segment ids), sent locally as `update_map_data` edits (`dsrid` / `msr`), the way the app does.
  The first saved map also logs each room id's bounding box in cells, with the map's origin and
  grid, once.

## 0.4.24

- The dock is now remembered: the last valid charger position is kept per map id (persisted in
  `data/map-charger-<device id>.txt`) and used whenever a frame reports charger (0, 0), so the dock
  shows after a restart even while the robot is paused and no P-frame has brought a position in.

## 0.4.23

- A paused robot after a restart now keeps its track: the stored path is loaded when drawing the
  first base frame with no `tr` (not only on the first accumulation), when the map id matches.
- The dock is drawn as a ring on top of the robot when the robot is near but not on it, so both
  markers stay visible; the blue "docked" ring still marks the docked case.
- PNG compression switched to `SmallestSize` for the dense end-of-run pictures.

## 0.4.22

- Version 2 of the HA session's rendering proposal: from scale 3 up, rooms are drawn as simplified
  shapes (`DrawRoomShapes`) instead of cell-by-cell — a cautious 3x3 mode filter, a 3-cell closing
  per room, outline tracing on cell corners, Douglas-Peucker simplification and snapping near-
  horizontal/vertical edges to exact (real diagonal walls stay diagonal). Furniture holes that
  survive the closing are drawn as a darker shade of the room (x0.78); walls stay transparent
  outside the rooms. Scales 1-2 and walls-only maps keep the version 1 cell renderer. Version 1's
  four bug fixes are unchanged. Cheaper too: 36-45 ms and 18-21 KB per picture.

## 0.4.21

- Map pictures from the HA session's rendering proposal: bilinear-vote smooth upscaling with a light
  outline at room borders and a faint seam between rooms; the path is a round-joined capsule with a
  light core and dark casing; the robot gets a ring, shadow and heading notch (ring turns blue when
  docked); room labels only for real names, in a 5x7 font on a dark plate at the room's innermost
  cell. Fixed: palette PNG overflow (282 colours downstairs) — palette only up to 256 colours, else
  truecolour RGBA with adaptive filters; the saved room layer is aligned by origin and grid instead
  of stretched, so rooms sit on their walls; vertical crop offset corrected; alpha-correct blending
  (no darkening over transparent pixels).

## 0.4.20

- Nicer map pictures: rendered at a configurable `map_scale` (default 4 px per cell, 2-6) as a palette
  PNG with a transparent background, cropped to the map's bounding box. Rooms are filled with softer,
  slightly desaturated colours; walls are thin anti-aliased lines on room borders; single-cell wall
  specks inside rooms are dropped. The path is a semi-transparent white track with round joins; the
  robot is a round marker with a heading notch and the dock a ring, so both show when docked. Room
  names from `seg_inf` are drawn as small labels (`map_labels`, default on, scale 3+). The first
  render per robot logs the PNG size and render time.

## 0.4.19

- Room colours during a run: the saved room layer is now scaled into the frame instead of being ignored
  when the run's base differs in size from the saved map (284x129 vs 285x130), so wrong colours no longer
  appear mid-run. A new run (new map id) clears the accumulated path, so the previous run's track is not
  drawn; the reload log now shows the stored path's first and last 20 chars.

## 0.4.18

- Unnamed rooms in the saved map's `seg_inf` now publish as "Room N" instead of being dropped, so every
  room the robot can clean is listed (the Gen 2's 9 unnamed segments). Answering `oss_upload_url` is
  logged once, with the request's parameters. Unknown cells inside rooms are filled iteratively, so
  multi-cell black holes disappear too.

## 0.4.17

- End-of-run path: an uploaded I-frame with no `tr` of its own (the Gen 2's uploads 0/1) no longer resets the
  accumulated live path, and the accumulated path is drawn instead. The path length found in each uploaded
  frame is logged.

## 0.4.16

- Path persistence fixed: the saved map drawn at every start no longer resets the stored path, so a restart
  mid-run resumes the track. Store/reload/skip is logged. Unknown cells inside rooms are filled with the
  neighbouring room's colour (3+ of 4 neighbours), so black holes disappear. Room names are re-offered until
  a robot takes them (the map check can beat the first probe), and a cloud robot's firmware is re-announced
  when its boot report arrives during the first probe. `query oss_upload_url` is now answered.

## 0.4.15

- Every room pixel now takes the saved room layer's colour at that cell, whatever frame it came from (base
  included), so a live I-frame's own room numbering can no longer leak stray colours. Plain-floor cells take
  the colour of the first neighbouring room in the saved layer, or a neutral colour close to the background.
  The accumulated path is kept in `data` and resumed after a restart mid-run.

## 0.4.14

- The saved map's room list (`seg_inf`) is now kept for the whole run and applied to every render, whichever
  frame is the base — a live upload with no `seg_inf` of its own no longer lets stray room ids (pink) into
  the picture. Base changes are logged with frame id, size and whether the frame has `seg_inf`.

## 0.4.13

- Only room ids listed in the saved map's `seg_inf` get a palette colour; any other id renders as plain
  floor, so a stray live room id (e.g. 4, pink) can no longer appear inside a room.

## 0.4.12

- Room colours now come only from the saved map, never from composites: the saved room layer is kept fixed for
  the whole run, and live frames supply only wall/floor changes, the path and the robot, so colours cannot
  drift during a clean.

## 0.4.11

- Cosmetic: a live room id over a base cell that is not a room (floor, wall, outside) is now drawn as plain
  floor instead of its own room colour, so room borders no longer show dashed stripes of mixed colours.

## 0.4.10

- Lowercase `l` in the path is now an absolute point with the pen down (only `M`/`S`/`W` lift the pen), so
  single-point segments join into one continuous track. Where the base cell already belongs to a room, the
  base's room colour is kept and only wall/floor changes come from the live frame.

## 0.4.9

- P-frame pixels are converted from the live encoding to the saved map's encoding when overlaid, so rooms no
  longer show wrong colours. A lowercase `l` in the path is now an absolute move (only uppercase `L` is
  relative), so pushed segments land where the robot actually went. Position-only frames log "is
  position-only" instead of "does not follow".

## 0.4.8

- The P-frame overlay now applies: composites carry the update's map id as well as its frame id, so the base
  no longer keeps the saved map's id. Every pushed frame is queued and applied in order (the publisher
  checked every 15 s and kept only the last one). Position-only frames (0×0, header and path but no pixel
  window) now move the robot and path instead of being rejected.

## 0.4.7

- The cleaned path no longer draws straight lines across rooms: M/S/W tokens lift the pen (absolute moves),
  only L/l draw. The dock mark is kept from the base frame when a P-frame carries no valid dock position.
  Unusable pushed frames now log why.

## 0.4.6

- Pushed map frames are no longer throttled at the robot: every 6.1 frame goes to the publisher (frame ids
  jumped 4–6 under the old 5 s throttle), and the publisher throttles only the PNG publish. The overlay
  check accepts "frame id greater than last" instead of exactly last + 1. The cleaned path now accumulates
  across a run instead of each frame's segment replacing it.

## 0.4.5

- The live map no longer freezes after the first pushed frame: a composite now carries the P-frame's frame id,
  so the sequence check advances. A P-frame that does not follow the last one still moves the robot and the
  path on the last full picture, instead of waiting for the next full frame. Pushed frames are logged at info
  level, with the reason when one is skipped.

## 0.4.4

- Safety first for pushed map frames: a pushed (P) frame is never published on its own. With no full frame
  to lay it on, the last full picture is kept; a frame whose map id differs, or whose frame id does not
  follow the last one, is skipped until a new full frame arrives.

## 0.4.3

- Pushed map frames (6.1) are partial (P) frames: they are now laid over the last full map instead of
  replacing the whole picture, so the camera keeps the floor plan and only the robot's surroundings update.

## 0.4.2

- The map moves during a clean: live map frames (property 6.1) that arrive in the robot's pushes are drawn
  as they come, instead of waiting for the next upload at the start or the end of a run.

## 0.4.1

- Live maps: a live frame (uploads `0`/`1`) is drawn when one exists, with the robot, the dock and the cleaned
  path marked, and room names still taken from the saved map. Dark background for dark dashboards.

## 0.4.0

- The map is drawn in Home Assistant: the files a cloud robot uploads are decoded and published as a PNG on
  `dreame2mqtt/<id>/map` for a `camera` entity. Room names come from the saved map and replace the `rooms:`
  setting. Cloud robots only; the downstairs robot's map needs a root-only key.

## 0.3.0

- Both of the owner's robots are supported by the code: the L10s Ultra (Xiaomi Home, `connection: local`) and the
  L10s Ultra Gen 2 (Dreamehome, `connection: cloud`). `offline_only` no longer forbids cloud robots — the
  stand-in is local. The Gen 2 has not been tried on hardware yet.
- Gen 2 behaviour from Dreame-local: do not disturb from the task list (5.4), `AUTO_SWITCH_SETTINGS` (4.50) with
  CleanGenius as a select, and the dock's tanks and bag shown by name.
- The cloud stand-in now receives map and log uploads: presigned URLs on ports 8443 (HTTPS) and 19980 (HTTP),
  stored under `data/uploads/`.

## 0.2.1

- `offline_only: true` restricts the app to direct local control of Xiaomi Home robots and disables the Dreamehome
  listener and map probe.
- Local startup makes one attempt to read model and firmware before falling back to property reads. It keeps
  previously learned firmware if the robot stops reporting it, and refuses version-dependent dock commands when
  the firmware is unknown.

## 0.2.0

### Added

- **Robots paired with the Dreamehome app**, without a reset: set `connection: cloud` for the robot. The bridge then
  takes the place of Dreame's cloud on your own network, and the robot connects to it. This needs a DNS entry in your
  router and a certificate that this project cannot supply; read
  <https://github.com/borexola/Dreame2Mqtt/blob/main/docs/SETUP.md#robots-paired-with-dreamehome> first.
  **Not yet tried on a real robot by this project.**
- Changes such a robot reports by itself show in Home Assistant at once; it is polled less often meanwhile.
- `cloud_listen`: only listen to what a robot says, without sending it any command. Meant for the first try.
- The status page shows how each robot is connected, and lists robots that connect without being configured.
- New settings: `robots[].connection`, `robots[].reset_password`, `cloud_port`, `cloud_certificate`, `cloud_key`,
  `cloud_listen`. The app can now read (not write) the `/share` folder, for the certificate.

### Changed

- `robots[].token` is no longer required for every robot, only for those with a local connection.

Settings from 0.1 keep working as they are. There is still no map and no cleaning history.

## 0.1.1

- A robot that answers everything except the request for its model and firmware can now be used. Some robots do this
  while they have no internet.
- Request numbers start low, as in other working clients.
- The log no longer blames only the token when a robot ignores requests.

## 0.1.0

First version.

### Added

- Local control of Dreame robot vacuums over miIO (UDP 54321), with no cloud calls.
- Home Assistant MQTT discovery: a vacuum entity, and sensors, switches, selects, numbers and buttons for the
  properties each robot has.
- Start, pause, stop, return to dock, locate; suction level, water level and cleaning mode.
- Cleaning by room, zone and spot. Rooms are configured by number and name.
- Dock: wash and dry mop pads, empty the dust bin, drain.
- Consumables with reset buttons.
- A read-only status page and JSON API on port 8757.
- Command line tools for setting up: `discover`, `info`, `probe`, `get`, `set`, `action`, `map-probe`.

### Known limits

- No map, room list, live position or cleaning history: the robot only gives these to the cloud.
- Not yet run against a real robot.
