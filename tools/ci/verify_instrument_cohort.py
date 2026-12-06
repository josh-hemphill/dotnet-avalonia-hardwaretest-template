#!/usr/bin/env python3
"""Verify a relocated candidate artifact before forwarding its build selection."""
import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath
import xml.etree.ElementTree as ET
import zipfile
from stage_instrument_cohort import DLLS, ROOT_NUGETS, SDK_NUGETS, VENDORS, check_nuget, load, sha

ROOT = Path(__file__).resolve().parents[2]


def contained(root, relative):
    path = PurePosixPath(relative)
    if not path.parts or path.is_absolute() or '..' in path.parts or '\\' in relative or ':' in relative:
        raise ValueError('Unsafe candidate artifact path')
    current = root
    for part in path.parts:
        current = current / part
        if current.is_symlink():
            raise ValueError('Candidate artifact cannot contain symlinks')
    if not current.is_file():
        raise ValueError('Candidate artifact member is missing: ' + relative)
    return current


def metadata_join(metadata, repository, source, source_tree, run_id, attempt, cell):
    run, job, artifact = (metadata[key] for key in ['run', 'job', 'artifact'])
    if (run['id'], run['repository']['full_name'], run['head_sha'], run['run_attempt'], run['status'], run['conclusion']) != (run_id, repository, source, attempt, 'completed', 'success'):
        raise ValueError('Intake run identity/status differs')
    if run['head_commit']['id'] != source or run['head_commit']['tree_id'] != source_tree:
        raise ValueError('Intake source tree differs')
    if (job['id'], job['run_id'], job['run_attempt'], job['name'], job['head_sha'], job['status'], job['conclusion']) != (cell['jobId'], run_id, attempt, cell['jobName'], source, 'completed', 'success'):
        raise ValueError('Intake job identity/status differs')
    if (artifact['id'], artifact['workflow_run']['id'], artifact['name'], artifact['size_in_bytes'], artifact['digest'], artifact['expired']) != (cell['artifactId'], run_id, cell['artifactName'], cell['artifactSizeBytes'], 'sha256:' + cell['artifactSha256'], False):
        raise ValueError('Intake artifact identity/status differs')
    if artifact['workflow_run']['head_sha'] != source or artifact['workflow_run']['repository_id'] != run['repository']['id']:
        raise ValueError('Intake artifact repository differs')


