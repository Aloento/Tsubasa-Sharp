# Upstream interoperability harness

This directory measures real-binary interoperability with pinned upstream `tsubasa`. It is a
test harness only: no upstream source is copied into this repository. `run.py` builds the
pinned upstream commands from a clean checkout, builds our CLI, and runs both processes over
loopback UDP.

## Pinned source

- `tsubasa` (`github.com/AFK-in-RL/tsubasa`): `808c8d6b231d4e1fc29f75843717d72ce63227ff`.
  `run.py` refuses a different git revision or a dirty checkout unless an explicit experiment
  flag is passed.
- `yamabiko` reference pin: `ea74a17ad3838795332a9fcb91438e7d83b1118a`. This harness does not
  build or run yamabiko.

The default checkout path is `C:/Codes/upstream-research/tsubasa`; pass `--upstream PATH` or set
`TSUBASA_UPSTREAM_DIR` for another clean checkout at the pinned revision.

## Prerequisites

- .NET SDK with the `net11.0` target (the repository's `Directory.Build.props`).
- A Go toolchain on `PATH`, or `--go PATH`.
- Python 3 with only the standard library.
- `git`, used to verify the upstream checkout revision and cleanliness.

## Run

```bash
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.dotnet:$PATH"
# Only needed where Go is not already on PATH:
export PATH="$TEMP/tsubasa-gvisor-go/go/bin:$PATH"
python scripts/interop/upstream/run.py
```

The default run selects all four scenarios and rebuilds every artifact. Useful options:

- `--scenario NAME` (repeatable): one or more scenarios below, or `all`.
- `--no-build`: reuse artifacts in the existing work directory.
- `--base-payload-bytes N` (default 2048): base v2 UDP echo payload; the default exceeds one
  wire packet and exercises FRAG reassembly.
- `--payload-bytes N` (default 131072): CapStream TCP echo payload.
- `--work-dir DIR`, `--log-dir DIR`, `--dotnet PATH`, `--go PATH`, `--upstream PATH`.
- `--allow-other-upstream` and `--allow-modified-upstream`: experiment-only escape hatches;
  results obtained with either flag are not the pinned matrix.

All generated files are outside the repository:

- Build and harness output defaults to `%TEMP%/tsubasa-v1-interop`: the upstream Go commands,
  our Go stream drivers, and a temporary copy of `scripts/interop/upstream-client` compiled
  against absolute project references. Its build output stays in the work directory.
- Each run creates a new directory under `C:/Codes/tsubasa-interop-logs/` (override with
  `--log-dir`) named `v1-interop-<timestamp>-<pid>`. It contains the child-process logs and
  `summary.txt`. Existing logs are never overwritten.

## Scenarios

| Scenario | Peers | Wire path and settings | Pass evidence |
| --- | --- | --- | --- |
| `base-upstream-client-to-our-server` | upstream `cmd/tsubasa-client` -> our CLI `server` | UDP, v2, ML-KEM required by our `--pq require`; echo payload 2048 bytes by default | our server logs the phase-1 post-quantum keys; upstream client logs `post-quantum keys` and `tunnel up`; the application receives the exact payload |
| `base-our-client-to-upstream-server` | our CLI `client` -> upstream `cmd/tsubasa-server` | UDP, v2, ML-KEM required by our `--pq require`; echo payload 2048 bytes by default | our client logs `post-quantum exchange complete` and `caps=0x1`; upstream server logs the session `up for`; the application receives the exact payload |
| `streams-our-client-to-upstream-relay` | C# `UpstreamStreams` harness (`scripts/interop/upstream-client`) -> test driver around upstream `relay.NewServer` (`scripts/interop/upstream-relay`) | upstream `relay.Config{Streams:true, Transport:"udp", Policy:sizing.Auto, MaxWire:1452}`; our C# handshake requests only CapStream (0x8); TCP echo through an opened stream | `negotiated=0x8`, `RESULT ... equal=True`, 131072 echoed bytes and `INTEROP PASS` |
| `streams-upstream-client-to-our-relay` | our own Go driver `upstream-stream-client/main.go` using upstream `relay.Client` -> our CLI `relay --carrier udp` | upstream client's default capabilities include CapPq and CapStream, so our relay negotiates `caps=0x9` (CapPq + CapStream); TCP echo through OpenStream | our relay logs `post-quantum exchange complete` and `accepted target=`; upstream client logs `tunnel up`, `post-quantum keys`, `streams=true`, `RESULT ... equal=true` and `INTEROP PASS` |

Matching base settings: upstream uses `-window none -calibrate=false -fec=false -harq=false
-reorder=false -transport udp -paths 1 -obfs=false -v`; our direct peers use `--basic --pq require`
with no obfs. `--basic` disables our adaptive probing, so both sides use plain DATA/FRAG without
FEC, HARQ or reorder. The 2048-byte echo crosses the FRAG path. This is deliberate matched
configuration, not a claim about differing defaults or adaptive/FEC parity.

## What the CapStream run established

- The upstream stream protocol requires the relay to enable streams in its configuration
  (`Streams: true`) and the client to request `CapStream` (0x8) in the handshake. Both measured
  directions used UDP; fake-TCP is not needed.
- Session-level PQ is independent of CapStream. The forward driver requests only 0x8 and
  negotiates 0x8. The upstream `relay.Client` announces its full capability set, so against our
  default relay it negotiates 0x9 and the existing ML-KEM exchange completes before streams.
- Stream-to-relay frames must carry the client's chosen stream token. Our relay now records the
  token from the upstream client's Stream frame and writes it into its EventStream frames. A
  zero token was rejected upstream and the stream never opened.
- The upstream congestion control grows its window from link-level `FieldReport` (tag 0x01)
  trailers, not only from stream TALLY frames. Our relay answers `FlagWant` (0x40) immediately,
  decodes the peer's `ReportsWanted` declaration (tag 0x17), attaches owed reports to outgoing
  traffic, and emits due reports from a timer when no further traffic is sent. Without the timer
  the upstream client stalled after about 58 small DATA packets with a full receive buffer; our
  receive path was not the limit. See `src/TsubasaSharp.Protocol/LinkReportTracker.cs` and the
  `RelayPeer` use of it in `src/TsubasaSharp.Cli/StreamRelayRuntime.cs`.
- `scripts/interop/upstream-run.ps1` remains the original forward-only CapStream harness. This
  runner supersedes it for the measured matrix and reuses the same C# client and Go relay driver.

## Measured result

Loopback, no added loss, Windows, Release CLI, upstream `tsubasa` at
`808c8d6b231d4e1fc29f75843717d72ce63227ff`, run `v1-interop-20261226-064231-45076`
(`C:/Codes/tsubasa-interop-logs/v1-interop-20261226-064231-45076/summary.txt`, outside the repo):

| Direction | Transport | Payload | Result | Evidence |
| --- | --- | --- | --- | --- |
| upstream client -> our server | base v2 UDP, ML-KEM | 2048 bytes | PASS | echo equal, `sha256=6209de29cc9abdbe2e3b7062bf4419c191f631854b00912da84932262fee12a5`; upstream logged `post-quantum keys 65ms after it`; our server logged phase-1 keys installed |
| our client -> upstream server | base v2 UDP, ML-KEM | 2048 bytes | PASS | echo equal, `sha256=8d332e0e722befd829105801154711ff21cd218453754e9693fd63586b9659b6`; our client logged phase-1 keys installed and `caps=0x1`; upstream logged the session up |
| our client -> upstream relay | CapStream 0x8 over UDP | 131072 bytes | PASS | `negotiated=0x8`, equal echo, `sha256=92962c2193b40587e11ce6b5bd36e2fe8ae5a23923618f38a4e513cbc6de31eb`, elapsed 900 ms |
| upstream client -> our relay | CapPq + CapStream `caps=0x9` over UDP | 131072 bytes | PASS | equal echo, same sha256, elapsed 561 ms; our relay logged phase-1 keys installed and accepted the stream |

The same full run was 4/4 passed. Base attempts before the session came up were 4 and 5;
transient app datagrams are retried until the tunnel is established.

## Boundaries

These results cover only the four rows above, on loopback with matched settings. They do not
cover Look, fake-TCP, TUN/OS capture, relay UDP extension, TSMS/1, multipath, yamabiko, or
lossy/high-latency networks. No timing equivalence with upstream is claimed beyond the recorded
elapsed values.
