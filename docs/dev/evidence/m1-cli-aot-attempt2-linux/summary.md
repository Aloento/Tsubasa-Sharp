## M1 CLI NativeAOT smoke

| Field | Value |
|---|---|
| Result | **FAIL** |
| Commit | `9a2ba310cf8d344749e1a39afc6549ab88d74733` |
| OS / RID | Ubuntu 26.04.1 LTS / `linux-x64` |
| .NET SDK | `11.0.101` |
| Native binary | `TsubasaSharp.Cli` (ELF) — 3268920 bytes, SHA-256 `0fc25d41e4ef95d174fd1c5075b60918ce6d55337dc21c9f601482b76ed7b755` |
| `--help` | PASS (exit 0, 1490 stdout bytes) |
| Loopback UDP smoke | FAIL — echoed 0/1024 bytes |
| Error (echo) | no matching echo within 20s after 78 sends; client stderr: hed 127.0.0.1:51865 -> 127.0.0.1:48788 sid=381f8fac version=2 caps=0x0 tsubasa-sharp client: established 127.0.0.1:51865 -> 127.0.0.1:48788 sid=92b65c93 version=2 caps=0x0 tsubasa-sharp client: established 127.0.0.1:51865 -> 127.0.0.1:487... |
| Logs | `/home/runner/work/Tsubasa-Sharp/Tsubasa-Sharp/artifacts/m1-cli-aot/linux-x64/logs` |
