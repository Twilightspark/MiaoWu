"""Build a C03 chat acceptance directory with a deterministic test model."""
import argparse
import json
import hashlib
import shutil
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = Path(__file__).resolve().parents[1]
PROFILE = "c03-chat-check"


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def package(stage, output, platform, local=False, remote=False):
    if local and remote:
        raise ValueError("A profile can use only one model backend")
    profile = "c04-local" if local else PROFILE
    suffix = ".exe" if platform == "windows" else ""
    source = ROOT / "tests/fixtures/minimal-chat"
    output.mkdir(parents=True, exist_ok=False)
    for name in ("MiaoWu", "mw_kernel", "mw_process_guard"):
        shutil.copy2(stage / (name + suffix), output)
    options = {
        "desktop": {"workspace": "personal", "auto-page": "on"},
        "chat": {"workspace": "personal", "session": "main", "model": "TEST-FIXTURE"},
        "agent": {"workspace": "personal"},
    }
    if local:
        options["chat"].update(model="Qwen2-5-0-5B-Q4_K_M", **{"timeout-ms":"120000"})
        licensing = output / "licenses"
        licensing.mkdir()
        shutil.copy2(stage / "licenses/llama.cpp.txt", licensing)
    lock = json.loads((source / "lock.json").read_text())
    rows = {}
    for slot in ["bus", *lock["slots"]]:
        manifest = json.loads((source / f"{slot}.json").read_text())
        entry = manifest["entry"].removesuffix(".exe") + suffix
        path = stage / entry
        if slot == "model" and not local and not remote:
            manifest["plugin"] = "model.fixture"
            lock["slots"][slot]["plugin"] = "model.fixture"
            entry = "c03_model_fixture" + suffix
            path = stage.parent / "bin" / entry
        if slot == "chat":
            manifest["features"].append("events")
            manifest["subscribe"].append("system.offline")
        manifest["entry"] = entry
        pending_model = slot == "model" and remote
        if not pending_model:
            shutil.copy2(path, output / entry)
        params = {key: dict(type="literal", value=value) for key, value in options.get(slot, {}).items()}
        if slot == "model" and local:
            params["weights"] = dict(type="resource-file",value="qwen2.5-0.5b-instruct-q4_k_m.gguf")
        if slot == "store":
            params["storage-root"] = dict(type="data-directory", value="sessions")
        bindings = lock["slots"].get(slot, {}).get("bindings", {})
        rows[slot] = dict(manifest=manifest, sha256="" if pending_model else sha(output / entry), writer=slot=="store",
                          options=params, grants=dict(call=sorted(bindings),provide=manifest["provides"],
                                                      publish=manifest["publish"],subscribe=manifest["subscribe"]))
    descriptor = dict(format=1,mode="installed",platform=platform,entry="desktop",packages=rows,lock=lock)
    config = output / f"profile-{profile}.json"
    config.write_bytes((json.dumps(descriptor,indent=2)+"\n").encode())
    executable = "MiaoWu" + suffix
    if platform == "windows":
        for path in stage.glob("*.dll"):
            shutil.copy2(path, output)
        shutil.copytree(stage / "platforms", output / "platforms")
        if not local and not remote:
            shutil.copy2(stage.parent / "W04/Qt5Test.dll", output)
            shutil.copy2(stage.parent / "bin/test_chat.exe", output)
        shutil.copy2(ROOT / "scripts/run-c03-native.ps1",output)
        (output / "run-c03-win7.cmd").write_bytes((ROOT / "scripts/run-c03-win7.cmd").read_text().replace("\n","\r\n").encode("ascii"))
        if local:
            shutil.copy2(ROOT / "scripts/run-c04-win7.cmd",output)
            (output / "prompts.txt").write_bytes(
                "请记住我的猫叫小橘。请回复这只猫的名字。\n刚才我说猫叫什么？只回复名字。\n".encode("utf-8"))
        (output / "profile.sha256").write_text(sha(config)+"\n",encoding="ascii")
        (output / "chat.cmd").write_bytes(
            f'@echo off\r\ncd /d "%~dp0"\r\n{executable} --profile {profile} {sha(config)} > "%~dp0native.txt" 2>&1\r\n'.encode())
        (output / "run-c03.cmd").write_bytes(
            ('@echo off\r\ncd /d "%~dp0"\r\nset "QT_QPA_PLATFORM=windows"\r\n'
             'set "MW_TEST_BUS=%CD%\\mw_system_bus.exe"\r\n'
             'set "MW_TEST_GUARD=%CD%\\mw_process_guard.exe"\r\n'
             'test_chat.exe -o C03-result.txt,txt\r\n').encode())
    else:
        (output / "chat.sh").write_text(
            f'#!/bin/sh\ncd -- "$(dirname -- "$0")" && exec ./{executable} --profile {profile} {sha(config)}\n',
            encoding="ascii")
    return output


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("stage", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("platform", choices=["windows","linux"])
    cli.add_argument("--zip", type=Path)
    cli.add_argument("--local", action="store_true", help="Package the C04 CPU provider without its separate GGUF weight")
    args = cli.parse_args()
    directory = package(args.stage,args.output,args.platform,args.local)
    if args.zip:
        with ZipFile(args.zip,"w",ZIP_DEFLATED) as archive:
            rows = []
            for file in sorted(directory.rglob("*")):
                if file.is_file():
                    name = file.relative_to(directory).as_posix()
                    archive.write(file,name)
                    rows.append(f"{sha(file)}  {name}\n")
            archive.writestr("SHA256SUMS.txt","".join(rows))
