"""Use independent approved Debian builds to exercise the maintenance and GUI paths."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time

from d_capabilities import verified
from g08_verify_extension import canonical, sha, strict_json
from g09_extension_install import CHECK, PROFILE, facade, overlay, verified_bundle


def read(path):
    return strict_json(path.read_bytes())


def run(args, *, check=True, env=None):
    p = subprocess.run([str(arg) for arg in args], env=env, capture_output=True, timeout=60)
    if check and p.returncode:
        raise RuntimeError(p.stdout.decode(errors="replace") + p.stderr.decode(errors="replace"))
    return p


def line(label, outcome):
    print(f"{label} {outcome}", flush=True)


def wait_for(criterion, process, name, seconds=18):
    until = time.monotonic()+seconds
    while time.monotonic()<until:
        if criterion():
            return
        if process.poll() is not None:
            raise RuntimeError(f"{name} stopped early with {process.returncode}")
        time.sleep(.025)
    raise RuntimeError(f"Timed out waiting for {name}")


def page(runtime, adapter, project, base_pin, fixture, release, package_pin):
    directory = fixture/"interactive-runtime"
    directory.mkdir()
    receipt, core, adapter_binary = facade(runtime, base_pin, adapter, sha(adapter.read_bytes()), project)
    _, native = verified_bundle(release, package_pin, core)
    pins = overlay(runtime, receipt, release, native, adapter_binary, project, directory, isolate_check=True)
    profile = read(directory/f"profile-{CHECK}.json")
    state = directory/"check-data"/"profiles"/profile["stateProfile"]
    controls, registry = state/"controls", state/"project-registry"
    controls.mkdir(parents=True)
    registry.mkdir()
    work = fixture/"项目"
    work.mkdir()
    table = work/"季度.mwtable"
    rows = [["季度", "金额"]] + [[f"第{i}行", "=SUM(B2:B4)" if i==1 else str(i)] for i in range(1,26)]
    table.write_text("\n".join("\t".join(row) for row in rows),encoding="utf-8")
    original = sha(table.read_bytes())
    (registry/"projects.json").write_bytes(canonical({"format":1,"projects":{project:str(work)}}))
    local = directory/"mw_storage_resource"
    binding = strict_json(run([local,"tree",registry,project]).stdout)["binding"]
    proof = strict_json(run([local,"prepare",registry,project,binding,table.name]).stdout)["proof"]
    resource = strict_json(run([local,"choose",registry,project,binding,table.name,proof]).stdout)
    ref = {"projectId":project,"binding":binding,"resourceId":resource["resourceId"],"revision":resource["revision"]}
    match, command = (controls/f"{project}.{suffix}" for suffix in ("page-match","page-test"))
    with (fixture/"interactive.log").open("wb") as log:
        child = subprocess.Popen([directory/"MiaoWu","--check-profile",CHECK,pins[CHECK]],
                                 cwd=directory,stdout=log,stderr=subprocess.STDOUT)
        try:
            def issue(message, accepted=True):
                target = command.with_suffix(".pending")
                target.write_text(message, encoding="utf-8")
                target.replace(command)
                if accepted:
                    wait_for(lambda:match.is_file() and match.read_text(encoding="utf-8")==message, child, message)
            issue("open|table")
            issue("input|table|resource|preview|"+canonical(ref).decode())
            issue("observe|table|table|20 / 25")
            issue("observe|table|table|=SUM(B2:B4)")
            issue("observe|table|table|季度")
            assert sha(table.read_bytes())==original
            line("desktop-page", "20/25 rows, plain formula, Chinese header, original SHA-256 "+original)
        finally:
            if command.exists():
                command.unlink()
            (controls/f"{project}.command-close").write_bytes(b"close")
            try:
                assert child.wait(timeout=12)==0
            except subprocess.TimeoutExpired:
                child.kill()
                child.wait()
                raise
    assert b"stopped residual=0" in (fixture/"interactive.log").read_bytes()


def main():
    cli=argparse.ArgumentParser(description=__doc__)
    for name in ("runtime","adapter","initial","update","output"):
        cli.add_argument(name,type=Path)
    cli.add_argument("--initial-pin",required=True)
    cli.add_argument("--update-pin",required=True)
    args=cli.parse_args()
    base, adapter, initial, update = [getattr(args, field).resolve(strict=True)
                                     for field in ("runtime","adapter","initial","update")]
    out=args.output.absolute()
    out.mkdir()
    root=out/"maintenance"
    root.mkdir()
    base_pin=sha((base/"candidate.json").read_bytes())
    adapter_pin=sha(adapter.read_bytes())
    project=read(base/"profile-f20-chat.json")["lock"]["slots"]["desktop"]["scope"]
    installer=Path(__file__).with_name("g09_extension_install.py")
    initial_release=("--package",initial,"--package-pin",args.initial_pin)
    update_release=("--package",update,"--package-pin",args.update_pin)
    marker=root/"active.json"

    def command(action, *flags):
        return [sys.executable,"-B",installer,action,root,base,adapter,"--runtime-pin",base_pin,
                "--adapter-pin",adapter_pin,"--project",project,*flags]

    def call(action,*flags):
        return strict_json(run(command(action,*flags)).stdout)

    def denied(label,action,*flags,env=None,reason=None):
        before=marker.read_bytes() if marker.exists() else None
        failed=run(command(action,*flags),check=False,env=env)
        assert failed.returncode==2, failed
        message=failed.stderr.decode(errors="replace").splitlines()[-1]
        assert reason is None or reason in message, message
        assert (marker.read_bytes() if marker.exists() else None)==before
        line(label,message)

    def apply(action,*flags):
        approval=call(action,*flags)["operationSha256"]
        return call(action,*flags,"--apply","--approve",approval)

    denied("approval missing","install",*initial_release,"--apply",reason="No exact user approval")
    approval=call("install",*initial_release)["operationSha256"]
    assert not marker.exists()
    denied("package swapped after approval","install","--package",update,"--package-pin",args.initial_pin,
           "--apply","--approve",approval,reason="Unapproved verified-extension.json")
    tampered=out/"missing-dependency"
    shutil.copytree(initial,tampered)
    (tampered/"mwtable_preview").unlink()
    denied("missing executable","install","--package",tampered,"--package-pin",args.initial_pin,reason="inventory")
    changed=out/"changed-binary"
    shutil.copytree(initial,changed)
    with (changed/"mwtable_preview").open("ab") as binary:
        binary.write(b"unapproved")
    denied("modified executable","install","--package",changed,"--package-pin",args.initial_pin,reason="digest")

    state=apply("install",*initial_release)
    assert state["revision"]==1 and state["active"]["version"]=="1.0.0" and state["previous"] is None
    line("initial",state["active"]["catalogSha256"])
    install=call("status")["active"]
    first=root/"releases"/install["release"]/"runtime"
    catalog, original=read(first/"candidate.json"),read(base/"candidate.json")
    for name in ("MiaoWu","mw_kernel","mw_system_bus","mw_process_guard","mw_desktop"):
        assert catalog["programs_and_resources"][name]==original["programs_and_resources"][name]
    line("core and desktop","five unchanged digests")

    other=out/"another-source"
    shutil.copytree(update,other)
    report=read(other/"verified-extension.json")
    report["sourceManifestSha256"]="0"*64
    report.pop("verificationSha256")
    alternate=sha(canonical(report))
    report["verificationSha256"]=alternate
    (other/"verified-extension.json").write_bytes(canonical(report))
    denied("cross-source replacement","install","--package",other,"--package-pin",alternate,reason="replacement source")

    approval=call("install",*update_release)["operationSha256"]
    denied("startup failure","install",*update_release,"--apply","--approve",approval,
           env={**os.environ,"QT_QPA_PLATFORM":"nonexistent"},reason="Health check failed")
    before=marker.read_bytes()
    child=subprocess.Popen(command("install",*update_release,"--apply","--approve",approval),
                           stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    try:
        wait_for(lambda:any((root/"releases").glob(".stage-*/prepared")),child,"staging before power interruption")
    finally:
        if child.poll() is None:
            child.kill()
        child.wait()
    assert child.returncode<0 and marker.read_bytes()==before
    assert call("status")["active"]==install
    line("interruption","killed during staging, original revision retained")

    after=apply("install",*update_release)
    assert after["revision"]==2 and after["active"]["version"]=="1.0.1" and after["previous"]==install
    line("update",after["active"]["catalogSha256"])
    assert apply("rollback")["active"]==install
    line("rollback","1.0.0")
    page(base,adapter,project,base_pin,out,initial,args.initial_pin)
    assert apply("remove")["active"] is None
    assert "extension" not in verified(base,base_pin,"f20-chat")[1]["lock"]["slots"]
    assert (out/"项目"/"季度.mwtable").is_file()
    line("remove","default profile and original retained")
    line("scenario","PASS")


if __name__=="__main__":
    main()
