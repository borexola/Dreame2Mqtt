#!/usr/bin/env bash
# End-to-end check of the cloud stand-in, without a robot, without Home
# Assistant and without Dreame's certificate: throwaway certificates, a
# throwaway Mosquitto, the pretend robot (`dreame2mqtt simulate --cloud`) and
# the bridge, all from the given Docker image. Builds nothing.
#
# The containers share a Docker network of their own that has no way out, and
# publish no port, so nothing outside this machine is touched or reachable.
#
# Needs docker, openssl and python3. Usage: tools/e2e-cloud.sh [image]   (default dreame2mqtt:dev)
set -u
IMAGE="${1:-dreame2mqtt:dev}"
RUN="d2mcloud$$"
BASE=dreame2mqtt/412345678
WORK="$(mktemp -d)"
fail=0

cleanup() {
  exec 3>&- 2>/dev/null
  docker rm -fv "$RUN-broker" "$RUN-sim" "$RUN-other" "$RUN-bridge" "$RUN-listen" >/dev/null 2>&1
  docker network rm "$RUN" >/dev/null 2>&1
  rm -rf "$WORK"
}
trap cleanup EXIT
chmod 755 "$WORK"

# --- Certificates shaped like Dreame's: root, intermediate, and a leaf for "client" without a host name ---
mkdir "$WORK/certs"
(
  cd "$WORK/certs" || exit 1
  openssl req -x509 -newkey rsa:2048 -nodes -keyout root.key -out root.pem -days 30 -subj "/CN=GlobalSign Root CA" \
    -addext "basicConstraints=critical,CA:TRUE"
  openssl req -newkey rsa:2048 -nodes -keyout middle.key -out middle.csr -subj "/CN=GlobalSign Organization Validation CA"
  printf 'basicConstraints=critical,CA:TRUE\n' > middle.ext
  openssl x509 -req -in middle.csr -CA root.pem -CAkey root.key -CAcreateserial -days 30 -extfile middle.ext -out middle.pem
  openssl req -newkey rsa:2048 -nodes -keyout leaf8.key -out leaf.csr -subj "/CN=client"
  openssl rsa -in leaf8.key -traditional -out key.pem
  printf 'basicConstraints=CA:FALSE\n' > leaf.ext
  openssl x509 -req -in leaf.csr -CA middle.pem -CAkey middle.key -CAcreateserial -days 30 -extfile leaf.ext -out leaf.pem
  cat leaf.pem middle.pem > certificate.pem
) >"$WORK/openssl.log" 2>&1
[ -s "$WORK/certs/certificate.pem" ] && [ -s "$WORK/certs/key.pem" ] || { cat "$WORK/openssl.log"; echo "making certificates failed"; exit 1; }

# What the bridge gets, and what the pretend robot gets. Readable for the image's own user; they are worth nothing.
mkdir "$WORK/bridge" "$WORK/robot"
cp "$WORK/certs/root.pem" "$WORK/robot/"
chmod 755 "$WORK/bridge" "$WORK/robot"; chmod 644 "$WORK/robot/root.pem"
give_certificates() { cp "$WORK/certs/certificate.pem" "$WORK/certs/key.pem" "$WORK/bridge/"; chmod 644 "$WORK/bridge/"*; }

printf 'listener 1883\nallow_anonymous true\n' > "$WORK/mosquitto.conf"; chmod 644 "$WORK/mosquitto.conf"

docker network create --internal "$RUN" >/dev/null || exit 1
docker run -d --name "$RUN-broker" --network "$RUN" -v "$WORK/mosquitto.conf:/mosquitto/config/mosquitto.conf:ro" eclipse-mosquitto:2 >/dev/null || exit 1

sub() { docker exec "$RUN-broker" mosquitto_sub -h 127.0.0.1 -t "$1" -C 1 -W "${2:-5}" 2>/dev/null; }
pub() { docker exec "$RUN-broker" mosquitto_pub -h 127.0.0.1 -t "$1" -m "$2"; }
http() { docker exec "$RUN-broker" wget -qO- "http://$RUN-bridge:8757$1" 2>/dev/null; }
logs() { docker logs "$1" 2>&1; }
check() { # name, actual, expected substring
  if [[ "$2" == *"$3"* ]]; then echo "ok    $1"; else echo "FAIL  $1: wanted '$3', got '${2:0:300}'"; fail=1; fi
}
state() { sub $BASE/state | python3 -c "import sys,json; print(json.dumps(json.load(sys.stdin).get('$1'), separators=(',', ':')))" 2>/dev/null | sed 's/^"//; s/"$//'; }
wait_for() { # seconds, command that succeeds once it is so
  local end=$((SECONDS + $1)); shift
  until "$@"; do [ $SECONDS -ge $end ] && return 1; sleep 0.3; done
}
is_state() { [ "$(state "$1")" = "$2" ]; }
is_available() { [ "$(sub $BASE/availability 1)" = "$1" ]; }
has_log() { logs "$1" | grep -qF -- "$2"; }
has_http() { http "$1" | grep -qF -- "$2"; }
has_png() { docker exec "$RUN-broker" mosquitto_sub -h 127.0.0.1 -t "$1" -C 1 -W 3 -N 2>/dev/null | head -c 4 | od -An -tx1 | tr -d ' \n' | grep -q '^89504e47$'; }
robot() { # name, device id, where it connects to
  docker run -i --name "$1" --network "$RUN" -v "$WORK/robot:/certs:ro" "$IMAGE" \
    simulate --cloud --host "$3" --ca /certs/root.pem --device-id "$2"
}

