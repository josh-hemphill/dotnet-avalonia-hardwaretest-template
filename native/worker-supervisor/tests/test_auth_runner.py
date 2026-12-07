import contextlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("linux_receipt_check", Path(__file__).parents[1] / "check_linux.py")
native_check = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native_check)


class FailureReceipt(unittest.TestCase):
    @unittest.skipUnless(sys.platform == "linux", "Actual Linux build/process runner required.")
    def test_malformed_oracle_after_actual_native_cases_writes_failed_receipt(self):
        actual_run = native_check.run_owned

        def corrupt_oracle(command, cwd, log, timeout, record):
            if command[-1].endswith("auth_vectors.py"):
                log.write_text("not JSON\n", encoding="utf-8")
                record.update(exitCode=0, injectedOracleOutput=True)
                return subprocess.CompletedProcess(command, 0)
            return actual_run(command, cwd, log, timeout, record)

        with tempfile.TemporaryDirectory(prefix="hwt-native-negative-") as temporary:
            output = Path(temporary) / "evidence"
            diagnostic = io.StringIO()
            with patch.object(native_check, "run_owned", corrupt_oracle), patch.object(
                    sys, "argv", ["check_linux.py", "--output", str(output)]), contextlib.redirect_stderr(diagnostic):
                result = native_check.main()
            receipt = json.loads((output / "receipt.json").read_text(encoding="utf-8"))
            self.assertEqual(result, 1)
            self.assertEqual(receipt["status"], "failed")
            self.assertIn("Expecting value", receipt["failure"])
            self.assertEqual(receipt["nativeCasesPassed"], 20)
            self.assertEqual(len(receipt["mailboxCaseIds"]), 6)
            self.assertEqual(len(receipt["authCaseIds"]), 7)
            self.assertTrue(receipt["commands"][-1]["injectedOracleOutput"])
            self.assertIn("Native checks failed", diagnostic.getvalue())


if __name__ == "__main__":
    unittest.main()
