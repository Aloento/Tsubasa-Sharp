# Configuration

**English** | [简体中文](../zh-CN/configuration.md) · [Project README](../../README.md)

This page lists the persisted formats read by the server and desktop app: server JSON, client profiles, share documents, desktop capture preferences, TUN rules and the recovery journal. Passwords never belong in a profile, capture file or diagnostic export. Keep generated server configuration and secret shares owner-only.

## Server configuration

`serve --config PATH` reads one strict JSON object of at most 64 KiB, schema `tsubasa-sharp.server.config` version 1. Unknown, duplicate or missing required properties fail validation. Default path is `/etc/tsubasa-sharp/server.json` on Linux and a per-user local-application-data path on Windows and macOS. `setup server` writes this format with mode 0600 on Unix.

```json
{
  "schema": "tsubasa-sharp.server.config",
  "version": 1,
  "mode": "relay",
  "transport": "auto",
  "listen": { "host": "*", "port": 443 },
  "advertise": { "host": "vpn.example.com", "port": 443 },
  "name": "basic-v1",
  "password": "use-your-own-strong-password",
  "fecGeneration": 16,
  "fecRepairs": 0,
  "harq": false,
  "reorder": false,
  "obfsPrefix": "off",
  "postQuantum": "auto"
}
```

The password shown is a placeholder; never copy it into a real deployment. Use `setup server` to generate a random one or edit it privately.

