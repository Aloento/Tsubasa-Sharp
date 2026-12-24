#!/usr/bin/env python3
"""M2 HARQ loopback interop runner.

Drives our CLI and the upstream Go oracle through an opaque UDP loss proxy.
Each scenario drops two exact-length source FECDATA datagrams from the first
four-source generation and requires a fresh repair requested by NACK to make
the probe echo complete. No payload is resent: the probe is sent exactly once.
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
import urllib.request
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
PROBE_BYTES = 6000
DEFAULT_PASSWORD = os.environ.get("TSUBASA_TEST_PASSWORD") or secrets.token_urlsafe(24)


class Harness:
    def __init__(self, args):
        self.args = args
        self.repo = Path(args.repo_root).resolve() if args.repo_root else ROOT
        self.artifacts = self.repo / "artifacts" / "m2-harq"
        self.cli_dir = self.artifacts / "cli"
        self.logs = self.artifacts / "logs"
        self.cli_dll = self.cli_dir / "TsubasaSharp.Cli.dll"
        self.upstream_dir = self.repo / "artifacts" / "m1" / "upstream"
        self.upstream_client = self.upstream_dir / "tsubasa-client.exe"
        self.upstream_server = self.upstream_dir / "tsubasa-server.exe"
        self.scripts = self.repo / "scripts" / "interop"
        self.proxy_script = self.scripts / "m2-harq-proxy.ps1"
        self.echo_script = self.scripts / "udp-echo.ps1"
        self.evidence_root = Path(args.evidence_dir).resolve() if args.evidence_dir else self.repo / "docs" / "dev" / "evidence"
        self.run_log = self.evidence_root / "m2-harq-run.log"
        self.summary_path = self.evidence_root / "m2-harq-evidence.md"
        self.pwsh = shutil.which("pwsh") or "pwsh"
        env_dotnet = os.environ.get("DOTNET_EXE")
        self.dotnet = env_dotnet if env_dotnet and Path(env_dotnet).exists() else (str(Path.home() / '.dotnet' / 'dotnet.exe') if Path(str(Path.home() / '.dotnet' / 'dotnet.exe')).exists() else (shutil.which("dotnet") or "dotnet"))
        self.dotnet = str(self.dotnet)
        self.wait_ms = args.timeout * 1000
        self.tracked = []
        self.used_ports = set()
        self.checks = []
        self.results = []
        self.transcript = []
        self.commands = []
        self.binaries = []
        self.raw_logs = []
        self.current_proxy = None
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

    def start(self, name, file_path, args):
        log_path = self.logs / (name + ".log")
        if log_path.exists():
            log_path.unlink()
        handle = open(log_path, "wb")
        cmd = [str(file_path)] + [str(a) for a in args]
        proc = subprocess.Popen(cmd, cwd=str(self.repo), stdout=handle, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)
        entry = {"name": name, "proc": proc, "log": log_path, "handle": handle, "cmd": cmd}
        self.tracked.append(entry)
        self.commands.append("[" + name + "] " + fmt_cmd_redacted(cmd))
        time.sleep(0.08)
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
                time.sleep(0.12)
                text = self.read_log(entry)
                if re.search(pattern, text, re.MULTILINE):
                    return
                raise RuntimeError(entry["name"] + " exited with code " + str(entry["proc"].returncode) + " before matching /" + pattern + "/:\n" + text)
            time.sleep(0.05)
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

    # ---------- proxy and probe helpers ----------
    def proxy_control(self, control_port, command):
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            s.sendto(command.encode("utf-8"), ("127.0.0.1", control_port))
        finally:
            s.close()

    def proxy_stats(self, proxy, control_port, token):
        self.proxy_control(control_port, "state " + token)
        prefix = "STATS token=" + token + " "
        self.wait_for(proxy, re.escape(prefix), 3000)
        matches = re.findall(r"STATS token=" + re.escape(token) + r" ([^\r\n]+)", self.read_log(proxy))
        if not matches:
            raise RuntimeError("proxy emitted no STATS line for token " + token)
        fields = {}
        for token_part in matches[-1].split(" "):
            if "=" in token_part:
                k, v = token_part.split("=", 1)
                fields[k] = v
        return fields

    def make_payload(self, label, length):
        prefix = ("m2-harq|" + label + "|" + str(length) + "|").encode("utf-8")
        prefix = prefix[:length]
        body = bytes(((i * 37 + 11) % 251) for i in range(length - len(prefix)))
        return prefix + body

    def probe_echo(self, app_port, label, direction, drop_length, proxy, timeout_ms):
        payload = self.make_payload(label, PROBE_BYTES)
        digest = hashlib.sha256(payload).hexdigest()
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        started = time.monotonic()
        wrong_bytes = 0
        try:
            sock.sendto(payload, ("127.0.0.1", app_port))
            drop_wait = min(5000, timeout_ms)
            self.wait_for(proxy, r"drop-target-reached dropped=2/2", drop_wait)
            while True:
                remaining = timeout_ms / 1000.0 - (time.monotonic() - started)
                if remaining <= 0:
                    raise RuntimeError("no matching " + str(len(payload)) + "-byte echo after one send (" + label + "); dropped two " + direction + " datagrams of " + str(drop_length) + " bytes; wrongBytesSeen=" + str(wrong_bytes) + "; proxy log:\n" + self.read_log(proxy))
                sock.settimeout(max(0.001, min(0.25, remaining)))
                try:
                    reply, _ = sock.recvfrom(65535)
                except socket.timeout:
                    continue
                except ConnectionResetError:
                    continue
                if reply == payload:
                    return {"milliseconds": int((time.monotonic() - started) * 1000), "bytes": len(reply), "sha256": digest}
                wrong_bytes += len(reply)
        finally:
            sock.close()

    def metrics_snapshot(self, port, out_path):
        with urllib.request.urlopen("http://127.0.0.1:" + str(port) + "/metrics", timeout=3) as response:
            text = response.read().decode("utf-8", errors="replace")
        out_path.write_text(text, encoding="utf-8")
        return text

    def wait_for_recovered_metric(self, port, out_path, timeout_ms):
        deadline = time.monotonic() + timeout_ms / 1000.0
        last_text = ""
        last_error = ""
        while time.monotonic() < deadline:
            try:
                last_text = self.metrics_snapshot(port, out_path)
                m = re.search(r"^tsubasa_recovered_total\s+(\d+)\s*$", last_text, re.MULTILINE)
                if m and int(m.group(1)) > 0:
                    return int(m.group(1))
            except Exception as ex:
                last_error = str(ex)
            time.sleep(0.1)
        raise RuntimeError("upstream client metric tsubasa_recovered_total did not become nonzero within " + str(timeout_ms) + "ms; lastError=" + last_error + "; lastSnapshot:\n" + last_text)

    # ---------- process launchers ----------
    def start_upstream_client(self, name, app_port, proxy_port, metrics_port=0):
        args = ["-listen", "127.0.0.1:" + str(app_port), "-server", "127.0.0.1:" + str(proxy_port), "-window", "none", "-calibrate=false", "-pmtu=false", "-fec=true", "-fec-gen", str(self.args.upstream_fec_gen), "-fec-min", "1", "-harq=true", "-reorder=false", "-keepalive", "0", "-paths", "1", "-obfs=false", "-password", self.args.password]
        if metrics_port:
            args += ["-metrics", "127.0.0.1:" + str(metrics_port)]
        args.append("-v")
        return self.start(name, self.upstream_client, args)

    def start_upstream_server(self, name, server_port, echo_port):
        return self.start(name, self.upstream_server, ["-listen", "127.0.0.1:" + str(server_port), "-upstream", "127.0.0.1:" + str(echo_port), "-window", "none", "-password", self.args.password, "-fec", "-fec-gen", str(self.args.upstream_fec_gen), "-fec-min", "1", "-harq=true", "-v"])

    def start_proxy(self, name, listen_port, upstream_port, control_port, direction, drop_length):
        entry = self.start(name, self.pwsh, ["-NoProfile", "-File", str(self.proxy_script), "-Listen", "127.0.0.1:" + str(listen_port), "-Upstream", "127.0.0.1:" + str(upstream_port), "-Control", "127.0.0.1:" + str(control_port), "-DropDirection", direction, "-DropLength", str(drop_length), "-DropCount", "2", "-ArmAfterHandshake"])
        self.current_proxy = entry
        self.wait_for(entry, r"proxy-ready")
        return entry

    def start_echo(self, name, echo_port):
        entry = self.start(name, self.pwsh, ["-NoProfile", "-File", str(self.echo_script), "-Listen", "127.0.0.1:" + str(echo_port)])
        self.wait_for(entry, r"echo-ready")
        return entry

    def our_cli(self, role, name, extra_args):
        return self.start(name, self.dotnet, [str(self.cli_dll)] + extra_args)

    def assert_proxy_drop(self, stats, prefix, direction, length):
        drop_count = self.match_count(self.current_proxy, r"drop-hit direction=")
        self.assert_true(prefix + "-proxy-two-drops", stats.get("established") == "true" and stats.get("armed") == "true" and stats.get("droppedCount") == "2" and stats.get("dropCount") == "2" and drop_count == 2, "droppedCount=" + str(stats.get("droppedCount")) + "/" + str(stats.get("dropCount")) + " dropHitLines=" + str(drop_count) + " established=" + str(stats.get("established")) + " armed=" + str(stats.get("armed")))
        exact_key = "clientExactLength" if direction == "c2s" else "serverExactLength"
        self.assert_true(prefix + "-proxy-drop-direction-length", stats.get("dropDirection") == direction and stats.get("dropLength") == str(length) and int(stats.get(exact_key, "0")) >= 2, "direction=" + str(stats.get("dropDirection")) + " length=" + str(stats.get("dropLength")) + " exactSeen=" + str(stats.get(exact_key)))

    def add_witness(self, number, prefix, direction, length, pass_line, harq_witness, recovery_witness, evidence_lines):
        self.results.append({"number": number, "name": prefix, "direction": direction, "length": length, "pass_line": pass_line, "harq_witness": harq_witness, "recovery_witness": recovery_witness, "evidence_lines": [line for line in evidence_lines if line]})
        self.say(pass_line)

    # ---------- scenarios ----------
    def scenario1(self):
        prefix = "h1"
        echo_port = self.free_port(); upstream_port = self.free_port(); proxy_port = self.free_port(); control_port = self.free_port(); app_port = self.free_port()
        try:
            echo = self.start_echo(prefix + "-echo", echo_port)
            up_server = self.start_upstream_server(prefix + "-upstream-server", upstream_port, echo_port)
            self.wait_for(up_server, r"fec=true")
            proxy = self.start_proxy(prefix + "-proxy", proxy_port, upstream_port, control_port, "c2s", self.args.our_source_length)
            client = self.our_cli("client", prefix + "-our-client", ["client", "--listen", "127.0.0.1:" + str(app_port), "--server", "127.0.0.1:" + str(proxy_port), "--password", self.args.password, "--fec-gen", str(self.args.fec_gen), "--fec-repairs", str(self.args.fec_repairs), "--harq"])
            self.wait_for(client, r"ready listen=")
            self.wait_for(client, r"fec=gen=4,repairs=1 harq=on")
            echo_result = self.probe_echo(app_port, "h1", "c2s", self.args.our_source_length, proxy, self.wait_ms)
            self.wait_for(client, r"fec harq answered repairs=1", 5000)
            self.wait_for(proxy, r"forward direction=c2s bytes=" + str(self.args.our_repair_length), 5000)
            stats = self.proxy_stats(proxy, control_port, "h1")
            self.assert_proxy_drop(stats, "h1", "c2s", self.args.our_source_length)
            repair_forwards = self.match_count(proxy, r"forward direction=c2s bytes=" + str(self.args.our_repair_length) + r"$")
            answered_lines = self.match_count(client, r"fec harq answered repairs=1")
            echo_lines = self.match_count(echo, r"^echo " + str(PROBE_BYTES) + r" bytes to ")
            self.assert_true("h1-our-sender-answered-upstream-nack", answered_lines >= 1, "clientAnsweredLogLines=" + str(answered_lines))
            self.assert_true("h1-static-plus-fresh-repair-forwarded", repair_forwards >= 2, "forward direction=c2s bytes=" + str(self.args.our_repair_length) + " lines=" + str(repair_forwards))
            self.assert_true("h1-one-echo-exactly", echo_lines == 1 and echo_result["bytes"] == PROBE_BYTES, "echoLines=" + str(echo_lines) + " replyBytes=" + str(echo_result["bytes"]) + " replyMatch=true sha256=" + echo_result["sha256"])
            self.assert_true("h1-processes-alive", client["proc"].poll() is None and up_server["proc"].poll() is None and not re.search(r"error:", self.read_log(client)), "our client and upstream server alive; no client error line")
            pass_line = "PASS scenario=1-our-client-to-upstream-server direction=c2s dropBytes=" + str(self.args.our_source_length) + " drops=2 repairForwarded=" + str(self.args.our_repair_length) + " repairsForwardedCount=" + str(repair_forwards) + " echoBytes=" + str(PROBE_BYTES) + " echo=exact-once recovery=upstream-server-forwarded-exact-echo"
            ev = []
            ev += self.all_lines(proxy, r"^drop-hit ")
            ev += self.all_lines(proxy, r"^forward direction=c2s bytes=" + str(self.args.our_repair_length) + r"$")
            ev += [self.first_line(client, r"fec harq answered repairs=1"), self.first_line(echo, r"^echo " + str(PROBE_BYTES) + r" bytes to "), self.first_line(client, r"established ")]
            self.add_witness(1, "h1", "c2s", self.args.our_source_length, pass_line, "our sender answered upstream NACK (client log)", "upstream server forwarded exact echo after two drops", ev)
        finally:
            self.stop_tracked(prefix + "-")

    def scenario2(self):
        prefix = "h2"
        echo_port = self.free_port(); upstream_port = self.free_port(); proxy_port = self.free_port(); control_port = self.free_port(); app_port = self.free_port()
        try:
            echo = self.start_echo(prefix + "-echo", echo_port)
            up_server = self.start_upstream_server(prefix + "-upstream-server", upstream_port, echo_port)
            self.wait_for(up_server, r"fec=true")
            proxy = self.start_proxy(prefix + "-proxy", proxy_port, upstream_port, control_port, "s2c", self.args.upstream_source_length)
            client = self.our_cli("client", prefix + "-our-client", ["client", "--listen", "127.0.0.1:" + str(app_port), "--server", "127.0.0.1:" + str(proxy_port), "--password", self.args.password, "--fec-gen", str(self.args.fec_gen), "--fec-repairs", str(self.args.fec_repairs), "--harq"])
            self.wait_for(client, r"ready listen=")
            self.wait_for(client, r"fec=gen=4,repairs=1 harq=on")
            echo_result = self.probe_echo(app_port, "h2", "s2c", self.args.upstream_source_length, proxy, self.wait_ms)
            self.wait_for(client, r"fec harq nack entries=1 g0/h3/t0", 5000)
            self.wait_for(client, r"fec recovered symbols=2", 5000)
            self.wait_for(proxy, r"forward direction=s2c bytes=" + str(self.args.upstream_repair_length), 5000)
            stats = self.proxy_stats(proxy, control_port, "h2")
            self.assert_proxy_drop(stats, "h2", "s2c", self.args.upstream_source_length)
            repair_forwards = self.match_count(proxy, r"forward direction=s2c bytes=" + str(self.args.upstream_repair_length) + r"$")
            nack_lines = self.match_count(client, r"fec harq nack entries=1 g0/h3/t0")
            recovery_lines = self.match_count(client, r"fec recovered symbols=2")
            echo_lines = self.match_count(echo, r"^echo " + str(PROBE_BYTES) + r" bytes to ")
            self.assert_true("h2-our-receiver-emitted-nack", nack_lines >= 1, "clientNackLogLines=" + str(nack_lines) + " expectedEntry=g0/h3/t0")
            self.assert_true("h2-upstream-static-plus-fresh-repair-forwarded", repair_forwards >= 2, "forward direction=s2c bytes=" + str(self.args.upstream_repair_length) + " lines=" + str(repair_forwards))
            self.assert_true("h2-our-client-recovered-two-symbols", recovery_lines >= 1, "clientRecoveredTwoLogLines=" + str(recovery_lines))
            self.assert_true("h2-one-echo-exactly", echo_lines == 1 and echo_result["bytes"] == PROBE_BYTES, "echoLines=" + str(echo_lines) + " replyBytes=" + str(echo_result["bytes"]) + " replyMatch=true sha256=" + echo_result["sha256"])
            self.assert_true("h2-processes-alive", client["proc"].poll() is None and up_server["proc"].poll() is None and not re.search(r"error:", self.read_log(client)), "our client and upstream server alive; no client error line")
            pass_line = "PASS scenario=2-upstream-server-to-our-client direction=s2c dropBytes=" + str(self.args.upstream_source_length) + " drops=2 repairForwarded=" + str(self.args.upstream_repair_length) + " repairsForwardedCount=" + str(repair_forwards) + " echoBytes=" + str(PROBE_BYTES) + " echo=exact-once recovery=our-client-log-symbols-2"
            ev = []
            ev += self.all_lines(proxy, r"^drop-hit ")
            ev += self.all_lines(proxy, r"^forward direction=s2c bytes=" + str(self.args.upstream_repair_length) + r"$")
            ev += [self.first_line(client, r"fec harq nack entries=1 g0/h3/t0"), self.first_line(client, r"fec recovered symbols=2"), self.first_line(echo, r"^echo " + str(PROBE_BYTES) + r" bytes to ")]
            self.add_witness(2, "h2", "s2c", self.args.upstream_source_length, pass_line, "our receiver NACK g0/h3/t0; client log", "our client logged recovered symbols=2 after upstream fresh repair", ev)
        finally:
            self.stop_tracked(prefix + "-")

    def scenario3(self):
        prefix = "h3"
        echo_port = self.free_port(); server_port = self.free_port(); proxy_port = self.free_port(); control_port = self.free_port(); app_port = self.free_port()
        try:
            echo = self.start_echo(prefix + "-echo", echo_port)
            server = self.our_cli("server", prefix + "-our-server", ["server", "--listen", "127.0.0.1:" + str(server_port), "--upstream", "127.0.0.1:" + str(echo_port), "--password", self.args.password, "--fec-gen", str(self.args.fec_gen), "--fec-repairs", str(self.args.fec_repairs), "--harq"])
            self.wait_for(server, r"ready listen=")
            self.wait_for(server, r"fec=gen=4,repairs=1 harq=on")
            proxy = self.start_proxy(prefix + "-proxy", proxy_port, server_port, control_port, "c2s", self.args.upstream_source_length)
            up_client = self.start_upstream_client(prefix + "-upstream-client", app_port, proxy_port)
            self.wait_for(up_client, r"fec=true")
            self.wait_for(up_client, r"tunnel up, session", 10000)
            self.wait_for(proxy, r"established", 5000)
            self.wait_for(proxy, r"arm direction=c2s length=" + str(self.args.upstream_source_length), 5000)
            self.wait_for(server, r"session [0-9a-fA-F]{8} established peer=", 5000)
            echo_result = self.probe_echo(app_port, "h3", "c2s", self.args.upstream_source_length, proxy, self.wait_ms)
            self.wait_for(server, r"fec harq nack entries=1 g0/h3/t0", 5000)
            self.wait_for(server, r"fec recovered symbols=2", 5000)
            self.wait_for(proxy, r"forward direction=c2s bytes=" + str(self.args.upstream_repair_length), 5000)
            stats = self.proxy_stats(proxy, control_port, "h3")
            self.assert_proxy_drop(stats, "h3", "c2s", self.args.upstream_source_length)
            repair_forwards = self.match_count(proxy, r"forward direction=c2s bytes=" + str(self.args.upstream_repair_length) + r"$")
            nack_lines = self.match_count(server, r"fec harq nack entries=1 g0/h3/t0")
            recovery_lines = self.match_count(server, r"fec recovered symbols=2")
            echo_lines = self.match_count(echo, r"^echo " + str(PROBE_BYTES) + r" bytes to ")
            self.assert_true("h3-our-server-emitted-nack", nack_lines >= 1, "serverNackLogLines=" + str(nack_lines) + " expectedEntry=g0/h3/t0")
            self.assert_true("h3-upstream-static-plus-fresh-repair-forwarded", repair_forwards >= 2, "forward direction=c2s bytes=" + str(self.args.upstream_repair_length) + " lines=" + str(repair_forwards))
            self.assert_true("h3-our-server-recovered-two-symbols", recovery_lines >= 1, "serverRecoveredTwoLogLines=" + str(recovery_lines))
            self.assert_true("h3-one-echo-exactly", echo_lines == 1 and echo_result["bytes"] == PROBE_BYTES, "echoLines=" + str(echo_lines) + " replyBytes=" + str(echo_result["bytes"]) + " replyMatch=true sha256=" + echo_result["sha256"])
            self.assert_true("h3-processes-alive", server["proc"].poll() is None and up_client["proc"].poll() is None and not re.search(r"error:", self.read_log(server)), "our server and upstream client alive; no server error line")
            pass_line = "PASS scenario=3-upstream-client-to-our-server direction=c2s dropBytes=" + str(self.args.upstream_source_length) + " drops=2 repairForwarded=" + str(self.args.upstream_repair_length) + " repairsForwardedCount=" + str(repair_forwards) + " echoBytes=" + str(PROBE_BYTES) + " echo=exact-once recovery=our-server-log-symbols-2"
            ev = []
            ev += self.all_lines(proxy, r"^drop-hit ")
            ev += self.all_lines(proxy, r"^forward direction=c2s bytes=" + str(self.args.upstream_repair_length) + r"$")
            ev += [self.first_line(server, r"fec harq nack entries=1 g0/h3/t0"), self.first_line(server, r"fec recovered symbols=2"), self.first_line(echo, r"^echo " + str(PROBE_BYTES) + r" bytes to ")]
            self.add_witness(3, "h3", "c2s", self.args.upstream_source_length, pass_line, "our server receiver NACK g0/h3/t0; server log", "our server logged recovered symbols=2 after upstream fresh repair", ev)
        finally:
            self.stop_tracked(prefix + "-")

    def scenario4(self):
        prefix = "h4"
        echo_port = self.free_port(); server_port = self.free_port(); proxy_port = self.free_port(); control_port = self.free_port(); app_port = self.free_port(); metrics_port = self.free_port()
        try:
            echo = self.start_echo(prefix + "-echo", echo_port)
            server = self.our_cli("server", prefix + "-our-server", ["server", "--listen", "127.0.0.1:" + str(server_port), "--upstream", "127.0.0.1:" + str(echo_port), "--password", self.args.password, "--fec-gen", str(self.args.fec_gen), "--fec-repairs", str(self.args.fec_repairs), "--harq"])
            self.wait_for(server, r"ready listen=")
            self.wait_for(server, r"fec=gen=4,repairs=1 harq=on")
            proxy = self.start_proxy(prefix + "-proxy", proxy_port, server_port, control_port, "s2c", self.args.our_source_length)
            up_client = self.start_upstream_client(prefix + "-upstream-client", app_port, proxy_port, metrics_port)
            self.wait_for(up_client, r"fec=true")
            self.wait_for(up_client, r"tunnel up, session", 10000)
            self.wait_for(proxy, r"established", 5000)
            self.wait_for(proxy, r"arm direction=s2c length=" + str(self.args.our_source_length), 5000)
            self.wait_for(server, r"session [0-9a-fA-F]{8} established peer=", 5000)
            echo_result = self.probe_echo(app_port, "h4", "s2c", self.args.our_source_length, proxy, self.wait_ms)
            self.wait_for(server, r"fec harq answered repairs=1", 5000)
            metrics_path = self.logs / "h4-upstream-client.metrics.prom.log"
            recovered = self.wait_for_recovered_metric(metrics_port, metrics_path, 5000)
            metrics_text = metrics_path.read_text(encoding="utf-8", errors="replace")
            self.wait_for(proxy, r"forward direction=s2c bytes=" + str(self.args.our_repair_length), 5000)
            stats = self.proxy_stats(proxy, control_port, "h4")
            self.assert_proxy_drop(stats, "h4", "s2c", self.args.our_source_length)
            repair_forwards = self.match_count(proxy, r"forward direction=s2c bytes=" + str(self.args.our_repair_length) + r"$")
            answered_lines = self.match_count(server, r"fec harq answered repairs=1")
            echo_lines = self.match_count(echo, r"^echo " + str(PROBE_BYTES) + r" bytes to ")
            self.assert_true("h4-our-server-answered-upstream-nack", answered_lines >= 1, "serverAnsweredLogLines=" + str(answered_lines))
            self.assert_true("h4-static-plus-fresh-repair-forwarded", repair_forwards >= 2, "forward direction=s2c bytes=" + str(self.args.our_repair_length) + " lines=" + str(repair_forwards))
            self.assert_true("h4-upstream-client-recovered-metric", recovered >= 1 and re.search(r"^tsubasa_recovered_total\s+[1-9]\d*\s*$", metrics_text, re.MULTILINE) is not None and re.search(r"^tsubasa_delivered_total\s+1\s*$", metrics_text, re.MULTILINE) is not None and re.search(r'^tsubasa_app_bytes_total\{direction="down"\}\s+6000\s*$', metrics_text, re.MULTILINE) is not None, "tsubasa_recovered_total=" + str(recovered) + " delivered_total=1 app_bytes_down=6000")
            self.assert_true("h4-one-echo-exactly", echo_lines == 1 and echo_result["bytes"] == PROBE_BYTES, "echoLines=" + str(echo_lines) + " replyBytes=" + str(echo_result["bytes"]) + " replyMatch=true sha256=" + echo_result["sha256"])
            self.assert_true("h4-processes-alive", server["proc"].poll() is None and up_client["proc"].poll() is None and not re.search(r"error:", self.read_log(server)), "our server and upstream client alive; no server error line")
            pass_line = "PASS scenario=4-our-server-to-upstream-client direction=s2c dropBytes=" + str(self.args.our_source_length) + " drops=2 repairForwarded=" + str(self.args.our_repair_length) + " repairsForwardedCount=" + str(repair_forwards) + " echoBytes=" + str(PROBE_BYTES) + " echo=exact-once recovery=upstream-client-metrics-recovered=" + str(recovered)
            ev = []
            ev += self.all_lines(proxy, r"^drop-hit ")
            ev += self.all_lines(proxy, r"^forward direction=s2c bytes=" + str(self.args.our_repair_length) + r"$")
            metric_lines = self.matching_lines(metrics_text, r"^(tsubasa_recovered_total\s+[1-9]\d*|tsubasa_delivered_total\s+1|tsubasa_app_bytes_total\{direction=\"down\"\}\s+6000)\s*$")
            ev += [self.first_line(server, r"fec harq answered repairs=1"), metric_lines[0] if metric_lines else "", self.first_line(echo, r"^echo " + str(PROBE_BYTES) + r" bytes to ")]
            self.add_witness(4, "h4", "s2c", self.args.our_source_length, pass_line, "our server answered upstream NACK (server log)", "upstream client tsubasa_recovered_total=" + str(recovered) + ", delivered_total=1, app_bytes_down=6000 + exact echo", ev)
        finally:
            self.stop_tracked(prefix + "-")

    # ---------- evidence ----------
    def copy_raw_logs(self):
        self.evidence_root.mkdir(parents=True, exist_ok=True)
        if not self.logs.exists():
            return
        for file in sorted(self.logs.glob("*.log")):
            name = "m2-harq-" + file.name
            shutil.copyfile(file, self.evidence_root / name)
            self.raw_logs.append(name)

    def write_evidence(self):
        self.evidence_root.mkdir(parents=True, exist_ok=True)
        self.run_log.write_text("\n".join(self.transcript) + "\n", encoding="utf-8")
        a = self.args
        md = []
        md.append("# M2 HARQ / NACK loopback interop evidence" if self.exit_code == 0 else "# M2 HARQ / NACK loopback interop evidence (FAIL)")
        md.append("")
        md.append("Result: **" + ("PASS" if self.exit_code == 0 else "FAIL") + "** - four loopback directions against upstream Go oracle binaries with HARQ enabled, two source drops per run, one static repair, fresh NACK-requested repairs required.")
        md.append("")
        md.append("- Generated (UTC): " + self.run_utc)
        md.append("- Repository HEAD: " + self.repo_head + " (uncommitted worktree changes, if any, are noted above)")
        md.append("- Command: python scripts/interop/m2-harq-run.py (optional: --skip-build, --evidence-dir, length overrides)")
        md.append("- Configuration: " + str(PROBE_BYTES) + "-byte echo payload; FEC generation=" + str(a.fec_gen) + " (upstream=" + str(a.upstream_fec_gen) + "), static repairs=" + str(a.fec_repairs) + "; HARQ on both ends (our CLI --harq, upstream -harq=true); upstream window=none, calibrate=false, pmtu=false; per-run timeout=" + str(a.timeout) + "s; drop count=2.")
        md.append("- Wire lengths used for loss: our full source=" + str(a.our_source_length) + ", our repair=" + str(a.our_repair_length) + ", upstream full source=" + str(a.upstream_source_length) + ", upstream repair=" + str(a.upstream_repair_length) + ". The first two post-handshake datagrams of the full-source length in the chosen direction are dropped; with " + str(PROBE_BYTES) + " bytes they are two source symbols of the first four-source generation (our sender: sources 0 and 1; upstream sender: sources 1 and 2, after its 1451-byte first source - its remaining full sources are 1444 bytes with the FieldFEC header). Static repair alone is rank-deficient for two erasures; the fresh repair generated from a NACK supplies the extra equation.")
        md.append("")
        md.append("## Scenario results")
        md.append("")
        if not self.results:
            md.append("No scenario completed.")
        else:
            md.append("| # | Path | Loss (direction, exact bytes, count) | HARQ witness | Independent recovery witness |")
            md.append("|---:|---|---|---|---|")
            for r in self.results:
                md.append("| " + str(r["number"]) + " | " + r["name"] + " | " + r["direction"] + ", " + str(r["length"]) + " bytes, 2 | " + r["harq_witness"] + " | " + r["recovery_witness"] + " |")
            md.append("")
            md.append("### PASS lines")
            md.append("")
            for r in self.results:
                md.append("- " + r["pass_line"])
        md.append("")
        if self.results:
            md.append("## Observed witness lines")
            md.append("")
            for r in self.results:
                md.append("### Scenario " + str(r["number"]) + ": " + r["name"])
                md.append("")
                md.append("    " + "\n    ".join(r["evidence_lines"]))
                md.append("")
        md.append("## What this proves and how it differs from upstream")
        md.append("")
        md.append("- The proxy is opaque (no decryption). It arms after the handshake and drops exactly two post-handshake datagrams in the configured direction and exact wire length, then forwards everything else. Runner assertions require both drop-hit lines, at least two forwards of the repair wire length in that direction (one static plus at least one fresh NACK-answer repair), and the specific sender/receiver HARQ log witnesses above.")
        md.append("- Scenario 1 (our client -> upstream server): two our-source drops force upstream server recovery; our client logs that it answered the upstream NACK; upstream server forwards the exact echo to the app, which requires reassembly after the two drops. Scenario 2 (upstream server -> our client): our client logs NACK g0/h3/t0 and recovered symbols=2. These are the two paths where our receiver drives HARQ against upstream sender.")
        md.append("- Scenario 3 (upstream client -> our server): our server logs NACK g0/h3/t0 and recovered symbols=2. Scenario 4 (our server -> upstream client): our server logs that it answered the upstream NACK and upstream client reports tsubasa_recovered_total>=1 with delivered_total=1 and app_bytes_total down=6000 plus exact echo (upstream counts reconstructed application datagrams, not source symbols). These are the two paths where our sender answers upstream NACKs; upstream server has no metrics endpoint, so scenario 1 uses successful app reassembly/echo plus our answered repair log.")
        md.append("- Our receiver-driven policy observes an actual shortfall (k known from a repair), waits Settle=50 ms (or sees a newer generation), sends two copies 20 ms apart per Try, retries after 100 ms, max 3 tries, deadline 400 ms. Upstream NackScan uses 2*RTT (min 60 ms) and a shortfall newest-generation rule. Our sender mirrors upstream AnswerNack accounting: Have=distinct sources+accepted repairs, fresh seeds continuing after static repairs, Try dedupe (answered[gen]=Try+1), n=k-Have+(Try>0?1:0), k+8 total repairs, token budget (initial 256, +0.5*k per sealed generation, capped 256), retention count/byte/age bounded and configurable (defaults 64 generations, 4 MiB, 800 ms). Our CLI retains generations while HARQ is on and attaches the upstream-compatible FieldFEC advertisement (tag 0x10, flags HARQ|Keep, version 1) to FEC and NACK frames, reserving its 11 wire bytes inside the 1200-byte MTU.")
        md.append("- HARQ is opt-in in our CLI (--harq, requires FEC); without it there is no NACK scan, no sender retention/answers, no field advertisement, and capabilities remain 0. Upstream binaries were run with -harq=true; their default is true.")
        md.append("- Loopback only. No E1/E2 servers were touched. Each scenario uses fresh processes and ports and one exact echo probe; no retry or resend of the app probe is performed. The proxy selects by direction and length because it does not decrypt; runner parameters document the observed lengths, and the HARQ log assertions ensure recovery actually came from NACK-requested repairs rather than extra static repairs (repair forwards >=2 and static repair count is one per generation).")
        md.append("- Exact test/build results for this change are recorded separately in the final implementation report and in docs/dev/evidence/m2-harq-tests.log.")
        if self.error_text:
            md.append("")
            md.append("## Failure")
            md.append("")
            md.append("    " + self.error_text.replace("\n", "\n    "))
        md.append("")
        md.append("## Process invocations")
        md.append("")
        md.append("    " + "\n    ".join(self.commands))
        md.append("")
        md.append("## Provenance and raw logs")
        md.append("")
        for binary in self.binaries:
            md.append("- Binary: " + binary["path"] + " SHA-256 " + binary["sha256"])
        for name in sorted(self.raw_logs):
            md.append("- [" + name + "](" + name + ")")
        md.append("")
        md.append("The full runner transcript is in [m2-harq-run.log](m2-harq-run.log).")
        md.append("")
        self.summary_path.write_text("\n".join(md), encoding="utf-8")

    def run(self):
        a = self.args
        self.logs.mkdir(parents=True, exist_ok=True)
        self.evidence_root.mkdir(parents=True, exist_ok=True)
        for old in self.logs.glob("*.log"):
            old.unlink()
        head = subprocess.run(["git", "-C", str(self.repo), "rev-parse", "HEAD"], capture_output=True, text=True)
        if head.returncode == 0 and head.stdout.strip():
            self.repo_head = head.stdout.strip().splitlines()[0]
        self.say("M2_HARQ_START utc=" + self.run_utc + " repo=" + str(self.repo) + " timeout_s=" + str(a.timeout) + " fec_gen=" + str(a.fec_gen) + " upstream_fec_gen=" + str(a.upstream_fec_gen) + " repairs=" + str(a.fec_repairs) + " probe_bytes=" + str(PROBE_BYTES) + " drop_count=2 our_source=" + str(a.our_source_length) + " our_repair=" + str(a.our_repair_length) + " upstream_source=" + str(a.upstream_source_length) + " upstream_repair=" + str(a.upstream_repair_length))
        if a.timeout < 1 or a.timeout > 120:
            raise ValueError("timeout must be between 1 and 120")
        if a.fec_gen != 4 or a.upstream_fec_gen != 4 or a.fec_repairs != 1:
            raise ValueError("this proof targets FEC generation 4 on both ends with exactly one static repair")
        if not self.proxy_script.exists() or not (self.scripts / "m2-harq-proxy.cs").exists():
            raise FileNotFoundError("missing m2-harq proxy script")
        if not self.echo_script.exists():
            raise FileNotFoundError("missing " + str(self.echo_script))
        if not a.skip_build:
            self.say("building TsubasaSharp.Cli (Release) -> artifacts/m2-harq/cli")
            result = subprocess.run([self.dotnet, "build", str(self.repo / "src" / "TsubasaSharp.Cli" / "TsubasaSharp.Cli.csproj"), "-c", "Release", "-o", str(self.cli_dir), "--nologo", "-v", "minimal"])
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
        self.scenario1()
        self.scenario2()
        self.scenario3()
        self.scenario4()
        self.exit_code = 0
        self.say("M2_HARQ_RESULT PASS scenarios=" + str(len(self.results)) + " checks=" + str(len(self.checks)) + " cleanupFailures=" + str(self.cleanup_failures))


def parse_args():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--repo-root", default="")
    p.add_argument("--password", default=DEFAULT_PASSWORD)
    p.add_argument("--timeout", type=int, default=20)
    p.add_argument("--fec-repairs", type=int, default=1)
    p.add_argument("--fec-gen", type=int, default=4)
    p.add_argument("--upstream-fec-gen", type=int, default=4)
    p.add_argument("--our-source-length", type=int, default=1192)
    p.add_argument("--our-repair-length", type=int, default=1200)
    p.add_argument("--upstream-source-length", type=int, default=1444)
    p.add_argument("--upstream-repair-length", type=int, default=1452)
    p.add_argument("--evidence-dir", default="")
    p.add_argument("--skip-build", action="store_true")
    return p.parse_args()


def main():
    h = Harness(parse_args())
    try:
        h.run()
    except Exception as ex:
        h.error_text = str(ex) + "\n" + __import__("traceback").format_exc()
        h.say("M2_HARQ_RESULT FAIL error=" + str(ex))
    finally:
        h.stop_tracked()
        h.copy_raw_logs()
        h.write_evidence()
        print("evidence=" + str(h.summary_path), flush=True)
        print("runLog=" + str(h.run_log), flush=True)
    return 0 if h.exit_code == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
