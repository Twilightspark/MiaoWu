"""Maintain a pinned portable installation without changing the project data store."""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import tempfile
from zipfile import ZIP_DEFLATED, ZipFile

from d_capabilities import checked_path, verified
from d_capabilities import unique_object
from h11_release import DIGEST, encode, facts, matrix, plan, sha


def root_directory(path):
    result=path.resolve(strict=True)
    if not result.is_dir() or path.is_symlink() or path.absolute()!=result:
        raise ValueError("Choose an existing local directory with no redirected parent")
    return result


@contextmanager
def locked(root):
    target=root/"portable.lock"
    if target.is_symlink():
        raise ValueError("Redirected maintenance lock")
    fd=os.open(target,os.O_CREAT|os.O_RDWR|getattr(os,"O_NOFOLLOW",0),0o600)
    try:
        if os.fstat(fd).st_nlink!=1:
            raise ValueError("Maintenance lock is shared")
        if os.name=="nt":
            import msvcrt
            msvcrt.locking(fd,msvcrt.LK_NBLCK,1)
        else:
            import fcntl
            fcntl.flock(fd,fcntl.LOCK_EX|fcntl.LOCK_NB)
        yield
    finally:
        os.close(fd)


def selection(root):
    path=root/"active.json"
    if not path.exists() and not path.is_symlink():
        return {"format":1,"generation":0,"active":None,"previous":None}
    if path.is_symlink() or not path.is_file() or path.stat().st_size>32768:
        raise ValueError("Untrusted selection path")
    record=json.loads(path.read_bytes(),object_pairs_hook=unique_object)
    body=record["selection"]
    if set(body)!={"format","generation","active","previous"} or body["format"]!=1 or (
            type(body["generation"]) is not int or body["generation"]<1 or record["sha256"]!=sha(encode(body))):
        raise ValueError("Selection integrity check failed")
    return body


def publish(root,desired):
    content=encode({"selection":desired,"sha256":sha(encode(desired))})
    with tempfile.NamedTemporaryFile(prefix=".active-",dir=root,delete=False) as file:
        temporary=Path(file.name)
        file.write(content)
        file.flush()
        os.fsync(file.fileno())
    try:
        temporary.replace(root/"active.json")
        if os.name!="nt":
            fd=os.open(root,os.O_RDONLY|os.O_DIRECTORY)
            try:
                os.fsync(fd)
            finally:
                os.close(fd)
    finally:
        if temporary.exists():
            temporary.unlink()


def executable(runtime,profile,check=False):
    suffix=".exe" if os.name=="nt" else ""
    return [runtime/("MiaoWu"+suffix),"--check-profile" if check else "--profile",profile]


def staged(root,source,pin,profile):
    area=root/"releases"
    area.mkdir(exist_ok=True)
    area=root_directory(area)
    release=area/pin
    if release.exists() or release.is_symlink():
        verified(root_directory(release),pin,profile)
        return release
    catalog,_,_=verified(source,pin,profile)
    with tempfile.TemporaryDirectory(prefix=".stage-",dir=area) as temporary:
        destination=Path(temporary)/"distribution"
        destination.mkdir()
        for name,value in catalog["programs_and_resources"].items():
            file=destination/name
            file.parent.mkdir(exist_ok=True,parents=True)
            shutil.copy2(checked_path(source,name,value),file)
        shutil.copy2(source/"candidate.json",destination/"candidate.json")
        if catalog.get("external"):
            external=catalog["external"]
            shutil.copy2(checked_path(source,external["name"],external["sha256"]),destination/external["name"])
        verified(destination,pin,profile)
        suffix=".exe" if os.name=="nt" else ""
        health=subprocess.run([destination/("MiaoWu"+suffix),"--smoke-test"],cwd=destination,timeout=20,capture_output=True)
        if health.returncode or b"MiaoWu smoke test passed" not in health.stdout:
            raise ValueError("Could not complete stopped launcher health check")
        destination.rename(release)
    return release


def release(root,record):
    if record is None or not DIGEST.fullmatch(record["catalogSha256"]):
        raise ValueError("No approved installed release")
    return root_directory(root/"releases"/record["catalogSha256"])


