"""Maintain a verified first-party MWTable viewer with a single offline selection."""
import argparse
from contextlib import contextmanager
from copy import deepcopy
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

from c05_package import manifest, write_json
from d_capabilities import checked_path, verified
from f20_profile_package import add_slot, binding, data, literal
from g05_source_package import inventory_bytes
from g08_verify_extension import DIGEST, SERVICE, canonical, checked, pin, sealed, sha, strict_json

PROJECT = re.compile(r"p-[0-9a-f]{32}")
PROFILE = "extension"
CHECK = "extension-check"
TARGET_ID = "miaowu.mwtable"
SERVICE_VIEW = "ui.view.extension@1"


def supported():
    return os.name == "posix" and os.uname().sysname == "Linux" and os.uname().machine == "x86_64"


def verified_bundle(package, approval, expected_core):
    info = sealed(package, "verified-extension.json", "verificationSha256", approval)
    if info["status"] != "passed" or info["platform"] != "linux" or info["wire"] != "MW/2" or (
            info["coreSha256"] != expected_core or info["builds"] != 1 or info["tests"] != 1):
        raise ValueError("Verified extension targets another platform or core")
    exact = {"mwtable_preview", "plugin.json", "contributions.json", "contract.json", "guide.txt",
             "runner-report.json", "rollback.json", "LICENSE"}
    if set(info["files"]) != exact or {item.name for item in package.iterdir()} != exact | {"verified-extension.json"}:
        raise ValueError("Extension inventory does not match the approved release")
    for name in sorted(exact):
        if not pin(info["files"][name], checked(package, name)):
            raise ValueError(f"Extension digest changed: {name}")
    executable = checked(package, "mwtable_preview")
    if executable[:6] != b"\x7fELF\x02\x01" or executable[18:20] != b"\x3e\x00":
        raise ValueError("Wrong extension architecture")
    native = strict_json(checked(package, "plugin.json"))
    expected = {"manifest": 2, "plugin": TARGET_ID, "version": info["version"], "entry": "mwtable_preview",
                "role": "service", "activation": "demand", "idleMs": 0, "wire": [2], "features": [],
                "provides": [SERVICE], "needs": {}, "publish": [], "subscribe": []}
    if native != expected or info["plugin"] != TARGET_ID or info["version"] not in {"1.0.0", "1.0.1"}:
        raise ValueError("Unapproved viewer identity or dependency grants")
    report = checked(package, "runner-report.json")
    receipt = strict_json(report)
    snapshot = [{"path": name, "sha256": value} for name, value in sorted(info["inputFiles"].items())]
    if sha(report) != info["runnerReportSha256"] or receipt["files"] != snapshot or receipt["status"] != "passed" or [
        (item["phase"], item["status"], item["exit"]) for item in receipt["phases"]
    ] != [("configure", "passed", 0), ("build", "passed", 0), ("test", "passed", 0)]:
        raise ValueError("Unapproved verification receipt")
    contributions = strict_json(checked(package, "contributions.json"))
    entries = {item["id"]: item for item in contributions["entries"]}
    if contributions["packageId"] != TARGET_ID or contributions["version"] != info["version"] or (
        "preview" not in entries or len(entries) != len(contributions["entries"])
    ):
        raise ValueError("Unapproved viewer contribution")
    return info, native


def facade(runtime, approval, adapter, adapter_pin, scope):
    receipt, base, _ = verified(runtime, approval, "f20-chat")
    if receipt["platform"] != "linux" or base["lock"]["slots"]["desktop"]["scope"] != scope:
        raise ValueError("Runtime is bound to another platform or project")
    core = {}
    for name in ("MiaoWu", "mw_kernel", "mw_system_bus", "mw_process_guard"):
        expected = receipt["programs_and_resources"][name]
        data_bytes = checked(runtime, name)
        core[name] = {"sha256": expected, "bytes": len(data_bytes)}
    adapter_payload = checked(adapter.parent, adapter.name)
    if not DIGEST.fullmatch(adapter_pin) or sha(adapter_payload) != adapter_pin:
        raise ValueError("Unapproved native viewer adapter")
    return receipt, sha(inventory_bytes(core)), adapter_payload


