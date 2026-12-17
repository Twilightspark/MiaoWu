"""Verify knowledge scope, citation revisions, replacement and durable revocation."""

import argparse
import os
from pathlib import Path
import tempfile

from verify_e01 import run


def check_catalog(binary, catalog_type, work_directory):
    with tempfile.TemporaryDirectory(prefix="mw-e03-", dir=work_directory) as work:
        root = Path(work).resolve()
        one, two = "p-" + "a" * 32, "p-" + "b" * 32
        source = root / "note.txt"
        source.write_bytes("早期版本的约束 蓝猫".encode("utf-8"))
        v1 = run(binary, "put", root, one, "note", "new", source)["revision"]
        assert not run(binary, "find", root, two, "蓝猫")["matches"]
        assert run(binary, "find", root, one, "蓝猫")["matches"][0]["revision"] == v1
        assert "早期" in run(binary, "get", root, one, "note", v1)["content"]
        catalog = root / f"{one}.{catalog_type}.json"
        original = catalog.read_bytes()
        damaged = original.replace("早期".encode("utf-8"), "损坏".encode("utf-8"))
        assert damaged != original
        catalog.write_bytes(damaged)
        run(binary, "get", root, one, "note", v1, expected=3)
        run(binary, "find", root, one, "蓝猫", expected=3)
        assert catalog.read_bytes() == damaged
        catalog.write_bytes(original)
        source.write_bytes("更正后的约束 蓝猫".encode("utf-8"))
        v2 = run(binary, "put", root, one, "note", v1, source)["revision"]
        assert v2 != v1
        run(binary, "get", root, one, "note", v1, expected=3)
        run(binary, "put", root, one, "note", v1, source, expected=3)
        assert "更正" in run(binary, "get", root, one, "note", v2)["content"]
        revoked = run(binary, "revoke", root, one, "note", v2)["revision"]
        assert not run(binary, "find", root, one, "蓝猫")["matches"]
        run(binary, "get", root, one, "note", revoked, expected=3)
        run(binary, "get", root, one, "note", v2, expected=3)
        assert "蓝猫".encode("utf-8") not in catalog.read_bytes()
        print(f"E03 {catalog_type}=PASS scope, revision, damaged content rejection and persisted revocation")


def check(binaries, work_directory):
    suffix = ".exe" if os.name == "nt" else ""
    for catalog_type in ("knowledge", "memory"):
        check_catalog(binaries / (f"mw_{catalog_type}" + suffix), catalog_type, work_directory)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("--work", type=Path)
    args = cli.parse_args()
    check(args.binaries.resolve(), args.work)
