"""Package the B06 Windows checks with the approved B05 baseline."""
from hashlib import sha256
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

root = Path(__file__).resolve().parents[1]
build = root / 'build/windows'
out = build / 'B06-r1-win7-x64.zip'
with ZipFile(build / 'B05-r1-win7-x64.zip') as baseline:
    for path in ('mw_system_bus.exe', 'mw_process_guard.exe', 'b01/mw_storage_session.exe'):
        if baseline.read(path) != (build / 'bin' / Path(path).name).read_bytes():
            raise SystemExit(f'Rebuild baseline for new {path}')
    with ZipFile(out, 'w', ZIP_DEFLATED) as package:
        for name in baseline.namelist():
            package.writestr(name, baseline.read(name))
        runner = root / 'scripts/run-b06.cmd'
        package.writestr(runner.name, runner.read_text().replace('\n', '\r\n'))
        for name in ('mw_skill_local.exe', 'mw_agent_default.exe', 'test_skill.exe'):
            package.write(build / 'bin' / name, 'b06/' + name)
print(out.name, sha256(out.read_bytes()).hexdigest())
