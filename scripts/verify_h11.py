"""Verify candidate admission failures before a portable release can be changed."""
import argparse
from copy import deepcopy
import json
from pathlib import Path
import shutil
import subprocess

from h11_release import encode, facts, matrix, plan, sha


def rejects(name,operation):
    try:
        operation()
    except (ValueError,OSError,KeyError,subprocess.SubprocessError) as error:
        print(f"{name}: {error}")
    else:
        raise AssertionError(f"{name} accepted")


def main():
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("base",type=Path)
    cli.add_argument("update",type=Path)
    cli.add_argument("output",type=Path)
    cli.add_argument("--openssl",type=Path)
    args=cli.parse_args()
    base,new=(p.resolve(strict=True) for p in (args.base,args.update))
    out=args.output.absolute()
    out.mkdir()
    env=facts()
    base_pin=sha((base/"candidate.json").read_bytes())
    current=sha((new/"candidate.json").read_bytes())
    grants=["local-resource-read"]
    rows=[{"id":id,"state":"tested","environment":env,"catalogSha256":pin,
           "profile":"headless","grants":grants,"evidence":[evidence]}
          for id,pin,evidence in (("baseline",base_pin,"H06"),("resident",current,"H07"))]
    if env["platform"]=="windows" and env["release"]!="6.1.7601":
        rows.extend([{
            **row,"id":"win7-"+row["id"],"environment":{**env,"release":"6.1.7601","servicePack":1}
        } for row in rows[:2]])
    catalog={"format":1,"policy":"stopped-maintenance","rows":rows}
    manifest=out/"compatibility.json"
    manifest.write_bytes(encode(catalog))
    pin=sha(manifest.read_bytes())
    approved=matrix(manifest,pin)
    assert plan(approved,base,base_pin,"headless","baseline",env,grants)["previous"] is None
    migration=plan(approved,new,current,"headless","resident",env,grants,base,base_pin,"headless")
    assert any(change["slot"]=="headless" for change in migration["changes"])
    assert migration["previous"]["catalogSha256"]==base_pin
    (out/"upgrade-plan.json").write_bytes(encode(migration))
    if env["platform"]=="windows":
        legacy={**env,"release":"6.1.7601","servicePack":1}
        assert plan(approved,new,current,"headless","win7-resident",legacy,grants)["environment"]==legacy
    rejects("wrong architecture",lambda:plan(approved,new,current,"headless","resident",{**env,"architecture":"arm64"},grants))
    rejects("wrong operating system",lambda:plan(approved,new,current,"headless","resident",{**env,"release":"10.0.19045"},grants))
    rejects("missing authorization",lambda:plan(approved,new,current,"headless","resident",env,[]))
    rejects("wrong catalog approval",lambda:plan(approved,new,"a"*64,"headless","resident",env,grants))
    revoked=deepcopy(approved)
    revoked["rows"][1]["state"]="revoked"
    rejects("revoked row",lambda:plan(revoked,new,current,"headless","resident",env,grants))
    copied=out/"missing-runtime"
    shutil.copytree(new,copied)
    name="Qt5Core.dll" if env["platform"]=="windows" else "mw_system_bus"
    (copied/name).unlink()
    rejects("missing native runtime",lambda:plan(approved,copied,current,"headless","resident",env,grants))
    changed=out/"changed-package"
    shutil.copytree(new,changed)
    file=changed/"profile-headless.json"
    file.write_bytes(file.read_bytes()+b" ")
    rejects("changed profile bytes",lambda:plan(approved,changed,current,"headless","resident",env,grants))
    rejects("incorrect trusted matrix",lambda:matrix(manifest,"1"*64))
    if args.openssl:
        key=out/"fixture-private.pem"
        public=out/"fixture-public.pem"
        signature=out/"compatibility.sig"
        def ssl(*parameters):
            subprocess.run([args.openssl,*parameters],check=True,capture_output=True,timeout=10)
        try:
            ssl("genpkey","-algorithm","Ed25519","-out",key)
            ssl("pkey","-in",key,"-pubout","-out",public)
            ssl("pkeyutl","-sign","-inkey",key,"-rawin","-in",manifest,"-out",signature)
            issuer=sha(public.read_bytes())
            assert matrix(manifest,pin,signature,public,issuer,args.openssl)==approved
            rejects("wrong release issuer",lambda:matrix(manifest,pin,signature,public,"f"*64,args.openssl))
            wrong=out/"incorrect.sig"
            wrong.write_bytes(b"\x00"*64)
            rejects("invalid detached signature",lambda:matrix(manifest,pin,wrong,public,issuer,args.openssl))
        finally:
            if key.exists():
                key.unlink()
    print(json.dumps({"result":"passed","environment":env,"matrixSha256":pin,
                      "testedRows":[item["id"] for item in rows],"nativeLaunchesDuringPreflight":0},sort_keys=True))


if __name__=="__main__":
    main()
