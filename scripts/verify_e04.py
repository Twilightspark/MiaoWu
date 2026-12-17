"""Verify user and project journal and catalog backup separation and recovery."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile

from verify_e01 import run


def check(binaries, work_directory):
    suffix = ".exe" if os.name == "nt" else ""
    backup = binaries / ("mw_session_backup" + suffix)
    knowledge = binaries / ("mw_knowledge" + suffix)
    memory = binaries / ("mw_memory" + suffix)
    registry_tool = binaries / ("mw_project" + suffix)
    project = "p-" + "a" * 32
    unrelated = "p-" + "b" * 32
    with tempfile.TemporaryDirectory(prefix="mw-e04-", dir=work_directory) as work:
        root = Path(work).resolve()
        storage = root / "storage"
        state = root / "state"
        state.mkdir()
        source = root / "content.txt"
        revisions = {}
        for scope, marker in [("personal", "personal only"), (project, "project only"), (unrelated, "excluded")]:
            area = storage / "v1" / scope
            area.mkdir(parents=True)
            row = dict(sessionId="sample", operationId="user-op", turnId="turn", kind="user",
                       seq="1", text=marker)
            (area / "sample.jsonl").write_bytes(json.dumps(row).encode("ascii") + b"\n")
            row["sessionId"] = "second"
            (area / "second.jsonl").write_bytes(json.dumps(row).encode("ascii") + b"\n")
            source.write_text(marker, encoding="utf-8")
            revisions[scope] = [run(tool, "put", state, scope, "example", "new", source)["revision"]
                                for tool in (knowledge, memory)]
        (storage / "secrets.dat").write_text("must never be copied", encoding="ascii")
        (state / "approvals.json").write_text('{"approved":true}', encoding="ascii")
        damaged_catalog = state / "personal.knowledge.json"
        saved_catalog = damaged_catalog.read_bytes()
        damaged_catalog.write_bytes(saved_catalog.replace(b"personal only", b"damaged"))
        failed_export = root / "damaged-backup.json"
        run(backup, "export", "user", "personal", storage, failed_export, state, expected=3)
        assert not failed_export.exists()
        damaged_catalog.write_bytes(saved_catalog)
        for kind, scope in (("user", "personal"), ("project", project)):
            bundle = root / (kind + ".json")
            restored = root / (kind + "-restored")
            subprocess.run([backup, "export", kind, scope, storage, bundle, state], check=True)
            document = json.loads(bundle.read_bytes())
            assert document["scope"] == scope and document["format"] == 2
            assert set(document["files"]) == {"sample.jsonl", "second.jsonl"}
            assert set(document["state"]) == {f"{scope}.knowledge.json", f"{scope}.memory.json"}
            wrong = project if kind == "user" else "personal"
            run(backup, "restore", kind, wrong, bundle, restored, expected=2)
            data = json.loads(bundle.read_bytes())
            data["files"]["sample.jsonl"]["sha256"] = "0" * 64
            bad = root / (kind + "-bad.json")
            bad.write_text(json.dumps(data), encoding="ascii")
            run(backup, "restore", kind, scope, bad, restored, expected=3)
            assert not restored.exists()
            data = json.loads(bundle.read_bytes())
            del data["state"][f"{scope}.memory.json"]
            bad.write_text(json.dumps(data), encoding="ascii")
            run(backup, "restore", kind, scope, bad, restored, expected=3)
            assert not restored.exists()
            data = json.loads(bundle.read_bytes())
            del data["files"]["second.jsonl"]
            bad.write_text(json.dumps(data), encoding="ascii")
            run(backup, "restore", kind, scope, bad, restored, expected=3)
            assert not restored.exists()
            data["format"] = 1
            del data["manifestSha256"]
            bad.write_text(json.dumps(data), encoding="ascii")
            run(backup, "restore", kind, scope, bad, restored, expected=3)
            assert not restored.exists()
            subprocess.run([backup, "restore", kind, scope, bundle, restored], check=True)
            assert sorted(p.name for p in (restored / "v1").iterdir() if p.is_dir()) == [scope]
            for name in document["files"]:
                assert (storage / "v1" / scope / name).read_bytes() == (
                    restored / "v1" / scope / name).read_bytes()
            assert not (restored / "secrets.dat").exists()
            restored_state = restored / "state"
            assert sorted(p.name for p in restored_state.iterdir()) == sorted(document["state"])
            for tool, revision in zip((knowledge, memory), revisions[scope]):
                expected_content = "project only" if kind == "project" else "personal only"
                assert run(tool, "get", restored_state, scope, "example", revision)["content"] == expected_content
                run(tool, "get", restored_state, unrelated, "example", revisions[unrelated][0], expected=3)
            registry, new_folder = root / f"{kind}-registry", root / f"{kind}-folder"
            registry.mkdir()
            new_folder.mkdir()
            if kind == "user":
                run(registry_tool, "bind-restored", registry, restored, new_folder, expected=3)
            else:
                binding = run(registry_tool, "bind-restored", registry, restored, new_folder)
                assert binding["id"] == project
                assert run(registry_tool, "resolve", registry, project) == binding
                run(registry_tool, "bind-restored", registry, restored, root, expected=3)
            run(backup, "restore", kind, scope, bundle, restored, expected=3)
            profile = root / f"{kind}-profile"
            subprocess.run([backup, "restore-profile", kind, scope, bundle, profile], check=True)
            assert (profile / "sessions/restore-receipt.json").is_file()
            assert not (profile / "sessions/state").exists()
            assert sorted(p.name for p in (profile / "state").iterdir()) == sorted(document["state"])
            run(backup, "restore-profile", kind, scope, bundle, profile, expected=3)
        print("E04=PASS separate scope and catalog recovery, missing-file refusal and journal verification")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("--work", type=Path)
    args = cli.parse_args()
    check(args.binaries.resolve(), args.work)
