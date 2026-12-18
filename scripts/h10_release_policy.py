"""Validate the frozen maintenance-only wire policy for an approved composition."""
import argparse
import json
from pathlib import Path

from d_capabilities import verified


def validate(profile):
    if any(key in profile for key in ("handover","slotSwap","slot-swap","swap")):
        raise ValueError("Online changes are absent from the release contract")
    if profile["lock"]["format"]!=2:
        raise ValueError("Only a manifest v2 MW/2 profile is supported")
    for identifier, package in profile["packages"].items():
        manifest=package["manifest"]
        if manifest["manifest"]!=2 or manifest["wire"]!=[2]:
            raise ValueError(f"Mixed wire declaration in {identifier}")
        if set(manifest["features"])-{"events","stream"}:
            raise ValueError(f"Unreleased wire feature in {identifier}")
        for spec in manifest["needs"].values():
            if set(spec["features"])-{"events","stream"}:
                raise ValueError(f"Unreleased wire dependency in {identifier}")


def main():
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("runtime",type=Path)
    cli.add_argument("profile")
    cli.add_argument("--approve",required=True)
    args=cli.parse_args()
    try:
        summary,descriptor,pin=verified(args.runtime.resolve(strict=True),args.approve,args.profile)
        if summary["wire"]!="MW/2":
            raise ValueError("Only the frozen MW/2 release is permitted")
        validate(descriptor)
        print(json.dumps({"profile":args.profile,"profileSha256":pin,"wire":"MW/2","manifest":2,
                          "maintenance":"stopped","slots":sorted(descriptor["lock"]["slots"])},sort_keys=True))
    except (OSError,ValueError,KeyError,TypeError) as error:
        cli.error(str(error))


if __name__=="__main__":
    main()
