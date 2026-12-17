"""Assemble a second offline assistant for an approved D01 installation."""

import argparse
from pathlib import Path
import shutil
import tempfile

from c05_package import manifest, replacement, sha, write_json
from d_capabilities import verified


def package(base, binaries, output, approval):
    source = base.resolve(strict=True)
    receipt, profile, _ = verified(source, approval, "c05-trial")
    if receipt["candidate"] != "offline-trial-with-help":
        raise ValueError("Choose an approved D01 candidate")
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new candidate directory")

    windows = receipt["platform"] == "windows"
    entry = "mw_agent_direct" + (".exe" if windows else "")
    with tempfile.TemporaryDirectory(prefix=".d05-", dir=output.parent) as work:
        target = Path(work) / "direct"
        generated = {"candidate.json", "SHA256SUMS.txt", receipt["external"]["name"]}
        shutil.copytree(source, target, ignore=lambda path, names:
                        generated.intersection(names) if Path(path) == source else ())
        shutil.copy2(binaries / entry, target / entry)
        config = target / "profile-c05-trial.json"
        old_entry = profile["packages"]["agent"]["manifest"]["entry"]
        direct = replacement(profile, "agent", entry, "agent.direct", target / entry)
        row = direct["packages"]["agent"]
        del row["manifest"]["needs"]["skill"]
        del row["options"]["skill"]
        row["grants"]["call"].remove("skill")
        del direct["lock"]["slots"]["agent"]["bindings"]["skill"]
        del direct["lock"]["slots"]["skill"]
        skill = direct["packages"].pop("skill")
        (target / skill["options"]["skill-file"]["value"]).unlink()
        (target / skill["manifest"]["entry"]).unlink()
        (target / old_entry).unlink()
        write_json(config, direct)
        pin = sha(config)
        (target / "profile.sha256").write_bytes((pin + "\n").encode("ascii"))
        command = target / ("chat.cmd" if windows else "chat.sh")
        if windows:
            launch = f'@echo off\r\ncd /d "%~dp0"\r\nMiaoWu.exe --profile c05-trial {pin}\r\n'
        else:
            launch = f'#!/bin/sh\ncd -- "$(dirname -- "$0")" && exec ./MiaoWu --profile c05-trial {pin}\n'
        command.write_bytes(launch.encode("ascii"))
        manifest(target, receipt["platform"], "offline-trial-with-direct-assistant",
                 direct, {"c05-trial": pin})
        target.rename(output)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("base", type=Path)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--approve", required=True)
    args = cli.parse_args()
    try:
        package(args.base, args.binaries, args.output, args.approve)
    except (ValueError, OSError, KeyError) as error:
        cli.error(str(error))
