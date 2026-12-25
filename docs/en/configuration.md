# Configuration and local data

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: client preview profile v1 plus a separate server config v1; not the complete client configuration model

[简体中文](../zh-CN/configuration.md) · **English**

## Several different configuration objects

The client profile persisted and used by the preview UI is **client preview profile v1**: a server endpoint, port, password environment-variable name, and FEC/HARQ/reorder/obfuscation options. It does **not** contain rules, DNS, TUN, proxy groups, or other complete client settings. The full Profile in [PLAN](../PLAN.md) section 6.2 is a target design. There is no Clash YAML/Mihomo/sing-box import, subscription, cloud sync, or WebDAV backup.

Share URIs are now wired into the UI (import and conditional copy) and the CLI (`share inspect|export|qr`, `setup server`); a generated server config is a separate **`tsubasa-sharp.server.config` v1** documented below. See the [CLI reference](cli.md) for exact commands.

## Client profile JSON format

UI profiles use a strict outer envelope with camelCase fields:

```json
{
  "schema": "tsubasa-sharp.client-profile",
  "version": 1,
  "profile": {
    "name": "doc-example",
    "serverHost": "198.51.100.10",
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

Syntax only: a reserved documentation address and test values, **not a working connection**. No real password is stored here, only the environment-variable name. Do not put real passwords or private server addresses in examples, docs, or commits.

| Field | Constraint |
|---|---|
| `schema` / `version` | Must be `tsubasa-sharp.client-profile` and integer `1`; no v0/v2 migration |
| `name` | Non-empty, trimmed, at most 64 characters, no control characters |
| `serverHost` | Non-empty host name or IP, no whitespace or control characters |
| `serverPort` | `1..65535` |
| `passwordEnvironmentVariable` | Stores only the variable name; `[A-Z][A-Z0-9_]{0,127}` |
| `fecGeneration` | `1..256` |
| `fecRepairs` | `0..256`; must be greater than 0 when `harq: true` |
| `harq` / `reorder` | Booleans; preview engine options, not proof of real network behavior |
| `obfsPrefix` | Lowercase `off`, `tls`, or `random`; `tls`/`random` implicitly enables obfuscation in `socks5 --profile` |

Unknown fields, duplicate fields, missing required fields, wrong types, invalid enum values, a non-object root, or a document over **16 KiB** are rejected. A profile is UTF-8 JSON with no executable scripts or environment-variable expansion. A share URI is decoded into this profile in memory; a share password is not written into the profile.

## Local storage and the profile folder

The UI data root is `TsubasaSharp` under the OS `LocalApplicationData`: normally `%LOCALAPPDATA%\TsubasaSharp` on Windows and `${XDG_DATA_HOME:-~/.local/share}/TsubasaSharp` on Linux; other platforms follow the .NET local application-data directory. In a source run, these folders are only created when the UI writes. Install scripts and the release workflow do not change the profile format described here.

| Path (inside the data root) | Contents |
|---|---|
| `profiles/` | One `{id}.profile.json` per profile |
| `profiles/active-profile` | Text pointer containing one active profile ID (plus newline) |
| `shell-theme.txt` | `Light`, `Dark`, or `System` |
| `shell-language.txt` | `zh-Hans` (default) or `en-US` |
| `system-proxy-ledger.json` | System-proxy restore ledger; appears only when the manager uses it; do not edit as an ordinary setting |

A profile ID must match `[a-z0-9][a-z0-9-]{0,39}` and must not be a reserved Windows device name. The folder holds at most **64** top-level `*.profile.json` files (corrupt files count). Saves use a same-directory temporary file then a move; by default existing files are not overwritten, while UI editing or confirmed share import explicitly overwrites. UI share import derives a slug-style ID and asks before replacing that ID. There is no cross-process write lock or parent-directory `fsync` guarantee, and corrupt files are not silently replaced. CLI `--profile PATH` reads one profile from any path, without requiring this folder or the ID rule.

## Presets are not defaults

- `client`/`server` without `--basic` or explicit FEC use adaptive loss probing: a sender enables outer FEC (generation 16, repairs 8) + HARQ if fewer than 80% of a probe round's replies return. Lossless paths stay basic. `socks5` and `tun` ignore a profile's FEC/HARQ/reorder fields with a warning. `serve` is stricter: it accepts only relay-baseline `fecGeneration=16`, `fecRepairs=0`, `harq=false`, `reorder=false` and rejects other tuning with `E_SERVE_PROFILE_UNSUPPORTED`.
- The new-profile form uses candidate preset `china-lossy-v1` defaults: `fecGeneration=16`, `fecRepairs=8`, `harq=false`, `reorder=false`, `obfsPrefix=off`. It comes from the only positive-goodput configuration on the CN–NL path in the v19 public benchmark; it is **not** a global optimum, lossless solution, automatic policy, or performance acceptance. See the [v19 report](../dev/benchmarks/public-links-v19-zh.md).
- A preset does not take over a session automatically. You still create/select an active profile, provide a password, and explicitly start. There is no automatic carrier switching or default TUN.

## How the UI finds the CLI

The desktop preview must locate the CLI before it can start a local mixed-proxy session. Search order:

1. An explicit session option override (embedding/tests only);
2. Environment variable `TSUBASA_CLI_PATH`;
3. `tsubasa-sharp` (`.exe`, extensionless, `.dll`) beside the application, then legacy-compatible `TsubasaSharp.Cli` names;
4. Walk up from the app directory to the repository's `src/TsubasaSharp.Cli/bin/Release/net11.0`, then `Debug`, checking the same names.

For a `.dll`, the host locates `dotnet` via `DOTNET_HOST_PATH`, `DOTNET_ROOT`, the current host/`PATH`, and the user `.dotnet` directory. Building the CLI as described in Quick start is enough for a source desktop run. If a moved install cannot find it, set `TSUBASA_CLI_PATH` to the actual CLI file and restart the app.

## Precedence when the CLI uses a profile

`socks5 --profile PATH` takes default server host/port, obfuscation prefix, and password environment-variable name from the profile. Explicit `--server`, `--listen`, `--password`, `--obfs`, and `--obfs-prefix` override the corresponding profile values. Without `--listen`, the default is `127.0.0.1:1080`; `--listen` accepts port 0. The profile is fully validated, but its FEC, HARQ, and reorder fields are **ignored** in stream mode with one stderr warning. For all options see the [CLI command reference](cli.md).

`tun --profile PATH` uses the same strict profile for server host/port, password environment-variable name, and obfuscation prefix; explicit `--password`/`--obfs`/`--obfs-prefix` override. Its rules, DNS, interface, MTU and journal are separate CLI options, not profile fields, and it ignores profile FEC/HARQ/reorder while warning. `serve` uses the separate strict server config v1, not a client profile.

`doctor --profile PATH` reuses strict profile validation but only checks the file: no connect, no reading/printing the named password environment variable, no service inspection. See [doctor](cli.md#doctor-offline-preflight).

## Share URIs, import/export, and QR

**Committed wiring (`07c7488`, `c8668f7`, `fac46c2`):**

- **UI import:** a Share button opens a modal for pasted text or a UTF-8 file containing one URI (file cap 64 KiB, text cap 8192 after trim). Import validates locally, derives a profile ID, asks to overwrite if it exists, saves the profile, and stores the password in the run's memory-only store. With no active profile it becomes active. Imported passwords are not persisted.
- **UI export:** Dashboard can copy a share URI only when an active profile's password is currently in memory and encodable (32–1024 UTF-8 bytes). The full URI, including plaintext password, goes to the OS clipboard; success/failure is reported. There is no UI QR rendering, scanning, or share-file save.
- **CLI:** `share inspect`/`share export` validate one URI and print redacted, secret-free text or JSON (`containsSecret=false`, `encrypted=false`); `share qr` renders the full URI to the terminal and/or an owner-only PNG (explicit secret output; `--json` never contains secret material). `setup server` creates the separate server config and a share URI/terminal QR, with `--uri-file`/`--qr-png` options. See the [CLI reference](cli.md).

**Share format and library boundaries:**

- **URI shape:** `tsubasa-sharp://v1/share?host=...&port=...&name=...&fecGeneration=...&fecRepairs=...&harq=...&reorder=...&obfsPrefix=...&env=...&secret=...`. `env` may be omitted (default `TSUBASA_PASSWORD`); `secret` is required and is the **plaintext password as 32..1024 UTF-8 bytes**. The whole URI is capped at 8192 UTF-16 units. Field order, strict percent-encoding, unknown/duplicate keys, and field ranges are validated. Treat the URI as a credential; never log, screenshot, or post it publicly.
- **Password generation:** `SharePassword.Generate(byteCount = 32)` uses cryptographic randomness; default 32 bytes become 43 unpadded base64url characters, with 32..1024 bytes allowed. This does not store the password securely.
- **URI codec:** `ShareUriCodec.Encode` / `Decode` / `TryDecode` / `EncodeDocument`; `ShareProfile` provides `Validate()` and `ToClientProfile()`, mapping only in memory without setting environment variables or writing files.
- **Import:** `ShareImport.ImportText` / `ImportFile` return result objects rather than throwing validation exceptions. `ImportFile` reads strict UTF-8 with a default 64 KiB file cap; text is capped at 8192 after trimming. One leading BOM and ASCII whitespace at both ends are removed.
- **Redacted export:** `ShareExport.ToJson` / `ToText` produce schema `tsubasa-sharp.share.export` v1 with `containsSecret=false`, `encrypted=false`. `integritySha256` is an unkeyed checksum for accidental changes; it is **not a MAC, signature, or encrypted backup** and cannot recover the password.
- **QR rendering:** `TsubasaSharp.Qr.QrCodeRenderer` renders UTF-8 text (including a share URI) to terminal characters or PNG bytes and saves it; maximum payload 2331 UTF-8 bytes; validation/error messages do not echo the payload. It neither encrypts nor scans QR codes. It is wired into `share qr` and `setup server`; the UI does not call it.

