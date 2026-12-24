#!/usr/bin/env python3
"""M2 reorder loopback/interop runner.

Drives our CLI and the upstream Go oracle through an opaque UDP reorder proxy.
Three distinct 160-byte application datagrams are sent once each. After an explicit
arm command the proxy holds all three wire datagrams in one direction and
forwards them as 1,2,...,0. A receiver with --reorder must hand the application
the replies in 0,1,2 order; the default-off receiver must expose 1,2,0, proving
the injection and preserving the old behavior.
"""
import argparse
import datetime as _dt
import hashlib
import os
import secrets
import re
import shutil
import socket
import subprocess
import sys
import time
import traceback
from pathlib import Path


def fmt_cmd_redacted(cmd):
    hidden = False
    redacted = []
    for arg in cmd:
        text = str(arg)
        if hidden:
            redacted.append("<test-password>")
            hidden = False
        else:
            redacted.append(text)
            if text in ("--password", "-password"):
                hidden = True
    return subprocess.list2cmdline(redacted)


ROOT = Path(__file__).resolve().parents[2]
PAYLOAD_COUNT = 3
DEFAULT_PASSWORD = os.environ.get("TSUBASA_TEST_PASSWORD") or secrets.token_urlsafe(24)


def make_payloads(length):
    payloads = []
    for index in range(PAYLOAD_COUNT):
        prefix = ("m2-reorder|%d|%d|" % (index, length)).encode("ascii")
        body = bytes([(index * 53 + i) % 251 for i in range(max(0, length - len(prefix)))])
        payload = (prefix + body)[:length]
        if len(payload) != length:
            raise ValueError("payload length must exceed prefix")
        payloads.append(payload)
    return payloads


