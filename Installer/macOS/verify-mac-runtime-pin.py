#!/usr/bin/env python3
"""Restore/verify one coherent official Mac runtime build without changing the SDK."""

import argparse
import base64
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile


ROOT = Path(__file__).resolve().parents[2]
PIN = ET.parse(Path(__file__).with_name("Talavine.MacRuntimePin.targets")).getroot()
VERSION = PIN.findtext(".//TalavineMacRuntimeVersion")
COMMIT = PIN.findtext(".//TalavineMacRuntimeCommit")
FEED = PIN.findtext(".//TalavineMacRuntimeFeed")
PACKAGES = (
    "microsoft.netcore.app.runtime.maccatalyst-arm64",
    "microsoft.netcore.app.runtime.osx-arm64",
    "microsoft.netcore.app.crossgen2.osx-arm64",
    "microsoft.netcore.app.ref",
)


def verify(package_root):
    for package in PACKAGES:
        folder = package_root / package / VERSION
        nuspec = folder / (package + ".nuspec")
        repository = ET.parse(nuspec).getroot().find("{*}metadata/{*}repository")
        if repository is None or repository.get("commit") != COMMIT:
            raise RuntimeError(f"{package} {VERSION} has a different source commit; refusing same-version cache collision")
        if repository.get("url", "").rstrip("/") != "https://github.com/dotnet/dotnet":
            raise RuntimeError(f"{package} has unexpected source provenance")
        archive = folder / f"{package}.{VERSION}.nupkg"
        expected_hash = (folder / (archive.name + ".sha512")).read_text().strip()
        if base64.b64encode(hashlib.sha512(archive.read_bytes()).digest()).decode() != expected_hash:
            raise RuntimeError(f"{package} archive failed NuGet SHA-512 verification")
        # Verify the extracted payload too. A corrected archive alongside stale
        # native runtime/debugger/compiler files is not a coherent package.
        with zipfile.ZipFile(archive) as contents:
            for member in contents.infolist():
                if member.is_dir() or member.filename.startswith(("_rels/", "package/")) or member.filename == "[Content_Types].xml":
                    continue
                payload = folder / member.filename
                if hashlib.sha256(payload.read_bytes()).digest() != hashlib.sha256(contents.read(member)).digest():
                    raise RuntimeError(f"{package} extracted payload mismatch: {member.filename}")
    print(json.dumps({"version": VERSION, "sourceCommit": COMMIT, "packages": len(PACKAGES), "verified": True}))


def bootstrap(package_root):
    with tempfile.TemporaryDirectory(prefix="talavine-mac-runtime-pin-") as scratch:
        project = Path(scratch) / "RuntimePin.csproj"
        downloads = "".join(f'<PackageDownload Include="{name}" Version="[{VERSION}]" />' for name in PACKAGES)
        project.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup>' + downloads + '</ItemGroup></Project>')
        subprocess.run([str(ROOT / "scripts/dotnet11-mac.sh"), "restore", str(project), "--source", FEED,
                        "--packages", str(package_root), "--no-cache", "--verbosity", "minimal"], check=True, cwd=ROOT)


def macho_uuids(path):
    result = subprocess.run(["/usr/bin/dwarfdump", "--uuid", str(path)],
                            check=True, capture_output=True, text=True)
    identities = sorted((uuid.upper(), architecture) for uuid, architecture in
                        re.findall(r"UUID: ([0-9A-Fa-f-]+) \(([^)]+)\)", result.stdout))
    if not identities:
        raise RuntimeError(f"No Mach-O UUID found in {path}")
    return identities


def informational_version_marker(payload):
    # Serialized AssemblyInformationalVersionAttribute: custom-attribute prolog,
    # one short SerString, then zero named arguments. Derive the exact marker
    # from the verified package rather than guessing a version/commit substring.
    matches = []
    for match in re.finditer(rb"\x01\x00([\x01-\x7f])([0-9][0-9A-Za-z.+-]*\+[0-9a-f]{40})\x00\x00", payload):
        if match.group(1)[0] == len(match.group(2)) and match.group(2).endswith(COMMIT.encode("ascii")):
            matches.append(match.group(0))
    if len(matches) != 1:
        raise RuntimeError("The verified CoreLib has no unique serialized informational-version marker; processed bundle qualification is required")
    return matches[0]


