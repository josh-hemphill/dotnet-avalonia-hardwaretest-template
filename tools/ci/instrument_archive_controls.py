#!/usr/bin/env python3
"""Create inert header-only variants and require the production Python gate to refuse.

The caller nominates each new outer digest to the real MSBuild task so its
structure validator, rather than the transfer checksum, is exercised too.
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import zipfile
from verify_instrument_cohort import validate_tap_structure


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--archive',type=Path,required=True)
    parser.add_argument('--output',type=Path,required=True)
    args=parser.parse_args()
    central=validate_tap_structure(args.archive)
    original=args.archive.read_bytes()
    with zipfile.ZipFile(args.archive) as packed:
        manifest=packed.getinfo('Packages/InstrumentComponents.OpenTap/package.xml')
        local=manifest.header_offset
    name=manifest.orig_filename.encode('ascii')
    while True:
        name_size,extra_size,comment_size=struct.unpack_from('<3H',original,central+28)
        if original[central+46:central+46+name_size]==name:break
        central+=46+name_size+extra_size+comment_size
    variants={}
    def edit(label,changes):
        data=bytearray(original)
        for offset,value in changes:data[offset:offset+len(value)]=value
        variants[label]=data
    slash=name.index(b'/')
    edit('local-name-disagreement',[(local+30+slash,b'\\')])
    edit('paired-separator-normalization',[(local+30+slash,b'\\'),(central+46+slash,b'\\')])
    edit('symlink-entry',[(central+38,struct.pack('<I',(0xa000|0o777)<<16))])
    edit('dos-directory-entry',[(central+38,struct.pack('<I',0x10))])
    method=struct.unpack_from('<H',original,central+10)[0]
    edit('local-compression-disagreement',[(local+8,struct.pack('<H',0 if method else 8))])
    for label,flag in [('missing-data-descriptor',8),('unsupported-strong-encryption',64)]:
        edit(label,[(local+6,struct.pack('<H',flag)),(central+8,struct.pack('<H',flag))])
    args.output.mkdir(parents=True,exist_ok=False)
    records=[]
    for label,data in variants.items():
        path=args.output/(label+'.TapPackage');path.write_bytes(data)
        try:validate_tap_structure(path)
        except ValueError:pass
        else:raise ValueError('Production Python validator accepted '+label)
        records.append({'name':label,'file':str(path.resolve()),'sha256':hashlib.sha256(data).hexdigest(),'pythonRejected':True})
    print(json.dumps(records))

if __name__=='__main__':main()
