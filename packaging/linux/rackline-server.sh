#!/bin/sh
# Rackline Server commands (version, id, init-admin, recover) run as the service account, so they read the same keys.
BIN=/opt/rackline-server/rackline-server
export DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/rackline/.net
if [ "$(id -u)" = "0" ] && id rackline >/dev/null 2>&1; then
    exec runuser -u rackline -- env DOTNET_BUNDLE_EXTRACT_BASE_DIR="$DOTNET_BUNDLE_EXTRACT_BASE_DIR" "$BIN" "$@"
fi
exec "$BIN" "$@"
