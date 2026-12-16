"""Add the candidate bus and B07 SDK test to the approved B06 package."""
from hashlib import sha256
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

root = Path(__file__).resolve().parents[1]
build = root / "build/windows"
out = build / "B07-r1-win7-x64.zip"
with ZipFile(build / "B06-r1-win7-x64.zip") as baseline, ZipFile(out, "w", ZIP_DEFLATED) as package:
    for name in baseline.namelist():
        package.writestr(name, baseline.read(name))
    runner = root / "scripts/run-b07.cmd"
    package.writestr(runner.name, runner.read_text().replace("\n", "\r\n"))
    for relative in ("bin/mw_system_bus.exe", "src/kernel/test_sdk.exe"):
        source = build / relative
        package.write(source, "b07/" + source.name)
print(out.name, sha256(out.read_bytes()).hexdigest())
