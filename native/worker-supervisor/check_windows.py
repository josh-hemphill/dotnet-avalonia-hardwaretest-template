#!/usr/bin/env python3
"""Actual Windows x64 disconnected native supervisor checks; no provider or hardware access."""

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


def validate_pe(data: bytes) -> dict:
    """Read fixed PE header fields; no localized dumpbin text is authority."""
    if len(data) < 64 or data[:2] != b"MZ":
        raise RuntimeError("Missing bounded DOS/PE header.")
    pe_offset = struct.unpack_from("<I", data, 60)[0]
    if pe_offset < 64 or pe_offset + 24 > len(data) or data[pe_offset:pe_offset + 4] != b"PE\0\0":
        raise RuntimeError("Invalid bounded PE signature.")
    machine, sections, _, _, _, optional_bytes, characteristics = struct.unpack_from("<HHIIIHH", data, pe_offset + 4)
    optional = pe_offset + 24
    if (machine != 0x8664 or not characteristics & 0x0002 or not sections
            or optional_bytes < 112 or optional + optional_bytes + sections * 40 > len(data)):
        raise RuntimeError("Expected a bounded executable Windows x64 image.")
    if struct.unpack_from("<H", data, optional)[0] != 0x20B:
        raise RuntimeError("Expected the PE32+ optional header.")
    dll_flags = struct.unpack_from("<H", data, optional + 70)[0]
    # IMAGE_DLLCHARACTERISTICS_HIGH_ENTROPY_VA, DYNAMIC_BASE, NX_COMPAT, GUARD_CF.
    required = 0x0020 | 0x0040 | 0x0100 | 0x4000
    if dll_flags & required != required:
        raise RuntimeError("Actual PE lacks required ASLR/DEP/CFG flags.")
    return {"machine": machine, "optionalMagic": 0x20B, "dllCharacteristics": dll_flags,
            "requiredDllCharacteristics": required}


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
    receipt = {"scope": "Disconnected Windows process, shared-state, proof, endpoint and local mapping primitives; full supervisor/hardware unqualified.",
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
                  native / "WINDOWS.md", native / "tests/test_check_windows.py",
                  native / "supervisor_mailbox.h", native / "supervisor_mailbox.c",
                  native / "tests/supervisor_mailbox_tests.c", native / "tests/supervisor_mailbox_windows_tests.c",
                  native / "mailbox_windows.h", native / "mailbox_windows.c",
                  native / "tests/mailbox_windows_owner_tests.c", native / "MAPPING-WINDOWS.md",
                  native / "MAILBOX.md",
                  native / "supervisor_auth.h", native / "supervisor_auth.c", native / "AUTH.md",
                  native / "tests/supervisor_auth_tests.c", native / "tests/supervisor_auth_windows_tests.c",
                  native / "tests/auth_vectors.py",
                  native / "supervisor_endpoints.h", native / "supervisor_endpoints.c", native / "ENDPOINTS.md",
                  native / "tests/supervisor_endpoints_tests.c", native / "tests/supervisor_endpoints_windows_tests.c",
                  root / ".github/workflows/ci-suite.yml"]
        receipt["toolPaths"] = {tool: shutil.which(tool) for tool in ("cl", "dumpbin", "git")}
        receipt["sources"] = [{"path": str(path.relative_to(root)).replace("\\", "/"),
                               "sha256": hashlib.sha256(path.read_bytes()).hexdigest()} for path in inputs]
        if run(["git", "-C", str(root), "rev-parse", "HEAD"], "base-commit.log").returncode:
            raise RuntimeError("Source provenance failed.")
        if run([sys.executable, "-B", "-m", "unittest", "discover", "-s", str(native / "tests"),
                "-p", "test_check_windows.py"], "oracles.log").returncode:
            raise RuntimeError("PE qualification oracle tests failed.")
        binary = output / "worker-child-tests.exe"
        flags = ["/nologo", "/Bv", "/std:c11", "/W4", "/WX", "/O2", "/sdl", "/guard:cf", "/MT"]
        if run(["cl", *flags, str(native / "worker_child_windows.c"),
                str(native / "tests/worker_child_windows_tests.c"), f"/Fe:{binary}",
                "/link", "/DYNAMICBASE", "/NXCOMPAT", "/HIGHENTROPYVA", "/guard:cf"], "build.log").returncode:
            raise RuntimeError("Native compilation failed; inspect build.log.")
        receipt["binarySha256"] = hashlib.sha256(binary.read_bytes()).hexdigest()
        if run(["dumpbin", "/headers", str(binary)], "headers.log").returncode:
            raise RuntimeError("Native PE audit failed.")
        receipt["pe"] = validate_pe(binary.read_bytes())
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
        if run(["dumpbin", "/headers", str(fault_binary)], "fault-headers.log").returncode:
            raise RuntimeError("Fault-fixture PE audit failed.")
        receipt["faultPe"] = validate_pe(fault_binary.read_bytes())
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
        mailbox_output = output / "mailbox-build"
        mailbox_output.mkdir()
        mailbox = mailbox_output / "supervisor-mailbox-tests.exe"
        if run(["cl", *flags, str(native / "supervisor_mailbox.c"), str(native / "tests/supervisor_mailbox_tests.c"),
                str(native / "tests/supervisor_mailbox_windows_tests.c"), f"/Fo{mailbox_output}{os.sep}", f"/Fe:{mailbox}",
                "/link", "/DYNAMICBASE", "/NXCOMPAT", "/HIGHENTROPYVA", "/guard:cf"], "mailbox-build.log").returncode:
            raise RuntimeError("Mailbox fixture compilation failed.")
        receipt["mailboxBinarySha256"] = hashlib.sha256(mailbox.read_bytes()).hexdigest()
        if run(["dumpbin", "/headers", str(mailbox)], "mailbox-headers.log").returncode:
            raise RuntimeError("Mailbox PE audit failed.")
        receipt["mailboxPe"] = validate_pe(mailbox.read_bytes())
        if run([str(mailbox)], "mailbox-tests.log").returncode:
            raise RuntimeError("Actual Windows mailbox fixtures failed.")
        mailbox_lines = (output / "mailbox-tests.log").read_text(encoding="utf-8").splitlines()
        mailbox_found = Counter(line.removeprefix("PASS ") for line in mailbox_lines if line.startswith("PASS "))
        if mailbox_found.keys() != {f"mailbox-{number:02d}" for number in range(1, 7)} or any(
                count != 1 for count in mailbox_found.values()):
            raise RuntimeError("Actual mailbox fixture must report every registered case exactly once.")
        receipt["mailboxCaseIds"] = sorted(mailbox_found)
        auth_output = output / "auth-build"
        auth_output.mkdir()
        auth = auth_output / "supervisor-auth-tests.exe"
        if run(["cl", *flags, str(native / "supervisor_auth.c"), str(native / "tests/supervisor_auth_tests.c"),
                str(native / "tests/supervisor_auth_windows_tests.c"), f"/Fo{auth_output}{os.sep}", f"/Fe:{auth}",
                "/link", "/DYNAMICBASE", "/NXCOMPAT", "/HIGHENTROPYVA", "/guard:cf"], "auth-build.log").returncode:
            raise RuntimeError("Auth codec fixture compilation failed.")
        receipt["authBinarySha256"] = hashlib.sha256(auth.read_bytes()).hexdigest()
        if run(["dumpbin", "/headers", str(auth)], "auth-headers.log").returncode:
            raise RuntimeError("Auth PE audit failed.")
        receipt["authPe"] = validate_pe(auth.read_bytes())
        if run([str(auth)], "auth-tests.log").returncode:
            raise RuntimeError("Actual Windows crypto codec fixtures failed.")
        auth_lines = (output / "auth-tests.log").read_text(encoding="utf-8").splitlines()
        auth_found = Counter(line.removeprefix("PASS ") for line in auth_lines if line.startswith("PASS "))
        if auth_found.keys() != {f"auth-{number:02d}" for number in range(1, 8)} or any(
                count != 1 for count in auth_found.values()):
            raise RuntimeError("Actual auth fixture must report every registered case exactly once.")
        receipt["authCaseIds"] = sorted(auth_found)
        if run([sys.executable, "-B", str(native / "tests/auth_vectors.py")], "auth-vectors.json").returncode:
            raise RuntimeError("Independent authentication vector oracle failed.")
        expected = json.loads((output / "auth-vectors.json").read_text(encoding="utf-8"))
        vectors = [line.split()[1:] for line in auth_lines if line.startswith("VECTOR ")]
        if any(len(pair) != 2 for pair in vectors) or len(vectors) != 3 or dict(vectors) != expected:
            raise RuntimeError("Actual native vectors do not match the independent stdlib codec.")
        receipt["authVectors"] = expected
        endpoints_output = output / "endpoints-build"
        endpoints_output.mkdir()
        endpoints = endpoints_output / "supervisor-endpoints-tests.exe"
        if run(["cl", *flags, str(native / "supervisor_endpoints.c"), str(native / "supervisor_auth.c"),
                str(native / "tests/supervisor_endpoints_tests.c"), str(native / "tests/supervisor_endpoints_windows_tests.c"),
                f"/Fo{endpoints_output}{os.sep}", f"/Fe:{endpoints}", "/link", "/DYNAMICBASE", "/NXCOMPAT",
                "/HIGHENTROPYVA", "/guard:cf"], "endpoints-build.log").returncode:
            raise RuntimeError("Endpoint fixture compilation failed.")
        receipt["endpointsBinarySha256"] = hashlib.sha256(endpoints.read_bytes()).hexdigest()
        if run(["dumpbin", "/headers", str(endpoints)], "endpoints-headers.log").returncode:
            raise RuntimeError("Endpoint PE audit failed.")
        receipt["endpointsPe"] = validate_pe(endpoints.read_bytes())
        if run([str(endpoints)], "endpoints-tests.log").returncode:
            raise RuntimeError("Actual Windows endpoint fixtures failed.")
        endpoint_lines = (output / "endpoints-tests.log").read_text(encoding="utf-8").splitlines()
        endpoint_found = Counter(line.removeprefix("PASS ") for line in endpoint_lines if line.startswith("PASS "))
        if endpoint_found.keys() != {f"endpoints-{number:02d}" for number in range(1, 7)} or any(
                count != 1 for count in endpoint_found.values()):
            raise RuntimeError("Actual endpoint fixture must report every registered case exactly once.")
        receipt["endpointsCaseIds"] = sorted(endpoint_found)
        map_output = output / "mailbox-owner-build"
        map_output.mkdir()
        map_owner = map_output / "mailbox-owner-tests.exe"
        if run(["cl", *flags, str(native / "supervisor_mailbox.c"), str(native / "mailbox_windows.c"),
                str(native / "tests/mailbox_windows_owner_tests.c"), f"/Fo{map_output}{os.sep}", f"/Fe:{map_owner}",
                "/link", "/DYNAMICBASE", "/NXCOMPAT", "/HIGHENTROPYVA", "/guard:cf"], "map-owner-build.log").returncode:
            raise RuntimeError("Windows mailbox owner compilation failed.")
        receipt["mapOwnerBinarySha256"] = hashlib.sha256(map_owner.read_bytes()).hexdigest()
        if run(["dumpbin", "/headers", str(map_owner)], "map-owner-headers.log").returncode:
            raise RuntimeError("Windows mailbox owner PE audit failed.")
        receipt["mapOwnerPe"] = validate_pe(map_owner.read_bytes())
        if run([str(map_owner)], "map-owner-tests.log").returncode:
            raise RuntimeError("Actual Windows mailbox owner fixtures failed.")
        map_lines = (output / "map-owner-tests.log").read_text(encoding="utf-8").splitlines()
        map_found = Counter(line.removeprefix("PASS ") for line in map_lines if line.startswith("PASS "))
        if map_found.keys() != {f"win-map-owner-{number:02d}" for number in range(1, 11)} or any(
                count != 1 for count in map_found.values()):
            raise RuntimeError("Actual Windows mailbox owner fixture must report every registered case exactly once.")
        receipt["mapOwnerCaseIds"] = sorted(map_found)
        map_fault_output = output / "mailbox-owner-fault-build"
        map_fault_output.mkdir()
        map_fault = map_fault_output / "mailbox-owner-fault-tests.exe"
        if run(["cl", *flags, "/DHWT_MAILBOX_WIN_FAULT", str(native / "supervisor_mailbox.c"),
                str(native / "mailbox_windows.c"), str(native / "tests/mailbox_windows_owner_tests.c"),
                f"/Fo{map_fault_output}{os.sep}", f"/Fe:{map_fault}", "/link", "/DYNAMICBASE", "/NXCOMPAT",
                "/HIGHENTROPYVA", "/guard:cf"], "map-owner-fault-build.log").returncode:
            raise RuntimeError("Windows mailbox owner fault compilation failed.")
        receipt["mapOwnerFaultBinarySha256"] = hashlib.sha256(map_fault.read_bytes()).hexdigest()
        if run(["dumpbin", "/headers", str(map_fault)], "map-owner-fault-headers.log").returncode:
            raise RuntimeError("Windows mailbox owner fault PE audit failed.")
        receipt["mapOwnerFaultPe"] = validate_pe(map_fault.read_bytes())
        if run([str(map_fault)], "map-owner-fault-tests.log").returncode:
            raise RuntimeError("Actual Windows mailbox owner fault fixtures failed.")
        map_fault_lines = (output / "map-owner-fault-tests.log").read_text(encoding="utf-8").splitlines()
        map_fault_found = Counter(line.removeprefix("PASS ") for line in map_fault_lines if line.startswith("PASS "))
        map_expected = map_found.keys() | {f"win-map-owner-fault-{number:02d}" for number in range(1, 7)}
        if map_fault_found.keys() != map_expected or any(count != 1 for count in map_fault_found.values()):
            raise RuntimeError("Actual Windows mailbox owner fault build must report every registered case exactly once.")
        receipt["mapOwnerFaultCaseIds"] = sorted(map_fault_found)
        receipt["status"] = "passed"
        print(f"Windows native checks passed: {len(found)} ordinary, 5 fault, 6 mailbox, 7 auth, 6 endpoint, "
              f"10 map owner and 6 map fault cases; {output}")
        return 0
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        receipt["status"] = "failed"
        receipt["failure"] = str(error)
        print(f"Native Windows check failed: {error}", file=sys.stderr)
        return 1
    finally:
        (output / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    raise SystemExit(main())
