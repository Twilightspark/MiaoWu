"""Prepare a data-only C01 fixture from the actual build outputs."""
import argparse
import copy
import hashlib
import json
import shutil
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DESIGN = ROOT / "tests/fixtures/minimal-chat"
SLOTS = ("bus", "desktop", "chat", "store", "agent", "model")
APIS = ("model.openai.chat", "model.openai.responses", "model.anthropic.messages")


def read(path):
    return json.loads(path.read_bytes())


def write(path, value):
    path.write_bytes((json.dumps(value, indent=2) + "\n").encode())


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def create(stage, output, platform):
    suffix = ".exe" if platform == "windows" else ""
    manifests = {slot: read(DESIGN / (slot + ".json")) for slot in SLOTS}
    for manifest in manifests.values():
        manifest["entry"] = manifest["entry"].removesuffix(".exe") + suffix
    target = read(DESIGN / "lock.json")
    fixture = copy.deepcopy(target)
    model = manifests["model"]
    candidates = {
        "offline": {"lock": target, "model": model, "status": "artifact-missing"},
        **{api: {"status": "artifact-missing", "provider": api,
                 "service": "model.chat@1", "gateway": "system.modelgateway",
                 "transport": "model.sse@1"} for api in APIS},
    }
    manifests["model"] = dict(model, plugin="model.provider", entry="mw_model_provider" + suffix,
                              needs={"transport": {"service": "model.transport@1",
                                                   "required": True, "features": ["stream"]}})
    gateway = dict(model, plugin="system.modelgateway", entry="mw_model_gateway" + suffix,
                   provides=["model.transport@1"])
    manifests["gateway"] = gateway
    fixture["slots"]["model"].update(plugin="model.provider", bindings={"transport": "gateway"})
    fixture["slots"]["gateway"] = dict(fixture["slots"]["store"], plugin=gateway["plugin"])

    parameters = {
        "bus": {}, "desktop": {"workspace": "personal"},
        "chat": {"workspace": "personal", "session": "main"},
        "agent": {"workspace": "personal"}, "store": {"storageRoot": "store"},
        "model": {"profile": "fixture"}, "gateway": {"profiles": "gateway.json"},
    }
    output.mkdir(parents=True, exist_ok=False)
    binaries = output / "bin"
    binaries.mkdir()
    index = {}
    for slot, manifest in manifests.items():
        entry = manifest["entry"]
        path = binaries / entry
        shutil.copy2(stage / entry, path)
        # Grant only explicit bindings. Optional tools and skills remain ungranted.
        bindings = fixture["slots"].get(slot, {}).get("bindings", {})
        index[slot] = dict(manifest=manifest, sha256=digest(path), platform=platform,
                           grants=dict(call=sorted(bindings), provide=manifest["provides"],
                                       publish=[], subscribe=manifest["subscribe"]))
    write(output / "lock.json", fixture)
    write(output / "deployment.json", dict(format=1, profile="c01-fixture", launchable=False,
          entry="desktop", features=["events", "stream"], parameters=parameters, packages=index,
          candidates=candidates))
    write(output / "gateway.json", {"fixture": {
        "endpoint": "http://127.0.0.1:18391/model", "authorization": "Bearer c01-fixture"}})


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("stage", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("platform", choices=["windows", "linux"])
    args = cli.parse_args()
    create(args.stage, args.output, args.platform)
