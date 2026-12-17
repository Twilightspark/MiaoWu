"""Assemble the synthetic F02 audit, approval and dispatch acceptance package."""

import argparse
import json
from pathlib import Path
import shutil
import tempfile

from c05_package import archive, manifest, write_json
from d_capabilities import sha
from verify_f01 import SAMPLE_SHA256, package as snapshot_package


PROFILE = "f02-check"
DISPATCH = "action.dispatch@1"
AUDIT = "action.audit@1"
LEDGER = "action.ledger@1"
APPROVAL = "action.approval@1"
SNAPSHOT = "tool.snapshot@1"


def make_launcher(directory, windows, pin):
    if windows:
        lines = [
            "@echo off", "setlocal", 'cd /d "%~dp0"',
            'set "PATH=%CD%;%SystemRoot%\\System32;%SystemRoot%"',
            'set "MW_TEST_BUS=%CD%\\mw_system_bus.exe"', 'set "MW_TEST_GUARD="',
            'set "QT_QPA_PLATFORM=windows"', "ver > F02-system.txt",
            "verify_action.exe -o F02-action.txt,txt", "if errorlevel 1 exit /b 1",
            'if exist "check-data\\profiles\\f02-check\\receipt" exit /b 3',
            f"MiaoWu.exe --check-profile {PROFILE} {pin} > F02-profile.txt 2>&1",
            "if errorlevel 1 exit /b 1",
            'findstr /C:"F02 native profile PASS" "check-data\\profiles\\f02-check\\receipt" > nul',
            "if errorlevel 1 exit /b 1",
            'findstr /X /C:"stopped residual=0" F02-profile.txt > nul', "if errorlevel 1 exit /b 1",
            "verify_snapshot.exe -o F02-snapshot-regression.txt,txt", "if errorlevel 1 exit /b 1",
            "test_tool.exe -o F02-echo-regression.txt,txt", "if errorlevel 1 exit /b 1",
            "test_chat.exe -o F02-chat-regression.txt,txt", "if errorlevel 1 exit /b 1",
            "echo F02 acceptance PASS", "exit /b 0",
        ]
        (directory / "run-f02.cmd").write_bytes(("\r\n".join(lines) + "\r\n").encode("ascii"))
    else:
        runner = directory / "run-f02.sh"
        runner.write_text(
            "#!/bin/sh\nset -eu\ncd -- \"$(dirname -- \"$0\")\"\n"
            'export MW_TEST_BUS="$PWD/mw_system_bus"\n'
            'unset MW_TEST_GUARD\n'
            'uname -a > F02-system.txt\n'
            './verify_action -o F02-action.txt,txt\n'
            'test ! -e check-data/profiles/f02-check/receipt\n'
            f'./MiaoWu --check-profile {PROFILE} {pin} > F02-profile.txt 2>&1\n'
            'grep -Fx "F02 native profile PASS" check-data/profiles/f02-check/receipt\n'
            'grep -Fx "stopped residual=0" F02-profile.txt\n'
            './verify_snapshot -o F02-snapshot-regression.txt,txt\n'
            './test_tool -o F02-echo-regression.txt,txt\n'
            './test_chat -o F02-chat-regression.txt,txt\n'
            'printf "%s\\n" "F02 acceptance PASS"\n', encoding="ascii", newline="\n")
        runner.chmod(0o755)


def package(base, binaries, test_runtime, source, output, approval):
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new output directory")
    with tempfile.TemporaryDirectory(prefix=".f02-", dir=output.parent) as work:
        candidate = Path(work) / "candidate"
        platform = snapshot_package(base, binaries, test_runtime, source, candidate, approval)
        windows = platform == "windows"
        suffix = ".exe" if windows else ""
        profile = json.loads((candidate / "profile-f01-check.json").read_bytes())
        for name in ("profile-f01-check.json", "candidate.json", "SHA256SUMS.txt",
                     "run-f01.cmd" if windows else "run-f01.sh"):
            (candidate / name).unlink()
        for entry in ("mw_tool_action", "mw_ui_action_approval", "mw_action_journal", "verify_action"):
            shutil.copy2(binaries / (entry + suffix), candidate / (entry + suffix))
        packages = profile["packages"]
        slots = profile["lock"]["slots"]

        def assign(slot, plugin, entry, provides, binds, options, activation, writer=False):
            filename = entry + suffix
            needs = {alias: dict(service=service, required=True, features=[])
                     for alias, (_, service) in binds.items()}
            metadata = dict(manifest=2, plugin=plugin, version="1.0.0", entry=filename,
                            role="service", activation=activation, idleMs=0, wire=[2], features=[],
                            provides=provides, needs=needs, publish=[], subscribe=[])
            packages[slot] = dict(manifest=metadata, sha256=sha(candidate / filename), writer=writer,
                                  options=options, grants=dict(provide=provides, call=list(binds),
                                                               publish=[], subscribe=[]))
            slots[slot] = dict(plugin=plugin, version=metadata["version"], scope="wsA", priority=0,
                               share=False, bindings={key: value[0] for key, value in binds.items()})

        def literals(**fields):
            return {key: dict(type="literal", value=value) for key, value in fields.items()}

        assign("client", "test.action.driver", "verify_action", [], {"action": ("manager", DISPATCH)},
               {"receipt": dict(type="data-child", value="receipt")}, "startup")
        assign("manager", "tool.action", "mw_tool_action", [DISPATCH],
               {"snapshot": ("snapshot", SNAPSHOT), "audit": ("audit", AUDIT), "ledger": ("ledger", LEDGER),
                "approval": ("approval", APPROVAL)},
               literals(workspace="wsA", client="client", resource="quarter", revision="r1", digest=SAMPLE_SHA256),
               "startup")
        for role, service in (("audit", AUDIT), ("ledger", LEDGER)):
            options = literals(workspace="wsA", manager="manager", kind=role)
            options["root"] = dict(type="data-directory", value=role)
            assign(role, "storage.action." + role, "mw_action_journal", [service], {}, options, "demand", writer=True)
        assign("approval", "ui.action.approval", "mw_ui_action_approval", [APPROVAL], {},
               literals(workspace="wsA", manager="manager"), "demand")
        profile["entry"] = "client"
        descriptor = candidate / f"profile-{PROFILE}.json"
        write_json(descriptor, profile)
        pin = sha(descriptor)
        make_launcher(candidate, windows, pin)
        manifest(candidate, platform, "f02-action-acceptance", profile, {PROFILE: pin}, local_model=False)
        candidate.rename(output)
    return platform


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("base", type=Path)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("source", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--approve", required=True, help="Approved candidate.json SHA-256 of the C05 base")
    cli.add_argument("--test-runtime", type=Path)
    cli.add_argument("--archive", type=Path)
    args = cli.parse_args()
    try:
        if args.archive and args.archive.exists():
            raise ValueError("Choose a new archive path")
        platform = package(args.base.resolve(strict=True), args.binaries, args.test_runtime,
                           args.source.absolute(), args.output.absolute(), args.approve)
        print(f"candidate.json SHA-256 {sha(args.output / 'candidate.json')}")
        if args.archive:
            archive(args.output, args.archive, platform)
    except (ValueError, OSError, KeyError) as error:
        cli.error(str(error))


if __name__ == "__main__":
    main()
