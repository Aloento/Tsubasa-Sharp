# TsubasaSharp.TunnelHost

Desktop TUN host layer for TsubasaSharp. It composes the existing `TsubasaSharp.Tun.Runtime` data plane (`TunDataPlane`) with device opening, IPv4 address/route/DNS ownership, durable crash recovery, and an honest lifecycle state machine. Routing, DNS policies, the TCP/UDP stack, relay transports, and TUN device creation remain in their existing projects.

The project does not embed a resolver address, relay credentials, rule text, or a Wintun driver. The caller supplies those inputs through `TunnelHostOptions`.

## Public surface

- `TunnelHost` (`IAsyncDisposable`): `StartAsync`, `RunAsync`, `StopAsync`, `DisposeAsync`, `State`, `Snapshot`, `GetSnapshot()`, `GetLogs()`, `JournalPath`, and static `RecoverAsync(options, cancellationToken)`.
- `TunnelHostOptions`: validated inputs for interface/address/MTU/DNS/bypass, rules or router, resolver interceptor, device factory/options, platform/process seams, relay and direct connectors, socket protector, pipeline/clock options, journal path, log capacity, and `TimeProvider`.
- `TunnelHostSnapshot`, `TunnelHostState`, `TunnelHostLogEntry`, `TunnelHostLogLevel`: observable lifecycle state and bounded, metadata-only logs.
- `TunnelHostException` with `TunnelHostErrorCode`: typed startup, platform, journal, recovery, and data-plane failures.
- `ITunnelPlatform`, `TunnelPlatformRequest`, `TunnelPlatformSnapshot`, `TunnelPlatformException`: OS ownership seam. `TunnelPlatformFactory.Create(options)` uses `options.Platform` when supplied, otherwise selects Linux or Windows; other operating systems fail with `UnsupportedPlatform`.
- `LinuxTunnelPlatform` and `WindowsTunnelPlatform`: production adapters driven through `ITunnelProcessRunner`.
- `TunnelProcessRunner`: child-process runner using `ProcessStartInfo.ArgumentList` (never a shell), UTF-8 captured output, and process-tree termination on timeout or cancellation. The default timeout is 30 seconds and is configurable in the constructor.
- `TunnelJournalStore` and `TunnelJournal`: atomic, locked, validated recovery journal (`tsubasa.tunnel-host.journal` schema version 1).

## Defaults and validation

- Interface name `tsubasa0` (1-15 ASCII characters, starting alphanumeric, then letters, digits, `_`, `.`, `-`), tunnel address `10.111.222.1/30`, MTU `1400` (576-65535).
- `DnsServers` is required: 1-8 unique usable IPv4 unicast, non-loopback, non-link-local servers. The tunnel address must not also be a DNS server or relay bypass address.
- `RuleText` is compiled during validation and invalid text raises `InvalidRules`. Exactly one rule source is required: `Router`, `RuleEngine`, or `RuleText`. `Router` cannot be combined with rule inputs or `RoutingStateProvider`.
- `RelayBypassAddresses` (up to 64 entries) is required when `RelayClientFactory` or `ProxyTcpConnector` is configured. The effective OS bypass set is these addresses plus `DnsServers`, excluding loopback/link-local entries, sorted and deduplicated.
- `RelayBypassAddresses` is explicit because the host cannot infer endpoints from delegates. Direct connectors or other endpoints that must avoid the TUN need their own entries here or an independent binding/socket-protection strategy.
- `JournalPath` defaults under `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`; `LogCapacity` defaults to 256 (1-10000).
- No OS, device, or journal I/O happens in the constructor. `Validate()` throws `ArgumentException` for option invariants and `TunnelHostException(InvalidRules)` for rule text.

## Lifecycle

States are `Stopped`, `Starting`, `Running`, `Degraded`, and `Blocked` (a `Stopping` value exists for transitions).

