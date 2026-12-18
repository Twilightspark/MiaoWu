"""Assemble a C05 offline trial and a separate replacement QA candidate."""
import argparse
from copy import deepcopy
import json
from pathlib import Path
import shutil
import tarfile
from zipfile import ZIP_DEFLATED, ZipFile

from c03_package import ROOT, package as package_local, sha
from fetch_c04_weights import NAME, SIZE, SHA, URL


def write_json(path, value):
    path.write_bytes((json.dumps(value, indent=2, sort_keys=True) + "\n").encode("utf-8"))


def compare_stage(stage, expected):
    """Verify every shipped program against the single current build tree."""
    platform_bin = stage.parent / "bin"
    for name in expected:
        destination = stage / name
        built = (stage.parent / "src/app" if name.startswith("MiaoWu") else platform_bin) / name
        if not built.is_file() or sha(destination) != sha(built):
            raise ValueError(f"Stage outside the current build or digest mismatch: {name}")


def replacement(base, slot, entry, plugin, path):
    value = deepcopy(base)
    row = value["packages"][slot]
    row["manifest"].update(entry=entry, plugin=plugin)
    row["sha256"] = sha(path)
    value["lock"]["slots"][slot]["plugin"] = plugin
    if slot == "model":
        row["options"] = {}
    return value


def manifest(root, platform, kind, profile, variants, local_model=True, headless=False):
    files = {file.relative_to(root).as_posix(): sha(file)
             for file in sorted(root.rglob("*")) if file.is_file()}
    services = {slot: {"plugin": info["manifest"]["plugin"], "version": info["manifest"]["version"],
                       "services": info["manifest"]["provides"], "executable": info["manifest"]["entry"],
                       "sha256": info["sha256"]}
                for slot, info in profile["packages"].items()}
    candidate = {
        "format": 1, "candidate": kind, "platform": platform, "wire": "MW/2",
        "targets": ["Windows 7 SP1 x64", "Windows x64"] if platform == "windows" else ["Debian 13 x64"],
        "requirements": {
            "cpu": "x64 with SSE4.2",
            "graphics": "qwindows" if platform == "windows" else "xcb and a desktop session",
            "runtime": ("Bundled Qt 5.15.2 and MinGW 8.1 runtime DLLs" if platform == "windows" else
                        "Debian 13 Qt 5.15 system Core, Network, Gui and Widgets runtime libraries"),
            "fonts": "Chinese glyph coverage",
        },
        "programs_and_resources": files, "slots": services,
        "profiles": variants,
        "external": {"name": NAME, "size": SIZE, "sha256": SHA, "source": URL,
                     "notice": "Qwen2.5-0.5B-Instruct, Apache-2.0; supplied separately"},
    }
    if not local_model:
        candidate["requirements"]["cpu"] = "x64"
        candidate.pop("external")
    if headless:
        candidate["requirements"].update({
            "graphics": "none", "fonts": "none",
            "runtime": ("Bundled Qt Core, Qt Network and MinGW runtime" if platform == "windows" else
                        "Debian 13 Qt 5.15 system Core and Network runtime libraries"),
        })
    write_json(root / "candidate.json", candidate)
    files["candidate.json"] = sha(root / "candidate.json")
    (root / "SHA256SUMS.txt").write_bytes("".join(f"{digest}  {name}\n" for name,digest in sorted(files.items())).encode("ascii"))


def archive(root, output, platform):
    files = sorted(root.rglob("*"))
    if platform == "windows":
        with ZipFile(output, "w", ZIP_DEFLATED, compresslevel=5) as bundle:
            for file in files:
                if file.is_file():
                    bundle.write(file, file.relative_to(root).as_posix())
    else:
        with tarfile.open(output, "w:gz", compresslevel=5) as bundle:
            for file in files:
                if file.is_file():
                    bundle.add(file, arcname=file.relative_to(root).as_posix(), recursive=False)
    print(f"{output.name} {output.stat().st_size} {sha(output)}")


