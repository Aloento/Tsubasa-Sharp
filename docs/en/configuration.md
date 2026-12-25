# Configuration

**English** | [简体中文](../zh-CN/configuration.md) · [Project README](../../README.md)

Tsubasa-Sharp keeps server configuration, client profiles, and share material in separate, strictly validated formats. This page lists their fields and rules. Passwords, share URIs, QR images, and server configuration files are credentials.

## Configuration formats

| Format | Used by | Contains a secret? |
| --- | --- | --- |
| Server config, schema `tsubasa-sharp.server.config` v1 | `serve`, server setup and rollout | **Yes**, the shared password |
| Client profile, schema `tsubasa-sharp.client-profile` v1 | Desktop, Android, CLI `socks5`/`tun` | No, only the name of a password environment variable |
| Share URI, `tsubasa-sharp://v1/share?...` | Import/export between devices | **Yes**, the password in plaintext |
| Update feed, schema `tsubasa.update-feed` v1 | `update check` / `update download` | No; signed metadata |
| Release manifest, `tsubasa.release-manifest` v1 | `upgrade` | No; signed release metadata |

JSON formats reject unknown, duplicate, or missing fields. Validation is strict rather than best effort.

## Server configuration

`setup server` generates a config with a random password. A minimal valid file looks like the following. The `password` value is a placeholder; never share the real one.

```json
{
  "schema": "tsubasa-sharp.server.config",
  "version": 1,
  "mode": "relay",
  "listen": { "host": "0.0.0.0", "port": 443 },
  "advertise": { "host": "vpn.example.com", "port": 443 },
  "name": "basic-v1",
  "password": "<generated-password>",
  "fecGeneration": 16,
  "fecRepairs": 0,
  "harq": false,
  "reorder": false,
  "obfsPrefix": "off"
}
```

| Field | Meaning and constraints |
| --- | --- |
| `schema`, `version`, `mode` | Fixed schema identifier, version `1`, and mode `relay` |
| `listen.host`, `listen.port` | UDP address the server binds. The CLI default is `0.0.0.0:PORT` |
| `advertise.host`, `advertise.port` | Address clients should reach; written into the share URI. Use a reachable hostname or public IPv4 address |
| `name` | Profile display name, default `basic-v1` |
| `password` | Shared password. `setup server` generates 32 random bytes (43 base64url characters). Clients use the same value |
| `fecGeneration`, `fecRepairs`, `harq`, `reorder` | Tunnel tuning. `serve` accepts only `16`, `0`, `false`, `false` and rejects other values with `E_SERVE_PROFILE_UNSUPPORTED` |
| `obfsPrefix` | `off`, `random`, or `tls`. Must match the client for obfuscated sessions |

`setup server` writes the file with owner-only permissions where the platform supports it. Treat the whole file as a secret. `serve` derives the encryption key from the password at startup; it never writes the password to logs. `setup server` and the installers do not probe the advertised address or open firewall ports. See [Server](server.md) for paths, service operation, and upgrade.

## Client profiles

Profiles are JSON files. They contain no password. The desktop and Android apps store them under the platform local application data directory in `TsubasaSharp/profiles`, for example `%LOCALAPPDATA%\TsubasaSharp\profiles` on Windows or `~/.local/share/TsubasaSharp/profiles` on Linux. The adjacent `profiles/active-profile` file records the selected profile. `shell-theme.txt` (Light, Dark, or System), `shell-language.txt` (`zh-Hans` or `en-US`), and `system-proxy-ledger.json` also live in that root.

```json
{
  "schema": "tsubasa-sharp.client-profile",
  "version": 1,
  "profile": {
    "name": "Home server",
    "serverHost": "vpn.example.com",
    "serverPort": 443,
    "passwordEnvironmentVariable": "TSUBASA_PASSWORD",
    "fecGeneration": 16,
    "fecRepairs": 8,
    "harq": false,
    "reorder": false,
    "obfsPrefix": "off"
  }
}
```

