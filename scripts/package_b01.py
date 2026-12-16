from pathlib import Path
import hashlib
from zipfile import ZipFile, ZIP_DEFLATED

root = Path(__file__).resolve().parents[1]
build = root / 'build/windows'
out = build / 'B01-r3-win7-x64.zip'
with ZipFile(build/'W04-win7-x64.zip') as base, ZipFile(out, 'w', ZIP_DEFLATED) as package:
    for name in base.namelist():
        package.writestr(name, base.read(name))
    package.writestr('run-b01.cmd', (root/'scripts/run-b01.cmd').read_text().replace('\n','\r\n'))
    for name in ('mw_storage_session.exe','test_session.exe','test_session_resilience.exe'):
        package.write(build/'bin'/name, 'b01/'+name)
print(hashlib.sha256(out.read_bytes()).hexdigest())
