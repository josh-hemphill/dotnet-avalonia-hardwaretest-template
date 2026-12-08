import importlib.util
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest

sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("native_check", Path(__file__).parents[1] / "check_linux.py")
native_check = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native_check)


class QualificationOracles(unittest.TestCase):
    def test_case_set_requires_every_unique_registered_case(self):
        complete = [f"PASS native-{number:02d} | case" for number in range(1, 21)]
        self.assertEqual(native_check.validate_cases(complete), native_check.REQUIRED_CASES)
        for invalid in (complete[:1], complete[:-1], complete + [complete[0]], complete + ["PASS native-99 | unknown"]):
            with self.subTest(invalid=invalid), self.assertRaises(RuntimeError):
                native_check.validate_cases(invalid)

    def test_opacity_requires_ordinary_intended_compile_rejection(self):
        expected = "error: invalid use of undefined type 'struct hwt_child'\nc->pidfd = 0;"
        native_check.validate_opaque_rejection(1, expected)
        native_check.validate_opaque_rejection(1, "error: incomplete definition of type 'struct hwt_child'\nc->pidfd")
        for code, text in ((-11, expected), (0, expected), (2, expected), (1, "fatal error: worker_child.h missing"),
                           (1, expected + "\ninternal compiler error"), (1, "unrelated C syntax error")):
            with self.subTest(code=code, text=text), self.assertRaises(RuntimeError):
                native_check.validate_opaque_rejection(code, text)

    def test_trampoline_requires_real_nonempty_noreturn_code(self):
        ranges = {"child_error": (0x100, 0x120), "child_exec": (0x200, 0x230)}
        valid = " 100: call *0x300(%rip) # 400 <syscall@GLIBC_2.2.5>\n 106: jne 110 <child_error+0x10>\n 110: ud2\n"
        self.assertTrue(native_check.validate_trampoline(valid, "child_error", ranges))
        invalid = ("Disassembly of section .text:", " 100: ret\n", " 100: jne 500 <foreign>\n 110: ud2\n",
                   " 100: call 500 <child_error_malicious>\n 110: ud2\n", " 100: jmp *%rax\n",
                   " 500: ud2\n", " 100: call 500 <malloc@GLIBC_2.2.5>\n 110: ud2\n")
        for assembly in invalid:
            with self.subTest(assembly=assembly), self.assertRaises(RuntimeError):
                native_check.validate_trampoline(assembly, "child_error", ranges)
        self.assertFalse(native_check.validate_trampoline(" 100: nop # ud2 is only a comment\n", "child_error", ranges))

    def test_clone_symbol_names_are_exactly_enumerated(self):
        for name in ("child_exec", "child_error", "child_error.cold", "child_exec.constprop.0", "child_exec.isra.2.cold"):
            self.assertIsNotNone(native_check.TRAMPOLINE_NAME.fullmatch(name))
        for name in ("child_error_malicious", "child_exec.extra", "child_exec2", "not_child_error"):
            self.assertIsNone(native_check.TRAMPOLINE_NAME.fullmatch(name))

    @unittest.skipUnless(sys.platform == "linux", "Process-group ownership check requires Linux.")
    def test_timeout_stops_owned_grandchild_before_archiving_failure(self):
        with tempfile.TemporaryDirectory(prefix="hwt-native-check-") as temporary:
            directory = Path(temporary)
            ready = directory / "grandchild.pid"
            grandchild = "import os,sys,time;open(sys.argv[1],'w').write(str(os.getpid()));time.sleep(100)"
            parent = "import subprocess,sys,time;subprocess.Popen([sys.executable,'-c',sys.argv[1],sys.argv[2]]);time.sleep(100)"
            record = {}
            with self.assertRaises(subprocess.TimeoutExpired):
                native_check.run_owned([sys.executable, "-c", parent, grandchild, str(ready)], directory,
                                       directory / "timeout.log", 2, record)
            self.assertTrue(ready.exists(), "The descendant must actually start for this fixture to qualify.")
            self.assertTrue(record.get("timedOut"))
            pid = int(ready.read_text())
            status = Path(f"/proc/{pid}/status")
            deadline = time.monotonic() + 2
            while status.exists():
                try:
                    text = status.read_text()
                except FileNotFoundError:
                    break
                state = next(line for line in text.splitlines() if line.startswith("State:"))
                if "Z (zombie)" in state:
                    break
                self.assertLess(time.monotonic(), deadline, "An owned descendant remained live after timeout cleanup.")
                time.sleep(0.01)
            self.assertNotIn("groupCleanupUnknown", record)
            self.assertLess(record["exitCode"], 0)


if __name__ == "__main__":
    unittest.main()
