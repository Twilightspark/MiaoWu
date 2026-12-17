"""Build an isolated native D lifecycle fixture from a C05 trial and current binaries."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import zipfile

from c05_package import replacement, sha, write_json
from d01_skill_package import package as help_page
from d02_search_package import package as search
from d03_viewer_package import package as viewer
from d05_direct_package import package as direct
from d_capabilities import verified
from e01_project_package import package as project


def prepare(build, archive, approval, weights, target, replay=False):
    bins = build / "bin"
    suffix = ".exe" if os.name == "nt" else ""
    if target.exists():
        raise ValueError("Select a new acceptance directory")
    with tempfile.TemporaryDirectory(dir=target.parent) as scratch:
        root = Path(scratch)
        base = root / "base"
        if os.name == "nt":
            with zipfile.ZipFile(archive) as z:
                z.extractall(base)
        else:
            with tarfile.open(archive) as z:
                z.extractall(base, filter="data")
        receipt, _, _ = verified(base, approval, "c05-trial")
        if sha(weights) != receipt["external"]["sha256"]:
            raise ValueError("Incorrect local weight")
        help_page(base, bins, root / "help", approval)
        search(base, bins, root / "search", approval, False)
        direct(root / "help", bins, root / "direct", sha(root / "help/candidate.json"))
        project(root / "direct", root / "project", sha(root / "direct/candidate.json"),
                "p-" + "a"*32, "main", bins)
        document = root / "sample.txt"
        document.write_text("中文 DE-M1", encoding="utf8")
        viewer(root / "search", bins, document, root / "viewer",
               sha(root / "search/candidate.json"), False, False)
        shutil.copytree(base, target, ignore=shutil.ignore_patterns("*.json", "*.cmd", "*.sh", "*.txt", "*.sha256"))
        (target / "qa").mkdir()
        viewer(root / "search", bins, document, target / "standalone",
               sha(root / "search/candidate.json"), True, False)
        viewer(root / "search", bins, document, target / "standalone-check",
               sha(root / "search/candidate.json"), True, True)
        if replay:
            fixture = "c05_model_fixture" + suffix
            shutil.copy2(bins / fixture, target)
        for name in ("base", "help", "direct", "search", "viewer", "project"):
            directory = root / name
            config = json.loads(next(directory.glob("profile-*.json")).read_bytes())
            for row in config["packages"].values():
                entry = row["manifest"]["entry"]
                shutil.copy2(bins / entry, target / entry)
                row["sha256"] = sha(target / entry)
            for resource in directory.glob("skill-*.txt"):
                shutil.copy2(resource, target)
            config["packages"]["desktop"]["options"]["check-dir"] = dict(type="data-directory", value="controls")
            if replay:
                config = replacement(config, "model", fixture, "model.c05.fixture", bins / fixture)
            write_json(target / "qa" / (name + ".json"), config)
        for tool in ("mw_kernel", "c05_verify", "mw_ui_capabilities", "mw_session_backup", "mw_session_maintenance",
                     "mw_knowledge", "mw_memory", "mw_project", "mw_storage_context"):
            shutil.copy2(bins / (tool + suffix), target)
        shutil.copy2(weights, target)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("build", type=Path)
    cli.add_argument("trial", type=Path)
    cli.add_argument("approval")
    cli.add_argument("weights", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--replay", action="store_true", help="Use C05 deterministic model for constrained guests")
    cli.add_argument("--project", action="store_true")
    args = cli.parse_args()
    target = args.output.resolve()
    prepare(args.build, args.trial, args.approval, args.weights, target, args.replay)
    binary = target / ("c05_verify.exe" if os.name == "nt" else "c05_verify")
    standalone = target / "standalone"
    suffix = binary.suffix
    subprocess.run([target / ("mw_ui_capabilities" + suffix), "--check-ui", standalone,
                    "d04-viewer", sha(standalone / "candidate.json")], cwd=target, check=True)
    check = target / "standalone-check"
    subprocess.run([check / ("MiaoWu" + suffix), "--check-profile", "d04-viewer",
                    sha(check / "profile-d04-viewer.json")], cwd=check, check=True, timeout=45)
    subprocess.run([binary, target, "--project" if args.project else "--extensions"], cwd=target, check=True)