def package(stage, work, platform, output):
    windows = platform == "windows"
    suffix = ".exe" if windows else ""
    trial = work / "trial"
    qa = work / "acceptance"
    package_local(stage, trial, platform, local=True)
    old = trial / "profile-c04-local.json"
    base = json.loads(old.read_text(encoding="utf-8"))
    old.unlink()
    if windows:
        for name in ("run-c03-native.ps1", "run-c03-win7.cmd", "run-c04-win7.cmd", "run-c03.cmd", "prompts.txt"):
            (trial / name).unlink()
        runtime = {"Qt5Core.dll", "Qt5Network.dll", "Qt5Gui.dll", "Qt5Widgets.dll",
                   "libgcc_s_seh-1.dll", "libstdc++-6.dll", "libwinpthread-1.dll"}
        for file in trial.glob("*.dll"):
            if file.name not in runtime:
                file.unlink()
        for file in (trial/"platforms").iterdir():
            if file.name != "qwindows.dll" and file.is_file():
                file.unlink()
    applications = {"MiaoWu"+suffix, "mw_kernel"+suffix, "mw_process_guard"+suffix}
    applications.update(row["manifest"]["entry"] for row in base["packages"].values())
    compare_stage(stage, applications)
    profile = trial / "profile-c05-trial.json"
    write_json(profile, base)
    pin = sha(profile)
    if windows:
        (trial / "profile.sha256").write_bytes((pin+"\n").encode("ascii"))
        (trial / "chat.cmd").write_bytes(
            f'@echo off\r\nsetlocal\r\ncd /d "%~dp0"\r\n'
            f'set "PATH=%CD%;%SystemRoot%\\System32;%SystemRoot%"\r\n'
            f'MiaoWu.exe --profile c05-trial {pin}\r\n'.encode("ascii"))
    else:
        launcher = trial / "chat.sh"
        launcher.write_bytes(f'#!/bin/sh\ncd -- "$(dirname -- "$0")" && exec ./MiaoWu --profile c05-trial {pin}\n'.encode("ascii"))
        launcher.chmod(0o755)
    (trial / "README.txt").write_text((ROOT/"scripts/c05-trial.txt").read_text(encoding="utf-8"),encoding="utf-8")
    manifest(trial, platform, "offline-trial", base, {"default": pin})

    shutil.copytree(trial, qa)
    for name in ("profile-c05-trial.json", "profile.sha256", "chat.cmd" if windows else "chat.sh", "README.txt",
                 "candidate.json", "SHA256SUMS.txt"):
        path = qa / name
        if path.is_file():
            path.unlink()
    for name in ("c05_verify", "c05_model_fixture", "c05_agent_fixture"):
        binary = name+suffix
        shutil.copy2(stage.parent/"bin"/binary, qa/binary)
    variants_dir = qa/"qa"
    variants_dir.mkdir()
    base["packages"]["desktop"]["options"]["check-dir"] = {"type":"data-directory", "value":"controls"}
    modes = {"base":base}
    for slot, binary, plugin in (("model","c05_model_fixture","model.c05.fixture"), ("agent","c05_agent_fixture","agent.c05.fixture")):
        modes[slot] = replacement(base, slot, binary+suffix, plugin, qa/(binary+suffix))
        bad = deepcopy(base)
        bad["lock"]["slots"][slot]["version"] = "9.9.9"
        modes["bad-"+slot] = bad
    pins = {}
    for key, value in modes.items():
        target = variants_dir/f"{key}.json"
        write_json(target, value)
        pins[key] = sha(target)
    if windows:
        runner = (ROOT/"scripts/run-c05-win7.cmd").read_text(encoding="ascii")
        (qa/"run-c05-win7.cmd").write_bytes(runner.replace("\n","\r\n").encode("ascii"))
    (qa/"README.txt").write_text("C05 acceptance only. Place the approved GGUF here. "
                                "Run c05_verify with the full path to this directory. "
                                "On the Win7 test guest, run run-c05-win7.cmd from the prepared removable disk.\n",
                                encoding="ascii")
    manifest(qa, platform, "acceptance-only", base, pins)
    extension = ".zip" if windows else ".tar.gz"
    label = "windows-win7" if windows else "debian"
    archive(trial,output/("C05-"+label+"-trial-x64"+extension),platform)
    archive(qa,output/("C05-"+label+"-acceptance-x64"+extension),platform)


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("stage",type=Path)
    cli.add_argument("work",type=Path)
    cli.add_argument("platform",choices=("windows","linux"))
    cli.add_argument("output",type=Path)
    args=cli.parse_args()
    package(args.stage.resolve(),args.work.resolve(),args.platform,args.output.resolve())
