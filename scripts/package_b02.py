"""Package the current B02 binaries alongside the approved A and B01 baseline."""
from hashlib import sha256
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

root = Path(__file__).resolve().parents[1]
build = root / 'build/windows'
out = build / 'B02-r1-win7-x64.zip'
with ZipFile(build / 'B01-r3-win7-x64.zip') as baseline:
    # B02 was tested with these executable versions and no shared-runtime changes.
    for name in ('mw_system_bus.exe', 'mw_process_guard.exe'):
        if baseline.read(name) != (build / 'bin' / name).read_bytes():
            raise SystemExit(f'Rebuild baseline for new {name}')
    with ZipFile(out, 'w', ZIP_DEFLATED) as package:
        for name in baseline.namelist():
            package.writestr(name, baseline.read(name))
        runner = root / 'scripts/run-b02.cmd'
        package.writestr(runner.name, runner.read_text().replace('\n', '\r\n'))
        for name in ('mw_model_provider.exe', 'mw_model_gateway.exe', 'test_model.exe'):
            package.write(build / 'bin' / name, 'b02/' + name)
print(out.name, sha256(out.read_bytes()).hexdigest())
