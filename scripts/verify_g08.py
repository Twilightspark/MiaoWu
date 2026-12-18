"""Test the source and report proof boundaries without running a rejected candidate."""
import argparse
import json
from pathlib import Path
import shutil
import tempfile

from g08_verify_extension import authentic_runner_report, canonical, inspect_candidate, sha


def refused(call, expected):
    try:
        call()
    except ValueError as error:
        if expected not in str(error):
            raise
        print("PASS refused", expected)
    else:
        raise ValueError(f"Expected refusal: {expected}")


def reseal(root, name, data):
    path = root / name
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    receipt_file = root / "candidate-receipt.json"
    receipt = json.loads(receipt_file.read_bytes())
    receipt["files"][name] = {"sha256": sha(data), "bytes": len(data)}
    receipt.pop("candidateSha256")
    fingerprint = sha(canonical(receipt))
    receipt["candidateSha256"] = fingerprint
    receipt_file.write_bytes(canonical(receipt))
    return fingerprint


def audit(candidate, approval, bundle, sdk_pin, verified, scratch):
    inspect_candidate(candidate, approval, bundle, sdk_pin)
    with tempfile.TemporaryDirectory(prefix="g08-negative-", dir=scratch) as folder:
        root = Path(folder)
        for test, name, mutate, error in (
            ("hook", "CMakeLists.txt", lambda raw: raw+b'\nmessage(FATAL_ERROR "Unapproved fixture hook")\n',
             "Unapproved build hook"),
            ("compiler-input", "main.cpp", lambda raw: raw+b"\n// unreviewed input\n", "Code changes exceed"),
            ("permissions", "plugin.json", lambda raw: canonical({**json.loads(raw), "publish":["system.unapproved"]}),
             "Manifest requests"),
            ("path", "contributions.json",
             lambda raw: raw.replace(b'"target":"guide.txt"', b'"target":"../guide.txt"'),
             "unapproved file"),
        ):
            variant = root/test
            shutil.copytree(candidate, variant)
            pin = reseal(variant, name, mutate((variant/name).read_bytes()))
            refused(lambda: inspect_candidate(variant, pin, bundle, sdk_pin), error)
        extra = root/"extra"
        shutil.copytree(candidate, extra)
        (extra/"extra.cpp").write_text("// Not in the approved build plan\n", encoding="ascii")
        refused(lambda: inspect_candidate(extra, approval, bundle, sdk_pin), "unlisted candidate file")

        manifest = json.loads((verified/"verified-extension.json").read_bytes())
        raw = (verified/"runner-report.json").read_bytes()
        receipt = json.loads(raw)
        target = root/receipt["jobId"]
        target.mkdir()
        (target/"runner-report.json").write_bytes(raw)
        result = {**receipt, "reportSha256": manifest["runnerReportSha256"]}
        authentic_runner_report(root, result, manifest["inputFiles"])
        forged = {**result, "phases": [{**result["phases"][0], "exit": 5}, *result["phases"][1:]]}
        refused(lambda: authentic_runner_report(root, forged, manifest["inputFiles"]), "Forged or changed")
        replaced = {**manifest["inputFiles"], "extension/main.cpp": "0"*64}
        refused(lambda: authentic_runner_report(root, result, replaced), "different source snapshot")
    print("PASS approved build report, source pins and seven refusals")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("candidate", "bundle", "verified", "scratch"):
        parser.add_argument(name, type=Path)
    parser.add_argument("--approve", required=True)
    parser.add_argument("--sdk-pin", required=True)
    args = parser.parse_args()
    audit(args.candidate.resolve(strict=True), args.approve, args.bundle.resolve(strict=True), args.sdk_pin,
          args.verified.resolve(strict=True), args.scratch.resolve(strict=True))


if __name__ == "__main__":
    main()
