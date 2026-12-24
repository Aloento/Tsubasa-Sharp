#!/usr/bin/env bash
set -u
cd /tmp/tsubasa-netem || { printf "97\n" > /tmp/tsubasa-netem/run.exit; exit 97; }
timeout --signal=TERM --kill-after=15s 600 python3 /tmp/tsubasa-netem/netem_bench.py "$@" > /tmp/tsubasa-netem/run.log 2>&1
rc=$?
printf "%s\n" "$rc" > /tmp/tsubasa-netem/run.exit.tmp
mv /tmp/tsubasa-netem/run.exit.tmp /tmp/tsubasa-netem/run.exit
exit "$rc"
