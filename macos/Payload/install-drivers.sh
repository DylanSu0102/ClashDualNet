#!/bin/bash
# Installs bundled ReRNDISDaemon, rerndisctl, and feth0 self-healing scoped route LaunchDaemon.
set -euo pipefail

if [ "$(id -u)" -ne 0 ]; then
  echo "Error: Please run with sudo." >&2
  exit 1
fi

FORCE=0
if [ "${1:-}" = "--force" ]; then
  FORCE=1
fi

HERE="$(cd "$(dirname "$0")" && pwd)"

RNDIS_LABEL="be.zvz.rerndis.daemon"
RNDIS_BIN_DST="/Library/PrivilegedHelperTools/$RNDIS_LABEL"
RNDIS_PLIST_DST="/Library/LaunchDaemons/$RNDIS_LABEL.plist"
RNDIS_CTL_DST="/usr/local/bin/rerndisctl"

ROUTE_LABEL="com.clashdualnet.feth0-scoped-route"
ROUTE_BIN_DST="/usr/local/sbin/feth0-scoped-route.sh"
ROUTE_PLIST_DST="/Library/LaunchDaemons/$ROUTE_LABEL.plist"

install_rndis=1
if [ "$FORCE" -eq 0 ] && [ -x "$RNDIS_BIN_DST" ] && [ -f "$RNDIS_PLIST_DST" ]; then
  if cmp -s "$HERE/ReRNDISDaemon" "$RNDIS_BIN_DST" && launchctl print "system/$RNDIS_LABEL" >/dev/null 2>&1; then
    install_rndis=0
  fi
fi

if [ "$install_rndis" -eq 1 ]; then
  launchctl bootout "system/$RNDIS_LABEL" 2>/dev/null || true
  for _ in 1 2 3 4 5 6 7 8 9 10; do
    launchctl print "system/$RNDIS_LABEL" >/dev/null 2>&1 || break
    sleep 1
  done

  install -d -o root -g wheel -m 755 /Library/PrivilegedHelperTools
  install -o root -g wheel -m 755 "$HERE/ReRNDISDaemon" "$RNDIS_BIN_DST"
  install -o root -g wheel -m 644 "$HERE/be.zvz.rerndis.daemon.plist" "$RNDIS_PLIST_DST"

  bootstrapped=0
  for _ in 1 2 3 4 5; do
    if launchctl bootstrap system "$RNDIS_PLIST_DST"; then
      bootstrapped=1
      break
    fi
    sleep 2
  done
  if [ "$bootstrapped" -ne 1 ]; then
    echo "Error: Failed to bootstrap $RNDIS_LABEL" >&2
    exit 1
  fi
  launchctl kickstart -k "system/$RNDIS_LABEL" || true
fi

install -d -o root -g wheel -m 755 /usr/local/bin
if [ "$FORCE" -eq 1 ] || [ ! -x "$RNDIS_CTL_DST" ] || ! cmp -s "$HERE/rerndisctl" "$RNDIS_CTL_DST"; then
  install -o root -g wheel -m 755 "$HERE/rerndisctl" "$RNDIS_CTL_DST"
fi

# Install/update self-healing feth0 scoped route daemon
install -d -o root -g wheel -m 755 /usr/local/sbin
install -o root -g wheel -m 755 "$HERE/feth0-scoped-route.sh" "$ROUTE_BIN_DST"
install -o root -g wheel -m 644 "$HERE/com.clashdualnet.feth0-scoped-route.plist" "$ROUTE_PLIST_DST"

if [ "$FORCE" -eq 1 ] || ! launchctl print "system/$ROUTE_LABEL" >/dev/null 2>&1; then
  launchctl bootout "system/$ROUTE_LABEL" 2>/dev/null || true
  launchctl bootstrap system "$ROUTE_PLIST_DST"
else
  launchctl kickstart -k "system/$ROUTE_LABEL" || true
fi

echo "SUCCESS: Installed/verified $RNDIS_LABEL and $ROUTE_LABEL"
