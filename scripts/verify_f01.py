"""Build the synthetic F01 acceptance directory from an approved C05 candidate."""

import argparse
from hashlib import sha256
import os
from pathlib import Path
import re
import shutil
import stat
import tempfile

from c05_package import archive, manifest, write_json
from d_capabilities import checked_path, sha, verified


PROFILE = "f01-check"
SAMPLE_SHA256 = "3b0be8a0a704f1f075957cf112a276597c788e70d57ca9764c9da6e971836140"
SERVICE = "tool.snapshot@1"
REGRESSION_BINS = (
    "test_tool", "test_chat", "mw_tool_manager", "mw_tool_echo", "mw_ui_chat",
    "mw_storage_audit", "mw_agent_default", "mw_storage_session",
)


def ordinary(path):
    info = path.lstat()
    if path.resolve(strict=True) != path or any(
        stat.S_ISLNK(part.lstat().st_mode) or getattr(part.lstat(), "st_file_attributes", 0) & 0x400
        for part in (path, *path.parents)
    ):
        raise ValueError("Path contains a link or reparse point")
    if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
        raise ValueError("Choose one ordinary file")
    return info


def stage_snapshot(directory, source, executable, scope, manager, resource, expected):
    """Stage the resource and executor and return their profile package and slot."""
    for value, limit in ((scope, 96), (manager, 96), (resource, 64)):
        if not re.fullmatch(rf"[A-Za-z][A-Za-z0-9_-]{{0,{limit-1}}}", value):
            raise ValueError("Invalid snapshot scope, manager, or resource ID")
    info = ordinary(source)
    if info.st_size > 16384:
        raise ValueError("Snapshot exceeds 16 KiB")
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    with os.fdopen(os.open(source, flags), "rb") as stream:
        if not os.path.samestat(info, os.fstat(stream.fileno())):
            raise ValueError("Snapshot changed while opening")
        content = stream.read(16385)
    if len(content) > 16384 or b"\0" in content or sha256(content).hexdigest() != expected:
        raise ValueError("Invalid snapshot or unapproved source digest")
    content.decode("utf-8-sig")
    copy = directory / "snapshot.txt"
    with copy.open("xb") as stream:
        stream.write(content)
    if sha(copy) != expected:
        raise ValueError("Snapshot copy digest differs")
    program = directory / executable.name
    shutil.copy2(executable, program)
    metadata = dict(manifest=2, plugin="tool.snapshot", version="1.0.0", entry=program.name,
                    role="service", activation="demand", idleMs=15000, wire=[2], features=[],
                    provides=[SERVICE], needs={}, publish=[], subscribe=[])
    options = {name: dict(type="literal", value=value) for name, value in
               dict(workspace=scope, manager=manager, resource=resource, digest=expected).items()}
    options["file"] = dict(type="resource-file", value=copy.name)
    row = dict(manifest=metadata, sha256=sha(program), writer=False, options=options,
               grants=dict(provide=[SERVICE], call=[], publish=[], subscribe=[]))
    return row, dict(plugin=metadata["plugin"], version=metadata["version"], scope=scope,
                     priority=0, share=False, bindings={})


def runner(candidate, windows, pin):
    if windows:
        lines = [
            "@echo off", "setlocal", 'cd /d "%~dp0"',
            'set "PATH=%CD%;%SystemRoot%\\System32;%SystemRoot%"', 'set "QT_QPA_PLATFORM=windows"',
            'set "MW_TEST_BUS=%CD%\\mw_system_bus.exe"', 'set "MW_TEST_GUARD="',
            "ver > F01-system.txt", "verify_snapshot.exe -o F01-vectors.txt,txt", "if errorlevel 1 exit /b 1",
            'if exist "check-data\\profiles\\f01-check\\receipt" exit /b 3',
            f"MiaoWu.exe --check-profile {PROFILE} {pin} > F01-profile.txt 2>&1",
            "if errorlevel 1 exit /b 1",
            'findstr /C:"F01 profile snapshot PASS" "check-data\\profiles\\f01-check\\receipt" > nul',
            "if errorlevel 1 exit /b 1",
            'findstr /X /C:"stopped residual=0" F01-profile.txt > nul', "if errorlevel 1 exit /b 1",
            "test_tool.exe -o F01-echo.txt,txt", "if errorlevel 1 exit /b 1",
            "test_chat.exe -o F01-chat.txt,txt", "if errorlevel 1 exit /b 1",
            "echo F01 acceptance PASS", "exit /b 0",
        ]
        (candidate / "run-f01.cmd").write_bytes(("\r\n".join(lines) + "\r\n").encode("ascii"))
    else:
        record = candidate / "run-f01.sh"
        record.write_text(
            "#!/bin/sh\nset -eu\ncd -- \"$(dirname -- \"$0\")\"\n"
            'export MW_TEST_BUS="$PWD/mw_system_bus" QT_QPA_PLATFORM=offscreen\n'
            'unset MW_TEST_GUARD\n'
            'uname -a > F01-system.txt\n'
            './verify_snapshot -o F01-vectors.txt,txt\n'
            'test ! -e check-data/profiles/f01-check/receipt\n'
            f'./MiaoWu --check-profile {PROFILE} {pin} > F01-profile.txt 2>&1\n'
            'grep -Fx "F01 profile snapshot PASS" check-data/profiles/f01-check/receipt\n'
            'grep -Fx "stopped residual=0" F01-profile.txt\n'
            './test_tool -o F01-echo.txt,txt\n./test_chat -o F01-chat.txt,txt\n'
            'printf "%s\\n" "F01 acceptance PASS"\n', encoding="ascii", newline="\n")
        record.chmod(0o755)


