# Upstream interoperability harness (latest-only)

This directory measures real-binary interoperability with pinned latest upstream `tsubasa` and
`yamabiko`. It is a test harness only: no upstream source is copied into this repository.
`run.py` builds the pinned upstream commands and our CLI into a scratch directory, starts both
as real processes, and checks application echo plus protocol evidence from their logs.

## Pinned source

- `tsubasa` (`github.com/AFK-in-RL/tsubasa`): `0fcb1e03fa8871aedeba6797a397129bd3f711ff`.
- `yamabiko`: `f1d997df287856a0b1fd35ba2fb879c212d7e290`.

The runner refuses a different git revision or a dirty checkout. `--allow-other-upstream`,
`--allow-modified-upstream`, `--allow-other-yamabiko` and `--allow-modified-yamabiko` exist only
for experiments; results obtained with them are not the pinned matrix.

Default checkout locations are `tmp/upstream-research/tsubasa` and `tmp/upstream-research/yamabiko`
under the repository's ignored `tmp` directory. Only checkouts needed by the selected scenarios
are verified and built. Pass `--upstream PATH` or `--yamabiko PATH` for another pinned checkout.

Generated Go driver sources are written at run time into the work directory and compiled against
the pinned checkout through a `replace` directive; no upstream Go source, C# harness project or
binary is committed. Defaults for the work directory and the log directory live under the
repository's shared `tmp` directory: `tmp/interop-latest-work` and `tmp/interop-latest-logs`.
Nothing is built into an upstream checkout.

## Prerequisites

- .NET SDK with the `net11.0` target (`Directory.Build.props`).
- Go on `PATH`, or `--go PATH`. A standalone Go toolchain is auto-detected under the system
  temp directory's `tsubasa-gvisor-go/go/bin`.
- Python 3 (standard library only) and `git`.
- TUN capture for the VPN scenarios: Linux root with `iproute2` and `/dev/net/tun` (the runner
  builds a veth pair plus one or two network namespaces). Windows lacks the namespaces this
  harness needs, so VPN scenarios are skipped there.
- Fake-TCP over IPv6 needs IPv6 loopback plus root (Linux) or administrator rights
  (Windows/WinDivert). Without them the fake-TCP scenarios are skipped.

## Run

```bash
python scripts/interop/upstream/run.py
python scripts/interop/upstream/run.py --list
python scripts/interop/upstream/run.py --scenario echo-our-client-to-upstream-server
```

Useful options:

- `--scenario NAME` (repeatable) or `all`; `--list`, `--list-roles`.
- `--no-build`: reuse artifacts in `--work-dir`; fail if any are missing.
- `--try-provisional`: run candidate argv for roles marked `awaiting-contract`; options missing
  from our CLI's `--help` are still reported as failures before any process starts.
- `--strict`: treat SKIP as a non-zero outcome.
- `--echo-timeout` (30 s), `--base-bytes` (2048), `--stream-bytes` (131072),
  `--datagram-bytes` (512, max 1200), `--datagram-count` (8).
- `--work-dir`, `--log-dir`, `--dotnet`, `--go`, `--upstream`, `--yamabiko`.

Each run writes `<log-dir>/interop-<timestamp>-<pid>/` with one
`<scenario>--<label>.log` per child process, `build.log`, `summary.txt` and `results.json`. Exit
code is 0 when no scenario failed (with `--strict`, only when nothing was skipped), 1 when at
least one scenario failed, 2 for a harness error.

## Result model

Every scenario ends as PASS, FAIL or SKIP and records a detail string with the evidence it read.

- FAIL `blocked: missing-feature [role]` or `blocked: awaiting-contract [role]`: our CLI has no
  wired implementation of that side yet. This is a failure, not a skip.
- FAIL `our CLI '<cmd> --help' does not list ...`: our parser does not accept the role's argv.
- SKIP is reserved for missing privileges or platform facilities (TUN namespaces, IPv6/WinDivert).
- PASS requires the exact echoed payload hash, the expected our-side and upstream log markers,
  and a clean capability mask. Missing markers are listed explicitly.

Capability checks (`parsing.py`): every `caps=0x...` line in our CLI log must contain the
required public bits; a mask with any bit >= 32 or a reserved public bit fails. When our side
logs only its advertised `capabilities=0x...` mask (server-side roles), that mask is checked
instead; a negotiated `caps=` line, when present, is authoritative. Required bits:

- UDP echo and wrapper scenarios: `CapPq | Cap312` = `0x8001`.
- Stream scenarios: `CapPq | CapStream | CapDatagram | Cap310 | Cap312` = `0x8099`.
- VPN raw-IP scenarios: any logged mask must be clean and must not reach private bits.

Negative checks: our CLI logs in every scenario are scanned for the legacy protocol markers
`tsms`, `tsms/1`, `tslv`, `tslv/1`; finding one fails the scenario. Capability masks reject any
bit >= 32 and any reserved public bit.

## Roles (`cli_contract.py`)

Our-side commands are adapted in one table so a CLI change is a one-file edit. Status values:

- `supported`: argv verified against our current parser.
- `awaiting-contract`: candidate argv for a feature whose CLI surface or runtime is still being
  wired. Scenarios FAIL by default; `--try-provisional` attempts the candidate.
