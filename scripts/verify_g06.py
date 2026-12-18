"""Verify the offline scaffold, its immutable plan and the generated MWTable viewer."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess


def run(executable, args, data):
    return subprocess.run([str(executable), *args], input=data, capture_output=True, timeout=90)


def native(executable, args, obj):
    return run(executable, args, json.dumps(obj, ensure_ascii=False).encode("utf-8"))


def require(response, code=0):
    if response.returncode != code or (code and response.stdout):
        raise ValueError(f"Expected status {code}, got {response.returncode}: {response.stderr!r}")
    return json.loads(response.stdout) if not code else None


def scaffold(tool, bundle, approved, directory):
    manifest = (bundle / "source-manifest.json").read_bytes()
    if hashlib.sha256(manifest).hexdigest() != approved:
        raise ValueError("Unapproved SDK source")
    args = [str(bundle), approved, str(directory)]
    request = {key: json.loads(manifest)[key] for key in ("release", "platform", "coreSha256")}
    request.update(extensionPoint="format.mwtable", packageId="miaowu.mwtable",
                   title="MWTable 只读预览", entries=["preview", "guide"])
    planned = require(native(tool, ["plan", *args], request))
    if planned != require(native(tool, ["plan", *args], request)) or any(directory.iterdir()):
        raise ValueError("Plan was not reproducible or wrote files")
    require(native(tool, ["plan", *args], {**request, "extensionPoint": "system.bus"}), 3)
    require(native(tool, ["plan", *args], {**request, "entries": ["preview", "preview"]}), 3)
    material = {"destination": "mwtable-v10", "request": request, "planSha256": planned["planSha256"]}
    require(native(tool, ["materialize", *args], {**material, "destination": "../outside"}), 3)
    require(native(tool, ["materialize", *args], {**material, "planSha256": "0"*64}), 3)
    if any(directory.iterdir()):
        raise ValueError("Rejected plan wrote files")
    require(native(tool, ["materialize", *args], material))
    root = directory / "mwtable-v10"
    for path, row in planned["files"].items():
        body = (root/path).read_bytes()
        if len(body) != row["bytes"] or hashlib.sha256(body).hexdigest() != row["sha256"]:
            raise ValueError(f"Materialized file changed: {path}")
    if json.loads((root/"scaffold-receipt.json").read_bytes()) != planned:
        raise ValueError("Materialized receipt does not match the approved plan")
    require(native(tool, ["materialize", *args], material), 3)
    print("PASS deterministic plan, duplicate/unknown entries, path escape, approval pin, new copy", planned["planSha256"])


def viewer(tool, root):
    sample = (root / "samples/sample.mwtable").read_bytes()
    data = require(run(tool, ["--inspect-stdin"], sample))
    if data["headers"] != ["日期", "金额", "备注"] or len(data["rows"]) != 20 or data["totalRows"] != 25 or not data["truncated"]:
        raise ValueError("Preview shape differs from V10")
    if data["rows"][2][1] != "" or data["rows"][3][2] != "=SUM(B2:B4)":
        raise ValueError("Preview did not preserve empty cells and formula text")
    for bad in (b"", b"\xff\tb", b"a\tb\n1\x002\t3", b"a\tb\n1\t2\t3", b"A"*65537,
                b"a\tb\tc\td\te\tf\tg\th\ti\n1\n", b"a\tb\rx\ty"):
        require(run(tool, ["--inspect-stdin"], bad), 3)
    print("PASS 25 input rows, 20 preview rows, Unicode, empty cells, literal formulas and seven format refusals")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    actions = parser.add_subparsers(dest="mode", required=True)
    create = actions.add_parser("scaffold")
    for name in ("tool", "bundle", "directory"):
        create.add_argument(name, type=Path)
    create.add_argument("--pin", required=True)
    table = actions.add_parser("viewer")
    table.add_argument("tool", type=Path)
    table.add_argument("project", type=Path)
    args = parser.parse_args()
    if args.mode == "scaffold":
        scaffold(args.tool.resolve(strict=True), args.bundle.resolve(strict=True), args.pin,
                 args.directory.resolve(strict=True))
    else:
        viewer(args.tool.resolve(strict=True), args.project.resolve(strict=True))


if __name__ == "__main__":
    main()
