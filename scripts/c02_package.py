"""Assemble two C02 verification profiles using an installed staging tree."""
import argparse
import hashlib
import json
import shutil
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def package(stage, out, platform):
    suffix = ".exe" if platform == "windows" else ""
    files = ("MiaoWu", "mw_kernel", "mw_system_bus", "mw_desktop", "mw_demo_page",
             "mw_demo_echo", "mw_process_guard", "mw_skill_local", "mw_agent_default", "mw_storage_session")
    out.mkdir(parents=True, exist_ok=False)
    for entry in files:
        shutil.copy2(stage / (entry + suffix), out)
    if platform == "windows":
        for path in stage.glob("*.dll"):
            shutil.copy2(path, out)
        shutil.copytree(stage / "platforms", out / "platforms")
        shutil.copy2(stage.parent / "W04/Qt5Test.dll", out)
        shutil.copy2(stage.parent / "bin/test_skill.exe", out)
        shutil.copy2(ROOT / "scripts/run-c02.ps1", out)
    source = ROOT / "tests/fixtures/demo"
    entries = {"bus": "mw_system_bus", "desktop": "mw_desktop",
               "page": "mw_demo_page", "echo": "mw_demo_echo"}
    descriptors = {}
    def write(name, descriptor):
        path = out / f"profile-{name}.json"
        path.write_bytes((json.dumps(descriptor, indent=2) + "\n").encode())
        descriptors[name] = sha(path)

    for name, slots, entry in (("check-echo", ["echo"], "echo"),
                               ("check-desktop", ["desktop", "page", "echo"], "desktop")):
        lock = json.loads((source / "lock.json").read_text())
        del lock["scopes"]["wsB"]
        lock["slots"] = {slot: lock["slots"][slot+"A"] for slot in slots}
        rows = {}
        for slot in ["bus", *slots]:
            manifest = json.loads((source / f"{slot}.json").read_text())
            binary = entries[slot] + suffix
            manifest["entry"] = binary
            if len(slots) == 1 and slot == "echo":
                manifest.update(activation="startup", idleMs=0)
            bindings = lock["slots"].get(slot, {}).get("bindings", {})
            lock["slots"].get(slot, {}).update(
                bindings={alias: ref[:-1] for alias, ref in bindings.items()})
            rows[slot] = dict(manifest=manifest, sha256=sha(out / binary),
                              grants=dict(call=sorted(bindings), provide=manifest["provides"],
                                          subscribe=manifest["subscribe"], publish=manifest["publish"]),
                              options={"workspace": {"type": "literal", "value": "wsA"}}
                              if slot == "desktop" else {}, writer=False)
        descriptor = dict(format=1, mode="check", platform=platform, entry=entry, packages=rows, lock=lock)
        write(name, descriptor)
        if name == "check-desktop":
            write("c02-installed", dict(descriptor,mode="installed"))
            rows["page"]["options"] = {"file": {"type": "data-child", "value": "../escape"}}
            write("bad-config", descriptor)
            rows["page"]["options"] = {}
            del rows["page"]
            write("missing-package", descriptor)
    (out / "digests.txt").write_text("".join(f"{key} {value}\n" for key,value in descriptors.items()),encoding="ascii")
    (out / "profiles.json").write_text(json.dumps(descriptors,indent=2), encoding="ascii")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("stage", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("platform", choices=["windows", "linux"])
    args = parser.parse_args()
    package(args.stage, args.output, args.platform)
