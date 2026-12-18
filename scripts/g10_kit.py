"""Publish independently optional skills and prepare explicitly requested local routes."""
import argparse
import json
from pathlib import Path
import re
import shutil
import tempfile

from c05_package import archive, manifest, write_json
from d_capabilities import checked_path, verified
from f20_profile_package import add_slot, binding, launch_script, literal, resource
from g05_source_package import inventory_bytes
from g08_verify_extension import canonical, checked, pin, sealed, sha, strict_json

SKILLS = {"usage": "skill-mwtable-use.txt", "developer": "skill-miaowu-extension.txt"}
CODE = ("g05_source_package.py","g08_verify_extension.py","g09_extension_install.py","g10_kit.py",
        "d_model_package.py","d_capabilities.py","c03_package.py","c05_package.py",
        "f20_profile_package.py","fetch_c04_weights.py")
DEVELOPMENT_SLOTS = {"dev-source","dev-scaffold","dev-agent","extension-verify","extension-install"}
PROJECT = re.compile(r"p-[a-f0-9]{32}")
TOKEN = re.compile(r"[a-f0-9]{32}")
USAGE_PROFILE = "g10-usage"


def identity(root, approval, profile):
    catalog, descriptor, _ = verified(root,approval,profile)
    platform = catalog["platform"]
    if platform not in {"linux","windows"} or platform!=descriptor["platform"]:
        raise ValueError("Unapproved runtime platform")
    suffix = ".exe" if platform=="windows" else ""
    core = {}
    for base in ("MiaoWu","mw_kernel","mw_system_bus","mw_process_guard"):
        name=base+suffix
        raw=checked(root,name)
        core[name]={"bytes":len(raw),"sha256":sha(raw)}
    return platform, sha(inventory_bytes(core)), descriptor


def sdk_release(sdk, sdk_pin, platform, core):
    raw=checked(sdk,"source-manifest.json")
    if sha(raw)!=sdk_pin:
        raise ValueError("The developer SDK digest changed")
    manifest=strict_json(raw)
    if manifest["wire"]!="MW/2" or manifest["platform"]!=platform or manifest["coreSha256"]!=core:
        raise ValueError("The developer SDK does not match the approved runtime")
    for path, stamp in manifest["files"].items():
        if not pin(stamp,checked(sdk,"source/"+path)):
            raise ValueError("The public source digest changed")
    return manifest


def publish(out, platform, core, kind, sdk, sdk_pin):
    if out.exists() or out.is_symlink():
        raise ValueError("Choose a new skill package directory")
    public=Path(__file__).resolve().parent.parent
    members={"guide.txt":checked(public,"resources/skills/"+SKILLS[kind]),"LICENSE":checked(public,"LICENSE")}
    if kind=="developer":
        manifest=sdk_release(sdk,sdk_pin,platform,core)
        for name in sorted(manifest["files"]):
            members["source/"+name]=checked(sdk,"source/"+name)
        members["source-manifest.json"]=checked(sdk,"source-manifest.json")
        for name in CODE:
            members["maintenance/"+name]=checked(public,"scripts/"+name)
        for name in ("CMakeLists.txt","verify.cpp"):
            directory="resources/templates/mwtable/verify/"+name
            members["verification/"+name]=checked(public,directory)
    files={name:{"bytes":len(raw),"sha256":sha(raw)} for name,raw in members.items()}
    receipt={"format":1,"kind":kind,"platform":platform,"wire":"MW/2","coreSha256":core,
             "sdkSha256":sdk_pin if kind=="developer" else None,"files":files}
    receipt["kitSha256"]=sha(canonical(receipt))
    with tempfile.TemporaryDirectory(prefix=".skill-kit-",dir=out.parent) as parent:
        stage=Path(parent)/"kit"
        stage.mkdir()
        for name, raw in members.items():
            target=stage/name
            target.parent.mkdir(exist_ok=True,parents=True)
            target.write_bytes(raw)
        (stage/"skill-kit.json").write_bytes(canonical(receipt))
        stage.rename(out)
    return receipt