def verify_bundle(package_root, bundle, debug_host_services=False, runtime_identifier="maccatalyst-arm64"):
    managed = bundle / "Contents/MonoBundle"
    catalyst = package_root / "microsoft.netcore.app.runtime.maccatalyst-arm64" / VERSION / "runtimes/maccatalyst-arm64"
    host = package_root / "microsoft.netcore.app.runtime.osx-arm64" / VERSION / "runtimes/osx-arm64"
    if runtime_identifier == "osx-arm64":
        target = host
    elif runtime_identifier == "maccatalyst-arm64":
        target = catalyst
    else:
        raise RuntimeError(f"Unsupported runtime identifier: {runtime_identifier}")
    evidence = {}

    def require_native(name, source):
        actual = managed / name
        if not actual.is_file():
            raise RuntimeError(f"Bundled {name} is missing: {actual}")
        expected_uuid = macho_uuids(source)
        actual_uuid = macho_uuids(actual)
        if expected_uuid != actual_uuid:
            raise RuntimeError(f"Bundled {name} UUID mismatch; expected {expected_uuid}, found {actual_uuid}. "
                               "The native app-head output is stale despite resolved package metadata.")
        evidence[name] = actual_uuid

    # UUID survives codesigning and symbol stripping; a whole-file native hash
    # does not. Verify the actual signed bundle, not just SDK resolution or bin/.
    require_native("libcoreclr.dylib", target / "native/libcoreclr.dylib")
    if runtime_identifier == "osx-arm64" and (managed / "libclrjit.dylib").exists():
        require_native("libclrjit.dylib", host / "native/libclrjit.dylib")
    corelib = managed / "System.Private.CoreLib.dll"
    expected_corelib = target / "lib/net11.0/System.Private.CoreLib.dll"
    expected_payload = expected_corelib.read_bytes()
    expected_hash = hashlib.sha256(expected_payload).hexdigest()
    if not corelib.is_file():
        raise RuntimeError("Bundled System.Private.CoreLib.dll is missing")
    actual_payload = corelib.read_bytes()
    actual_hash = hashlib.sha256(actual_payload).hexdigest()
    corelib_evidence = {"sha256": actual_hash, "packageSha256": expected_hash, "proof": "exact-file"}
    if actual_hash != expected_hash:
        # Composite R2R rewrites CoreLib even for untrimmed Debug, and Release
        # may also trim it. Preserve source identity through the exact retained
        # serialized informational-version attribute; never accept a loose
        # version number or an arbitrary occurrence of the commit substring.
        marker = informational_version_marker(expected_payload)
        if actual_payload.count(marker) != 1:
            raise RuntimeError("Bundled CoreLib does not retain the verified informational-version marker; processed bundle qualification is required")
        corelib_evidence["proof"] = "retained-informational-version-marker"
    evidence[corelib.name] = corelib_evidence
    diagnostics = host if (debug_host_services or runtime_identifier == "osx-arm64") else catalyst
    for name in ("libmscordbi.dylib", "libmscordaccore.dylib"):
        if debug_host_services or (managed / name).exists():
            require_native(name, diagnostics / "native" / name)
    print(json.dumps({"bundle": str(bundle), "sourceCommit": COMMIT, "runtimeIdentifier": runtime_identifier,
                      "bundleVerified": True, "debugHostServices": debug_host_services, "identities": evidence}))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--package-root",
        type=Path,
        default=ROOT / ".dotnet/runtime-packages" / ("servicing-" + COMMIT[:8]),
    )
    parser.add_argument("--bootstrap", action="store_true")
    parser.add_argument("--bundle", type=Path)
    parser.add_argument("--runtime-identifier", default="maccatalyst-arm64", choices=("maccatalyst-arm64", "osx-arm64"))
    parser.add_argument("--debug-host-services", action="store_true")
    args = parser.parse_args()
    package_root = args.package_root.expanduser().absolute()
    if args.bootstrap:
        bootstrap(package_root)
    verify(package_root)
    if args.bundle:
        verify_bundle(package_root, args.bundle.expanduser().absolute(), args.debug_host_services, args.runtime_identifier)


if __name__ == "__main__":
    main()
