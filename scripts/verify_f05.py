"""Assemble the F05 task profile and its offline Win7 acceptance package."""

import argparse
from copy import deepcopy
import json
from pathlib import Path
import shutil
import tempfile

from c05_package import archive, manifest, write_json
from d_capabilities import sha
from f04_work_package import attach, options, package as work_package


def package(base, binaries, output, approval, project, tls, qt_test):
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new output directory")
    with tempfile.TemporaryDirectory(prefix=".f05-", dir=output.parent) as temp:
        stage = Path(temp) / "candidate"
        platform = work_package(base, approval, binaries, stage, project, None, tls, qt_test)
        win = platform == "windows"
        suffix = ".exe" if win else ""
        profile = json.loads((stage / "profile-f04-work.json").read_bytes())
        rows, slots = profile["packages"], profile["lock"]["slots"]
        entry = "mw_storage_task" + suffix
        shutil.copy2(binaries / entry, stage / entry)
        provides = ["task.read@1", "task.store@1"]
        arguments = options(workspace=project, writer="agent", reader="chat")
        arguments["root"] = dict(type="data-directory", value="tasks")
        rows["tasks"] = dict(manifest=dict(manifest=2, plugin="storage.task", version="1.0.0",
            entry=entry, role="service", activation="demand", idleMs=0, wire=[2], features=[],
            provides=provides, needs={}, publish=[], subscribe=[]), sha256=sha(stage / entry), writer=True,
            options=arguments, grants=dict(provide=provides, call=[], publish=[], subscribe=[]))
        slots["tasks"] = dict(plugin="storage.task", version="1.0.0", scope=project, priority=0, share=False, bindings={})
        rows["agent"]["manifest"]["provides"].append("work.control@1")
        rows["agent"]["grants"]["provide"].append("work.control@1")
        rows["agent"]["options"].update(options(tasks="on"))
        attach(profile, "agent", "tasks", "taskWrite", "task.store@1")
        attach(profile, "agent", "tasks", "taskRead", "task.read@1")
        descriptor = stage / "profile-f05-work.json"
        write_json(descriptor, profile)
        pin = sha(descriptor)
        variants = {"f05-work": pin, "f04-work": sha(stage / "profile-f04-work.json")}
        if win:
            (stage / "task.cmd").write_bytes(
                f'@echo off\r\ncd /d "%~dp0"\r\nMiaoWu.exe --profile f05-work {pin}\r\n'.encode("ascii"))
        else:
            launcher = stage / "task.sh"
            launcher.write_text(f'#!/bin/sh\ncd -- "$(dirname -- "$0")"\nexec ./MiaoWu --profile f05-work {pin}\n',
                                encoding="ascii", newline="\n")
            launcher.chmod(0o755)
        if tls:
            shutil.copy2(binaries / "verify_tasks.exe", stage / "verify_tasks.exe")
            check = deepcopy(profile)
            check["mode"] = "check"
            check_path = stage / "profile-f05-check.json"
            write_json(check_path, check)
            variants["f05-check"] = sha(check_path)
            variants["f04-check"] = sha(stage / "profile-f04-check.json")
            commands = [
                "@echo off", "setlocal", 'cd /d "%~dp0"',
                'set "PATH=%CD%;%SystemRoot%\\System32;%SystemRoot%"', 'set "QT_QPA_PLATFORM=windows"',
                'set "MW_TEST_GUARD=%CD%\\mw_process_guard.exe"', 'set "MW_MODEL_SECRET_DEEPSEEK="',
                "ver > F05-system.txt",
                "verify_tasks.exe -o F05-tasks.txt,txt", "if errorlevel 1 exit /b 1",
                f'MiaoWu.exe --check-profile f05-check {variants["f05-check"]} > F05-profile.txt 2>&1',
                "if errorlevel 1 exit /b 1",
                'findstr /X /C:"stopped residual=0" F05-profile.txt >nul', "if errorlevel 1 exit /b 1",
                "call run-f04.cmd > F05-f04-run.txt 2>&1", "set F05_F04_RESULT=%errorlevel%",
                "for %%f in (F04-*.txt) do copy /y \"%%f\" \"F05-%%f\" >nul",
                "if not %F05_F04_RESULT%==0 exit /b 1",
                "echo F05 offline acceptance PASS", "exit /b 0",
            ]
            (stage / "run-f05.cmd").write_bytes(("\r\n".join(commands)+"\r\n").encode("ascii"))
        for filename in ("candidate.json","SHA256SUMS.txt"):
            (stage / filename).unlink()
        manifest(stage, platform, "f05-task-work", profile, variants, local_model=False)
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
    cli.add_argument("--archive", type=Path)
    args = cli.parse_args()
    try:
        if args.archive and (args.archive.exists() or args.archive.is_symlink()):
            raise ValueError("Choose a new archive path")
        platform = package(args.base.resolve(strict=True), args.binaries, args.output, args.approve,
                           args.project, args.tls_fixture, args.qt_test)
        if args.archive:
            archive(args.output, args.archive, platform)
    except (OSError, ValueError, KeyError) as error:
        cli.error(str(error))


if __name__ == "__main__":
    main()
