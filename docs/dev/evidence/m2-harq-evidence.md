# M2 HARQ / NACK loopback interop evidence

Result: **PASS** - four loopback directions against upstream Go oracle binaries with HARQ enabled, two source drops per run, one static repair, fresh NACK-requested repairs required.

- Generated (UTC): 2026-12-24 15:41:35 UTC
- Repository HEAD: c47c1b5b93d3994115d7c703c1b27eb13a6752bb (uncommitted worktree changes, if any, are noted above)
- Command: python scripts/interop/m2-harq-run.py (optional: --skip-build, --evidence-dir, length overrides)
- Configuration: 6000-byte echo payload; FEC generation=4 (upstream=4), static repairs=1; HARQ on both ends (our CLI --harq, upstream -harq=true); upstream window=none, calibrate=false, pmtu=false; per-run timeout=20s; drop count=2.
- Wire lengths used for loss: our full source=1192, our repair=1200, upstream full source=1444, upstream repair=1452. The first two post-handshake datagrams of the full-source length in the chosen direction are dropped; with 6000 bytes they are two source symbols of the first four-source generation (our sender: sources 0 and 1; upstream sender: sources 1 and 2, after its 1451-byte first source - its remaining full sources are 1444 bytes with the FieldFEC header). Static repair alone is rank-deficient for two erasures; the fresh repair generated from a NACK supplies the extra equation.

## Scenario results

| # | Path | Loss (direction, exact bytes, count) | HARQ witness | Independent recovery witness |
|---:|---|---|---|---|
| 1 | h1 | c2s, 1192 bytes, 2 | our sender answered upstream NACK (client log) | upstream server forwarded exact echo after two drops |
| 2 | h2 | s2c, 1444 bytes, 2 | our receiver NACK g0/h3/t0; client log | our client logged recovered symbols=2 after upstream fresh repair |
| 3 | h3 | c2s, 1444 bytes, 2 | our server receiver NACK g0/h3/t0; server log | our server logged recovered symbols=2 after upstream fresh repair |
| 4 | h4 | s2c, 1192 bytes, 2 | our server answered upstream NACK (server log) | upstream client tsubasa_recovered_total=1, delivered_total=1, app_bytes_down=6000 + exact echo |

### PASS lines

- PASS scenario=1-our-client-to-upstream-server direction=c2s dropBytes=1192 drops=2 repairForwarded=1200 repairsForwardedCount=3 echoBytes=6000 echo=exact-once recovery=upstream-server-forwarded-exact-echo
- PASS scenario=2-upstream-server-to-our-client direction=s2c dropBytes=1444 drops=2 repairForwarded=1452 repairsForwardedCount=2 echoBytes=6000 echo=exact-once recovery=our-client-log-symbols-2
- PASS scenario=3-upstream-client-to-our-server direction=c2s dropBytes=1444 drops=2 repairForwarded=1452 repairsForwardedCount=2 echoBytes=6000 echo=exact-once recovery=our-server-log-symbols-2
- PASS scenario=4-our-server-to-upstream-client direction=s2c dropBytes=1192 drops=2 repairForwarded=1200 repairsForwardedCount=3 echoBytes=6000 echo=exact-once recovery=upstream-client-metrics-recovered=1

## Observed witness lines

### Scenario 1: h1

    drop-hit direction=c2s bytes=1192 ordinal=1 dropped=1/2
    drop-hit direction=c2s bytes=1192 ordinal=2 dropped=2/2
    forward direction=c2s bytes=1200
    forward direction=c2s bytes=1200
    forward direction=c2s bytes=1200
    tsubasa-sharp client: fec harq answered repairs=1 entries=1
    echo 6000 bytes to 127.0.0.1:49518
    tsubasa-sharp client: established 127.0.0.1:49516 -> 127.0.0.1:64834 sid=2ef08397 version=2 caps=0x0

### Scenario 2: h2

    drop-hit direction=s2c bytes=1444 ordinal=1 dropped=1/2
    drop-hit direction=s2c bytes=1444 ordinal=2 dropped=2/2
    forward direction=s2c bytes=1452
    forward direction=s2c bytes=1452
    tsubasa-sharp client: fec harq nack entries=1 g0/h3/t0
    tsubasa-sharp client: fec recovered symbols=2
    echo 6000 bytes to 127.0.0.1:49528

### Scenario 3: h3

    drop-hit direction=c2s bytes=1444 ordinal=1 dropped=1/2
    drop-hit direction=c2s bytes=1444 ordinal=2 dropped=2/2
    forward direction=c2s bytes=1452
    forward direction=c2s bytes=1452
    tsubasa-sharp server: session fdae3c18: fec harq nack entries=1 g0/h3/t0
    tsubasa-sharp server: session fdae3c18: fec recovered symbols=2
    echo 6000 bytes to 127.0.0.1:54086

