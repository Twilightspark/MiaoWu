#!/usr/bin/env python3
"""Exercise the F20 task panel through the native desktop in an extracted QA package."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import time


GOAL = "F20-local-task: list two ways to organize synthetic notes."


def wait_for(process, predicate, detail, timeout=30):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise ValueError(f"Launcher exited with {process.returncode} while waiting for {detail}")
        if predicate():
            return
        time.sleep(0.1)
    raise ValueError(f"Timed out waiting for {detail}")


def publish(path, value):
    pending = path.with_suffix(path.suffix + ".pending")
    pending.write_text(value, encoding="utf-8", newline="\n")
    pending.replace(path)


def desktop_run(root, evidence, combinations, mode, run, commands, *, fixture):
    base_name = f"f20-{mode}" + ("-check" if fixture else "")
    base = (root / f"profile-{base_name}.json").read_bytes()
    if hashlib.sha256(base).hexdigest() != combinations["profiles"][base_name]:
        raise ValueError(f"Unexpected descriptor digest for {base_name}")
    profile = json.loads(base)
    profile["mode"] = "interactive-check"
    profile["packages"]["desktop"]["options"]["check-dir"] = {"type": "data-directory", "value": "controls"}
    profile_name = f"{base_name}-tasks-qa-{run}"
    descriptor = root / f"profile-{profile_name}.json"
    payload = json.dumps(profile, ensure_ascii=False).encode("utf-8")
    with descriptor.open("xb") as stream:
        stream.write(payload)
    state = root / "check-data" / "profiles" / profile["stateProfile"]
    prefix = state / "controls" / combinations["projectId"]
    ready = prefix.with_suffix(".ready")
    command = prefix.with_suffix(".page-test")
    match = prefix.with_suffix(".page-match")
    close = prefix.with_suffix(".command-close")
    for marker in (ready, command, match, close):
        marker.unlink(missing_ok=True)
    executable = root / ("MiaoWu.exe" if os.name == "nt" else "MiaoWu")
    log = evidence / f"{run}-{mode}-launcher.txt"
    with log.open("xb") as output:
        process = subprocess.Popen(
            [str(executable), "--check-profile", profile_name, hashlib.sha256(payload).hexdigest()],
            cwd=root, stdout=output, stderr=subprocess.STDOUT,
        )
        try:
            wait_for(process, ready.is_file, "native chat panel")
            for value in commands:
                match.unlink(missing_ok=True)
                publish(command, value)
                wait_for(process, lambda: match.is_file() and match.read_bytes() == value.encode("utf-8"), value)
                print(f"PASS {run} {mode} {value}", flush=True)
        finally:
            command.unlink(missing_ok=True)
            if process.poll() is None:
                publish(close, "close")
                try:
                    process.wait(20)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
    if process.returncode or b"stopped residual=0" not in log.read_bytes():
        raise ValueError(f"Launcher did not stop cleanly. See {log}")
    print(f"PASS {run} {mode} exit=0 residual=0", flush=True)
    return state


def inventory(root):
    return {path.relative_to(root).as_posix(): hashlib.sha256(path.read_bytes()).hexdigest()
            for path in root.rglob("*.jsonl") if path.is_file()}


def verify(root, evidence, fixture):
    combinations = json.loads((root / "combinations.json").read_bytes())
    project = combinations["projectId"]
    if (root / "check-data").exists():
        raise ValueError("Extract a fresh QA copy before running the native task test")
    evidence.mkdir(parents=True, exist_ok=False)
    state = desktop_run(root, evidence, combinations, "chat", "01", (
        f"input|page|message|send|{GOAL}", "observe|page|status|已保存",
    ), fixture=fixture)
    journal = state / "sessions" / "v1" / project / "main.jsonl"
    turn = journal.read_bytes()
    if len(turn.splitlines()) != 2 or GOAL.encode("utf-8") not in turn or b'"kind":"assistant"' not in turn:
        raise ValueError("The original chat turn was not persisted")

    desktop_run(root, evidence, combinations, "joint", "02", (
        f"observe|page|history|{GOAL}", "input|page|message|taskOpen|",
        "observe|page|taskStatus|F20-local-task", "observe|page|taskList|暂无任务",
        "input|page|message|taskStart|", "observe|page|taskStatus|任务已受理",
        "observe|page|taskDetail|已完成", "observe|page|taskDetail|已确认 2/2",
    ), fixture=fixture)
    receipt = journal.read_bytes()
    new_events = [json.loads(event) for event in receipt[len(turn):].splitlines()]
    if (not receipt.startswith(turn) or len(new_events) != 2 or new_events[0]["kind"] != "user" or
            new_events[0]["text"] != GOAL or new_events[1]["kind"] != "assistant" or
            not new_events[1]["text"].startswith("已受理任务 task")):
        raise ValueError("The task did not append exactly one acceptance turn to the original conversation")
    stored = inventory(state / "tasks")
    if not stored:
        raise ValueError("No durable task ledger was written")
    desktop_run(root, evidence, combinations, "joint-solo", "03", (
        "input|page|message|taskOpen|", "observe|page|taskDetail|已完成",
        "input|page|message|taskStart|", "observe|page|taskDetail|已确认 2/2",
    ), fixture=fixture)
    if stored != inventory(state / "tasks"):
        raise ValueError("Replaying the same task changed the durable ledger")
    desktop_run(root, evidence, combinations, "chat", "04", (
        f"observe|page|history|{GOAL}",
    ), fixture=fixture)
    if journal.read_bytes() != receipt or stored != inventory(state / "tasks"):
        raise ValueError("Chat rollback changed durable conversation or task evidence")
    (evidence / "inventory.json").write_text(json.dumps({
        "originalTurn": hashlib.sha256(turn).hexdigest(),
        "journalWithReceipt": hashlib.sha256(receipt).hexdigest(), "tasks": stored,
        "model": "fixture" if fixture else "packaged model",
    }, indent=2), encoding="utf-8")
    print("PASS task archived, reused across profiles, and preserved on chat rollback", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--packaged-model", action="store_true")
    args = parser.parse_args()
    verify(args.package.resolve(strict=True), args.evidence.resolve(), not args.packaged_model)


if __name__ == "__main__":
    main()
