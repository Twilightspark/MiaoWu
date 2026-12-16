"""Add the B09 desktop stack to the approved B08 package."""
from hashlib import sha256
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

root = Path(__file__).resolve().parents[1]
build = root / "build/windows"
out = build / "B09-r1-win7-x64.zip"
with ZipFile(build / "B08-r1-win7-x64.zip") as baseline, ZipFile(out, "w", ZIP_DEFLATED) as package:
    for name in baseline.namelist():
        package.writestr(name, baseline.read(name))
    runner = root / "scripts/run-b09.cmd"
    package.writestr(runner.name, runner.read_text().replace("\n", "\r\n"))
    for name in ("mw_system_bus.exe", "mw_desktop.exe", "mw_demo_page.exe", "mw_demo_echo.exe", "test_surface.exe"):
        source = build / "bin" / name
        package.write(source, "b09/" + source.name)
print(out.name, sha256(out.read_bytes()).hexdigest())
