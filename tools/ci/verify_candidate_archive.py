#!/usr/bin/env python3
"""Exercise the production MSBuild candidate gate with real and adversarial archives.

Run after restoring the Host project (its build-only metadata reader is required).
No package is installed, published, or opened against hardware.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--sha256", required=True)
    parser.add_argument("--nuget-root", type=Path, default=Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages")))
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    archive = args.archive.resolve()
    if hashlib.sha256(archive.read_bytes()).hexdigest().lower() != args.sha256.lower():
        parser.error("The supplied positive archive does not match the approved SHA-256.")
    repo = Path(__file__).resolve().parents[2]
    target = repo / "src/HardwareTest.OpenTap.Host/PublishedInstrumentComponents.targets"
    manifest = "Packages/InstrumentComponents.OpenTap/package.xml"
    with zipfile.ZipFile(archive) as source:
        original = {entry.filename: source.read(entry) for entry in source.infolist()}
    if len(original) != 6 or manifest not in original:
        parser.error("Expected the real five-assembly candidate archive.")
    args.output.mkdir(parents=True, exist_ok=True)
    records = []
    with tempfile.TemporaryDirectory(prefix="ht-archive-gate-") as temporary:
        temp = Path(temporary)
        project = ET.Element("Project")
        ET.SubElement(project, "Import", Project=str(target))
        project_path = temp / "ArchiveGate.proj"
        ET.ElementTree(project).write(project_path, encoding="unicode")

        def check(name, entries, accepted, *, supplied_hash=None, change_manifest_hashes=False):
            entries = dict(entries)
            if change_manifest_hashes:
                root = ET.fromstring(entries[manifest])
                for file in root.iter():
                    if file.tag.split("}")[-1] != "File":
                        continue
                    path = file.attrib.get("Path")
                    if path in entries:
                        for child in file:
                            if child.tag.split("}")[-1] == "Hash":
                                child.text = hashlib.sha1(entries[path]).hexdigest().upper()
                entries[manifest] = ET.tostring(root)
            candidate = temp / (name + ".TapPackage")
            with zipfile.ZipFile(candidate, "w", zipfile.ZIP_DEFLATED) as output:
                for path, data in entries.items():
                    output.writestr(path, data)
            digest = hashlib.sha256(candidate.read_bytes()).hexdigest()
            command = ["dotnet", "msbuild", str(project_path), "-nologo", "-v:minimal",
                       "-t:ProvisionPublishedInstrumentComponents",
                       "-p:NuGetPackageRoot=" + str(args.nuget_root.resolve()),
                       "-p:InstrumentComponentsReleaseArchive=" + str(candidate),
                       "-p:ApprovedInstrumentComponentsArchiveSha256=" + (supplied_hash or digest),
                       "-p:ApprovedInstrumentComponentsBundleVersion=" + args.version,
                       "-p:InstrumentComponentsVersion=[" + args.version + "]"]
            result = subprocess.run(command, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
            (args.output / (name + ".log")).write_text(result.stdout)
            records.append({"case": name, "command": command, "archiveSha256": digest,
                            "expectedAccepted": accepted, "exitCode": result.returncode})
            (args.output / "receipt.json").write_text(json.dumps({"positiveSourceSha256": args.sha256, "records": records}, indent=2) + "\n")
            if (result.returncode == 0) != accepted:
                raise RuntimeError(f"Candidate gate {name}: unexpected exit {result.returncode}; see {args.output}")
            print(name + ": " + ("accepted" if accepted else "refused"), flush=True)

        check("real-candidate", original, True)
        check("wrong-outer-hash", original, False, supplied_hash="0" * 64)
        inert = {name: data if name == manifest else b"not an assembly" for name, data in original.items()}
        check("inert-payloads-with-valid-hashes", inert, False, change_manifest_hashes=True)
        renamed = original | {"InstrumentComponents.Runtime.dll": original["InstrumentComponents.dll"]}
        check("wrong-assembly-identity-with-valid-hashes", renamed, False, change_manifest_hashes=True)
        external = original["InstrumentComponents.Runtime.dll"]
        if external.count(b"System.Threading\0") != 1:
            raise RuntimeError("Dependency mutation fixture needs the actual Runtime System.Threading assembly reference.")
        external = external.replace(b"System.Threading\0", b"Vendor.BadDriver\0")
        check("external-dependency-with-valid-hashes", original | {"InstrumentComponents.Runtime.dll": external}, False, change_manifest_hashes=True)
        check("tampered-member", original | {"InstrumentComponents.Runtime.dll": original["InstrumentComponents.Runtime.dll"] + b"tamper"}, False)
        check("case-collision", original | {"instrumentcomponents.runtime.dll": original["InstrumentComponents.Runtime.dll"]}, False)
        missing = original.copy()
        del missing["InstrumentComponents.Workflows.dll"]
        check("missing-workflows", missing, False)
        root = ET.fromstring(original[manifest])
        root.set("Version", "0.0.0-alpha.0")
        check("wrong-manifest-version", original | {manifest: ET.tostring(root)}, False)


if __name__ == "__main__":
    main()
