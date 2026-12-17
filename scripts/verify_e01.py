"""Check project identity and same-scope offline branches with synthetic journals."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time


def run(binary, *args, expected=0):
    process = subprocess.run([binary, *args], capture_output=True)
    if process.returncode != expected:
        raise RuntimeError(f"{binary.name} {args[0]} exit {process.returncode}: {process.stderr!r}")
    return json.loads(process.stdout) if expected == 0 else None


def check(binaries, work_directory):
    suffix = ".exe" if os.name == "nt" else ""
    projects = binaries / ("mw_project" + suffix)
    sessions = binaries / ("mw_session_maintenance" + suffix)
    with tempfile.TemporaryDirectory(prefix="mw-e01-", dir=work_directory) as work:
        root = Path(work).resolve()
        registry = root / "registry"
        folder = root / "first/same-name"
        other_folder = root / "second/same-name"
        for directory in (registry, folder, other_folder):
            directory.mkdir(parents=True)
        project = run(projects, "register", registry, folder)
        other_project = run(projects, "register", registry, other_folder)
        assert project["id"] != other_project["id"]
        assert run(projects, "register", registry, folder) == project
        target = folder.with_name("moved")
        folder.rename(target)
        run(projects, "resolve", registry, project["id"], expected=3)
        run(projects, "rebind", registry, project["id"], folder, other_folder, expected=3)
        run(projects, "rebind", registry, project["id"], folder, target)
        reopened = run(projects, "resolve", registry, project["id"])
        assert reopened["id"] == project["id"] and Path(reopened["path"]) == target
        print("PROJECT=PASS identity, restart, same-name isolation and explicit rebind")

        storage = root / "storage"
        scope = project["id"]
        area = storage / "v1" / scope
        area.mkdir(parents=True)
        source = area / "original.jsonl"
        records = [
            {"sessionId": "original", "seq": str(seq), "operationId": f"op-{seq}",
             "turnId": f"turn-{(seq + 1)//2}", "kind": "user" if seq % 2 else "assistant",
             "text": f"synthetic row {seq}"}
            for seq in range(1, 5)
        ]
        original = b"".join(json.dumps(event).encode("utf-8") + b"\n" for event in records)
        source.write_bytes(original)
        assert run(sessions, "list", storage, scope)["sessions"] == ["original"]
        assert run(sessions, "list", storage, other_project["id"])["sessions"] == []
        run(sessions, "fork", storage, scope, "original", "incomplete", "1", expected=3)
        receipt = run(sessions, "fork", storage, scope, "original", "branch", "2")
        assert receipt["source"] == "original" and receipt["through"] == "2"
        branch_file = area / "branch.jsonl"
        branch = branch_file.read_bytes()
        child = [json.loads(line) for line in branch.splitlines()]
        assert [row["text"] for row in child] == [row["text"] for row in records[:2]]
        assert [row["sessionId"] for row in child] == ["branch"] * 2
        assert {row["operationId"] for row in child}.isdisjoint({row["operationId"] for row in records})
        assert child[0]["turnId"] == child[1]["turnId"] != records[0]["turnId"]
        assert json.loads((area / "branch.jsonl.branch").read_bytes()) == receipt
        run(sessions, "fork", storage, scope, "original", "branch", "4", expected=3)
        assert run(sessions, "list", storage, scope)["sessions"] == ["branch", "original"]
        assert source.read_bytes() == original and branch_file.read_bytes() == branch
        print("SESSION=PASS original bytes, same-scope prefix, new IDs and duplicate target refusal")
        summary = root / "summary.txt"
        summary.write_text("first approved summary",encoding="utf-8")
        plan = run(sessions,"plan-checkpoint",storage,scope,"original","2")
        run(sessions,"checkpoint",storage,scope,"original","2","new","0"*64,summary,expected=3)
        first = run(sessions,"checkpoint",storage,scope,"original","2","new",plan["prefixSha256"],summary)
        assert run(sessions,"read-checkpoint",storage,scope,"original")["summary"] == "first approved summary"
        summary.write_text("updated approved summary",encoding="utf-8")
        plan = run(sessions,"plan-checkpoint",storage,scope,"original","4")
        run(sessions,"checkpoint",storage,scope,"original","4","new",plan["prefixSha256"],summary,expected=3)
        second = run(sessions,"checkpoint",storage,scope,"original","4",first["version"],plan["prefixSha256"],summary)
        assert second["version"] != first["version"]
        assert run(sessions,"read-checkpoint",storage,scope,"original")["summary"] == "updated approved summary"
        assert source.read_bytes() == original
        source.write_bytes(original.replace(b"synthetic",b"corrected"))
        run(sessions,"read-checkpoint",storage,scope,"original",expected=3)
        (area/"original.jsonl.checkpoint").write_text('{"a":1,"b":2,"c":3,"d":4}', encoding="ascii")
        run(sessions,"read-checkpoint",storage,scope,"original",expected=3)
        print("E02=PASS two durable checkpoints, stale revision, changed prefix and malformed file")

        dialogue = area / "long-chat.jsonl"
        turns = []
        for turn in range(1, 37):
            user_text = "preserve this project constraint" if turn == 1 else f"request {turn}"
            for step, (kind, message) in enumerate((("user", user_text), ("assistant", "synthetic answer"))):
                seq = turn * 2 - 1 + step
                turns.append(dict(sessionId="long-chat", seq=str(seq), operationId=f"long-op-{seq}",
                                  turnId=f"long-turn-{turn}", kind=kind, text=message))

        def write_dialogue(count):
            dialogue.write_bytes(b"".join(json.dumps(row).encode("utf-8") + b"\n" for row in turns[:count]))

        write_dialogue(10)
        assert run(sessions, "compact-context", storage, scope, "long-chat", "10")["through"] == "0"
        write_dialogue(25)
        first = run(sessions, "compact-context", storage, scope, "long-chat", "25")
        assert first["through"] == "12" and "preserve this project constraint" in first["summary"]
        assert "request 13" not in first["summary"]
        assert run(sessions, "compact-context", storage, scope, "long-chat", "25") == first
        write_dialogue(72)
        run(sessions, "compact-context", storage, scope, "long-chat", "25", expected=3)
        assert run(sessions, "read-checkpoint", storage, scope, "long-chat") == first
        original = dialogue.read_bytes()
        second = run(sessions, "compact-context", storage, scope, "long-chat", "72")
        assert second["through"] == "60" and second["version"] != first["version"]
        assert "request 30" in second["summary"] and "request 31" not in second["summary"]
        assert "preserve this project constraint" in second["summary"]
        assert dialogue.read_bytes() == original
        dialogue.write_bytes(original.replace(b"project constraint", b"project correction"))
        run(sessions, "compact-context", storage, scope, "long-chat", "72", expected=3)
        print("E02 automatic=PASS complete prefixes, revision reuse, stale snapshot and changed journal")

        # Wait for the compactor to hold the real writer lock before interrupting it.
        dialogue.write_bytes(original)
        with dialogue.open("ab") as stream:
            for seq in range(73, 20001):
                row = dict(sessionId="long-chat", seq=str(seq), operationId=f"long-op-{seq}",
                           turnId=f"long-turn-{(seq+1)//2}", kind="user" if seq%2 else "assistant",
                           text="synthetic interruption check")
                stream.write(json.dumps(row).encode("ascii")+b"\n")
        saved = dialogue.read_bytes()
        with subprocess.Popen([sessions, "compact-context", storage, scope, "long-chat", "20000"],
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE) as writer:
            try:
                time.sleep(0.06)
                for _ in range(40):
                    contender = subprocess.run([sessions, "list", storage, scope], capture_output=True)
                    if contender.returncode == 3 and b"BUSY" in contender.stderr:
                        break
                    if writer.poll() is not None:
                        raise AssertionError("Compactor exited before the lock was observed")
                else:
                    raise AssertionError("Writer lock was not observed")
            finally:
                writer.kill()
                writer.wait(timeout=10)
        assert dialogue.read_bytes() == saved
        assert run(sessions, "read-checkpoint", storage, scope, "long-chat") == second
        assert run(sessions, "compact-context", storage, scope, "long-chat", "20000")["through"] == "19988"
        print("E02 interruption=PASS concurrent writer refused, previous snapshot intact, retry published")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("--work", type=Path)
    args=cli.parse_args()
    check(args.binaries.resolve(),args.work)
