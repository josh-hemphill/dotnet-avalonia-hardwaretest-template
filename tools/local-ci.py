#!/usr/bin/env python3
"""Run HardwareTest CI suites locally inside an OCI container or dedicated Windows KVM container.

Examples:
    python3 tools/local-ci.py --list
    python3 tools/local-ci.py pr
    python3 tools/local-ci.py host
    python3 tools/local-ci.py quality
    python3 tools/local-ci.py publish
    python3 tools/local-ci.py shell
    python3 tools/local-ci.py win-up
    python3 tools/local-ci.py --target windows windows
    python3 tools/local-ci.py --target windows windows-authoring --authoring-group workflows
    python3 tools/local-ci.py win-down
"""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import sys

DEFAULT_IMAGE = "localhost/hardwaretest-ci:latest"
DEFAULT_CACHE_VOLUME = "hardwaretest-ci-cache"
DEFAULT_WINDOWS_IMAGE = "ghcr.io/dockur/windows:latest"
DEFAULT_WINDOWS_CONTAINER = "hardwaretest-ci-windows"
DEFAULT_WINDOWS_VOLUME = "hardwaretest-ci-windows-storage"
# Dedicated ports isolated from WinApps (8006/3389) and instrument-components (2222/8007/3390).
DEFAULT_WINDOWS_SSH_PORT = 2223
DEFAULT_WINDOWS_WEB_PORT = 8008
DEFAULT_WINDOWS_RDP_PORT = 3391
DEFAULT_WINDOWS_USER = "Docker"

REPO_ROOT = Path(__file__).resolve().parent.parent
CONTAINERFILE = REPO_ROOT / "Containerfile.ci"
WINDOWS_OEM_DIR = REPO_ROOT / "containers" / "ci" / "windows" / "oem"
WINDOWS_RUN_SCRIPT = REPO_ROOT / "containers" / "ci" / "windows" / "run-suite.ps1"

WINDOWS_SUITES = {
    "windows",
    "windows-e2e",
    "windows-ui",
    "windows-authoring",
    "publish",
    "report-worker",
    "release",
    "native-windows",
    "all",
    "shell",
}

AUTHORING_GROUPS = ("all", "build", "library", "workflows", "other")

SUITE_DESCRIPTIONS: dict[str, str] = {
    "pr": "All 4 Linux PR suites (host + native-linux, ui, vm, quality) matching staging PR CI",
    "linux": "Alias for 'pr': full Linux ci.yml matrix (host, ui, vm, quality)",
    "host": "Linux host suite: Authoring.Tests + native/worker-supervisor Linux checks",
    "ui": "Linux UI suite: Authoring.UI.Tests + advisory E2E smoke",
    "vm": "Linux VM suite: ViewModels.Tests, core host Tests, Architecture.Tests",
    "quality": "Linux quality suite: format, audit, coverage, tools/ci tests, local-ci tests",
    "publish": "Publish and verify self-contained binaries (linux-x64 or --target windows win-x64)",
    "report-worker": "PDF report worker verification and filtered report tests",
    "release": "Full publish + release bundle verification (linux-x64 or --target windows win-x64)",
    "native-linux": "Disconnected native Linux worker-supervisor unit tests and checks",
    "windows": "(--target windows) Windows core build, VM, core host, architecture, and native-windows checks",
    "windows-e2e": "(--target windows) Blocking Windows E2E test suite",
    "windows-ui": "(--target windows) Windows Authoring UI test suite",
    "windows-authoring": "(--target windows) Windows Authoring host shards (use --authoring-group)",
    "native-windows": "(--target windows) Native Windows MSVC worker-supervisor checks",
    "all": "All suites for the selected target (linux: pr + publish + report-worker; windows: full Windows matrix)",
    "shell": "Open an interactive shell inside the Linux OCI container or Windows VM",
}

LINUX_ONLY_SUITES = {"pr", "linux", "host", "ui", "vm", "quality", "native-linux"}
WINDOWS_ONLY_SUITES = {"windows", "windows-e2e", "windows-ui", "windows-authoring", "native-windows"}


