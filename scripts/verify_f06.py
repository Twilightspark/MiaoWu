"""Assemble the opt-in F06 task view and its offline acceptance package."""

import argparse
from copy import deepcopy
import json
from pathlib import Path
import shutil
import tempfile

from c05_package import archive, manifest, write_json
from d_capabilities import sha
from f04_work_package import attach, options
from verify_f05 import package as task_package


def package(base, binaries, output, approval, project, tls, qt_test, check):
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new output directory")
    with tempfile.TemporaryDirectory(prefix=".f06-", dir=output.parent) as temp:
        stage = Path(temp) / "candidate"
        platform = task_package(base, binaries, stage, approval, project, tls, qt_test)
        win = platform == "windows"
        suffix = ".exe" if win else ""
        kernel = "mw_kernel" + suffix
        shutil.copy2(binaries / kernel, stage / kernel)
        profile = json.loads((stage / "profile-f05-work.json").read_bytes())
        rows = profile["packages"]
        for slot, source, entry in (("store", "mw_storage_context", "mw_storage_context"),
                                    ("desktop", "mw_desktop", "mw_task_desktop")):
            shutil.copy2(binaries / (source + suffix), stage / (entry + suffix))
            rows[slot]["manifest"]["entry"] = entry + suffix
            rows[slot]["sha256"] = sha(stage / (entry + suffix))
        services = ["session.context@1", "session.manage@1"]
        rows["store"]["manifest"]["provides"].extend(services)
        rows["store"]["grants"]["provide"].extend(services)
        rows["agent"]["options"].update(options(**{"task-read": "on"}))
        rows["chat"]["options"].update(options(tasks="on", manage="on"))
        attach(profile, "chat", "agent", "taskControl", "work.control@1")
        attach(profile, "chat", "tasks", "taskRead", "task.read@1")
        attach(profile, "chat", "store", "manage", "session.manage@1")
        descriptor = stage / "profile-f06-work.json"
        write_json(descriptor, profile)
        pin = sha(descriptor)
        if win:
            (stage / "task-view.cmd").write_bytes(
                f'@echo off\r\ncd /d "%~dp0"\r\nMiaoWu.exe --profile f06-work {pin}\r\n'.encode("ascii"))
        else:
            launcher = stage / "task-view.sh"
            launcher.write_text(f'#!/bin/sh\ncd -- "$(dirname -- "$0")"\nexec ./MiaoWu --profile f06-work {pin}\n',
                                encoding="ascii", newline="\n")
            launcher.chmod(0o755)
        if tls or check:
            native = deepcopy(profile)
            native["mode"] = "interactive-check"
            native["packages"]["desktop"]["options"]["check-dir"] = dict(type="data-directory", value="controls")
            write_json(stage / "profile-f06-check.json", native)
        if tls:
            shutil.copy2(binaries / "mw_project.exe", stage / "mw_project.exe")
            commands = [
                "@echo off", "setlocal", 'cd /d "%~dp0"',
                'set "PATH=%CD%;%SystemRoot%\\System32;%SystemRoot%"', 'set "QT_QPA_PLATFORM=windows"',
                'set "MW_TEST_GUARD=%CD%\\mw_process_guard.exe"', 'set "MW_MODEL_SECRET_DEEPSEEK="',
                "ver > F06-system.txt",
                "verify_work.exe taskViews -o F06-views.txt,txt", "if errorlevel 1 exit /b 1",
                'set "MW_TEST_F06_PROFILE=%CD%"',
                "verify_work.exe nativeTaskView -o F06-native.txt,txt", "if errorlevel 1 exit /b 1",
                'set "MW_TEST_F06_PROFILE="',
                "call run-f05.cmd > F06-f05-run.txt 2>&1", "set F06_F05_RESULT=%errorlevel%",
                'for %%f in (F05-*.txt) do copy /y "%%f" "F06-%%f" >nul',
                "if not %F06_F05_RESULT%==0 exit /b 1",
                "echo F06 offline acceptance PASS", "exit /b 0",
            ]
            (stage / "run-f06.cmd").write_bytes(("\r\n".join(commands) + "\r\n").encode("ascii"))
        variants = {path.stem.removeprefix("profile-"): sha(path) for path in stage.glob("profile-f0[456]-*.json")}
        for filename in ("candidate.json", "SHA256SUMS.txt"):
            (stage / filename).unlink()
        manifest(stage, platform, "f06-task-view", profile, variants, local_model=False)
        stage.rename(output)
        return platform


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("base", type=Path)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--approve", required=True)
    cli.add_argument("--project", default="p-f04fixture")
    cli.add_argument("--tls-fixture", type=Path)
    cli.add_argument("--qt-test", type=Path)
    cli.add_argument("--check", action="store_true")
    cli.add_argument("--archive", type=Path)
    args = cli.parse_args()
    try:
        if args.archive and (args.archive.exists() or args.archive.is_symlink()):
            raise ValueError("Choose a new archive path")
        platform = package(args.base.resolve(strict=True), args.binaries, args.output, args.approve,
                           args.project, args.tls_fixture, args.qt_test, args.check)
        if args.archive:
            archive(args.output, args.archive, platform)
    except (OSError, ValueError, KeyError) as error:
        cli.error(str(error))


if __name__ == "__main__":
    main()
