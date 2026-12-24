# Evidence — M0/G0 UDP batch I/O benchmark (Linux loopback, E1)

- Run finished (UTC): 2026-12-24 00:49:15 UTC (started 2026-12-24 00:48:59 UTC; duration 16.36 s)
- Label: e1-loopback; recorded commit: 996383f769c981d3b448294818d00b1e132d8107; commitDirty: true; git HEAD: 996383f769c981d3b448294818d00b1e132d8107
- Raw artifacts: [result.json](../benchmarks/udp-io/stream/result.json), [summary.md](../benchmarks/udp-io/stream/summary.md), `run.log`

## Claim and result

2 of 4 tested payload/batch combinations achieved higher median pps with sendmmsg/recvmmsg batching than with per-packet sendto/recvfrom (speedup 0.91x–1.20x). This run does not establish the M0/G0 claim that batch I/O pps is clearly above the per-packet syscall baseline; note the kernel-bound limitation below. These are actual measurements from the C# libc P/Invoke PoC in src/TsubasaSharp.UdpIoBench, produced on E1 during this run; no numbers are simulated or copied from another run.

| Payload (B) | Batch | Per-packet median pps | Batched median pps | Speedup | Per-packet → batch syscalls/message |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 32 | 26,132 | 25,738 | 0.98× | 2.0000 → 0.0625 |
| 64 | 64 | 26,132 | 23,743 | 0.91× | 2.0000 → 0.0313 |
| 1200 | 32 | 21,658 | 24,159 | 1.12× | 2.0000 → 0.0625 |
| 1200 | 64 | 21,658 | 25,956 | 1.20× | 2.0000 → 0.0313 |

Data-integrity checks: all 6 workload self-tests passed; all 30 timed samples had messagesSent == messagesReceived and bytesSent == bytesReceived; each sample had bytesSent == messagesSent * payloadBytes and totalSyscalls == sendSyscalls + recvSyscalls. Raw per-sample counters are in result.json.

Outcome: syscall counts fell as designed, but median pps did not improve in every tested case. This run is a real measurement of the tested topology and does not, by itself, satisfy the G0 batching-pps criterion.

### Per-sample pps

| Payload (B) | Mode | Batch | Samples in order (pps) | Median pps | Min–max pps |
| ---: | --- | ---: | --- | ---: | ---: |
| 64 | per-packet | 1 | 24,844, 26,132, 26,963, 25,880, 27,739 | 26,132 | 24,844–27,739 |
| 64 | batch | 32 | 25,738, 24,503, 29,767, 23,780, 30,971 | 25,738 | 23,780–30,971 |
| 64 | batch | 64 | 23,607, 23,522, 23,973, 23,743, 30,661 | 23,743 | 23,522–30,661 |
| 1200 | per-packet | 1 | 24,575, 21,638, 21,658, 21,658, 21,344 | 21,658 | 21,344–24,575 |
| 1200 | batch | 32 | 25,886, 23,587, 24,363, 23,695, 24,159 | 24,159 | 23,587–25,886 |
| 1200 | batch | 64 | 21,890, 25,885, 26,644, 25,956, 26,218 | 25,956 | 21,890–26,644 |

## Environment (from raw JSON)

- CPU: AMD EPYC 7551 32-Core Processor; 2 logical CPUs online (0-1); cgroup cpuset 0-1
- CPU affinity: sender requested 0 observed 0→0, receiver requested 1 observed 1; allowed at start 0-1, after pin 0, at end 0
- Memory: 952 MiB total; available 378 MiB at start → 374 MiB at end
- Load average: 0.24 0.18 0.17 1/206 382455 → 0.56 0.26 0.19 1/207 382492
- OS: Ubuntu 24.04.5 LTS (version 24.04); kernel 7.0.0-1013-oracle; machine Aloento-AMD-SJ-1; architecture X64
- Runtime: .NET 11.0.1; Environment.Version 11.0.1; RID linux-x64; X64/X64; 64-bit=true
- Commit: 996383f769c981d3b448294818d00b1e132d8107; commitDirty=true; label e1-loopback
- Publish toolchain: .NET SDK 11.0.101 at %USERPROFILE%\.dotnet\dotnet.exe on the Windows host, self-contained linux-x64 publish
- Parameters: mode=stream; payloads=64,1200; batchSizes=32,64; samples=5; warmupTargetMs=300; sampleTargetMs=400; bufferBytesRequested=1048576; streamWindowMessages=320; streamFlowCheckMessages=64
- Host staging: /tmp/tsubasa-udpio only; no system packages were installed and no config/services were changed.

