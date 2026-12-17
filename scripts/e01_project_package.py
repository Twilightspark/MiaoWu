"""Assemble a project chat from its directory or from its ID in Didi's project list."""

import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

from c05_package import manifest, sha, write_json
from d_capabilities import verified


def project_from_entry(tool, registry, folder, project_id):
    selector = ("register", str(folder.resolve(strict=True))) if folder is not None else ("resolve", project_id)
    command = [str(tool.resolve(strict=True)), selector[0], str(registry.resolve(strict=True)), selector[1]]
    result = subprocess.run(command, check=True, capture_output=True)
    project = json.loads(result.stdout)
    if not re.fullmatch(r"p-[0-9a-f]{32}", project["id"]):
        raise ValueError("Invalid project ID returned by the registry")
    return project["id"]


def enable_context(target, profile, binaries, suffix):
    rows = profile["packages"]
    store, agent = rows["store"], rows["agent"]
    # An older C05 trial may predate token budgeting and safe KV prefix reuse.
    model_name = "mw_model_local" + suffix
    if rows["model"]["manifest"]["entry"] != model_name:
        raise ValueError("Project context requires the offline model")
    shutil.copy2(binaries / model_name, target / model_name)
    rows["model"]["sha256"] = sha(target / model_name)
    store_name = "mw_storage_context" + suffix
    (target / store["manifest"]["entry"]).unlink()
    shutil.copy2(binaries / store_name, target / store_name)
    store["manifest"]["entry"] = store_name
    store["sha256"] = sha(target / store_name)
    service = "session.context@1"
    store["manifest"]["provides"].append(service)
    # The packaging descriptor's grants may originate from distinct decoded JSON lists.
    store["grants"]["provide"].append(service)
    agent_name = agent["manifest"]["entry"]
    shutil.copy2(binaries / agent_name, target / agent_name)
    agent["sha256"] = sha(target / agent_name)
    agent["manifest"]["needs"]["context"] = {"service": service, "required": True, "features": []}
    agent["options"]["context"] = {"type": "literal", "value": "on"}
    agent["grants"]["call"].append("context")
    profile["lock"]["slots"]["agent"]["bindings"]["context"] = "store"
    store["manifest"]["provides"].append("session.manage@1")
    store["grants"]["provide"].append("session.manage@1")
    chat = rows["chat"]
    chat_name = chat["manifest"]["entry"]
    shutil.copy2(binaries / chat_name, target / chat_name)
    chat["sha256"] = sha(target / chat_name)
    chat["manifest"]["needs"]["manage"] = {"service": "session.manage@1", "required": True, "features": []}
    chat["options"]["manage"] = {"type": "literal", "value": "on"}
    chat["grants"]["call"].append("manage")
    profile["lock"]["slots"]["chat"]["bindings"]["manage"] = "store"
    service = "knowledge.answer@1"
    executable = "mw_knowledge_answer" + suffix
    shutil.copy2(binaries / executable, target / executable)
    rows["answers"] = {
        "manifest": {**store["manifest"], "entry": executable, "plugin": "knowledge.answer",
                     "provides": [service], "activation": "demand", "needs": {}},
        "sha256": sha(target / executable), "writer": False,
        "options": {"state": {"type": "data-directory", "value": "state"}},
        "grants": {"provide": [service], "call": [], "publish": [], "subscribe": []},
    }
    slots = profile["lock"]["slots"]
    slots["answers"] = {**slots["store"], "plugin": "knowledge.answer", "bindings": {}}
    slots["chat"]["bindings"]["answers"] = "answers"
    chat["manifest"]["needs"]["answers"] = {"service": service, "required": True, "features": []}
    chat["grants"]["call"].append("answers")


def package(base, output, approval, project, session, context_binaries=None):
    if not re.fullmatch(r"[A-Za-z][A-Za-z0-9_-]{0,79}", session):
        raise ValueError("Use a session ID that starts with a letter and is at most 80 characters")
    source = base.resolve(strict=True)
    receipt, profile, _ = verified(source, approval, "c05-trial")
    if receipt["candidate"] not in {"offline-trial-with-help", "offline-trial-with-viewer",
                                   "offline-trial-with-direct-assistant"}:
        raise ValueError("Choose an approved offline chat composition")
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new output directory")
    lock = profile["lock"]
    lock["scopes"][project] = lock["scopes"].pop("personal")
    for slot in lock["slots"].values():
        if slot["scope"] != "personal":
            raise ValueError("Expected a single personal workspace")
        slot["scope"] = project
    for row in profile["packages"].values():
        options = row["options"]
        if "workspace" in options:
            options["workspace"] = {"type": "literal", "value": project}
        if "session" in options:
            options["session"] = {"type": "literal", "value": session}
    if profile["packages"]["chat"]["options"]["session"]["value"] != session:
        raise ValueError("Chat package has no session selector")

    with tempfile.TemporaryDirectory(prefix=".e01-", dir=output.parent) as work:
        target = Path(work) / "project"
        excluded = {"candidate.json", "SHA256SUMS.txt", "profile-c05-trial.json",
                    receipt["external"]["name"]}
        shutil.copytree(source, target, ignore=lambda path, names:
                        excluded.intersection(names) if Path(path) == source else ())
        if context_binaries is not None:
            enable_context(target, profile, context_binaries, ".exe" if receipt["platform"] == "windows" else "")
        name = "profile-" + project + ".json"
        write_json(target / name, profile)
        digest = sha(target / name)
        (target / "profile.sha256").write_bytes((digest + "\n").encode("ascii"))
        if receipt["platform"] == "windows":
            command = target / "chat.cmd"
            launch = f'@echo off\r\ncd /d "%~dp0"\r\nMiaoWu.exe --profile {project} {digest}\r\n'
        else:
            command = target / "chat.sh"
            launch = f'#!/bin/sh\ncd -- "$(dirname -- "$0")" && exec ./MiaoWu --profile {project} {digest}\n'
        command.write_bytes(launch.encode("ascii"))
        (target / "README.txt").write_text(f"MiaoWu project {project}\nSession {session}\n"
                                          "Place the same approved GGUF used by the personal chat beside the launcher.\n",
                                          encoding="ascii")
        manifest(target, receipt["platform"], "offline-project-chat", profile, {project: digest})
        target.rename(output)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("base", type=Path)
    cli.add_argument("registry", type=Path)
    cli.add_argument("project_tool", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--approve", required=True)
    cli.add_argument("--session", default="main")
    cli.add_argument("--context-binaries", type=Path,
                     help="Use rebuilt store and assistant with automatic local context extraction")
    entry = cli.add_mutually_exclusive_group(required=True)
    entry.add_argument("--folder", type=Path)
    entry.add_argument("--didi-project")
    args = cli.parse_args()
    try:
        project = project_from_entry(args.project_tool, args.registry, args.folder, args.didi_project)
        package(args.base, args.output, args.approve, project, args.session, args.context_binaries)
        print(project)
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as error:
        cli.error(str(error))
