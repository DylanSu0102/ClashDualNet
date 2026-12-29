#!/bin/bash
# Removes bundled ReRNDISDaemon, rerndisctl, and feth0 self-healing scoped route LaunchDaemon.
set -euo pipefail

if [ "$(id -u)" -ne 0 ]; then
  echo "Error: Please run with sudo." >&2
  exit 1
fi

ROUTE_LABEL="com.clashdualnet.feth0-scoped-route"
RNDIS_LABEL="be.zvz.rerndis.daemon"

launchctl bootout "system/$ROUTE_LABEL" 2>/dev/null || true
rm -f "/Library/LaunchDaemons/$ROUTE_LABEL.plist" "/usr/local/sbin/feth0-scoped-route.sh"

launchctl bootout "system/$RNDIS_LABEL" 2>/dev/null || true
if [ -x "/Library/PrivilegedHelperTools/$RNDIS_LABEL" ]; then
  "/Library/PrivilegedHelperTools/$RNDIS_LABEL" cleanup || true
fi
rm -f "/Library/LaunchDaemons/$RNDIS_LABEL.plist" "/Library/PrivilegedHelperTools/$RNDIS_LABEL" /usr/local/bin/rerndisctl

echo "SUCCESS: Uninstalled $RNDIS_LABEL and $ROUTE_LABEL"
