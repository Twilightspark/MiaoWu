"""Build the offline Windows F03 acceptance bundle from an approved C05 base."""

import argparse
from pathlib import Path
import shutil
import tempfile
from zipfile import ZipFile

from c05_package import archive, manifest
from d_capabilities import sha, verified


EXES = (
    "mw_system_bus", "mw_agent_default", "mw_storage_session", "mw_process_guard",
    "mw_model_provider", "mw_model_gateway", "mw_sse_gateway", "mw_model_openai_chat",
    "mw_model_openai_responses", "mw_model_anthropic_messages", "test_model",
)
RUNTIME = (
    "Qt5Core.dll", "Qt5Network.dll", "libgcc_s_seh-1.dll", "libstdc++-6.dll", "libwinpthread-1.dll",
)
TLS_RUNTIME = ("libssl-1_1-x64.dll", "libcrypto-1_1-x64.dll", "msvcr100.dll")
C04A_WIN7 = "53dc843d93603fbe13a5d1aac06ad6c67a5f0ed351d20d45f083c2ab806b2f9d"


def package(base, approval, binaries, qt_test, tls_archive, output):
    verified(base, approval, "c05-trial")
    if sha(tls_archive) != C04A_WIN7:
        raise ValueError("TLS runtime must come from the approved C04a Win7 fixture")
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new output directory")
    with tempfile.TemporaryDirectory(prefix=".f03-", dir=output.parent) as work:
        candidate = Path(work) / "candidate"
        candidate.mkdir()
        for filename in RUNTIME:
            shutil.copy2(base / filename, candidate / filename)
        shutil.copytree(base / "licenses", candidate / "licenses")
        with ZipFile(tls_archive) as prior:
            for filename in TLS_RUNTIME:
                (candidate / filename).write_bytes(prior.read(filename))
        for name in EXES:
            shutil.copy2(binaries / (name + ".exe"), candidate / (name + ".exe"))
        shutil.copy2(qt_test, candidate / "Qt5Test.dll")
        lines = [
            "@echo off", "setlocal", 'cd /d "%~dp0"',
            'set "PATH=%CD%;%SystemRoot%\\System32;%SystemRoot%"',
            'set "MW_TEST_BUS=%CD%\\mw_system_bus.exe"', 'set "MW_TEST_GUARD="',
            'set "MW_TEST_PROVIDER="', 'set "MW_TEST_C04B_GO="', 'set "MW_TEST_F03_ONLINE="',
            'set "MW_MODEL_SECRET_DEEPSEEK="', 'set "MW_MODEL_SECRET_OPENCODE_GO="', 'set "MW_MODEL_SECRET_MIMO="',
            "ver > F03-system.txt",
            "test_model.exe planTransport rejectsBadProfiles realBus sseFraming sseTransport responsesTransport "
            "messagesTransport -o F03-model.txt,txt",
            "if errorlevel 1 exit /b 1",
            'set "MW_TEST_GUARD=%CD%\\mw_process_guard.exe"',
            "test_model.exe planTransport -o F03-guarded.txt,txt",
            "if errorlevel 1 exit /b 1",
            "echo F03 offline acceptance PASS", "exit /b 0",
        ]
        (candidate / "run-f03.cmd").write_bytes(("\r\n".join(lines) + "\r\n").encode("ascii"))
        manifest(candidate, "windows", "f03-model-plan-acceptance", {"packages": {}}, {}, local_model=False)
        candidate.rename(output)


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("base", type=Path)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("qt_test", type=Path)
    cli.add_argument("tls_archive", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--approve", required=True)
    cli.add_argument("--archive", required=True, type=Path)
    args = cli.parse_args()
    try:
        if args.archive.exists() or args.archive.is_symlink():
            raise ValueError("Choose a new archive path")
        package(args.base.resolve(strict=True), args.approve, args.binaries, args.qt_test, args.tls_archive, args.output)
        archive(args.output, args.archive, "windows")
    except (ValueError, OSError, KeyError) as error:
        cli.error(str(error))


if __name__ == "__main__":
    main()
