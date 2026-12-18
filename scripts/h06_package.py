"""Build a display-free mailbox composition from an approved runtime."""
import argparse
from copy import deepcopy
from pathlib import Path
import shutil
import tempfile

from c05_package import archive, manifest, write_json
from d_capabilities import checked_path, sha, verified
from f20_profile_package import add_slot, binding, data, launch_script, literal


def build(base,pin,binaries,output,include_checks=True,resident=False,desktop_approval=False):
    receipt,source,_=verified(base,pin,"f20-chat")
    if receipt["platform"] not in {"windows","linux"} or not receipt["platform"]==source["platform"]:
        raise ValueError("Unsupported headless platform")
    platform=receipt["platform"]
    win=platform=="windows"
    suffix=".exe" if win else ""
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new headless package directory")
    scope=source["lock"]["slots"]["desktop"]["scope"]
    with tempfile.TemporaryDirectory(prefix=".headless-",dir=output.parent) as test:
        work=Path(test)/"runtime"
        work.mkdir()
        programs=receipt["programs_and_resources"]
        for label in ("MiaoWu","mw_kernel","mw_system_bus","mw_process_guard","mw_storage_resource"):
            name=label+suffix
            shutil.copy2(checked_path(base,name,programs[name]),work/name)
        if win:
            for name in ("Qt5Core.dll","Qt5Network.dll","libgcc_s_seh-1.dll","libstdc++-6.dll","libwinpthread-1.dll"):
                shutil.copy2(checked_path(base,name,programs[name]),work/name)
        name="mw_headless_entry"+suffix
        shutil.copy2(binaries/name,work/name)
        profile=deepcopy(source)
        profile["entry"]="headless"
        profile["packages"]={"bus":profile["packages"]["bus"]}
        profile["lock"]["slots"]={}
        add_slot(profile,"headless",(scope,name,sha(work/name)),["headless.entry@1"],
                 {"service":literal("on"),"inbox":data("headless"),"workspace":literal(scope),
                  "mode":literal("resident" if resident else "once")},startup=True)
        if desktop_approval:
            if not resident:
                raise ValueError("Desktop handoff requires the resident composition")
            profile["packages"]["headless"]["options"]["approval"]=literal("on")
        resource="mw_storage_resource"+suffix
        add_slot(profile,"resources",(scope,resource,sha(work/resource)),["resource.read@1"],
                 {"service":literal("on"),"state":data("project-registry"),"project":literal(scope),
                  "workspace":literal(scope),"caller":literal("headless")})
        binding(profile,"headless","resources","resources","resource.read@1")
        profile["stateProfile"]="mw-work-"+scope[2:]
        variants={}
        for label in (("headless","headless-check") if include_checks else ("headless",)):
            descriptor=deepcopy(profile)
            if label.endswith("-check"):
                descriptor["mode"]="interactive-check"
            file=work/f"profile-{label}.json"
            write_json(file,descriptor)
            variants[label]=sha(file)
            launch_script(work,"check-headless" if label.endswith("-check") else "run-headless",
                          label,variants[label],win,label.endswith("-check"))
        (work/"README-headless.txt").write_text(
            "Approve candidate.json and run the installed headless profile.\n"
            "Submit with mw_headless_entry submit INBOX REQUEST_FILE and query with receipt INBOX REQUEST_ID.\n"
            "An accepted submission exits 4 until an authenticated result exists.\n"
            "The mailbox is under the selected project state path. It requires no display environment.\n"
            "Authorized resource description is local. Export requests wait for local review.\n",
            encoding="utf-8",newline="\n")
        manifest(work,platform,"headless",profile,variants,local_model=False,headless=True)
        work.rename(output)


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    for name in ("base","binaries","output"):
        cli.add_argument(name,type=Path)
    cli.add_argument("--approve",required=True)
    cli.add_argument("--archive",type=Path)
    cli.add_argument("--resident",action="store_true")
    cli.add_argument("--desktop-approval",action="store_true")
    args=cli.parse_args()
    try:
        out=args.output.absolute()
        build(args.base.resolve(strict=True),args.approve,args.binaries.resolve(strict=True),out,
              resident=args.resident,desktop_approval=args.desktop_approval)
        if args.archive:
            from d_capabilities import read
            archive(out,args.archive,read(out/"candidate.json")["platform"])
    except (OSError,KeyError,TypeError,ValueError) as error:
        cli.error(str(error))
