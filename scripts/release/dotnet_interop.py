#!/usr/bin/env python3
"""Cross-check the Python release signers against the repository .NET verifiers.

The script generates fresh ephemeral P-256 keys in memory, signs one Rollout
release manifest and one tsubasa.update-feed v1 document with the Python tooling,
then compiles a throwaway console harness against the real repository projects:

  * src/TsubasaSharp.Rollout  -> ReleaseManifestVerifier (manifest schema)
  * src/TsubasaSharp.Update   -> UpdateFeedVerifier (when that project exists)

It also checks that the .NET verifiers reject tampered copies and that both
stacks canonicalize to the same payload hash. The harness lives in a temporary
directory outside the repository; no private key is written to disk.

Requires the .NET SDK pinned by global.json. Run from anywhere:
    python3 scripts/release/dotnet_interop.py
"""
from __future__ import annotations

import argparse
import copy
import hashlib
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
sys.path.insert(0, str(HERE))

import canonical_json  # noqa: E402
import p256  # noqa: E402
import release_schema  # noqa: E402
import rollout_manifest  # noqa: E402
import update_feed  # noqa: E402

ROLLOUT_PROJECT = REPO_ROOT / "src" / "TsubasaSharp.Rollout" / "TsubasaSharp.Rollout.csproj"
UPDATE_PROJECT = REPO_ROOT / "src" / "TsubasaSharp.Update" / "TsubasaSharp.Update.csproj"
KEY_ID = "interop-test-key"
VERSION = "1.2.3-rc.1"
COMMIT = "0123456789abcdef0123456789abcdef01234567"
FEED_URI = "https://updates.example.com/tsubasa-sharp/stable/latest.json"


class InteropError(RuntimeError):
    """Raised when the harness cannot run or a cross-stack check fails."""


PROGRAM_CS = """using System.Security.Cryptography;
using System.Text;
using TsubasaSharp.Rollout;
#if HAVE_UPDATE
using TsubasaSharp.Update;
#endif

namespace ReleaseInterop;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: release-interop <manifest|feed> <document.json> <public.pem> <keyId> [feed-uri]");
            return 2;
        }

        string mode = args[0];
        try
        {
            string json = File.ReadAllText(args[1], Encoding.UTF8);
            string pem = File.ReadAllText(args[2], Encoding.UTF8);
            string keyId = args[3];
            if (mode == "manifest")
            {
                var store = new ReleaseTrustStore(new ReleaseVerificationKey(keyId, pem));
                VerifiedReleaseManifest verified = ReleaseManifestVerifier.Verify(json, store);
                string payloadSha = Convert.ToHexString(SHA256.HashData(verified.CanonicalPayload.Span)).ToLowerInvariant();
                Console.WriteLine($"manifest OK keyId={verified.KeyId} version={verified.Manifest.Version} rid={verified.Manifest.RuntimeIdentifier} artifact={verified.Manifest.ArtifactPath} payloadSha256={payloadSha}");
                return 0;
            }
#if HAVE_UPDATE
            if (mode == "feed")
            {
                if (args.Length < 5)
                {
                    Console.Error.WriteLine("feed mode requires a feed URI");
                    return 2;
                }
                var trust = new UpdateTrustStore(new[] { UpdateVerificationKey.Parse(keyId, pem) });
                VerifiedUpdateFeed verified = UpdateFeedVerifier.Verify(json, trust, new Uri(args[4], UriKind.Absolute));
                string payloadSha = Convert.ToHexString(SHA256.HashData(verified.CanonicalPayload.Span)).ToLowerInvariant();
                Console.WriteLine($"feed OK keyId={verified.KeyId} version={verified.Version} channel={verified.Channel} assets={verified.Assets.Count} payloadSha256={payloadSha}");
                foreach (VerifiedUpdateAsset asset in verified.Assets)
                {
                    Console.WriteLine($"asset {UpdatePlatforms.ToFeedValue(asset.Platform)} {UpdatePlatforms.ToFeedValue(asset.Kind)} {asset.File} {asset.Sha256} {asset.SizeBytes} {asset.Rid ?? "-"} {string.Join(",", asset.Abis ?? Array.Empty<string>())}");
                }
                return 0;
            }
#endif
            Console.Error.WriteLine("unsupported mode: " + mode);
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{mode} FAIL {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }
}
"""


