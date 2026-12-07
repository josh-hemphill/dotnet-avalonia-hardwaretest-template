import importlib.util
from pathlib import Path
import struct
import sys
import unittest

sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("windows_native_check", Path(__file__).parents[1] / "check_windows.py")
native_check = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native_check)


class PeQualificationOracle(unittest.TestCase):
    def test_header_parser_requires_each_actual_machine_and_protection_field(self):
        # A synthetic header checks parser behavior only, never execution proof.
        header = bytearray(512)
        header[:2] = b"MZ"
        struct.pack_into("<I", header, 60, 64)
        header[64:68] = b"PE\0\0"
        struct.pack_into("<HHIIIHH", header, 68, 0x8664, 1, 0, 0, 0, 240, 0x22)
        struct.pack_into("<H", header, 88, 0x20B)
        struct.pack_into("<H", header, 158, 0xC160)
        self.assertEqual(native_check.validate_pe(header)["dllCharacteristics"], 0xC160)
        for bit in (0x0020, 0x0040, 0x0100, 0x4000):
            changed = bytearray(header)
            struct.pack_into("<H", changed, 158, 0xC160 & ~bit)
            with self.subTest(missing=bit), self.assertRaises(RuntimeError):
                native_check.validate_pe(changed)
        invalid = [b"", header[:63], header[:87], header[:300]]
        for offset, value in ((0, 0), (64, 0), (68, 0x014C), (70, 0), (84, 1), (86, 0), (88, 0x10B)):
            changed = bytearray(header)
            struct.pack_into("<H", changed, offset, value)
            invalid.append(changed)
        changed = bytearray(header)
        struct.pack_into("<I", changed, 60, 0xFFFFFFFF)
        invalid.append(changed)
        for index, data in enumerate(invalid):
            with self.subTest(invalid=index), self.assertRaises(RuntimeError):
                native_check.validate_pe(data)


if __name__ == "__main__":
    unittest.main()