### Scenario 4: h4

    drop-hit direction=s2c bytes=1192 ordinal=1 dropped=1/2
    drop-hit direction=s2c bytes=1192 ordinal=2 dropped=2/2
    forward direction=s2c bytes=1200
    forward direction=s2c bytes=1200
    forward direction=s2c bytes=1200
    tsubasa-sharp server: session 9a940319: fec harq answered repairs=1 entries=1
    tsubasa_delivered_total 1
    echo 6000 bytes to 127.0.0.1:57432

## What this proves and how it differs from upstream

- The proxy is opaque (no decryption). It arms after the handshake and drops exactly two post-handshake datagrams in the configured direction and exact wire length, then forwards everything else. Runner assertions require both drop-hit lines, at least two forwards of the repair wire length in that direction (one static plus at least one fresh NACK-answer repair), and the specific sender/receiver HARQ log witnesses above.
- Scenario 1 (our client -> upstream server): two our-source drops force upstream server recovery; our client logs that it answered the upstream NACK; upstream server forwards the exact echo to the app, which requires reassembly after the two drops. Scenario 2 (upstream server -> our client): our client logs NACK g0/h3/t0 and recovered symbols=2. These are the two paths where our receiver drives HARQ against upstream sender.
- Scenario 3 (upstream client -> our server): our server logs NACK g0/h3/t0 and recovered symbols=2. Scenario 4 (our server -> upstream client): our server logs that it answered the upstream NACK and upstream client reports tsubasa_recovered_total>=1 with delivered_total=1 and app_bytes_total down=6000 plus exact echo (upstream counts reconstructed application datagrams, not source symbols). These are the two paths where our sender answers upstream NACKs; upstream server has no metrics endpoint, so scenario 1 uses successful app reassembly/echo plus our answered repair log.
- Our receiver-driven policy observes an actual shortfall (k known from a repair), waits Settle=50 ms (or sees a newer generation), sends two copies 20 ms apart per Try, retries after 100 ms, max 3 tries, deadline 400 ms. Upstream NackScan uses 2*RTT (min 60 ms) and a shortfall newest-generation rule. Our sender mirrors upstream AnswerNack accounting: Have=distinct sources+accepted repairs, fresh seeds continuing after static repairs, Try dedupe (answered[gen]=Try+1), n=k-Have+(Try>0?1:0), k+8 total repairs, token budget (initial 256, +0.5*k per sealed generation, capped 256), retention count/byte/age bounded and configurable (defaults 64 generations, 4 MiB, 800 ms). Our CLI retains generations while HARQ is on and attaches the upstream-compatible FieldFEC advertisement (tag 0x10, flags HARQ|Keep, version 1) to FEC and NACK frames, reserving its 11 wire bytes inside the 1200-byte MTU.
- HARQ is opt-in in our CLI (--harq, requires FEC); without it there is no NACK scan, no sender retention/answers, no field advertisement, and capabilities remain 0. Upstream binaries were run with -harq=true; their default is true.
- Loopback only. No E1/E2 servers were touched. Each scenario uses fresh processes and ports and one exact echo probe; no retry or resend of the app probe is performed. The proxy selects by direction and length because it does not decrypt; runner parameters document the observed lengths, and the HARQ log assertions ensure recovery actually came from NACK-requested repairs rather than extra static repairs (repair forwards >=2 and static repair count is one per generation).
- Exact test/build results for this change are recorded separately in the final implementation report and in docs/dev/evidence/m2-harq-tests.log.

