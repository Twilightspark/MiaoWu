"""Assemble the optional Chat Completions deployment from the C03 desktop profile."""
import argparse
import json
from pathlib import Path
import shutil
import uuid

from c03_package import package as base_package, sha


def write_json(path, value):
    path.write_bytes((json.dumps(value, indent=2) + "\n").encode("utf-8"))


def package(stage, output, platform, fixture_port, check=False):
    go = fixture_port is None
    profile = "c04b-go" if go else "c04b-fixture"
    route_model = "deepseek-v4.1-flash" if go else "fixture-model"
    adapter = {"connection": "approved", "revision": "r1", "model": route_model}
    if go:
        adapter["goSession"] = "main-" + uuid.uuid4().hex
    route = {
        "endpoint": ("https://opencode.ai/inference/go/openai/v1/chat/completions" if go
                     else f"http://127.0.0.1:{fixture_port}/chat"),
        "caller": "model", "scope": "personal", "revision": "r1",
        "protocol": "chat-completions", "model": route_model,
        "credentialEnv": "MW_MODEL_SECRET_OPENCODE_GO" if go else "",
        "fixture": not go, "openCodeGo": go, "maxOutput": 512 if go else 64,
        "timeoutMs": 90000, "idleMs": 45000,
    }
    package_remote(stage, output, platform, profile, "model.openai.chat", "mw_model_openai_chat",
                   "DeepSeek-Flash" if go else "Chat-Completions-Fixture", adapter, route, check)


def package_remote(stage, output, platform, profile, plugin, executable, display, adapter, route, check,
                   session="main"):
    suffix = ".exe" if platform == "windows" else ""
    base_package(stage, output, platform, remote=True)
    config = output / "profile-c03-chat-check.json"
    deploy = json.loads(config.read_text(encoding="utf-8"))
    if check:
        deploy["mode"] = "check"
    config.unlink()
    for filename, value in (("chat-adapter.json", adapter), ("sse-routes.json", {adapter["connection"]: route})):
        write_json(output / filename, value)

    def row_options(option, filename):
        return {option: {"type": "resource-file", "value": filename},
                option+"-sha256": {"type": "literal", "value": sha(output / filename)}}

    rows = deploy["packages"]
    slots = deploy["lock"]["slots"]
    model = rows["model"]
    model_exe = executable + suffix
    gateway_exe = "mw_sse_gateway" + suffix
    for exe in (model_exe, gateway_exe):
        shutil.copy2(stage.parent / "bin" / exe, output)
    model["manifest"].update(plugin=plugin, entry=model_exe, activation="startup",
                             needs={"transport": {"service": "model.sse@1", "required": True, "features": ["stream"]}})
    model.update(sha256=sha(output / model_exe), options=row_options("config","chat-adapter.json"))
    model["grants"]["call"] = ["transport"]
    slots["model"].update(plugin=plugin, bindings={"transport":"gateway"})
    rows["gateway"] = {
        "manifest": dict(model["manifest"], plugin="system.model.sse", entry=gateway_exe, activation="demand",
                         provides=["model.sse@1"], needs={}),
        "sha256": sha(output / gateway_exe), "options": row_options("profiles","sse-routes.json"),
        "grants": {"provide": ["model.sse@1"], "call": [], "publish": [], "subscribe": []}, "writer": False,
    }
    if route["credentialEnv"]:
        rows["gateway"]["secretEnv"] = [route["credentialEnv"]]
    slots["gateway"] = dict(slots["model"], plugin="system.model.sse", bindings={})
    rows["chat"]["options"]["model"]["value"] = display
    rows["chat"]["options"]["session"]["value"] = session
    rows["chat"]["options"]["timeout-ms"] = {"type": "literal", "value": "100000"}
    config = output / f"profile-{profile}.json"
    write_json(config, deploy)
    digest = sha(config)
    mode = "--check-profile" if check else "--profile"
    (output / "prompts.txt").write_text("我家的猫叫小橘。请只回复名字。\n刚才那只猫叫什么？只回复名字。\n", encoding="utf-8")
    if platform == "windows":
        for name in ("run-c03.cmd", "run-c03-win7.cmd", "run-c03-native.ps1"):
            (output / name).unlink()
        (output / "profile.sha256").write_text(digest+"\n", encoding="ascii")
        (output / "chat.cmd").write_bytes(
            f'@echo off\r\ncd /d "%~dp0"\r\nMiaoWu.exe {mode} {profile} {digest}\r\n'.encode("ascii"))
    else:
        (output / "chat.sh").write_text(
            f'#!/bin/sh\ncd -- "$(dirname -- "$0")" && exec ./MiaoWu {mode} {profile} {digest}\n',
            encoding="ascii")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("stage", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("platform", choices=["windows", "linux"])
    target = cli.add_mutually_exclusive_group(required=True)
    target.add_argument("--go", action="store_true")
    target.add_argument("--fixture-port", type=int, metavar="PORT")
    cli.add_argument("--check", action="store_true", help="Use an isolated smoke-test profile")
    args = cli.parse_args()
    if args.fixture_port is not None and not 1 <= args.fixture_port <= 65535:
        cli.error("--fixture-port must be between 1 and 65535")
    package(args.stage, args.output, args.platform, args.fixture_port, args.check)
