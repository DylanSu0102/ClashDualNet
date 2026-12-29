#!/bin/sh

LOG_FILE="/var/log/rerndis.log"
IFACE="feth0"
PEER="feth1"

is_rerndis_link_active() {
  /sbin/ifconfig "$IFACE" 2>/dev/null | /usr/bin/grep -q "status: active" || return 1
  /sbin/ifconfig "$PEER" 2>/dev/null | /usr/bin/head -n 1 | /usr/bin/grep -q "UP.*RUNNING" || return 1
  return 0
}

is_iface_up() {
  /sbin/ifconfig "$IFACE" 2>/dev/null | /usr/bin/head -n 1 | /usr/bin/grep -q "<.*UP"
}

get_iface_ip() {
  /sbin/ifconfig "$IFACE" 2>/dev/null | /usr/bin/awk '/inet / {print $2; exit}'
}

get_latest_session_lease() {
  if [ ! -r "$LOG_FILE" ]; then
    return 0
  fi
  /usr/bin/awk '
    /virtual interface feth0 (up|removed)/ { ip="" }
    /feth0: DHCP lease / {
      for (i=1; i<=NF; i++) {
        if ($i=="lease" && i<NF) {
          ip=$(i+1)
        }
      }
    }
    END { if (ip != "") print ip }
  ' "$LOG_FILE" 2>/dev/null
}

get_gateway() {
  ip="$1"
  prefix=$(printf '%s\n' "$ip" | /usr/bin/awk -F. '{print $1"."$2"."$3"."}')
  gw=""
  if [ -r "$LOG_FILE" ]; then
    gw=$(/usr/bin/grep "feth0: published DNS " "$LOG_FILE" 2>/dev/null | /usr/bin/tail -n 1 | /usr/bin/awk '{for (i=1; i<=NF; i++) if ($i=="DNS") {print $(i+1); exit}}')
  fi
  case "$gw" in
    "${prefix}"*)
      printf '%s\n' "$gw"
      ;;
    *)
      if [ "$prefix" = "192.168.42." ]; then
        printf '%s\n' "192.168.42.129"
      else
        printf '%s129\n' "$prefix"
      fi
      ;;
  esac
}

ensure_scoped_route() {
  if ! is_rerndis_link_active; then
    return 0
  fi

  ip=$(get_iface_ip)
  if [ -z "$ip" ] || ! is_iface_up; then
    lease_ip=$(get_latest_session_lease)
    if [ -z "$lease_ip" ]; then
      return 0
    fi
    /sbin/ifconfig "$IFACE" inet "$lease_ip" netmask 255.255.255.0 up >/dev/null 2>&1 || true
    ip="$lease_ip"
  fi

  gw=$(get_gateway "$ip")
  if [ -z "$gw" ]; then
    return 0
  fi

  out=$(/sbin/route -n get -ifscope "$IFACE" 1.1.1.1 2>/dev/null || true)
  if printf '%s\n' "$out" | /usr/bin/grep -q "interface: ${IFACE}$" && \
     printf '%s\n' "$out" | /usr/bin/grep -q "gateway: ${gw}$"; then
    return 0
  fi

  /sbin/route -n delete -ifscope "$IFACE" default >/dev/null 2>&1 || true
  /sbin/route -n add -ifscope "$IFACE" default "$gw" >/dev/null 2>&1 || true
}

while true; do
  ensure_scoped_route
  /bin/sleep 2
done
