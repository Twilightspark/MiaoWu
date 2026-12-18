"""Verify a reviewed MWTable candidate through the pinned F14 runner."""
import argparse
import json
import os
from pathlib import Path
import re
import stat
import subprocess

from g05_source_package import clean_relative, file_identity, is_link, sha

SERVICE = "format.mwtable.preview@1"
DIGEST = re.compile(r"[0-9a-f]{64}")
PACKAGE_ID = re.compile(r"[a-z][a-z0-9]*(?:\.[a-z][a-z0-9]*)+")
CANDIDATE_FILES = {"CMakeLists.txt", "README.md", "main.cpp", "viewer_limits.h", "contract.json",
                   "plugin.json", "contributions.json", "guide.txt", "rollback.json", "samples/sample.mwtable"}
RECIPE = {"CMakeLists.txt": "85c2bcb0a5c8244cdfe41daa1df775311d766e559bbb51d97884394afd490be9",
          "verify.cpp": "1d4aef2b878be483b9c7810abe5971077954acd4daf0b956946fec65e455b0ba"}
SDK_PARTS = ("src/core/", "src/protocol/", "src/platform/", "src/sdk/")
TEMPLATE = "resources/templates/mwtable/v1/"
MAX_FILE = 8 * 1024 * 1024


def canonical(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"), sort_keys=True).encode("utf-8")


def strict_json(value):
    def unique(pairs):
        result = {}
        for name, field in pairs:
            if name in result:
                raise ValueError("Duplicate field in the verified extension")
            result[name] = field
        return result

    return json.loads(value, object_pairs_hook=unique)


def pin(row, content):
    return row == {"sha256": sha(content), "bytes": len(content)}


def checked(root, name):
    if not clean_relative(name):
        raise ValueError("Path escapes the approved inventory")
    current = root
    for part in name.split("/"):
        current = current / part
        info = current.lstat()
        if is_link(current, info):
            raise ValueError("Linked input is outside the verification boundary")
    if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or info.st_size > MAX_FILE:
        raise ValueError("Not a bounded regular source file")
    data = current.read_bytes()
    afterward = current.lstat()
    if is_link(current, afterward) or file_identity(afterward) != file_identity(info) or len(data) != info.st_size:
        raise ValueError("Input changed while reading")
    return data


def sealed(directory, name, field, expected):
    if not DIGEST.fullmatch(expected):
        raise ValueError("Invalid approved identifier")
    raw = strict_json(checked(directory, name))
    content = raw.copy()
    embedded = content.pop(field, None)
    if embedded != expected or sha(canonical(content)) != expected:
        raise ValueError(f"Unapproved {name}")
    return raw


def sdk_file(bundle, records, name):
    data = checked(bundle, "source/" + name)
    if not pin(records.get(name), data):
        raise ValueError(f"Unapproved SDK input: {name}")
    return data


def inspect_candidate(candidate, approved, bundle, sdk_pin):
    manifest = checked(bundle, "source-manifest.json")
    if not DIGEST.fullmatch(sdk_pin) or sha(manifest) != sdk_pin:
        raise ValueError("Unapproved public SDK")
    sdk = strict_json(manifest)
    if sdk["wire"] != "MW/2" or sdk["platform"] not in {"linux", "windows"}:
        raise ValueError("Unsupported SDK platform or wire")
    decision = sealed(candidate, "candidate-receipt.json", "candidateSha256", approved)
    if set(decision) != {"format", "proposalSha256", "coreSha256", "sourceManifestSha256", "platform",
                         "sourceTreeSha256", "files", "diffSha256", "buildStarted", "requiresBuildApproval", "candidateSha256"}:
        raise ValueError("Unexpected candidate report fields")
    if decision["format"] != 1 or decision["buildStarted"] is not False or decision["requiresBuildApproval"] is not True:
        raise ValueError("Expected a source-only candidate")
    for name in ("coreSha256", "sourceTreeSha256", "platform"):
        sdk_name = "treeSha256" if name == "sourceTreeSha256" else name
        if decision[name] != sdk[sdk_name]:
            raise ValueError("Candidate targets another runtime or source tree")
    if decision["sourceManifestSha256"] != sdk_pin:
        raise ValueError("Candidate targets another SDK manifest")
    if set(decision["files"]) != CANDIDATE_FILES:
        raise ValueError("Unexpected candidate build input or dependency")
    found = {path.relative_to(candidate).as_posix() for path in candidate.rglob("*")
             if path.is_file() or is_link(path, path.lstat())}
    if found != CANDIDATE_FILES | {"candidate.patch", "candidate-receipt.json"}:
        raise ValueError("Unexpected unlisted candidate file")
    payload = {name: checked(candidate, name) for name in sorted(CANDIDATE_FILES)}
    for name, data in payload.items():
        if not pin(decision["files"][name], data):
            raise ValueError(f"Candidate byte mismatch: {name}")
    if sha(checked(candidate, "candidate.patch")) != decision["diffSha256"]:
        raise ValueError("Candidate diff changed")
    for name in ("CMakeLists.txt", "contract.json", "README.md", "guide.txt", "samples/sample.mwtable"):
        template = "sample.mwtable" if name.startswith("samples/") else name
        if payload[name] != sdk_file(bundle, sdk["files"], TEMPLATE + template):
            raise ValueError(f"Unapproved build hook, contract or template content: {name}")
    template = sdk_file(bundle, sdk["files"], TEMPLATE + "main.cpp")
    header = re.fullmatch(rb"#pragma once\n\nnamespace mwtable \{\ninline constexpr int previewRows = ([1-9]|1[0-9]|20);\n\}\n",
                          payload["viewer_limits.h"])
    revised = b'#include "viewer_limits.h"\n' + template.replace(b"maxRows=20", b"maxRows=mwtable::previewRows")
    if not header or template.count(b"maxRows=20") != 1 or revised != payload["main.cpp"]:
        raise ValueError("Code changes exceed the read-only row declaration")
    manifest = strict_json(payload["plugin.json"])
    expected_entry = "mwtable_preview.exe" if sdk["platform"] == "windows" else "mwtable_preview"
    if not PACKAGE_ID.fullmatch(manifest.get("plugin", "")) or not re.fullmatch(r"1\.0\.[01]", manifest.get("version", "")):
        raise ValueError("Unexpected extension identity or release version")
    expected_manifest = {"manifest": 2, "plugin": manifest["plugin"], "version": manifest["version"],
                         "entry": expected_entry, "role": "service", "activation": "demand", "idleMs": 0,
                         "wire": [2], "features": [], "provides": [SERVICE], "needs": {}, "publish": [], "subscribe": []}
    if manifest != expected_manifest:
        raise ValueError("Manifest requests an undeclared service or permission")
    contribution = strict_json(payload["contributions.json"])
    if set(contribution) != {"format", "packageId", "version", "entries"} or contribution["format"] != 1 or (
            contribution["packageId"], contribution["version"]) != (manifest["plugin"], manifest["version"]):
        raise ValueError("Contribution identity does not match the plugin")
    seen = set()
    for item in contribution["entries"]:
        name = item["id"]
        if name in seen or name not in {"preview", "guide"} or not item["title"] or not item["summary"]:
            raise ValueError("Duplicated or unexpected contribution")
        seen.add(name)
        fields = {"id", "kind", "target", "title", "summary", "requires", "permission"}
        if item["requires"] != [SERVICE] or item["permission"] != "work.read":
            raise ValueError("Unexpected contribution permission")
        if name == "preview" and (set(item) != fields or item["kind"] != "action" or item["target"] != "mwtable.preview"):
            raise ValueError("Unexpected preview target")
        if name == "guide" and (set(item) != fields | {"sha256"} or item["kind"] != "skill" or
                                item["target"] != "guide.txt" or item["sha256"] != sha(payload["guide.txt"])):
            raise ValueError("Contribution references an unapproved file")
    if "preview" not in seen:
        raise ValueError("Candidate omits the required preview contribution")
    expected_rollback = {"format": 1, "packageId": manifest["plugin"], "action": "remove-viewer",
                         "sourceFiles": "keep", "host": "unchanged"}
    if strict_json(payload["rollback.json"]) != expected_rollback:
        raise ValueError("Unexpected rollback permissions")
    return decision, sdk, payload, manifest


def invoke(runner, arguments, data=None, limit=130):
    return subprocess.run([str(runner), *map(str, arguments)], input=data, capture_output=True, timeout=limit)


def stage(workspace, bundle, sdk, payload, recipe):
    job = workspace / "copies" / "viewer-verified"
    job.mkdir(parents=True)
    inventory = {}
    inputs = {"CMakeLists.txt": checked(recipe, "CMakeLists.txt"), "tests/verify.cpp": checked(recipe, "verify.cpp")}
    if sha(inputs["CMakeLists.txt"]) != RECIPE["CMakeLists.txt"] or sha(inputs["tests/verify.cpp"]) != RECIPE["verify.cpp"]:
        raise ValueError("Isolation recipe changed")
    inputs.update({"extension/" + name: data for name, data in payload.items()})
    for name in sorted(sdk["files"]):
        if name.startswith(SDK_PARTS):
            inputs[name] = sdk_file(bundle, sdk["files"], name)
    if len(inputs) > 128 or not all(name in inputs for name in
                                   ("src/core/CMakeLists.txt", "src/sdk/plugin_host.h", "src/platform/CMakeLists.txt")):
        raise ValueError("Public SDK is incomplete or exceeds the F14 copy bound")
    for name, data in sorted(inputs.items()):
        output = job / name
        output.parent.mkdir(parents=True, exist_ok=True)
        with output.open("xb") as slot:
            slot.write(data)
        inventory[name] = sha(data)
    return job, inventory


def authentic_runner_report(root, result, inputs):
    reported = result.copy()
    fingerprint = reported.pop("reportSha256", None)
    job = reported.get("jobId", "")
    if not re.fullmatch(r"job-[A-Za-z0-9]{6}", job) or not isinstance(fingerprint, str) or not DIGEST.fullmatch(fingerprint):
        raise ValueError("Invalid local runner receipt")
    directory = root / job
    raw = checked(directory, "runner-report.json")
    if sha(raw) != fingerprint or strict_json(raw) != reported:
        raise ValueError("Forged or changed local runner receipt")
    allowed = [{"path": name, "sha256": digest} for name, digest in sorted(inputs.items())]
    phases = reported["phases"]
    if reported["files"] != allowed or reported["copyId"] != "viewer-verified":
        raise ValueError("Runner compiled a different source snapshot")
    if reported["status"] != "passed" or reported["endedAtPhase"] != "test" or [
        (phase["phase"], phase["status"], phase["exit"]) for phase in phases
    ] != [("configure", "passed", 0), ("build", "passed", 0), ("test", "passed", 0)]:
        raise ValueError("Isolated configuration, build or tests failed")
    if "table_contract" not in phases[-1]["stdout"] or "100% tests passed" not in phases[-1]["stdout"]:
        raise ValueError("Missing actual viewer contract test")
    return directory, raw


def verify(candidate, approval, bundle, sdk_pin, recipe, runner, backend, backend_pin, workspace):
    decision, sdk, payload, manifest = inspect_candidate(candidate, approval, bundle, sdk_pin)
    if workspace.exists() or workspace.is_symlink():
        raise ValueError("Choose a new run directory")
    workspace.mkdir()
    runs = workspace / "runs"
    runs.mkdir()
    copies = workspace / "copies"
    if os.name == "nt":
        probed = invoke(runner, ["probe"], limit=20)
    else:
        backend = backend.resolve(strict=True)
        if not DIGEST.fullmatch(backend_pin) or sha(backend.read_bytes()) != backend_pin:
            raise ValueError("Unapproved F14 backend configuration")
        probed = invoke(runner, ["probe", copies, runs, backend, backend_pin], limit=20)
    (workspace/"probe.json").write_bytes(probed.stdout)
    if probed.returncode:
        raise ValueError("The runtime backend could not be verified")
    probe = strict_json(probed.stdout)
    if probe.get("qualified") is not True:
        return {"format": 1, "status": "disabled", "candidateSha256": approval,
                "platform": sdk["platform"], "builds": 0, "tests": 0, "reason": probe.get("reason")}
    if os.name == "nt" or sdk["platform"] != "linux":
        raise ValueError("This qualified runner verifies the Debian build only")

    job, inputs = stage(workspace, bundle, sdk, payload, recipe)
    request = {"timeoutMs": 120000, "request": {"copyId": job.name,
               "files": [{"path": name, "sha256": digest} for name, digest in sorted(inputs.items())]}}
    (workspace/"build-request.json").write_bytes(canonical(request))
    response = invoke(runner, ["run", copies, runs, backend, backend_pin], canonical(request), 145)
    (workspace/"response.json").write_bytes(response.stdout)
    (workspace/"runner.stderr").write_bytes(response.stderr)
    if response.returncode:
        raise ValueError(f"F14 refused verified build ({response.returncode})")
    result = strict_json(response.stdout)
    if result.get("toolchainSha256") != backend_pin:
        raise ValueError("Runner used another isolation setup")
    output, runner_raw = authentic_runner_report(runs, result, inputs)
    binary = checked(output, "out/build/mwtable_preview")
    if binary[:6] != b"\x7fELF\x02\x01" or binary[18:20] != b"\x3e\x00":
        raise ValueError("Build did not produce a Debian x86-64 executable")
    if any(sha(checked(job, name)) != digest for name, digest in inputs.items()):
        raise ValueError("A supposedly read-only build input changed")
    release = workspace/"verified"
    release.mkdir()
    items = {"mwtable_preview": binary, "runner-report.json": runner_raw,
             "LICENSE": sdk_file(bundle, sdk["files"], "LICENSE")}
    items.update({name: payload[name] for name in ("plugin.json", "contributions.json", "guide.txt", "contract.json", "rollback.json")})
    for name, data in items.items():
        (release/name).write_bytes(data)
    (release/"mwtable_preview").chmod(0o755)
    report = {"format": 1, "status": "passed", "platform": "linux", "candidateSha256": approval,
              "plugin": manifest["plugin"], "version": manifest["version"], "wire": "MW/2",
              "coreSha256": decision["coreSha256"], "sourceTreeSha256": decision["sourceTreeSha256"],
              "sourceManifestSha256": sdk_pin, "recipe": RECIPE, "inputFiles": inputs,
              "runnerReportSha256": result["reportSha256"], "toolchainSha256": backend_pin,
              "builds": 1, "tests": 1, "files": {name: {"sha256": sha(data), "bytes": len(data)}
                                                 for name, data in items.items()}}
    report["verificationSha256"] = sha(canonical(report))
    (release/"verified-extension.json").write_bytes(canonical(report))
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("candidate", "bundle", "recipe", "runner", "workspace"):
        parser.add_argument(name, type=Path)
    parser.add_argument("--approve", required=True)
    parser.add_argument("--sdk-pin", required=True)
    parser.add_argument("--backend", type=Path)
    parser.add_argument("--backend-pin")
    args = parser.parse_args()
    try:
        if os.name != "nt" and (not args.backend or not args.backend_pin):
            raise ValueError("Provide the pinned F14 backend configuration")
        report = verify(args.candidate.resolve(strict=True), args.approve, args.bundle.resolve(strict=True),
                        args.sdk_pin, args.recipe.resolve(strict=True), args.runner.resolve(strict=True),
                        backend=args.backend, backend_pin=args.backend_pin, workspace=args.workspace.absolute())
        (args.workspace/"verification-result.json").write_bytes(canonical(report))
        print(json.dumps(report, ensure_ascii=False, sort_keys=True))
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