@contextmanager
def mutex(root, exclusive):
    import fcntl
    if not root.is_dir() or root.is_symlink():
        raise ValueError("Choose an existing local maintenance root")
    target = root/"maintenance.lock"
    fd = os.open(target, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    try:
        if os.fstat(fd).st_nlink != 1:
            raise ValueError("Maintenance lock is not local and private")
        fcntl.flock(fd, (fcntl.LOCK_EX if exclusive else fcntl.LOCK_SH) | fcntl.LOCK_NB)
        yield
    finally:
        os.close(fd)


def load_state(root, scope, core):
    selected = root/"active.json"
    if not selected.exists() and not selected.is_symlink():
        return {"format": 1, "scope": scope, "coreSha256": core, "revision": 0, "active": None, "previous": None}
    state = strict_json(checked(root, "active.json"))
    fingerprint = state.pop("stateSha256")
    if state["format"] != 1 or state["scope"] != scope or state["coreSha256"] != core or (
            sha(canonical(state)) != fingerprint or type(state["revision"]) is not int or state["revision"] < 1):
        raise ValueError("Active extension selection changed")
    return state


def commit(root, state):
    body = {**state, "stateSha256": sha(canonical(state))}
    with tempfile.NamedTemporaryFile(prefix=".selection-", dir=root, delete=False) as pending:
        pending.write(canonical(body))
        pending.flush()
        os.fsync(pending.fileno())
        draft = Path(pending.name)
    try:
        os.replace(draft, root/"active.json")
        directory = os.open(root, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)
    finally:
        if draft.exists():
            draft.unlink()


def plan(args, state, proposal=None):
    current = state["active"]
    version = proposal["version"] if proposal else None
    if proposal is not None:
        if current and (proposal["sourceManifestSha256"] != current["sourceManifestSha256"] or
                        version != "1.0.1" or current["version"] != "1.0.0"):
            raise ValueError("Unexpected version update or replacement source")
        if not current and version != "1.0.0":
            raise ValueError("Approve the initial viewer release first")
    elif args.action == "rollback" and not state["previous"]:
        raise ValueError("No verified earlier release exists")
    elif args.action == "remove" and not current:
        raise ValueError("No active viewer to remove")
    request = {"format": 1, "operation": args.action, "scope": state["scope"], "expectedRevision": state["revision"],
               "coreSha256": state["coreSha256"], "runtimeCatalogSha256": args.runtime_pin,
               "adapterSha256": args.adapter_pin, "active": current, "previous": state["previous"],
               "verificationSha256": proposal["verificationSha256"] if proposal else None,
               "candidateSha256": proposal["candidateSha256"] if proposal else None,
               "version": version, "plugin": TARGET_ID, "provides": [SERVICE], "needs": []}
    request["operationSha256"] = sha(canonical(request))
    return request


def overlay(runtime, receipt, package, native, adapter_payload, scope, stage, *, isolate_check):
    for name, expected in receipt["programs_and_resources"].items():
        file = checked_path(runtime, name, expected)
        child = stage/name
        child.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(file, child)
    for name in ("mwtable_preview",):
        data_bytes = checked(package, name)
        (stage/name).write_bytes(data_bytes)
        (stage/name).chmod(0o755)
    (stage/"mw_ui_extension_view").write_bytes(adapter_payload)
    (stage/"mw_ui_extension_view").chmod(0o755)
    variants = {}
    for name, template in ((PROFILE, "f20-chat"), (CHECK, "f20-chat-check")):
        profile = strict_json(checked(stage, f"profile-{template}.json"))
        if template.endswith("-check") and isolate_check:
            profile["mode"] = "interactive-check"
            profile["packages"]["desktop"]["options"]["check-dir"] = data("controls")
        for slot, binary, contracts, options, startup in (
            ("extension-view", "mw_ui_extension_view", [SERVICE_VIEW],
             {"service": literal("on"), "workspace": literal(scope), "desktop": literal("desktop")}, True),
            ("extension-files", "mw_storage_resource", ["resource.read@1"],
             {"service": literal("on"), "state": data("project-registry"), "project": literal(scope),
              "workspace": literal(scope), "caller": literal("extension-view")}, False),
            ("extension", "mwtable_preview", [SERVICE],
             {"workspace": literal(scope), "caller": literal("extension-view")}, False),
        ):
            add_slot(profile, slot, (scope, binary, sha(checked(stage, binary))), contracts, options, startup=startup)
        profile["packages"]["extension"]["manifest"] = deepcopy(native)
        for slot, plugin in (("extension", native["plugin"]), ("extension-view", "ui.extension.view"),
                             ("extension-files", "storage.extension.resource")):
            profile["packages"][slot]["manifest"]["plugin"] = plugin
            profile["lock"]["slots"][slot]["plugin"] = plugin
        profile["lock"]["slots"]["extension"]["version"] = native["version"]
        profile["packages"]["desktop"]["options"]["page-entry-table"] = literal("MWTable")
        binding(profile, "desktop", "extension-view", "table", SERVICE_VIEW, required=False)
        binding(profile, "extension-view", "desktop", "surface", "ui.surface@1")
        binding(profile, "extension-view", "extension-files", "resources", "resource.read@1")
        binding(profile, "extension-view", "extension", "format", SERVICE)
        path = stage/f"profile-{name}.json"
        write_json(path, profile)
        variants[name] = sha(path.read_bytes())
    manifest(stage, "linux", "g09-viewer-" + native["version"].replace(".", "-"), profile, variants,
             local_model="external" in receipt)
    return variants


def health(directory, digest):
    executable = directory/"MiaoWu"
    process = subprocess.run([str(executable), "--check-profile", CHECK, digest], cwd=directory,
                             stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=40)
    if (process.returncode != 0 or b"activated epoch 2" not in process.stdout or
            b"stopped residual=0" not in process.stdout):
        details = process.stderr.decode(errors="replace").strip().splitlines()
        raise ValueError("Health check failed; previous selection retained" +
                         (f" ({details[0][:160]})" if details else ""))


def prepare(args, source, receipt, core, payload, proposal, native):
    root = args.root/"releases"
    root.mkdir(exist_ok=True)
    if root.is_symlink() or not root.is_dir():
        raise ValueError("Release storage is redirected")
    name = proposal["verificationSha256"]
    destination = root/name
    if destination.exists() or destination.is_symlink():
        verified_record = strict_json(checked(destination, "installed.json"))
        validate_slot(args, verified_record, core)
        return verified_record
    with tempfile.TemporaryDirectory(prefix=".stage-", dir=root) as scratch:
        release = Path(scratch)/"prepared"
        stage = release/"runtime"
        release.mkdir()
        stage.mkdir()
        variants = overlay(source, receipt, args.package, native, payload, args.project, stage, isolate_check=False)
        health(stage, variants[CHECK])
        if (stage/"check-data").exists():
            shutil.rmtree(stage/"check-data")
        record = {"release": name, "version": proposal["version"], "plugin": proposal["plugin"],
                  "coreSha256": core, "candidateSha256": proposal["candidateSha256"],
                  "sourceManifestSha256": proposal["sourceManifestSha256"], "profileSha256": variants[PROFILE],
                  "catalogSha256": sha(checked(stage, "candidate.json")), "adapterSha256": args.adapter_pin,
                  "runtimeCatalogSha256": args.runtime_pin}
        (release/"installed.json").write_bytes(canonical(record))
        for entry in release.rglob("*"):
            if entry.is_file():
                with entry.open("rb") as stored:
                    os.fsync(stored.fileno())
        release.rename(destination)
        descriptor = os.open(root, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(descriptor)
        finally:
            os.close(descriptor)
        return record


def validate_slot(args, record, core):
    name = record["release"]
    if not DIGEST.fullmatch(name) or record["coreSha256"] != core or record["plugin"] != TARGET_ID or (
            record["adapterSha256"] != args.adapter_pin or record["runtimeCatalogSha256"] != args.runtime_pin):
        raise ValueError("Unsupported stored release")
    release = args.root/"releases"/name
    if release.resolve(strict=True) != release or strict_json(checked(release, "installed.json")) != record:
        raise ValueError("Installed slot identity changed")
    root = release/"runtime"
    _, _, profile_pin = verified(root, record["catalogSha256"], PROFILE)
    if profile_pin != record["profileSha256"]:
        raise ValueError("Installed composition changed")
    return root


def execute(args):
    if not supported():
        raise ValueError("Only the verified Debian x86-64 viewer is installable")
    receipt, core, adapter = facade(args.runtime, args.runtime_pin, args.adapter, args.adapter_pin, args.project)
    with mutex(args.root, args.apply):
        state = load_state(args.root, args.project, core)
        for record in (state["active"], state["previous"]):
            if record:
                validate_slot(args, record, core)
        if args.action == "status":
            return {**state, "defaultProfile": "f20-chat"}
        if args.action == "launch":
            if args.apply:
                raise ValueError("Launch does not modify maintenance state")
            if state["active"]:
                active = state["active"]
                runtime = validate_slot(args, active, core)
                launch = PROFILE
                digest = active["profileSha256"]
            else:
                runtime, launch, digest = args.runtime, "f20-chat", receipt["profiles"]["f20-chat"]
            result = subprocess.run([str(runtime/"MiaoWu"), "--profile", launch, digest], cwd=runtime)
            return {"exit": result.returncode, "profile": launch}
        proposal, native = None, None
        if args.action == "install":
            proposal, native = verified_bundle(args.package, args.package_pin, core)
        review = plan(args, state, proposal)
        if not args.apply:
            return review
        if args.approve != review["operationSha256"]:
            raise ValueError("No exact user approval for this maintenance operation")
        if args.action == "install":
            actual = prepare(args, args.runtime, receipt, core, adapter, proposal, native)
            previous = state["active"]
        elif args.action == "rollback":
            actual, previous = state["previous"], state["active"]
        else:
            actual, previous = None, state["active"]
        advanced = {**state, "revision": state["revision"]+1, "active": actual, "previous": previous}
        commit(args.root, advanced)
        return {**advanced, "approvedOperationSha256": args.approve}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("status", "install", "rollback", "remove", "launch"))
    for name in ("root", "runtime", "adapter"):
        parser.add_argument(name, type=Path)
    for flag in ("runtime-pin", "adapter-pin", "project"):
        parser.add_argument("--"+flag, required=True)
    parser.add_argument("--package", type=Path)
    parser.add_argument("--package-pin")
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--approve")
    args = parser.parse_args()
    try:
        if not PROJECT.fullmatch(args.project) or (args.action == "install" and
                                                    (args.package is None or not args.package_pin)):
            raise ValueError("A concrete project and approved extension are required")
        for field in ("runtime", "adapter", "root", "package"):
            path = getattr(args, field)
            if path:
                if path.is_symlink():
                    raise ValueError("Maintenance paths must be local")
                setattr(args, field, path.resolve(strict=True))
        print(json.dumps(execute(args), ensure_ascii=False, sort_keys=True))
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