| Field | Values and behavior |
| --- | --- |
| `schema`, `version`, `mode` | Fixed `tsubasa-sharp.server.config`, `1`, and `relay`. |
| `transport` | Optional; `auto` when omitted, or explicit `udp`/`fake-tcp`. See [carriers](protocol.md#carriers). `lookSite` requires `udp` or `auto`. |
| `listen` | `{ "host", "port" }`. Host accepts an IP literal, `*` for all IPv4/IPv6 interfaces, or `localhost` for `127.0.0.1`. It does not resolve arbitrary hostnames or accept scope IDs. Port is `1..65535`. |
| `advertise` | `{ "host", "port" }` used in the share endpoint. Host may be a DNS name or IP; port is the client-facing port. |
| `name`, `password` | Relay name and shared secret. Password is `32..1024` UTF-8 bytes. It is stored in plaintext in this owner-only file. |
| `fecGeneration`, `fecRepairs`, `harq`, `reorder` | Relay configuration requires the baseline values `16`, `0`, `false`, `false`. Relay sessions do not apply outer FEC/HARQ/reorder. They are still part of the share schema so setup and clients use one profile model. |
| `obfsPrefix` | `off`, `random` or `tls`. `off` is the default. Match it on clients; it uses unauthenticated PSK AES-CTR wrapping. |
| `postQuantum` | Optional `auto` (default when omitted), `off` or `require`. Controls CapPq offering and mandatory upgrade. |
| `lookSite` | Optional QUIC Look endpoint, serialized as `HOST:PORT`. Host is resolved when configuration loads, preferring IPv4. Requires `obfsPrefix` off and UDP/auto transport. Non-Look datagrams are forwarded to this real UDP site under validation and budgets. |
| `lookShapePath` | Optional path to a Look shape file. Requires `lookSite`. Shape schema version 1; see [Protocol](protocol.md#carriers). |
| `vpn` | Optional Layer 3 gateway object described below; absent by default. |

`setup server` creates no Look or VPN fields. Add them deliberately and restart `serve`; the config file is re-read only at startup. Its JSON status never exposes the password. Do not rely on a changed `server.json` taking effect in a running service.

### Layer 3 gateway object

Enabling raw-IP Layer 3 service requires `vpn` with all of the following required properties:

```json
{
  "forwarder": "userspace",
  "clientNetworks": ["10.111.222.0/24"],
  "allowedNetworks": ["203.0.113.0/24"],
  "localAddresses": ["10.111.222.254"],
  "mtu": 1400,
  "maxPacketBytes": 65575,
  "maxSessions": 64,
  "enableIcmpEcho": true
}
```

These example networks illustrate syntax and are not deployment recommendations. `forwarder` must be `userspace`. `clientNetworks` and `allowedNetworks` are non-empty allowlists of IP networks/clients. `localAddresses` are gateway-owned unicast addresses for which local delivery and ICMP echo can be provided. Array entries are non-empty strings, at most 256 each, without duplicates. Limits: `mtu` `576..65535`, `maxPacketBytes` `576..65575`, `maxSessions` `1..4096`; `enableIcmpEcho` defaults true where not specified by the gateway object's defaults. The gateway accepts only authorized client addresses and allowed destinations, checks uniqueness of live clients, decrements TTL, and owns return paths. It does not enable kernel forwarding or change host firewall rules. The desktop client CLI must use a TSMS/1 profile and a matching client address. See [Layer 3 VPN](protocol.md#layer-3-vpn).

### Service state

`serve` writes companion state with `schema: "tsubasa-sharp.service-state"`, `schemaVersion: 1`. Atomic writes occur at startup/change and on a five-second heartbeat. The record includes status, serving endpoints, process identifiers, start time and timestamp. `tsubasa-sharp status` checks freshness and identity. It reads state; it does not probe a listener. See [Service state and status](operations.md#service-state-and-status).

## Client profiles

The desktop app and `tsubasa-sharp profile` share a persistent catalog under the current user's local application data, default directory `TsubasaSharp/profiles`. Each valid profile is `<id>.profile.json`; the active pointer is `active-profile` and is replaced atomically. `--dir PATH` selects an alternate catalog. Android and iOS profiles live in their own app sandboxes.

Profile IDs match `[a-z0-9][a-z0-9-]{0,39}`, are at most 64 entries in a catalog, and cannot use reserved Windows device names. New IDs default to the GUI's slug of the share name; `profile import --id ID` overrides it. `profile use`/`activate` validates the target before changing the pointer. Deleting the active profile leaves the pointer in place, which then reports `missingProfile`. A broken active pointer is reported by `list` without making the listing fail; `show` of a broken active profile exits `1`.

A version-1 client profile contains:

| Field | Accepted values |
| --- | --- |
| `name` | 1–64 characters after trimming; no control characters. |
| `serverHost`, `serverPort` | Valid share host (DNS name/IP) and port `1..65535`. |
| `passwordEnvironmentVariable` | Environment-variable name `[A-Z][A-Z0-9_]*`, at most 128 characters; default `TSUBASA_PASSWORD`. No password is stored. |
| `fecGeneration`, `fecRepairs` | `1..256` (default 16) and `0..256` (default 0), for direct-session outer FEC policy. |
| `harq`, `reorder` | Booleans, default false. `harq: true` requires `fecRepairs > 0`; reorder uses the CLI's default ring/hold settings when enabled. These fields are validated but ignored by `socks5` stream sessions with a warning, and `serve` uses baseline relay behavior. |
| `obfsPrefix` | `off`, `random` or `tls`. |
| `carrier` | `auto` (default, including when absent in older documents), `udp` or `fake-tcp`. |
| `upstreamStreams` | Boolean, default false. `true` selects upstream CapStream instead of TSMS/1 for `socks5` and normal TUN; rejected by Layer 3. |
| `lookName` | Optional QUIC Look site name used as the Look ClientHello SNI. Requires obfuscation off and a non-fake-TCP carrier; `null`/absent means off. |

`profile list/show` JSON adds `id` and `active` to these fields. Profile text/JSON export without `--share-uri` is a secret-free diagnostic document, not a backup. `profile export --share-uri` reads the password from the configured environment variable and prints a full credential; it fails without echoing the secret when the variable is missing or invalid. Import removes and discards the password from the share and never prints it in JSON. Set the environment variable yourself for standalone CLI use.

`socks5 --profile PATH` and `tun --profile PATH` take a file path, not a catalog ID; `profile use` alone does not redirect them. Use the profile file from the catalog, or give direct server/port flags to `socks5`/`relay` where supported. Settings in the desktop profile editor and CLI preserve `carrier`, `upstreamStreams` and `lookName`.

### Share URI and QR

Secret share URIs use the `tsubasa-sharp://v1/share?...` scheme, at most 8192 UTF-16 code units. Required query fields are `host`, `port`, `name`, `fecGeneration`, `fecRepairs`, `harq`, `reorder`, `obfsPrefix` and `secret`. Optional fields are `env`, `carrier`, `upstreamStreams` and `lookName`. `carrier` defaults to `auto` when omitted; older URIs without stream/Look choices remain valid. Unknown fields, duplicate fields, invalid values, and incompatible Look settings are rejected. The password is `32..1024` UTF-8 bytes.

`share inspect` and `share export` validate a URI or share file and print only a secret-free summary; they never echo the password. `share qr` emits a QR image or terminal QR containing the **secret URI**; QR payloads are limited to 2331 UTF-8 bytes. There is no QR scanner in this repository. `setup server --qr-png` also writes a secret QR image. Treat every URI, QR and `profile export --share-uri` result as a live credential.

### Secret-free export

`profile export ID` (and `share export`) writes schema `tsubasa-sharp.share.export`, version 2, and can read legacy version 1. The document contains `containsSecret: false`, `encrypted: false`, the fixed warning `Secret-free diagnostic export: the password is not included. This is not an encrypted backup.`, a `profile` object and `integritySha256` over canonical profile JSON. The checksum is unkeyed SHA-256: it detects accidental modification, is not a signature or MAC, and gives no confidentiality. It includes carrier and optional `upstreamStreams`/`lookName`. It deliberately omits the password and cannot be imported as a working share; use the original secret URI/file and supply or set the password.

## Desktop capture preferences

The desktop app persists normalized `CapturePreferences` in `capture.json` under its local data directory (`TsubasaSharp/capture.json`). Version 1 is a single JSON object with these fields:

| JSON field | Meaning and defaults |
| --- | --- |
| `version` | `1`. |
| `mode` | `tun` (default fresh installation on Windows/Linux/macOS), `systemProxy`, or `none`. Unsupported modes normalize to the platform default. |
| `useManagedNetstack` | `false` by default (gVisor helper); `true` explicitly selects the managed stack. |
| `enableIpv6` | `false` by default; true passes `--ipv6` for normal TUN. |
| `createWintunAdapter` | `true` by default on Windows; normalized to false and cleared on other platforms. |
| `rulesPath`, `ruleManifestPath` | Optional rules file path / local rule-data bundle manifest path. |
| `dnsServers`, `dnsProtocol`, `dohUrl`, `dotHost`, `dotPort`, `dnsBootstrap`, `dnsServerName` | DNS transport and endpoints. `dnsProtocol` is `udp`, `tcp`, `doh`, or `dot`; legacy `dnsTransport` is accepted on read. `dohUrl` must be HTTPS without userinfo/fragment/IPv6 literal, max 2048; `dotHost` hostname or IPv4 without scheme/port, max 253; `dotPort` `1..65535` or null; bootstrap is 1–8 IPv4 addresses; TLS server name max 253; `dnsServers` is 1–4 IPv4 addresses for UDP/TCP. |
| `relayIp` | Optional IPv4 relay override. |
| `mtu` | Default `1400`; validated by tunnel host bounds. |
| `interfaceName` | ASCII letters/digits/`_`, `.`, `-`, at most 15 characters; default `tsubasa0` on Windows/Linux and `utun` on macOS. |
| `systemDnsServers` | Optional comma/whitespace-separated IPv4 system DNS sink addresses passed as `--system-dns`. |
| `linuxDnsBackend` | `resolvectl` (default) or `resolvconf`; other-platform field cleared. |
| `journalPath` | Optional recovery-journal path. |
| `wintunDllPath` | Optional Windows `wintun.dll` path; cleared on other platforms. |

Mode, netstack, IPv6, Windows adapter controls and DNS settings are exposed on the Settings page; profile carrier/upstream-stream/Look fields belong to the profile editor. The app does not expose `--password`, `--gvisor-helper`, `--run-seconds`, `--l3-vpn`, some socket/DIRECT protection tuning, or arbitrary extra CLI arguments. It maps active preferences into the child process without shell interpolation. Settings take effect on the next Start/restart.

Normalization clears platform-only fields on other OSes. A malformed document or invalid active TUN DNS fields are not accepted as active preferences; loading falls back to platform defaults instead of silently converting invalid encrypted DNS to plaintext UDP. Saving invalid input is rejected and the prior file remains. The file never contains a password, token or credential. See [Client](client.md#tun-settings) for operational behavior.

## TUN rules

Normal TUN takes an optional rules file (`--rules PATH` or the desktop `rulesPath`) of at most 1 MiB. It is a policy router, not a full rule-engine implementation. Accepted constructs:

- one manual `GROUP` representing the relay, with the normal `PROXY` outbound;
- exact `DOMAIN`, `DOMAIN-SUFFIX` and `DOMAIN-KEYWORD` rules routed to `PROXY` or `REJECT`;
- `GEOSITE` rules limited to those supported domain match kinds, and domain-only `RULE-SET` references to bundled data;
- a final `MATCH` rule selecting `PROXY`, `REJECT`, or conditionally `DIRECT`.

IP/CIDR rules, destination-port rules, GEOIP, PROCESS-NAME, protocol rules, regular expressions and other unsupported kinds are refused (`E_TUN_RULES_UNSUPPORTED` or `E_TUN_RULES_INVALID`) rather than silently ignored. A non-MATCH `DIRECT` rule is refused. `MATCH,DIRECT` is accepted only where the platform provides a captured-upstream socket protector: Linux `SO_BINDTODEVICE` or Windows interface binding (`IP_UNICAST_IF`/`IPV6_UNICAST_IF`). It is unavailable on macOS. Enabling this direct path switches the default resolver to real-IP direct DNS.

`--rule-manifest PATH` loads and hash-verifies a local `RuleDataLoader` bundle; it does not download data. Missing or unreadable manifest is `E_TUN_RULES_UNREADABLE`, invalid/mismatched data is `E_TUN_RULE_DATA_INVALID`. Bundled converted geosite, geoip-lite and ruleset data live in `data/rule-data`; rule processing never contacts a subscription URL. Layer 3 rejects rules and fake-IP entirely. Mobile uses its own data-plane configuration.

## TUN DNS and journal

Plain DNS defaults to `1.1.1.1,9.9.9.9`. Supported transports are `udp`, `tcp` (port 53), `doh` requiring an HTTPS URL, and `dot` requiring a DoT hostname (default port 853, optional `--dot-port`). Certificates and hostnames are verified for encrypted DNS; there is no plaintext fallback. `--dns` cannot be combined with DoH/DoT. `--dns-bootstrap` pins 1–8 IPv4 addresses for dialing an encrypted-DNS hostname; `--dns-server-name` overrides the TLS server name. Without bootstrap, a hostname is resolved once before routes change and the resolver address stays on the bypass. `--system-dns` selects a usable IPv4 host in the tunnel subnet that is not the tunnel address, upstream address or relay bypass. `--relay-ip` is an IPv4 relay override resolved once before route mutation.

In normal IPv4 TUN, fake-IP DNS locally answers A queries and forwards non-A queries only to configured proxy DNS transports (otherwise empty NODATA). It strips real A/AAAA answers from all sections of proxy-tier replies and address hints from SVCB/HTTPS records before caching/returning them. `--ipv6` disables fake-IP and uses real A and AAAA answers. Layer 3 disables both fake-IP and the in-process DNS interceptor; the system resolver stays on its bypass unless `--system-dns` is configured. Linux uses `resolvectl` by default; `--linux-dns-backend resolvconf` journaled rewrites `/etc/resolv.conf` atomically and restores its original contents and symlink/file form.

The recovery journal default is `<LocalApplicationData>/TsubasaSharp/tunnel-host.journal.json`. The desktop elevation handoff sets internal `TSUBASA_ELEVATION_DATA_DIR` to preserve the invoking user's data directory for the elevated child. `--journal PATH` overrides it. Journal schema is `tsubasa.tunnel-host.journal`, written version 2 with IPv4 and optional IPv6 state; version 1 is accepted and interpreted as IPv6 disabled. It is limited to 1 MiB, written atomically, protected by an exclusive `.lock`, validated on read, and holds the platform snapshot and request needed for restore. It does not contain relay keys, rule text or captured packets. Clean shutdown restores recorded routes, DNS and interface state and removes the journal; a failed/incomplete restore leaves it pending and must not be edited or deleted until recovery succeeds. See [TUN recovery](operations.md#tun-recovery).