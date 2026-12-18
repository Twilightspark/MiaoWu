"""Exercise stopped release maintenance against two approved, display-free kits."""
import argparse
import json
from pathlib import Path
import subprocess
import sys
from zipfile import ZipFile

from h11_release import sha


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    for field in ("baseline", "update", "matrix", "output"):
        cli.add_argument(field, type=Path)
    args = cli.parse_args()
    args.output.mkdir()
    store = args.output / "portable"
    store.mkdir()
    data = args.output / "project"
    data.mkdir()
    original = "脱机项目\n".encode()
    (data / "work.txt").write_bytes(original)
    (data / "mailbox.key").write_bytes(b"synthetic test key")
    for name in ("Private/note.txt", "Credentials/note.txt", "test.KEY", "test.PEM",
                 "work.LOCK", "nested/.hidden/file", "nested/a.Pfx"):
        member = data / name
        member.parent.mkdir(parents=True, exist_ok=True)
        member.write_bytes(b"synthetic excluded")
    matrix = ["--matrix", str(args.matrix.resolve()), "--matrix-pin",
              sha(args.matrix.read_bytes()), "--grant", "local-resource-read"]
    program = Path(__file__).with_name("h12_lifecycle.py")

    def run(action, *options, expect=0):
        result = subprocess.run([sys.executable, "-B", str(program), action,
                                 "--root", str(store.resolve()), *matrix, *options],
                                capture_output=True, text=True, timeout=90)
        if result.returncode != expect:
            raise AssertionError((action, result.returncode, result.stdout, result.stderr))
        if expect:
            return result.stderr
        lines = result.stdout.splitlines()
        if action == "run":
            assert "stopped residual=0" in lines, lines
        return json.loads(lines[-1])

    def pin(path):
        return sha((path / "candidate.json").read_bytes())

    def apply(action, *options):
        prediction = run(action, *options)
        return run(action, *options, "--apply", "--approve", prediction["approvalSha256"])

    def stage(path, row):
        return ("--source", str(path.resolve()), "--catalog-pin", pin(path), "--row", row)

    assert run("status")["generation"] == 0
    initial = stage(args.baseline, "baseline")
    assert "exact maintenance approval" in run("stage", *initial, "--apply", "--approve", "a"*64, expect=2)
    assert run("status")["generation"] == 0
    first = apply("stage", *initial)
    assert first["generation"] == 1
    assert run("run", "--check")["exit"] == 0
    print("new installation and isolated native health check PASS", flush=True)
    backup = args.output / "project-backup.zip"
    result = run("export-data", "--source", str(data.resolve()), "--output", str(backup.resolve()))
    assert result["sha256"] == sha(backup.read_bytes())
    with ZipFile(backup) as archive:
        assert set(archive.namelist()) == {"data/work.txt", "export.json"}
        assert archive.read("data/work.txt") == original
        assert json.loads(archive.read("export.json"))["files"] == {
            "work.txt": {"bytes": len(original), "sha256": sha(original)}}
    second = apply("stage", *stage(args.update, "resident"))
    assert second["generation"] == 2 and second["previous"] == first["active"]
    assert second["active"]["catalogSha256"] == pin(args.update)
    assert "resident status" in run("run", "--check", expect=2)
    third = apply("rollback")
    assert third["generation"] == 3 and third["active"] == first["active"]
    assert run("run", "--check")["exit"] == 0
    print("stopped upgrade, rollback, offline native reload and data export PASS", flush=True)
    fourth = apply("remove")
    assert fourth["generation"] == 4 and fourth["active"] is None
    assert (data / "work.txt").read_bytes() == original
    assert (data / "mailbox.key").read_bytes() == b"synthetic test key"
    assert "No approved installed release" in run("run", "--check", expect=2)
    print("uninstall, launch denial and preserved data PASS", flush=True)


if __name__ == "__main__":
    main()