# --- Listening only -------------------------------------------------------------
give_certificates
docker run -d --name "$RUN-listen" --network "$RUN" -v "$WORK/bridge:/share/dreame2mqtt:ro" "$IMAGE" cloud-listen >/dev/null
robot "$RUN-sim" 412345678 "$RUN-listen" </dev/null >/dev/null 2>&1 &
wait_for 30 has_log "$RUN-listen" "/status/412345678/"; sleep 1
check "listen: the robot introduces itself" "$(logs "$RUN-listen")" '"method":"dev_start"'
check "listen: it subscribes"               "$(logs "$RUN-listen")" 'subscribe topic="/ctrl/412345678/"'
check "listen: its questions are answered"  "$(logs "$RUN-listen")" 'sent topic="/result/412345678/"'
check "listen: no command is sent"          "$(logs "$RUN-listen" | grep -c 'sent topic="/ctrl/')" 0
docker stop -t 8 "$RUN-listen" >/dev/null
check "listen: clean exit"                  "$(docker inspect -f '{{.State.ExitCode}}' "$RUN-listen")" 0
docker rm -fv "$RUN-sim" "$RUN-listen" >/dev/null
wait

# --- The bridge, at first without certificate files --------------------------------
rm "$WORK/bridge/"*
mkdir -p "$WORK/data"
docker run --rm -v "$WORK/data:/data" alpine chown 1000:1000 /data >/dev/null
start_bridge() {
  # Read only every five minutes: what shows up sooner was reported by the robot.
  docker run -d --name "$RUN-bridge" --network "$RUN" -v "$WORK/bridge:/share/dreame2mqtt:ro" \
    -v "$WORK/data:/data" \
    -e DREAME_CONNECTION=cloud -e DREAME_DEVICE_ID=412345678 -e DREAME_NAME="Dreame L10s Ultra" \
    -e DREAME_ROOMS="1=Kitchen,2=Living room" -e DREAME_POLL_SECONDS=300 \
    -e DREAME_MQTT_HOST="$RUN-broker" "$IMAGE" >/dev/null
}
start_bridge
wait_for 20 has_log "$RUN-bridge" "there is no file"
check "missing certificate is said plainly" "$(logs "$RUN-bridge")" "there is no file /share/dreame2mqtt/certificate.pem"
check "missing certificate on the api"      "$(http /api/cloud)" '"listening":false'
check "the bridge runs all the same"        "$(http /api/health)" '"status":"ok"'
docker rm -fv "$RUN-bridge" >/dev/null

give_certificates
start_bridge
mkfifo "$WORK/orders"
exec 3<>"$WORK/orders"   # what is written here, the pretend robot reads
robot "$RUN-sim" 412345678 "$RUN-bridge" <"$WORK/orders" >/dev/null 2>&1 &
wait_for 40 is_available online

check "robot availability"   "$(sub $BASE/availability)" online
DISC="$(sub homeassistant/device/dreame2mqtt_412345678/config)"
check "discovery: vacuum id" "$DISC" '"default_entity_id":"vacuum.dreame_l10s_ultra"'
check "discovery: model"     "$DISC" '"model":"dreame.vacuum.r2228o"'
check "discovery: firmware"  "$DISC" '"sw_version":"4.3.9_3407"'
echo "      $(echo "$DISC" | python3 -c "import sys,json; print(len(json.load(sys.stdin)['components']), 'entities announced')")"
check "state: paused"        "$(state state)" paused
check "state: battery"       "$(state battery)" 100
check "attributes"           "$(sub $BASE/attributes)" '"connection":"cloud"'
check "discovery: map camera" "$DISC" '"platform":"camera"'
check "discovery: map topic"  "$DISC" "\"topic\":\"$BASE/map\""

