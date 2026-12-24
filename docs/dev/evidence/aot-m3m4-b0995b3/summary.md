## M1 CLI NativeAOT smoke

| Field | Value |
|---|---|
| Result | **PASS** |
| Commit | `b0995b36fb68329b7166a66b9d65e5ef5c85afbd` |
| OS / RID | Ubuntu 26.04.1 LTS / `linux-x64` |
| .NET SDK | `11.0.101` |
| Native binary | `TsubasaSharp.Cli` (ELF) — 3759272 bytes, SHA-256 `e9b686322937f38a36b6406d26c7678e1da25bb8323f0ab508f4136ae35ba070` |
| `--help` | PASS (exit 0, 3370 stdout bytes, FEC options present: True, M3/M4 options present: True) |
| Loopback UDP smoke | PASS — echoed 1024/1024 bytes byte-for-byte; client and server tunnel established; baseline fec=off |
| Loopback UDP FEC smoke | PASS — outer FEC repairs=2, gen=4; echoed 5120/5120 bytes byte-for-byte; both ready logs show capabilities=0x0 fec=gen=4,repairs=2 |
| M3 relay+socks5 | PASS — relay+socks5 ready (obfs=False); 4/4 SOCKS5 echoes byte-for-byte (1/1024/65536/131072 bytes, 197633 bytes total); cleanup=True |
| M4 relay+socks5 (obfs tls) | PASS — relay+socks5 ready (obfs=True); 4/4 SOCKS5 echoes byte-for-byte (1/1024/65536/131072 bytes, 197633 bytes total); cleanup=True |
| M3/M4 proxy smoke | PASS — 2/2 stages, 8/8 echoes, 395266 bytes; cleanup=True; summary: `/home/runner/work/Tsubasa-Sharp/Tsubasa-Sharp/artifacts/m1-cli-aot/linux-x64/m3m4-summary.json` |
| Logs | `/home/runner/work/Tsubasa-Sharp/Tsubasa-Sharp/artifacts/m1-cli-aot/linux-x64/logs` |
