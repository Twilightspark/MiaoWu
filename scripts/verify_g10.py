"""Check skill selection and normal versus optional isolated startup profiles."""
import argparse
import json
from pathlib import Path
import shutil

from g08_verify_extension import canonical, sha, strict_json
from g10_kit import identity, installed, publish, route


def main():
    p=argparse.ArgumentParser(description=__doc__)
    for name in ("runtime","sdk","output"):
        p.add_argument(name,type=Path)
    p.add_argument("--sdk-pin",required=True)
    p.add_argument("--installed",type=Path)
    p.add_argument("--learning-profile",default="f20-joint")
    args=p.parse_args()
    base=args.runtime.resolve(strict=True)
    sdk=args.sdk.resolve(strict=True)
    output=args.output.absolute()
    output.mkdir()
    pin=sha((base/"candidate.json").read_bytes())
    platform,core,plain=identity(base,pin,"f20-chat")
    _,_,opt=identity(base,pin,args.learning_profile)
    assert set(plain["packages"])=={"desktop","bus","store","agent","chat","model"}
    assert "experience" not in plain["lock"]["slots"] and "experience" in opt["lock"]["slots"]
    for descriptor in (plain,opt):
        assert not any(slot["plugin"].startswith(("dev.","work.dev.")) for slot in descriptor["lock"]["slots"].values())
    print("normal and optional learning composition check PASS",flush=True)

    use, developer=output/"usage",output/"developer"
    usage=publish(use,platform,core,"usage",None,None)["kitSha256"]
    release=publish(developer,platform,core,"developer",sdk,args.sdk_pin)["kitSha256"]
    assert installed(use,usage,platform,core,"usage")["sdkSha256"] is None
    assert installed(developer,release,platform,core,"developer")["sdkSha256"]==args.sdk_pin
    before=(use/"guide.txt").read_bytes()
    try:
        installed(developer,release,platform,"a"*64,"developer")
    except ValueError:
        print("version mismatch disables developer kit PASS",flush=True)
    else:
        raise AssertionError("wrong core accepted")
    for action, expected in (("explain","explain"),("preview","unavailable"),("develop","approvalRequired")):
        assert route({"action":action,"selection":"model"},plain,False)==(expected,None)

    if args.installed:
        root=args.installed.resolve(strict=True)
        active_pin=sha((root/"candidate.json").read_bytes())
        p2,core2,active=identity(root,active_pin,"extension")
        assert (p2,core2)==(platform,core)
        scope=active["lock"]["slots"]["desktop"]["scope"]
        ref={"projectId":scope,"resourceId":"r-"+"a"*32,"revision":"a"*32,"binding":"a"*32}
        assert route({"action":"preview","selection":"user"},active,True)==("selectResource",None)
        for selection in ("user","model"):
            assert route({"action":"preview","selection":selection,"resource":ref},active,True)==("verifyApprovedResource",ref)
        ref["projectId"]="p-"+"b"*32
        assert route({"action":"preview","selection":"user","resource":ref},active,True)==("denied",None)
        print("installed selection, absent target and foreign project PASS",flush=True)
    shutil.move(developer,output/"removed-developer")
    try:
        installed(developer,release,platform,core,"developer")
    except OSError:
        assert installed(use,usage,platform,core,"usage")
        assert (use/"guide.txt").read_bytes()==before
    else:
        raise AssertionError("development guide remained available")
    print(f"independent usage {usage}, developer {release}, removal PASS",flush=True)


if __name__=="__main__":
    main()