def detect_engine(preferred: str | None = None) -> tuple[str, bool]:
    """Return (executable_name, is_podman)."""
    candidate = preferred or os.environ.get("CONTAINER_ENGINE")
    if candidate:
        path = shutil.which(candidate)
        if not path:
            raise SystemExit(f"Container engine '{candidate}' was not found on PATH.")
        return candidate, _is_podman(candidate)

    for name in ("podman", "docker"):
        if shutil.which(name):
            return name, _is_podman(name)
    raise SystemExit(
        "Neither 'podman' nor 'docker' was found on PATH. Install one or set CONTAINER_ENGINE."
    )


def _is_podman(executable: str) -> bool:
    if Path(executable).name == "podman":
        return True
    try:
        out = subprocess.check_output(
            [executable, "--version"], text=True, stderr=subprocess.STDOUT
        )
    except (OSError, subprocess.CalledProcessError):
        return False
    return "podman" in out.lower()


def image_exists(engine: str, image: str) -> bool:
    result = subprocess.run(
        [engine, "image", "inspect", image],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    return result.returncode == 0


def build_image(engine: str, image: str, no_cache: bool = False) -> None:
    cmd = [
        engine,
        "build",
        "-f",
        str(CONTAINERFILE),
        "-t",
        image,
    ]
    if no_cache:
        cmd.append("--no-cache")
    cmd.append(str(REPO_ROOT))
    print(f"+ {shlex.join(cmd)}", flush=True)
    subprocess.run(cmd, check=True)


def ensure_cache_volume(engine: str, volume: str) -> None:
    inspect = subprocess.run(
        [engine, "volume", "inspect", volume],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    if inspect.returncode != 0:
        subprocess.run([engine, "volume", "create", volume], check=True)


def detect_worktree_git_common_dir(repo_root: Path) -> Path | None:
    """If repo_root is a git worktree, return the parent .git common dir to mount."""
    dot_git = repo_root / ".git"
    if not dot_git.is_file():
        return None
    content = dot_git.read_text(encoding="utf-8").strip()
    if not content.startswith("gitdir:"):
        return None
    gitdir_raw = content.split(":", 1)[1].strip()
    gitdir = Path(gitdir_raw)
    if not gitdir.is_absolute():
        gitdir = (repo_root / gitdir).resolve()
    else:
        gitdir = gitdir.resolve()
    commondir_file = gitdir / "commondir"
    if commondir_file.is_file():
        common = (gitdir / commondir_file.read_text(encoding="utf-8").strip()).resolve()
        if common.is_dir():
            return common
    if gitdir.parent.name == "worktrees" and gitdir.parent.parent.is_dir():
        return gitdir.parent.parent.resolve()
    return gitdir if gitdir.is_dir() else None


def build_run_command(
    *,
    engine: str,
    is_podman: bool,
    image: str,
    cache_volume: str,
    repo_root: Path,
    command: list[str],
    interactive: bool = False,
    extra_env: dict[str, str] | None = None,
) -> list[str]:
    cmd = [engine, "run", "--rm"]
    if interactive:
        cmd.extend(["-it"])
    if is_podman:
        cmd.extend(["--userns=keep-id", "--security-opt", "label=disable"])
        if hasattr(os, "getuid"):
            cmd.extend(["--user", f"{os.getuid()}:{os.getgid()}"])
    else:
        if hasattr(os, "getuid"):
            cmd.extend(["--user", f"{os.getuid()}:{os.getgid()}"])

    cmd.extend(["-v", f"{repo_root.resolve()}:/src"])
    cmd.extend(["-v", f"{cache_volume}:/cache"])
    worktree_common = detect_worktree_git_common_dir(repo_root)
    if worktree_common is not None:
        cmd.extend(["-v", f"{worktree_common}:{worktree_common}:ro"])

    env_map = {
        "CI": "true",
        "CI_RID": "linux-x64",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
        "DOTNET_NOLOGO": "1",
        "NUGET_PACKAGES": "/cache/nuget",
        "PNPM_HOME": "/cache/pnpm-home",
        "npm_config_store_dir": "/cache/pnpm-store",
        "RUNNER_TEMP": "/tmp/local-ci",
        "HOME": "/tmp/local-ci-home",
    }
    if extra_env:
        env_map.update(extra_env)
    for key, value in env_map.items():
        cmd.extend(["-e", f"{key}={value}"])

    cmd.extend(["-w", "/src", image])
    cmd.extend(command)
    return cmd


def build_windows_up_command(
    *,
    engine: str,
    is_podman: bool,
    image: str,
    container_name: str,
    storage_volume: str,
    repo_root: Path,
    oem_dir: Path,
    version: str = "11",
    ram_size: str = "8G",
    cpu_cores: str = "4",
    disk_size: str = "64G",
    ssh_port: int = DEFAULT_WINDOWS_SSH_PORT,
    web_port: int = DEFAULT_WINDOWS_WEB_PORT,
    rdp_port: int = DEFAULT_WINDOWS_RDP_PORT,
) -> list[str]:
    """Build command to launch a dedicated HardwareTest ghcr.io/dockur/windows KVM container."""
    cmd = [
        engine,
        "run",
        "-d",
        "--name",
        container_name,
        "--device=/dev/kvm",
        "--cap-add=NET_ADMIN",
        "-p",
        f"127.0.0.1:{ssh_port}:22",
        "-p",
        f"127.0.0.1:{web_port}:8006",
        "-p",
        f"127.0.0.1:{rdp_port}:3389/tcp",
        "-p",
        f"127.0.0.1:{rdp_port}:3389/udp",
        "-e",
        f"VERSION={version}",
        "-e",
        f"RAM_SIZE={ram_size}",
        "-e",
        f"CPU_CORES={cpu_cores}",
        "-e",
        f"DISK_SIZE={disk_size}",
        "-e",
        "USER_PORTS=22",  # Rootless engines forward only RDP to Windows unless SSH is named here.
        "-v",
        f"{storage_volume}:/storage",
        "-v",
        f"{repo_root.resolve()}:/data:ro",
        "-v",
        f"{oem_dir.resolve()}:/oem:ro",
    ]
    if is_podman:
        cmd.extend(["--security-opt", "label=disable"])
    cmd.append(image)
    return cmd


def build_windows_ssh_command(
    *,
    suite: str,
    host: str = "127.0.0.1",
    port: int = DEFAULT_WINDOWS_SSH_PORT,
    user: str = DEFAULT_WINDOWS_USER,
    authoring_group: str = "all",
    profile: str = "full",
    ssh_identity: Path | None = None,
) -> list[str]:
    """Build SSH command targeting the dedicated HardwareTest dockur/windows container VM."""
    cmd = [
        "ssh",
        "-p",
        str(port),
        "-o",
        "StrictHostKeyChecking=no",
        "-o",
        "UserKnownHostsFile=/dev/null",
    ]
    if ssh_identity is not None:
        cmd.extend(["-i", str(ssh_identity)])
    target = f"{user}@{host}"
    if suite == "shell":
        cmd.append(target)
        return cmd

    ps_args = [
        "powershell.exe",
        "-NoProfile",
        "-ExecutionPolicy",
        "Bypass",
        "-File",
        r"\\host.lan\Data\containers\ci\windows\run-suite.ps1",
        "-Suite",
        suite,
        "-AuthoringGroup",
        authoring_group,
        "-Profile",
        profile,
    ]
    cmd.extend([target, " ".join(ps_args)])
    return cmd


def stage_windows_oem(pubkey: Path | None) -> Path:
    """Create a staged OEM directory combining repo scripts and optional SSH pubkey."""
    stage = Path.home() / ".cache" / "hardwaretest-local-ci" / "windows-oem"
    if stage.exists():
        shutil.rmtree(stage)
    shutil.copytree(WINDOWS_OEM_DIR, stage)

    resolved_key = pubkey
    if resolved_key is None:
        for candidate in (
            Path.home() / ".ssh" / "id_ed25519.pub",
            Path.home() / ".ssh" / "id_rsa.pub",
        ):
            if candidate.is_file():
                resolved_key = candidate
                break
    if resolved_key is not None and resolved_key.is_file():
        shutil.copy2(resolved_key, stage / "authorized_keys")
    return stage


def suite_script(suite: str, *, profile: str = "full") -> str:
    """Return the bash script executed inside the Linux OCI CI container."""
    prefix = """set -euo pipefail
mkdir -p "$HOME" "$NUGET_PACKAGES" "$PNPM_HOME" "$npm_config_store_dir" "$RUNNER_TEMP"
git config --global --add safe.directory '*'
pnpm install --frozen-lockfile --store-dir "$npm_config_store_dir"
"""

    native_linux = """
echo "==> Native Linux worker-supervisor checks"
python3 -B -m unittest discover -s native/worker-supervisor/tests -p 'test_*.py'
python3 native/worker-supervisor/check_linux.py --output artifacts/native-child-tests
"""

    host_steps = f"""
echo "==> Build Authoring host (linux-x64)"
pnpm exec node tools/ci/main.ts build --rid linux-x64 --skip-provisioning-check --host-part authoring
{native_linux}
echo "==> Test Authoring host (profile={profile})"
pnpm exec node tools/ci/main.ts test:host --rid linux-x64 --host-part authoring --profile {profile}
"""

    ui_steps = """
echo "==> Build and run Linux UI suite"
pnpm exec node tools/ci/main.ts build --rid linux-x64 --skip-provisioning-check
pnpm exec node tools/ci/main.ts test:authoring-ui --rid linux-x64
pnpm exec node tools/ci/main.ts test:e2e --rid linux-x64 --advisory-e2e
"""

    vm_steps = """
echo "==> Build and run Linux VM + core host + architecture suite"
pnpm exec node tools/ci/main.ts build --rid linux-x64 --skip-provisioning-check
pnpm exec node tools/ci/main.ts test:vm --rid linux-x64
pnpm exec node tools/ci/main.ts test:host --rid linux-x64 --host-part core
pnpm exec node tools/ci/main.ts test:arch --rid linux-x64
"""

    quality_steps = """
echo "==> Build with provisioning check and run Linux quality suite"
pnpm exec node tools/ci/main.ts build --rid linux-x64
pnpm exec node tools/ci/main.ts format
pnpm exec node tools/ci/main.ts audit
pnpm exec node tools/ci/main.ts coverage --rid linux-x64
pnpm --dir tools/ci test
python3 tools/test-local-ci.py
"""

    publish_steps = """
echo "==> Publish and verify linux-x64"
pnpm exec node tools/ci/main.ts publish --rid linux-x64
pnpm exec node tools/ci/main.ts verify --rid linux-x64
"""

    report_worker_steps = """
echo "==> Build and verify PDF report worker (linux-x64)"
dotnet build tests/HardwareTest.Tests/HardwareTest.Tests.csproj -c Release -r linux-x64
dotnet build tests/HardwareTest.ViewModels.Tests/HardwareTest.ViewModels.Tests.csproj -c Release -r linux-x64
dotnet build tests/HardwareTest.Architecture.Tests/HardwareTest.Architecture.Tests.csproj -c Release -r linux-x64
pnpm exec node tools/ci/release.ts verify-pdf-worker linux-x64
results="artifacts/test-results/linux-x64"
mkdir -p "$results"
dotnet test tests/HardwareTest.Tests/HardwareTest.Tests.csproj -c Release -r linux-x64 --no-build --no-restore \
  --filter 'FullyQualifiedName~ReportWorker|FullyQualifiedName~AdvancedProcedure' \
  --logger 'trx;LogFileName=HardwareTest.Tests.trx' --results-directory "$results"
dotnet test tests/HardwareTest.ViewModels.Tests/HardwareTest.ViewModels.Tests.csproj -c Release -r linux-x64 --no-build --no-restore \
  --filter 'FullyQualifiedName~ReportActionTests|FullyQualifiedName~ReportPrintCancellationTests|FullyQualifiedName~PdfPrintRendererTests|FullyQualifiedName~WindowsReportPrintingTests|FullyQualifiedName~PdfViewerLauncherTests|FullyQualifiedName~LpReportPrintServiceTests' \
  --logger 'trx;LogFileName=HardwareTest.ViewModels.Tests.trx' --results-directory "$results"
dotnet test tests/HardwareTest.Architecture.Tests/HardwareTest.Architecture.Tests.csproj -c Release -r linux-x64 --no-build --no-restore \
  --logger 'trx;LogFileName=HardwareTest.Architecture.Tests.trx' --results-directory "$results"
"""

    release_steps = """
echo "==> Publish and bundle linux-x64 release archive"
pnpm exec node tools/ci/main.ts publish --rid linux-x64
pnpm exec node tools/ci/release.ts bundle linux-x64 artifacts/release-native ""
"""

    if suite in {"pr", "linux"}:
        return prefix + quality_steps + vm_steps + ui_steps + host_steps
    if suite == "host":
        return prefix + host_steps
    if suite == "ui":
        return prefix + ui_steps
    if suite == "vm":
        return prefix + vm_steps
    if suite == "quality":
        return prefix + quality_steps
    if suite == "publish":
        return prefix + publish_steps
    if suite == "report-worker":
        return prefix + report_worker_steps
    if suite == "release":
        return prefix + release_steps
    if suite == "native-linux":
        return prefix + native_linux
    if suite == "all":
        return prefix + quality_steps + vm_steps + ui_steps + host_steps + publish_steps + report_worker_steps

    raise ValueError(f"Unknown Linux suite: {suite}")


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Run HardwareTest CI suites locally inside an OCI container or dedicated Windows KVM VM.",
    )
    parser.add_argument(
        "suite",
        nargs="?",
        choices=[
            "build-image",
            "clean-cache",
            "win-up",
            "win-down",
            "win-status",
            *SUITE_DESCRIPTIONS.keys(),
        ],
        help="Suite or action to run (use --list to inspect all suites).",
    )
    parser.add_argument(
        "--list",
        action="store_true",
        help="List all available suites and exit.",
    )
    parser.add_argument(
        "--target",
        choices=["linux", "windows"],
        default="linux",
        help="Execution target: Linux OCI container (default) or dedicated dockur/windows VM over SSH.",
    )
    parser.add_argument(
        "--engine",
        default=None,
        help="Container engine to use (podman or docker; auto-detected by default).",
    )
    parser.add_argument(
        "--image",
        default=os.environ.get("LOCAL_CI_IMAGE", DEFAULT_IMAGE),
        help=f"Linux OCI image tag (default: {DEFAULT_IMAGE}).",
    )
    parser.add_argument(
        "--cache-volume",
        default=os.environ.get("LOCAL_CI_CACHE_VOLUME", DEFAULT_CACHE_VOLUME),
        help=f"Persistent Linux cache volume name (default: {DEFAULT_CACHE_VOLUME}).",
    )
    parser.add_argument(
        "--profile",
        choices=["full", "fast"],
        default="full",
        help="Authoring host test profile (default: full).",
    )
    parser.add_argument(
        "--authoring-group",
        choices=list(AUTHORING_GROUPS),
        default="all",
        help="Authoring shard group for --target windows windows-authoring (default: all).",
    )
    parser.add_argument(
        "--rebuild",
        action="store_true",
        help="Rebuild the Linux OCI image before running.",
    )
    parser.add_argument(
        "--no-cache",
        action="store_true",
        help="Pass --no-cache when building the Linux OCI image.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Print the generated container/SSH command and script without executing.",
    )
    parser.add_argument(
        "--win-image",
        default=os.environ.get("LOCAL_CI_WINDOWS_IMAGE", DEFAULT_WINDOWS_IMAGE),
        help=f"Windows KVM container image for win-up (default: {DEFAULT_WINDOWS_IMAGE}).",
    )
    parser.add_argument(
        "--win-container",
        default=os.environ.get("LOCAL_CI_WINDOWS_CONTAINER", DEFAULT_WINDOWS_CONTAINER),
        help=f"Dedicated Windows container name (default: {DEFAULT_WINDOWS_CONTAINER}).",
    )
    parser.add_argument(
        "--win-volume",
        default=os.environ.get("LOCAL_CI_WINDOWS_VOLUME", DEFAULT_WINDOWS_VOLUME),
        help=f"Dedicated Windows VM storage volume (default: {DEFAULT_WINDOWS_VOLUME}).",
    )
    parser.add_argument(
        "--win-host",
        default=os.environ.get("LOCAL_CI_WINDOWS_HOST", "127.0.0.1"),
        help="SSH host for --target windows (default: 127.0.0.1).",
    )
    parser.add_argument(
        "--win-port",
        type=int,
        default=int(os.environ.get("LOCAL_CI_WINDOWS_PORT", str(DEFAULT_WINDOWS_SSH_PORT))),
        help=f"SSH port for --target windows (default: {DEFAULT_WINDOWS_SSH_PORT}).",
    )
    parser.add_argument(
        "--win-web-port",
        type=int,
        default=int(os.environ.get("LOCAL_CI_WINDOWS_WEB_PORT", str(DEFAULT_WINDOWS_WEB_PORT))),
        help=f"Web viewer port for win-up (default: {DEFAULT_WINDOWS_WEB_PORT}).",
    )
    parser.add_argument(
        "--win-rdp-port",
        type=int,
        default=int(os.environ.get("LOCAL_CI_WINDOWS_RDP_PORT", str(DEFAULT_WINDOWS_RDP_PORT))),
        help=f"RDP port for win-up (default: {DEFAULT_WINDOWS_RDP_PORT}).",
    )
    parser.add_argument(
        "--win-user",
        default=os.environ.get("LOCAL_CI_WINDOWS_USER", DEFAULT_WINDOWS_USER),
        help=f"SSH user for --target windows (default: {DEFAULT_WINDOWS_USER}).",
    )
    parser.add_argument(
        "--win-version",
        default=os.environ.get("LOCAL_CI_WINDOWS_VERSION", "11"),
        help="Windows version passed to dockur/windows (default: 11).",
    )
    parser.add_argument(
        "--win-ram",
        default=os.environ.get("LOCAL_CI_WINDOWS_RAM", "8G"),
        help="RAM size for win-up (default: 8G).",
    )
    parser.add_argument(
        "--win-cpus",
        default=os.environ.get("LOCAL_CI_WINDOWS_CPUS", "4"),
        help="CPU cores for win-up (default: 4).",
    )
    parser.add_argument(
        "--win-disk",
        default=os.environ.get("LOCAL_CI_WINDOWS_DISK", "64G"),
        help="Disk size for win-up (default: 64G).",
    )
    parser.add_argument(
        "--ssh-pubkey",
        type=Path,
        default=None,
        help="SSH public key file staged into Windows /oem/authorized_keys during win-up.",
    )
    parser.add_argument(
        "--ssh-identity",
        type=Path,
        default=None,
        help="SSH private key file for --target windows.",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    if args.list or not args.suite:
        print("Available suites:")
        for name, desc in SUITE_DESCRIPTIONS.items():
            print(f"  {name:18s} {desc}")
        print("\nMaintenance & VM actions:")
        print("  build-image        Build or rebuild the Linux OCI CI image from Containerfile.ci")
        print("  clean-cache        Delete the persistent Linux cache volume")
        print("  win-up             Start the dedicated HardwareTest dockur/windows KVM container")
        print("  win-status         Inspect the dedicated HardwareTest Windows container status")
        print("  win-down           Stop and remove the dedicated Windows container (keeps storage volume)")
        return 0

    if args.suite in {"win-up", "win-down", "win-status"}:
        engine, is_podman = detect_engine(args.engine)
        if args.suite == "win-down":
            cmd = [engine, "rm", "-f", args.win_container]
            print(f"+ {shlex.join(cmd)}", flush=True)
            if not args.dry_run:
                subprocess.run(cmd, check=False)
            return 0
        if args.suite == "win-status":
            cmd = [
                engine,
                "ps",
                "-a",
                "--filter",
                f"name=^{args.win_container}$",
            ]
            print(f"+ {shlex.join(cmd)}", flush=True)
            if not args.dry_run:
                subprocess.run(cmd, check=False)
            return 0
        oem_dir = stage_windows_oem(args.ssh_pubkey) if not args.dry_run else WINDOWS_OEM_DIR
        cmd = build_windows_up_command(
            engine=engine,
            is_podman=is_podman,
            image=args.win_image,
            container_name=args.win_container,
            storage_volume=args.win_volume,
            repo_root=REPO_ROOT,
            oem_dir=oem_dir,
            version=args.win_version,
            ram_size=args.win_ram,
            cpu_cores=args.win_cpus,
            disk_size=args.win_disk,
            ssh_port=args.win_port,
            web_port=args.win_web_port,
            rdp_port=args.win_rdp_port,
        )
        print(f"+ {shlex.join(cmd)}", flush=True)
        if args.dry_run:
            return 0
        ensure_cache_volume(engine, args.win_volume)
        subprocess.run(cmd, check=True)
        print(
            f"Started {args.win_container}. Web console: http://127.0.0.1:{args.win_web_port} "
            f"| RDP: 127.0.0.1:{args.win_rdp_port} | SSH: {args.win_user}@127.0.0.1:{args.win_port}"
        )
        return 0

    if args.target == "windows":
        if args.suite not in WINDOWS_SUITES:
            raise SystemExit(
                f"Suite '{args.suite}' is not supported with --target windows. "
                f"Supported: {', '.join(sorted(WINDOWS_SUITES))}"
            )
        ssh_cmd = build_windows_ssh_command(
            suite=args.suite,
            host=args.win_host,
            port=args.win_port,
            user=args.win_user,
            authoring_group=args.authoring_group,
            profile=args.profile,
            ssh_identity=args.ssh_identity,
        )
        print(f"+ {shlex.join(ssh_cmd)}", flush=True)
        if args.dry_run:
            return 0
        return subprocess.run(ssh_cmd).returncode

    if args.suite in WINDOWS_ONLY_SUITES:
        raise SystemExit(
            f"Suite '{args.suite}' requires --target windows."
        )

    engine, is_podman = detect_engine(args.engine)

    if args.suite == "clean-cache":
        cmd = [engine, "volume", "rm", "-f", args.cache_volume]
        print(f"+ {shlex.join(cmd)}", flush=True)
        if not args.dry_run:
            subprocess.run(cmd, check=True)
        return 0

    if args.suite == "build-image":
        if args.dry_run:
            print(f"Would build {args.image} from {CONTAINERFILE} using {engine}")
            return 0
        build_image(engine, args.image, no_cache=args.no_cache)
        return 0

    if not args.dry_run:
        if args.rebuild or not image_exists(engine, args.image):
            build_image(engine, args.image, no_cache=args.no_cache)
        ensure_cache_volume(engine, args.cache_volume)

    if args.suite == "shell":
        run_cmd = build_run_command(
            engine=engine,
            is_podman=is_podman,
            image=args.image,
            cache_volume=args.cache_volume,
            repo_root=REPO_ROOT,
            command=["/bin/bash"],
            interactive=True,
        )
        print(f"+ {shlex.join(run_cmd)}", flush=True)
        if args.dry_run:
            return 0
        return subprocess.run(run_cmd).returncode

    script = suite_script(args.suite, profile=args.profile)
    run_cmd = build_run_command(
        engine=engine,
        is_podman=is_podman,
        image=args.image,
        cache_volume=args.cache_volume,
        repo_root=REPO_ROOT,
        command=["/bin/bash", "-lc", script],
        interactive=False,
    )
    if args.dry_run:
        print(f"+ {shlex.join(run_cmd[:-1])} <script>")
        print(script)
        return 0

    print(f"+ Running suite '{args.suite}' in {args.image} ({engine})", flush=True)
    return subprocess.run(run_cmd).returncode


if __name__ == "__main__":
    raise SystemExit(main())
