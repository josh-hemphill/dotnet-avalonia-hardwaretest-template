#!/usr/bin/env python3
"""Stage qualified original NuGets and package their exact neutral OpenTAP DLLs.

Requires authenticated SDK/device intake directories. No SDK or driver source is
compiled or repacked. Only the separately verified OpenTAP packager creates the
TAP envelope; each enclosed DLL must match its original NuGet member byte for byte.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import shutil
import stat
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile

SDK_NUGETS = {'InstrumentComponents', 'InstrumentComponents.Abstractions', 'InstrumentComponents.Runtime', 'InstrumentComponents.Scpi', 'InstrumentComponents.TestKit', 'InstrumentComponents.IO', 'InstrumentComponents.Analysis', 'InstrumentComponents.Workflows'}
ROOT_NUGETS = {'InstrumentComponents.Visa', 'InstrumentComponents.OpenTap', 'InstrumentComponents.OpenTap.Visa'}
VENDORS = {'Keysight', 'Keithley', 'Rigol', 'Siglent', 'Tektronix'}
DLLS = {'InstrumentComponents.OpenTap': 'InstrumentComponents.OpenTap.dll', 'InstrumentComponents': 'InstrumentComponents.dll', 'InstrumentComponents.Abstractions': 'InstrumentComponents.Abstractions.dll', 'InstrumentComponents.Runtime': 'InstrumentComponents.Runtime.dll', 'InstrumentComponents.Workflows': 'InstrumentComponents.Workflows.dll'}


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def load(path):
    return json.loads(path.read_text(encoding='utf-8'))


def original(directory, record):
    name = PurePosixPath((record.get('archive') or record['file']).replace('\\', '/')).name
    matches = list(directory.rglob(name))
    if len(matches) != 1 or matches[0].is_symlink() or sha(matches[0]) != record['sha256']:
        raise ValueError('Original package identity/hash differs: ' + record['package'])
    return matches[0]


def check_nuget(archive, name, version):
    with zipfile.ZipFile(archive) as packed:
        members = packed.namelist()
        if len(members) != len(set(members)):
            raise ValueError('Duplicate NuGet member')
        nuspec = [member for member in members if member.endswith('.nuspec')]
        if len(nuspec) != 1:
            raise ValueError('Missing or ambiguous NuGet identity')
        metadata = ET.fromstring(packed.read(nuspec[0])).find('.//{*}metadata')
        if metadata.findtext('{*}id') != name or metadata.findtext('{*}version') != version:
            raise ValueError('NuGet package identity/version differs')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ['sdk', 'devices', 'lock', 'toolchain-lock', 'opentap-nuget', 'package-definition', 'output']:
        parser.add_argument('--' + name, type=Path, required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    if output.exists():
        raise ValueError('Choose a new candidate staging directory')
    cohort = load(args.lock)
    tools = load(args.toolchain_lock)
    if {row['vendor'].title() for row in cohort['drivers']} != VENDORS or len(cohort['drivers']) != 5:
        raise ValueError('The app requires exactly the qualified five-vendor cohort')
    sdk_descriptor = args.sdk / 'sdk-cohort.json'
    if load(sdk_descriptor) != cohort['sdkCohort'] or hashlib.sha256(sdk_descriptor.read_bytes().replace(b'\r\n', b'\n')).hexdigest() != cohort['sdkCohortSha256']:
        raise ValueError('Selected SDK differs from app cohort')
    sdk_intake = load(args.sdk / 'intake-receipt.json')
    if sdk_intake['producer'] != cohort['sdkCohort'] or sdk_intake['lockSha256'] != sha(sdk_descriptor):
        raise ValueError('SDK intake receipt differs')
    if load(args.devices / 'device-cohort.json') != cohort or load(args.devices / 'intake-receipt.json')['cohortSha256'] != sha(args.devices / 'device-cohort.json'):
        raise ValueError('Device intake differs from selected cohort')
    if sha(args.opentap_nuget) != tools['openTapNugetSha256']:
        raise ValueError('OpenTAP packager archive differs from pinned toolchain')
    check_nuget(args.opentap_nuget, 'OpenTAP', tools['openTapVersion'])
    if hashlib.sha256(args.package_definition.read_bytes().replace(b'\r\n', b'\n')).hexdigest() != tools['packageDefinitionSha256'] or tools['packageDefinitionSourceCommit'] != cohort['sdkCohort']['sourceCommit']:
        raise ValueError('OpenTAP definition differs from qualified SDK source')
    if sha(args.sdk / 'packages.json') != cohort['sdkCohort']['packagesSha256'] or sha(args.sdk / 'root-packages/packages.json') != cohort['sdkCohort']['rootPackagesSha256']:
        raise ValueError('SDK original archive inventories differ')
    top = load(args.sdk / 'packages.json')
    root = load(args.sdk / 'root-packages/packages.json')
    if root['sdkPackages'] != cohort['sdkPackages']:
        raise ValueError('SDK dependency map differs')
    rows = [(args.sdk, row) for row in top if row['package'] in SDK_NUGETS]
    rows += [(args.sdk / 'root-packages', row) for row in root['packages'] if row['package'] in ROOT_NUGETS]
    for device in cohort['drivers']:
        directory = args.devices / device['vendor']
        inventory = load(directory / 'packages.json')
        if inventory['sdkPackages'] != cohort['sdkPackages'] or inventory['driverPackages'] != device['canonical']['driverPackages']:
            raise ValueError('Device original package inventory differs')
        rows += [(directory, row) for row in inventory['driverPackages'] if row['package'].startswith('InstrumentComponents.')]
    expected = SDK_NUGETS | ROOT_NUGETS | {'InstrumentComponents.Drivers.' + vendor for vendor in VENDORS}
    if len(rows) != 16 or {row['package'] for _, row in rows} != expected:
        raise ValueError('App cohort must contain exactly sixteen distinct original NuGets')
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='instrument-stage-', dir=output.parent) as temporary:
        temporary = Path(temporary)
        staged = temporary / 'candidate'
        feed = staged / 'nuget'
        feed.mkdir(parents=True)
        cli = temporary / 'packager'
        cli.mkdir()
        records = []
        payload = {}
        for directory, row in rows:
            package = row['package']
            archive = original(directory, row)
            version = '0.1.0-alpha.1' if package in {'InstrumentComponents.IO', 'InstrumentComponents.Analysis', 'InstrumentComponents.Workflows'} else cohort['version']
            check_nuget(archive, package, version)
            target = feed / (package + '.' + version + '.nupkg')
            shutil.copyfile(archive, target)
            records.append(dict(package=package, version=version, file='nuget/' + target.name, sha256=sha(target)))
            if package in DLLS:
                with zipfile.ZipFile(archive) as packed:
                    payload[DLLS[package]] = packed.read('lib/net8.0/' + DLLS[package])
        with zipfile.ZipFile(args.opentap_nuget) as packed:
            prefix = 'build/runtimes/linux-x64/'
            members = [member for member in packed.infolist() if member.filename.startswith(prefix) and not member.is_dir()]
            if len(members) > 1024 or sum(member.file_size for member in members) > 128 * 1024**2:
                raise ValueError('OpenTAP packager exceeds extraction bounds')
            seen = set()
            for member in members:
                relative = PurePosixPath(member.filename[len(prefix):])
                if not relative.parts or relative.is_absolute() or '..' in relative.parts or '\\' in member.filename or ':' in member.filename or stat.S_ISLNK(member.external_attr >> 16) or relative.as_posix().casefold() in seen:
                    raise ValueError('Unsafe packager member')
                seen.add(relative.as_posix().casefold())
                target = cli.joinpath(*relative.parts)
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(packed.read(member))
        for name, data in payload.items():
            (cli / name).write_bytes(data)
        definition = cli / 'package.xml'
        definition.write_bytes(args.package_definition.read_bytes())
        archive_name = 'InstrumentComponents.OpenTap.' + cohort['version'] + '.TapPackage'
        archive = staged / archive_name
        command = ['dotnet', str(cli / 'tap.dll'), 'package', 'create', str(definition), '-o', str(archive)]
        environment = dict(os.environ, DOTNET_ROLL_FORWARD='Major')
        with (staged / 'package-create.log').open('w', encoding='utf-8') as log:
            subprocess.run(command, cwd=cli, env=environment, stdout=log, stderr=subprocess.STDOUT, timeout=120, check=True)
        with zipfile.ZipFile(archive) as packed:
            manifest = 'Packages/InstrumentComponents.OpenTap/package.xml'
            if set(packed.namelist()) != set(payload) | {manifest} or len(packed.namelist()) != 6:
                raise ValueError('Packager added or removed library members')
            for name, data in payload.items():
                if packed.read(name) != data:
                    raise ValueError('Packager changed original NuGet assembly bytes: ' + name)
            metadata = ET.fromstring(packed.read(manifest))
            if metadata.attrib.get('Name') != 'InstrumentComponents.OpenTap' or metadata.attrib.get('Version') != cohort['version']:
                raise ValueError('Created package identity differs')
        configuration = ET.Element('configuration')
        sources = ET.SubElement(configuration, 'packageSources')
        ET.SubElement(sources, 'clear')
        ET.SubElement(sources, 'add', key='instrument-cohort', value='nuget')
        ET.SubElement(sources, 'add', key='nuget.org', value='https://api.nuget.org/v3/index.json')
        mapping = ET.SubElement(configuration, 'packageSourceMapping')
        selected = ET.SubElement(mapping, 'packageSource', key='instrument-cohort')
        ET.SubElement(selected, 'package', pattern='InstrumentComponents*')
        third_party = ET.SubElement(mapping, 'packageSource', key='nuget.org')
        ET.SubElement(third_party, 'package', pattern='*')
        ET.ElementTree(configuration).write(staged / 'NuGet.Config', encoding='utf-8', xml_declaration=True)
        shutil.copyfile(args.devices / 'device-cohort.json', staged / 'device-cohort.json')
        shutil.copyfile(args.sdk / 'sdk-cohort.json', staged / 'sdk-cohort.json')
        shutil.copyfile(args.sdk / 'packages.json', staged / 'sdk-packages.json')
        shutil.copyfile(args.sdk / 'root-packages/packages.json', staged / 'root-packages.json')
        shutil.copyfile(args.sdk / 'intake-receipt.json', staged / 'sdk-intake-receipt.json')
        shutil.copyfile(args.devices / 'intake-receipt.json', staged / 'device-intake-receipt.json')
        result = dict(schemaVersion=1, mode='qualified-artifact-candidate', version=cohort['version'], cohortSha256=sha(args.devices / 'device-cohort.json'),
            nugetConfig='NuGet.Config', packages=records, tapPackage=dict(name=archive_name, file=archive_name, version=cohort['version'], sha256=sha(archive)),
            payloadSha256={name: hashlib.sha256(data).hexdigest() for name, data in payload.items()},
            sdkIntakeSha256=sha(args.sdk / 'intake-receipt.json'), deviceIntakeSha256=sha(args.devices / 'intake-receipt.json'),
            toolchain=tools, packagerLogSha256=sha(staged / 'package-create.log'), hardwareValidated=False)
        (staged / 'candidate.json').write_text(json.dumps(result, indent=2) + '\n', encoding='utf-8')
        staged.rename(output)
    print('PASS original sixteen NuGets and byte-identical five-DLL OpenTAP envelope', flush=True)


if __name__ == '__main__':
    main()
