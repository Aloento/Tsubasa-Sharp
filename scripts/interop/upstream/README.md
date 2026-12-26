# Upstream interoperability harness

This directory measures real-binary interoperability with pinned upstream `tsubasa`. It is a
test harness only: no upstream source is copied into this repository. `run.py` builds the
pinned upstream commands from a clean checkout, builds our CLI, and runs both processes over
loopback UDP.

## Pinned source

- `tsubasa` (`github.com/AFK-in-RL/tsubasa`): `0fcb1e03fa8871aedeba6797a397129bd3f711ff`
  (upstream v312.25). `run.py` refuses a different git revision or a dirty checkout unless an
  explicit experiment flag is passed.
- `yamabiko` reference pin: `f1d997df287856a0b1fd35ba2fb879c212d7e290`. This harness does not
  build or run yamabiko.

The default checkout path is `C:/Codes/Tsubasa-Sharp/tmp/upstream-research/tsubasa`; pass
`--upstream PATH` or set `TSUBASA_UPSTREAM_DIR` for another clean checkout at the pinned
revision.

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
python scripts/interop/upstream/run.py \
  --work-dir C:/Codes/Tsubasa-Sharp/tmp/interop-v31225-work \
  --log-dir C:/Codes/Tsubasa-Sharp/tmp/interop-v31225-logs
