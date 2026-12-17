"""Install a pinned text viewer beside D02, or assemble the D04 viewer-only product."""

import argparse
import json
from pathlib import Path
import shutil
import tempfile

from c04b_package import write_json
from c05_package import manifest, sha


def package(trial, binaries, document, output, approved, standalone, check):
    if sha(trial / "candidate.json") != approved:
        raise ValueError("Candidate does not match its approved digest")
    base = json.loads((trial / "candidate.json").read_bytes())
    files = {p.relative_to(trial).as_posix(): sha(p) for p in trial.rglob("*")
             if p.is_file() and p.name not in {"candidate.json", "SHA256SUMS.txt"}}
    if files != base["programs_and_resources"] or base["candidate"] != "offline-trial-with-search":
        raise ValueError("Use a clean D02 trial directory")
    if output.exists() or output.is_symlink() or document.is_symlink() or not document.is_file():
        raise ValueError("Choose a regular local text file and a new output directory")
    with document.open("rb") as stream:
        content = stream.read(16385)
    if len(content)>16384 or b"\x00" in content:
        raise ValueError("Text must be UTF-8 and at most 16 KiB")
    content.decode("utf-8-sig")
    platform = base["platform"]
    windows = platform == "windows"
    suffix = ".exe" if windows else ""
    with tempfile.TemporaryDirectory(prefix=".d03-", dir=output.parent) as work:
        candidate = Path(work) / "candidate"
        shutil.copytree(trial, candidate)
        config = candidate / "profile-c05-trial.json"
        profile = json.loads(config.read_bytes())
        config.unlink()
        (candidate / "candidate.json").unlink()
        (candidate / "SHA256SUMS.txt").unlink()
        rows = profile["packages"]
        slots = profile["lock"]["slots"]
        desktop = rows["desktop"]
        page_manifest = rows["search"]["manifest"]
        page_name = "mw_ui_text_view" + suffix
        source_name = "mw_skill_local" + suffix
        for name in (page_name,source_name):
            shutil.copy2(binaries / name, candidate / name)
        approved_copy = candidate / "skill-document.txt"
        approved_copy.write_bytes(content)
        service = "ui.view.text@1"
        source_service = "skill.read@1"
        needed = lambda name: {"service": name, "required": True, "features": []}
        page = {**page_manifest, "plugin": "ui.text.viewer", "entry": page_name,
                "provides": [service], "needs": {"surface": needed("ui.surface@1"), "source": needed(source_service)}}
        source = {**page_manifest, "plugin": "source.local.text", "entry": source_name,
                  "role": "service", "activation": "demand", "provides": [source_service], "needs": {}}
        workspace = rows["search"]["options"]["workspace"]
        def row(metadata, options, calls):
            return {"manifest": metadata, "sha256": sha(candidate / metadata["entry"]), "writer": False,
                    "options": options, "grants": {"provide": metadata["provides"], "call": calls,
                                                   "publish": [], "subscribe": []}}
        rows["viewer"] = row(page, {"workspace": workspace}, ["source","surface"])
        rows["source"] = row(source, {
            "workspace": workspace,
            "skill-file": {"type": "resource-file", "value": approved_copy.name},
            "skill-sha256": {"type": "literal", "value": sha(approved_copy)},
        }, [])
        slots["viewer"] = {**slots["search"], "plugin": page["plugin"],
                           "bindings": {"surface": "desktop", "source": "source"}}
        slots["source"] = {**slots["search"], "plugin": source["plugin"], "bindings": {}}
        if standalone:
            profile_name = "d04-viewer"
            for name in ("chat","search","agent","model","store"):
                (candidate / rows.pop(name)["manifest"]["entry"]).unlink()
                del slots[name]
            shutil.rmtree(candidate / "licenses")
            desktop["manifest"]["needs"] = {"page": {**needed(service), "required": False}}
            desktop["options"].pop("page-entry-search")
            slots["desktop"]["bindings"] = {"page": "viewer"}
        else:
            profile_name = "c05-trial"
            desktop["manifest"]["needs"]["viewer"] = {**needed(service),"required": False}
            desktop["options"]["page-entry-viewer"] = {"type": "literal", "value": "Open_text"}
            slots["desktop"]["bindings"]["viewer"] = "viewer"
        desktop["grants"]["call"] = sorted(slots["desktop"]["bindings"])
        profile["mode"] = "check" if check else "installed"
        config = candidate / f"profile-{profile_name}.json"
        write_json(config, profile)
        digest = sha(config)
        (candidate / "profile.sha256").write_bytes((digest + "\n").encode("ascii"))
        mode = "--check-profile" if check else "--profile"
        if windows:
            launch = f'@echo off\r\ncd /d "%~dp0"\r\nMiaoWu.exe {mode} {profile_name} {digest}\r\n'
        else:
            launch = f'#!/bin/sh\ncd -- "$(dirname -- "$0")" && exec ./MiaoWu {mode} {profile_name} {digest}\n'
        (candidate / ("chat.cmd" if windows else "chat.sh")).write_bytes(launch.encode("ascii"))
        if standalone:
            (candidate / "README.txt").write_bytes(
                b"MiaoWu text viewer. Launch chat.cmd on Windows or sh chat.sh on Debian.\n"
                b"This deployment displays the single approved UTF-8 snapshot. "
                b"Deleting it does not affect the source document.\n")
        manifest(candidate, platform, "viewer-only" if standalone else "offline-trial-with-viewer",
                 profile, {profile_name: digest}, local_model=not standalone)
        candidate.rename(output)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("trial", type=Path)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("document", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--approve", required=True, help="Approved D02 candidate.json SHA-256")
    cli.add_argument("--standalone", action="store_true")
    cli.add_argument("--check", action="store_true")
    args = cli.parse_args()
    try:
        package(args.trial,args.binaries,args.document,args.output,args.approve,args.standalone,args.check)
    except (ValueError, OSError, KeyError) as error:
        cli.error(str(error))
