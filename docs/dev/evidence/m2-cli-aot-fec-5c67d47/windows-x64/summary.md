## M1 CLI NativeAOT smoke

| Field | Value |
|---|---|
| Result | **PASS** |
| Commit | `5c67d475c21766d5a5f57a055698884c9fe75f03` |
| OS / RID | Microsoft Windows 10.0.26100 / `win-x64` |
| .NET SDK | `11.0.101` |
| Native binary | `TsubasaSharp.Cli.exe` (PE) — 3537920 bytes, SHA-256 `d8d7593f9279761bc51f8f924d3cef335c86ca9acd6b24ed5fb1098c06c51c9f` |
| `--help` | PASS (exit 0, 2584 stdout bytes, FEC options present: True) |
| Loopback UDP smoke | PASS — echoed 1024/1024 bytes byte-for-byte; client and server tunnel established; baseline fec=off |
| Loopback UDP FEC smoke | PASS — outer FEC repairs=2, gen=4; echoed 5120/5120 bytes byte-for-byte; both ready logs show capabilities=0x0 fec=gen=4,repairs=2 |
| Logs | `D:\a\Tsubasa-Sharp\Tsubasa-Sharp\artifacts\m1-cli-aot\windows-x64\logs` |
