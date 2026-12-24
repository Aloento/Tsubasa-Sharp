## M1 CLI NativeAOT smoke

| Field | Value |
|---|---|
| Result | **FAIL** |
| Commit | `ab3c0ae187de2bbfdd6dd05bc189d510b072cee2` |
| OS / RID | Microsoft Windows 10.0.26100 / `win-x64` |
| .NET SDK | `11.0.101` |
| Native binary | `TsubasaSharp.Cli.exe` (PE) — 3049984 bytes, SHA-256 `df4dac5e28aed7e37e599337c9bfbe495fceb1f98693c715dd739ff0d94df1a6` |
| `--help` | PASS (exit 0, 1514 stdout bytes) |
| Loopback UDP smoke | FAIL — echoed 0/1024 bytes |
| Error (echo) | server exited with code 1 before echoing the payload; client stderr: tsubasa-sharp client: deriving password key (Argon2id)... tsubasa-sharp client: ready listen=127.0.0.1:51388 server=127.0.0.1:51387 capabilities=0x0 fec=off tsubasa-sharp client: established 127.0.0.1:51389 -> 127.0.0.1:51387 si... |
| Logs | `D:\a\Tsubasa-Sharp\Tsubasa-Sharp\artifacts\m1-cli-aot\windows-x64\logs` |
