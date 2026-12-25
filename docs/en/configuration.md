# Configuration and local data

> Last updated: 2026-12-25 · Status: client preview profile v1; not the complete client configuration model

[简体中文](../zh-CN/configuration.md) · **English**

## Two different things called "configuration"

The configuration actually persisted and used by the preview UI is a **client preview profile v1**: a server endpoint, port, password environment-variable name, and FEC/HARQ/reorder/obfuscation options. It does **not** contain rules, DNS, TUN, proxy groups, or other complete client settings. The full Profile described in [PLAN](../PLAN.md) section 6.2 (nodes, groups, rules, DNS, TUN preferences, and so on) is a target design. There is currently no Clash YAML/Mihomo/sing-box import, subscription, cloud sync, or WebDAV backup. Share URIs and redacted import/export exist as a library (below), but are not wired into the UI/CLI.

## Profile JSON format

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

The example is syntax-only, using a reserved documentation address and test values; it is **not a working connection**. A real password is not stored here, only the environment-variable name. Do not put real passwords or private server addresses in examples, docs, or commits.

| Field | Constraint |
|---|---|
| `schema` / `version` | Must be `tsubasa-sharp.client-profile` and integer `1`; no v0/v2 migration |
| `name` | Non-empty, trimmed, at most 64 characters, no control characters |
| `serverHost` | Non-empty host name or IP, no whitespace or control characters |
| `serverPort` | `1..65535` |
| `passwordEnvironmentVariable` | Stores only the variable name; matches `[A-Z][A-Z0-9_]{0,127}` |
| `fecGeneration` | `1..256` |
| `fecRepairs` | `0..256`; must be greater than 0 when `harq: true` |
| `harq` / `reorder` | Booleans; preview engine options, not proof of real network behavior |
| `obfsPrefix` | Lowercase `off`, `tls`, or `random`; `tls`/`random` implicitly enables obfuscation in `socks5 --profile` |

Unknown fields, duplicate fields, missing required fields, wrong types, invalid enum values, a non-object root, or a document over **16 KiB** are rejected. A preview profile is UTF-8 JSON with no executable scripts or environment-variable expansion.

## Local storage and the profile folder

The UI data root is `TsubasaSharp` under the OS `LocalApplicationData`: normally `%LOCALAPPDATA%\TsubasaSharp` on Windows and `${XDG_DATA_HOME:-~/.local/share}/TsubasaSharp` on Linux; other platforms follow the .NET local application-data directory. Without an installer, these folders are only created when the UI writes.

| Path (inside the data root) | Contents |
|---|---|
| `profiles/` | One `{id}.profile.json` per profile |
| `profiles/active-profile` | Text pointer containing one active profile ID (plus newline) |
| `shell-theme.txt` | `Light`, `Dark`, or `System` |
| `shell-language.txt` | `zh-Hans` (default) or `en-US` |
| `system-proxy-ledger.json` | System-proxy restore ledger; appears only when the manager uses it; do not edit it as an ordinary setting |

UI details: a profile ID must match `[a-z0-9][a-z0-9-]{0,39}` and must not be a reserved Windows device name. The folder holds at most **64** top-level `*.profile.json` files (corrupt files count). Saves use a same-directory temporary file then a move; by default existing files are not overwritten, while UI editing explicitly overwrites. There is no cross-process write lock or parent-directory `fsync` guarantee, and corrupt files are not silently replaced. CLI `--profile PATH` reads one profile from any path, without requiring this folder or the ID rule.

## Presets are not defaults

- The CLI engine keeps conservative defaults: FEC, HARQ, reorder, and obfuscation are off by default (see the adaptive default for `client`/`server` in the [CLI reference](cli.md)). `socks5` never applies a profile's FEC/HARQ/reorder fields and prints a warning that they are ignored.
- The new-profile form uses candidate preset `china-lossy-v1` defaults: `fecGeneration=16`, `fecRepairs=8`, `harq=false`, `reorder=false`, `obfsPrefix=off`. It comes from the only positive-goodput configuration on the CN–NL path in the v19 public benchmark. It is **not** a global optimum, lossless solution, automatic policy, or new performance acceptance. See the [v19 report](../dev/benchmarks/public-links-v19-zh.md) for data.
- The preset does not take over a session automatically. You still create/select an active profile, provide a password, and explicitly start. There is no automatic carrier switching or default TUN.

## How the UI finds the CLI

The desktop preview must locate the CLI before it can start a local SOCKS5 session. Search order:

1. An explicit session option override (embedding/tests only);
2. Environment variable `TSUBASA_CLI_PATH`;
3. `tsubasa-sharp` (`.exe`, extensionless, `.dll`) beside the application, then legacy-compatible `TsubasaSharp.Cli` names;
4. Walk up from the app directory to the repository's `src/TsubasaSharp.Cli/bin/Release/net11.0`, then `Debug`, checking the same names.

