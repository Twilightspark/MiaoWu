"""Assemble the standalone F08 artifact review and publication acceptance kit."""
import argparse
import hashlib
from pathlib import Path
import shutil
import tempfile

from c05_package import archive


def package(binaries, output, qt=None, mingw=None):
    windows = qt is not None
    if windows != (mingw is not None) or output.exists():
        raise ValueError("Choose a fresh archive and specify both runtime roots on Windows")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as scratch:
        stage = Path(scratch)
        suffix = ".exe" if windows else ""
        for name in ("mw_storage_artifact", "mw_ui_artifacts", "mw_system_bus",
                     "mw_process_guard", "verify_artifact"):
            shutil.copy2(binaries / (name + suffix), stage)
        if windows:
            for name in ("Core", "Network", "Gui", "Widgets", "Test"):
                shutil.copy2(qt / "bin" / f"Qt5{name}.dll", stage)
            for name in ("libgcc_s_seh-1.dll", "libstdc++-6.dll", "libwinpthread-1.dll"):
                shutil.copy2(mingw / "bin" / name, stage)
            (stage / "platforms").mkdir()
            shutil.copy2(qt / "plugins/platforms/qwindows.dll", stage / "platforms")
            (stage / "run-f08.cmd").write_bytes(
                b'@echo off\r\nsetlocal\r\ncd /d "%~dp0"\r\nset "QT_QPA_PLATFORM=windows"\r\n'
                b'set "PATH=%SystemRoot%\\system32;%SystemRoot%"\r\n'
                b'verify_artifact.exe -o F08-artifact.txt,txt\r\nexit /b %errorlevel%\r\n')
        else:
            runner = stage / "run-f08.sh"
            runner.write_bytes(b'#!/bin/sh\ncd "$(dirname "$0")" || exit 1\n'
                               b'exec ./verify_artifact -o F08-artifact.txt,txt\n')
            runner.chmod(0o755)
        inventory = "".join(f"{hashlib.sha256(p.read_bytes()).hexdigest()}  {p.relative_to(stage).as_posix()}\n"
                            for p in sorted(stage.rglob("*")) if p.is_file())
        (stage / "SHA256SUMS.txt").write_bytes(inventory.encode("ascii"))
        archive(stage, output, "windows" if windows else "linux")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binaries", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--qt", type=Path)
    parser.add_argument("--mingw", type=Path)
    package(**vars(parser.parse_args()))
