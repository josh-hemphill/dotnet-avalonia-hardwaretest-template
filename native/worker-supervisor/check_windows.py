#!/usr/bin/env python3
"""Actual Windows x64 native primitive checks; no provider or hardware access."""

import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import struct
import subprocess
import sys


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", required=True, type=Path)
    arguments = parser.parse_args()
    if sys.platform != "win32" or platform.machine().lower() not in ("amd64", "x86_64") or struct.calcsize("P") != 8:
        parser.error("Requires an actual Windows x64 runner and x64 Python.")
    root = Path(__file__).resolve().parents[2]
    native = root / "native/worker-supervisor"
    output = arguments.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    receipt = {"scope": "Windows exact-child primitive only; full supervisor/hardware unqualified.",
               "platform": platform.platform(), "machine": platform.machine(), "commands": []}

    def run(command: list[str], log: str, timeout: int = 30) -> subprocess.CompletedProcess:
        record = {"command": command, "cwd": str(output), "log": log}
        receipt["commands"].append(record)
        # Native fixture preowns a noninherited unnamed kill-on-close job before
        # any test child exists. Its death/timeout contains those fixture children.
        # Compiler timeout is a failed check, not a native-exit proof.
        with (output / log).open("w", encoding="utf-8") as stream:
            try:
                result = subprocess.run(command, cwd=output, stdout=stream, stderr=subprocess.STDOUT,
                                        env=dict(os.environ, VSLANG="1033"), timeout=timeout, check=False)
            except subprocess.TimeoutExpired:
                record["timedOut"] = True
                raise
        record["exitCode"] = result.returncode
        return result

    try:
        for tool in ("cl", "dumpbin", "git"):
            if shutil.which(tool) is None:
                raise RuntimeError(f"Required tool unavailable: {tool}; enter the x64 MSVC developer environment.")
        inputs = [native / "worker_child_windows.h", native / "worker_child_windows.c",
                  native / "tests/worker_child_windows_tests.c", Path(__file__).resolve(),
                  native / "WINDOWS.md", root / ".github/workflows/ci-suite.yml"]
        receipt["toolPaths"] = {tool: shutil.which(tool) for tool in ("cl", "dumpbin", "git")}
        receipt["sources"] = [{"path": str(path.relative_to(root)).replace("\\", "/"),
                               "sha256": hashlib.sha256(path.read_bytes()).hexdigest()} for path in inputs]
        if run(["git", "-C", str(root), "rev-parse", "HEAD"], "base-commit.log").returncode:
            raise RuntimeError("Source provenance failed.")
        binary = output / "worker-child-tests.exe"
        flags = ["/nologo", "/Bv", "/std:c11", "/W4", "/WX", "/O2", "/sdl", "/guard:cf", "/MT"]
        if run(["cl", *flags, str(native / "worker_child_windows.c"),
                str(native / "tests/worker_child_windows_tests.c"), f"/Fe:{binary}",
                "/link", "/DYNAMICBASE", "/NXCOMPAT", "/HIGHENTROPYVA", "/guard:cf"], "build.log").returncode:
            raise RuntimeError("Native compilation failed; inspect build.log.")
        receipt["binarySha256"] = hashlib.sha256(binary.read_bytes()).hexdigest()
        if run(["dumpbin", "/headers", str(binary)], "headers.log").returncode:
            raise RuntimeError("Native PE audit failed.")
        headers = (output / "headers.log").read_text(encoding="utf-8", errors="replace")
        for expected in (r"8664 machine \(x64\)", r"Dynamic base", r"NX compatible", r"High Entropy Virtual Addresses", r"Guard CF"):
            if not re.search(expected, headers, re.IGNORECASE):
                raise RuntimeError(f"Required actual PE property absent: {expected}")
        if run([str(binary)], "tests.log").returncode:
            raise RuntimeError("Native process fixtures failed; inspect tests.log.")
        lines = (output / "tests.log").read_text(encoding="utf-8").splitlines()
        found = Counter(line.removeprefix("PASS ") for line in lines if line.startswith("PASS "))
        required = {f"native-win-{number:02d}" for number in range(1, 11)}
        if found.keys() != required or any(count != 1 for count in found.values()):
            raise RuntimeError("Actual Windows fixture must report each of the ten registered cases exactly once.")
        receipt["nativeCaseIds"] = sorted(found)
        receipt["nativeCasesPassed"] = len(found)
        fault_output = output / "fault-build"
        fault_output.mkdir()
        fault_binary = fault_output / "worker-child-fault-tests.exe"
        if run(["cl", *flags, "/DHWT_NATIVE_TEST", str(native / "worker_child_windows.c"),
                str(native / "tests/worker_child_windows_tests.c"), f"/Fo{fault_output}{os.sep}", f"/Fe:{fault_binary}",
                "/link", "/DYNAMICBASE", "/NXCOMPAT", "/HIGHENTROPYVA", "/guard:cf"], "fault-build.log").returncode:
            raise RuntimeError("Native fault-fixture compilation failed.")
        receipt["faultBinarySha256"] = hashlib.sha256(fault_binary.read_bytes()).hexdigest()
        if run([str(fault_binary)], "fault-tests.log").returncode:
            raise RuntimeError("Actual native fault fixtures failed.")
        fault_lines = (output / "fault-tests.log").read_text(encoding="utf-8").splitlines()
        fault_found = Counter(line.removeprefix("PASS ") for line in fault_lines if line.startswith("PASS "))
        fault_required = required | {f"native-win-fault-{number:02d}" for number in range(1, 6)}
        if fault_found.keys() != fault_required or any(count != 1 for count in fault_found.values()):
            raise RuntimeError("Fault build must report all ordinary cases and every registered fault case exactly once.")
        receipt["faultCaseIds"] = sorted(fault_found)
        positive = output / "opaque-positive.c"
        positive.write_text('#include "worker_child_windows.h"\nint check(void) { return hwt_windows_child_prepare() == 0; }\n', encoding="utf-8")
        negative = output / "opaque-negative.c"
        negative.write_text('#include "worker_child_windows.h"\nvoid check(struct hwt_windows_child *c) { c->process.hProcess = 0; }\n', encoding="utf-8")
        if run(["cl", *flags, "/c", f"/I{native}", str(positive)], "opaque-positive.log").returncode:
            raise RuntimeError("Opaque positive consumer failed.")
        rejection = run(["cl", *flags, "/c", f"/I{native}", str(negative)], "opaque-negative.log")
        diagnostic = (output / "opaque-negative.log").read_text(encoding="utf-8", errors="replace")
        intended = re.search(r"error C2027: use of undefined type 'hwt_windows_child'", diagnostic) or re.search(
            r"error C2037: left of 'process' specifies undefined struct/union 'hwt_windows_child'", diagnostic)
        if rejection.returncode != 2 or not intended:
            raise RuntimeError("Opaque negative did not produce the intended ordinary incomplete-type rejection.")
        if re.search(r"fatal error|internal compiler error|C1001", diagnostic, re.IGNORECASE):
            raise RuntimeError("Compiler failure is not an opacity proof.")
        receipt["status"] = "passed"
        print(f"Windows exact-child checks passed: {len(found)} ordinary and 5 fault cases; {output}")
        return 0
    except (OSError, RuntimeError, subprocess.SubprocessError) as error:
        receipt["status"] = "failed"
        receipt["failure"] = str(error)
        print(f"Native Windows check failed: {error}", file=sys.stderr)
        return 1
    finally:
        (output / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    raise SystemExit(main())