def make_project_text(have_update: bool) -> str:
    references = [f'    <ProjectReference Include="{ROLLOUT_PROJECT.as_posix()}" />']
    constants = ""
    if have_update:
        references.append(f'    <ProjectReference Include="{UPDATE_PROJECT.as_posix()}" />')
        constants = "    <DefineConstants>$(DefineConstants);HAVE_UPDATE</DefineConstants>\n"
    lines = [
        '<Project Sdk="Microsoft.NET.Sdk">',
        "  <PropertyGroup>",
        "    <OutputType>Exe</OutputType>",
        "    <TargetFramework>net11.0</TargetFramework>",
        "    <LangVersion>15.0</LangVersion>",
        "    <ImplicitUsings>enable</ImplicitUsings>",
        "    <Nullable>enable</Nullable>",
        "    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>",
        "    <AssemblyName>ReleaseInterop</AssemblyName>",
        "    <RootNamespace>ReleaseInterop</RootNamespace>",
        constants.rstrip("\n"),
        "  </PropertyGroup>",
        "  <ItemGroup>",
        *references,
        "  </ItemGroup>",
        "</Project>",
        "",
    ]
    return "\n".join(line for line in lines if line != "") + "\n"


def find_dotnet(explicit: str | None) -> str:
    candidates: list[str] = []
    if explicit:
        candidates.append(explicit)
    if os.environ.get("DOTNET_EXE"):
        candidates.append(os.environ["DOTNET_EXE"])
    found = shutil.which("dotnet")
    if found:
        candidates.append(found)
    if os.environ.get("DOTNET_ROOT"):
        candidates.append(str(Path(os.environ["DOTNET_ROOT"]) / ("dotnet.exe" if os.name == "nt" else "dotnet")))
    candidates.append(str(Path.home() / ".dotnet" / ("dotnet.exe" if os.name == "nt" else "dotnet")))
    for candidate in candidates:
        resolved = shutil.which(candidate) or candidate
        if resolved and Path(resolved).is_file():
            return resolved
    raise InteropError("dotnet SDK was not found; pass --dotnet or install the SDK pinned by global.json")


def run(cmd: list[str], cwd: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        cmd, cwd=str(cwd), env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        text=True, encoding="utf-8", errors="replace", timeout=600, check=False,
    )


def tail(text: str, limit: int = 4000) -> str:
    return text if len(text) <= limit else "..." + text[-limit:]


def build_documents(key: p256.PrivateKey):
    manifest = {
        "schema": release_schema.SCHEMA_MANIFEST,
        "schemaVersion": release_schema.SCHEMA_VERSION,
        "version": VERSION,
        "runtimeIdentifier": "linux-x64",
        "artifact": f"tsubasa-sharp-{VERSION}-linux-x64.tar.gz",
        "sha256": hashlib.sha256(b"python manifest artifact").hexdigest(),
        "publishedAt": "2026-01-02T03:04:05Z",
        "minVersion": "1.2.0",
        "releaseNotes": "Interop check: café ✓ — 日本語",
    }
    signed_manifest = rollout_manifest.sign_manifest_document(manifest, key, KEY_ID)
    assets = [
        {"platform": "windows", "kind": "installer", "file": f"tsubasa-sharp-installer-{VERSION}-win-x64.zip", "sha256": hashlib.sha256(b"win").hexdigest(), "size": 101, "rid": "win-x64"},
        {"platform": "linux", "kind": "cli", "file": f"tsubasa-sharp-{VERSION}-linux-x64.tar.gz", "sha256": hashlib.sha256(b"linux").hexdigest(), "size": 202, "rid": "linux-x64"},
        {"platform": "macos", "kind": "desktop", "file": f"tsubasa-sharp-app-{VERSION}-osx-arm64.zip", "sha256": hashlib.sha256(b"mac").hexdigest(), "size": 303, "rid": "osx-arm64"},
        {"platform": "android", "kind": "apk", "file": f"tsubasa-sharp-android-{VERSION}.apk", "sha256": hashlib.sha256(b"android").hexdigest(), "size": 404, "abis": ["arm64-v8a", "x86_64"]},
    ]
    unsigned_feed = update_feed.build_update_feed(
        version=VERSION, commit=COMMIT, channel="stable",
        published_at="2026-01-02T03:04:05Z", generated_at="2026-01-02T03:05:00Z",
        assets=assets, min_version="1.2.0", release_notes="Interop check: café ✓ — 日本語",
    )
    signed_feed = update_feed.sign_update_feed(unsigned_feed, key, KEY_ID)
    return signed_manifest, signed_feed