```

The default run selects all six scenarios and rebuilds every artifact. Useful options:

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
- Unless `--log-dir` is given, each run creates a new directory under
  `<work-dir>/logs/`, named `v1-interop-<timestamp>-<pid>`. It contains the child-process
  logs and `summary.txt`. Existing logs are never overwritten.

## Scenarios

| Scenario | Peers | Wire path and settings | Pass evidence |
| --- | --- | --- | --- |
| `base-upstream-client-to-our-server` | upstream `cmd/tsubasa-client` -> our CLI `server` | UDP, v2, matched baseline, ML-KEM required by our `--pq require`; echo payload 2048 bytes by default | our server logs the phase-1 post-quantum keys; upstream client logs `post-quantum keys` and `tunnel up`; the application receives the exact payload |
| `base-our-client-to-upstream-server` | our CLI `client` -> upstream `cmd/tsubasa-server` | UDP, v2, matched baseline, ML-KEM required by our `--pq require`; echo payload 2048 bytes by default | our client logs `post-quantum exchange complete` and `caps=0x1`; upstream server logs the session `up for`; the application receives the exact payload |
| `defaults-upstream-client-to-our-server` | upstream `cmd/tsubasa-client` -> our CLI `server` | UDP, v2, both sides at normal defaults (our server has no `--basic`, only `--pq require` added); upstream client omits all disabling flags | echo equal; our server logs `adaptive=on` and phase-1 keys; upstream logs `calibrate=true`, `post-quantum keys`, `tunnel up` |
| `defaults-our-client-to-upstream-server` | our CLI `client` -> upstream `cmd/tsubasa-server` | UDP, v2, both sides at normal defaults (our client has no `--basic`, only `--pq require` added); upstream server omits all disabling flags | echo equal; our client logs `adaptive=on`, `post-quantum exchange complete`, `caps=0x1`; upstream logs `window IPtot auto` and the session `up for` |
| `streams-our-client-to-upstream-relay` | C# `UpstreamStreams` harness (`scripts/interop/upstream-client`) -> test driver around upstream `relay.NewServer` (`scripts/interop/upstream-relay`) | upstream `relay.Config{Streams:true, Transport:"udp", Policy:sizing.Auto, MaxWire:1452}`; our C# handshake requests only CapStream (0x8); TCP echo through an opened stream | `negotiated=0x8`, `RESULT ... equal=True`, 131072 echoed bytes and `INTEROP PASS` |
| `streams-upstream-client-to-our-relay` | our own Go driver `upstream-stream-client/main.go` using upstream `relay.Client` -> our CLI `relay --carrier udp` | upstream client's default capabilities include CapPq and CapStream; our relay offers upstream public bits plus private high bits, and the upstream intersection is `caps=0x9` (CapPq + CapStream); TCP echo through OpenStream | our relay logs `post-quantum exchange complete` and `accepted target=`; upstream client logs `tunnel up`, `post-quantum keys`, `streams=true`, `RESULT ... equal=true` and `INTEROP PASS` |

Matching base settings: upstream uses `-window none -calibrate=false -fec=false -harq=false
-reorder=false -transport udp -paths 1 -obfs=false -v`; our direct peers use `--basic --pq require`
with no obfs. `--basic` disables our adaptive probing, so both sides use plain DATA/FRAG without
FEC, HARQ or reorder. The 2048-byte echo crosses the FRAG path. This is deliberate matched
configuration, not a claim about differing defaults or adaptive/FEC parity.

Normal-defaults rows instead omit `--basic` on our side and all disabling flags upstream, adding
only `--pq require` on our side and `-v` to upstream. Upstream then reports `window auto` /
`calibrate=true` (client) or `window IPtot auto` (server), with its default `reorder=true` and
`harq=true`. Our ready line reports `adaptive=on`. The ML-KEM exchange and echo passed in both
directions on the lossless loopback path; this does not measure adaptive/FEC behavior under
loss.

## Capability separation at v312.25

Upstream v312.25 assigns low capability bits 8 (`Cap310`), 12 (`CapBack`) and 15 (`Cap312`).
Our earlier private constants occupied bits 8, 9, 12 and 13, so the upstream intersection misread
them as upstream capabilities (the reverse relay session logged `caps=0x1109`). Integration
commit `8aaa527` moves all private capabilities above the upstream low 16 bits: TSMS bit 32,
relay UDP extension bit 33, layer-3 stream bit 34, and tunnel datagram bit 35. The regression test
`PrivateCapabilities_StayAboveUpstream312Bits_InEveryCarrierMode` asserts the low 16 bits of the
offered mask contain only public bits. In upstream-streams mode this client now offers exactly
`CapStream | CapPq` and omits all private extension bits; the reverse relay log confirms
`caps=0x9` after the fix. Upstream `Cap310`, `CapBack` and `Cap312` additions are not claimed
or exercised here.

## What the CapStream run established

- The upstream stream protocol requires the relay to enable streams in its configuration
  (`Streams: true`) and the client to request `CapStream` (0x8) in the handshake. Both measured
  directions used UDP; fake-TCP is not needed.
- Session-level PQ is independent of CapStream. The forward driver requests only 0x8 and
  negotiates 0x8. The upstream `relay.Client` announces its full capability set, so against our
  relay it negotiates 0x9 and the existing ML-KEM exchange completes before streams.
- Stream-to-relay frames must carry the client's chosen stream token. Our relay records the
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
`0fcb1e03fa8871aedeba6797a397129bd3f711ff`, run `v1-interop-20261226-145331-36812`
(`C:/Codes/Tsubasa-Sharp/tmp/interop-v31225-logs/v1-interop-20261226-145331-36812/summary.txt`,
outside the repo):

| Direction | Transport | Payload | Result | Evidence |
| --- | --- | --- | --- | --- |
| upstream client -> our server, matched baseline | base v2 UDP, ML-KEM | 2048 bytes | PASS | echo equal, `sha256=7f9ae8b154b79670569296780d18cb23896f863d552c0a67022ddfc4a2cc9249`, attempts 4; upstream logged `post-quantum keys`; our server logged phase-1 keys installed |
| our client -> upstream server, matched baseline | base v2 UDP, ML-KEM | 2048 bytes | PASS | echo equal, `sha256=aa744dde1ce0e7bff53f1a21f9a5c213c31fbbec675eda1605c3fc322b650c11`, attempts 5; our client logged phase-1 keys installed and `caps=0x1`; upstream logged the session up |
| upstream client -> our server, normal defaults | base v2 UDP, ML-KEM | 2048 bytes | PASS | echo equal, `sha256=9ba4156b5b1e92b09d3cdc3cfe76a03010d2f8b8dc6d9b06330c9e030e45aac7`, attempts 5; upstream logged `calibrate=true` and tunnel up; our server logged `adaptive=on` and phase-1 keys |
| our client -> upstream server, normal defaults | base v2 UDP, ML-KEM | 2048 bytes | PASS | echo equal, `sha256=d33504bec68ca09a0a9055b3ac091396927ab9bcc9345f6009210a1ebad18bbb`, attempts 5; upstream logged `window IPtot auto` and session up; our client logged `adaptive=on` and phase-1 keys |
| our client -> upstream relay | CapStream 0x8 over UDP | 131072 bytes | PASS | `negotiated=0x8`, equal echo, `sha256=92962c2193b40587e11ce6b5bd36e2fe8ae5a23923618f38a4e513cbc6de31eb`, elapsed 845 ms |
| upstream client -> our relay | CapPq + CapStream `caps=0x9` over UDP | 131072 bytes | PASS | equal echo, same sha256, elapsed 544 ms; our relay logged `caps=0x9` and phase-1 keys installed, then accepted the stream; upstream logged `streams=true` |

The same full run was 6/6 passed. Base attempts before the session came up were 4 or 5;
transient app datagrams are retried until the tunnel is established.

## Boundaries

These results cover only the six rows above, on loopback, with the settings described. They do
not cover Look/QUIC, fake-TCP, TUN/OS capture, the relay UDP datagram extension, TSMS/1,
multipath, yamabiko, lossy/high-latency networks, or upstream's new Cap310/CapBack/Cap312
features. The stream rows use upstream's relay package through test drivers, not the upstream
CLI/TUN proxy commands. No timing equivalence with upstream is claimed beyond the recorded
elapsed values.
