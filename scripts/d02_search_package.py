"""Install the read-only search page alongside an approved C05 trial."""

import argparse
import json
from pathlib import Path
import shutil
import tempfile

from c04b_package import write_json
from c05_package import manifest, sha


def package(trial, binaries, output, approved, check):
    if sha(trial / "candidate.json") != approved:
        raise ValueError("C05 candidate does not match its approved digest")
    base = json.loads((trial / "candidate.json").read_bytes())
    files = {p.relative_to(trial).as_posix(): sha(p) for p in trial.rglob("*")
             if p.is_file() and p.name not in {"candidate.json", "SHA256SUMS.txt"}}
    if base["candidate"] != "offline-trial" or files != base["programs_and_resources"]:
        raise ValueError("Use a clean C05 trial directory")
    if output.exists() or output.is_symlink():
        raise ValueError("Select a new output directory")
    platform = base["platform"]
    windows = platform == "windows"
    suffix = ".exe" if windows else ""
    with tempfile.TemporaryDirectory(prefix=".d02-", dir=output.parent) as work:
        candidate = Path(work) / "candidate"
        shutil.copytree(trial, candidate)
        profile_path = candidate / "profile-c05-trial.json"
        profile = json.loads(profile_path.read_bytes())
        profile_path.unlink()
        (candidate / "candidate.json").unlink()
        (candidate / "SHA256SUMS.txt").unlink()
        rows = profile["packages"]
        slots = profile["lock"]["slots"]
        desktop, chat = rows["desktop"], rows["chat"]
        entry = "mw_ui_session_search" + suffix
        for program in (desktop["manifest"]["entry"], entry):
            shutil.copy2(binaries / program, candidate / program)
        service = "ui.view.search@1"
        desktop["sha256"] = sha(candidate / desktop["manifest"]["entry"])
        desktop["manifest"]["needs"]["search"] = {"service": service, "required": False, "features": []}
        desktop["options"]["page-entry-search"] = {"type": "literal", "value": "Search_history"}
        slots["desktop"]["bindings"]["search"] = "search"
        desktop["grants"]["call"] = sorted(slots["desktop"]["bindings"])
        page = {**chat["manifest"], "plugin": "ui.session.search", "entry": entry,
                "provides": [service], "subscribe": [], "features": [],
                "needs": {alias: chat["manifest"]["needs"][alias] for alias in ("surface", "read")}}
        rows["search"] = {
            "manifest": page, "sha256": sha(candidate / entry), "writer": False,
            "options": {name: chat["options"][name] for name in ("workspace", "session")},
            "grants": {"provide": [service], "call": ["read", "surface"], "publish": [], "subscribe": []},
        }
        slots["search"] = {**slots["chat"], "plugin": "ui.session.search",
                           "bindings": {"read": "store", "surface": "desktop"}}
        if check:
            profile["mode"] = "check"
        config = candidate / "profile-c05-trial.json"
        write_json(config, profile)
        digest = sha(config)
        (candidate / "profile.sha256").write_bytes((digest + "\n").encode("ascii"))
        mode = "--check-profile" if check else "--profile"
        if windows:
            launch = f'@echo off\r\ncd /d "%~dp0"\r\nMiaoWu.exe {mode} c05-trial {digest}\r\n'
        else:
            launch = f'#!/bin/sh\ncd -- "$(dirname -- "$0")" && exec ./MiaoWu {mode} c05-trial {digest}\n'
        (candidate / ("chat.cmd" if windows else "chat.sh")).write_bytes(launch.encode("ascii"))
        manifest(candidate, platform, "search-check" if check else "offline-trial-with-search",
                 profile, {"c05-trial": digest})
        candidate.rename(output)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("trial", type=Path)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--approve", required=True, help="Approved C05 candidate.json SHA-256")
    cli.add_argument("--check", action="store_true")
    args = cli.parse_args()
    try:
        package(args.trial, args.binaries, args.output, args.approve, args.check)
    except (ValueError, OSError, KeyError) as error:
        cli.error(str(error))
