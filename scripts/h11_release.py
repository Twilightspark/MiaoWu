"""Preflight a pinned stopped-maintenance release against exact platform evidence."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import subprocess
import sys

from d_capabilities import checked_path, verified
from d_capabilities import unique_object
from h10_release_policy import validate

DIGEST=re.compile(r"[a-f0-9]{64}")
NAME=re.compile(r"[a-z][a-z0-9-]{0,63}")


def encode(value):
    return json.dumps(value,sort_keys=True,ensure_ascii=True,separators=(",",":")).encode()


def sha(data):
    return hashlib.sha256(data).hexdigest()


def local(path):
    file=path.resolve(strict=True)
    if path.is_symlink() or not file.is_file():
        raise ValueError("Choose a regular local evidence file")
    return file


def matrix(path,pin,signature=None,public_key=None,issuer=None,openssl=None):
    origin=local(path)
    payload=origin.read_bytes()
    if not DIGEST.fullmatch(pin or "") or sha(payload)!=pin:
        raise ValueError("Compatibility matrix digest changed")
    if any((signature,public_key,issuer,openssl)):
        if not all((signature,public_key,issuer,openssl)):
            raise ValueError("A detached signature requires its approved issuer")
        key=local(public_key)
        signed=local(signature)
        if not DIGEST.fullmatch(issuer) or sha(key.read_bytes())!=issuer:
            raise ValueError("Unapproved release issuer")
        subprocess.run([local(openssl),"pkeyutl","-verify","-pubin","-inkey",key,"-rawin","-in",origin,
                        "-sigfile",signed],check=True,timeout=15,capture_output=True)
    root=json.loads(payload,object_pairs_hook=unique_object)
    if set(root)!={"format","policy","rows"} or root["format"]!=1 or root["policy"]!="stopped-maintenance":
        raise ValueError("Unknown release policy")
    if not isinstance(root["rows"],list) or len(root["rows"])>100:
        raise ValueError("Invalid release matrix")
    seen=set()
    for item in root["rows"]:
        if set(item)!={"id","state","environment","catalogSha256","profile","grants","evidence"} or (
            not NAME.fullmatch(item["id"]) or item["id"] in seen or item["state"] not in {"tested","unverified","revoked"} or
            not DIGEST.fullmatch(item["catalogSha256"]) or not NAME.fullmatch(item["profile"]) or
            not isinstance(item["grants"],list) or item["grants"]!=sorted(set(item["grants"])) or
            any(not NAME.fullmatch(grant) for grant in item["grants"])
        ):
            raise ValueError("Invalid or duplicate release evidence")
        seen.add(item["id"])
    return root


def facts():
    architecture=platform.machine().lower()
    architecture="x86_64" if architecture in {"amd64","x86_64"} else architecture
    if os.name=="nt":
        version=sys.getwindowsversion()
        return {"platform":"windows","architecture":architecture,"release":f"{version.major}.{version.minor}.{version.build}",
                "servicePack":version.service_pack_major,"runtime":"bundle-qt5"}
    release=platform.freedesktop_os_release()
    return {"platform":release.get("ID","unknown"),"architecture":architecture,
            "release":release.get("VERSION_ID","unknown"),"servicePack":0,"runtime":"system-qt5"}


def composition(runtime,pin,profile):
    catalog,descriptor,profile_pin=verified(runtime,pin,profile)
    if catalog["wire"]!="MW/2" or catalog["platform"] not in {"windows","linux"}:
        raise ValueError("Unsupported release catalog")
    validate(descriptor)
    programs=catalog["programs_and_resources"]
    win=catalog["platform"]=="windows"
    suffix=".exe" if win else ""
    required={name+suffix for name in ("MiaoWu","mw_kernel","mw_system_bus","mw_process_guard")}
    required.update(package["manifest"]["entry"] for package in descriptor["packages"].values())
    if win:
        required.update(("Qt5Core.dll","Qt5Network.dll","libgcc_s_seh-1.dll","libstdc++-6.dll","libwinpthread-1.dll"))
        if descriptor["entry"]=="desktop":
            required.update(("Qt5Gui.dll","Qt5Widgets.dll","platforms/qwindows.dll"))
    if not required.issubset(programs):
        raise ValueError("A required runtime program or library is absent")
    for package in descriptor["packages"].values():
        manifest=package["manifest"]
        if package["sha256"]!=programs[manifest["entry"]]:
            raise ValueError("A plugin digest disagrees with the inventory")
        for option in package["options"].values():
            if option["type"]=="resource-file" and (
                option["value"] not in programs or ("sha256" in option and option["sha256"]!=programs[option["value"]])
            ):
                raise ValueError("Unsupported resource dependency")
    if catalog.get("external"):
        external=catalog["external"]
        checked_path(runtime,external["name"],external["sha256"])
    return catalog,descriptor,profile_pin


def plan(root,candidate,pin,profile,row_id,env,grants,previous=None,previous_pin=None,previous_profile=None):
    if env.get("architecture")!="x86_64" or set(env)!={"platform","architecture","release","servicePack","runtime"}:
        raise ValueError("Unknown or unsupported machine evidence")
    allowed=next((entry for entry in root["rows"] if entry["id"]==row_id),None)
    if allowed is None or allowed["state"]!="tested":
        raise ValueError("The selected release is unverified or revoked")
    if not allowed["evidence"] or allowed["environment"]!=env or allowed["profile"]!=profile or allowed["catalogSha256"]!=pin:
        raise ValueError("Release evidence does not match the target")
    if not set(allowed["grants"]).issubset(grants):
        raise ValueError("The operator has not approved required capabilities")
    catalog,new,selected=composition(candidate,pin,profile)
    if catalog["platform"]!=("windows" if env["platform"]=="windows" else "linux"):
        raise ValueError("Release architecture does not match the evidence row")
    before={}
    old_slots={}
    if previous is not None:
        _,old,_=composition(previous,previous_pin,previous_profile)
        if old["platform"]!=new["platform"] or old.get("stateProfile")!=new.get("stateProfile"):
            raise ValueError("The previous state identity or platform cannot be rolled back")
        before=old["packages"]
        old_slots=old["lock"]["slots"]
    after=new["packages"]
    diff=[]
    for name in sorted(set(before)|set(after)):
        old=before.get(name)
        fresh=after.get(name)
        if old!=fresh:
            def identity(package):
                if package is None:
                    return None
                manifest=package["manifest"]
                return {"id":manifest["plugin"],"version":manifest["version"],"sha256":package["sha256"],
                        "grants":package["grants"]}
            diff.append({"slot":name,"from":identity(old),"to":identity(fresh)})
    new_slots=new["lock"]["slots"]
    links=[{"slot":name,"from":old_slots.get(name),"to":new_slots.get(name)}
           for name in sorted(set(old_slots)|set(new_slots)) if old_slots.get(name)!=new_slots.get(name)]
    result={"format":1,"mode":"stopped","row":row_id,"environment":env,"grants":allowed["grants"],
            "catalogSha256":pin,"profile":profile,"profileSha256":selected,
            "previous":None if previous is None else {"catalogSha256":previous_pin,"profile":previous_profile},
            "changes":diff,"bindings":links,"evidence":allowed["evidence"]}
    result["operationSha256"]=sha(encode(result))
    return result


def main():
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("matrix",type=Path)
    cli.add_argument("candidate",type=Path)
    cli.add_argument("row")
    cli.add_argument("--matrix-pin",required=True)
    cli.add_argument("--catalog-pin",required=True)
    cli.add_argument("--profile",required=True)
    cli.add_argument("--grant",action="append",default=[])
    cli.add_argument("--fixture-environment",type=Path)
    cli.add_argument("--signature",type=Path)
    cli.add_argument("--public-key",type=Path)
    cli.add_argument("--issuer")
    cli.add_argument("--openssl",type=Path)
    cli.add_argument("--previous",type=Path)
    cli.add_argument("--previous-pin")
    cli.add_argument("--previous-profile")
    args=cli.parse_args()
    try:
        root=matrix(args.matrix,args.matrix_pin,args.signature,args.public_key,args.issuer,args.openssl)
        env=json.loads(local(args.fixture_environment).read_bytes(),object_pairs_hook=unique_object) if args.fixture_environment else facts()
        candidate=args.candidate.resolve(strict=True)
        previous=args.previous.resolve(strict=True) if args.previous else None
        report=plan(root,candidate,args.catalog_pin,args.profile,args.row,env,args.grant,previous,args.previous_pin,args.previous_profile)
        if args.fixture_environment:
            report["fixtureOnly"]=True
        print(json.dumps(report,ensure_ascii=True,sort_keys=True,indent=2))
    except (OSError,TypeError,KeyError,ValueError,subprocess.SubprocessError) as error:
        cli.error(str(error))


if __name__=="__main__":
    main()
