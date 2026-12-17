"""Drive a D02 check candidate through its real desktop and session plugin."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import time

from c04b_package import write_json


def prepare(directory):
    profile = "c05-trial"
    descriptor = directory / f"profile-{profile}.json"
    deployment = json.loads(descriptor.read_bytes())
    if deployment["mode"] != "check":
        raise ValueError("Use a dedicated D02 check deployment")
    if (directory / "check-data").exists():
        raise ValueError("Check directory already contains data")
    deployment["packages"]["desktop"]["options"]["check-dir"] = {"type": "data-directory", "value": "controls"}
    write_json(descriptor, deployment)
    digest = hashlib.sha256(descriptor.read_bytes()).hexdigest()
    data = directory / "check-data/profiles" / profile
    controls = data / "controls"
    controls.mkdir(parents=True)
    journal = data / "sessions/v1/personal/main.jsonl"
    journal.parent.mkdir(parents=True)
    records = [
        {"sessionId": "main", "operationId": f"turn-{seq // 2}-{seq}", "turnId": f"turn-{seq // 2}",
         "seq": str(seq + 1), "kind": "assistant" if seq % 2 else "user",
         "text": "搜索词 蓝猫" if seq == 0 else "第二页 蓝猫" if seq == 8 else "fixture"}
        for seq in range(10)
    ]
    payload = b"".join(json.dumps(row, ensure_ascii=False).encode("utf-8") + b"\n" for row in records)
    journal.write_bytes(payload)
    return profile, digest, controls, journal, payload


def verify(directory):
    profile, digest, controls, journal, payload = prepare(directory)
    control = controls / "personal.page-test"
    evidence = controls / "personal.page-match"

    def command(value):
        temp = control.with_suffix(".next")
        temp.write_bytes(value.encode("utf-8"))
        for _ in range(20):
            try:
                temp.replace(control)
                return
            except PermissionError:
                time.sleep(.01)
        raise RuntimeError("Cannot replace the desktop test command")

    binary = directory / ("MiaoWu.exe" if os.name == "nt" else "MiaoWu")
    command("open|search")
    with (directory / "d02-run.txt").open("wb") as log, subprocess.Popen(
            [binary, "--check-profile", profile, digest], cwd=directory, stdout=log,
            stderr=subprocess.STDOUT) as process:
        deadline = time.monotonic() + 12
        try:
            for value in [
                "input|search|query|search|蓝猫",
                "observe|search|matches|#1",
                "input|search|query|next|蓝猫",
                "observe|search|matches|#9",
            ]:
                if value=="input|search|query|search|蓝猫":
                    # Opening and lookup are routed through a demand-activated page.
                    # Keep the open command published until the page is known to be mounted.
                    while not evidence.exists():
                        if time.monotonic() >= deadline or process.poll() is not None:
                            raise RuntimeError("Search page did not mount")
                        time.sleep(.02)
                command(value)
                while not evidence.exists() or evidence.read_bytes() != value.encode("utf-8"):
                    if time.monotonic() >= deadline or process.poll() is not None:
                        raise RuntimeError(f"Desktop did not show expected result {value}")
                    time.sleep(.02)
                print(value, flush=True)
            if process.wait(timeout=35):
                raise RuntimeError("Managed profile did not exit cleanly")
        finally:
            if process.poll() is None:
                # Let the managed check complete its shutdown before resorting to external termination.
                process.wait(timeout=35)
    if journal.read_bytes() != payload:
        raise RuntimeError("Search changed the conversation journal")
    print("D02=PASS search, pagination, unchanged journal and managed exit")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("directory", type=Path)
    cli.add_argument("--prepare-only", action="store_true")
    args = cli.parse_args()
    if args.prepare_only:
        print(prepare(args.directory.resolve())[1])
    else:
        verify(args.directory.resolve())