class Harness:
    def __init__(self, args):
        self.args = args
        self.repo = Path(args.repo_root).resolve() if args.repo_root else ROOT
        self.artifacts = self.repo / "artifacts" / "m2-reorder"
        self.cli_dir = self.artifacts / "cli"
        self.logs = self.artifacts / "logs"
        self.cli_dll = self.cli_dir / "TsubasaSharp.Cli.dll"
        self.upstream_dir = self.repo / "artifacts" / "m1" / "upstream"
        self.upstream_client = self.upstream_dir / "tsubasa-client.exe"
        self.upstream_server = self.upstream_dir / "tsubasa-server.exe"
        self.scripts = self.repo / "scripts" / "interop"
        self.proxy_script = self.scripts / "m2-reorder-proxy.ps1"
        self.echo_script = self.scripts / "udp-echo.ps1"
        self.evidence_root = Path(args.evidence_dir).resolve() if args.evidence_dir else self.repo / "docs" / "dev" / "evidence"
        self.run_log = self.evidence_root / "m2-reorder-run.log"
        self.summary_path = self.evidence_root / "m2-reorder-evidence.md"
        self.pwsh = shutil.which("pwsh") or "pwsh"
        env_dotnet = os.environ.get("DOTNET_EXE")
        if env_dotnet and Path(env_dotnet).exists():
            self.dotnet = env_dotnet
        elif Path(str(Path.home() / '.dotnet' / 'dotnet.exe')).exists():
            self.dotnet = str(Path.home() / '.dotnet' / 'dotnet.exe')
        else:
            self.dotnet = shutil.which("dotnet") or "dotnet"
        self.wait_ms = args.timeout * 1000
        self.tracked = []
        self.used_ports = set()
        self.checks = []
        self.scenarios = []
        self.transcript = []
        self.commands = []
        self.binaries = []
        self.current_scenario = None
        self.cleanup_failures = 0
        self.error_text = None
        self.repo_head = "unknown"
        self.run_utc = _dt.datetime.now(_dt.timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC")
        self.exit_code = 1

    # ---------- logging and process helpers ----------
    def say(self, line):
        print(line, flush=True)
        self.transcript.append(str(line))

    def free_port(self):
        for _ in range(100):
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            try:
                s.bind(("127.0.0.1", 0))
                port = s.getsockname()[1]
            finally:
                s.close()
            if port not in self.used_ports:
                self.used_ports.add(port)
                return port
        raise RuntimeError("could not allocate a distinct free UDP port")

    def start(self, name, executable, args):
        self.logs.mkdir(parents=True, exist_ok=True)
        log_path = self.logs / (name + ".log")
        if log_path.exists():
            log_path.unlink()
        handle = open(log_path, "wb")
        cmd = [str(executable)] + [str(a) for a in args]
        proc = subprocess.Popen(cmd, cwd=str(self.repo), stdout=handle, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)
        entry = {"name": name, "proc": proc, "log": log_path, "handle": handle, "cmd": cmd, "scenario": self.current_scenario or "pre"}
        self.tracked.append(entry)
        self.commands.append("[" + name + "] " + fmt_cmd_redacted(cmd))
        time.sleep(0.06)
        if proc.poll() is not None:
            handle.flush()
            raise RuntimeError(name + " exited immediately with code " + str(proc.returncode) + ":\n" + self.read_log(entry))
        return entry

    def read_log(self, entry):
        try:
            return entry["log"].read_text(encoding="utf-8", errors="replace")
        except OSError as ex:
            return "<log read skipped: " + str(ex) + ">"

    def wait_for(self, entry, pattern, timeout_ms=None):
        if timeout_ms is None:
            timeout_ms = self.wait_ms
        deadline = time.monotonic() + timeout_ms / 1000.0
        while time.monotonic() < deadline:
            text = self.read_log(entry)
            if re.search(pattern, text, re.MULTILINE):
                return
            if entry["proc"].poll() is not None:
                time.sleep(0.1)
                text = self.read_log(entry)
                if re.search(pattern, text, re.MULTILINE):
                    return
                raise RuntimeError(entry["name"] + " exited with code " + str(entry["proc"].returncode) + " before matching /" + pattern + "/:\n" + text)
            time.sleep(0.03)
        raise RuntimeError(entry["name"] + " did not log /" + pattern + "/ within " + str(timeout_ms) + "ms:\n" + self.read_log(entry))

    def match_count(self, entry, pattern):
        return len(re.findall(pattern, self.read_log(entry), re.MULTILINE))

    def matching_lines(self, text, pattern):
        rx = re.compile(pattern, re.MULTILINE)
        return [line.strip() for line in re.split(r"\r?\n", text) if rx.search(line)]

    def first_line(self, entry, pattern):
        lines = self.matching_lines(self.read_log(entry), pattern)
        return lines[0] if lines else ""

    def all_lines(self, entry, pattern):
        return self.matching_lines(self.read_log(entry), pattern)

    def stop_tracked(self, prefix=""):
        for entry in list(self.tracked):
            if prefix and not entry["name"].startswith(prefix):
                continue
            proc = entry["proc"]
            if proc.poll() is None:
                try:
                    proc.terminate()
                    try:
                        proc.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait(timeout=3)
                except Exception as ex:
                    if proc.poll() is None:
                        self.cleanup_failures += 1
                        self.say("cleanup-failed name=" + entry["name"] + " error=" + str(ex))
            try:
                entry["handle"].close()
            except Exception:
                pass

    def assert_true(self, name, condition, detail):
        if not condition:
            raise AssertionError("ASSERT FAIL " + name + " : " + detail)
        self.say("CHECK " + name + " PASS " + detail)
        self.checks.append((name, detail))

    # ---------- proxy and application helpers ----------
    def proxy_control(self, control_port, command):
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            s.sendto(command.encode("utf-8"), ("127.0.0.1", control_port))
        finally:
            s.close()

    def proxy_stats(self, entry, control_port, token):
        self.proxy_control(control_port, "state " + token)
        prefix = "STATS token=" + token + " "
        self.wait_for(entry, re.escape(prefix), 3000)
        matches = re.findall(r"STATS token=" + re.escape(token) + r" ([^\r\n]+)", self.read_log(entry))
        if not matches:
            raise RuntimeError("proxy emitted no STATS line for token " + token)
        fields = {}
        for part in matches[-1].split(" "):
            if "=" in part:
                k, v = part.split("=", 1)
                fields[k] = v
        return fields

    def start_echo(self, name, echo_port):
        entry = self.start(name, self.pwsh, ["-NoProfile", "-File", str(self.echo_script), "-Listen", "127.0.0.1:" + str(echo_port)])
        self.wait_for(entry, r"echo-ready")
        return entry

    def start_proxy(self, name, listen_port, upstream_port, control_port, direction):
        entry = self.start(name, self.pwsh, ["-NoProfile", "-File", str(self.proxy_script), "-Listen", "127.0.0.1:" + str(listen_port), "-Upstream", "127.0.0.1:" + str(upstream_port), "-Control", "127.0.0.1:" + str(control_port), "-Direction", direction, "-Batch", str(PAYLOAD_COUNT), "-MinBytes", str(self.args.min_wire_bytes)])
        self.wait_for(entry, r"proxy-ready")
        return entry

    def our_cli(self, role, name, extra_args):
        return self.start(name, self.dotnet, [str(self.cli_dll)] + extra_args)

    def start_upstream_client(self, name, app_port, proxy_port):
        args = ["-listen", "127.0.0.1:" + str(app_port), "-server", "127.0.0.1:" + str(proxy_port), "-window", "none", "-calibrate=false", "-pmtu=false", "-fec=true", "-fec-gen", str(self.args.fec_gen), "-fec-min", "1", "-harq=true", "-reorder=false", "-keepalive", "0", "-paths", "1", "-obfs=false", "-password", self.args.password, "-v"]
        return self.start(name, self.upstream_client, args)

    def start_upstream_server(self, name, server_port, echo_port):
        args = ["-listen", "127.0.0.1:" + str(server_port), "-upstream", "127.0.0.1:" + str(echo_port), "-window", "none", "-password", self.args.password, "-fec", "-fec-gen", str(self.args.fec_gen), "-fec-min", "1", "-harq=true", "-reorder=true", "-v"]
        return self.start(name, self.upstream_server, args)

    def send_and_collect(self, sock, app_port, payloads):
        sock.settimeout(0.3)
        for payload in payloads:
            sock.sendto(payload, ("127.0.0.1", app_port))
        replies = []
        deadline = time.monotonic() + self.args.timeout
        while time.monotonic() < deadline:
            try:
                data, _ = sock.recvfrom(65535)
            except socket.timeout:
                if replies:
                    break
                continue
            replies.append(data)
            if len(replies) > len(payloads):
                break
        lookup = {payload: index for index, payload in enumerate(payloads)}
        return replies, [lookup.get(reply, -1) for reply in replies]

    # ---------- scenarios ----------
    def warmup_roundtrip(self, sock, app_port):
        """Trigger our CLI client's lazy handshake with one tiny datagram."""
        payload = b"m2-reorder-warmup"
        sock.settimeout(0.3)
        sock.sendto(payload, ("127.0.0.1", app_port))
        deadline = time.monotonic() + self.args.timeout
        while time.monotonic() < deadline:
            try:
                data, _ = sock.recvfrom(65535)
            except socket.timeout:
                continue
            if data == payload:
                return
        raise RuntimeError("warmup datagram did not echo through %d before timeout" % app_port)

    def run_scenario(self, number, title, topology, direction, reorder_expected, client_reorder, server_reorder):
        a = self.args
        prefix = "r%d" % number
        self.current_scenario = prefix
        echo_port = self.free_port()
        server_port = self.free_port()
        proxy_port = self.free_port()
        control_port = self.free_port()
        app_port = self.free_port()
        app_sock = None
        self.say("SCENARIO r%d start title=%s topology=%s direction=%s reorderExpected=%s clientReorder=%s serverReorder=%s" % (number, title, topology, direction, str(reorder_expected).lower(), str(client_reorder).lower(), str(server_reorder).lower()))
        try:
            echo = self.start_echo(prefix + "-echo", echo_port)
            server = None
            client = None
            upstream_server = None
            upstream_client = None
            if topology in ("our-our", "upstream-client-our-server"):
                args = ["server", "--listen", "127.0.0.1:" + str(server_port), "--upstream", "127.0.0.1:" + str(echo_port), "--password", a.password, "--fec-gen", str(a.fec_gen), "--fec-repairs", str(a.fec_repairs), "--harq"]
                if server_reorder:
                    args.append("--reorder")
                server = self.our_cli("server", prefix + "-our-server", args)
                self.wait_for(server, r"ready listen=")
                expected_ready = r"reorder=on depth=256 hold=40ms late=1000ms" if server_reorder else r"reorder=off"
                self.wait_for(server, expected_ready)
                upstream_port = server_port
            else:
                upstream_server = self.start_upstream_server(prefix + "-upstream-server", server_port, echo_port)
                upstream_port = server_port
            proxy = self.start_proxy(prefix + "-proxy", proxy_port, upstream_port, control_port, direction)
            if topology in ("our-our", "our-client-upstream-server"):
                args = ["client", "--listen", "127.0.0.1:" + str(app_port), "--server", "127.0.0.1:" + str(proxy_port), "--password", a.password, "--fec-gen", str(a.fec_gen), "--fec-repairs", str(a.fec_repairs), "--harq"]
                if client_reorder:
                    args.append("--reorder")
                client = self.our_cli("client", prefix + "-our-client", args)
                self.wait_for(client, r"ready listen=")
                expected_ready = r"reorder=on depth=256 hold=40ms late=1000ms" if client_reorder else r"reorder=off"
                self.wait_for(client, expected_ready)
            else:
                upstream_client = self.start_upstream_client(prefix + "-upstream-client", app_port, proxy_port)
                self.wait_for(upstream_client, r"fec=true", 5000)
                self.wait_for(upstream_client, r"tunnel up, session", 10000)
            if client is not None:
                # Our CLI client opens its tunnel lazily on the first app datagram.
                # Use a small warmup roundtrip before arming so the handshake is
                # complete and its traffic cannot consume a reorder batch slot.
                # Reuse this exact socket for the measured datagrams: our CLI maps
                # one tunnel session per application source endpoint.
                app_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                app_sock.bind(("127.0.0.1", 0))
                self.warmup_roundtrip(app_sock, app_port)
                self.wait_for(client, r"established ", a.timeout * 1000)
            self.wait_for(proxy, r"established responseBytes=", 5000)
            # Let any immediate post-handshake session traffic settle, then arm the
            # reorder batch. Small ACK/control datagrams below minBytes are forwarded
            # even while armed and never consume the batch.
            time.sleep(0.3)
            token = prefix
            self.proxy_control(control_port, "arm " + token)
            self.wait_for(proxy, r"^arm direction=" + direction + r" batch=" + str(PAYLOAD_COUNT) + r" minBytes=" + str(a.min_wire_bytes) + r" .*token=" + token, 3000)
            payloads = make_payloads(a.payload_bytes)
            expected_indices = [0, 1, 2] if reorder_expected else [1, 2, 0]
            if app_sock is None:
                app_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                app_sock.bind(("127.0.0.1", 0))
            replies, reply_indices = self.send_and_collect(app_sock, app_port, payloads)
            stats = self.proxy_stats(proxy, control_port, token)
            self.assert_true(prefix + "-proxy-observed-one-batch", stats.get("batches") == "1" and stats.get("heldPackets") == str(PAYLOAD_COUNT) and stats.get("releasedPackets") == str(PAYLOAD_COUNT) and stats.get("held") == "0", "stats=" + str(stats))
            self.assert_true(prefix + "-proxy-release-witness", self.match_count(proxy, r"^hold direction=" + direction + r" ") == PAYLOAD_COUNT and self.match_count(proxy, r"^release direction=" + direction + r" .*reordered=true$") == PAYLOAD_COUNT and self.match_count(proxy, r"^reorder-batch direction=" + direction + r" size=3 order=1\.\.2,0$") == 1, "holdLines=" + str(self.match_count(proxy, r"^hold direction=" + direction + r" ")) + " releaseLines=" + str(self.match_count(proxy, r"^release direction=" + direction + r" .*reordered=true$")))
            held_bytes = [int(m.group(1)) for m in re.finditer(r"^hold direction=" + direction + r" ordinal=\d+/3 bytes=(\d+)$", self.read_log(proxy), re.MULTILINE)]
            released_bytes = [int(m.group(1)) for m in re.finditer(r"^release direction=" + direction + r" ordinal=\d+/3 position=\d+ bytes=(\d+) reordered=true$", self.read_log(proxy), re.MULTILINE)]
            self.assert_true(prefix + "-proxy-release-bytes-match", len(held_bytes) == PAYLOAD_COUNT and sorted(held_bytes) == sorted(released_bytes), "heldBytes=" + str(held_bytes) + " releasedBytes=" + str(released_bytes))
            self.assert_true(prefix + "-echo-once", len(replies) == PAYLOAD_COUNT and self.match_count(echo, r"^echo " + str(a.payload_bytes) + r" bytes to ") == PAYLOAD_COUNT, "replyCount=" + str(len(replies)) + " echoLines=" + str(self.match_count(echo, r"^echo " + str(a.payload_bytes) + r" bytes to ")))
            self.assert_true(prefix + "-echo-order", reply_indices == expected_indices, "replyIndices=" + str(reply_indices) + " expectedIndices=" + str(expected_indices) + " payloadBytes=" + str(a.payload_bytes))
            alive = all(entry["proc"].poll() is None for entry in self.tracked if entry["name"].startswith(prefix + "-"))
            self.assert_true(prefix + "-processes-alive", alive, "all processes for " + prefix + " alive after echo")
            ready_lines = []
            if server is not None:
                ready_lines += self.matching_lines(self.read_log(server), r"ready listen=")
            if client is not None:
                ready_lines += self.matching_lines(self.read_log(client), r"ready listen=")
            established_lines = []
            if client is not None:
                established_lines += self.matching_lines(self.read_log(client), r"established ")[:1]
            if server is not None:
                established_lines += self.matching_lines(self.read_log(server), r"session [0-9a-fA-F]{8} established peer=")[:1]
            if upstream_client is not None:
                established_lines += self.matching_lines(self.read_log(upstream_client), r"tunnel up, session")[:1]
            witness = {
                "ready": ready_lines,
                "established": established_lines,
                "hold": self.all_lines(proxy, r"^hold "),
                "batch": self.all_lines(proxy, r"^reorder-batch "),
                "release": self.all_lines(proxy, r"^release "),
                "echo": self.all_lines(echo, r"^echo " + str(a.payload_bytes) + r" bytes to "),
                "stats": self.first_line(proxy, r"^STATS token=" + re.escape(token) + r" "),
            }
            self.scenarios.append({"number": number, "title": title, "topology": topology, "direction": direction, "expected": expected_indices, "actual": reply_indices, "witness": witness, "pass": True})
            self.say("SCENARIO r%d PASS topology=%s direction=%s replyIndices=%s expectedIndices=%s payloadBytes=%d" % (number, topology, direction, str(reply_indices), str(expected_indices), a.payload_bytes))
            for line in witness["hold"] + witness["batch"] + witness["release"] + witness["stats"].splitlines():
                self.say("  witness " + line)
            # Ask the proxy to stop itself; the finally block still reaps anything
            # left over (including on earlier assertion failures).
            self.proxy_control(control_port, "shutdown")
            try:
                self.wait_for(proxy, r"proxy-stopped", 1500)
            except RuntimeError:
                pass
        finally:
            if app_sock is not None:
                app_sock.close()
            self.stop_tracked(prefix + "-")
            self.current_scenario = None

    def run(self):
        a = self.args
        self.logs.mkdir(parents=True, exist_ok=True)
        self.evidence_root.mkdir(parents=True, exist_ok=True)
        for old in self.logs.glob("*.log"):
            old.unlink()
        head = subprocess.run(["git", "-C", str(self.repo), "rev-parse", "HEAD"], capture_output=True, text=True)
        if head.returncode == 0 and head.stdout.strip():
            self.repo_head = head.stdout.strip().splitlines()[0]
        self.say("M2_REORDER_START utc=" + self.run_utc + " repo=" + str(self.repo) + " timeout_s=" + str(a.timeout) + " fec_gen=" + str(a.fec_gen) + " fec_repairs=" + str(a.fec_repairs) + " payload_bytes=" + str(a.payload_bytes) + " payload_count=" + str(PAYLOAD_COUNT) + " min_wire_bytes=" + str(a.min_wire_bytes))
        if a.timeout < 1 or a.timeout > 120:
            raise ValueError("timeout must be between 1 and 120")
        if a.payload_bytes < 64 or a.payload_bytes > 1000:
            raise ValueError("payload bytes must be between 64 and 1000")
        if a.min_wire_bytes < 1 or a.min_wire_bytes >= a.payload_bytes:
            raise ValueError("min wire bytes must be in 1..payload_bytes-1")
        for path in [self.proxy_script, self.scripts / "m2-reorder-proxy.cs", self.echo_script]:
            if not path.exists():
                raise FileNotFoundError("missing " + str(path))
        if not a.skip_build:
            self.say("building TsubasaSharp.Cli (Release) -> artifacts/m2-reorder/cli")
            cmd = [self.dotnet, "build", str(self.repo / "src" / "TsubasaSharp.Cli" / "TsubasaSharp.Cli.csproj"), "-c", "Release", "-o", str(self.cli_dir), "--nologo", "-v", "minimal"]
            self.commands.append(fmt_cmd_redacted(cmd))
            result = subprocess.run(cmd, cwd=str(self.repo))
            if result.returncode != 0:
                raise RuntimeError("TsubasaSharp.Cli build failed with code " + str(result.returncode))
        if not self.cli_dll.exists():
            raise FileNotFoundError("missing " + str(self.cli_dll) + "; run without --skip-build")
        if not self.upstream_client.exists() or not self.upstream_server.exists():
            raise FileNotFoundError("missing upstream oracle binaries in artifacts/m1/upstream")
        for binary in [self.cli_dll, self.upstream_client, self.upstream_server]:
            sha = hashlib.sha256(binary.read_bytes()).hexdigest()
            self.binaries.append({"path": binary.as_posix(), "sha256": sha})
            self.say("binary=" + binary.as_posix() + " sha256=" + sha)
        self.run_scenario(1, "our client -> our server, c2s, server reorder on", "our-our", "c2s", True, True, True)
        self.run_scenario(2, "our client -> our server, c2s, baseline reorder off", "our-our", "c2s", False, False, False)
        self.run_scenario(3, "upstream client -> our server, c2s, server reorder on", "upstream-client-our-server", "c2s", True, False, True)
        self.run_scenario(4, "our client -> upstream server, s2c, client reorder on", "our-client-upstream-server", "s2c", True, True, False)
        self.run_scenario(5, "our client -> upstream server, s2c, baseline reorder off", "our-client-upstream-server", "s2c", False, False, False)
        self.exit_code = 0
        self.say("M2_REORDER_SCENARIOS PASS scenarios=" + str(len(self.scenarios)) + " checks=" + str(len(self.checks)))

    # ---------- evidence ----------
    def copy_raw_logs(self):
        self.evidence_root.mkdir(parents=True, exist_ok=True)
        for entry in self.tracked:
            try:
                dest = self.evidence_root / ("m2-reorder-" + entry["name"] + ".log")
                shutil.copyfile(entry["log"], dest)
            except Exception as ex:
                self.say("raw-log-copy-failed name=" + entry["name"] + " error=" + str(ex))

    def write_evidence(self):
        a = self.args
        md = []
        md.append("# M2 重排缓冲验收证据（本地 loopback，Release）")
        md.append("")
        md.append("- 生成时间（UTC）：" + self.run_utc)
        md.append("- 仓库 HEAD（代码已提交；运行时仅有文档/证据工作树变更）：`" + self.repo_head + "`")
        md.append("- 运行命令：`python scripts/interop/m2-reorder-run.py`（可选 `--skip-build`、`--timeout N`）")
        md.append("- 配置：每个方向 3 个独立应用数据报，每个 " + str(a.payload_bytes) + " B；proxy 在显式 `arm` 后按到达序 0,1,2 缓存，再按 1,2,0 发送（`order=1..2,0`）；小于 `" + str(a.min_wire_bytes) + " B` 的 ACK/控制报文不进批次也不丢失。双方外层 FEC generation=" + str(a.fec_gen) + "、静态修复=" + str(a.fec_repairs) + "；HARQ 开启；我方 `--reorder` 默认 depth=256、hold=40 ms、late=1000 ms；上游 `-window none`、`-calibrate=false`、`-pmtu=false`、`-reorder=true`（server）/`-reorder=false`（client）。每场景 `--timeout " + str(a.timeout) + "s`。")
        md.append("- 二进制 SHA-256：")
        for binary in self.binaries:
            md.append("  - `" + binary["path"] + "`：`" + binary["sha256"] + "`")
        md.append("")
        md.append("## 场景与结果")
        md.append("")
        md.append("| 场景 | 拓扑 | 注入方向 | 接收侧重排 | 应用层回显顺序 | 结果 |")
        md.append("|---|---|---|---|---|---|")
        for s in self.scenarios:
            md.append("| r%d %s | %s | %s | %s | %s（期望 %s） | PASS |" % (s["number"], s["title"], s["topology"], s["direction"], "on" if s["expected"] == [0, 1, 2] else "off (baseline)", str(s["actual"]), str(s["expected"])))
        if not self.scenarios:
            md.append("| — | — | — | — | — | 未运行或运行前失败 |")
        md.append("")
        md.append("- 断言总数：" + str(len(self.checks)) + "；已记录场景：" + str(len(self.scenarios)) + "；cleanupFailures=" + str(self.cleanup_failures))
        if self.error_text:
            md.append("- 失败信息：`" + self.error_text.splitlines()[0].replace("`", "'") + "`（完整 traceback 见 run log）")
        md.append("- 说明：r1 证明 server 接收侧重排在 FEC+HARQ 开启时把 1,2,0 还原为 0,1,2；r2 证明同一注入在旧默认关闭行为下实际产生 1,2,0，不是代理没生效；r3 用上游客户端验证我方 server 重排；r4/r5 对称验证我方 client 对上游服务端的重排开启/关闭。")
        md.append("")
        md.append("## 逐场景见证（原始日志节选）")
        for s in self.scenarios:
            md.append("")
            md.append("### r%d %s" % (s["number"], s["title"]))
            md.append("```text")
            w = s["witness"]
            for line in w.get("ready", []) + w.get("established", []) + w.get("hold", []) + w.get("batch", []) + w.get("release", []) + w.get("echo", []) + ([w["stats"]] if w.get("stats") else []):
                md.append(line)
            md.append("```")
        md.append("")
        md.append("## 原始日志")
        md.append("")
        for entry in self.tracked:
            rel = "m2-reorder-" + entry["name"] + ".log"
            md.append("- `" + entry["name"] + "`：[" + rel + "](" + rel + ")")
        md.append("")
        md.append("## 限制与未覆盖")
        md.append("")
        md.append("- 仅本地回环，未触碰 E1/E2；采用 CoreCLR Release，未在此 runner 中重测 NativeAOT 发布。")
        md.append("- 只验证同一时间单一方向、刚好 3 个报文的确定性批次重排；未在端到端中覆盖深 ring 溢出、AcceptLate、超时释放、modulo-2^32 回绕或 Reset（这些由 Protocol 单元测试覆盖）。")
        md.append("- FEC/HARQ 同时在路径上，但本 runner 不丢包、不验证自适应冗余或包长窗口发现。")
        md.append("- 上游 oracle 仅使用预构建 Go 二进制；上游自身重排开启状态按场景如上，不声称覆盖上游所有默认组合。")
        md.append("")
        md.append("完整转录见 [m2-reorder-run.log](m2-reorder-run.log)。")
        self.summary_path.write_text("\n".join(md) + "\n", encoding="utf-8")
        self.run_log.write_text("\n".join(self.transcript) + "\n", encoding="utf-8")


def parse_args():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--repo-root", default="")
    p.add_argument("--password", default=DEFAULT_PASSWORD)
    p.add_argument("--timeout", type=int, default=15)
    p.add_argument("--fec-gen", type=int, default=4)
    p.add_argument("--fec-repairs", type=int, default=1)
    p.add_argument("--payload-bytes", type=int, default=160)
    p.add_argument("--min-wire-bytes", type=int, default=80)
    p.add_argument("--evidence-dir", default="")
    p.add_argument("--skip-build", action="store_true")
    return p.parse_args()


def main():
    h = Harness(parse_args())
    try:
        h.run()
    except Exception as ex:
        h.error_text = str(ex) + "\n" + traceback.format_exc()
        h.exit_code = 1
        h.say("M2_REORDER_FAIL error=" + str(ex))
        for line in h.error_text.splitlines():
            h.say("  trace " + line)
    finally:
        h.stop_tracked()
        if h.exit_code == 0 and h.cleanup_failures == 0:
            h.say("M2_REORDER_RESULT PASS scenarios=" + str(len(h.scenarios)) + " checks=" + str(len(h.checks)) + " cleanupFailures=0")
        elif h.exit_code == 0:
            h.exit_code = 1
            h.say("M2_REORDER_RESULT FAIL cleanupFailures=" + str(h.cleanup_failures))
        h.copy_raw_logs()
        h.write_evidence()
        print("evidence=" + str(h.summary_path), flush=True)
        print("runLog=" + str(h.run_log), flush=True)
    return 0 if h.exit_code == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
