"""Portable raw ZIP structure regressions; synthetic files, no package execution."""
import struct
import tempfile
import unittest
import zipfile
from pathlib import Path
from verify_instrument_cohort import validate_tap_structure

class ArchiveStructure(unittest.TestCase):
    def archive(self, root):
        path=root/'candidate.zip'
        with zipfile.ZipFile(path,'w',compression=zipfile.ZIP_DEFLATED) as packed:
            for index in range(6):packed.writestr(f'file{index}',b'unchanged payload')
        return path
    def test_valid_fixed_file_envelope(self):
        with tempfile.TemporaryDirectory() as temp:validate_tap_structure(self.archive(Path(temp)))
    def test_raw_type_local_name_method_crc_and_overlap_negatives(self):
        def replace(data,location,size,value):
            result=bytearray(data);result[location:location+size]=value;return result
        with tempfile.TemporaryDirectory() as temp:
            path=self.archive(Path(temp));original=path.read_bytes()
            central=original.index(b'PK\x01\x02');local=original.index(b'PK\x03\x04')
            variants=[
                replace(original,central+38,4,struct.pack('<I',(0xa000|0o777)<<16)),
                replace(original,central+38,4,struct.pack('<I',0x10)),
                replace(original,local+30,1,b'X'),
                replace(original,local+8,2,struct.pack('<H',0)),
                replace(original,local+14,4,struct.pack('<I',0)),
                replace(original,central+42,4,struct.pack('<I',1)),
                replace(original,len(original)-22+16,4,struct.pack('<I',0)),
            ]
            for index,data in enumerate(variants):
                with self.subTest(index=index):
                    path.write_bytes(data)
                    with self.assertRaises(ValueError):validate_tap_structure(path)
    def test_declared_descriptors_or_unsupported_flags_cannot_be_invented(self):
        with tempfile.TemporaryDirectory() as temp:
            path=self.archive(Path(temp));original=path.read_bytes();central=original.index(b'PK\x01\x02')
            for flag in [1,8,64,2048]:
                data=bytearray(original);struct.pack_into('<H',data,6,flag);struct.pack_into('<H',data,central+8,flag);path.write_bytes(data)
                with self.subTest(flag=flag),self.assertRaises(ValueError):validate_tap_structure(path)
    def test_duplicate_local_record_intervals_are_rejected_by_overlap_oracle(self):
        with tempfile.TemporaryDirectory() as temp:
            path=self.archive(Path(temp));data=bytearray(path.read_bytes());first=data.index(b'PK\x01\x02');second=data.index(b'PK\x01\x02',first+4)
            third=data.index(b'PK\x01\x02',second+4);self.assertEqual(second-first,third-second)
            data[second:third]=data[first:second];path.write_bytes(data)
            with self.assertRaisesRegex(ValueError,'overlap'):validate_tap_structure(path)

    def test_original_separator_normalization_is_never_accepted(self):
        with tempfile.TemporaryDirectory() as temp:
            path=self.archive(Path(temp))
            path.write_bytes(path.read_bytes().replace(b'file0',b'a\\b00'))
            with self.assertRaises(ValueError):validate_tap_structure(path)

if __name__=='__main__':unittest.main()
