"""Unit tests for tools/local-ci.py and PR CI tiering invariants."""

from __future__ import annotations

import importlib.util
import os
from pathlib import Path
import tempfile
import unittest

REPO_ROOT = Path(__file__).resolve().parent.parent
LOCAL_CI_PATH = REPO_ROOT / "tools" / "local-ci.py"


def load_local_ci():
    spec = importlib.util.spec_from_file_location("local_ci", LOCAL_CI_PATH)
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(module)
    return module


class LocalCiTests(unittest.TestCase):
    def setUp(self):
        self.mod = load_local_ci()

    def test_containerfile_exists_and_includes_ci_dependencies(self):
        text = self.mod.CONTAINERFILE.read_text(encoding="utf-8")
        for expected in [
            "FROM mcr.microsoft.com/dotnet/sdk@",
            "gcc",
            "libc6-dev",
            "libssl-dev",
            "python3",
            "pnpm",
            "package.json",
        ]:
            self.assertIn(expected, text)

    def test_all_linux_suites_generate_nonempty_bash_scripts(self):
        for suite in self.mod.SUITE_DESCRIPTIONS:
            if suite == "shell" or suite in self.mod.WINDOWS_ONLY_SUITES:
                continue
            script = self.mod.suite_script(suite)
            self.assertIn("set -euo pipefail", script)
            self.assertGreater(len(script.strip().splitlines()), 3)

    def test_build_run_command_for_podman_and_docker(self):
        podman_cmd = self.mod.build_run_command(
            engine="podman",
            is_podman=True,
            image="localhost/hardwaretest-ci:latest",
            cache_volume="hardwaretest-ci-cache",
            repo_root=REPO_ROOT,
            command=["/bin/bash", "-lc", "echo hi"],
        )
        self.assertIn("--userns=keep-id", podman_cmd)
        self.assertIn("label=disable", podman_cmd)
        if hasattr(os, "getuid"):
            self.assertIn("--user", podman_cmd)
        self.assertIn("hardwaretest-ci-cache:/cache", podman_cmd)
        self.assertIn(f"{REPO_ROOT.resolve()}:/src", podman_cmd)

        docker_cmd = self.mod.build_run_command(
            engine="docker",
            is_podman=False,
            image="localhost/hardwaretest-ci:latest",
            cache_volume="hardwaretest-ci-cache",
            repo_root=REPO_ROOT,
            command=["/bin/bash", "-lc", "echo hi"],
        )
        self.assertNotIn("--userns=keep-id", docker_cmd)
        if hasattr(os, "getuid"):
            self.assertIn("--user", docker_cmd)
        self.assertIn("hardwaretest-ci-cache:/cache", docker_cmd)

    def test_detect_worktree_git_common_dir_mounts_parent_git(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            common_git = root / "main" / ".git"
            wt_git = common_git / "worktrees" / "wt"
            wt_git.mkdir(parents=True)
            (wt_git / "commondir").write_text("../..\n", encoding="utf-8")
            wt_dir = root / "wt"
            wt_dir.mkdir()
            (wt_dir / ".git").write_text(f"gitdir: {wt_git}\n", encoding="utf-8")
            self.assertEqual(
                self.mod.detect_worktree_git_common_dir(wt_dir),
                common_git.resolve(),
            )
            cmd = self.mod.build_run_command(
                engine="podman",
                is_podman=True,
                image="localhost/hardwaretest-ci:latest",
                cache_volume="hardwaretest-ci-cache",
                repo_root=wt_dir,
                command=["/bin/bash"],
            )
            self.assertIn(f"{common_git.resolve()}:{common_git.resolve()}:ro", cmd)

    def test_windows_vm_is_isolated_from_other_projects(self):
        self.assertTrue((self.mod.WINDOWS_OEM_DIR / "install.bat").is_file())
        self.assertTrue((self.mod.WINDOWS_OEM_DIR / "bootstrap.ps1").is_file())
        self.assertTrue(self.mod.WINDOWS_RUN_SCRIPT.is_file())

        # Dedicated ports must not collide with WinApps (8006/3389) or instrument-components (2222/8007/3390).
        self.assertNotIn(self.mod.DEFAULT_WINDOWS_SSH_PORT, {22, 2222})
        self.assertNotIn(self.mod.DEFAULT_WINDOWS_WEB_PORT, {8006, 8007})
        self.assertNotIn(self.mod.DEFAULT_WINDOWS_RDP_PORT, {3389, 3390})
        self.assertIn("hardwaretest", self.mod.DEFAULT_WINDOWS_CONTAINER)
        self.assertIn("hardwaretest", self.mod.DEFAULT_WINDOWS_VOLUME)

        up_cmd = self.mod.build_windows_up_command(
            engine="podman",
            is_podman=True,
            image=self.mod.DEFAULT_WINDOWS_IMAGE,
            container_name=self.mod.DEFAULT_WINDOWS_CONTAINER,
            storage_volume=self.mod.DEFAULT_WINDOWS_VOLUME,
            repo_root=REPO_ROOT,
            oem_dir=self.mod.WINDOWS_OEM_DIR,
        )
        self.assertIn("--device=/dev/kvm", up_cmd)
        self.assertIn("127.0.0.1:2223:22", up_cmd)
        self.assertIn("USER_PORTS=22", up_cmd)
        self.assertIn("127.0.0.1:8008:8006", up_cmd)
        self.assertIn("127.0.0.1:3391:3389/tcp", up_cmd)
        self.assertIn(f"{REPO_ROOT.resolve()}:/data:ro", up_cmd)
        self.assertIn("ghcr.io/dockur/windows:latest", up_cmd)

        ssh_cmd = self.mod.build_windows_ssh_command(
            suite="windows-authoring",
            authoring_group="workflows",
            profile="full",
        )
        self.assertIn("Docker@127.0.0.1", ssh_cmd)
        self.assertIn("2223", ssh_cmd)
        self.assertIn(
            "-Suite windows-authoring -AuthoringGroup workflows -Profile full",
            ssh_cmd[-1],
        )

    def test_pr_workflows_have_concurrency_staging_and_ci_full_gating(self):
        workflows_dir = REPO_ROOT / ".github" / "workflows"
        for name in ("ci.yml", "release.yml"):
            content = (workflows_dir / name).read_text(encoding="utf-8")
            self.assertIn("concurrency:", content, f"{name} missing concurrency block")
            self.assertIn("cancel-in-progress:", content, f"{name} missing cancel-in-progress")
            self.assertIn("staging", content, f"{name} missing staging branch trigger")
            self.assertIn("types: [opened, synchronize, reopened, labeled]", content, f"{name} missing labeled trigger")
            self.assertIn("ci-full", content, f"{name} missing ci-full opt-in gating")

        ci_text = (workflows_dir / "ci.yml").read_text(encoding="utf-8")
        self.assertIn("heavy: ${{ steps.profile.outputs.heavy }}", ci_text)
        self.assertIn("if: needs.policy.outputs.heavy == 'true'", ci_text)
        self.assertIn("suite: [host, ui, vm, quality]", ci_text)


if __name__ == "__main__":
    unittest.main()