For a `.dll`, the host locates `dotnet` via `DOTNET_HOST_PATH`, `DOTNET_ROOT`, the current host/`PATH`, and the user `.dotnet` directory. Building the CLI as described in Quick start is enough for a source desktop run. If a moved install cannot find it, set `TSUBASA_CLI_PATH` to the actual CLI file and restart the app.

## Precedence when the CLI uses a profile

`socks5 --profile PATH` takes default server host/port, obfuscation prefix, and password environment-variable name from the profile. Explicit `--server`, `--listen`, `--password`, `--obfs`, and `--obfs-prefix` override the corresponding profile values. Without `--listen`, the default is `127.0.0.1:1080`; `--listen` accepts port 0 for an OS-assigned port. The profile is still fully validated, but its FEC, HARQ, and reorder fields are **ignored** in SOCKS5 stream mode with one stderr warning. For all options and examples, see the [CLI command reference](cli.md).

`doctor --profile PATH` reuses the same strict profile validation but only checks the file: it does not connect, read or print the profile's named password environment variable, or inspect system services; see [doctor](cli.md#doctor-offline-preflight).

## Share URIs and redacted export (library only, no UI/CLI yet)

The `TsubasaSharp.Share` library (`6aa92d5`) implements versioned share URIs, password generation, and redacted import/export; `TsubasaSharp.Qr` (`068704c`) provides terminal and PNG QR rendering libraries. They are **not wired into the UI or CLI in the committed baseline**: there is no share/import entry point, scanning, remote subscription, Clash/YAML import, or automatic profile-folder write. The libraries write no files, change no environment variables, and do not put the password into `ClientProfile`. The committed UI cannot paste a share URI to import a connection; the API below is the library boundary for integrators and tests. At the time of writing (2026-12-25), the working tree contains an uncommitted `share inspect/export` CLI preview, but it is not validated by this page and is not a delivered command; it is not documented below as usable.

- **URI shape:** `tsubasa-sharp://v1/share?host=...&port=...&name=...&fecGeneration=...&fecRepairs=...&harq=...&reorder=...&obfsPrefix=...&env=...&secret=...`. `env` may be omitted (default `TSUBASA_PASSWORD`); `secret` is required and is the **plaintext password as 32..1024 UTF-8 bytes**. The whole URI is capped at 8192 UTF-16 units. Field order, strict percent-encoding, unknown/duplicate keys, and field ranges are validated. The URI contains a secret and must not be logged, screenshotted, or posted publicly.
- **Password generation:** `SharePassword.Generate(byteCount = 32)` uses cryptographic randomness; the default 32 bytes become 43 unpadded base64url characters, with 32..1024 bytes allowed. This does not store the password securely.
- **URI codec:** `ShareUriCodec.Encode` / `Decode` / `TryDecode` / `EncodeDocument`; `ShareProfile` provides `Validate()` and `ToClientProfile()`, the latter only maps in memory and neither sets environment variables nor writes files.
- **Import:** `ShareImport.ImportText` / `ImportFile` return result objects rather than throwing validation exceptions. `ImportFile` reads strict UTF-8 with a default 64 KiB file cap; text is capped at 8192 after trimming. One leading BOM and ASCII whitespace at both ends are removed.
- **Redacted export:** `ShareExport.ToJson` / `ToText` produce redacted diagnostic/export text with schema `tsubasa-sharp.share.export` v1, `containsSecret=false`, and `encrypted=false`. `integritySha256` is an unkeyed checksum that only detects accidental changes; it is **not a MAC, signature, or encrypted backup** and cannot recover the password.
- **QR rendering library:** `TsubasaSharp.Qr.QrCodeRenderer` can render UTF-8 text (including a share URI) to terminal characters or PNG bytes and save it; the maximum payload is 2331 UTF-8 bytes, and validation/error messages do not echo the payload. It neither encrypts the URI nor scans QR codes. The committed CLI/UI does not call it; the uncommitted `setup server`/`share` previews do not generate QR codes either.

For implementation details, safe-error rules, and wiring guidance, see the [Share library README](../../src/TsubasaSharp.Share/README.md).

## Configuration features not implemented

There is no graphical rule/DNS editor, TUN routing, node groups, latency groups, process rules, rule-set download, delivered UI/CLI share URI/QR/scanning, automatic import of a share URI into a profile, encrypted backup, proxy groups, remote subscriptions, or multi-config generation. The `Share` and `Qr` library APIs do not write the profile folder, and the committed UI/CLI does not call them. The uncommitted `share` CLI preview in the working tree only describes/exports redacted data; it saves no profile and renders no QR code. The uncommitted `setup server` preview uses a new server-config schema, not the client v1 profile described here, and is not a formal install flow. Target behavior in PLAN cannot be enabled by hand-editing the current client v1 profile. See [Security and privacy](security-privacy.md) for boundaries.

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
