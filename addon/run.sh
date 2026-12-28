#!/usr/bin/with-contenv bashio
# The bridge reads the add-on options from /data/options.json itself. All this
# script adds is the broker Home Assistant provides, which is not in that file.
# Environment variables win over the options file, so the broker's settings are
# only exported where the user did not give their own.

set -e

export DREAME_DATA_DIR=/data

if bashio::services.available mqtt ; then
  if ! bashio::config.has_value mqtt_host ; then
    export DREAME_MQTT_HOST="$(bashio::services mqtt 'host')"
    if ! bashio::config.has_value mqtt_port ; then
      export DREAME_MQTT_PORT="$(bashio::services mqtt 'port')"
    fi
    if ! bashio::config.has_value mqtt_username ; then
      export DREAME_MQTT_USER="$(bashio::services mqtt 'username')"
      export DREAME_MQTT_PASSWORD="$(bashio::services mqtt 'password')"
    fi
  fi
fi

if bashio::config.has_value http_port ; then
  if [ "$(bashio::config http_port)" != "8757" ]; then
    bashio::log.warning "http_port is $(bashio::config http_port); the sidebar panel only works on port 8757"
  fi
fi

# Show the resulting configuration, with anything sensitive masked.
env | grep '^DREAME_' | sed -r 's/_(TOKEN|PASSWORD|ROBOTS)=.*/_\1=REDACTED/'

cd /app
exec /app/dreame2mqtt serve