def export_data(source,output):
    original=root_directory(source)
    destination=root_directory(output.absolute().parent)/output.name
    if destination.exists() or destination.is_symlink() or original==destination.parent or original in destination.parents:
        raise ValueError("Choose a new export file outside the user data directory")
    rows={}
    with tempfile.NamedTemporaryFile(prefix=".export-",dir=destination.parent,delete=False) as file:
        temporary=Path(file.name)
    try:
        with ZipFile(temporary,"w",ZIP_DEFLATED) as bundle:
            for file in sorted(original.rglob("*")):
                if file.is_symlink() or file.resolve()!=file:
                    raise ValueError("Redirected path inside the data export")
                if not file.is_file() or re_protected(file.relative_to(original)):
                    continue
                if any(getattr(node.stat(), "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_HIDDEN
                       for node in (file, *file.parents[:len(file.relative_to(original).parts)-1])):
                    continue
                if file.stat().st_size>64*1024*1024:
                    raise ValueError("An export member exceeds the copy limit")
                name=file.relative_to(original).as_posix()
                raw=file.read_bytes()
                rows[name]={"sha256":sha(raw),"bytes":len(raw)}
                bundle.writestr("data/"+name,raw)
            bundle.writestr("export.json",encode({"format":1,"files":rows}))
        os.link(temporary,destination)
    finally:
        temporary.unlink()
    return {"files":len(rows),"sha256":sha(destination.read_bytes())}


def re_protected(relative):
    return any(part=="private" or part=="credentials" or part.startswith(".") or
               part.endswith((".key",".lock",".pem",".pfx",".p12",".jks",".keytab"))
               for part in (name.casefold() for name in relative.parts))


def execute(args):
    if args.action=="export-data":
        if args.source is None or args.output is None:
            raise ValueError("Choose a data directory and a new backup destination")
        return export_data(args.source,args.output)
    if args.root is None:
        raise ValueError("Choose an existing maintenance directory")
    root=root_directory(args.root)
    with locked(root):
        state=selection(root)
        if args.action=="status":
            return state
        if args.action!="remove" and (args.matrix is None or args.matrix_pin is None):
            raise ValueError("The approved release matrix is required")
        authority=matrix(args.matrix,args.matrix_pin) if args.action!="remove" else None
        env=facts()
        active=state["active"]
        before=release(root,active) if active and args.action!="remove" else None
        if args.action=="run":
            if not active:
                raise ValueError("No approved installed release")
            plan(authority,before,active["catalogSha256"],active["profile"],active["row"],env,args.grant)
            profile=active["profile"]+("-check" if args.check else "")
            catalog,descriptor,profile_pin=verified(before,active["catalogSha256"],active["profile"])
            if args.check:
                mode=descriptor["packages"].get("headless",{}).get("options",{}).get("mode",{})
                if mode.get("value")=="resident":
                    raise ValueError("Use the resident status and shutdown receipt for this composition")
                profile_pin=catalog["profiles"].get(profile)
            if not profile_pin:
                raise ValueError("This release does not provide a diagnostic profile")
            if args.check:
                with tempfile.TemporaryDirectory(prefix=".diagnostic-",dir=root) as folder:
                    diagnostic=Path(folder)/"runtime"
                    shutil.copytree(before,diagnostic)
                    rc=subprocess.run([*executable(diagnostic,profile,True),profile_pin],cwd=diagnostic,timeout=60)
            else:
                rc=subprocess.run([*executable(before,profile),profile_pin],cwd=before)
            return {"exit":rc.returncode,"profile":profile}
        if args.action=="stage":
            if args.source is None or not DIGEST.fullmatch(args.catalog_pin or "") or not args.row:
                raise ValueError("Choose a pinned release and its matrix row")
            source=root_directory(args.source)
            next={"catalogSha256":args.catalog_pin,"profile":args.profile,"row":args.row}
            if active:
                plan(authority,before,active["catalogSha256"],active["profile"],active["row"],env,args.grant)
            operation=plan(authority,source,args.catalog_pin,args.profile,args.row,env,args.grant,before,
                           active["catalogSha256"] if active else None,active["profile"] if active else None)
        elif args.action=="rollback":
            next=state["previous"]
            source=release(root,next)
            operation=plan(authority,source,next["catalogSha256"],next["profile"],next["row"],env,args.grant)
        else:
            if active is None:
                raise ValueError("No active release to remove")
            next,source=None,None
            operation={}
        change={"action":args.action,"generation":state["generation"],"active":active,"candidate":next,
                "preflight":operation,"root":str(root),"matrixSha256":args.matrix_pin}
        approval=sha(encode(change))
        if not args.apply:
            return {**change,"approvalSha256":approval}
        if args.approve!=approval:
            raise ValueError("Missing current exact maintenance approval")
        if args.action=="stage":
            staged(root,source,args.catalog_pin,args.profile)
        updated={**state,"generation":state["generation"]+1,"active":next,"previous":active}
        publish(root,updated)
        return updated


def main():
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("action",choices=("status","stage","run","rollback","remove","export-data"))
    for name in ("root","matrix","source","output"):
        cli.add_argument("--"+name,type=Path)
    for name in ("matrix-pin","catalog-pin","row","approve"):
        cli.add_argument("--"+name)
    cli.add_argument("--profile",default="headless")
    cli.add_argument("--grant",action="append",default=[])
    cli.add_argument("--apply",action="store_true")
    cli.add_argument("--check",action="store_true")
    args=cli.parse_args()
    try:
        result=execute(args)
        print(json.dumps(result,ensure_ascii=True,sort_keys=True))
        return result.get("exit",0)
    except (OSError,ValueError,KeyError,TypeError,subprocess.SubprocessError) as error:
        cli.error(str(error))


if __name__=="__main__":
    raise SystemExit(main())
