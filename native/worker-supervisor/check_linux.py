#!/usr/bin/env python3
"""Source-bound disconnected native supervisor checks; no provider or physical device is loaded."""

import argparse
from collections import Counter
import hashlib
import json
import platform
import re
import shutil
import os
import signal
import subprocess
import sys
from pathlib import Path

REQUIRED_CASES = frozenset(f"native-{number:02d}" for number in range(1, 21))
TRAMPOLINE_NAME = re.compile(r"^(?:child_exec|child_error)(?:\.(?:cold|isra\.\d+|constprop\.\d+))*$")


def validate_cases(lines: list[str], required: frozenset[str] = REQUIRED_CASES) -> set[str]:
    found = [line.split(" | ", 1)[0].removeprefix("PASS ") for line in lines if line.startswith("PASS ")]
    counts = Counter(found)
    missing = required - counts.keys()
    unexpected = counts.keys() - required
    duplicates = [name for name, count in counts.items() if count != 1]
    if missing or unexpected or duplicates:
        raise RuntimeError(f"Incomplete native cases: missing={sorted(missing)}, unexpected={sorted(unexpected)}, duplicates={duplicates}")
    return set(found)


def validate_opaque_rejection(code: int, diagnostic: str) -> None:
    expected = re.search(r"(?:invalid use of (?:undefined|incomplete) type|dereferencing pointer to incomplete type|incomplete definition of type)[^\n]*hwt_child", diagnostic)
    unrelated = re.search(r"internal compiler error|fatal error|segmentation fault|killed signal|terminated by signal", diagnostic, re.IGNORECASE)
    if code != 1 or not expected or "pidfd" not in diagnostic or unrelated:
        raise RuntimeError("Opaque negative did not produce its intended normal incomplete-type rejection.")


def validate_trampoline(assembly: str, target: str, ranges: dict[str, tuple[int, int]]) -> bool:
    instructions = []
    for line in assembly.splitlines():
        item = re.match(r"\s*([0-9a-f]+):\s+([a-z][a-z0-9.]*)\s*(.*)$", line)
        if item:
            instructions.append((int(item[1], 16), item[2], item[3]))
    if not instructions:
        raise RuntimeError(f"Empty child disassembly: {target}")
    lower, upper = ranges[target]
    for address, mnemonic, operand in instructions:
        if not lower <= address < upper:
            raise RuntimeError(f"Child instruction outside its exact symbol: {target}")
        if mnemonic.startswith(("ret", "iret", "lret")):
            raise RuntimeError("Nonreturning child trampoline contains a return.")
        if not (mnemonic.startswith("j") or mnemonic.startswith("loop") or mnemonic in ("call", "callq")):
            continue
        annotated = re.search(r"<([^>]+)>", operand)
        symbol = annotated.group(1).split("@")[0].split("+")[0] if annotated else ""
        destination = re.match(r"([0-9a-f]+)\b", operand)
        if destination and any(start <= int(destination[1], 16) < end for start, end in ranges.values()):
            continue
        if mnemonic in ("call", "callq") and symbol in ("syscall", "__errno_location"):
            continue
        raise RuntimeError(f"Unaudited child transfer in {target}: {mnemonic} {operand}")
    return any(mnemonic == "ud2" for _, mnemonic, _ in instructions)


