"""Inspect or launch an explicitly approved plug-in composition."""

import argparse
from hashlib import file_digest
import json
from pathlib import Path, PurePosixPath
import re
import subprocess


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate field in catalog")
        result[key] = value
    return result


def sha(path):
    with path.open("rb") as stream:
        return file_digest(stream, "sha256").hexdigest()


def read(path):
    return json.loads(path.read_bytes(), object_pairs_hook=unique_object)


def checked_path(directory, name, expected):
    relative = PurePosixPath(name)
    if (not relative.parts or relative.is_absolute() or ".." in relative.parts
            or ":" in name or "\\" in name or not re.fullmatch(r"[0-9a-f]{64}", expected)):
        raise ValueError("Invalid file path or digest in candidate")
    path = directory.joinpath(*relative.parts)
    if path.resolve() != path or not path.is_file() or sha(path) != expected:
        raise ValueError(f"Approved file differs from the candidate inventory: {name}")
    return path


def verified(directory, approval, selected):
    manifest_file = checked_path(directory, "candidate.json", approval)
    manifest = read(manifest_file)
    expected = manifest["profiles"].get(selected)
    if not expected and selected == "c05-trial" and manifest["candidate"] == "offline-trial":
        expected = manifest["profiles"].get("default")
    if not expected or not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,47}", selected):
        raise ValueError("Select a profile listed in the approved candidate")
    filename = f"profile-{selected}.json"
    if manifest["programs_and_resources"].get(filename) != expected:
        raise ValueError("Profile is not covered by the approved inventory")
    for name, digest in manifest["programs_and_resources"].items():
        checked_path(directory, name, digest)
    allowed=set(manifest["programs_and_resources"]) | {"candidate.json", "SHA256SUMS.txt"}
    external=manifest.get("external")
    if external and (directory / external["name"]).exists():
        checked_path(directory, external["name"], external["sha256"])
        allowed.add(external["name"])
    for path in directory.rglob("*"):
        if path.is_symlink() or (path.is_file() and path.relative_to(directory).as_posix() not in allowed):
            raise ValueError("Candidate contains an unapproved file or link")
    profile = read(directory / filename)
    if profile["mode"] != "installed":
        raise ValueError("Choose an installed profile")
    return manifest, profile, expected


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("action", choices=("inventory", "launch"))
    cli.add_argument("candidate", type=Path)
    cli.add_argument("profile")
    cli.add_argument("--approve", required=True, help="Approved SHA-256 of candidate.json")
    args = cli.parse_args()
    try:
        directory = args.candidate.resolve(strict=True)
        manifest, profile, digest = verified(directory, args.approve, args.profile)
        if args.action == "inventory":
            slots = profile["lock"]["slots"]
            report = {"candidate": manifest["candidate"], "entry": profile["entry"], "slots": {}}
            for name, row in profile["packages"].items():
                plugin = row["manifest"]
                report["slots"][name] = {
                    "plugin": plugin["plugin"], "version": plugin["version"], "activation": plugin["activation"],
                    "services": row["grants"]["provide"], "dependencies": slots.get(name, {}).get("bindings", {}),
                    "settings": sorted(row["options"]), "events": row["grants"]["subscribe"],
                }
            print(json.dumps(report, indent=2))
            return 0
        exe = "MiaoWu.exe" if profile["platform"] == "windows" else "MiaoWu"
        if exe not in manifest["programs_and_resources"]:
            raise ValueError("Launch program missing from the approved inventory")
        return subprocess.run([directory / exe, "--profile", args.profile, digest], cwd=directory).returncode
    except (ValueError, OSError, KeyError) as error:
        cli.error(str(error))


if __name__ == "__main__":
    raise SystemExit(main())
