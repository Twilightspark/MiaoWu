"""Stage the native workbench preview and compile its Windows installer."""

import argparse
import hashlib
from pathlib import Path
import shutil
import subprocess

from windows_install_update import write_update_files


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", required=True, type=Path)
    parser.add_argument("--qt", required=True, type=Path)
    parser.add_argument("--mingw", required=True, type=Path)
    parser.add_argument("--makensis", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--local-test", action="store_true",
                        help="Build the isolated current-user test package without elevation")
    args = parser.parse_args()

    root = Path(__file__).resolve().parents[1]
    fonts = root / "src/plugins/ui/workbench/fonts"
    out = args.out.resolve()
    payload = out / "payload"
    payload.mkdir(parents=True, exist_ok=True)
    files = {
        "mw_workbench_preview.exe": args.bin / "mw_workbench_preview.exe",
        "platforms/qwindows.dll": args.qt / "plugins/platforms/qwindows.dll",
        "MiSans-LICENSE.pdf": fonts / "MiSans-LICENSE.pdf",
        "MiSans-NOTICE.txt": fonts / "NOTICE.txt",
        "LICENSE.txt": root / "LICENSE",
    }
    for module in ("Qt5Core", "Qt5Gui", "Qt5Widgets"):
        files[f"{module}.dll"] = args.qt / "bin" / f"{module}.dll"
    for runtime in ("libgcc_s_seh-1", "libstdc++-6", "libwinpthread-1"):
        files[f"{runtime}.dll"] = args.mingw / f"{runtime}.dll"
    for name, source in files.items():
        target = payload / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, target)
    if {path.relative_to(payload).as_posix() for path in payload.rglob("*") if path.is_file()} != files.keys():
        raise ValueError("Unexpected files in the installer payload")

    manifest = []
    uninstall = []
    for name in sorted(files):
        with (payload / name).open("rb") as stream:
            manifest.append(f"{hashlib.file_digest(stream, 'sha256').hexdigest()}  {name}\n")
        if name != "mw_workbench_preview.exe":
            windows_name = name.replace("/", "\\")
            uninstall.append(f'  Delete "$INSTDIR\\{windows_name}"\n')
    (out / "SHA256SUMS.txt").write_text("".join(manifest), encoding="ascii")
    (out / "uninstall-files.nsh").write_text(
        "".join(uninstall) + '  RMDir "$INSTDIR\\platforms"\n', encoding="ascii")
    shutil.copyfile(root / "assets/MiaoWu.ico", out / "MiaoWu.ico")
    write_update_files(out, files)
    template = Path(__file__).with_suffix(".nsi").read_text(encoding="utf-8")
    (out / "setup.nsi").write_text(template, encoding="utf-8-sig")
    compile_flags = ["/DLOCAL_TEST"] if args.local_test else []
    subprocess.run([args.makensis.resolve(), "/V3", *compile_flags, "setup.nsi"], cwd=out, check=True)
    suffix = "-LocalTest" if args.local_test else ""
    installer = out / f"MiaoWu-Workbench-Preview{suffix}-Setup-x64.exe"
    with installer.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    installer.with_suffix(".exe.sha256").write_text(f"{digest}  {installer.name}\n", encoding="ascii")
    print(installer)


if __name__ == "__main__":
    main()
