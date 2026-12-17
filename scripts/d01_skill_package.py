"""Add the documented local skill to a verified C05 offline trial directory."""

import argparse
import json
from pathlib import Path
import re
import shutil
import tempfile

from c04b_package import write_json
from c05_package import manifest, sha

HELP = Path(__file__).resolve().parents[1] / "resources/skills/skill-miaowu-help.txt"


def package(trial, binaries, output, approved):
    manifest_file = trial / "candidate.json"
    if sha(manifest_file) != approved:
        raise ValueError("C05 candidate does not match its approved digest")
    base = json.loads(manifest_file.read_bytes())
    files = {p.relative_to(trial).as_posix(): sha(p) for p in trial.rglob("*")
             if p.is_file() and p.name not in {"candidate.json", "SHA256SUMS.txt"}}
    if base["candidate"] != "offline-trial" or base["programs_and_resources"] != files:
        raise ValueError("Use an untouched C05 trial with no added files")
    platform = base["platform"]
    windows = platform == "windows"
    suffix = ".exe" if windows else ""
    name = "mw_skill_local" + suffix
    agent = "mw_agent_default" + suffix
    if output.exists() or output.is_symlink():
        raise ValueError("Select a new output directory")
    with tempfile.TemporaryDirectory(prefix=".d01-", dir=output.parent) as work:
        target = Path(work) / "candidate"
        shutil.copytree(trial, target)
        shutil.copy2(binaries / name, target / name)
        shutil.copy2(binaries / agent, target / agent)
        shutil.copyfile(HELP, target / HELP.name)
        original = target / "profile-c05-trial.json"
        profile = json.loads(original.read_bytes())
        original.unlink()
        (target / "candidate.json").unlink()
        (target / "SHA256SUMS.txt").unlink()
        slots = profile["lock"]["slots"]
        agents = profile["packages"]["agent"]
        agents["sha256"] = sha(target / agent)
        slots["agent"]["bindings"]["skill"] = "skill"
        agents["grants"]["call"] = sorted(slots["agent"]["bindings"])
        agents["options"]["skill"] = {"type": "literal", "value": "miaowu-help"}
        slots["skill"] = {**slots["agent"], "plugin": "skill.local", "bindings": {}}
        skill = {
            **agents["manifest"], "plugin": "skill.local", "entry": name, "features": [],
            "provides": ["skill.read@1"], "needs": {},
        }
        profile["packages"]["skill"] = {
            "manifest": skill, "sha256": sha(target / name), "writer": False,
            "options": {
                "skill-file": {"type": "resource-file", "value": HELP.name},
                "skill-sha256": {"type": "literal", "value": sha(target / HELP.name)},
                "workspace": {"type": "literal", "value": "personal"},
            },
            "grants": {"provide": ["skill.read@1"], "call": [], "publish": [], "subscribe": []},
        }
        # Keep the installed profile name so the C05 session directory stays in use.
        config = target / "profile-c05-trial.json"
        write_json(config, profile)
        digest = sha(config)
        (target / "profile.sha256").write_bytes((digest + "\n").encode("ascii"))
        if windows:
            launch = f'@echo off\r\ncd /d "%~dp0"\r\nMiaoWu.exe --profile c05-trial {digest}\r\n'
        else:
            launch = f'#!/bin/sh\ncd -- "$(dirname -- "$0")" && exec ./MiaoWu --profile c05-trial {digest}\n'
        (target / ("chat.cmd" if windows else "chat.sh")).write_bytes(launch.encode("ascii"))
        manifest(target, platform, "offline-trial-with-help", profile, {"c05-trial": digest})
        target.rename(output)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("trial", type=Path)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--approve", required=True, help="SHA-256 of the approved C05 candidate.json")
    args = cli.parse_args()
    try:
        if not re.fullmatch(r"[0-9a-f]{64}", args.approve):
            raise ValueError("Invalid C05 candidate digest")
        package(args.trial, args.binaries, args.output, args.approve)
    except (ValueError, OSError, KeyError) as error:
        cli.error(str(error))
