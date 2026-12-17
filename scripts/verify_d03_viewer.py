"""Run the installed text viewer in a dedicated managed check candidate."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import time

from c04b_package import write_json


def verify(directory, standalone, marker, prepare_only):
    profile="d04-viewer" if standalone else "c05-trial"
    descriptor=directory / f"profile-{profile}.json"
    config=json.loads(descriptor.read_bytes())
    if config["mode"]!="check" or (directory / "check-data").exists():
        raise ValueError("Use a fresh viewer check package")
    if standalone and set(config["packages"])!={"bus","desktop","viewer","source"}:
        raise ValueError("Standalone viewer contains an unexpected service")
    config["packages"]["desktop"]["options"]["check-dir"]={"type":"data-directory","value":"controls"}
    write_json(descriptor,config)
    digest=hashlib.sha256(descriptor.read_bytes()).hexdigest()
    controls=directory / "check-data/profiles" / profile / "controls"
    controls.mkdir(parents=True)
    command=controls / "personal.page-test"
    evidence=controls / "personal.page-match"
    observed=f"observe|{'page' if standalone else 'viewer'}|document|{marker}"
    command.write_bytes((observed if standalone else "open|viewer").encode("utf-8"))
    if prepare_only:
        print(digest)
        return
    exe=directory / ("MiaoWu.exe" if os.name=="nt" else "MiaoWu")
    with (directory / "viewer-run.txt").open("wb") as log, subprocess.Popen(
            [exe,"--check-profile",profile,digest],cwd=directory,stdout=log,stderr=subprocess.STDOUT) as process:
        end=time.monotonic()+25
        try:
            if not standalone:
                while not evidence.exists():
                    if time.monotonic()>=end or process.poll() is not None:
                        raise RuntimeError("Optional text page did not open")
                    time.sleep(.02)
                command.write_bytes(observed.encode("utf-8"))
            while not evidence.exists() or evidence.read_bytes()!=observed.encode("utf-8"):
                if time.monotonic()>=end or process.poll() is not None:
                    raise RuntimeError("Text page did not render the approved document")
                time.sleep(.02)
            if process.wait(timeout=35):
                raise RuntimeError("Text viewer did not exit cleanly")
        finally:
            if process.poll() is None:
                process.wait(timeout=35)
    report=(directory / "viewer-run.txt").read_text(encoding="utf-8",errors="replace")
    if "stopped residual=0" not in report:
        raise RuntimeError("Missing managed shutdown receipt")
    print("D04=PASS standalone text and managed exit" if standalone else
          "D03=PASS optional text and managed exit")


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("directory",type=Path)
    cli.add_argument("marker")
    cli.add_argument("--standalone",action="store_true")
    cli.add_argument("--prepare-only",action="store_true")
    args=cli.parse_args()
    verify(args.directory.resolve(),args.standalone,args.marker,args.prepare_only)
