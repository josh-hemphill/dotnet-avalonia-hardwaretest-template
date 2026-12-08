"""Generate explicit request constructors from the pinned public SDK source, never runtime reflection.
Usage: python3 tools/instruments/generate-requests.py /path/to/instrument-components-v0.4.0-alpha.3
"""
import argparse
import json
import hashlib
import re
import sys
from pathlib import Path
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('sdk', type=Path)
parser.add_argument('--check', action='store_true')
options = parser.parse_args()
source = options.sdk / 'dotnet/src/InstrumentComponents.Abstractions/CatalogGenerated.cs'
version = json.loads((options.sdk / 'spec/driver-sdk-release.json').read_text())['version']
text = source.read_text()
requests = re.findall(r'public sealed record (\w+)Request\(([^)]*)\)', text)
parsers = {
    'double?': 'Optional', 'double': 'Number', 'uint': 'Unsigned',
    'bool': 'Boolean', 'string': 'Text', 'ChannelSelection': 'Selection',
}
parsers.update({name: f'EnumValue<{name}>' for name in re.findall(r'^public enum (\w+)', text, re.M)})

lines = [f'// Generated from Instrument Components {version} CatalogGenerated.cs.', '// Source SHA256: ' + hashlib.sha256(source.read_bytes()).hexdigest(), 'using InstrumentComponents.Drivers.Catalog;', '', 'namespace HardwareTest.OpenTap.Plugins.Instruments;', '', 'public static partial class DeviceOperationRequests', '{', '    private static CatalogRequest Construct(string operation, Dictionary<string, string> values) => operation switch', '    {']
for name, arguments in requests:
    params = [p.strip().split(' ') for p in arguments.split(',') if p.strip()]
    block = text.split(f'public sealed record {name}Request(', 1)[1].split('public sealed record ', 1)[0]
    keys = re.findall(r'\["([^"]+)"\] = Argument\.', block)
    args = ', '.join(f'{parsers[t]}(values, "{key}")' for (t, n), key in zip(params, keys, strict=True))
    lines.append(f'        "{name}" => new {name}Request({args}),')
lines += ['        _ => throw new ArgumentException($"Unknown operation: {operation}.")', '    };', '}']
output = Path('src/HardwareTest.OpenTap.Plugins.Instruments/DeviceOperationRequests.g.cs')
generated = '\n'.join(lines) + '\n'
operation_block = text.split('public enum CatalogOperation {', 1)[1].split('}', 1)[0]
operations = {name.strip() for name in operation_block.split(',') if name.strip()}
if operations != {name for name, _ in requests}:
    raise SystemExit('SDK operation and request constructor sets differ')
if options.check:
    if output.read_text() != generated:
        raise SystemExit('Generated requests are stale; regenerate against the exact SDK checkout')
else:
    output.write_text(generated)
print(f'PASS {len(requests)} generated request constructors; SDK {version}; check={options.check}')
