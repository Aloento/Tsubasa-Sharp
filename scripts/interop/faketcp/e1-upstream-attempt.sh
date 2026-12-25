#!/usr/bin/env bash
set -u
PASS='faketcp-loopback-2026'
echo '=== date ==='
date -u +%FT%TZ
echo '=== pre rules ==='
iptables -w -S OUTPUT
echo '=== start udp echo ==='
python3 /tmp/tsubasa-faketcp-scripts/udp_echo.py 127.0.0.1 45129 > /tmp/tsubasa-faketcp-udpecho.log 2>&1 &
UDP_PID=$!
echo "udp_pid=$UDP_PID"
sleep 0.5
echo '=== start upstream server ==='
TSUBASA_PASSWORD="$PASS" /tmp/tsubasa-faketcp-upstream/tsubasa-server -transport faketcp -listen 127.0.0.1:45125 -upstream 127.0.0.1:45129 -window none -v > /tmp/tsubasa-faketcp-upstream-server.log 2>&1 &
SRV_PID=$!
echo "server_pid=$SRV_PID"
sleep 1
echo '=== server log (head) ==='
cat /tmp/tsubasa-faketcp-upstream-server.log
echo '=== rules while server up ==='
iptables -w -S OUTPUT
python3 /tmp/tsubasa-faketcp-scripts/raw_watch.py /tmp/tsubasa-faketcp-upstream-watch.txt 30 45125,45126 > /tmp/tsubasa-faketcp-watch.log 2>&1 &
WATCH_PID=$!
echo '=== run C# upstream harness ==='
FAKETCP_DEBUG=1 /tmp/tsubasa-faketcp-harness/FakeTcpHarness upstream --port 45125 --client-port 45126 --password "$PASS"
RC=$?
echo "HARNESS_EXIT=$RC"
echo '=== stop server ==='
kill -TERM "$SRV_PID" 2>/dev/null
for i in 1 2 3 4 5 6 7 8 9 10; do kill -0 "$SRV_PID" 2>/dev/null || break; sleep 0.3; done
wait "$SRV_PID" 2>/dev/null; echo "SERVER_EXIT=$?"
kill "$UDP_PID" 2>/dev/null
wait "$UDP_PID" 2>/dev/null
echo '=== server log (full) ==='
cat /tmp/tsubasa-faketcp-upstream-server.log
kill "$WATCH_PID" 2>/dev/null
wait "$WATCH_PID" 2>/dev/null
echo '=== wire watch ==='
cat /tmp/tsubasa-faketcp-upstream-watch.txt
echo '=== udp echo log ==='
cat /tmp/tsubasa-faketcp-udpecho.log
echo '=== post rules ==='
iptables -w -S OUTPUT
exit $RC