| Field | Meaning and constraints |
| --- | --- |
| `name` | Display name, non-empty, trimmed, at most 64 characters, no control characters |
| `serverHost` | Server hostname or IP address; no whitespace or control characters |
| `serverPort` | TCP/UDP port for the server endpoint, 1–65535 (the tunnel itself uses the server's UDP port) |
| `passwordEnvironmentVariable` | Environment variable that supplies the password, matching `[A-Z][A-Z0-9_]{0,127}`; default `TSUBASA_PASSWORD` |
| `fecGeneration` | Sources per FEC generation, 1–256 |
| `fecRepairs` | Repairs per generation, 0–256; must be greater than 0 when `harq` is true |
| `harq`, `reorder` | Enable NACK-driven repair and receive reordering on the direct UDP client commands |
| `obfsPrefix` | `off`, `random`, or `tls`; must match the server |

Limits: a profile file is at most 16 KiB, profile ids match `[a-z0-9][a-z0-9-]{0,39}`, and a store holds at most 64 profiles. Writes are atomic. There is no cross-process lock, so avoid editing the same profile concurrently from two instances. `socks5` and `tun` with `--profile` load the profile but do not apply its FEC, HARQ, or reorder values to stream-mode traffic; they print a warning. The GUI's starter lossy preset uses generation 16 with 8 repairs; it is a starting point, not an optimal or automatic choice. None of these fields are secrets, but the referenced environment variable is.

## Share URIs

A share URI is a copyable description of a client profile plus the password. Its base form is:

```text
tsubasa-sharp://v1/share?host=...&port=...&name=...&fecGeneration=...&fecRepairs=...&harq=...&reorder=...&obfsPrefix=...&env=...&secret=...
```

| Parameter | Meaning |
| --- | --- |
| `host`, `port` | Server host and port |
| `name` | Profile display name |
| `fecGeneration`, `fecRepairs`, `harq`, `reorder`, `obfsPrefix` | Same tuning fields as a profile |
| `env` | Optional password environment variable name; defaults to `TSUBASA_PASSWORD` |
| `secret` | Required plaintext password, URL-encoded; 32–1024 UTF-8 bytes |

The complete URI is limited to 8192 UTF-16 code units. Unknown, duplicate, out-of-range, or missing fields are rejected. `share inspect` and `share export` validate a URI or file and print a secret-free description (`containsSecret:false`, `encrypted:false`, with an unkeyed `integritySha256` checksum). `share export` is not an encrypted backup. `share qr` renders the full URI as terminal text or a PNG, capped at 2331 UTF-8 bytes; the secret is included. The GUI can import a pasted or saved URI and can export one only while the password is in memory. It cannot scan or save QR codes. There is no subscription format, cloud sync, or encrypted sharing. Rotating the password means regenerating the server secret and updating clients; the old URI stops working.

## TUN rules and DNS settings

`tun --rules PATH` accepts a deliberately small rule grammar. Supported pieces are:

- `GROUP` with mode `manual`, relay nodes, and the relay selected;
- `DOMAIN`, `DOMAIN-SUFFIX`, and `DOMAIN-KEYWORD` rules with `PROXY` or `REJECT`;
- `GEOSITE` datasets restricted to those domain kinds, and domain-only `RULE-SET` datasets;
- a final `MATCH` to `PROXY`, `REJECT`, or `DIRECT`. `MATCH,DIRECT` runs only when the platform socket protector is available; DIRECT with other rules is refused.

IP, port, process, protocol, and IPv6 conditions are refused rather than silently ignored. The rules file is limited to 1 MiB. `--rule-manifest PATH` loads the repository's local rule-data bundle through `RuleDataLoader.LoadBundle` and verifies its manifest hashes; it never downloads data. The bundle includes GeoSite, GeoIP-lite, and domain/IP rule-set files with license and provenance notes in [data/rule-data/README.md](../../data/rule-data/README.md). The CLI TUN uses its domain data; the full Rules/DNS library has a wider model than the shipped TUN command.

DNS options in [CLI Reference](cli.md#tun-ipv4-tun-data-path) select plain UDP or TCP resolvers or encrypted DoH/DoT. `--dns` cannot be combined with DoH/DoT; use `--dns-bootstrap` to pin the resolver's IPv4 address. `--doh-url`, `--dot-host`, `--dot-port`, `--dns-server-name`, `--system-dns`, `--linux-dns-backend`, `--journal`, `--mtu`, `--interface`, and `--relay-ip` tune the session. See the CLI page for the authoritative option list.

## Environment variables

| Variable | Used by | Purpose |
| --- | --- | --- |
| `TSUBASA_PASSWORD` | Client commands, default profile variable | Supplies the tunnel password when `--password` is omitted |
| `TSUBASA_UPDATE_FEED` | `update` | Signed feed URL; equivalent to `--feed`. No default exists |
| `TSUBASA_UPDATE_CHANNEL` | `update` | Default channel when `--channel` is omitted (`stable`) |
| `TSUBASA_UPDATE_PUBLIC_KEY` | `update` | Path to a bounded PEM public key used with `TSUBASA_UPDATE_KEY_ID`; equivalent to `--public-key`. Both are required together; the demo key is used only when neither pair is supplied |
| `TSUBASA_UPDATE_KEY_ID` | `update` | Local key id paired with `TSUBASA_UPDATE_PUBLIC_KEY`; equivalent to `--key-id`. Never read from the feed |
| `TSUBASA_CLI_PATH` | Desktop/Android GUI | Explicit CLI executable or DLL path when the app cannot find one |
| `TSUBASA_AEAD_BACKEND` | Crypto | Set `bcl` or `builtin` to force the managed AES-GCM backend instead of the native library |
| `DOTNET_ROOT`, `DOTNET_HOST_PATH` | GUI CLI discovery | Locate the .NET host when running the CLI as a DLL |

The password variable is read at connection time and is not copied into profile files, logs, or generated report JSON. Environment variables can still be visible to other processes running as the same user; protect the account and terminal.

## Update feed and release manifest

The update feed is signed with ECDSA P-256 over a canonicalized JSON document. The client verifies the signature before trusting version, channel, or asset fields, requires HTTPS, follows only policy-checked redirects (HTTPS redirects may cross origins; downgrades to HTTP are rejected), and checks the download's size and SHA-256. There is no built-in feed URL and no install step; `update` only stages the verified file and records its state. Without trust options the CLI uses the repository's built-in demo trust anchor (`UpdateTrustStore.Default`); this is not a production trust policy. For a feed signed by another key, pass both `--public-key FILE` and `--key-id ID`, or set both `TSUBASA_UPDATE_PUBLIC_KEY` and `TSUBASA_UPDATE_KEY_ID`, using a key obtained through an independently trusted channel. The file is capped at 16 KiB and must contain one ECDSA P-256 SubjectPublicKeyInfo public-key PEM; the key id comes only from local configuration. Options override the environment, a partial pair is a usage error, and key material or file contents are never printed. A staged asset still requires a separate explicit installation. See [CLI Reference](cli.md#update-checkdownload).

The Linux rollout manifest uses the `tsubasa.release-manifest` v1 schema: `version`, `runtimeIdentifier`, artifact name and SHA-256, `publishedAt`, `signature`, and optional `minVersion` and `releaseNotes`. `upgrade` verifies it with the public key you place at `/etc/tsubasa-sharp/release-public.pem` or pass with `--public-key`. The manifest is not fetched automatically, and the CLI carries no release signing key. Generation and rotation of signing keys are operator responsibilities.

## Minimal manual profile example

Save the profile above as `home.profile.json`, then supply the password only at runtime:

```sh
export TSUBASA_PASSWORD='...'
tsubasa-sharp socks5 --profile home.profile.json --listen 127.0.0.1:1080
```

On error, correct the reported field and re-check with `tsubasa-sharp doctor --profile home.profile.json`. Unknown fields are errors, not ignored extensions.
