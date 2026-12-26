#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Self-tests for scripts/ci/affected.py (stdlib only, no network)."""
from __future__ import annotations

import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))
import affected  # noqa: E402


class AffectedComponentsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.graph = affected.load_graph(ROOT)

    def components(self, *files: str) -> dict:
        result = affected.compute(list(files), ROOT, self.graph)
        return dict(result["components"])

    def assertComponents(self, files: tuple[str, ...], expected: set[str]) -> None:
        components = self.components(*files)
        actual = {name for name, enabled in components.items() if enabled}
        self.assertEqual(actual, expected, "components for %r" % (files,))

    def test_server_only_change_does_not_trigger_client_jobs(self) -> None:
        self.assertComponents(("src/TsubasaSharp.Cli/Program.cs",), {"core", "checks"})

    def test_ios_only_change_does_not_trigger_android(self) -> None:
        self.assertComponents(("src/TsubasaSharp.App.Avalonia/Platforms/iOS/AppDelegate.cs",), {"ios", "checks"})

    def test_android_only_change_does_not_trigger_ios(self) -> None:
        self.assertComponents(("src/TsubasaSharp.App.Avalonia/Platforms/Android/AndroidManifest.xml",), {"android", "checks"})

    def test_shared_app_file_triggers_all_app_heads_without_core_build(self) -> None:
        self.assertComponents(("src/TsubasaSharp.App.Avalonia/MainWindow.axaml",), {"desktop", "android", "ios", "checks"})

    def test_desktop_program_file_only_triggers_desktop(self) -> None:
        self.assertComponents(("src/TsubasaSharp.App.Avalonia/Program.cs",), {"desktop", "checks"})
        self.assertComponents(("src/TsubasaSharp.App.Avalonia/Assets/app.ico",), {"desktop", "checks"})

    def test_client_core_change_triggers_every_dependent(self) -> None:
        self.assertComponents(("src/TsubasaSharp.Client.Core/ClientOptions.cs",), {"core", "desktop", "android", "ios", "checks"})

    def test_data_plane_dependency_triggers_every_tunnel_head_and_core_tests(self) -> None:
        for path in ("src/TsubasaSharp.Dns/DnsClient.cs", "src/TsubasaSharp.Tun.Runtime/TunRuntime.cs"):
            self.assertComponents((path,), {"core", "desktop", "android", "ios", "checks"})

    def test_linked_app_sources_trigger_their_core_test_projects(self) -> None:
        self.assertComponents(("src/TsubasaSharp.App.Avalonia/Platforms/iOS/Shared/IosTunnelConstants.cs",), {"core", "ios", "checks"})
        self.assertComponents(("src/TsubasaSharp.App.Avalonia/Platforms/iOS/IosTunnelSessionMapping.cs",), {"core", "ios", "checks"})
        self.assertComponents(("src/TsubasaSharp.App.Avalonia/Platforms/Android/TsubasaVpnOptions.cs",), {"core", "android", "checks"})

    def test_desktop_only_dependency_does_not_trigger_mobile(self) -> None:
        self.assertComponents(("src/TsubasaSharp.SystemProxy/WindowsProxy.cs",), {"core", "desktop", "checks"})

    def test_presentation_change_triggers_desktop_and_mobile_heads(self) -> None:
        self.assertComponents(("src/TsubasaSharp.Presentation/ViewModels/MainViewModel.cs",), {"core", "desktop", "android", "ios", "checks"})

    def test_docs_only_change_builds_no_code(self) -> None:
        self.assertComponents(("docs/en/development.md", "docs/zh-CN/development.md", "README.md"), {"docs", "checks"})
        self.assertComponents(("assets/screenshots/dashboard-en.png",), {"docs", "checks"})

    def test_ci_and_release_tooling_only_trigger_checks(self) -> None:
        self.assertComponents((".github/workflows/ci.yml",), {"checks"})
        self.assertComponents(("scripts/release/build_release.py",), {"checks"})
        self.assertComponents(("packaging/linux/install.sh",), {"docs", "checks"})

    def test_native_crypto_and_rule_data_follow_the_graph(self) -> None:
        self.assertComponents(("native/linux-x64/libtsubasa_awslc.so",), {"core", "desktop", "android", "ios", "checks"})
        self.assertComponents(("data/rule-data/manifest.json",), {"core", "desktop", "android", "ios", "docs", "checks"})

    def test_gvisor_helper_source_and_binaries_trigger_helper_core_desktop_only(self) -> None:
        self.assertComponents(("native/gvisor-helper/main.go", "native/gvisor-helper/go.mod"), {"core", "desktop", "gvisor", "checks"})
        for path in (
            "native/win-x64/gvisor-helper.exe",
            "native/win-arm64/gvisor-helper.exe",
            "native/linux-x64/gvisor-helper",
            "native/linux-arm64/gvisor-helper",
            "native/osx-arm64/gvisor-helper",
            "native/osx-x64/gvisor-helper",
        ):
            self.assertComponents((path,), {"core", "desktop", "gvisor", "checks"})
        self.assertComponents(("scripts/native/build-gvisor-helper.sh",), {"gvisor", "checks"})

    def test_wintun_windows_payload_triggers_cli_and_desktop_only(self) -> None:
        for path in (
            "native/win-x64/wintun/wintun.dll",
            "native/win-x64/wintun/LICENSE.txt",
            "native/win-x64/wintun/PROVENANCE.txt",
            "native/win-x64/wintun/SHA256SUMS",
            "native/win-arm64/wintun/wintun.dll",
            "native/win-arm64/wintun/LICENSE.txt",
            "native/win-arm64/wintun/PROVENANCE.txt",
            "native/win-arm64/wintun/SHA256SUMS",
        ):
            self.assertComponents((path,), {"core", "desktop", "checks"})

    def test_windivert_windows_payload_triggers_cli_and_desktop_only(self) -> None:
        for path in (
            "native/win-x64/WinDivert.dll",
            "native/win-x64/WinDivert64.sys",
            "native/win-x64/LICENSE.WinDivert",
            "native/win-x64/NOTICE.WinDivert",
        ):
            self.assertComponents((path,), {"core", "desktop", "checks"})

    def test_unknown_path_and_build_inputs_fall_back_to_full_coverage(self) -> None:
        for path in ("benchmarks/oracle/go.mod", "global.json", "Directory.Build.props", "TsubasaSharp.Core.slnf"):
            result = affected.compute([path], ROOT, self.graph)
            self.assertTrue(result["fallback"], path)
            self.assertTrue(all(result["components"].values()), path)

    def test_empty_diff_only_runs_checks(self) -> None:
        self.assertComponents((), {"checks"})

    def test_manual_full_run_enables_every_component(self) -> None:
        result = affected.full_result(mode="full")
        self.assertEqual(result["mode"], "full")
        self.assertTrue(all(result["components"].values()))
        self.assertEqual(set(result["components"]), set(affected.COMPONENTS))

    def test_app_targets_compile_sets(self) -> None:
        self.assertEqual(affected._app_targets_for_file("Platforms/Android/MainActivity.cs"), ("android",))
        self.assertEqual(affected._app_targets_for_file("Platforms/iOS/Main.cs"), ("ios",))
        self.assertEqual(affected._app_targets_for_file("Program.cs"), ("desktop",))
        self.assertEqual(affected._app_targets_for_file("Assets/app.ico"), ("desktop",))
        self.assertEqual(affected._app_targets_for_file("Assets/logo.png"), ("desktop", "android", "ios"))
        self.assertEqual(affected._app_targets_for_file("Styles/Theme.axaml"), ("desktop", "android", "ios"))

    def test_msbuild_condition_subset(self) -> None:
        android = affected.APP_TARGET_PROPERTIES["android"]
        ios = affected.APP_TARGET_PROPERTIES["ios"]
        desktop = affected.APP_TARGET_PROPERTIES["desktop"]
        condition = "'$(IsMobileTarget)' != 'true'"
        self.assertTrue(affected.eval_condition(condition, desktop))
        self.assertFalse(affected.eval_condition(condition, android))
        self.assertFalse(affected.eval_condition(condition, ios))
        self.assertTrue(affected.eval_condition("'$(IsAndroidTarget)' == 'true'", android))
        self.assertFalse(affected.eval_condition("'$(IsAndroidTarget)' == 'true'", ios))
        self.assertTrue(affected.eval_condition("$(TargetFramework.Contains('-android'))", android))
        self.assertFalse(affected.eval_condition("$(TargetFramework.Contains('-android'))", ios))
        self.assertTrue(affected.eval_condition(None, desktop))
        self.assertTrue(affected.eval_condition("Exists('missing.file')", desktop))

    def test_app_project_edges_match_real_targets(self) -> None:
        edges = self.graph.edges
        self.assertNotIn(affected.APP_PROJECT, edges)
        tun_runtime = "src/TsubasaSharp.Tun.Runtime/TsubasaSharp.Tun.Runtime.csproj"
        ios_extension = "src/TsubasaSharp.App.Avalonia/Platforms/iOS/Extension/TsubasaSharp.App.iOS.Extension.csproj"
        self.assertIn("src/TsubasaSharp.SystemProxy/TsubasaSharp.SystemProxy.csproj", edges["app:desktop"])
        self.assertIn(tun_runtime, edges["app:desktop"])
        self.assertIn(tun_runtime, edges["app:android"])
        self.assertIn("src/TsubasaSharp.Presentation/TsubasaSharp.Presentation.csproj", edges["app:ios"])
        self.assertIn(ios_extension, edges["app:ios"])
        self.assertIn(tun_runtime, edges[ios_extension])
        self.assertNotIn(tun_runtime, edges["app:ios"])

    def test_git_diff_between_identical_commits_is_empty(self) -> None:
        self.assertEqual(affected.read_git_diff(ROOT, "HEAD", "HEAD"), [])
        with self.assertRaises(affected.GitDiffError):
            affected.read_git_diff(ROOT, "HEAD", "refs/heads/does-not-exist")

    def test_cli_writes_github_outputs_and_summary(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            files = tmp_path / "files.txt"
            files.write_text("docs/en/development.md\n", encoding="utf-8")
            output = tmp_path / "output.txt"
            summary = tmp_path / "summary.md"
            result = subprocess.run(
                [sys.executable, str(ROOT / "scripts" / "ci" / "affected.py"),
                 "--files-from", str(files), "--github-output", str(output),
                 "--github-summary", str(summary)],
                cwd=ROOT, capture_output=True, text=True,
            )
            self.assertEqual(result.returncode, 0, result.stderr)
            values = dict(line.split("=", 1) for line in output.read_text(encoding="utf-8").splitlines())
            self.assertEqual(values["docs"], "true")
            self.assertEqual(values["checks"], "true")
            self.assertEqual(values["core"], "false")
            self.assertEqual(values["desktop"], "false")
            self.assertEqual(values["android"], "false")
            self.assertEqual(values["ios"], "false")
            self.assertEqual(values["gvisor"], "false")
            self.assertEqual(values["mode"], "diff")
            self.assertIn("CI affected components", summary.read_text(encoding="utf-8"))

            json_result = subprocess.run(
                [sys.executable, str(ROOT / "scripts" / "ci" / "affected.py"), "--full", "--json"],
                cwd=ROOT, capture_output=True, text=True,
            )
            self.assertEqual(json_result.returncode, 0, json_result.stderr)
            payload = json.loads(json_result.stdout)
            self.assertEqual(payload["mode"], "full")
            self.assertTrue(all(payload["components"].values()))


class SolutionFilterTests(unittest.TestCase):
    def test_core_solution_filter_matches_solution_without_desktop_app(self) -> None:
        solution = ROOT / "TsubasaSharp.slnx"
        filter_path = ROOT / "TsubasaSharp.Core.slnf"
        self.assertTrue(filter_path.is_file())
        data = json.loads(filter_path.read_text(encoding="utf-8"))
        self.assertEqual(data["solution"]["path"], "TsubasaSharp.slnx")
        graph = affected.load_graph(ROOT)
        expected = [project for project in graph.solution_projects if project != affected.APP_PROJECT]
        self.assertEqual(data["solution"]["projects"], expected)
        self.assertNotIn(affected.APP_PROJECT, data["solution"]["projects"])
        self.assertTrue(any(project.startswith("tests/") for project in data["solution"]["projects"]))


if __name__ == "__main__":
    unittest.main()
