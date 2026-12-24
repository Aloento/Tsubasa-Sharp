## M1 CLI NativeAOT smoke

| Field | Value |
|---|---|
| Result | **PASS** |
| Commit | `28ef5f18be0d66bd5ee499115c91556c51959637` |
| OS / RID | Microsoft Windows 10.0.26100 / `win-x64` |
| .NET SDK | `11.0.101` |
| Native binary | `TsubasaSharp.Cli.exe` (PE) — 3537920 bytes, SHA-256 `3bba303a0644edfa8ef1338faf00937a8d76cf473817aa1449275fd19ca75ade` |
| `--help` | PASS (exit 0, 2584 stdout bytes, FEC options present: True, M3/M4 options present: True) |
| Loopback UDP smoke | PASS — echoed 1024/1024 bytes byte-for-byte; client and server tunnel established; baseline fec=off |
| Loopback UDP FEC smoke | PASS — outer FEC repairs=2, gen=4; echoed 5120/5120 bytes byte-for-byte; both ready logs show capabilities=0x0 fec=gen=4,repairs=2 |
| M3 relay+socks5 | PASS — relay+socks5 ready (obfs=False); 4/4 SOCKS5 echoes byte-for-byte (1/1024/65536/131072 bytes, 197633 bytes total); cleanup=True |
| M4 relay+socks5 (obfs tls) | PASS — relay+socks5 ready (obfs=True); 4/4 SOCKS5 echoes byte-for-byte (1/1024/65536/131072 bytes, 197633 bytes total); cleanup=True |
| M3/M4 proxy smoke | PASS — 2/2 stages, 8/8 echoes, 395266 bytes; cleanup=True; summary: `D:\a\Tsubasa-Sharp\Tsubasa-Sharp\artifacts\m1-cli-aot\windows-x64\m3m4-summary.json` |
| Logs | `D:\a\Tsubasa-Sharp\Tsubasa-Sharp\artifacts\m1-cli-aot\windows-x64\logs` |