def installed(kit,pin_value,platform,core,kind):
    receipt=sealed(kit,"skill-kit.json","kitSha256",pin_value)
    if receipt["format"]!=1 or receipt["wire"]!="MW/2" or receipt["kind"]!=kind or (
        receipt["platform"]!=platform or receipt["coreSha256"]!=core
    ):
        raise ValueError("The skill package does not match the approved runtime")
    names={p.relative_to(kit).as_posix() for p in kit.rglob("*") if p.is_file() or p.is_symlink()}
    if names!=set(receipt["files"])|{"skill-kit.json"}:
        raise ValueError("The skill package contains an unexpected file")
    for path, stamp in receipt["files"].items():
        if not pin(stamp,checked(kit,path)):
            raise ValueError("The skill content changed")
    return receipt


def with_usage(runtime, catalog, descriptor, kit, receipt, binaries, agent_pin, provider_pin, output):
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new skill-enabled candidate directory")
    platform = catalog["platform"]
    windows = platform == "windows"
    suffix = ".exe" if windows else ""
    rows, slots = descriptor["packages"], descriptor["lock"]["slots"]
    scope = slots["agent"]["scope"]
    extension = slots.get("extension", {})
    viewer = (extension.get("plugin") == "miaowu.mwtable" and extension.get("scope") == scope and
              slots.get("extension-view", {}).get("scope") == scope)
    optional = {"service":"skill.read@1", "required":False, "features":[]}
    if (not PROJECT.fullmatch(scope) or slots["model"]["scope"] != scope or
            rows["model"]["manifest"]["entry"] != "mw_model_local" + suffix or
            rows["model"]["manifest"]["plugin"] != "model.local" or
            slots["agent"]["bindings"].get("model") != "model" or
            "skill" in slots or "skill" in slots["agent"]["bindings"] or
            rows["agent"]["manifest"]["needs"].get("skill", optional) != optional or
            not set(rows["agent"]["options"]) <= {"workspace", "context"}):
        raise ValueError("Choose a project-local offline chat or its verified viewer profile")
    agent, provider = "mw_agent_usage" + suffix, "mw_skill_local" + suffix
    if {agent, provider, f"profile-{USAGE_PROFILE}.json"} & catalog["programs_and_resources"].keys():
        raise ValueError("Skill activation would replace an existing program or profile")
    guide = SKILLS["usage"]
    with tempfile.TemporaryDirectory(prefix=".usage-profile-", dir=output.parent) as scratch:
        stage = Path(scratch) / "candidate"
        stage.mkdir()
        for name, digest in catalog["programs_and_resources"].items():
            target = stage / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(checked_path(runtime, name, digest), target)
        for source, target, digest in (("mw_agent_default" + suffix, agent, agent_pin),
                                       (provider, provider, provider_pin)):
            shutil.copy2(checked_path(binaries, source, digest), stage / target)
            checked_path(stage, target, digest)
        guide_stamp = receipt["files"]["guide.txt"]
        body = checked(kit, "guide.txt")
        if not pin(guide_stamp, body) or (stage / guide).exists():
            raise ValueError("The approved guide changed or already exists in the candidate")
        (stage / guide).write_bytes(body)

        rows["agent"]["manifest"]["entry"] = agent
        rows["agent"]["sha256"] = agent_pin
        rows["agent"]["options"].update({"skill":literal("mwtable-use"),
                                         "skill-selection":literal("viewer" if viewer else "guide")})
        add_slot(descriptor, "skill", (scope, provider, provider_pin), ["skill.read@1"],
                 {"skill-file":resource(guide, guide_stamp["sha256"]),
                  "skill-sha256":literal(guide_stamp["sha256"]), "workspace":literal(scope)})
        binding(descriptor, "agent", "skill", "skill", "skill.read@1", required=False)
        configuration = stage / f"profile-{USAGE_PROFILE}.json"
        write_json(configuration, descriptor)
        profile_pin = sha(configuration.read_bytes())
        launch_script(stage, "run-usage", USAGE_PROFILE, profile_pin, windows, False)
        manifest(stage, platform, USAGE_PROFILE, descriptor, {**catalog["profiles"], USAGE_PROFILE:profile_pin})
        candidate_pin = sha((stage / "candidate.json").read_bytes())
        stage.rename(output)
    return {"profile":USAGE_PROFILE, "profileSha256":profile_pin, "candidateSha256":candidate_pin,
            "kitSha256":receipt["kitSha256"], "viewerAvailable":viewer}


