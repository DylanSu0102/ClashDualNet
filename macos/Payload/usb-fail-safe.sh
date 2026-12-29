#!/bin/zsh

state_file="${TMPDIR:-/tmp}/clash-verge-usb-fail-safe.active"
mode_file="$HOME/Library/Application Support/Clash Verge/network-mode"
clash_socket="/var/run/clash-verge-service/users/$(/usr/bin/id -u)/verge-mihomo.sock"

miss_count=0
last_mac=""

is_usb_mode() {
  if [[ ! -f "$mode_file" ]]; then
    return 0
  fi
  local mode
  mode=$(/bin/cat "$mode_file" 2>/dev/null | /usr/bin/tr -d '[:space:]')
  [[ "$mode" != "wifi" ]]
}

has_feth0_iface() {
  /sbin/ifconfig feth0 >/dev/null 2>&1
}

has_usb_network() {
  /sbin/ifconfig feth0 2>/dev/null | /usr/bin/grep -qE 'inet 192\.168\.42\.'
}

get_feth0_mac() {
  /sbin/ifconfig feth0 2>/dev/null | /usr/bin/awk '/ether / {print $2; exit}'
}

flush_clash_connections() {
  if [[ -S "$clash_socket" ]]; then
    /usr/bin/curl \
      --silent \
      --max-time 2 \
      --unix-socket "$clash_socket" \
      -X DELETE \
      http://localhost/connections >/dev/null 2>&1 || true
  fi
}

stop_clash_tun() {
  local payload
  payload=$'{\n  "tun": {\n    "enable": false\n  }\n}'
  /usr/bin/curl \
    --silent \
    --show-error \
    --unix-socket "$clash_socket" \
    -X PUT \
    http://localhost/configs \
    -H 'Content-Type: application/json' \
    --data-binary "$payload" >/dev/null 2>&1 || true
  /usr/bin/osascript -e 'tell application "Clash Verge" to quit' >/dev/null 2>&1 || true
}

while true; do
  if ! is_usb_mode; then
    /bin/rm -f "$state_file"
    miss_count=0
    last_mac=""
  elif has_usb_network; then
    /usr/bin/touch "$state_file"
    miss_count=0
    cur_mac=$(get_feth0_mac)
    if [[ -n "$last_mac" && -n "$cur_mac" && "$cur_mac" != "$last_mac" ]]; then
      flush_clash_connections
    fi
    if [[ -n "$cur_mac" ]]; then
      last_mac="$cur_mac"
    fi
  elif ! has_feth0_iface; then
    # Physical USB unplug: stop immediately to prevent leaking onto Wi-Fi.
    if [[ -e "$state_file" ]]; then
      stop_clash_tun
      /bin/rm -f "$state_file"
    fi
    miss_count=0
    last_mac=""
  else
    # Interface still exists but temporarily lost IPv4 (e.g. configd DHCP drop);
    # allow 2 consecutive polls (~10s) so feth0-scoped-route.sh can self-heal in <=2s.
    if [[ -e "$state_file" ]]; then
      miss_count=$((miss_count + 1))
      if (( miss_count >= 2 )); then
        stop_clash_tun
        /bin/rm -f "$state_file"
        miss_count=0
        last_mac=""
      fi
    fi
  fi
  /bin/sleep 5
done
