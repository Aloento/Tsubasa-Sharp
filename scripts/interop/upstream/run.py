#!/usr/bin/env python3
"""Measured upstream interoperability matrix for Tsubasa-Sharp.

Builds the pinned upstream tsubasa base binaries plus the test-only stream harnesses and
runs actual processes against our CLI. Upstream source is only read and built; all harness
outputs go to a work directory and logs to a per-run directory outside the repository.
"""
from __future__ import annotations

import argparse
import datetime as _datetime
import hashlib
import os
import re
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
PINNED_UPSTREAM_COMMIT = "0fcb1e03fa8871aedeba6797a397129bd3f711ff"
BASE_SCENARIOS = [
    "base-upstream-client-to-our-server",
    "base-our-client-to-upstream-server",
]
DEFAULT_SCENARIOS = [
    "defaults-upstream-client-to-our-server",
    "defaults-our-client-to-upstream-server",
]
STREAM_SCENARIOS = [
    "streams-our-client-to-upstream-relay",
    "streams-upstream-client-to-our-relay",
]
ALL_SCENARIOS = BASE_SCENARIOS + DEFAULT_SCENARIOS + STREAM_SCENARIOS


class HarnessError(Exception):
    pass


def exe_name(name: str) -> str:
    return name + (".exe" if os.name == "nt" else "")


def free_port(kind: str) -> int:
    sock_type = socket.SOCK_DGRAM if kind == "udp" else socket.SOCK_STREAM
    with socket.socket(socket.AF_INET, sock_type) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def resolve_tool(value: str | None, label: str, fallback: Path | None = None) -> str:
    if value:
        path = Path(value)
        if path.exists():
            return str(path)
        found = shutil.which(value)
        if found:
            return found
        raise HarnessError(f"{label} executable not found: {value}")
    if fallback is not None and fallback.exists():
        return str(fallback)
    found = shutil.which(label)
    if found:
        return found
    raise HarnessError(f"{label} not found on PATH; pass it explicitly")


class UdpEcho:
    """Loopback UDP echo target used as the destination behind the tunnel."""

    def __init__(self) -> None:
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.settimeout(0.1)
        self.port = int(self.sock.getsockname()[1])
        self.received = 0
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()

    def _run(self) -> None:
        while not self._stop.is_set():
            try:
                data, addr = self.sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError:
                break
            self.received += 1
            try:
                self.sock.sendto(data, addr)
            except OSError:
                pass

    def close(self) -> None:
        self._stop.set()
        try:
            self.sock.close()
        except OSError:
            pass
        self._thread.join(timeout=1.0)