## Remote host preflight

The runner refused to execute if /tmp/tsubasa-udpio already existed or a benchmark process was present. Preflight exit code 0; output:

~~~text
uname: Linux 7.0.0-1013-oracle x86_64
os_pretty: Ubuntu 24.04.5 LTS
cpu_model: AMD EPYC 7551 32-Core Processor
nproc: 2
cgroup_cpuset: 0-1
mem_kb: 974968
dotnet: absent
timeout: /usr/bin/timeout
tar: /usr/bin/tar
REMOTE_ROOT_CREATED: /tmp/tsubasa-udpio
~~~

## Commands executed

Working directory: <repo>. The runner invoked child processes with ProcessStartInfo.ArgumentList; command lines below are equivalent PowerShell forms. For SSH steps, the angle-bracket placeholder is the single multiline remote command argument shown in the following fenced block.

### Publish (local Windows host)

~~~powershell
& '%USERPROFILE%\.dotnet\dotnet.exe' publish '<repo>\src\TsubasaSharp.UdpIoBench\TsubasaSharp.UdpIoBench.csproj' -c Release -r linux-x64 --self-contained true --nologo -v minimal -o '<repo>\artifacts\udp-io\publish-linux-x64'
~~~

Published 201 files (84,291,692 bytes); archive size 36,708,458 bytes.

### Archive

~~~powershell
& 'C:\WINDOWS\system32\tar.exe' -czf '<repo>\artifacts\udp-io\publish-linux-x64.tar.gz' -C '<repo>\artifacts\udp-io\publish-linux-x64' .
~~~

### Preflight SSH

~~~powershell
ssh -i '<ssh-key-path>' -o BatchMode=yes -o ConnectTimeout=10 -o IdentitiesOnly=yes <ssh-target> "<preflight script below>"
~~~

~~~bash
set -eu
root=/tmp/tsubasa-udpio
if ls -d "$root" >/dev/null 2>&1; then
  echo "REMOTE_ROOT_EXISTS: refusing to reuse or delete it"
  ls -ld "$root" 2>&1 || true
  exit 77
fi
if pgrep -af "[T]subasaSharp.UdpIoBench" >/dev/null 2>&1; then
  echo "LEFTOVER_BENCH_PROCESS: refusing to run"
  pgrep -af "[T]subasaSharp.UdpIoBench" || true
  exit 78
fi
echo "uname: $(uname -srm)"
echo "os_pretty: $(. /etc/os-release; printf "%s" "$PRETTY_NAME")"
echo "cpu_model: $(awk -F: '/^model name/{sub(/^[ \t]+/, "", $2); print $2; exit}' /proc/cpuinfo)"
echo "nproc: $(nproc)"
echo "cgroup_cpuset: $(cat /sys/fs/cgroup/cpuset.cpus.effective 2>/dev/null || echo unavailable)"
echo "mem_kb: $(awk '/^MemTotal:/{print $2}' /proc/meminfo)"
echo "dotnet: $(command -v dotnet 2>/dev/null || echo absent)"
echo "timeout: $(command -v timeout)"
echo "tar: $(command -v tar)"
umask 077
mkdir -m 700 "$root"
echo "REMOTE_ROOT_CREATED: $root"
~~~

### Copy publish archive (SCP)

~~~powershell
scp -B -o BatchMode=yes -o ConnectTimeout=10 -o IdentitiesOnly=yes -i '<ssh-key-path>' '<repo>\artifacts\udp-io\publish-linux-x64.tar.gz' '<ssh-target>/tmp/tsubasa-udpio/publish.tar.gz'
~~~

### Run benchmark on E1

~~~powershell
ssh -i '<ssh-key-path>' -o BatchMode=yes -o ConnectTimeout=10 -o IdentitiesOnly=yes <ssh-target> "<benchmark script below>"
~~~

