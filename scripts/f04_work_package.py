"""Assemble an opt-in project work profile from a pinned C05 trial."""

import argparse
from copy import deepcopy
from pathlib import Path
import re
import shutil
import tempfile
from zipfile import ZipFile

from c05_package import archive, manifest, write_json
from d_capabilities import sha, verified
from verify_f03 import C04A_WIN7, TLS_RUNTIME


PROFILE = "f04-work"
SAMPLE = "指标,金额\n收入,120\n备注,F04_PRIVATE_UNSELECTED\n".encode("utf-8")
TESTS = ("verify_work", "verify_action", "test_chat", "test_model", "mw_model_gateway",
         "mw_model_provider", "mw_model_openai_responses", "mw_model_anthropic_messages", "mw_agent_default")


def options(**fields):
    return {name.replace("_", "-"): {"type": "literal", "value": value} for name, value in fields.items()}


def resource(name):
    return {"type": "resource-file", "value": name}


def attach(profile, source, target, alias, service, stream=False):
    row = profile["packages"][source]
    row["manifest"]["needs"][alias] = dict(service=service, required=True, features=["stream"] if stream else [])
    row["grants"]["call"].append(alias)
    profile["lock"]["slots"][source]["bindings"][alias] = target


def package(base, approval, binaries, output, workspace, source, tls=None, qt_test=None):
    description, profile, _ = verified(base, approval, "c05-trial")
    platform = description["platform"]
    win = platform == "windows"
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new output directory")
    if not re.fullmatch(r"p-[0-9a-f]{32}|p-f04fixture", workspace):
        raise ValueError("Choose a concrete project ID")
    if tls and (not win or not qt_test or sha(tls) != C04A_WIN7):
        raise ValueError("Windows offline acceptance requires approved C04a test TLS and Qt5Test")
    suffix = ".exe" if win else ""
    payload = source.read_bytes() if source else SAMPLE
    if not payload or len(payload) > 16384 or b"\x00" in payload or payload.startswith(b"\xef\xbb\xbf"):
        raise ValueError("Choose a UTF-8 snapshot of 1 to 16384 bytes")
    payload.decode("utf-8")
    with tempfile.TemporaryDirectory(prefix=".f04-", dir=output.parent) as work:
        stage = Path(work) / "candidate"
        removed = {"profile-c05-trial.json", "candidate.json", "SHA256SUMS.txt", "profile.sha256",
                   "chat.cmd", "chat.sh", "README.txt", "mw_model_local" + suffix, "mw_agent_default" + suffix,
                   description["external"]["name"]}
        shutil.copytree(base, stage, ignore=lambda path, names: removed.intersection(names) if Path(path) == base else ())
        (stage / "snapshot.txt").write_bytes(payload)
        digest = sha(stage / "snapshot.txt")
        rows, slots = profile["packages"], profile["lock"]["slots"]
        scopes = profile["lock"]["scopes"]
        scopes[workspace] = scopes.pop("personal")
        for slot in slots.values():
            slot["scope"] = workspace

        for key in ("desktop", "chat"):
            rows[key]["options"]["workspace"] = options(workspace=workspace)["workspace"]
        chat = rows["chat"]
        # Work grants bind the caller instance to the chat slot at startup.
        chat["manifest"]["activation"] = "startup"
        chat["options"].update(options(work="on", model="DeepSeek-v4-flash"))
        shutil.copy2(binaries / chat["manifest"]["entry"], stage / chat["manifest"]["entry"])
        chat["sha256"] = sha(stage / chat["manifest"]["entry"])
        attach(profile, "chat", "agent", "work", "work.turn@1")

        def assign(slot, plugin, exe, services, arguments, activation="startup", writer=False):
            entry = exe + suffix
            shutil.copy2(binaries / entry, stage / entry)
            rows[slot] = dict(manifest=dict(manifest=2, plugin=plugin, version="1.0.0", entry=entry,
                role="service", activation=activation, idleMs=0, wire=[2], features=["stream"],
                provides=services, needs={}, publish=[], subscribe=[]), sha256=sha(stage / entry),
                writer=writer, options=arguments, grants=dict(provide=services, call=[], publish=[], subscribe=[]))
            slots[slot] = dict(plugin=plugin, version="1.0.0", scope=workspace, priority=0, share=False, bindings={})

        write_json(stage / "model-plan.json", dict(connection="f04route", revision="r1", model="deepseek-v4-flash",
                   share=dict(scope=workspace, manager="manager", coordinator="agent")))
        write_json(stage / "model-routes.json", {"f04route": dict(endpoint="https://api.deepseek.com/chat/completions",
            caller="model", scope=workspace, revision="r1", protocol="chat-completions", model="deepseek-v4-flash",
            credentialEnv="MW_MODEL_SECRET_DEEPSEEK", fixture=False, openCodeGo=False, plan=True, share=True,
            maxOutput=512, timeoutMs=30000, idleMs=10000)})
        arguments = options(plan="on", config_sha256=sha(stage / "model-plan.json"))
        arguments["config"] = resource("model-plan.json")
        assign("model", "model.projectplan", "mw_model_openai_chat", ["model.plan@1", "model.plan.resume@1"], arguments)
        arguments = options(plan="on", profiles_sha256=sha(stage / "model-routes.json"))
        arguments["profiles"] = resource("model-routes.json")
        assign("gateway", "system.projectgateway", "mw_sse_gateway", ["model.sse@1", "model.plan.transport@1"],
               arguments, "demand")
        rows["gateway"]["secretEnv"] = ["MW_MODEL_SECRET_DEEPSEEK"]
        assign("agent", "agent.work", "mw_agent_work", ["agent.run@1", "work.turn@1"],
               options(workspace=workspace, client="chat", resource="quarter", digest=digest))
        assign("manager", "tool.action", "mw_tool_action", ["action.dispatch@1"],
               options(workspace=workspace, client="agent", resource="quarter", revision="r1", digest=digest,
                       connection="f04route", route_revision="r1"))
        assign("approval", "ui.action.approval", "mw_ui_action_approval", ["action.approval@1"],
               options(workspace=workspace, manager="manager", share="on"), "demand")
        arguments = options(workspace=workspace, manager="manager", resource="quarter", digest=digest)
        arguments["file"] = resource("snapshot.txt")
        assign("snapshot", "tool.snapshot", "mw_tool_snapshot", ["tool.snapshot@1"], arguments, "demand")
        for name in ("audit", "ledger"):
            arguments = options(workspace=workspace, manager="manager", kind=name)
            arguments["root"] = {"type": "data-directory", "value": name}
            assign(name, "storage.action." + name, "mw_action_journal", ["action."+name+"@1"],
                   arguments, "demand", True)
        for from_slot, target, alias, service in (
            ("agent", "store", "read", "session.read@1"),
            ("agent", "store", "write", "session.write@1"),
            ("agent", "manager", "actions", "action.dispatch@1"),
            ("agent", "model", "plan", "model.plan@1"),
            ("manager", "model", "resume", "model.plan.resume@1"),
            ("manager", "approval", "approval", "action.approval@1"),
            ("manager", "snapshot", "snapshot", "tool.snapshot@1"),
            ("manager", "audit", "audit", "action.audit@1"),
            ("manager", "ledger", "ledger", "action.ledger@1"),
            ("model", "gateway", "transport", "model.plan.transport@1"),
        ):
            attach(profile, from_slot, target, alias, service, alias == "transport")
        descriptor = stage / ("profile-"+PROFILE+".json")
        write_json(descriptor, profile)
        pin = sha(descriptor)
        launcher = stage / ("work.cmd" if win else "work.sh")
        if win:
            launcher.write_bytes(f'@echo off\r\ncd /d "%~dp0"\r\nMiaoWu.exe --profile {PROFILE} {pin}\r\n'.encode("ascii"))
        else:
            launcher.write_text(f'#!/bin/sh\ncd -- "$(dirname -- "$0")"\nexec ./MiaoWu --profile {PROFILE} {pin}\n',
                                encoding="ascii", newline="\n")
            launcher.chmod(0o755)
        variants = {PROFILE: pin}
        if tls:
            for test in TESTS:
                shutil.copy2(binaries / (test + suffix), stage / (test + suffix))
            shutil.copy2(qt_test, stage / "Qt5Test.dll")
            with ZipFile(tls) as archive_file:
                for name in TLS_RUNTIME:
                    (stage / name).write_bytes(archive_file.read(name))
            check = deepcopy(profile)
            check["mode"] = "check"
            check_path = stage / "profile-f04-check.json"
            write_json(check_path, check)
            variants["f04-check"] = sha(check_path)
            commands = [
                "@echo off", "setlocal", 'cd /d "%~dp0"',
                'set "PATH=%CD%;%SystemRoot%\\System32;%SystemRoot%"', 'set "QT_QPA_PLATFORM=windows"',
                'set "MW_TEST_BUS=%CD%\\mw_system_bus.exe"', 'set "MW_TEST_GUARD=%CD%\\mw_process_guard.exe"',
                'set "MW_MODEL_SECRET_DEEPSEEK="', 'set "MW_TEST_F04_ONLINE="',
                'set "MW_TEST_PROVIDER="', 'set "MW_TEST_C04B_GO="',
                "verify_work.exe protocol -o F04-work.txt,txt", "if errorlevel 1 exit /b 1",
                "verify_action.exe -o F04-action.txt,txt", "if errorlevel 1 exit /b 1",
                "test_chat.exe -o F04-chat.txt,txt", "if errorlevel 1 exit /b 1",
                "test_model.exe planTransport sseTransport responsesTransport messagesTransport -o F04-model.txt,txt",
                "if errorlevel 1 exit /b 1",
                f'MiaoWu.exe --check-profile f04-check {variants["f04-check"]} > F04-profile.txt 2>&1',
                "if errorlevel 1 exit /b 1",
                'findstr /X /C:"stopped residual=0" F04-profile.txt >nul', "if errorlevel 1 exit /b 1",
                "echo F04 offline acceptance PASS", "exit /b 0",
            ]
            (stage / "run-f04.cmd").write_bytes(("\r\n".join(commands)+"\r\n").encode("ascii"))
        manifest(stage, platform, "f04-project-work" if not tls else "f04-work-acceptance", profile, variants, local_model=False)
        stage.rename(output)
    return platform


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("base", type=Path)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--approve", required=True)
    cli.add_argument("--project", default="p-f04fixture")
    cli.add_argument("--source", type=Path)
    cli.add_argument("--tls-fixture", type=Path)
    cli.add_argument("--qt-test", type=Path)
    cli.add_argument("--archive", type=Path)
    args = cli.parse_args()
    try:
        if args.archive and (args.archive.exists() or args.archive.is_symlink()):
            raise ValueError("Choose a new archive path")
        platform = package(args.base.resolve(strict=True), args.approve, args.binaries, args.output, args.project,
                           args.source, args.tls_fixture, args.qt_test)
        if args.archive:
            archive(args.output, args.archive, platform)
    except (ValueError, OSError, KeyError) as error:
        cli.error(str(error))


if __name__ == "__main__":
    main()