1. `StartAsync` acquires the exclusive journal lock, resolves the platform, recovers any stale journal before opening a device, then opens the TUN device.
2. It captures read-only OS state, validates the snapshot, atomically writes and flushes the journal, applies OS state, and only then constructs and starts `TunDataPlane`.
3. `StartAsync` returns when the data plane is running. Calling it again while running is a no-op. Device-open failure touches no OS state and creates no journal.
4. Any failure or cancellation after capture attempts rollback with `CancellationToken.None`: stop/dispose the data plane, restore the OS snapshot, delete the journal only after confirmed restore, then dispose the device. The original typed error is thrown, or `RollbackFailed` when restore cannot be confirmed.
5. `StopAsync` is idempotent. It stops the data plane, restores OS state, deletes the journal, and disposes the device. If restore fails, it throws `RestoreFailed` and leaves the host `Blocked` with `PendingRestore` and the journal intact; a later `StopAsync` or `StartAsync` retries cleanup.
6. If the data plane exits unexpectedly, the host performs cleanup and enters `Degraded` with `DataPlaneExited`. `RunAsync` throws `DataPlaneExited`. There is no automatic restart.
7. `RunAsync` starts the host and waits for session end. Caller cancellation invokes `StopAsync` and rethrows `OperationCanceledException`; an unexpected data-plane exit raises `DataPlaneExited` after cleanup.
8. `DisposeAsync` follows the same cleanup path, is idempotent, and does not throw for a restoration failure. If restoration still cannot be confirmed it releases handles and the lock, keeps the journal, and leaves `Blocked`/`PendingRestore` for inspection. Use `RecoverAsync` afterwards.

`GetSnapshot()` is point-in-time and thread-safe. It reports state, interface/platform, journal presence, applied/started/completed flags, pending restore, last typed error, generation, recovery/rollback counts, transition time, and (while active) the current data-plane snapshot. Logs contain fixed metadata messages and codes only; they never include raw rule text, credentials, packet payloads, or child-process output.

The data plane receives a non-owning device wrapper, so it cannot dispose the TUN device before OS routes and DNS are restored. The host owns the real device and disposes it after restore. Device reads must honor cancellation promptly for predictable teardown.

## Data-plane composition

`TunnelDataPlaneComposer` forwards the caller's router/rules, routing state, DNS resolver/interceptor, fake-IP lookup, pipeline options, TCP terminator options, socket protector, direct/proxy connectors and transports, relay factory, direct-enable switches, clock, and device factory output to `TunDataPlaneOptions`.

- When both `DnsResolver` and `DnsInterceptor` are null, the host builds a `DnsResolver` with one direct UDP transport per configured DNS server on port 53, `FakeIpEnabled`/`Ipv6Enabled` from options, and the supplied `DnsPolicyRules`. No proxy DNS transport is added.
- When a resolver or interceptor is supplied, it is passed through unchanged; no default resolver is created.
- `SocketProtector` is optional and is only forwarded. The host does not install OS-level socket protection or bind relay sockets. Proxy/direct UDP transports must be supplied by the caller when needed; the data plane's existing fail-closed behavior applies.

## OS ownership

Both adapters require a freshly created TUN interface with no IPv4 addresses, no IPv4 routes on that interface, and no per-link DNS/domain settings. Capture fails closed otherwise; pre-existing interface configuration is never adopted. Both require an explicit upstream IPv4 default route with a gateway for loop-free bypass routes. Only IPv4 is managed.

### Linux (`linux-iproute2-resolvectl`)

Requirements: root or `CAP_NET_ADMIN`, iproute2 with `ip -j`, `resolvectl` backed by systemd-resolved, and the TUN interface visible under `/sys/class/net`. The constructor accepts an alternate `interfaceExists` predicate and an injected `ITunnelProcessRunner` for non-standard environments/tests.

- Capture: `ip -j -4 address show dev`, `ip -j -4 route show dev ... table main`, `resolvectl dns/domain`, `ip -j -4 route show default`, and exact `/32` route lookups for bypass entries. It picks the lowest-metric single-path default route with an explicit gateway and refuses multipath defaults.
- Apply: sets MTU, adds the tunnel address, brings the link up, adds `/32` bypass routes for uncovered entries via the captured gateway and upstream interface, adds `0.0.0.0/1` and `128.0.0.0/1` on the TUN interface, and configures `resolvectl dns`, routing domain `~.`, and default-route usage.
- Restore: while the TUN interface exists, removes only its two half-default routes and its own address if still present, runs `resolvectl revert`, and sets the link down. Independently, it removes each uncovered `/32` bypass route that still matches the captured gateway and upstream interface, even if the TUN interface is already gone. Pre-existing (covered) bypass routes are never modified.
- IPv6, firewall/NAT rules, and more-specific pre-existing routes are outside this adapter. Only listed bypass addresses receive `/32` routes.

### Windows (`windows-powershell-nettcpip`)