def run_owned(command: list[str], cwd: Path, log: Path, timeout: float, record: dict) -> subprocess.CompletedProcess:
    environment = dict(os.environ, LC_ALL="C", LANG="C")
    with log.open("w", encoding="utf-8") as stream:
        process = subprocess.Popen(command, cwd=cwd, stdout=stream, stderr=subprocess.STDOUT,
                                   text=True, env=environment, start_new_session=True)
        record["ownedProcessGroup"] = process.pid
        try:
            code = process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            record["timedOut"] = True
            # No wait/reap occurred on this exception path. The unreaped group
            # leader still pins its ID while the exact owned group is stopped.
            try:
                os.killpg(process.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            except OSError as error:
                record["groupCleanupUnknown"] = str(error)
                process.kill()
            record["exitCode"] = process.wait(timeout=5)
            raise
        record["exitCode"] = code
        return subprocess.CompletedProcess(command, code)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", required=True, type=Path)
    arguments = parser.parse_args()
    if sys.platform != "linux" or platform.machine().lower() not in ("x86_64", "amd64"):
        parser.error("This check requires actual Linux x64; other platforms are not qualified by it.")
    root = Path(__file__).resolve().parents[2]
    output = arguments.output.resolve()
    output.mkdir(parents=True, exist_ok=False)  # Never overwrite a previous receipt.
    native = root / "native/worker-supervisor"
    commands: list[dict] = []
    receipt: dict = {
        "scope": "Disconnected Linux process, shared-state, proof, endpoint, parent/receiver mapping and ancillary receipt primitives; full supervisor and physical hardware are unqualified.",
        "platform": platform.platform(),
        "machine": platform.machine(),
        "minimumKernel": {
            "childPrimitive": "5.9 plus actual clone3/pidfd/waitid/close_range policy support",
            "endpointNamespaceBinding": "upstream 5.14 or explicitly qualified SO_NETNS_COOKIE backport; matching headers and actual runtime option support",
            "completeSupervisor": "the combined requirements; not yet integrated or qualified",
        },
        "commands": commands,
    }

    def run(command: list[str], log: str, timeout: int = 30) -> subprocess.CompletedProcess:
        record = {"command": command, "cwd": str(root), "log": log}
        commands.append(record)
        return run_owned(command, root, output / log, timeout, record)

    try:
        for tool in ("cc", "readelf", "objdump", "nm", "openssl", "env"):
            if shutil.which(tool) is None:
                raise RuntimeError(f"Required native tool is unavailable: {tool}")
        inputs = [native / "worker_child.h", native / "worker_child_linux.c",
                  native / "tests/worker_child_linux_tests.c", native / "README.md",
                  native / "tests/test_check_linux.py",
                  native / "supervisor_mailbox.h", native / "supervisor_mailbox.c",
                  native / "tests/supervisor_mailbox_tests.c", native / "tests/supervisor_mailbox_linux_tests.c",
                  native / "MAILBOX.md",
                  native / "supervisor_auth.h", native / "supervisor_auth.c", native / "AUTH.md",
                  native / "tests/supervisor_auth_tests.c", native / "tests/supervisor_auth_linux_tests.c",
                  native / "tests/auth_vectors.py",
                  native / "tests/test_auth_runner.py",
                  native / "supervisor_endpoints.h", native / "supervisor_endpoints.c", native / "ENDPOINTS.md",
                  native / "tests/supervisor_endpoints_tests.c", native / "tests/supervisor_endpoints_linux_tests.c",
                  native / "mailbox_linux.h", native / "mailbox_linux.c", native / "MAPPING.md",
                  native / "tests/mailbox_linux_tests.c",
                  native / "rights_linux.h", native / "rights_linux.c", native / "RIGHTS.md",
                  native / "tests/rights_linux_tests.c",
                  native / "root_mailbox_linux.h", native / "root_mailbox_linux.c",
                  native / "tests/root_mailbox_linux_tests.c",
                  Path(__file__).resolve(), root / ".github/workflows/ci-suite.yml"]
        receipt["sources"] = [{"path": str(path.relative_to(root)),
                               "sha256": hashlib.sha256(path.read_bytes()).hexdigest()} for path in inputs]
        for command, log in ((["cc", "--version"], "compiler.log"),
                             (["git", "rev-parse", "HEAD"], "base-commit.log")):
            if run(command, log).returncode != 0:
                raise RuntimeError(f"Native provenance command failed: {log}")
        binary = output / "worker-child-tests"
        flags = ["-std=c11", "-Wall", "-Wextra", "-Werror", "-Wpedantic", "-O2", "-fno-plt",
                 "-fstack-protector-strong", "-D_FORTIFY_SOURCE=3", "-Wl,-z,now", "-Wl,-z,relro", "-pthread"]
        command = ["cc", *flags, str(native / "worker_child_linux.c"),
                   str(native / "tests/worker_child_linux_tests.c"), "-o", str(binary)]
        if run(command, "build.log").returncode != 0:
            raise RuntimeError("Native compilation failed; inspect build.log.")
        receipt["binarySha256"] = hashlib.sha256(binary.read_bytes()).hexdigest()
        if run(["readelf", "-d", str(binary)], "elf.log").returncode != 0:
            raise RuntimeError("ELF audit failed.")
        if "BIND_NOW" not in (output / "elf.log").read_text(encoding="utf-8"):
            raise RuntimeError("Post-clone code requires actual eager symbol binding.")
        if run(["nm", "-S", "-n", "--defined-only", str(binary)], "symbols.log").returncode != 0:
            raise RuntimeError("Native symbol audit failed.")
        symbols = (output / "symbols.log").read_text(encoding="utf-8").splitlines()
        ranges = {}
        for line in symbols:
            parts = line.split()
            if len(parts) == 4 and parts[2] in ("t", "T") and TRAMPOLINE_NAME.fullmatch(parts[3]):
                start, size = int(parts[0], 16), int(parts[1], 16)
                if not size:
                    raise RuntimeError("Zero-size child text symbol.")
                ranges[parts[3]] = (start, start + size)
        targets = list(ranges)
        if not any(name.startswith("child_exec") for name in targets) or not any(name.startswith("child_error") for name in targets):
            raise RuntimeError("Auditable child trampoline symbols are absent.")
        terminal_trap = False
        for index, target in enumerate(targets):
            log = f"trampoline-{index}.log"
            if run(["objdump", "-d", "--no-show-raw-insn", f"--disassemble={target}", str(binary)], log).returncode != 0:
                raise RuntimeError("Child trampoline disassembly failed.")
            assembly = (output / log).read_text(encoding="utf-8")
            trap = validate_trampoline(assembly, target, ranges)
            if target.split(".")[0] == "child_error":
                terminal_trap |= trap
        if not terminal_trap:
            raise RuntimeError("Child error path lacks its fixed terminal trap instruction.")
        receipt["trampolineSymbols"] = targets
        # Audit compiled child code before allowing any fixture to create a child.
        if run([str(binary)], "tests.log").returncode != 0:
            raise RuntimeError("Actual native process checks failed; inspect tests.log.")
        passed = (output / "tests.log").read_text(encoding="utf-8").splitlines()
        receipt["nativeCaseIds"] = sorted(validate_cases(passed))
        receipt["nativeCasesPassed"] = len(receipt["nativeCaseIds"])
        # Direct field access is rejected; whole API authority also requires source review.
        positive = output / "opaque-positive.c"
        positive.write_text('#include "worker_child.h"\nint check(void) { return hwt_child_prepare() == 0; }\n', encoding="utf-8")
        negative = output / "opaque-negative.c"
        negative.write_text('#include "worker_child.h"\nvoid check(struct hwt_child *c) { c->pidfd = 0; }\n', encoding="utf-8")
        if run(["cc", "-std=c11", "-Wall", "-Wextra", "-Werror", "-I", str(native), "-c", str(positive),
                "-o", str(output / "opaque-positive.o")], "opaque-positive.log").returncode != 0:
            raise RuntimeError("Opaque API positive consumer failed.")
        rejection = run(["cc", "-std=c11", "-Wall", "-Wextra", "-Werror", "-I", str(native), "-c", str(negative),
                         "-o", str(output / "opaque-negative.o")], "opaque-negative.log")
        validate_opaque_rejection(rejection.returncode, (output / "opaque-negative.log").read_text(encoding="utf-8"))
        mailbox = output / "supervisor-mailbox-tests"
        if run(["cc", *flags, str(native / "supervisor_mailbox.c"),
                str(native / "tests/supervisor_mailbox_tests.c"), str(native / "tests/supervisor_mailbox_linux_tests.c"),
                "-o", str(mailbox)], "mailbox-build.log").returncode != 0:
            raise RuntimeError("Mailbox compilation failed.")
        receipt["mailboxBinarySha256"] = hashlib.sha256(mailbox.read_bytes()).hexdigest()
        if run(["readelf", "-d", str(mailbox)], "mailbox-elf.log").returncode != 0:
            raise RuntimeError("Mailbox ELF audit failed.")
        if "BIND_NOW" not in (output / "mailbox-elf.log").read_text(encoding="utf-8"):
            raise RuntimeError("Actual mailbox test ELF must use eager binding.")
        if run([str(mailbox)], "mailbox-tests.log").returncode != 0:
            raise RuntimeError("Mailbox fixtures failed.")
        receipt["mailboxCaseIds"] = sorted(validate_cases((output / "mailbox-tests.log").read_text(encoding="utf-8").splitlines(),
                                                         frozenset(f"mailbox-{number:02d}" for number in range(1, 7))))
        if run(["openssl", "version", "-a"], "crypto-version.log").returncode != 0:
            raise RuntimeError("Crypto provenance failed.")
        auth = output / "supervisor-auth-tests"
        if run(["cc", *flags, str(native / "supervisor_auth.c"), str(native / "tests/supervisor_auth_tests.c"),
                str(native / "tests/supervisor_auth_linux_tests.c"), "-lcrypto", "-o", str(auth)], "auth-build.log").returncode != 0:
            raise RuntimeError("Auth codec compilation failed.")
        receipt["authBinarySha256"] = hashlib.sha256(auth.read_bytes()).hexdigest()
        if run(["readelf", "-d", str(auth)], "auth-elf.log").returncode != 0:
            raise RuntimeError("Auth ELF audit failed.")
        if "BIND_NOW" not in (output / "auth-elf.log").read_text(encoding="utf-8"):
            raise RuntimeError("Actual auth ELF must use eager binding.")
        configuration = output / "null-provider.cnf"
        configuration.write_text("openssl_conf = initialization\n[initialization]\nproviders = provider_list\n"
                                 "[provider_list]\nnull = null_provider\n[null_provider]\nactivate = 1\n", encoding="utf-8")
        receipt["configurationFixtureSha256"] = hashlib.sha256(configuration.read_bytes()).hexdigest()
        override = ["env", f"OPENSSL_CONF={configuration}"]
        negative = run([*override, "openssl", "dgst", "-sha256", str(auth)], "config-negative.log")
        if negative.returncode != 1 or "unsupported" not in (output / "config-negative.log").read_text(encoding="utf-8"):
            raise RuntimeError("Null-only configuration did not produce its intended unsupported-SHA negative control.")
        if run([*override, str(auth)], "auth-tests.log").returncode != 0:
            raise RuntimeError("Actual auth codec checks failed.")
        auth_lines = (output / "auth-tests.log").read_text(encoding="utf-8").splitlines()
        receipt["authCaseIds"] = sorted(validate_cases(auth_lines, frozenset(f"auth-{number:02d}" for number in range(1, 8))))
        if run([sys.executable, "-B", str(native / "tests/auth_vectors.py")], "auth-vectors.json").returncode != 0:
            raise RuntimeError("Independent authentication vector oracle failed.")
        expected = json.loads((output / "auth-vectors.json").read_text(encoding="utf-8"))
        vectors = [line.split()[1:] for line in auth_lines if line.startswith("VECTOR ")]
        if any(len(pair) != 2 for pair in vectors) or len(vectors) != 3 or dict(vectors) != expected:
            raise RuntimeError("Actual native vectors do not match the independent stdlib codec.")
        receipt["authVectors"] = expected
        endpoints = output / "supervisor-endpoints-tests"
        if run(["cc", *flags, str(native / "supervisor_endpoints.c"), str(native / "supervisor_auth.c"),
                str(native / "tests/supervisor_endpoints_tests.c"), str(native / "tests/supervisor_endpoints_linux_tests.c"),
                "-lcrypto", "-o", str(endpoints)], "endpoints-build.log").returncode != 0:
            raise RuntimeError("Endpoint fixture compilation failed.")
        receipt["endpointsBinarySha256"] = hashlib.sha256(endpoints.read_bytes()).hexdigest()
        if run(["readelf", "-d", str(endpoints)], "endpoints-elf.log").returncode != 0:
            raise RuntimeError("Endpoint ELF audit failed.")
        if "BIND_NOW" not in (output / "endpoints-elf.log").read_text(encoding="utf-8"):
            raise RuntimeError("Actual endpoint ELF must use eager binding.")
        if run([str(endpoints)], "endpoints-tests.log").returncode != 0:
            raise RuntimeError("Actual endpoint fixture failed.")
        receipt["endpointsCaseIds"] = sorted(validate_cases((output / "endpoints-tests.log").read_text(encoding="utf-8").splitlines(),
                                                           frozenset(f"endpoints-{number:02d}" for number in range(1, 7))))
        map_owner = output / "mailbox-owner-tests"
        if run(["cc", *flags, str(native / "mailbox_linux.c"), str(native / "supervisor_mailbox.c"),
                str(native / "tests/mailbox_linux_tests.c"), "-o", str(map_owner)], "map-owner-build.log").returncode != 0:
            raise RuntimeError("Mailbox owner compilation failed.")
        receipt["mapOwnerBinarySha256"] = hashlib.sha256(map_owner.read_bytes()).hexdigest()
        if run(["readelf", "-d", str(map_owner)], "map-owner-elf.log").returncode != 0:
            raise RuntimeError("Mailbox owner ELF audit failed.")
        if "BIND_NOW" not in (output / "map-owner-elf.log").read_text(encoding="utf-8"):
            raise RuntimeError("Actual mailbox owner ELF must use eager binding.")
        map_lines = []
        for mode, arguments in (("normal", []), ("close-deny", ["--close-deny"]), ("unmap-deny", ["--unmap-deny"])):
            log = f"map-owner-{mode}.log"
            if run([str(map_owner), *arguments], log).returncode != 0:
                raise RuntimeError(f"Actual mailbox owner {mode} fixture failed.")
            map_lines.extend((output / log).read_text(encoding="utf-8").splitlines())
        order_probe = output / "mailbox-owner-order-tests"
        if run(["cc", *flags, "-DHWT_MAP_ORDER_TEST", str(native / "mailbox_linux.c"), str(native / "supervisor_mailbox.c"),
                str(native / "tests/mailbox_linux_tests.c"), "-Wl,--wrap=fstat", "-o", str(order_probe)],
               "map-owner-order-build.log").returncode != 0:
            raise RuntimeError("Test-only mailbox extent order fixture compilation failed.")
        receipt["mapOwnerOrderBinarySha256"] = hashlib.sha256(order_probe.read_bytes()).hexdigest()
        if run(["readelf", "-d", str(order_probe)], "map-owner-order-elf.log").returncode != 0:
            raise RuntimeError("Mailbox order fixture ELF audit failed.")
        if "BIND_NOW" not in (output / "map-owner-order-elf.log").read_text(encoding="utf-8"):
            raise RuntimeError("Actual mailbox order fixture ELF must use eager binding.")
        if run([str(order_probe), "--extent-order"], "map-owner-order-tests.log").returncode != 0:
            raise RuntimeError("Actual mailbox extent order regression failed.")
        map_lines.extend((output / "map-owner-order-tests.log").read_text(encoding="utf-8").splitlines())
        receipt["mapOwnerCaseIds"] = sorted(validate_cases(map_lines, frozenset(f"map-owner-{number:02d}" for number in range(1, 13))))
        rights = output / "rights-tests"
        rights_sources = [str(native / name) for name in ("rights_linux.c", "mailbox_linux.c", "supervisor_mailbox.c", "tests/rights_linux_tests.c")]
        if run(["cc", *flags, *rights_sources, "-o", str(rights)], "rights-build.log").returncode != 0:
            raise RuntimeError("Ancillary receipt fixture compilation failed.")
        receipt["rightsBinarySha256"] = hashlib.sha256(rights.read_bytes()).hexdigest()
        if run(["readelf", "-d", str(rights)], "rights-elf.log").returncode != 0:
            raise RuntimeError("Ancillary receipt ELF audit failed.")
        if "BIND_NOW" not in (output / "rights-elf.log").read_text(encoding="utf-8"):
            raise RuntimeError("Actual ancillary receipt ELF must use eager binding.")
        rights_lines = []
        for mode, arguments in (("normal", []), ("limit-0", ["--limit-0"]), ("limit-1", ["--limit-1"]),
                                ("limit-2", ["--limit-2"]), ("close-deny", ["--close-deny"]), ("fd-zero", ["--fd-zero"])):
            log = f"rights-{mode}.log"
            if run([str(rights), *arguments], log).returncode != 0:
                raise RuntimeError(f"Actual ancillary receipt {mode} fixture failed.")
            rights_lines.extend((output / log).read_text(encoding="utf-8").splitlines())
        defensive = output / "rights-defensive-tests"
        if run(["cc", *flags, "-DHWT_RIGHTS_DEFENSIVE_TEST", *rights_sources, "-Wl,--wrap=getsockopt", "-Wl,--wrap=recvmsg",
                "-o", str(defensive)], "rights-defensive-build.log").returncode != 0:
            raise RuntimeError("Test-only defensive ancillary fixture compilation failed.")
        receipt["rightsDefensiveBinarySha256"] = hashlib.sha256(defensive.read_bytes()).hexdigest()
        if run(["readelf", "-d", str(defensive)], "rights-defensive-elf.log").returncode != 0:
            raise RuntimeError("Defensive ancillary ELF audit failed.")
        if "BIND_NOW" not in (output / "rights-defensive-elf.log").read_text(encoding="utf-8"):
            raise RuntimeError("Actual defensive ancillary ELF must use eager binding.")
        for mode in ("unknown-control", "malformed-control", "malformed-pidfd", "malformed-rights"):
            log = f"rights-{mode}.log"
            if run([str(defensive), "--" + mode], log).returncode != 0:
                raise RuntimeError(f"Actual defensive ancillary {mode} fixture failed.")
            rights_lines.extend((output / log).read_text(encoding="utf-8").splitlines())
        pidfd_cases = ((rights, "pidfd-preflight", "rights-21"), (defensive, "pidfd-zero", "rights-15"),
                       (defensive, "pidfd-error", "rights-16"))
        unavailable = set()
        for executable, mode, case in pidfd_cases:
            log = f"rights-{mode}.log"
            result = run([str(executable), "--" + mode], log)
            lines = (output / log).read_text(encoding="utf-8").splitlines()
            if result.returncode == 77 and lines == [f"UNVERIFIED {case} | SO_PASSPIDFD unavailable (ENOPROTOOPT)"]:
                unavailable.add(case)
            elif result.returncode != 0:
                raise RuntimeError(f"Actual PIDFD {mode} fixture failed.")
            rights_lines.extend(lines)
        if unavailable and len(unavailable) != len(pidfd_cases):
            raise RuntimeError("Inconsistent SO_PASSPIDFD availability across PIDFD fixtures.")
        receipt["rightsUnverifiedCaseIds"] = sorted(unavailable)
        receipt["pidfdFixtureSupport"] = "unavailable (ENOPROTOOPT)" if unavailable else "supported and exercised"
        expected_rights = frozenset(f"rights-{number:02d}" for number in range(1, 22)) - unavailable
        receipt["rightsCaseIds"] = sorted(validate_cases(rights_lines, expected_rights))
        root_map_sources = [str(native / name) for name in ("root_mailbox_linux.c",
                            "supervisor_mailbox.c", "mailbox_linux.c", "rights_linux.c",
                            "tests/root_mailbox_linux_tests.c")]
        root_map_results = {}
        for variant, extra, count in (
            ("normal", [], 3),
            ("fault", ["-DHWT_ROOT_MAILBOX_FAULT", "-Wl,--wrap=munmap", "-Wl,--wrap=close"], 4),
        ):
            label = f"root-map-{variant}"
            executable = output / f"{label}-tests"
            if run(["cc", *flags, *extra, *root_map_sources, "-o", str(executable)], f"{label}-build.log").returncode != 0:
                raise RuntimeError(f"Parent mailbox {variant} compilation failed.")
            elf_log = f"{label}-elf.log"
            if run(["readelf", "-d", str(executable)], elf_log).returncode != 0:
                raise RuntimeError(f"Parent mailbox {variant} ELF audit failed.")
            if "BIND_NOW" not in (output / elf_log).read_text(encoding="utf-8"):
                raise RuntimeError(f"Parent mailbox {variant} ELF must use eager binding.")
            test_log = f"{label}-tests.log"
            if run([str(executable)], test_log).returncode != 0:
                raise RuntimeError(f"Actual parent mailbox {variant} fixture failed.")
            lines = (output / test_log).read_text(encoding="utf-8").splitlines()
            cases = frozenset(f"root-map-{number:02d}" for number in range(1, count + 1))
            root_map_results[variant] = {"caseIds": sorted(validate_cases(lines, cases)),
                                         "binarySha256": hashlib.sha256(executable.read_bytes()).hexdigest()}
        receipt["rootMap"] = root_map_results
        receipt["status"] = "passed"
        print(f"Native checks passed: {receipt['nativeCasesPassed']} process, 6 mailbox, 7 auth, 6 endpoint, 12 map owner, "
              f"{len(receipt['rightsCaseIds'])} ancillary receipt and {len(root_map_results['fault']['caseIds'])} parent map cases. "
              f"PIDFD fixtures: {receipt['pidfdFixtureSupport']}; {output}")
        return 0
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        receipt["status"] = "failed"
        receipt["failure"] = str(error)
        print(f"Native checks failed: {error}", file=sys.stderr)
        return 1
    finally:
        (output / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    raise SystemExit(main())