## Process invocations

    [h1-echo] %USERPROFILE%\scoop\apps\pwsh\current\pwsh.EXE -NoProfile -File <repo>\scripts\interop\udp-echo.ps1 -Listen 127.0.0.1:64832
    [h1-upstream-server] <repo>\artifacts\m1\upstream\tsubasa-server.exe -listen 127.0.0.1:64833 -upstream 127.0.0.1:64832 -window none -password <test-password> -fec -fec-gen 4 -fec-min 1 -harq=true -v
    [h1-proxy] %USERPROFILE%\scoop\apps\pwsh\current\pwsh.EXE -NoProfile -File <repo>\scripts\interop\m2-harq-proxy.ps1 -Listen 127.0.0.1:64834 -Upstream 127.0.0.1:64833 -Control 127.0.0.1:64835 -DropDirection c2s -DropLength 1192 -DropCount 2 -ArmAfterHandshake
    [h1-our-client] %USERPROFILE%/.dotnet/dotnet.exe <repo>\artifacts\m2-harq\cli\TsubasaSharp.Cli.dll client --listen 127.0.0.1:64836 --server 127.0.0.1:64834 --password <test-password> --fec-gen 4 --fec-repairs 1 --harq
    [h2-echo] %USERPROFILE%\scoop\apps\pwsh\current\pwsh.EXE -NoProfile -File <repo>\scripts\interop\udp-echo.ps1 -Listen 127.0.0.1:49520
    [h2-upstream-server] <repo>\artifacts\m1\upstream\tsubasa-server.exe -listen 127.0.0.1:49521 -upstream 127.0.0.1:49520 -window none -password <test-password> -fec -fec-gen 4 -fec-min 1 -harq=true -v
    [h2-proxy] %USERPROFILE%\scoop\apps\pwsh\current\pwsh.EXE -NoProfile -File <repo>\scripts\interop\m2-harq-proxy.ps1 -Listen 127.0.0.1:49522 -Upstream 127.0.0.1:49521 -Control 127.0.0.1:49523 -DropDirection s2c -DropLength 1444 -DropCount 2 -ArmAfterHandshake
    [h2-our-client] %USERPROFILE%/.dotnet/dotnet.exe <repo>\artifacts\m2-harq\cli\TsubasaSharp.Cli.dll client --listen 127.0.0.1:49524 --server 127.0.0.1:49522 --password <test-password> --fec-gen 4 --fec-repairs 1 --harq
    [h3-echo] %USERPROFILE%\scoop\apps\pwsh\current\pwsh.EXE -NoProfile -File <repo>\scripts\interop\udp-echo.ps1 -Listen 127.0.0.1:49530
    [h3-our-server] %USERPROFILE%/.dotnet/dotnet.exe <repo>\artifacts\m2-harq\cli\TsubasaSharp.Cli.dll server --listen 127.0.0.1:49531 --upstream 127.0.0.1:49530 --password <test-password> --fec-gen 4 --fec-repairs 1 --harq
    [h3-proxy] %USERPROFILE%\scoop\apps\pwsh\current\pwsh.EXE -NoProfile -File <repo>\scripts\interop\m2-harq-proxy.ps1 -Listen 127.0.0.1:49532 -Upstream 127.0.0.1:49531 -Control 127.0.0.1:49533 -DropDirection c2s -DropLength 1444 -DropCount 2 -ArmAfterHandshake
    [h3-upstream-client] <repo>\artifacts\m1\upstream\tsubasa-client.exe -listen 127.0.0.1:49534 -server 127.0.0.1:49532 -window none -calibrate=false -pmtu=false -fec=true -fec-gen 4 -fec-min 1 -harq=true -reorder=false -keepalive 0 -paths 1 -obfs=false -password <test-password> -v
    [h4-echo] %USERPROFILE%\scoop\apps\pwsh\current\pwsh.EXE -NoProfile -File <repo>\scripts\interop\udp-echo.ps1 -Listen 127.0.0.1:54090
    [h4-our-server] %USERPROFILE%/.dotnet/dotnet.exe <repo>\artifacts\m2-harq\cli\TsubasaSharp.Cli.dll server --listen 127.0.0.1:54091 --upstream 127.0.0.1:54090 --password <test-password> --fec-gen 4 --fec-repairs 1 --harq
    [h4-proxy] %USERPROFILE%\scoop\apps\pwsh\current\pwsh.EXE -NoProfile -File <repo>\scripts\interop\m2-harq-proxy.ps1 -Listen 127.0.0.1:54092 -Upstream 127.0.0.1:54091 -Control 127.0.0.1:54093 -DropDirection s2c -DropLength 1192 -DropCount 2 -ArmAfterHandshake
    [h4-upstream-client] <repo>\artifacts\m1\upstream\tsubasa-client.exe -listen 127.0.0.1:54094 -server 127.0.0.1:54092 -window none -calibrate=false -pmtu=false -fec=true -fec-gen 4 -fec-min 1 -harq=true -reorder=false -keepalive 0 -paths 1 -obfs=false -password <test-password> -metrics 127.0.0.1:54095 -v

## Provenance and raw logs

- Binary: <repo>/artifacts/m2-harq/cli/TsubasaSharp.Cli.dll SHA-256 5d3d1d0377f77feab879ffdca5048c61385aadc462362adb4139c73ecd3a8a18
- Binary: <repo>/artifacts/m1/upstream/tsubasa-client.exe SHA-256 4f81ed49599d500dcda11614038839517cfb4983bfa40332d3a9ae473980d529
- Binary: <repo>/artifacts/m1/upstream/tsubasa-server.exe SHA-256 9e619e58ab76f054074f8fcb6f16e4e092a0f7540a70b3cecabaa5844f8686ea
- `m2-harq-h1-echo.log`
- `m2-harq-h1-our-client.log`
- `m2-harq-h1-proxy.log`
- `m2-harq-h1-upstream-server.log`
- `m2-harq-h2-echo.log`
- `m2-harq-h2-our-client.log`
- `m2-harq-h2-proxy.log`
- `m2-harq-h2-upstream-server.log`
- `m2-harq-h3-echo.log`
- `m2-harq-h3-our-server.log`
- `m2-harq-h3-proxy.log`
- `m2-harq-h3-upstream-client.log`
- `m2-harq-h4-echo.log`
- `m2-harq-h4-our-server.log`
- `m2-harq-h4-proxy.log`
- `m2-harq-h4-upstream-client.log`
- `m2-harq-h4-upstream-client.metrics.prom.log`

The full runner transcript is in `m2-harq-run.log`.
