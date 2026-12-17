"""Exercise the D05 and E01 compositions without modifying normal profile data."""

import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
from zipfile import ZipFile

from c05_package import sha, write_json
from d05_direct_package import package as direct_package
from d_capabilities import verified
from e01_project_package import package as project_package, project_from_entry


def check(binaries, archive, weight, approval, work, auto_context=False):
    suffix = ".exe" if os.name == "nt" else ""
    with tempfile.TemporaryDirectory(prefix="mw-de-compositions-", dir=work) as scratch:
        root = Path(scratch).resolve()
        base = root / "help"
        base.mkdir()
        if os.name == "nt":
            with ZipFile(archive) as bundle:
                bundle.extractall(base)
        else:
            with tarfile.open(archive) as bundle:
                bundle.extractall(base, filter="data")
        manager = binaries / ("mw_ui_capabilities" + suffix)
        registry, folder = root / "registry", root / "project"
        registry.mkdir()
        folder.mkdir()
        tool = binaries / ("mw_project" + suffix)

        def inspect(candidate, profile, pin, expected=0):
            for mode in ("--inspect", "--check-ui"):
                result = subprocess.run([manager, mode, candidate, profile, pin], capture_output=True, timeout=90)
                if result.returncode != expected:
                    raise RuntimeError(f"Inspection of {candidate.name}: {result.returncode} {result.stderr!r}")

        direct = root / "direct"
        direct_package(base, binaries, direct, approval)
        direct_pin = sha(direct / "candidate.json")
        _, original, _ = verified(base, approval, "c05-trial")
        _, selected, _ = verified(direct, direct_pin, "c05-trial")
        assert original["packages"]["agent"]["manifest"]["plugin"] == "agent.default"
        assert selected["packages"]["agent"]["manifest"]["plugin"] == "agent.direct"
        assert {"agent", "skill"} == {name for name in original["packages"]
                                     if original["packages"][name] != selected["packages"].get(name)}

        project = project_from_entry(tool, registry, folder, None)
        assert project_from_entry(tool, registry, None, project) == project
        project_a, project_b = root / "folder-entry", root / "didi-entry"
        context = binaries if auto_context else None
        project_package(base, project_a, approval, project, "main", context)
        project_package(base, project_b, approval, project, "main", context)
        project_pin = sha(project_a / "candidate.json")
        if auto_context:
            model = "mw_model_local" + suffix
            assert sha(project_a / model) == sha(binaries / model)
        assert project_pin == sha(project_b / "candidate.json")
        for candidate, profile, pin in ((base, "c05-trial", approval),
                                        (direct, "c05-trial", direct_pin),
                                        (project_a, project, project_pin)):
            target = candidate / weight.name
            try:
                os.link(weight, target)
            except OSError:
                shutil.copyfile(weight, target)
            inspect(candidate, profile, pin)
            inspect(candidate, profile, "0" * 64, 3)
            unexpected = candidate / "unexpected.dll"
            unexpected.touch()
            inspect(candidate, profile, pin, 3)
            unexpected.unlink()

        for candidate, profile in ((base, "c05-trial"), (direct, "c05-trial"), (project_a, project)):
            config = candidate / f"profile-{profile}.json"
            data = json.loads(config.read_bytes())
            data["mode"] = "check"
            verify_context = auto_context and candidate == project_a
            if verify_context:
                data["packages"]["desktop"]["options"]["check-dir"] = {"type": "data-directory",
                                                                      "value": "controls"}
                isolated = candidate / "check-data/profiles" / profile
                controls = isolated / "controls"
                controls.mkdir(parents=True)
                journal = isolated / "sessions/v1" / profile / "main.jsonl"
                journal.parent.mkdir(parents=True)
                with journal.open("w", encoding="utf-8", newline="\n") as log:
                    for seq in range(1, 25):
                        row = dict(sessionId="main", seq=str(seq), operationId=f"fixture-{seq}",
                                   turnId=f"turn-{(seq + 1) // 2}", kind="user" if seq % 2 else "assistant",
                                   text="Project code is 42" if seq == 1 else "OK")
                        log.write(json.dumps(row) + "\n")
                (controls / f"{profile}.command-echo1").write_bytes(b"echo:Repeat the project code")
            write_json(config, data)
            launcher = candidate / ("MiaoWu" + suffix)
            # The existing check mode uses candidate-local data and exercises bus restart.
            result = subprocess.run([launcher, "--check-profile", profile, sha(config)],
                                    cwd=candidate, timeout=40, capture_output=True)
            if result.returncode != 0 or b"activated epoch 2" not in result.stdout:
                raise RuntimeError(f"Startup of {candidate.name}: {result.returncode} "
                                   f"{result.stdout!r} {result.stderr!r}")
            if verify_context:
                checkpoint = json.loads(journal.with_name("main.jsonl.checkpoint").read_bytes())
                assert checkpoint["through"] == "12" and "#1 Project code is 42" in checkpoint["summary"]
                print("E02: a desktop send published a context checkpoint through MW/2")
            print(f"{candidate.name}: approved inventory and two bus generations passed")
        print("E01: folder and Didi ID selected the same project profile and session")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("binaries", type=Path)
    cli.add_argument("archive", type=Path)
    cli.add_argument("weight", type=Path)
    cli.add_argument("--approve", required=True)
    cli.add_argument("--auto-context", action="store_true")
    cli.add_argument("--work", type=Path, default=Path("build/tmp"))
    args = cli.parse_args()
    check(args.binaries.resolve(), args.archive.resolve(), args.weight.resolve(), args.approve,
          args.work, args.auto_context)
