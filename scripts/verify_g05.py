"""Exercise source pinning with a disposable copy of an independently approved release."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

from g05_source_package import inventory_bytes, sha
from c05_package import write_json


def probe(binary, root, pin, method, request):
    return subprocess.run([str(binary), method, str(root), pin],
                          input=json.dumps(request).encode("utf-8"), capture_output=True, timeout=60)


def rejected(response, label):
    if response.returncode != 3 or response.stdout:
        raise ValueError(f"Expected refusal for {label}: {response.returncode}")
    print("PASS denied", label, response.stderr.decode("ascii", errors="replace").strip())


def verify(binary, source, pin, scratch):
    manifest_file = source / "source-manifest.json"
    if hashlib.sha256(manifest_file.read_bytes()).hexdigest() != pin:
        raise ValueError("Test input is not the approved source release")
    manifest = json.loads(manifest_file.read_bytes())
    query = {key: manifest[key] for key in ("release", "platform", "coreSha256")}
    resolved = probe(binary, source, pin, "resolve", query)
    if resolved.returncode:
        raise ValueError(f"Could not resolve the approved release: {resolved.stderr!r}")
    summary = json.loads(resolved.stdout)
    if summary["treeSha256"] != manifest["treeSha256"] or summary["fileCount"] != len(manifest["files"]):
        raise ValueError("Resolved inventory differs from the approved manifest")
    requested = "src/sdk/plugin_host.h"
    read = {**query, "file": requested, "offset": 0, "limit": 32768}
    piece = probe(binary, source, pin, "read", read)
    piece.check_returncode()
    content = (source / "source" / requested).read_bytes()
    row = json.loads(piece.stdout)
    if not row["eof"] or row["sha256"] != sha(content) or base64.b64decode(row["base64"], validate=True) != content:
        raise ValueError("Wrong SDK file slice")
    print("PASS resolve and read", summary["fileCount"], summary["treeSha256"])
    rejected(probe(binary, source, pin, "resolve", {**query, "release": "wrong-release"}), "other release")
    rejected(probe(binary, source, pin, "resolve", {**query, "coreSha256": "0"*64}), "same release different executable")
    rejected(probe(binary, source, pin, "read", {**read, "file": "../source-manifest.json"}), "outside source root")
    with tempfile.TemporaryDirectory(prefix="g05-negative-", dir=scratch) as directory:
        altered = Path(directory) / "copy"
        shutil.copytree(source, altered)
        path = altered / "source" / requested
        path.unlink()
        rejected(probe(binary, altered, pin, "resolve", query), "missing source file")
        path.write_bytes(content + b"\n")
        rejected(probe(binary, altered, pin, "read", read), "one-byte source change")
        credential = content + b"\n-----BEGIN " + b"PRIVATE KEY-----\n"
        path.write_bytes(credential)
        manifest["files"][requested] = {"sha256": sha(credential), "bytes": len(credential)}
        manifest["treeSha256"] = sha(inventory_bytes(manifest["files"]))
        file = altered / "source-manifest.json"
        write_json(file, manifest)
        rejected(probe(binary, altered, pin, "resolve", query), "replaced manifest under old approval")
        rejected(probe(binary, altered, sha(file.read_bytes()), "resolve", query), "credential marker in a repinned archive")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("binary", type=Path)
    parser.add_argument("source", type=Path)
    parser.add_argument("scratch", type=Path)
    parser.add_argument("--pin", required=True)
    args = parser.parse_args()
    verify(args.binary.resolve(strict=True), args.source.resolve(strict=True), args.pin, args.scratch.resolve(strict=True))


if __name__ == "__main__":
    main()