Requirements: an elevated process, Windows PowerShell 5.1 (`powershell.exe`, overridable) with the NetTCPIP, NetAdapter, and DnsClient modules, and a Wintun adapter created through `TunDeviceFactory` with an available `wintun.dll`. The driver DLL is not bundled here and live OS behavior has not been exercised by this test suite.

- Every invocation runs a constant PowerShell script through `-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand <base64 UTF-16LE>`. Interface names, addresses, DNS lists, gateways, and other dynamic values are base64-encoded data inserted into the script, never string-interpolated shell input. `TunnelProcessRunner` passes each argument separately through `ArgumentList`; no shell is started by the host.
- Capture requires a clean adapter, captures interface index, DHCP state, MTU, active IPv4 default routes and metrics/connection state, and which bypass addresses already have an exact `/32` route. It selects a connected default route with an explicit gateway and the lowest route-plus-interface metric.
- Apply verifies the interface index is unchanged, disables DHCP on the adapter, adds the tunnel address, sets MTU and TUN DNS servers, adds `/32` bypass routes on the upstream interface index through the captured gateway, and adds the two `/1` routes on the TUN adapter.
- Restore removes uncovered `/32` bypass routes that still match the captured gateway even when the adapter is gone. If the adapter exists, it removes the two half-default routes and the exact tunnel address, resets DNS server addresses to the captured empty state, restores MTU, and restores the captured DHCP setting. Covered bypass routes are untouched.

The PowerShell scripts are covered by unit tests that decode and inspect their arguments and values. They have not been run against a real network stack in this environment.

## Journal and crash recovery

- The journal is written atomically (temp file, write-through flush, move) before the first OS mutation. It records the request and the platform-owned captured state only. It contains no rule text, relay keys/credentials, or packet payloads; platform state is interface/route metadata.
- Reads enforce a 1 MiB size limit, schema/version, object shapes, request invariants, platform/interface consistency, and reject duplicate JSON properties. Corruption raises `JournalCorrupt` and is never silently discarded.
- A `.lock` file next to the journal is held with `FileShare.None` while a host owns or recovers the path. A second live host fails with `JournalLocked` without touching a device or OS state.
- `TunnelHost.RecoverAsync(options)` validates options, acquires the lock, reads the journal, selects the options/platform for this host, requires the platform id to match, calls restore, and deletes the journal only after restore succeeds. It returns `false` when no journal exists and does not open the TUN device. Errors are surfaced as `TunnelHostException` and the journal is retained on failure.
- `StartAsync` performs the same recovery automatically before opening a device. Failed automatic recovery leaves `Blocked`/`PendingRestore` with no device opened; a later `StartAsync` retries. A corrupt journal stays on disk for operator inspection and prevents startup.
- There is no background watchdog or recovery daemon. If the process is killed or crashes, the OS state remains as last applied until a later host runs `StartAsync`/`RecoverAsync` on the same journal. Restoring is not transactional across OS commands; an interrupted restore is retried from the journal.

## Test coverage and current limits

The test project `tests/TsubasaSharp.TunnelHost.Tests` uses fake devices, fake platforms, and a fake process runner. In Release it covers startup ordering and rollback, stop/cleanup ordering, blocked restore retry, unexpected data-plane exit, cancellation at each phase, stale/corrupt/locked journal behavior, automatic and static recovery, option validation, data-plane option forwarding, Linux command sequences and bypass coverage, Windows script encoding/data payloads, and typed process failures. Tests do not require administrator privileges and never change OS routes or DNS.

Known limits:

- Real Linux/Windows network mutation was not executed in this environment. The adapters and command construction are unit-tested, but integration against a live OS, driver, or elevated PowerShell is still required before claiming field readiness.
- The host requires a clean target interface and an explicit upstream IPv4 default route with a gateway. It does not adopt existing interface configuration; Linux capture refuses multipath defaults and Windows requires a connected default route.
- IPv6 routing/DNS, firewall/NAT, local DNS interception, surviving process crashes, and automatic reconnect/restart are not implemented by this layer.
- Covered bypass entries are left to whatever created them. More-specific routes already present on other interfaces can still override the `/1` routes.
- The built-in resolver uses direct UDP to the configured DNS servers only. Custom resolver/interceptor and proxy/UDP transports are caller responsibilities, as is OS-level socket protection for relay/direct traffic.
- The default journal is a single-session record; use distinct paths (or hosts) for intentional parallel sessions.
- `TunnelProcessRunner` has a fixed timeout per helper invocation (30 seconds by default, configurable on the runner instance). A slow privileged command fails rather than waits indefinitely.