def verify(manifest):
    if manifest.is_symlink() or not manifest.is_file():
        raise ValueError('Candidate manifest must be a regular file')
    root = manifest.resolve().parent
    record = load(manifest)
    cohort = load(ROOT / 'tools/instruments/candidate-cohort.json')
    tools = load(ROOT / 'tools/instruments/candidate-toolchain.json')
    if record['schemaVersion'] != 1 or record['mode'] != 'qualified-artifact-candidate' or record['version'] != cohort['version'] or record['hardwareValidated'] is not False or record['toolchain'] != tools:
        raise ValueError('Candidate selection differs from this app revision')
    descriptor = contained(root, 'device-cohort.json')
    if load(descriptor) != cohort or sha(descriptor) != record['cohortSha256']:
        raise ValueError('Device descriptor differs')
    for name, digest in [('sdk-packages.json', cohort['sdkCohort']['packagesSha256']), ('root-packages.json', cohort['sdkCohort']['rootPackagesSha256'])]:
        if sha(contained(root, name)) != digest:
            raise ValueError('Original SDK inventory differs: ' + name)
    root_inventory = load(root / 'root-packages.json')
    if root_inventory['sourceCommit'] != cohort['sdkCohort']['checkoutCommit'] or root_inventory['sdkPackages'] != cohort['sdkPackages']:
        raise ValueError('Original SDK root provenance differs')
    expected = {row['package']: row['sha256'] for row in load(root / 'sdk-packages.json') if row['package'] in SDK_NUGETS}
    expected.update({row['package']: row['sha256'] for row in root_inventory['packages'] if row['package'] in ROOT_NUGETS})
    for vendor in cohort['drivers']:
        expected.update({row['package']: row['sha256'] for row in vendor['canonical']['driverPackages'] if row['package'].startswith('InstrumentComponents.')})
    names = SDK_NUGETS | ROOT_NUGETS | {'InstrumentComponents.Drivers.' + name for name in VENDORS}
    rows = record['packages']
    if len(rows) != 16 or {row['package'] for row in rows} != names or set(expected) != names:
        raise ValueError('Require exactly sixteen original declared NuGets')
    payload = {}
    paths = set()
    for row in rows:
        name = row['package']
        version = '0.1.0-alpha.1' if name in {'InstrumentComponents.IO', 'InstrumentComponents.Analysis', 'InstrumentComponents.Workflows'} else cohort['version']
        relative = 'nuget/' + name + '.' + version + '.nupkg'
        if row['file'] != relative or row['version'] != version or row['sha256'] != expected[name]:
            raise ValueError('Candidate package identity differs')
        archive = contained(root, relative)
        if sha(archive) != expected[name]:
            raise ValueError('Candidate package bytes differ')
        check_nuget(archive, name, version)
        paths.add(relative)
        if name in DLLS:
            with zipfile.ZipFile(archive) as packed:
                payload[DLLS[name]] = packed.read('lib/net8.0/' + DLLS[name])
    if {p.relative_to(root).as_posix() for p in (root / 'nuget').rglob('*') if p.is_file() or p.is_symlink()} != paths:
        raise ValueError('Candidate feed contains additional or missing files')
    if record['nugetConfig'] != 'NuGet.Config':
        raise ValueError('Candidate must use its fixed local configuration')
    config = ET.parse(contained(root, record['nugetConfig'])).getroot()
    if [element.tag for element in config] != ['packageSources', 'packageSourceMapping']:
        raise ValueError('Unexpected restore configuration sections')
    if [(entry.tag, entry.attrib) for entry in config[0]] != [('clear', {}), ('add', {'key': 'instrument-cohort', 'value': 'nuget'}), ('add', {'key': 'nuget.org', 'value': 'https://api.nuget.org/v3/index.json'})]:
        raise ValueError('Candidate restore sources differ')
    if [(source.attrib, [(entry.tag, entry.attrib) for entry in source]) for source in config[1]] != [({'key': 'instrument-cohort'}, [('package', {'pattern': 'InstrumentComponents*'})]), ({'key': 'nuget.org'}, [('package', {'pattern': '*'})])]:
        raise ValueError('Candidate restore mapping differs')
    tap = record['tapPackage']
    name = 'InstrumentComponents.OpenTap.' + cohort['version'] + '.TapPackage'
    if (tap['name'], tap['file'], tap['version']) != (name, name, cohort['version']):
        raise ValueError('Candidate TAP identity differs')
    archive = contained(root, name)
    if sha(archive) != tap['sha256']:
        raise ValueError('Candidate TAP transfer digest differs')
    with zipfile.ZipFile(archive) as packed:
        manifest_name = 'Packages/InstrumentComponents.OpenTap/package.xml'
        if len(packed.infolist()) != 6 or set(packed.namelist()) != set(payload) | {manifest_name}:
            raise ValueError('Candidate TAP member roster differs')
        for member in packed.infolist():
            maximum = 1024 * 1024 if member.filename == manifest_name else len(payload[member.filename])
            if member.file_size > maximum or (member.filename != manifest_name and member.file_size != maximum) or member.flag_bits & 1:
                raise ValueError('Candidate TAP member size/encryption differs')
        for filename, data in payload.items():
            if packed.read(filename) != data:
                raise ValueError('Candidate TAP DLL differs from authenticated original NuGet: ' + filename)
        manifest_bytes = packed.read(manifest_name)
        if b'<!DOCTYPE' in manifest_bytes.upper():
            raise ValueError('Candidate metadata cannot declare a document type')
        metadata = ET.fromstring(manifest_bytes)
        if metadata.attrib.get('Name') != 'InstrumentComponents.OpenTap' or metadata.attrib.get('Version') != cohort['version'] or metadata.attrib.get('Architecture') != 'AnyCPU' or metadata.attrib.get('OS') != 'Windows,Linux,MacOS':
            raise ValueError('Candidate TAP metadata identity differs')
        if any(element.tag.split('}')[-1] not in {'Hash', 'Description', 'Dependencies', 'Owner', 'Files'} for element in metadata):
            raise ValueError('Unexpected candidate package operation')
        files = metadata.findall('./{*}Files/{*}File')
        if len(files) != 5 or {file.attrib.get('Path') for file in files} != set(payload):
            raise ValueError('Candidate TAP metadata payload differs')
        for file in files:
            hashes = file.findall('./{*}Hash')
            if len(hashes) != 1 or (hashes[0].text or '').upper() != hashlib.sha1(payload[file.attrib['Path']]).hexdigest().upper():
                raise ValueError('Candidate TAP manifest member hash differs')
        dependencies = metadata.findall('./{*}Dependencies/{*}PackageDependency')
        if len(dependencies) != 1 or dependencies[0].attrib != {'Package': 'OpenTAP', 'Version': '^9.32.0'}:
            raise ValueError('Candidate TAP dependency differs')
    if record['payloadSha256'] != {name: hashlib.sha256(data).hexdigest() for name, data in payload.items()} or sha(contained(root, 'package-create.log')) != record['packagerLogSha256']:
        raise ValueError('Candidate packager receipt differs')
    for filename, field in [('sdk-intake-receipt.json', 'sdkIntakeSha256'), ('device-intake-receipt.json', 'deviceIntakeSha256')]:
        if sha(contained(root, filename)) != record[field]:
            raise ValueError('Candidate intake receipt digest differs')
    sdk_descriptor = contained(root, 'sdk-cohort.json')
    sdk_intake = load(root / 'sdk-intake-receipt.json')
    if load(sdk_descriptor) != cohort['sdkCohort'] or hashlib.sha256(sdk_descriptor.read_bytes().replace(b'\r\n', b'\n')).hexdigest() != cohort['sdkCohortSha256'] or sdk_intake['producer'] != cohort['sdkCohort'] or sdk_intake['lockSha256'] != sha(sdk_descriptor):
        raise ValueError('Candidate SDK intake joins differ')
    sdk = cohort['sdkCohort']
    metadata_join(sdk_intake['verifiedMetadata'], sdk['repository'], sdk['sourceCommit'], sdk['sourceTree'], sdk['runId'], sdk['runAttempt'], sdk)
    device_intake = load(root / 'device-intake-receipt.json')
    if device_intake['cohortSha256'] != sha(descriptor) or {row['vendor'] for row in device_intake['drivers']} != {v.lower() for v in VENDORS}:
        raise ValueError('Candidate device intake joins differ')
    if device_intake['hardwareValidated'] is not False or len(device_intake['drivers']) != 5:
        raise ValueError('Candidate device intake claims or roster differ')
    for declared in cohort['drivers']:
        rows = [row for row in device_intake['drivers'] if row['vendor'] == declared['vendor']]
        if len(rows) != 1:
            raise ValueError('Candidate device intake duplicate identity')
        receipt = rows[0]
        if receipt['sourceCommit'] != declared['sourceCommit'] or receipt['canonical'] != declared['canonical'] or len(receipt['verifiedMetadata']) != 4:
            raise ValueError('Candidate device intake source/selection differs')
        for cell in declared['cells']:
            cells = [row for row in receipt['verifiedMetadata'] if row['job']['id'] == cell['jobId']]
            if len(cells) != 1:
                raise ValueError('Candidate device intake qualification job missing')
            actual = cells[0]
            metadata_join(actual, declared['repository'], declared['sourceCommit'], declared['sourceTree'], declared['runId'], declared['runAttempt'], cell)
            if actual['source']['sha'] != declared['sourceCommit'] or actual['source']['commit']['tree']['sha'] != declared['sourceTree'] or actual['checkout']['sha'] != cell['checkoutCommit'] or actual['checkout']['commit']['tree']['sha'] != cell['checkoutTree']:
                raise ValueError('Candidate device checkout/source tree differs')
    return dict(cohortSha256=record['cohortSha256'], name=name, version=cohort['version'], sha256=tap['sha256'], archive=str(archive), nugetConfig=str(root / 'NuGet.Config'), manifest=str(manifest.resolve()), candidate=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--manifest', type=Path, required=True)
    args = parser.parse_args()
    print(json.dumps(verify(args.manifest)))


if __name__ == '__main__':
    main()
