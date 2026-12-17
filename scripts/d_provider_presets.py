"""List provider data or copy a verified route into a new connection catalog."""

import argparse
import json
from pathlib import Path
import re

from d_model_package import identifier, unique_object

ROOT = Path(__file__).resolve().parents[1] / "resources/providers"


def load(path):
    data = json.loads(path.read_bytes(), object_pairs_hook=unique_object)
    if (set(data) != {"format", "id", "name", "revision", "product", "source", "status", "models"}
            or data["format"] != 1 or data["id"] != path.stem):
        raise ValueError("Invalid provider data")
    return data


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    actions = cli.add_subparsers(dest="action", required=True)
    actions.add_parser("list")
    copy = actions.add_parser("copy")
    copy.add_argument("provider")
    copy.add_argument("connection")
    copy.add_argument("credential_env")
    copy.add_argument("output", type=Path)
    args = cli.parse_args()
    try:
        providers = {path.stem: load(path) for path in sorted(ROOT.glob("*.json"))}
        if args.action == "list":
            print(json.dumps(list(providers.values()), ensure_ascii=True, indent=2))
            return
        preset = providers.get(args.provider)
        if not preset or preset["status"] != "compatible-endpoint-verified" or not preset["models"]:
            raise ValueError("The preset has no verified route available for deployment")
        if not identifier(args.connection) or not re.fullmatch(r"MW_MODEL_SECRET_[A-Z0-9_]{1,64}", args.credential_env):
            raise ValueError("Invalid connection alias or credential environment reference")
        connection = {"provider": preset["id"].replace(".", "-"), "revision": preset["revision"],
                      "credentialEnv": args.credential_env, "models": preset["models"]}
        with args.output.open("x", encoding="utf-8", newline="\n") as file:
            json.dump({"format": 1, "connections": {args.connection: connection}}, file, indent=2)
            file.write("\n")
    except (ValueError, OSError) as error:
        cli.error(str(error))


if __name__ == "__main__":
    main()
