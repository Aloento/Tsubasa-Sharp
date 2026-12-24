#!/usr/bin/env bash
# Run ON the E2 remote host as ubuntu. Everything this script creates lives under
# /tmp/tsubasa-tun, plus one uniquely named TUN interface (default tsubasa-m0tun)
# and its isolated 10.253.0.0/30 connected route. It never changes the default
# route, DNS, firewall, NetworkManager, SSH/Mesh or any existing interface.
set -u -o pipefail

BASE=/tmp/tsubasa-tun
LOGS="$BASE/logs"
TUN=tsubasa-m0tun
BIN="$BASE/publish/TunRealExample"
CLIENT="$BASE/client.py"
LOCAL_IP=10.253.0.1
PEER_IP=10.253.0.2
PORT=29123
PAYLOAD_BYTES="${PAYLOAD_BYTES:-65536}"
TIMEOUT_SECONDS="${TIMEOUT_SECONDS:-45}"
RUN_LABEL="${RUN_LABEL:-run}"
HARNESS_LOG="$LOGS/harness-${RUN_LABEL}.log"
BASELINE_LOG="$LOGS/baseline-${RUN_LABEL}.txt"
AFTER_LOG="$LOGS/after-${RUN_LABEL}.txt"

mkdir -p "$LOGS"

cleanup() {
  # Trap for SIGINT/SIGTERM/premature exit: remove only our uniquely named interface.
  sudo -n ip link del "$TUN" 2>/dev/null || true
}
trap cleanup EXIT

snapshot_common() {
  echo "== whoami =="; whoami; id
  echo "== ip -br link =="; ip -br link
  echo "== ip -br addr =="; ip -br addr
  echo "== ip route show table all =="; ip route show table all
  echo "== ip -d link show dev $TUN =="
  ip -d link show dev "$TUN" 2>&1 || true
  echo "== ip -4 route show 10.253.0.0/30 =="
  ip -4 route show 10.253.0.0/30 2>&1 || true
  echo "== ip -4 addr show dev $TUN =="
  ip -4 addr show dev "$TUN" 2>&1 || true
}

{
  echo "== run label =="; echo "$RUN_LABEL"
  echo "== utc time =="; date -u +%FT%TZ
  snapshot_common
  echo "== /tmp/tsubasa-tun layout =="; find "$BASE" -maxdepth 3 -printf "%y %s %p\n" | sort
} > "$BASELINE_LOG" 2>&1

echo "== harness: $BIN (label=$RUN_LABEL payload=$PAYLOAD_BYTES timeout=$TIMEOUT_SECONDS) =="
set +e
sudo -n timeout --kill-after=5s --signal=TERM "$((TIMEOUT_SECONDS + 25))s" \
  "$BIN" --tun "$TUN" --local "$LOCAL_IP" --peer "$PEER_IP" --port "$PORT" \
  --client "$CLIENT" --payload "$PAYLOAD_BYTES" --timeout "$TIMEOUT_SECONDS" 2>&1 | tee "$HARNESS_LOG"
harness_rc=${PIPESTATUS[0]}
set -e
echo "HARNESS_EXIT=$harness_rc" >> "$HARNESS_LOG"

# The harness normally removes the TUN itself. Belt and braces for a killed harness:
# delete only our uniquely named interface if it still exists.
if ip link show dev "$TUN" >/dev/null 2>&1; then
  echo "POST-HARNESS: interface $TUN still exists; wrapper runs sudo -n ip link del $TUN" | tee -a "$HARNESS_LOG"
  sudo -n ip link del "$TUN" 2>&1 | tee -a "$HARNESS_LOG"
fi

{
  echo "== run label =="; echo "$RUN_LABEL"
  echo "== utc time =="; date -u +%FT%TZ
  snapshot_common
  echo "== leftover process check (TunRealExample / client.py) =="
  pgrep -af "[T]unRealExample" || echo "OK: no TunRealExample process"
  pgrep -af "[c]lient.py" || echo "OK: no client.py process"
  echo "== /tmp/tsubasa-tun layout (logs remain until fetched, then removed) =="
  find "$BASE" -maxdepth 3 -printf "%y %s %p\n" | sort
  echo "== harness exit =="; echo "$harness_rc"
} > "$AFTER_LOG" 2>&1

echo "WRAPPER_DONE harness_rc=$harness_rc label=$RUN_LABEL"
exit "$harness_rc"
