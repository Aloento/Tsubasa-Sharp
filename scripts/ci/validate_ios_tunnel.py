#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Static consistency checks for the iOS packet-tunnel Network Extension slice.

This host-independent checker exists because Windows/Linux cannot build a net11.0-ios target. It
validates the things that can be checked without Xcode: the host and extension Info.plist files,
the entitlements dictionaries, the shared identifiers, the csproj wiring that builds the app
extension and embeds it under PlugIns, and the source-level contracts between the app-side
NETunnelProviderManager adapter and the NEPacketTunnelProvider extension.

It also checks that the tunnel extension relies only on the neutral Layer 3 planner and raw-IP
client contracts, without the desktop process host, system-proxy bridge or retired TUN pipeline.
It never builds, signs or runs an iOS binary and cannot prove device behavior or that Apple grants
the Network Extension entitlements.

    python3 scripts/ci/validate_ios_tunnel.py
    python3 scripts/ci/validate_ios_tunnel.py --root /path/to/repo

Exit status is 0 when every check passes and 1 when any finding is reported.
"""
from __future__ import annotations

import argparse
import plistlib
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]

APP_DIR = "src/TsubasaSharp.App.Avalonia"
IOS_DIR = APP_DIR + "/Platforms/iOS"
EXT_DIR = IOS_DIR + "/Extension"
APP_CSPROJ = APP_DIR + "/TsubasaSharp.App.Avalonia.csproj"
EXT_CSPROJ = EXT_DIR + "/TsubasaSharp.App.iOS.Extension.csproj"
APP_INFO_PLIST = IOS_DIR + "/Info.plist"
EXT_INFO_PLIST = EXT_DIR + "/Info.plist"
APP_ENTITLEMENTS = IOS_DIR + "/Entitlements.plist"
EXT_ENTITLEMENTS = EXT_DIR + "/Entitlements.plist"
CONSTANTS = IOS_DIR + "/Shared/IosTunnelConstants.cs"
CONFIGURATION = IOS_DIR + "/Shared/IosTunnelConfiguration.cs"
SECRET_STORE = IOS_DIR + "/Shared/IosTunnelSecretStore.cs"
STATUS_RECORD = IOS_DIR + "/Shared/IosTunnelStatusRecord.cs"
STATUS_DEFAULTS = IOS_DIR + "/Shared/IosTunnelStatusDefaults.cs"
MAPPING = IOS_DIR + "/IosTunnelSessionMapping.cs"
SESSION_SERVICE = IOS_DIR + "/IosSessionService.cs"
APP_COMPOSITION = APP_DIR + "/AppComposition.cs"
PROVIDER = EXT_DIR + "/TsubasaPacketTunnelProvider.cs"
TUNNEL_SESSION = EXT_DIR + "/IosTunnelSession.cs"
PACKET_DEVICE = EXT_DIR + "/IosPacketTunnelDevice.cs"
CLIENT_REGISTRY = EXT_DIR + "/IosTunnelClientRegistry.cs"
TESTS_CSPROJ = "tests/TsubasaSharp.App.iOS.Tests/TsubasaSharp.App.iOS.Tests.csproj"
SOLUTION = "TsubasaSharp.slnx"

APP_GROUP_PREFIX = "group."
PROVIDER_ENTITLEMENT = "com.apple.developer.networking.networkextension"
APP_GROUPS_ENTITLEMENT = "com.apple.security.application-groups"
PACKET_TUNNEL_PROVIDER = "packet-tunnel-provider"
PACKET_TUNNEL_EXTENSION_POINT = "com.apple.networkextension.packet-tunnel"


class Finding(Exception):
    pass


class Checker:
    def __init__(self, root: Path) -> None:
        self.root = root
        self.errors: list[str] = []
        self.passed = 0

    def check(self, condition: bool, message: str) -> bool:
        if condition:
            self.passed += 1
            return True
        self.errors.append(message)
        return False

    def path(self, relative: str) -> Path:
        return self.root / relative

    def text(self, relative: str) -> str:
        target = self.path(relative)
        if not target.is_file():
            raise Finding("missing required file: " + relative)
        return target.read_text(encoding="utf-8")

    def plist(self, relative: str) -> dict:
        value = plistlib.loads(self.path(relative).read_bytes())
        if not isinstance(value, dict):
            raise Finding(relative + " is not a plist dictionary")
        return value

    def csproj(self, relative: str) -> ET.Element:
        return ET.fromstring(self.text(relative))


def local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def children_by_name(element: ET.Element, name: str) -> list[ET.Element]:
    return [child for child in element if local_name(child.tag) == name]


def property_elements(root: ET.Element, name: str) -> list[ET.Element]:
    found: list[ET.Element] = []
    for group in children_by_name(root, "PropertyGroup"):
        found.extend(children_by_name(group, name))
    return found


def property_value(root: ET.Element, name: str) -> str | None:
    values = [item.text for item in property_elements(root, name) if item.text is not None]
    return values[0] if len(values) == 1 else None


def items(root: ET.Element, item_type: str) -> list[ET.Element]:
    found: list[ET.Element] = []
    for group in children_by_name(root, "ItemGroup"):
        found.extend(children_by_name(group, item_type))
    return found


def metadata(item: ET.Element, name: str) -> str | None:
    # MSBuild allows item metadata either as an attribute or as a child element.
    if name in item.attrib:
        return item.attrib[name]
    matches = [child.text for child in children_by_name(item, name) if child.text is not None]
    return matches[0] if len(matches) == 1 else None


def ios_property_group(csproj: ET.Element) -> dict[str, str]:
    for group in children_by_name(csproj, "PropertyGroup"):
        if "IsIosTarget" not in condition(group):
            continue
        values = {local_name(child.tag): (child.text or "") for child in group}
        if "SupportedOSPlatformVersion" in values:
            return values
    return {}


def condition(item: ET.Element) -> str:
    return item.attrib.get("Condition", "")


def csharp_const(text: str, name: str) -> str | None:
    string_match = re.search(r"internal const string " + re.escape(name) + r"\s*=\s*\"([^\"]+)\";", text)
    if string_match:
        return string_match.group(1)
    int_match = re.search(r"internal const int " + re.escape(name) + r"\s*=\s*(\d+);", text)
    return int_match.group(1) if int_match else None


def require(checker: Checker, condition: bool, message: str) -> None:
    checker.check(condition, message)


def check_files(checker: Checker) -> None:
    for relative in (
        APP_CSPROJ, EXT_CSPROJ, APP_INFO_PLIST, EXT_INFO_PLIST, APP_ENTITLEMENTS, EXT_ENTITLEMENTS,
        CONSTANTS, CONFIGURATION, SECRET_STORE, MAPPING, SESSION_SERVICE, PROVIDER, TUNNEL_SESSION,
        PACKET_DEVICE, CLIENT_REGISTRY, STATUS_RECORD, STATUS_DEFAULTS, APP_COMPOSITION, TESTS_CSPROJ, SOLUTION,
    ):
        checker.check(checker.path(relative).is_file(), "missing required file: " + relative)


def gather_identifiers(checker: Checker) -> dict[str, str]:
    text = checker.text(CONSTANTS)
    identifiers: dict[str, str] = {}
    for name in (
        "AppGroupId", "ExtensionBundleId", "KeychainService", "ProviderConfigurationKey",
        "ErrorDomain", "AppGroupTunnelStatusKey", "ConfigurationSchemaVersion",
        "TunnelIpv4Address", "TunnelIpv4PrefixLength", "TunnelIpv6Address", "TunnelIpv6PrefixLength",
    ):
        value = csharp_const(text, name)
        if value is None:
            checker.check(False, "IosTunnelConstants.cs does not define " + name)
        else:
            identifiers[name] = value
    return identifiers


def check_plists_and_entitlements(
    checker: Checker,
    identifiers: dict[str, str],
    app_id: str,
    display_version: str,
    bundle_version: str,
    supported_os: str,
) -> None:
    app_info = checker.plist(APP_INFO_PLIST)
    ext_info = checker.plist(EXT_INFO_PLIST)
    app_entitlements = checker.plist(APP_ENTITLEMENTS)
    ext_entitlements = checker.plist(EXT_ENTITLEMENTS)

    extension_id = identifiers.get("ExtensionBundleId", "")
    app_group = identifiers.get("AppGroupId", "")

    checker.check(app_info.get("CFBundleIdentifier") == app_id,
                  "app Info.plist CFBundleIdentifier must equal the csproj ApplicationId (" + app_id + ")")
    checker.check(extension_id == app_id + ".PacketTunnel",
                  "IosTunnelConstants.ExtensionBundleId must be the app id plus .PacketTunnel")
    checker.check(app_group == APP_GROUP_PREFIX + app_id,
                  "IosTunnelConstants.AppGroupId must be group.<app id>")
    checker.check(app_info.get("CFBundleShortVersionString") == display_version,
                  "app Info.plist CFBundleShortVersionString must equal ApplicationDisplayVersion (" + display_version + ")")
    checker.check(app_info.get("CFBundleVersion") == bundle_version,
                  "app Info.plist CFBundleVersion must equal ApplicationVersion (" + bundle_version + ")")
    checker.check("NSExtension" not in app_info,
                  "the host app Info.plist must not declare NSExtension (only the .appex does)")

    checker.check(ext_info.get("CFBundleIdentifier") == extension_id,
                  "extension Info.plist CFBundleIdentifier must equal IosTunnelConstants.ExtensionBundleId")
    checker.check(ext_info.get("CFBundlePackageType") == "XPC!",
                  "extension Info.plist CFBundlePackageType must be XPC!")
    checker.check(ext_info.get("CFBundleShortVersionString") == display_version,
                  "extension CFBundleShortVersionString must match the host app version")
    checker.check(ext_info.get("CFBundleVersion") == bundle_version,
                  "extension CFBundleVersion must match the host app build number")
    checker.check(bool(str(ext_info.get("CFBundleDisplayName", "")).strip()),
                  "extension Info.plist needs a CFBundleDisplayName")

    extension = ext_info.get("NSExtension")
    checker.check(isinstance(extension, dict), "extension Info.plist is missing the NSExtension dictionary")
    if isinstance(extension, dict):
        checker.check(set(extension) == {"NSExtensionPointIdentifier", "NSExtensionPrincipalClass"},
                      "NSExtension must contain only NSExtensionPointIdentifier and NSExtensionPrincipalClass, found " + repr(sorted(extension)))
        checker.check(extension.get("NSExtensionPointIdentifier") == PACKET_TUNNEL_EXTENSION_POINT,
                      "NSExtensionPointIdentifier must be " + PACKET_TUNNEL_EXTENSION_POINT)
        principal = extension.get("NSExtensionPrincipalClass")
        provider_text = checker.text(PROVIDER)
        register_names = re.findall(r'\[Register\("([^"]+)"\)\]', provider_text)
        checker.check(bool(register_names) and register_names[0] == principal,
                      "NSExtensionPrincipalClass must equal the provider's [Register] name (" + repr(register_names[:1]) + " vs " + repr(principal) + ")")
        if isinstance(principal, str) and principal:
            checker.check(re.search(r"class\s+" + re.escape(principal) + r"\s*:\s*NEPacketTunnelProvider", provider_text) is not None,
                          "the registered class must derive from NEPacketTunnelProvider")
    else:
        checker.check(False, "extension NSExtensionPrincipalClass cannot be checked without a dictionary")

    checker.check(app_entitlements == ext_entitlements,
                  "app and extension Entitlements.plist must declare the same capability set")
    checker.check(app_entitlements.get(PROVIDER_ENTITLEMENT) == [PACKET_TUNNEL_PROVIDER],
                  "entitlements must declare " + PROVIDER_ENTITLEMENT + " = [" + PACKET_TUNNEL_PROVIDER + "]")
    checker.check(app_entitlements.get(APP_GROUPS_ENTITLEMENT) == [app_group] and bool(app_group),
                  "entitlements must declare " + APP_GROUPS_ENTITLEMENT + " with the single shared App Group")
    allowed_entitlements = {PROVIDER_ENTITLEMENT, APP_GROUPS_ENTITLEMENT}
    checker.check(set(app_entitlements) <= allowed_entitlements,
                  "unexpected entitlement keys: " + repr(sorted(set(app_entitlements) - allowed_entitlements)))
    checker.check(supported_os == "15.0", "iOS SupportedOSPlatformVersion is expected to be 15.0")


def check_manifest_and_profile_properties(checker: Checker, csproj, *, provision_variable: str, label: str) -> None:
    provision_props = property_elements(csproj, "CodesignProvision")
    checker.check(
        any((prop.text or "").strip() == f"$({provision_variable})"
            and provision_variable in condition(prop) and "!= ''" in condition(prop)
            for prop in provision_props),
        f"{label} csproj must set CodesignProvision from {provision_variable} when the profile UUID is provided",
    )
    manifest_entries = items(csproj, "AppManifestEntry")
    for key, variable in (("CFBundleShortVersionString", "ApplicationDisplayVersion"), ("CFBundleVersion", "ApplicationVersion")):
        checker.check(
            any(item.attrib.get("Include") == key
                and item.attrib.get("Type") == "String"
                and item.attrib.get("Value") == f"$({variable})"
                and f"$({variable})" in condition(item) and "!= ''" in condition(item)
                for item in manifest_entries),
            f"{label} csproj must declare AppManifestEntry {key} from $({variable}) when it is non-empty",
        )


def check_app_csproj(checker: Checker, app_id: str, display_version: str, bundle_version: str) -> None:
    csproj = checker.csproj(APP_CSPROJ)
    ios = ios_property_group(csproj)
    checker.check(bool(ios), "app csproj has no iOS PropertyGroup with SupportedOSPlatformVersion")
    checker.check(ios.get("SupportedOSPlatformVersion") == "15.0",
                  "the iOS PropertyGroup must set SupportedOSPlatformVersion 15.0")
    checker.check(ios.get("AppBundleManifest") == "Platforms/iOS/Info.plist",
                  "the iOS PropertyGroup must set AppBundleManifest to Platforms/iOS/Info.plist")
    checker.check(ios.get("ApplicationId") == app_id and bool(app_id),
                  "the iOS PropertyGroup ApplicationId must equal the app bundle id")
    checker.check(ios.get("ApplicationDisplayVersion") == display_version,
                  "ApplicationDisplayVersion must equal the plist version")
    checker.check(ios.get("ApplicationVersion") == bundle_version,
                  "ApplicationVersion must equal the plist build number")
    checker.check("IOS" in ios.get("DefineConstants", ""),
                  "the iOS PropertyGroup must define the IOS constant")

    entitlements_props = property_elements(csproj, "CodesignEntitlements")
    checker.check(any((prop.text or "").strip() == "Platforms/iOS/Entitlements.plist"
                      and "EnableCodeSigning" in condition(prop) for prop in entitlements_props),
                  "app csproj must set CodesignEntitlements to Platforms/iOS/Entitlements.plist when EnableCodeSigning is not false")
    check_manifest_and_profile_properties(checker, csproj, provision_variable="TsubasaIosAppProvision", label="app")

    extension_references = [
        item for item in items(csproj, "ProjectReference")
        if "TsubasaSharp.App.iOS.Extension.csproj" in item.attrib.get("Include", "").replace("\\", "/")
    ]
    carrier_references = [
        item for item in items(csproj, "ProjectReference")
        if item.attrib.get("Include", "").replace("\\", "/").endswith("TsubasaSharp.Carrier/TsubasaSharp.Carrier.csproj")
    ]
    checker.check(
        len(carrier_references) == 1
        and "IsMobileTarget" in condition(carrier_references[0])
        and "'true'" in condition(carrier_references[0]),
        "app csproj must reference TsubasaSharp.Carrier exactly once for mobile heads that compile shared client sources",
    )
    checker.check(len(extension_references) == 1, "app csproj must reference the extension project exactly once")
    if extension_references:
        reference = extension_references[0]
        checker.check(metadata(reference, "IsAppExtension") == "true",
                      "the extension ProjectReference must set IsAppExtension=true")
        checker.check(metadata(reference, "ReferenceOutputAssembly") == "false",
                      "the extension ProjectReference must set ReferenceOutputAssembly=false")
        checker.check("IsIosTarget" in condition(reference) and "'true'" in condition(reference),
                      "the extension ProjectReference must be conditioned on IsIosTarget == true")
        checker.check((checker.path(APP_DIR) / reference.attrib.get("Include", "").replace("\\", "/")).resolve().is_file(),
                      "the extension ProjectReference path does not resolve to the extension csproj")

    compile_items = items(csproj, "Compile")
    checker.check(any(item.attrib.get("Remove", "") == "Platforms/iOS/**/*.cs" for item in compile_items),
                  "app csproj must remove the default Platforms/iOS glob before adding the iOS sources")
    ios_includes = [item for item in compile_items if "Platforms/iOS/" in item.attrib.get("Include", "")]
    checker.check(any(item.attrib.get("Include", "") == "Platforms/iOS/**/*.cs"
                      and "Platforms/iOS/Extension/**/*.cs" in item.attrib.get("Exclude", "")
                      for item in ios_includes),
                  "the app compile include for Platforms/iOS/**/*.cs must exclude Platforms/iOS/Extension/**/*.cs")

def check_extension_csproj(checker: Checker, supported_os: str) -> None:
    csproj = checker.csproj(EXT_CSPROJ)
    checker.check(property_value(csproj, "IsAppExtension") == "true", "extension csproj must set IsAppExtension=true")
    checker.check(property_value(csproj, "OutputType") == "Library", "extension csproj must build a library app bundle")
    checker.check(property_value(csproj, "IsPackable") == "false", "extension csproj must not be packable")
    checker.check(property_value(csproj, "AppBundleManifest") == "Info.plist", "extension csproj must use its Info.plist as AppBundleManifest")
    checker.check(property_value(csproj, "SupportedOSPlatformVersion") == supported_os,
                  "extension SupportedOSPlatformVersion must equal the app's")
    entitlements_props = property_elements(csproj, "CodesignEntitlements")
    checker.check(any((prop.text or "").strip() == "Entitlements.plist" and "EnableCodeSigning" in condition(prop)
                      for prop in entitlements_props)
                  and property_value(csproj, "EnableDefaultCodesignEntitlements") == "false",
                  "extension csproj must select Entitlements.plist only when EnableCodeSigning is not false and disable the SDK's default root Entitlements.plist detection")
    check_manifest_and_profile_properties(checker, csproj, provision_variable="TsubasaIosExtensionProvision", label="extension")

    compile_includes = {item.attrib.get("Include", "").replace("\\", "/") for item in items(csproj, "Compile")}
    for shared in ("IosTunnelConstants.cs", "IosTunnelConfiguration.cs", "IosTunnelSecretStore.cs",
                   "IosTunnelStatusRecord.cs", "IosTunnelStatusDefaults.cs"):
        checker.check(any(include.endswith("Shared/" + shared) for include in compile_includes),
                      "extension csproj must compile the shared file " + shared)
    core_reference = [
        item for item in items(csproj, "ProjectReference")
        if item.attrib.get("Include", "").replace("\\", "/").endswith("TsubasaSharp.Client.Core/TsubasaSharp.Client.Core.csproj")
    ]
    checker.check(len(core_reference) == 1, "extension csproj must reference TsubasaSharp.Client.Core")
    if core_reference:
        resolved = (checker.path(EXT_DIR) / core_reference[0].attrib["Include"].replace("\\", "/")).resolve()
        checker.check(resolved.is_file(), "extension Client.Core ProjectReference path does not resolve")
    checker.check(not any("Tun.Runtime" in item.attrib.get("Include", "")
                          for item in items(csproj, "ProjectReference")),
                  "extension csproj must not reference the retired desktop TUN runtime")


def check_sources(checker: Checker) -> None:
    provider = checker.text(PROVIDER)
    for token in ("NEPacketTunnelProvider", "StartTunnel(", "StopTunnel(", "SetTunnelNetworkSettingsAsync",
                  "PacketFlow", "CancelTunnel(", "IosTunnelSession.Create(", "IosTunnelSecretStore.TryRead(",
                  "IosTunnelConfiguration.TryParse(", "IosTunnelClientRegistry.ResolveFactory(",
                  "session.StartAsync(", "session.StartForwarding(", "IosTunnelStatusDefaults.Clear()",
                  "IosTunnelStatusDefaults.Publish(", "RuntimeUnavailable", "Preserve(AllMembers = true)"):
        checker.check(token in provider, "packet tunnel provider is missing " + token)
    checker.check("AddressFamily.InterNetworkV6" in provider,
                  "packet tunnel provider must accept IPv6 relay endpoints and resolution results")

    tunnel_session = checker.text(TUNNEL_SESSION)
    for token in ("IRawIpTunnelClient", "IRawIpTunnelClientFactory", "configuration.CreatePlan(",
                  "RawIpTunnelClientOptions.FromPlan(", "factory.Create(", "client.StartAsync(",
                  "NEIPv4Settings", "NEIPv6Settings", "NEIPv4Route", "NEIPv6Route", "Mtu = NSNumber.FromInt32",
                  "plan.Ipv6BlockAddress", "ShouldForward(", "Plan.ToClientStatus(", "_localDrops",
                  "Interlocked."):
        checker.check(token in tunnel_session, "IosTunnelSession is missing " + token)
    checker.check("Process.Start" not in tunnel_session and "TunnelHost" not in tunnel_session,
                  "IosTunnelSession must not launch the desktop host process")

    device = checker.text(PACKET_DEVICE)
    for token in ("IAsyncDisposable", "NEPacketTunnelFlow", "ReadPackets(", "WritePackets("):
        checker.check(token in device, "IosPacketTunnelDevice is missing " + token)

    service = checker.text(SESSION_SERVICE)
    for token in ("NETunnelProviderManager", "NETunnelProviderSession", "LoadAllFromPreferencesAsync(",
                  "SaveToPreferencesAsync(", "LoadFromPreferencesAsync(", "StartTunnel(", "StopTunnel(",
                  "ObserveStatusDidChange", "ProviderConfigurationKey", "ExtensionBundleId", "IosTunnelSecretStore.Save(",
                  "ClientSessionConflictException", "PasswordKeyDerivation.DerivePsk(",
                  "IosTunnelStatusDefaults.TryRead(", "TunnelStatus"):
        checker.check(token in service, "IosSessionService is missing " + token)
    checker.check("Tunnel sessions are not available in this iOS build" not in service,
                  "IosSessionService must not contain the old unavailable-tunnel stub")

    composition = checker.text(APP_COMPOSITION)
    checker.check("new IosSessionService(" in composition and "session = new IosSessionService();" not in composition,
                  "AppComposition must construct IosSessionService with its dispatcher and password store")
    checker.check(
        re.search(r"new IosSessionService\(\s*action\s*=>\s*\{.*?\}\s*,\s*passwords\s*\)", composition, re.S) is not None
        and "Dispatcher.UIThread.Post(action)" in composition
        and "Dispatcher.UIThread.CheckAccess()" in composition,
        "AppComposition must pass the password store and UI dispatcher to IosSessionService")

    for relative in (PROVIDER, TUNNEL_SESSION, PACKET_DEVICE, SECRET_STORE, CONSTANTS, CONFIGURATION, CLIENT_REGISTRY):
        text = checker.text(relative)
        for forbidden in ("Process.Start(", "new Process(", "ProcessStartInfo", "TunnelHost", "SystemProxy",
                          "TunDataPlane", "RelayStreamClient", "RelayProxyTcpConnector", "DnsResolver",
                          "FakeIp", "TunDataPlaneOptions", "TsubasaSharp.Tun.Runtime"):
            checker.check(forbidden not in text, relative + " uses desktop-only host/proxy API " + forbidden)
    for relative in (PROVIDER, TUNNEL_SESSION, PACKET_DEVICE, CLIENT_REGISTRY):
        checker.check("PasswordKeyDerivation" not in checker.text(relative),
                      relative + " must consume the host-derived session key without deriving it")

    mapping = checker.text(MAPPING)
    for token in ("ClientCaptureMode.Tun", "SystemProxyEndpointRole.All", "ClientSessionHealth.Healthy",
                  "CreateConfiguration(", "CreateDisplayProfile(", "TunnelStatus = tunnelStatus",
                  "tunnelStatus?.BytesToTunnel", "tunnelStatus?.BytesFromTunnel"):
        checker.check(token in mapping, "IosTunnelSessionMapping is missing " + token)
    checker.check("Plan.Ipv6Enabled" in tunnel_session or "plan.Ipv6Enabled" in tunnel_session,
                  "tunnel settings must gate IPv6 forwarding on the local interface policy")
    constants = checker.text(CONSTANTS)
    for token in ("DefaultMtu", "DefaultTunAddr", "TunnelIpv6Address", "TunnelIpv6PrefixLength",
                  "AppGroupTunnelStatusKey", "ConfigurationSchemaVersion = 2"):
        checker.check(token in constants, "IosTunnelConstants is missing " + token)
    configuration = checker.text(CONFIGURATION)
    for token in ("tunAddr", "ipv6Enabled", "mtu", "TunnelInterfacePlanner.Create", "Carrier == 1", "UpstreamStreams"):
        checker.check(token in configuration, "IosTunnelConfiguration is missing " + token)
    checker.check("DnsServers" not in configuration,
                  "iOS tunnel configuration must not carry the retired proxy DNS pipeline")
    status_record = checker.text(STATUS_RECORD)
    for token in ("ClientTunnelStatus", "ipv4Address", "ipv6Enabled", "localDrops"):
        checker.check(token in status_record,
                      "IosTunnelStatusRecord is missing " + token)
    registry = checker.text(CLIENT_REGISTRY)
    for token in ("IRawIpTunnelClientFactory", "RegisterFactory(", "ResolveFactory(", "IosTunnelConfiguration"):
        checker.check(token in registry, "IosTunnelClientRegistry is missing " + token)


def check_tests(checker: Checker) -> None:
    tests = checker.csproj(TESTS_CSPROJ)
    links = {item.attrib.get("Include", "").replace("\\", "/") for item in items(tests, "Compile")}
    for relative in ("src/TsubasaSharp.App.Avalonia/Platforms/iOS/Shared/IosTunnelConstants.cs",
                     "src/TsubasaSharp.App.Avalonia/Platforms/iOS/Shared/IosTunnelConfiguration.cs",
                     "src/TsubasaSharp.App.Avalonia/Platforms/iOS/Shared/IosTunnelStatusRecord.cs",
                     "src/TsubasaSharp.App.Avalonia/Platforms/iOS/Extension/IosTunnelClientRegistry.cs",
                     "src/TsubasaSharp.App.Avalonia/Platforms/iOS/IosTunnelSessionMapping.cs"):
        checker.check(any(include.endswith(relative) for include in links),
                      "the iOS test project must compile " + relative + " as source")
    solution = checker.text(SOLUTION)
    checker.check("tests/TsubasaSharp.App.iOS.Tests/TsubasaSharp.App.iOS.Tests.csproj" in solution,
                  "TsubasaSharp.slnx must list the iOS test project")


def run(root: Path) -> int:
    checker = Checker(root)
    try:
        check_files(checker)
        if not checker.errors:
            identifiers = gather_identifiers(checker)
            app_csproj = checker.csproj(APP_CSPROJ)
            app_props = ios_property_group(app_csproj)
            app_id = app_props.get("ApplicationId", "")
            display_version = app_props.get("ApplicationDisplayVersion", "")
            bundle_version = app_props.get("ApplicationVersion", "")
            ios_version = app_props.get("SupportedOSPlatformVersion", "")
            check_plists_and_entitlements(checker, identifiers, app_id, display_version, bundle_version, ios_version)
            check_app_csproj(checker, app_id, display_version, bundle_version)
            check_extension_csproj(checker, ios_version or "15.0")
            check_sources(checker)
            check_tests(checker)
    except Finding as finding:
        checker.errors.append(str(finding))
    except (ET.ParseError, plistlib.InvalidFileException, KeyError, ValueError, UnicodeDecodeError) as error:
        checker.errors.append("could not parse a checked file: " + str(error))
    if checker.errors:
        print("validate_ios_tunnel: %d check(s) failed" % len(checker.errors), file=sys.stderr)
        for error in checker.errors:
            print("  ERROR: " + error, file=sys.stderr)
        return 1
    print("validate_ios_tunnel: OK (%d checks passed)" % checker.passed)
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="repository root (defaults to this checkout)")
    arguments = parser.parse_args(argv)
    root = arguments.root.resolve()
    if not root.is_dir():
        print("validate_ios_tunnel: repository root does not exist: " + str(root), file=sys.stderr)
        return 1
    return run(root)


if __name__ == "__main__":
    sys.exit(main())
