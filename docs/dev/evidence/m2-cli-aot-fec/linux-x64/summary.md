## M1 CLI NativeAOT smoke

| Field | Value |
|---|---|
| Result | **PASS** |
| Commit | `5a70c6fc8d41d24c2a02a58219be84c3984ae99a` |
| OS / RID | Ubuntu 26.04.1 LTS / `linux-x64` |
| .NET SDK | `11.0.101` |
| Native binary | `TsubasaSharp.Cli` (ELF) — 3268920 bytes, SHA-256 `d25003144cd2d60ba1bf91544cc19d197e577c4966726b5ef9e639ced610cd79` |
| `--help` | PASS (exit 0, 1490 stdout bytes, FEC options present: True) |
| Loopback UDP smoke | PASS — echoed 1024/1024 bytes byte-for-byte; client and server tunnel established; baseline fec=off |
| Loopback UDP FEC smoke | PASS — outer FEC repairs=2, gen=4; echoed 5120/5120 bytes byte-for-byte; both ready logs show capabilities=0x0 fec=gen=4,repairs=2 |
| Logs | `/home/runner/work/Tsubasa-Sharp/Tsubasa-Sharp/artifacts/m1-cli-aot/linux-x64/logs` |