class Harness:
    def __init__(self, args: argparse.Namespace, selected: list[str]) -> None:
        self.args = args
        self.selected = selected
        self.repo = REPO_ROOT
        self.upstream = Path(args.upstream).expanduser().resolve()
        if not (self.upstream / "go.mod").is_file():
            raise HarnessError(f"not a tsubasa upstream checkout: {self.upstream}")
        self.dotnet = resolve_tool(
            args.dotnet,
            "dotnet",
            Path.home() / ".dotnet" / ("dotnet.exe" if os.name == "nt" else "dotnet"),
        )
        self.go = resolve_tool(args.go or os.environ.get("GO"), "go")

        self.work = (
            Path(args.work_dir).expanduser().resolve()
            if args.work_dir
            else Path(tempfile.gettempdir()) / "tsubasa-v1-interop"
        )
        self.work.mkdir(parents=True, exist_ok=True)
        if args.log_dir:
            logs_base = Path(args.log_dir).expanduser().resolve()
        else:
            logs_base = self.work / "logs"
        self.run_id = "v1-interop-" + _datetime.datetime.now().strftime("%Y%m%d-%H%M%S") + f"-{os.getpid()}"
        self.log_dir = logs_base / self.run_id
        try:
            self.log_dir.mkdir(parents=True, exist_ok=False)
        except OSError as exc:
            raise HarnessError(f"cannot create log directory {self.log_dir}: {exc}") from exc

        self.env = os.environ.copy()
        self.env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        self.env["DOTNET_NOLOGO"] = "1"
        dotnet_dir = Path(self.dotnet).resolve().parent
        self.env["DOTNET_ROOT"] = str(dotnet_dir)
        self.env["PATH"] = os.pathsep.join(
            [str(Path(self.dotnet).parent), str(Path(self.go).parent), self.env.get("PATH", "")]
        )

        self.bin = self.work / "bin"
        self.cli_project = self.repo / "src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj"
        self.cli_dll = self.repo / "src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll"
        self.upstream_server = self.bin / exe_name("tsubasa-server")
        self.upstream_client = self.bin / exe_name("tsubasa-client")
        self.upstream_relay = self.bin / exe_name("upstream-relay")
        self.upstream_stream_client = self.bin / exe_name("upstream-stream-client")
        self.stream_client_dir = self.work / "stream-client"
        self.stream_client_project = self.stream_client_dir / "UpstreamInterop.csproj"
        self.stream_client_dll = self.stream_client_dir / "bin/Release/net11.0/UpstreamInterop.dll"
        self.results: list[dict[str, object]] = []
        self._check_upstream_pin()

    def _check_upstream_pin(self) -> None:
        proc = subprocess.run(
            ["git", "-C", str(self.upstream), "rev-parse", "HEAD"],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
        )
        if proc.returncode != 0:
            raise HarnessError(f"cannot read upstream git revision: {proc.stderr.strip()}")
        self.upstream_head = proc.stdout.strip()
        if self.upstream_head != PINNED_UPSTREAM_COMMIT and not self.args.allow_other_upstream:
            raise HarnessError(
                f"upstream checkout is {self.upstream_head}, expected pinned {PINNED_UPSTREAM_COMMIT}; "
                "use --allow-other-upstream only for an intentional experiment"
            )
        status = subprocess.run(
            ["git", "-C", str(self.upstream), "status", "--porcelain"],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
        )
        if status.returncode != 0:
            raise HarnessError(f"cannot read upstream git status: {status.stderr.strip()}")
        if status.stdout.strip() and not self.args.allow_modified_upstream:
            raise HarnessError(
                "upstream checkout has local changes; use a clean pinned checkout "
                "or pass --allow-modified-upstream for an intentional experiment"
            )

    def announce(self) -> None:
        print("Tsubasa-Sharp upstream interoperability harness")
        print(f"worktree: {self.repo}")
        print(f"upstream: {self.upstream} @ {self.upstream_head}")
        print(f"dotnet: {self.dotnet}")
        print(f"go: {self.go}")
        print(f"scenarios: {', '.join(self.selected)}")
        print(f"work dir: {self.work}")
        print(f"logs: {self.log_dir}")
        flush = getattr(sys.stdout, "flush", None)
        if flush:
            flush()

    # ---- process and log helpers -------------------------------------------------

    def run_logged(
        self, name: str, args: list[object], cwd: Path, timeout: float
    ) -> tuple[int | None, str, Path]:
        path = self.log_dir / f"{self.run_id}-{name}.log"
        timed_out = False
        with open(path, "wb") as handle:
            try:
                proc = subprocess.run(
                    [str(a) for a in args],
                    cwd=str(cwd),
                    stdout=handle,
                    stderr=subprocess.STDOUT,
                    env=self.env,
                    timeout=timeout,
                )
                rc: int | None = proc.returncode
            except subprocess.TimeoutExpired:
                rc = None
                timed_out = True
        text = path.read_text(encoding="utf-8", errors="replace")
        if timed_out:
            text += f"\n[harness] command timed out after {timeout}s\n"
        return rc, text, path

    def start_process(self, name: str, args: list[object], cwd: Path) -> dict[str, object]:
        path = self.log_dir / f"{self.run_id}-{name}.log"
        handle = open(path, "wb")
        try:
            proc = subprocess.Popen(
                [str(a) for a in args],
                cwd=str(cwd),
                stdout=handle,
                stderr=subprocess.STDOUT,
                env=self.env,
            )
        except Exception:
            handle.close()
            raise
        return {"name": name, "path": path, "file": handle, "popen": proc}

    def stop_process(self, proc: dict[str, object]) -> None:
        popen = proc["popen"]
        if popen.poll() is None:
            popen.terminate()
            try:
                popen.wait(timeout=5)
            except subprocess.TimeoutExpired:
                popen.kill()
                try:
                    popen.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    pass
        handle = proc["file"]
        if not handle.closed:
            handle.flush()
            handle.close()

    def process_text(self, proc: dict[str, object]) -> str:
        return Path(proc["path"]).read_text(encoding="utf-8", errors="replace")

    @staticmethod
    def last_lines(text: str, count: int = 4) -> str:
        lines = [line.strip() for line in text.strip().splitlines() if line.strip()]
        joined = " / ".join(lines[-count:])
        return joined[-600:]

    def wait_for_log(self, proc: dict[str, object], needle: str, timeout: float) -> tuple[bool, str]:
        deadline = time.monotonic() + timeout
        text = ""
        while time.monotonic() < deadline:
            text = self.process_text(proc)
            if needle in text:
                return True, ""
            rc = proc["popen"].poll()
            if rc is not None:
                return False, f"exited rc={rc} before logging {needle!r}: {self.last_lines(text)}"
            time.sleep(0.1)
        return False, f"did not log {needle!r} within {timeout}s: {self.last_lines(text)}"

    # ---- builds ------------------------------------------------------------------

    def prepare_stream_client(self) -> None:
        source = self.repo / "scripts/interop/upstream-client"
        self.stream_client_dir.mkdir(parents=True, exist_ok=True)
        program = (source / "Program.cs").read_bytes()
        if not (self.stream_client_dir / "Program.cs").exists() or (
            self.stream_client_dir / "Program.cs"
        ).read_bytes() != program:
            (self.stream_client_dir / "Program.cs").write_bytes(program)
        project = (source / "UpstreamInterop.csproj").read_text(encoding="utf-8")
        props = (
            "<OutputType>Exe</OutputType>\n"
            "    <TargetFramework>net11.0</TargetFramework>\n"
            "    <ImplicitUsings>enable</ImplicitUsings>\n"
            "    <Nullable>enable</Nullable>\n"
            "    <LangVersion>15.0</LangVersion>\n"
            "    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n"
            "  </PropertyGroup>"
        )
        project = project.replace("<OutputType>Exe</OutputType>\n  </PropertyGroup>", props)

        def absolute_reference(match: re.Match[str]) -> str:
            resolved = (source / match.group(1)).resolve()
            return f'<ProjectReference Include="{resolved.as_posix()}" />'

        project = re.sub(r'<ProjectReference Include="([^"]+)" />', absolute_reference, project)
        self.stream_client_project.write_text(project, encoding="utf-8")

    def build(self) -> None:
        need_base = any(
            name in BASE_SCENARIOS or name in DEFAULT_SCENARIOS for name in self.selected
        )
        need_streams = any(name in STREAM_SCENARIOS for name in self.selected)
        artifacts: list[Path] = [self.cli_dll]
        if need_base:
            artifacts += [self.upstream_server, self.upstream_client]
        if need_streams:
            artifacts += [self.upstream_relay, self.upstream_stream_client, self.stream_client_dll]
        if self.args.no_build:
            missing = [str(path) for path in artifacts if not path.exists()]
            if missing:
                raise HarnessError("--no-build but these artifacts are missing: " + ", ".join(missing))
            return

        self.bin.mkdir(parents=True, exist_ok=True)
        rc, text, path = self.run_logged(
            "build-ours",
            [self.dotnet, "build", self.cli_project, "-c", "Release", "--nologo", "-v", "minimal"],
            self.repo,
            900,
        )
        if rc != 0:
            raise HarnessError(f"our CLI build failed (see {path}): {self.last_lines(text, 12)}")

        if need_base:
            for output, package in (
                (self.upstream_server, "./cmd/tsubasa-server"),
                (self.upstream_client, "./cmd/tsubasa-client"),
            ):
                rc, text, path = self.run_logged(
                    f"build-upstream-{package.rsplit('/', 1)[-1]}",
                    [self.go, "build", "-o", output, package],
                    self.upstream,
                    900,
                )
                if rc != 0:
                    raise HarnessError(f"upstream build {package} failed (see {path}): {self.last_lines(text, 12)}")

        if need_streams:
            for output, source_file, label in (
                (
                    self.upstream_relay,
                    self.repo / "scripts/interop/upstream-relay/main.go",
                    "upstream-relay",
                ),
                (
                    self.upstream_stream_client,
                    self.repo / "scripts/interop/upstream/upstream-stream-client/main.go",
                    "upstream-stream-client",
                ),
            ):
                rc, text, path = self.run_logged(
                    f"build-{label}",
                    [self.go, "build", "-o", output, source_file],
                    self.upstream,
                    900,
                )
                if rc != 0:
                    raise HarnessError(f"build {label} failed (see {path}): {self.last_lines(text, 12)}")

            self.prepare_stream_client()
            rc, text, path = self.run_logged(
                "build-stream-client",
                [self.dotnet, "build", self.stream_client_project, "-c", "Release", "--nologo", "-v", "minimal"],
                self.work,
                900,
            )
            if rc != 0:
                raise HarnessError(f"stream client build failed (see {path}): {self.last_lines(text, 12)}")

    # ---- base v2 UDP datagram scenarios ------------------------------------------

    def udp_echo_roundtrip(
        self, app_port: int, payload: bytes, timeout: float, processes: list[dict[str, object]]
    ) -> tuple[bool, int | str]:
        app = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        app.bind(("127.0.0.1", 0))
        app.settimeout(0.25)
        attempts = 0
        try:
            deadline = time.monotonic() + timeout
            while time.monotonic() < deadline:
                for proc in processes:
                    rc = proc["popen"].poll()
                    if rc is not None:
                        return False, f"process {proc['name']} exited rc={rc}"
                attempts += 1
                try:
                    app.sendto(payload, ("127.0.0.1", app_port))
                except OSError:
                    time.sleep(0.2)
                    continue
                try:
                    data, _ = app.recvfrom(65535)
                except socket.timeout:
                    continue
                except OSError:
                    time.sleep(0.2)
                    continue
                if data == payload:
                    return True, attempts
                return False, f"mismatched echo of {len(data)} bytes"
            return False, "no matching echo before deadline"
        finally:
            app.close()

    def run_base(self, name: str) -> None:
        echo = UdpEcho()
        procs: list[dict[str, object]] = []
        passphrase = "interop-" + secrets.token_hex(12)
        defaults = name in DEFAULT_SCENARIOS
        payload = (b"tsubasa-v1-interop-base-" + secrets.token_bytes(self.args.base_payload_bytes))[
            : self.args.base_payload_bytes
        ]
        ok = False
        detail = ""
        try:
            server_port = free_port("udp")
            app_port = free_port("udp")
            if name in ("base-upstream-client-to-our-server", "defaults-upstream-client-to-our-server"):
                our_server = self.start_process(
                    f"{name}-our-server",
                    [
                        self.dotnet,
                        self.cli_dll,
                        "server",
                        "--listen",
                        f"127.0.0.1:{server_port}",
                        "--upstream",
                        f"127.0.0.1:{echo.port}",
                        "--password",
                        passphrase,
                        *([] if defaults else ["--basic"]),
                        "--pq",
                        "require",
                    ],
                    self.repo,
                )
                up_client = self.start_process(
                    f"{name}-upstream-client",
                    [
                        self.upstream_client,
                        "-listen",
                        f"127.0.0.1:{app_port}",
                        "-server",
                        f"127.0.0.1:{server_port}",
                        *(
                            []
                            if defaults
                            else [
                                "-window", "none", "-calibrate=false", "-fec=false", "-harq=false",
                                "-reorder=false", "-transport", "udp", "-paths", "1", "-obfs=false",
                            ]
                        ),
                        "-password",
                        passphrase,
                        "-v",
                    ],
                    self.work,
                )
                procs = [our_server, up_client]
                evidence = [
                    (up_client, "post-quantum keys"),
                    (up_client, "tunnel up"),
                    (our_server, "post-quantum exchange complete"),
                ]
                if defaults:
                    evidence += [
                        (our_server, "adaptive=on"),
                        (up_client, "calibrate=true"),
                    ]
            elif name in ("base-our-client-to-upstream-server", "defaults-our-client-to-upstream-server"):
                up_server = self.start_process(
                    f"{name}-upstream-server",
                    [
                        self.upstream_server,
                        "-listen",
                        f"127.0.0.1:{server_port}",
                        "-upstream",
                        f"127.0.0.1:{echo.port}",
                        *(
                            []
                            if defaults
                            else [
                                "-window", "none", "-fec=false", "-harq=false",
                                "-reorder=false", "-transport", "udp", "-obfs=false",
                            ]
                        ),
                        "-password",
                        passphrase,
                        "-v",
                    ],
                    self.work,
                )
                our_client = self.start_process(
                    f"{name}-our-client",
                    [
                        self.dotnet,
                        self.cli_dll,
                        "client",
                        "--listen",
                        f"127.0.0.1:{app_port}",
                        "--server",
                        f"127.0.0.1:{server_port}",
                        "--password",
                        passphrase,
                        *([] if defaults else ["--basic"]),
                        "--pq",
                        "require",
                    ],
                    self.repo,
                )
                procs = [up_server, our_client]
                evidence = [
                    (our_client, "post-quantum exchange complete"),
                    (up_server, " up for "),
                ]
                if defaults:
                    evidence += [
                        (our_client, "adaptive=on"),
                        (up_server, "window IPtot auto"),
                    ]
            else:
                raise HarnessError(f"unknown base scenario {name}")

            matched, info = self.udp_echo_roundtrip(app_port, payload, 35.0, procs)
            detail = (
                f"echo_bytes={len(payload)} sha256={hashlib.sha256(payload).hexdigest()} attempts={info}"
            )
            ok = bool(matched)
            for proc in procs:
                self.stop_process(proc)
            if ok:
                for proc, needle in evidence:
                    if needle not in self.process_text(proc):
                        ok = False
                        detail += f"; missing {needle!r} in {proc['path'].name}"
                if ok:
                    detail += "; pq=ml-kem-negotiated"
                    if defaults:
                        detail += "; policy=normal-defaults"
            else:
                tails = " || ".join(
                    f"{proc['name']}: {self.last_lines(self.process_text(proc), 3)}" for proc in procs
                )
                detail += f"; logs: {tails}"
        finally:
            for proc in procs:
                self.stop_process(proc)
            echo.close()
        self.record(name, ok, detail)

    # ---- CapStream scenarios -----------------------------------------------------

    def run_streams_forward(self, name: str) -> None:
        rc, text, path = self.run_logged(
            "streams-our-client-to-upstream-relay",
            [
                self.dotnet,
                self.stream_client_dll,
                "--relay-exe",
                self.upstream_relay,
                "--size",
                str(self.args.payload_bytes),
            ],
            self.work,
            120,
        )
        handshake = next(
            (line.strip() for line in text.splitlines() if line.strip().startswith("handshake ok:")), ""
        )
        result = next(
            (line.strip() for line in text.splitlines() if line.strip().startswith("RESULT ")), ""
        )
        ok = (
            rc == 0
            and "INTEROP PASS" in text
            and "equal=True" in text
            and "negotiated=0x8" in text
        )
        detail = f"{handshake}; {result}" if handshake and result else ""
        if not ok or not detail:
            detail = (
                detail
                + f"; rc={rc}; log={path.name}; tail={self.last_lines(text, 6)}"
            ).lstrip("; ")
        self.record(name, ok, detail)

    def run_streams_reverse(self, name: str) -> None:
        passphrase = "interop-" + secrets.token_hex(12)
        relay_port = free_port("udp")
        relay = self.start_process(
            "streams-upstream-client-to-our-relay-our-relay",
            [
                self.dotnet,
                self.cli_dll,
                "relay",
                "--listen",
                f"127.0.0.1:{relay_port}",
                "--password",
                passphrase,
                "--carrier",
                "udp",
            ],
            self.repo,
        )
        ok = False
        detail = ""
        try:
            ready, why = self.wait_for_log(relay, "ready listen=", 25.0)
            if not ready:
                detail = f"our relay not ready: {why}"
            else:
                rc, text, path = self.run_logged(
                    "streams-upstream-client-to-our-relay-upstream-client",
                    [
                        self.upstream_stream_client,
                        "-server",
                        f"127.0.0.1:{relay_port}",
                        "-password",
                        passphrase,
                        "-size",
                        str(self.args.payload_bytes),
                        "-timeout",
                        "45s",
                    ],
                    self.work,
                    80,
                )
                self.stop_process(relay)
                relay_text = self.process_text(relay)
                checks = [
                    (rc == 0, f"rc={rc}"),
                    ("INTEROP PASS" in text, "INTEROP PASS"),
                    ("equal=true" in text, "equal=true"),
                    ("streams=true" in text, "streams=true"),
                    ("post-quantum keys" in text, "upstream post-quantum keys"),
                    (
                        "post-quantum exchange complete" in relay_text,
                        "our relay post-quantum exchange",
                    ),
                    ("accepted target=" in relay_text, "our relay accepted the stream"),
                ]
                ok = all(passed for passed, _ in checks)
                result = next(
                    (line.strip() for line in text.splitlines() if line.strip().startswith("RESULT ")),
                    "",
                )
                detail = result
                if not ok or not detail:
                    failed = ", ".join(label for passed, label in checks if not passed)
                    detail = (
                        (detail + "; " if detail else "")
                        + f"failed checks: {failed or 'none'}; rc={rc}; upstream tail: {self.last_lines(text, 5)}; "
                        + f"our relay tail: {self.last_lines(relay_text, 5)}"
                    )
        finally:
            self.stop_process(relay)
        self.record(name, ok, detail)

    # ---- reporting ---------------------------------------------------------------

    def record(self, name: str, ok: bool, detail: str) -> None:
        self.results.append({"name": name, "ok": bool(ok), "detail": detail})
        print(f"[{'PASS' if ok else 'FAIL'}] {name}")
        print(f"       {detail}")

    def finish(self) -> bool:
        passed = sum(1 for item in self.results if item["ok"])
        lines = [f"{'PASS' if item['ok'] else 'FAIL'}\t{item['name']}\t{item['detail']}" for item in self.results]
        lines.append(f"RESULT: {passed}/{len(self.results)} scenarios passed")
        lines.append(f"upstream_commit: {self.upstream_head}")
        summary = self.log_dir / "summary.txt"
        summary.write_text("\n".join(lines) + "\n", encoding="utf-8")
        print("")
        print(f"RESULT: {passed}/{len(self.results)} scenarios passed")
        print(f"summary: {summary}")
        return passed == len(self.results) and len(self.results) == len(self.selected)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Tsubasa-Sharp measured upstream interop harness")
    parser.add_argument(
        "--upstream",
        default=os.environ.get(
            "TSUBASA_UPSTREAM_DIR", str(REPO_ROOT / "tmp" / "upstream-research" / "tsubasa")
        ),
        help="pinned upstream tsubasa source checkout (read-only)",
    )
    parser.add_argument("--dotnet", default=None, help="dotnet executable (default: ~/.dotnet or PATH)")
    parser.add_argument("--go", default=None, help="go executable (default: PATH)")
    parser.add_argument("--work-dir", default=None, help="build/harness output directory outside the repo")
    parser.add_argument("--log-dir", default=None, help="parent directory for this run's logs")
    parser.add_argument("--payload-bytes", type=int, default=131072, help="CapStream echo payload size")
    parser.add_argument(
        "--base-payload-bytes",
        type=int,
        default=2048,
        help="base v2 UDP echo payload size (default 2048 exercises fragmentation)",
    )
    parser.add_argument(
        "--scenario",
        action="append",
        choices=["all"] + ALL_SCENARIOS,
        default=None,
        help="scenario to run (repeatable; default all)",
    )
    parser.add_argument("--no-build", action="store_true", help="reuse artifacts in the work directory")
    parser.add_argument(
        "--allow-other-upstream",
        action="store_true",
        help="accept a different upstream git revision (experiment only; not the pinned matrix)",
    )
    parser.add_argument(
        "--allow-modified-upstream",
        action="store_true",
        help="accept a dirty upstream checkout (experiment only)",
    )
    args = parser.parse_args(argv)
    if args.payload_bytes <= 0:
        parser.error("--payload-bytes must be positive")
    if args.base_payload_bytes < 16:
        parser.error("--base-payload-bytes must be at least 16")
    requested = args.scenario or ["all"]
    if "all" in requested:
        selected = list(ALL_SCENARIOS)
    else:
        selected = []
        for name in requested:
            if name not in selected:
                selected.append(name)
    if not selected:
        parser.error("no scenario selected")

    try:
        harness = Harness(args, selected)
        harness.announce()
        harness.build()
        for name in selected:
            if name in BASE_SCENARIOS or name in DEFAULT_SCENARIOS:
                harness.run_base(name)
            elif name == "streams-our-client-to-upstream-relay":
                harness.run_streams_forward(name)
            elif name == "streams-upstream-client-to-our-relay":
                harness.run_streams_reverse(name)
            else:
                harness.record(name, False, "scenario not implemented")
        return 0 if harness.finish() else 1
    except HarnessError as exc:
        print(f"harness error: {exc}", file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        print("interrupted", file=sys.stderr)
        return 130


if __name__ == "__main__":
    sys.exit(main())