def route(intent,descriptor,view):
    if set(intent)-{"action","resource","selection"} or intent.get("selection") not in {"user","model"}:
        raise ValueError("Expected an explicit action and the origin of that selection")
    action=intent.get("action")
    if action not in {"explain","preview","develop"}:
        raise ValueError("Unknown requested action")
    if action=="explain":
        return "explain",None
    if action=="develop":
        return "approvalRequired",None
    if not view:
        return "unavailable",None
    reference=intent.get("resource")
    if reference is None:
        return "selectResource",None
    scope=descriptor["lock"]["slots"]["desktop"]["scope"]
    if not isinstance(reference,dict) or set(reference)!={"projectId","resourceId","revision","binding"} or (
        reference["projectId"]!=scope or not PROJECT.fullmatch(scope) or
        not all(isinstance(value,str) for value in reference.values()) or
        not re.fullmatch(r"r-[a-f0-9]{32}",reference["resourceId"]) or
        not all(TOKEN.fullmatch(reference[name]) for name in ("revision","binding"))
    ):
        return "denied",None
    return "verifyApprovedResource",reference


def main():
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("action",choices=("publish","inspect","select","activate"))
    cli.add_argument("runtime",type=Path)
    cli.add_argument("--runtime-pin",required=True)
    cli.add_argument("--profile",default="f20-chat")
    cli.add_argument("--kind",required=True,choices=tuple(SKILLS))
    cli.add_argument("--sdk",type=Path)
    cli.add_argument("--sdk-pin")
    cli.add_argument("--kit",type=Path,required=True)
    cli.add_argument("--kit-pin")
    cli.add_argument("--archive",type=Path)
    cli.add_argument("--intent",type=Path)
    cli.add_argument("--binaries",type=Path)
    cli.add_argument("--agent-pin")
    cli.add_argument("--provider-pin")
    cli.add_argument("--output",type=Path)
    args=cli.parse_args()
    try:
        for field in ("runtime","kit","sdk","binaries"):
            name=getattr(args,field)
            if name is not None:
                if name.is_symlink():
                    raise ValueError("Choose a local directory")
                setattr(args,field,name.resolve())
        platform,core,descriptor=identity(args.runtime,args.runtime_pin,args.profile)
        slots=descriptor["lock"]["slots"]
        extra=sorted(name for name,item in slots.items()
                     if name in DEVELOPMENT_SLOTS or item["plugin"].startswith(("work.dev.","dev.")))
        if args.action=="publish":
            if args.kind=="developer" and (not args.sdk or not args.sdk_pin):
                raise ValueError("Supply a version-matched developer SDK and digest")
            if args.archive and (args.archive.exists() or args.archive.is_symlink()):
                raise ValueError("Choose a new archive")
            report=publish(args.kit,platform,core,args.kind,args.sdk,args.sdk_pin)
            if args.archive:
                archive(args.kit,args.archive,platform)
        else:
            receipt=installed(args.kit,args.kit_pin,platform,core,args.kind)
            selected=slots.get("extension",{})
            view=selected.get("plugin")=="miaowu.mwtable" and "extension-view" in slots
            report={"format":1,"kind":args.kind,"coreSha256":core,"kitSha256":receipt["kitSha256"],
                    "viewerAvailable":view,"runningDevelopmentSlots":extra,
                    "learningInstalled":"experience" in slots}
            if args.action=="activate":
                if args.kind!="usage" or not all((args.binaries,args.agent_pin,args.provider_pin,args.output)):
                    raise ValueError("Select a verified usage kit, approved agent and provider digests, and new output")
                catalog,_,_=verified(args.runtime,args.runtime_pin,args.profile)
                report.update(with_usage(args.runtime,catalog,descriptor,args.kit,receipt,args.binaries,
                                         args.agent_pin,args.provider_pin,args.output.absolute()))
            if args.action=="select":
                if args.kind!="usage" or not args.intent:
                    raise ValueError("Select an explicit local usage request")
                intent=strict_json(checked(args.intent.parent.resolve(),args.intent.name))
                status,target=route(intent,descriptor,view)
                body=checked(args.kit,"guide.txt") if status in {"explain","verifyApprovedResource"} else b""
                report.update({"status":status,"resource":target,"selection":intent["selection"],"guideBytes":len(body),
                               "guide":body.decode("utf-8") if body else None,"executions":0})
        print(json.dumps(report,ensure_ascii=True,sort_keys=True))
    except (KeyError,OSError,ValueError,TypeError) as error:
        cli.error(str(error))


if __name__=="__main__":
    main()
