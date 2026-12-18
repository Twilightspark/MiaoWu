"""Create a portable offline card acceptance kit from an existing build."""
import argparse
import hashlib
from pathlib import Path
import re
import shutil
import tempfile

from c05_package import archive


def build(binaries, output, card, suite, programs, cases, qt=None, mingw=None):
    windows = qt is not None
    if windows != (mingw is not None) or output.exists():
        raise ValueError("Choose a new archive and specify both runtime roots on Windows")
    for name in (card, suite, *programs, *cases):
        if not re.fullmatch(r"[A-Za-z0-9_-]+", name):
            raise ValueError(f"Invalid accepting program, card or case name: {name}")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as scratch:
        stage = Path(scratch)
        suffix = ".exe" if windows else ""
        for name in (*programs, suite):
            shutil.copy2(binaries / (name + suffix), stage)
        case_args = " ".join(cases)
        if windows:
            for name in ("Core", "Network", "Gui", "Widgets", "Test"):
                shutil.copy2(qt / "bin" / f"Qt5{name}.dll", stage)
            (stage / "platforms").mkdir()
            shutil.copy2(qt / "plugins/platforms/qwindows.dll", stage / "platforms")
            for name in ("libgcc_s_seh-1.dll", "libstdc++-6.dll", "libwinpthread-1.dll"):
                shutil.copy2(mingw / "bin" / name, stage)
            cmd = (
                '@echo off\r\nsetlocal\r\ncd /d "%~dp0"\r\nset "QT_QPA_PLATFORM=windows"\r\n'
                'set "PATH=%SystemRoot%\\system32;%SystemRoot%"\r\n'
                f'{suite}.exe {case_args} -o {card}-checks.txt,txt\r\nexit /b %errorlevel%\r\n'
            )
            (stage / f"run-{card.lower()}.cmd").write_bytes(cmd.encode("ascii"))
        else:
            runner = stage / f"run-{card.lower()}.sh"
            runner.write_bytes(('#!/bin/sh\ncd "$(dirname "$0")" || exit 1\n'
                                f'exec ./{suite} {case_args} -o {card}-checks.txt,txt\n').encode("ascii"))
            runner.chmod(0o755)
        inventory = "".join(f"{hashlib.sha256(p.read_bytes()).hexdigest()}  {p.relative_to(stage).as_posix()}\n"
                            for p in sorted(stage.rglob("*")) if p.is_file())
        (stage / "SHA256SUMS.txt").write_bytes(inventory.encode("ascii"))
        archive(stage, output, "windows" if windows else "linux")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binaries", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--card", required=True)
    parser.add_argument("--suite", required=True)
    parser.add_argument("--programs", nargs="+", required=True)
    parser.add_argument("--cases", nargs="*", default=[])
    parser.add_argument("--qt", type=Path)
    parser.add_argument("--mingw", type=Path)
    build(**vars(parser.parse_args()))