def package(base, binaries, test_runtime, source, output, approval):
    inventory, approved, _ = verified(base, approval, "c05-trial")
    platform = inventory["platform"]
    if platform not in {"windows", "linux"}:
        raise ValueError("Unsupported base platform")
    windows = platform == "windows"
    suffix = ".exe" if windows else ""
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new output directory")
    if not output.parent.is_dir():
        raise ValueError("Output parent must exist")
    if windows and not test_runtime:
        raise ValueError("Provide the Qt 5.15.2 Qt5Test.dll with --test-runtime")

    with tempfile.TemporaryDirectory(prefix=".f01-", dir=output.parent) as work:
        candidate = Path(work) / "candidate"
        candidate.mkdir()
        baseline = approved["lock"]
        core = {"MiaoWu" + suffix, "mw_process_guard" + suffix,
                approved["packages"]["bus"]["manifest"]["entry"]}
        if windows:
            core.update({"Qt5Core.dll", "Qt5Network.dll", "Qt5Gui.dll", "Qt5Widgets.dll", "libgcc_s_seh-1.dll",
                         "libstdc++-6.dll", "libwinpthread-1.dll", "platforms/qwindows.dll"})
            shutil.copy2(test_runtime, candidate / "Qt5Test.dll")
        for name in core:
            digest = inventory["programs_and_resources"][name]
            verified_file = checked_path(base, name, digest)
            target = candidate / name
            target.parent.mkdir(exist_ok=True, parents=True)
            shutil.copy2(verified_file, target)
            if sha(target) != digest:
                raise ValueError("Baseline changed while staging")
        # C05 predates interactive-check. Use the kernel built from the current checkout.
        shutil.copy2(binaries / ("mw_kernel" + suffix), candidate / ("mw_kernel" + suffix))
        for name in (*REGRESSION_BINS, "verify_snapshot"):
            shutil.copy2(binaries / (name + suffix), candidate / (name + suffix))

        scope, manager = "wsA", "manager"
        row, slot = stage_snapshot(candidate, source, binaries / ("mw_tool_snapshot" + suffix),
                                   scope, manager, "quarter", SAMPLE_SHA256)
        probe = "verify_snapshot" + suffix
        need = dict(service=SERVICE, required=True, features=[])
        driver = dict(manifest=2, plugin="test.snapshot.driver", version="1.0.0", entry=probe,
                      role="service", activation="startup", idleMs=0, wire=[2], features=[],
                      provides=[], needs={"snapshot": need}, publish=[], subscribe=[])
        client = dict(manifest=driver, sha256=sha(candidate / probe), writer=False,
                      options={"receipt": dict(type="data-child", value="receipt")},
                      grants=dict(provide=[], call=["snapshot"], publish=[], subscribe=[]))
        scopes = {key: value for key, value in baseline["scopes"].items() if value["kind"] != "workspace"}
        scopes[scope] = dict(kind="workspace", parent="user")
        slots = {manager: dict(plugin=driver["plugin"], version=driver["version"], scope=scope, priority=0,
                               share=False, bindings={"snapshot": "snapshot"}), "snapshot": slot}
        lock = dict(format=2, generation="1", bus=baseline["bus"], scopes=scopes, slots=slots)
        profile = dict(format=1, mode="interactive-check", platform=platform, entry=manager, lock=lock,
                       packages={"bus": approved["packages"]["bus"], manager: client, "snapshot": row})
        descriptor = candidate / f"profile-{PROFILE}.json"
        write_json(descriptor, profile)
        pin = sha(descriptor)
        runner(candidate, windows, pin)
        manifest(candidate, platform, "f01-snapshot-acceptance", profile, {PROFILE: pin}, local_model=False)
        candidate.rename(output)
    return platform


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("base", type=Path)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("source", type=Path, help="21-byte synthetic F01 sample")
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
