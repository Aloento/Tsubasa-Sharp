# gVisor TCP helper

`gvisor-helper` terminates IPv4 and IPv6 TCP flows with the gVisor network stack
(`gvisor.dev/gvisor/pkg/tcpip`) and hands each accepted flow to the Tsubasa host over an
authenticated loopback bridge. It is the default TCP terminator for the desktop TUN session.
UDP, DNS interception, the TUN device, OS routes and policy decisions stay in the .NET host.

## Wire contract

- stdin: `[uint16 big-endian length][raw IP packet]` frames written by the host.
- stdout: the same framing for packets the netstack emits toward applications.
- stderr (or `--log PATH`): diagnostics only, never packets.
- Flags: `--bridge HOST:PORT` (literal loopback), `--token SECRET`, `--mtu N`, `--log PATH`.
- Per TCP flow the helper connects to the bridge and writes one line:
  `<token> TCP <source-ip> <source-port> <destination-ip> <destination-port>\n`.
  The host answers `OK\n` before any relayed bytes, or `ERR <reason>\n` (the helper resets the flow).

## Building

Requirements: Go 1.27.5. Dependencies are pinned by `go.mod` / `go.sum`; the gVisor revision is
`v0.0.0-20261010064756-cd110d9dec04` (the same revision tun2socks pins). Unknown future gVisor
revisions may break the API or the build, so do not bump without rebuilding and running the tests.

```sh
scripts/native/build-gvisor-helper.sh            # all six RIDs
scripts/native/build-gvisor-helper.sh win-x64    # one RID
```

Each build uses `CGO_ENABLED=0`, `-trimpath -buildvcs=false -ldflags="-s -w -buildid="` and writes
`native/<rid>/gvisor-helper` (`.exe` on Windows) for:

| RID | GOOS | GOARCH |
|---|---|---|
| win-x64 | windows | amd64 |
| win-arm64 | windows | arm64 |
| linux-x64 | linux | amd64 |
| linux-arm64 | linux | arm64 |
| osx-x64 | darwin | amd64 |
| osx-arm64 | darwin | arm64 |

Binaries are cross-compiled from Windows and Linux with the commands above; the .NET build
copies `native/<RuntimeIdentifier>/gvisor-helper[.exe]` next to the CLI and desktop application.
At runtime the host also accepts `--gvisor-helper PATH`, the `TSUBASA_GVISOR_HELPER` environment
variable, `native/<rid>/` under the application directory or a parent directory, and `PATH`.

## Security notes

The helper is a child process that never opens a TUN device and never changes OS state. It only
accepts packets from its stdin and only originates loopback connections to the bridge endpoint and
token supplied by its parent. Packets and the token are not logged; `--log` only receives
connection-level diagnostics such as failed bridge dials.

## Licences

The helper links gVisor (Apache-2.0) and Go modules under `licenses/` (`golang.org/x/sys`,
`golang.org/x/time`, `golang.org/x/exp`, `github.com/google/btree`, all BSD-3-Clause).
The Go toolchain itself is not redistributed in the binary. See `licenses/` for the texts.
