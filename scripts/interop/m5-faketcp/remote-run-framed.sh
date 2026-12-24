#!/usr/bin/env bash
set -u
ROOT=/tmp/tsubasa-m5-framed
PASS='m5-faketcp-loopback-2026'
UDP_PID='' SRV_PID=''
cleanup() {
  [ -n "$SRV_PID" ] && kill -TERM "$SRV_PID" 2>/dev/null
  [ -n "$UDP_PID" ] && kill -TERM "$UDP_PID" 2>/dev/null
  wait "$SRV_PID" 2>/dev/null || true
  wait "$UDP_PID" 2>/dev/null || true
  cd /tmp && rm -rf "$ROOT"
  echo '=== cleanup verification ==='
  date -u +%FT%TZ
  echo "remote_root_exists=$(test -e "$ROOT" && echo yes || echo no)"
  echo 'iptables_output_rules:'
  iptables -w -S OUTPUT
  echo 'tables_with_tsubasa:'
  nft list tables 2>/dev/null | grep -i tsubasa || true
  echo 'remaining_processes:'
  pgrep -af '[M]5FakeTcpHarness|[t]subasa-server -transport faketcp|[u]dp_echo.py 127.0.0.1 45129' || true
  echo 'CLEANUP_DONE'
}
trap cleanup EXIT
echo '=== pre rules ==='
iptables -w -S OUTPUT
echo '=== start udp echo ==='
python3 "$ROOT/udp_echo.py" 127.0.0.1 45129 > "$ROOT/udp-echo.log" 2>&1 &
UDP_PID=$!
sleep 0.5
echo '=== start upstream fake-TCP server ==='
TSUBASA_PASSWORD="$PASS" "$ROOT/upstream/tsubasa-server" -transport faketcp -listen 127.0.0.1:45125 -upstream 127.0.0.1:45129 -window none -v > "$ROOT/upstream-server.log" 2>&1 &
SRV_PID=$!
sleep 1
echo '=== C# framed upstream harness ==='
"$ROOT/harness/M5FakeTcpHarness" upstream --port 45125 --client-port 45126 --password "$PASS"
RC=$?
echo "HARNESS_EXIT=$RC"
sleep 0.5
echo '=== upstream server log ==='
cat "$ROOT/upstream-server.log"
echo '=== udp echo log (tail) ==='
tail -n 20 "$ROOT/udp-echo.log"
exit $RC
