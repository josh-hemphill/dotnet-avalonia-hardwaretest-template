"""Build-only approvals for a fresh GitHub-hosted release test VM.

The inputs are the CI-produced release, starter home and known sample plugin builds.
Never install these approvals on a workstation, persistent runner or deployed station.
"""
import datetime
import uuid
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys

WINDOWS = os.name == "nt"
SIGNER = "release-test-only"


def digest(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def inventory(root, stage=False):
    result = hashlib.sha256()
    paths = sorted(root.rglob("*"), key=lambda p: p.relative_to(root).as_posix().encode("utf-16-be"))
    for path in paths:
        relative = path.relative_to(root).as_posix()
        if path.is_symlink() or (WINDOWS and path.is_junction()):
            raise ValueError("Linked test input")
        if stage and relative in ("SessionLogs", "authoring/SessionLogs", ".opentap_recent_logs", "authoring/.opentap_recent_logs"):
            continue
        if stage and path.suffix == ".txt" and relative.rpartition("/")[0] in ("SessionLogs", "authoring/SessionLogs"):
            continue
        name = relative.encode()
        result.update((b"D" if path.is_dir() else b"F") + struct.pack("<i", len(name)) + name)
        if not path.is_dir():
            mode = 0 if WINDOWS else path.stat().st_mode & 0o777
            result.update(struct.pack("<qi", path.stat().st_size, 32))
            result.update(bytes.fromhex(digest(path)))
            result.update(struct.pack("<i", mode))
    return result.hexdigest()


def initial(scratch, app, archive, rid):
    suffix = ".exe" if WINDOWS else ""
    host = Path(os.environ.get("DOTNET_ROOT", ".")) / ("dotnet" + suffix)
    if not host.is_file():
        host = Path(shutil.which("dotnet"))
    first = dict(releaseSha256=digest(archive), runtimeIdentifier=rid, signer=SIGNER,
                 toolSha256=digest(app / "authoring" / ("HardwareTest.Authoring" + suffix)),
                 runtimeSha256=digest(app / "tap.dll"), buildHostSha256=digest(host),
                 stageSha256=inventory(app, True), homeSha256=hashlib.sha256().hexdigest())
    return dict(schemaVersion=1, stationId="release-check", stationMode="production",
                installationDirectory=str(scratch / "uninstalled"), backend="fixture",
                modulePath=str(scratch / "uninstalled" / "unused.dll"), moduleSha256="0" * 64,
                approvedSigners=[SIGNER], releasePins=[], offlineBundlePins=[],
                packagePins=[], authoringPins=[first])


def extend(policy, action, directory):
    if action == "home":
        if not directory.is_dir():
            raise ValueError("Missing isolated home")
        value = inventory(directory)
        if all(pin["homeSha256"] != value for pin in policy["authoringPins"]):
            policy["authoringPins"].append(dict(policy["authoringPins"][0], homeSha256=value))
        return
    name = {"example": "HardwareTest Advanced Fixture", "product": "Contoso.Stations.Measurement.Plugin"}[action]
    version = "0.2.0"
    package = directory / (name.replace(" ", ".") + "." + version + ".TapPackage")
    if not package.is_file() or package.is_symlink():
        raise ValueError(f"Missing expected fixture build {package.name}")
    policy["packagePins"].append(dict(name=name, version=version, sha256=digest(package), signer=SIGNER))


def secure_windows(path):
    def acl(*args):
        subprocess.run(["icacls.exe", str(path), *args], check=True)
    # New files must start with only the trusted directory grants. With no
    # inheritable entries Windows can supply an explicit creator grant instead.
    rights = "(OI)(CI)F" if path.is_dir() else "F"
    acl("/inheritance:r", "/grant:r", "*S-1-5-18:" + rights, "*S-1-5-32-544:" + rights)
    acl("/setowner", "*S-1-5-32-544")


def approve_station(policy, installation):
    receipt = installation / "station-receipt.json"
    info = json.loads(receipt.read_bytes())
    release = policy["authoringPins"][0]
    if (info["releaseSha256"].lower() != release["releaseSha256"].lower()
            or info["rid"] != release["runtimeIdentifier"]):
        raise ValueError("Installed fixture does not match the test release")
    module = installation / "app" / "HardwareTest.dll"
    policy.update(installationDirectory=str(installation), modulePath=str(module), moduleSha256=digest(module),
                  releasePins=[dict(receiptSha256=digest(receipt), releaseSha256=info["releaseSha256"],
                                    runtimeIdentifier=info["rid"], signer=SIGNER)])


def write_protected(target, saved):
    if WINDOWS:
        target.write_bytes(saved.read_bytes())
        secure_windows(target)
    else:
        subprocess.run(["sudo", "install", "-o", "root", "-g", "root", "-m", "0644", str(saved), str(target)], check=True)


def secure_installation(source):
    # The signing loader requires every parent to be protected, including the volume root.
    # A hosted runner's writable temp directory cannot meet that contract.
    destination = Path(source.anchor) / ("HardwareTest-Release-" + uuid.uuid4().hex)
    if WINDOWS:
        destination.mkdir()
        subprocess.run(["icacls.exe", str(destination), "/inheritance:r", "/grant:r",
                        "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F"], check=True)
        shutil.copytree(source, destination / "station", symlinks=True)
        subprocess.run(["icacls.exe", str(destination), "/setowner", "*S-1-5-32-544", "/T", "/L", "/Q"], check=True)
    else:
        subprocess.run(["sudo", "mkdir", "-m", "0755", str(destination)], check=True)
        # Preserve the runner's writable station data for the negative transcript check.
        station = destination / "station"
        subprocess.run(["sudo", "mkdir", "-m", "0755", str(station)], check=True)
        for entry in source.iterdir():
            preserve = "mode,ownership" if entry.name == "data" else "mode"
            subprocess.run(["sudo", "cp", "-RP", "--preserve=" + preserve, "--", str(entry), str(station)], check=True)
    return destination / "station"


def evidence_for(installation, policy):
    now = datetime.datetime.now(datetime.timezone.utc)
    suffix = ".exe" if WINDOWS else ""
    app = installation / "app"
    return dict(schemaVersion=1, generation=1, stationId=policy["stationId"], releaseId="ci",
                installationPath=str(installation), revoked=False,
                validAfterUtc=(now - datetime.timedelta(minutes=1)).isoformat(),
                validUntilUtc=(now + datetime.timedelta(hours=1)).isoformat(),
                operatorSha256=digest(app / ("HardwareTest" + suffix)),
                workerSha256=digest(app / ("HardwareTest.OpenTap.Worker" + suffix)))


def main():
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("RELEASE_FIXTURE_RUNNER_KIND") != "github-hosted":
        raise RuntimeError("Only a disposable hosted runner can provision a release test fixture")
    scratch = Path(sys.argv[1]).resolve(strict=True)
    action = sys.argv[2]
    folder = Path(os.environ["ProgramData"]) / "HardwareTest" if WINDOWS else Path("/etc/hardwaretest")
    target = folder / "policy.json"
    saved = scratch / "fixture-approval.json"
    if action == "start":
        app, archive, rid = sys.argv[3:]
        policy = initial(scratch, Path(app), Path(archive), rid)
        if WINDOWS:
            folder.mkdir()
            secure_windows(folder)
        else:
            subprocess.run(["sudo", "mkdir", "-m", "0755", str(folder)], check=True)
    else:
        if folder.is_symlink() or target.is_symlink() or digest(target) != digest(saved):
            raise RuntimeError("Fixture changed during release verification")
        if action == "finish":
            evidence = folder / "release-evidence.json"
            if evidence.exists():
                if WINDOWS:
                    evidence.unlink()
                else:
                    subprocess.run(["sudo", "unlink", str(evidence)], check=True)
            if WINDOWS:
                target.unlink()
                folder.rmdir()
            else:
                subprocess.run(["sudo", "unlink", str(target)], check=True)
                subprocess.run(["sudo", "rmdir", str(folder)], check=True)
            return
        existing = json.loads(saved.read_bytes())
        policy = existing.get("packages", existing)
        if action == "station":
            installed = Path(sys.argv[3]).resolve(strict=True)
            installed = secure_installation(installed)
            if WINDOWS:
                # Follow the documented installer step before smoke starts the AppContainer.
                provision = Path(__file__).resolve().parents[1] / "Provision-ReportWorker.ps1"
                subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-File", str(provision),
                                "-ApplicationDirectory", str(installed / "app")], check=True)
            approve_station(policy, installed)
            (scratch / "fixture-station.txt").write_text(str(installed), encoding="utf-8")
        else:
            extend(policy, action, Path(sys.argv[3]))
    payload = dict(schemaVersion=1, generation=1, stationId=policy["stationId"], mode="isolated-nonproduction",
                       installationPath=policy["installationDirectory"], packages=policy)
    if policy["releasePins"]:
        evidence = folder / "release-evidence.json"
        copy = scratch / "fixture-evidence.json"
        if action == "station":
            copy.write_text(json.dumps(evidence_for(installed, policy)), encoding="utf-8")
            write_protected(evidence, copy)
        payload.update(releaseEvidencePath=str(evidence), releaseEvidenceSha256=digest(copy),
                       signing=dict(backend="Disabled"))
    saved.write_text(json.dumps(payload), encoding="utf-8")
    write_protected(target, saved)


if __name__ == "__main__":
    main()