# The map picture: drop a saved-map list into the uploads folder, as a robot
# would have uploaded it, and the publisher draws it onto the map topic.
MAPDIR="$WORK/data/uploads/iot/tmp/000000/ali_dreame/uid123/412345678"
mkdir -p "$MAPDIR"
chmod 755 "$MAPDIR"
python3 - "$MAPDIR/9" <<'PY'
# (writes the saved-map list as a robot would have uploaded it)
import base64, json, struct, sys, zlib
raw = bytearray(27)
struct.pack_into("<H", raw, 0, 5)      # map id
raw[4] = ord('I')
struct.pack_into("<H", raw, 17, 50)    # grid, mm
struct.pack_into("<H", raw, 19, 2)     # width
struct.pack_into("<H", raw, 21, 2)     # height
raw += bytes([255, 0, 0, 255])
info = {"seg_inf": {"1": {"name": "Hall"}}}
blob = base64.b64encode(zlib.compress(bytes(raw) + json.dumps(info).encode())).decode()
json.dump({"curr_id": "5", "mapstr": [{"id": 1, "name": "Home", "map": blob}]}, open(sys.argv[1], "w"))
PY
wait_for 20 has_png "$BASE/map"
check "map picture published" "$(docker exec "$RUN-broker" mosquitto_sub -h 127.0.0.1 -t "$BASE/map" -C 1 -W 5 -N 2>/dev/null | head -c 4 | od -An -tx1 | tr -d ' \n')" "89504e47"
check "map room names"        "$(logs "$RUN-bridge" | grep -m1 'room names from its map')" '1=Hall'
wait_for 20 is_state segments '{"1":"Kitchen","2":"Living room"}'
check "state: segments from map" "$(state segments)" '{"1":"Kitchen","2":"Living room"}'
check "api: connection"      "$(http /api/robots)" '"connection":"cloud"'
check "docker health cmd"    "$(docker exec "$RUN-bridge" /app/dreame2mqtt health; echo rc=$?)" rc=0

pub $BASE/command stop;            wait_for 10 is_state state idle;       check "stop -> idle"       "$(state state)" idle
pub $BASE/command start;           wait_for 10 is_state state cleaning;   check "start -> cleaning"  "$(state state)" cleaning
pub $BASE/command return_to_base;  wait_for 10 is_state state docked;     check "return -> docked"   "$(state state)" docked
pub $BASE/set_fan_speed quiet;     wait_for 10 is_state fan_speed quiet;  check "fan speed -> quiet" "$(state fan_speed)" quiet
pub $BASE/clean_segments '["2"]';  wait_for 10 is_state state cleaning;   check "clean room 2"       "$(state state)" cleaning
wait_for 5 has_log "$RUN-sim" 'selects'
check "room task reached the robot" "$(logs "$RUN-sim")" '{\"selects\":[[2,1,'

sleep 3   # past the reads that follow a command
echo "set 3.1 55" >&3
wait_for 5 is_state battery 55; check "push update: battery -> 55" "$(state battery)" 55

robot "$RUN-other" 498765432 "$RUN-bridge" </dev/null >/dev/null 2>&1 &
wait_for 20 has_http /api/cloud '"model":"dreame.vacuum.r2228o"'
check "unknown robot is listed"       "$(http /api/cloud)" '"device_id":"498765432"'
check "unknown robot is not bridged"  "$(sub dreame2mqtt/498765432/availability 2)x" x
check "unknown robot has no topics"   "$(docker exec "$RUN-broker" mosquitto_sub -h 127.0.0.1 -t '#' -v -W 2 2>/dev/null | grep -c 498765432)" 0

echo "reconnect" >&3
sleep 4
check "a short dropout goes unnoticed" "$(sub $BASE/availability)" online

docker stop -t 5 "$RUN-sim" >/dev/null
wait_for 60 is_available offline
check "robot gone -> unavailable" "$(sub $BASE/availability)" offline
docker start "$RUN-sim" >/dev/null
wait_for 40 is_available online
check "robot back -> available"   "$(sub $BASE/availability)" online

docker restart -t 8 "$RUN-bridge" >/dev/null
wait_for 40 is_available online
check "bridge restart -> available" "$(sub $BASE/availability)" online

check "no password in the bridge log" "$(logs "$RUN-bridge" | grep -c simulated-robot1)" 0
check "no key in the bridge log"      "$(logs "$RUN-bridge" | grep -c 'PRIVATE KEY')" 0

docker stop -t 8 "$RUN-bridge" >/dev/null
check "clean shutdown: bridge offline" "$(sub dreame2mqtt/bridge/status)" offline
check "clean shutdown: exit code"      "$(docker inspect -f '{{.State.ExitCode}}' "$RUN-bridge")" 0

echo "--- pretend robot log ---"; logs "$RUN-sim" | tail -15
echo "--- bridge log ---"; logs "$RUN-bridge" | tail -40
[ $fail = 0 ] && echo "ALL OK" || echo "SOME CHECKS FAILED"
exit $fail