def payload_sha(document: dict) -> str:
    return hashlib.sha256(canonical_json.signed_payload_bytes(document)).hexdigest()


def run_verify(dotnet: str, dll: Path, cwd: Path, env: dict[str, str], mode: str, document: Path, public_key: Path, *, feed_uri: str | None = None):
    cmd = [dotnet, str(dll), mode, str(document), str(public_key), KEY_ID]
    if feed_uri is not None:
        cmd.append(feed_uri)
    return run(cmd, cwd, env)


def expect_success(result: subprocess.CompletedProcess[str], label: str) -> str:
    if result.returncode != 0:
        raise InteropError(f"{label} failed (exit {result.returncode}):\n{tail(result.stdout + result.stderr)}")
    return result.stdout


def expect_rejection(result: subprocess.CompletedProcess[str], label: str) -> None:
    if result.returncode == 0:
        raise InteropError(f"{label} unexpectedly succeeded by the .NET verifier")
    if "FAIL" not in (result.stdout + result.stderr):
        raise InteropError(f"{label} failed without a verifier diagnostic (exit {result.returncode}):\n{tail(result.stdout + result.stderr)}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dotnet", help="path to the dotnet executable (default: PATH or ~/.dotnet)")
    parser.add_argument("--work-dir", help="parent directory for the temporary harness (default: system temp dir)")
    parser.add_argument("--keep", action="store_true", help="keep the temporary harness/output directory instead of deleting it")
    parser.add_argument("--skip-feed", action="store_true", help="only check the Rollout manifest interop")
    args = parser.parse_args(argv)
    temp_handle = None
    try:
        if not ROLLOUT_PROJECT.is_file():
            raise InteropError(f"missing project: {ROLLOUT_PROJECT}")
        have_update = UPDATE_PROJECT.is_file() and not args.skip_feed
        if args.work_dir:
            parent = Path(args.work_dir).resolve()
            parent.mkdir(parents=True, exist_ok=True)
            temp_root = Path(tempfile.mkdtemp(prefix="dotnet-interop-", dir=str(parent)))
        else:
            temp_root = Path(tempfile.mkdtemp(prefix="tsubasa-interop-"))
        temp_handle = temp_root
        dotnet = find_dotnet(args.dotnet)
        env = dict(os.environ)
        env.update({"DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1", "DOTNET_CLI_UI_LANGUAGE": "en"})
        harness = temp_root / "ReleaseInterop"
        harness.mkdir()
        (harness / "ReleaseInterop.csproj").write_text(make_project_text(have_update), encoding="utf-8", newline="\n")
        (harness / "Program.cs").write_text(PROGRAM_CS, encoding="utf-8", newline="\n")
        bin_dir = temp_root / "bin"
        build = run([
            dotnet, "build", str(harness / "ReleaseInterop.csproj"), "-c", "Release", "--nologo", "-v:minimal",
            "-o", str(bin_dir), "-p:UseSharedCompilation=false",
        ], harness, env)
        if build.returncode != 0:
            raise InteropError(f"harness build failed (exit {build.returncode}):\n{tail(build.stdout + build.stderr)}")
        dll = bin_dir / "ReleaseInterop.dll"
        if not dll.is_file():
            raise InteropError(f"harness build did not produce {dll.name}")
        key = p256.generate_private_key()
        signed_manifest, signed_feed = build_documents(key)
        public_path = temp_root / "interop-public.pem"
        public_path.write_text(key.public_key.to_pem(), encoding="utf-8", newline="\n")
        manifest_path = temp_root / "manifest.json"
        manifest_path.write_text(canonical_json.document_text(signed_manifest), encoding="utf-8", newline="\n")
        feed_path = temp_root / "update-feed.json"
        feed_path.write_text(canonical_json.document_text(signed_feed), encoding="utf-8", newline="\n")

        manifest_out = expect_success(run_verify(dotnet, dll, temp_root, env, "manifest", manifest_path, public_path), "Rollout manifest verification")
        expected_manifest = payload_sha(signed_manifest)
        if f"payloadSha256={expected_manifest}" not in manifest_out or f"version={VERSION}" not in manifest_out or "rid=linux-x64" not in manifest_out:
            raise InteropError(f"unexpected manifest verifier output: {manifest_out.strip()}")
        print(f"dotnet interop: PASS manifest verified by TsubasaSharp.Rollout (payload sha256={expected_manifest[:16]}...)")

        tampered_manifest = copy.deepcopy(signed_manifest)
        tampered_manifest["artifact"] = "other.tar.gz"
        tampered_path = temp_root / "manifest-tampered.json"
        tampered_path.write_text(canonical_json.document_text(tampered_manifest), encoding="utf-8", newline="\n")
        expect_rejection(run_verify(dotnet, dll, temp_root, env, "manifest", tampered_path, public_path), "tampered manifest")
        print("dotnet interop: PASS tampered manifest rejected by TsubasaSharp.Rollout")

        if not have_update:
            if args.skip_feed:
                print("dotnet interop: SKIP feed verification (--skip-feed)")
            else:
                print("dotnet interop: SKIP feed verification (src/TsubasaSharp.Update is not present)")
        else:
            feed_out = expect_success(run_verify(dotnet, dll, temp_root, env, "feed", feed_path, public_path, feed_uri=FEED_URI), "Update feed verification")
            expected_feed = payload_sha(signed_feed)
            if f"payloadSha256={expected_feed}" not in feed_out or "assets=4" not in feed_out or f"version={VERSION}" not in feed_out:
                raise InteropError(f"unexpected feed verifier output: {feed_out.strip()}")
            print(f"dotnet interop: PASS feed verified by TsubasaSharp.Update (assets=4, payload sha256={expected_feed[:16]}...)")
            tampered_feed = copy.deepcopy(signed_feed)
            tampered_feed["assets"][0]["size"] += 1
            tampered_feed_path = temp_root / "update-feed-tampered.json"
            tampered_feed_path.write_text(canonical_json.document_text(tampered_feed), encoding="utf-8", newline="\n")
            expect_rejection(run_verify(dotnet, dll, temp_root, env, "feed", tampered_feed_path, public_path, feed_uri=FEED_URI), "tampered feed")
            print("dotnet interop: PASS tampered feed rejected by TsubasaSharp.Update")

        if args.keep:
            print(f"dotnet interop: kept temporary harness at {temp_root}")
            temp_handle = None
        print("dotnet interop: OK")
        return 0
    except (InteropError, OSError, ValueError, subprocess.SubprocessError) as exc:
        print(f"dotnet interop: FAIL: {exc}", file=sys.stderr)
        if temp_handle is not None:
            print(f"dotnet interop: temporary harness kept for inspection at {temp_handle}", file=sys.stderr)
            temp_handle = None
        return 1
    finally:
        if temp_handle is not None:
            shutil.rmtree(temp_handle, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
