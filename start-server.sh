#!/bin/sh
set -eu
cd -- "$(dirname -- "$0")"

if [ ! -f state/server.json ]; then
    host=${1:-}
    if [ -z "$host" ]; then
        printf 'Public IP or DNS hostname: '
        read -r host
    fi
    port=${2:-8443}
    set -- --public-host "$host" --port "$port" --devices 'Устройство 1' 'Устройство 2' 'Устройство 3' 'Устройство 4' 'Устройство 5'
    if [ -f release.public.xml ]; then
        set -- "$@" --update-key release.public.xml
    fi
    umask 077
    python3 -I -S relay.py init "$@"
fi
exec python3 -I -S relay.py serve
