#!/usr/bin/env python3
"""Tsubasa parity benchmark: reproducible before/after evidence for weak networks.

Subcommands:
  run            run the loopback or Linux-netem scenario matrix
  compare        compare two saved summary.json runs (no traffic)
  preflight      print host capability information for netem runs
  scenarios      list the built-in scenario matrix
  adapters       list built-in adapters (upstream-direct/upstream-tun/our-direct)
  build-upstream build pinned upstream cmd/tsubasa-{server,client,tun} from a checkout

This harness only reports measurements and descriptive signals; it has no
fixed pass/fail thresholds. See README.md for the full workflow.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

import benchlib  # noqa: E402
import runner  # noqa: E402
from benchlib import (  # noqa: E402
    BASE_SETTINGS,
    PINNED_UPSTREAM_COMMIT,
    AdapterError,
    make_scenarios,
    parse_pairs,
    scenario_netem_text,
    select_adapters,
)


def _parse_settings(text: str) -> list[str]:
    wanted = [item.strip() for item in text.split(",") if item.strip()]
    unknown = [item for item in wanted if item not in BASE_SETTINGS]
    if unknown:
        raise SystemExit(f"unknown setting(s) {unknown}; choose from {list(BASE_SETTINGS)}")
    return wanted


def _select_scenarios(args: argparse.Namespace) -> list:
    scenarios = make_scenarios(args.suite)
    settings = _parse_settings(args.settings)
    scenarios = [sc for sc in scenarios if sc.setting in settings]
    if args.filter:
        try:
            pattern = re.compile(args.filter)
        except re.error as exc:
            raise SystemExit(f"invalid --filter regex: {exc}")
        scenarios = [sc for sc in scenarios if pattern.search(sc.id)]
    return scenarios


def _resolve_file(value: str | None, what: str, parser: argparse.ArgumentParser) -> str | None:
    if not value:
        return None
    path = Path(value).expanduser()
    if not path.exists():
        parser.error(f"{what} does not exist: {path}")
    return str(path.resolve())


def cmd_run(args: argparse.Namespace) -> int:
    parser = args._parser
    try:
        adapters = select_adapters(
            [item.strip() for item in args.adapters.split(",") if item.strip()],
            args.adapter_file or [],
        )
    except (AdapterError, OSError, json.JSONDecodeError) as exc:
        parser.error(str(exc))
        return 2
    scenarios = _select_scenarios(args)
    if not scenarios:
        parser.error("no scenarios matched --suite/--settings/--filter")
    dotnet = args.dotnet or shutil.which("dotnet")
    if dotnet:
        dotnet = str(Path(dotnet).resolve()) if Path(dotnet).exists() else dotnet
    cli_dll = _resolve_file(args.cli, "--cli", parser)
    upstream_bin = _resolve_file(args.upstream_bin, "--upstream-bin", parser)
    if upstream_bin and not Path(upstream_bin).is_dir():
        parser.error(f"--upstream-bin must be a directory: {upstream_bin}")
    # Fail early on missing inputs for the adapters actually requested.
    tokens = []
    for adapter in adapters:
        tokens.extend(adapter.server_argv + adapter.client_argv)
    if any(t in ("{dotnet}", "{cli_dll}") or "{dotnet}" in t or "{cli_dll}" in t for t in tokens):
        if not dotnet:
            parser.error("the selected adapters need --dotnet (or dotnet on PATH) and --cli PATH/to/TsubasaSharp.Cli.dll")
        if not cli_dll:
            parser.error("the selected adapters need --cli PATH/to/TsubasaSharp.Cli.dll")
        if not Path(dotnet).exists() and not shutil.which(dotnet):
            parser.error(f"--dotnet not found: {dotnet}")
    if any("{upstream_" in t for t in tokens):
        if not upstream_bin:
            parser.error("the selected adapters need --upstream-bin DIR (built by build-upstream or the workflow)")
        for name in ("tsubasa-server", "tsubasa-client", "tsubasa-tun"):
            pass  # per-adapter binaries are checked below only if referenced
        referenced = set()
        for token in tokens:
            for match in re.findall(r"{(upstream_[a-z]+)}", token):
                referenced.add(match)
        for key in sorted(referenced):
            filename = {"upstream_server": "tsubasa-server", "upstream_client": "tsubasa-client", "upstream_tun": "tsubasa-tun"}.get(key)
            if filename is None:
                parser.error(f"adapter template references unknown placeholder {{{key}}}")
            candidate = Path(upstream_bin) / (filename + (".exe" if os.name == "nt" else ""))
            if not candidate.is_file():
                parser.error(f"missing upstream binary: {candidate} (run build-upstream or check --upstream-bin)")
    try:
        pairs = parse_pairs(args.pair) if args.pair else None
    except ValueError as exc:
        parser.error(str(exc))
        return 2
    cfg = runner.RunConfig(
        suite=args.suite,
        out_dir=Path(args.out).expanduser().resolve(),
        adapters=adapters,
        scenarios=scenarios,
        rounds=args.rounds,
        cli_dll=cli_dll,
        dotnet=dotnet,
        upstream_bin=upstream_bin,
        upstream_src=_resolve_file(args.upstream_src, "--upstream-src", parser),
        upstream_commit=args.upstream_commit,
        allow_other_upstream=args.allow_other_upstream,
        duration=args.duration,
        warmup=args.warmup,
        drain=args.drain,
        fail_fast=args.fail_fast,
        pairs=pairs,
    )
    try:
        out_dir, summary = runner.run_suite(cfg)
    except (runner.RunnerError, AdapterError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2
    failed = sum(1 for r in summary["results"] if r["status"] == "failed")
    ok = sum(1 for r in summary["results"] if r["status"] == "ok")
    skipped = sum(1 for r in summary["results"] if r["status"] == "skipped")
    print(f"RESULT_COUNTS ok={ok} skipped={skipped} failed={failed}", flush=True)
    print(f"RUN_DIR {out_dir}", flush=True)
    return 0 if failed == 0 and ok > 0 else 2


def cmd_compare(args: argparse.Namespace) -> int:
    try:
        pairs = parse_pairs(args.pair) if args.pair else None
        payload = runner.compare_saved_runs(args.baseline, args.candidate, pairs, args.out)
    except (runner.RunnerError, ValueError, OSError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2
    for comparison in payload["comparisons"]:
        signals = comparison.get("signals") or {}
        parts = []
        for key, short in (("regression_signal", "regression-signals"), ("improvement_signal", "improvement-signals"), ("within_variance", "within-variance")):
            names = signals.get(key) or []
            if names:
                parts.append(f"{short}={len(names)}")
        print(f"{comparison['scenario_id']}: {comparison['candidate_adapter']} vs {comparison['baseline_adapter']} " + " ".join(parts))
    if args.out:
        print(f"RESULT_COMPARISON {Path(args.out).resolve()}")
    return 0


def cmd_preflight(args: argparse.Namespace) -> int:
    env = runner.collect_environment("netem")
    print(json.dumps(env, indent=2, sort_keys=True))
    return 0 if env.get("netem_available") else 1


def cmd_scenarios(args: argparse.Namespace) -> int:
    scenarios = make_scenarios(args.suite)
    if args.filter:
        pattern = re.compile(args.filter)
        scenarios = [sc for sc in scenarios if pattern.search(sc.id)]
    for sc in scenarios:
        print(f"{sc.id}\t{sc.setting}\t{sc.transport}\t{scenario_netem_text(sc)}\t{sc.title}")
    return 0


def cmd_adapters(args: argparse.Namespace) -> int:
    registry = benchlib.builtin_adapters()
    for path in getattr(args, "adapter_file", []) or []:
        for adapter in benchlib.load_adapter_file(path):
            registry[adapter.id] = adapter
    for adapter in registry.values():
        carriers = ",".join(adapter.carriers)
        settings = ",".join(sorted(adapter.settings))
        print(f"{adapter.id}\tmode={adapter.mode}\tcarriers={carriers}\tsettings={settings}\t{adapter.description}")
    return 0


def cmd_build_upstream(args: argparse.Namespace) -> int:
    src = Path(args.src).expanduser().resolve()
    if not (src / "go.mod").is_file():
        print(f"ERROR: not an upstream checkout (no go.mod): {src}", file=sys.stderr)
        return 2
    rev = subprocess.run(["git", "-C", str(src), "rev-parse", "HEAD"], capture_output=True, text=True, timeout=20)
    if rev.returncode != 0:
        print(f"ERROR: cannot read git HEAD of {src}: {rev.stderr.strip()}", file=sys.stderr)
        return 2
    commit = rev.stdout.strip()
    if commit != PINNED_UPSTREAM_COMMIT and not args.allow_other_upstream:
        print(f"ERROR: upstream checkout is {commit}, pinned is {PINNED_UPSTREAM_COMMIT}; pass --allow-other-upstream for an intentional experiment", file=sys.stderr)
        return 2
    dirty = subprocess.run(["git", "-C", str(src), "status", "--porcelain"], capture_output=True, text=True, timeout=20).stdout.strip()
    if dirty and not args.allow_modified_upstream:
        print("ERROR: upstream checkout has local changes; use a clean checkout or --allow-modified-upstream (experiment only)", file=sys.stderr)
        return 2
    go = args.go or shutil.which("go")
    if not go:
        print("ERROR: go toolchain not found (pass --go or add go to PATH; upstream go.mod needs its stated Go version)", file=sys.stderr)
        return 2
    out = Path(args.out).expanduser().resolve()
    out.mkdir(parents=True, exist_ok=True)
    suffix = ".exe" if os.name == "nt" else ""
    built: list[str] = []
    for package in ("cmd/tsubasa-server", "cmd/tsubasa-client", "cmd/tsubasa-tun"):
        name = package.rsplit("/", 1)[-1]
        target = out / (name + suffix)
        command = [go, "build", "-o", str(target), "./" + package]
        print("+ " + " ".join(command), flush=True)
        proc = subprocess.run(command, cwd=src)
        if proc.returncode != 0:
            print(f"ERROR: go build failed for {package} (exit {proc.returncode})", file=sys.stderr)
            return proc.returncode or 2
        built.append(str(target))
    print(json.dumps({"upstream_commit": commit, "dirty": bool(dirty), "out": str(out), "binaries": built}, indent=2))
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    run = sub.add_parser("run", help="run a benchmark suite and write summary.json + report.md")
    run.add_argument("--suite", choices=["loopback", "netem"], default="loopback", help="loopback = no-impairment host throughput/CPU only (delivery reported); netem = Linux namespaces + tc netem (root)")
    run.add_argument("--out", required=True, help="base output directory; a fresh run-<UTC timestamp> subdirectory is created")
    run.add_argument("--adapters", default="upstream-direct,our-direct", help="comma-separated adapter ids (built-ins or loaded with --adapter-file)")
    run.add_argument("--adapter-file", action="append", default=[], help="JSON file with one adapter object or {'adapters': [...]} (repeatable; overrides/adds by id)")
    run.add_argument("--settings", default="base,fec,adaptive", help="comma-separated subset of base,fec,adaptive to include")
    run.add_argument("--filter", default=None, help="regex matched against scenario ids")
    run.add_argument("--rounds", type=int, default=2, help="rounds per scenario/adapter (each round is a fresh process tree); default 2, use 3 locally")
    run.add_argument("--duration", type=float, default=None, help="override measurement seconds for every scenario (quick smoke only)")
    run.add_argument("--warmup", type=float, default=None, help="override warm-up seconds for every scenario")
    run.add_argument("--drain", type=float, default=None, help="override drain seconds for every scenario")
    run.add_argument("--fail-fast", action="store_true", help="stop at the first failed case")
    run.add_argument("--dotnet", default=None, help="path to dotnet host (default: dotnet on PATH)")
    run.add_argument("--cli", default=None, help="path to TsubasaSharp.Cli.dll")
    run.add_argument("--upstream-bin", default=os.environ.get("TSUBASA_UPSTREAM_BIN"), help="directory containing tsubasa-server/client/tun binaries")
    run.add_argument("--upstream-src", default=os.environ.get("TSUBASA_UPSTREAM_SRC"), help="read-only upstream checkout; its git HEAD is recorded and checked against the pin")
    run.add_argument("--upstream-commit", default=None, help="declare the upstream commit when no git checkout is available (checked against the pin)")
    run.add_argument("--allow-other-upstream", action="store_true", help="intentional experiment only: accept a non-pinned upstream commit")
    run.add_argument("--pair", default=None, help="comma-separated BASELINE_ADAPTER:CANDIDATE_ADAPTER pairs for comparisons (default: auto upstream→other within the same mode)")

    compare = sub.add_parser("compare", help="compare two saved summary.json files")
    compare.add_argument("--baseline", required=True, help="baseline summary.json path")
    compare.add_argument("--candidate", required=True, help="candidate summary.json path")
    compare.add_argument("--pair", default=None, help="comma-separated BASELINE_ADAPTER:CANDIDATE_ADAPTER pairs (default: auto upstream→other within the same mode)")
    compare.add_argument("--out", default=None, help="write comparison JSON here")

    sub.add_parser("preflight", help="print host capabilities (JSON); exit 0 when Linux netem is usable")

    scenarios_parser = sub.add_parser("scenarios", help="list scenario ids, settings and impairment descriptions")
    scenarios_parser.add_argument("--suite", choices=["loopback", "netem"], default="netem")
    scenarios_parser.add_argument("--filter", default=None)

    adapters_parser = sub.add_parser("adapters", help="list built-in adapters and optionally validate --adapter-file documents")
    adapters_parser.add_argument("--adapter-file", action="append", default=[], help="JSON adapter file to validate and list (repeatable)")

    build = sub.add_parser("build-upstream", help="build pinned upstream server/client/tun binaries from a checkout (read-only)")
    build.add_argument("--src", default=os.environ.get("TSUBASA_UPSTREAM_SRC", "C:/Codes/upstream-research/tsubasa"), help="upstream checkout")
    build.add_argument("--out", required=True, help="output directory for tsubasa-server/client/tun")
    build.add_argument("--go", default=None, help="go executable (default: go on PATH)")
    build.add_argument("--allow-other-upstream", action="store_true")
    build.add_argument("--allow-modified-upstream", action="store_true")
    return parser


COMMANDS = {
    "run": (cmd_run, "run"),
    "compare": (cmd_compare, "compare"),
    "preflight": (cmd_preflight, "preflight"),
    "scenarios": (cmd_scenarios, "scenarios"),
    "adapters": (cmd_adapters, "adapters"),
    "build-upstream": (cmd_build_upstream, "build"),
}


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    args._parser = parser
    func, _ = COMMANDS[args.command]
    return int(func(args))


if __name__ == "__main__":
    sys.exit(main())
