## M1 CLI NativeAOT smoke

| Field | Value |
|---|---|
| Result | **PASS** |
| Commit | `5c67d475c21766d5a5f57a055698884c9fe75f03` |
| OS / RID | Ubuntu 26.04.1 LTS / `linux-x64` |
| .NET SDK | `11.0.101` |
| Native binary | `TsubasaSharp.Cli` (ELF) — 3705448 bytes, SHA-256 `c67666e34e6965bfb396658a8f5ed6d216859c055a9af26336caed442a03cf48` |
| `--help` | PASS (exit 0, 2547 stdout bytes, FEC options present: True) |
| Loopback UDP smoke | PASS — echoed 1024/1024 bytes byte-for-byte; client and server tunnel established; baseline fec=off |
| Loopback UDP FEC smoke | PASS — outer FEC repairs=2, gen=4; echoed 5120/5120 bytes byte-for-byte; both ready logs show capabilities=0x0 fec=gen=4,repairs=2 |
| Logs | `/home/runner/work/Tsubasa-Sharp/Tsubasa-Sharp/artifacts/m1-cli-aot/linux-x64/logs` |