- `missing`: no argv exists yet; scenarios FAIL with `blocked: missing-feature`.

| Role | Status | Candidate argv (placeholders filled per scenario) |
| --- | --- | --- |
| `udp-server` | supported | `server --listen {listen} --upstream {upstream} --password {password} --pq require` |
| `udp-client` | supported | `client --listen {listen} --server {server} --password {password} --pq require` |
| `client-obfs` | supported | `client ... --obfs` |
| `client-look` | awaiting-contract | `client ... --look quic --look-name {look_name}` |
| `streams-server` | awaiting-contract | `relay --listen {listen} --password {password} --carrier udp --pq require` |
| `streams-client` | awaiting-contract | `socks5 --listen {listen} --server {server} --password {password} --protocol socks5 --pq require` |
| `faketcp-client` | awaiting-contract | `client ... --transport faketcp` |
| `faketcp-server` | awaiting-contract | `server ... --transport faketcp` |
| `vpn-client` | missing | no argv (the removed client-local termination is not retained) |
| `vpn-gateway` | missing | no argv (no raw-IP gateway/hub or peer directory in `server`) |

`python scripts/interop/upstream/run.py --list-roles` prints this table with reasons.

## Scenarios

| Family | Scenarios | What runs |
| --- | --- | --- |
| Direct UDP echo | `echo-upstream-client-to-our-server`, `echo-our-client-to-upstream-server` | pinned `tsubasa-client` -> our `server`, and our `client` -> pinned `tsubasa-server`; defaults on both sides, 2048-byte echo |
| Wrapper auto-detect | `wrapper-obfs-*`, `wrapper-obfs-tls-prefix-*`, `wrapper-look-quic-upstream-client-to-our-server` | pinned client with `-obfs`, `-obfs-prefix tls`, or `-look quic -look-name cloudflare.com` -> plain our server |
| Wrapper, our side | `wrapper-obfs-our-client-to-upstream-server`, `wrapper-look-quic-our-client-to-upstream-server` | our client with `--obfs`, or our QUIC look -> pinned `tsubasa-server` |
| Streams, upstream -> ours | `streams-driver-tcp-upstream-to-our-server`, `streams-driver-udp-upstream-to-our-server` | generated Go driver using pinned `relay.Client.OpenStream` / `OpenUDP` -> our streams server |
| Yamabiko | `streams-yamabiko-tcp-upstream-to-our-server`, `streams-yamabiko-udp-upstream-to-our-server` | pinned `yamabiko` in headless SOCKS5 mode (`socks-listen`, no adapter, no admin): CONNECT and UDP ASSOCIATE -> our streams server -> TCP/UDP echo |
| Streams, ours -> upstream | `streams-our-client-tcp-to-upstream-server`, `streams-our-client-udp-to-upstream-server` | our SOCKS5 client -> generated Go driver around pinned `relay.NewServer(Streams: true)` -> TCP/UDP echo |
| Raw-IP VPN | `vpn-upstream-tun-client-to-our-gateway`, `vpn-our-tun-client-to-upstream-tun-server`, `vpn-multi-client-upstream-to-our-gateway` | Linux netns: inner-IP UDP echo across pinned `tsubasa-tun -mode client|server`; multi-client uses a peers file with two client passwords and cross-client routes |
| Fake-TCP IPv6 | `faketcp-ipv6-upstream-client-to-our-server`, `faketcp-ipv6-our-client-to-upstream-server` | pinned `tsubasa-client`/`tsubasa-server` with `-transport faketcp` over `[::1]`; privileged gate |
| Negative | `negative-streams-client-against-packet-only-upstream` | our streams client against real packet-only `tsubasa-server`: echo must NOT be delivered and no legacy fallback markers may appear |

The upstream drivers print one machine-readable `RESULT ... equal=true` line and `INTEROP PASS`;
the relay server driver prints `READY udp=<addr> streams=true`. Thread emitters, a TCP echo
server, a UDP echo server and a small SOCKS5 client (CONNECT and UDP ASSOCIATE) are implemented
in `run.py` with the standard library.

`drivers.py` holds the two generated Go drivers. They import the pinned module by path:
`interop-stream-client` uses `relay.NewClient` plus `StreamsAvailable`, `OpenStream` and
`OpenUDP`; `interop-relay-server` uses `relay.NewServer` with `Streams: true` and a loopback
dialer. Multi-datagram UDP payloads are capped at 1200 bytes because upstream allows one
datagram per packet.

## Self-tests

```bash
python -m unittest discover -s scripts/interop/upstream/tests -v
python -m py_compile scripts/interop/upstream/run.py scripts/interop/upstream/parsing.py scripts/interop/upstream/cli_contract.py scripts/interop/upstream/drivers.py
```

The pure-Python tests cover capability parsing and mask validation, role argv construction and
help-option matching, generated driver sources, scenario selection, SOCKS5/UDP/TCP helper
behaviour on loopback, result parsing and summary/exit-code logic. They need no upstream checkout
and start no Go/dotnet process.

## Boundaries

Results cover only loopback with the settings each scenario records. Unavailable privileges are
reported as SKIP, and features our CLI does not implement are reported as FAIL: neither is a
pass. The harness does not measure lossy/high-latency behaviour, throughput, or upstream
WinDivert/WinTun capture.
