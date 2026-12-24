## M1 CLI NativeAOT smoke

| Field | Value |
|---|---|
| Result | **PASS** |
| Commit | `5a70c6fc8d41d24c2a02a58219be84c3984ae99a` |
| OS / RID | Microsoft Windows 10.0.26100 / `win-x64` |
| .NET SDK | `11.0.101` |
| Native binary | `TsubasaSharp.Cli.exe` (PE) — 3052032 bytes, SHA-256 `e359c1c7e9cac5ddc01524bb17f186c8837cdd8cb78b338078ab436758434835` |
| `--help` | PASS (exit 0, 1514 stdout bytes, FEC options present: True) |
| Loopback UDP smoke | PASS — echoed 1024/1024 bytes byte-for-byte; client and server tunnel established; baseline fec=off |
| Loopback UDP FEC smoke | PASS — outer FEC repairs=2, gen=4; echoed 5120/5120 bytes byte-for-byte; both ready logs show capabilities=0x0 fec=gen=4,repairs=2 |
| Logs | `D:\a\Tsubasa-Sharp\Tsubasa-Sharp\artifacts\m1-cli-aot\windows-x64\logs` |