For details see the [Share library README](../../src/TsubasaSharp.Share/README.md) and the `src/TsubasaSharp.Qr` project.

## Server configuration (generated by `setup server`)

Server config is **not** the client profile and is not consumed by the UI. `setup server` creates strict UTF-8 JSON schema `tsubasa-sharp.server.config`, version `1`, mode `relay`, with fields `schema`, `version`, `mode`, `listen`, `advertise`, `name`, `password`, `fecGeneration`, `fecRepairs`, `harq`, `reorder`, `obfsPrefix`. Unknown/duplicate/missing fields are rejected by `serve`; the file contains the server password and is written owner-only. Default Linux path `/etc/tsubasa-sharp/server.json`; Windows/macOS use a per-user directory. `serve --config PATH` is the committed reader; it accepts only the relay baseline tuning (`fecGeneration=16`, `fecRepairs=0`, `harq=false`, `reorder=false`) and writes a state file for `status`. See [CLI reference](cli.md), [Installation](installation.md), and the [Linux packaging slice](installation.md).

## Configuration features not implemented

There is no graphical rule/DNS editor, UI TUN control, node groups, latency groups, process rules, rule-set download, QR scanning, Clash/subscription import, encrypted backup, cloud sync, or multi-config generation. UI QR rendering, share-file save and an update entry do not exist. DoH/DoT transports, bundled `data/rule-data` and signed-update verification/HTTPS staging are independent libraries, not profile fields, and are not wired into TUN/UI/CLI update flows. Target behavior in PLAN cannot be enabled by hand-editing the current v1 profile. See [Security and privacy](security-privacy.md).

---

[简体中文](../zh-CN/configuration.md) · [English](configuration.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
