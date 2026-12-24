# M2 FEC loss-recovery interop evidence

Result: **PASS** — four independent loopback directions, one dropped source datagram per run.

- Generated (UTC): 2026-12-24 15:41:21 UTC
- Repository HEAD: `c47c1b5b93d3994115d7c703c1b27eb13a6752bb`
- Command: `pwsh -NoProfile -File scripts/interop/run-m2-fec-loss.ps1` (or with `-SkipBuild`)
- Configuration: 4000-byte echo; FEC generation=4 (upstream=4); repairs=1; HARQ disabled; upstream window=none; per-run timeout=15s.

## Scenario results

| # | Path | Proxy drop | Independent recovery evidence | PASS line |
|---:|---|---|---|---|
| 1 | our client -> upstream server; client -> server (handshake initiator -> responder) | direction=c2s, bytes=1192, count=1 | one-shot UDP echo success; proxy forwarded 1200-byte repair after dropping 1192-byte source | `PASS scenario=1-our-client-to-upstream-server direction=c2s dropBytes=1192 drops=1 repairForwarded=1200 echoBytes=4000 echo=exact-once recovery=upstream-echo-success` |
| 2 | upstream server -> our client; server -> client (handshake responder -> initiator) | direction=s2c, bytes=1444, count=1 | our client logged `fec recovered symbols=1` and exact echo | `PASS scenario=2-upstream-server-to-our-client direction=s2c dropBytes=1444 drops=1 repairForwarded=1452 echoBytes=4000 recovery=our-client-log-symbols-1` |
| 3 | upstream client -> our server; client -> server (handshake initiator -> responder) | direction=c2s, bytes=1444, count=1 | our server logged `fec recovered symbols=1` and exact echo | `PASS scenario=3-upstream-client-to-our-server direction=c2s dropBytes=1444 drops=1 repairForwarded=1452 echoBytes=4000 recovery=our-server-log-symbols-1` |
| 4 | our server -> upstream client; server -> client (handshake responder -> initiator) | direction=s2c, bytes=616, count=1 | upstream client `tsubasa_recovered_total 1` and exact echo | `PASS scenario=4-our-server-to-upstream-client direction=s2c dropBytes=616 drops=1 repairForwarded=1200 echoBytes=4000 recovery=upstream-client-metrics-1` |

## Observed witness lines

### Scenario 1: our client -> upstream server

```text
drop-hit direction=c2s bytes=1192 ordinal=1
forward direction=c2s bytes=1200
echo 4000 bytes to 127.0.0.1:52695
tsubasa-sharp client: ready listen=127.0.0.1:64024 server=127.0.0.1:64022 capabilities=0x0 fec=gen=4,repairs=1
```

### Scenario 2: upstream server -> our client

```text
drop-hit direction=s2c bytes=1444 ordinal=1
forward direction=s2c bytes=1452
tsubasa-sharp client: fec recovered symbols=1
echo 4000 bytes to 127.0.0.1:59954
```

### Scenario 3: upstream client -> our server

```text
drop-hit direction=c2s bytes=1444 ordinal=1
forward direction=c2s bytes=1452
tsubasa-sharp server: session 43f80ee7: fec recovered symbols=1
echo 4000 bytes to 127.0.0.1:53063
```

### Scenario 4: our server -> upstream client

```text
drop-hit direction=s2c bytes=616 ordinal=1
forward direction=s2c bytes=1200
tsubasa_recovered_total 1
echo 4000 bytes to 127.0.0.1:64828
```

## How the loss is targeted

`m2-fec-loss-proxy.ps1` forwards UDP between the two peers and does not decrypt traffic. It observes the handshake response, sets `established`, and with `-ArmAfterHandshake` arms before forwarding that response to the initiator. Only packets after the handshake take the drop path. It drops exactly one post-handshake packet matching the configured direction and exact wire length, then forwards every other packet. If no exact-length packet is seen or no exact echo returns, the runner throws with the observed logs rather than retrying.

Wire lengths observed for the 4000-byte payload under `-fec-gen 4`: our sender emits sources 1192, 1192, 1192, 616 and repair 1200 bytes; upstream emits sources 1444, 1444, 1256 and repair 1452 bytes. Scenario 1 drops a 1192-byte source; scenarios 2 and 3 drop an upstream 1444-byte source; scenario 4 drops our 616-byte final source so upstream counts a delivered application datagram reconstructed from FEC (`tsubasa_recovered_total=1`).

## Provenance and limitations

- Binary: `<repo>/artifacts/m2-fec-loss/cli/TsubasaSharp.Cli.dll` SHA-256 `9b084a114a4f93f83db71ed9b0e3a3122e89bf19dacd01dbe6d5b6a882718a2b`
- Binary: `<repo>/artifacts/m1/upstream/tsubasa-client.exe` SHA-256 `4f81ed49599d500dcda11614038839517cfb4983bfa40332d3a9ae473980d529`
- Binary: `<repo>/artifacts/m1/upstream/tsubasa-server.exe` SHA-256 `9e619e58ab76f054074f8fcb6f16e4e092a0f7540a70b3cecabaa5844f8686ea`
- Loopback-only, fresh processes and ports per scenario, one repair per generation, no HARQ. Each scenario injects exactly one loss; this does not exercise multi-loss recovery, loss after retransmission/NACK, or upstream server metric accounting.
- The upstream server in this checkout has no metrics endpoint. Scenario 1 therefore proves upstream recovery by dropping a required source and observing a successful exact echo from a single UDP datagram, plus the proxy forwarding the repair. Scenarios 2 and 3 use our explicit recovery counters; scenario 4 uses the upstream client Prometheus counter.

## Raw logs

- `m2-fec-loss-s1-echo.err.log`
- `m2-fec-loss-s1-echo.out.log`
- `m2-fec-loss-s1-our-client.err.log`
- `m2-fec-loss-s1-our-client.out.log`
- `m2-fec-loss-s1-proxy.err.log`
- `m2-fec-loss-s1-proxy.out.log`
- `m2-fec-loss-s1-upstream-server.err.log`
- `m2-fec-loss-s1-upstream-server.out.log`
- `m2-fec-loss-s2-echo.err.log`
- `m2-fec-loss-s2-echo.out.log`
- `m2-fec-loss-s2-our-client.err.log`
- `m2-fec-loss-s2-our-client.out.log`
- `m2-fec-loss-s2-proxy.err.log`
- `m2-fec-loss-s2-proxy.out.log`
- `m2-fec-loss-s2-upstream-server.err.log`
- `m2-fec-loss-s2-upstream-server.out.log`
- `m2-fec-loss-s3-echo.err.log`
- `m2-fec-loss-s3-echo.out.log`
- `m2-fec-loss-s3-our-server.err.log`
- `m2-fec-loss-s3-our-server.out.log`
- `m2-fec-loss-s3-proxy.err.log`
- `m2-fec-loss-s3-proxy.out.log`
- `m2-fec-loss-s3-upstream-client.err.log`
- `m2-fec-loss-s3-upstream-client.out.log`
- `m2-fec-loss-s4-echo.err.log`
- `m2-fec-loss-s4-echo.out.log`
- `m2-fec-loss-s4-our-server.err.log`
- `m2-fec-loss-s4-our-server.out.log`
- `m2-fec-loss-s4-proxy.err.log`
- `m2-fec-loss-s4-proxy.out.log`
- `m2-fec-loss-s4-upstream-client.err.log`
- `m2-fec-loss-s4-upstream-client.metrics.prom.log`
- `m2-fec-loss-s4-upstream-client.out.log`

The full runner transcript is in `m2-fec-loss-run.log`.