~~~bash
set -eu
umask 077
export DOTNET_EnableDiagnostics=0
root=/tmp/tsubasa-udpio
cleanup() { rm -rf -- "$root"; }
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM HUP
cd "$root"
tar -xzf publish.tar.gz
rm -f publish.tar.gz
chmod -R u+rwX .
chmod u+x ./TsubasaSharp.UdpIoBench
set +e
timeout --signal=TERM --kill-after=5s 36s ./TsubasaSharp.UdpIoBench --json "$root/result.json" --commit '996383f769c981d3b448294818d00b1e132d8107' --commit-dirty --mode stream --label 'e1-loopback' --payloads '64,1200' --batch-sizes '32,64' --samples 5 --warmup-ms 300 --sample-ms 400 --buffer-bytes 1048576 --cpu 0 > "$root/stdout.log" 2> "$root/stderr.log"
rc=$?
set -e
{
  echo '----- remote app stdout -----'
  cat "$root/stdout.log" 2>/dev/null || true
  echo '----- remote app stderr -----'
  cat "$root/stderr.log" 2>/dev/null || true
  echo "----- remote app exit: $rc -----"
} >&2
if [ "$rc" -ne 0 ]; then exit "$rc"; fi
if [ ! -s "$root/result.json" ]; then echo 'result.json missing or empty' >&2; exit 90; fi
cat "$root/result.json"
~~~

Remote app argv recorded in result.json.commandLine:

~~~text
./TsubasaSharp.UdpIoBench --json /tmp/tsubasa-udpio/result.json --commit 996383f769c981d3b448294818d00b1e132d8107 --commit-dirty --mode stream --label e1-loopback --payloads 64,1200 --batch-sizes 32,64 --samples 5 --warmup-ms 300 --sample-ms 400 --buffer-bytes 1048576 --cpu 0
~~~

### Cleanup verification SSH

~~~powershell
ssh -i '<ssh-key-path>' -o BatchMode=yes -o ConnectTimeout=10 -o IdentitiesOnly=yes <ssh-target> "<cleanup verification script below>"
~~~

~~~bash
set -u
root=/tmp/tsubasa-udpio
rc=0
if [ -e "$root" ]; then
  echo "NOTE remote root present before verification cleanup"
  rm -rf -- "$root"
fi
if pgrep -af "[T]subasaSharp.UdpIoBench" >/dev/null 2>&1; then
  echo "NOTE bench process present before verification cleanup"
  pgrep -af "[T]subasaSharp.UdpIoBench" || true
  pkill -TERM -f "[T]subasaSharp.UdpIoBench" || true
  sleep 1
  if pgrep -af "[T]subasaSharp.UdpIoBench" >/dev/null 2>&1; then
    pkill -KILL -f "[T]subasaSharp.UdpIoBench" || true
    sleep 0.2
  fi
fi
if ls -d "$root" >/dev/null 2>&1; then
  echo "REMOTE_ROOT_PRESENT"
  ls -ld "$root" 2>&1 || true
  rc=1
else
  echo "REMOTE_ROOT_ABSENT (ls -d $root exited nonzero)"
fi
if pgrep -af "[T]subasaSharp.UdpIoBench" >/dev/null 2>&1; then
  echo "BENCH_PROCESS_PRESENT"
  pgrep -af "[T]subasaSharp.UdpIoBench" || true
  rc=1
else
  echo "NO_BENCH_PROCESS"
fi
exit "$rc"
~~~

Cleanup verification exit code: 0; stdout:

~~~text
REMOTE_ROOT_ABSENT (ls -d /tmp/tsubasa-udpio exited nonzero)
NO_BENCH_PROCESS
~~~

## Reproduce

From <repo>:

~~~powershell
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/stream' -EvidencePath 'docs/dev/evidence/udp-io-stream-m0.md' -Samples 5 -WarmupMs 300 -SampleMs 400 -Payloads '64,1200' -BatchSizes '32,64' -BufferBytes 1048576 -Mode stream -Label 'e1-loopback' -Cpu 0 -Force
~~~

## Notes

- Remote artifacts were restricted to /tmp/tsubasa-udpio. The remote script has an EXIT trap that removes that directory; the separate verification SSH command above confirms it is absent and that no benchmark process remains.
- This is a loopback microbenchmark of syscall batching with two threads pinned to distinct CPUs (sender and receiver; send and receive overlap); on E1 the two available vCPUs are SMT siblings of one physical core. See summary.md for scope and limits. It does not claim NIC, multi-flow, encryption, or general network-stack capacity.
- commitDirty=true records that the working tree (including this milestone work) was uncommitted when the run started; the recorded commit is git HEAD at that time.
