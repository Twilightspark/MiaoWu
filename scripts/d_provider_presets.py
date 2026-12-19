"""List provider data or copy a verified route into a new connection catalog."""

import argparse
from datetime import date
from difflib import unified_diff
import json
from pathlib import Path
import re

from d_model_package import GO_ENDPOINT, credential_reference, identifier, read_catalog, require, validate_model

ROOT = Path(__file__).resolve().parents[1] / "resources/providers"
VERIFIED = "compatible-endpoint-verified"
SELECTABLE = (VERIFIED, "documented")
PRESET_FIELDS = {"format", "id", "name", "revision", "product", "source", "status", "models"}
CHAT_ROUTES = {
    "deepseek": ("api.deepseek.com", "/chat/completions"),
    "glm": ("open.bigmodel.cn", "/api/paas/v4/chat/completions"),
    "xiaomi.mimo": ("api.xiaomimimo.com", "/v1/chat/completions"),
}
DISCOVERY = ROOT.parent / "model-discovery.json"


def load(path):
    try:
        data = read_catalog(path)
        require(isinstance(data, dict) and set(data) == PRESET_FIELDS
                and type(data["format"]) is int and data["format"] == 1
                and data["id"] == path.stem and identifier(path.stem.replace(".", "-"))
                and identifier(data["revision"]), "Invalid provider data")
        require(all(isinstance(data[key], str) and data[key].strip() for key in ("name", "product", "source")),
                "Invalid provider metadata")
        require(data["status"] in (*SELECTABLE, "reference", "reference-only"), "Unknown provider status")
        require(isinstance(data["models"], dict) and bool(data["models"]) == (data["status"] in SELECTABLE),
                "Provider status and model list disagree")
        for alias, model in data["models"].items():
            require(identifier(alias), "Invalid model alias")
            url, fixture, _ = validate_model(model)
            require(not fixture and url.port in (None, 443), "Preset requires a public HTTPS product route")
            if path.stem == "opencode.go":
                require(model["endpoint"] == GO_ENDPOINT, "Invalid OpenCode Go product route")
            elif path.stem == "minimax":
                require(url.hostname == "api.minimax.cn" and url.path == "/anthropic/v1/messages"
                        and model["protocol"] == "messages", "Invalid MiniMax domestic Messages route")
            else:
                require(path.stem in CHAT_ROUTES and (url.hostname, url.path) == CHAT_ROUTES[path.stem]
                        and model["protocol"] == "chat-completions", "Invalid provider product route")
        return data
    except (ValueError, OSError) as error:
        detail = "Malformed provider JSON" if isinstance(error, (json.JSONDecodeError, UnicodeError)) else str(error)
        raise ValueError(f"{path.name}: {detail}") from error


def load_directory(directory):
    require(directory.is_dir(), "Provider directory is missing")
    providers = {path.stem: load(path) for path in sorted(directory.glob("*.json"))}
    require(providers, "Provider directory is empty")
    return providers


def load_discovery(path, providers):
    index = read_catalog(path)
    require(isinstance(index, dict) and set(index) == {"format", "providers"}
            and type(index["format"]) is int and index["format"] == 1
            and isinstance(index["providers"], dict), "Invalid model discovery catalog")
    for provider, row in index["providers"].items():
        require(provider in providers and isinstance(row, dict), "Unknown discovery provider")
        common = {"kind", "productScope", "source", "reviewedOn"}
        if row.get("kind") in ("account", "public"):
            require(set(row) == common | {"endpoint", "auth", "response", "pagination"},
                    "Invalid discovery fields")
            require(isinstance(row["endpoint"], str) and
                    re.fullmatch(r"https://[a-z0-9.-]+(?:/[a-z0-9-]+)*/models", row["endpoint"]),
                    "Invalid discovery endpoint")
            require(row["auth"] == ("bearer" if row["kind"] == "account" else "none")
                    and row["response"] == "openai-list" and row["pagination"] == "single",
                    "Unsupported discovery configuration")
        else:
            require(set(row) == common and row["kind"] in ("pending", "builtin"),
                    "Inactive discovery entry cannot define a network endpoint")
        require(isinstance(row["productScope"], str) and row["productScope"].strip()
                and isinstance(row["source"], str) and row["source"].startswith("https://")
                and isinstance(row["reviewedOn"], str), "Invalid discovery provenance")
        require(date.fromisoformat(row["reviewedOn"]).isoformat() == row["reviewedOn"],
                "Invalid review date")
    return index


def review_directory(original, candidate):
    for provider in original.keys() & candidate.keys():
        before, after = original[provider], candidate[provider]
        require(before["models"] == after["models"] or before["revision"] != after["revision"],
                f"{provider}: change the provider revision when model routes change")
    before = json.dumps(original, ensure_ascii=True, indent=2, sort_keys=True).splitlines()
    after = json.dumps(candidate, ensure_ascii=True, indent=2, sort_keys=True).splitlines()
    return "\n".join(unified_diff(before, after, fromfile="built-in", tofile="candidate", lineterm=""))


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    actions = cli.add_subparsers(dest="action", required=True)
    actions.add_parser("list")
    actions.add_parser("models", help="List only selectable provider and model aliases")
    actions.add_parser("discovery", help="Show reviewed product model-list sources without sending requests")
    review = actions.add_parser("review", help="Validate and compare a candidate provider directory")
    review.add_argument("directory", type=Path)
    copy = actions.add_parser("copy")
    copy.add_argument("provider")
    copy.add_argument("connection")
    copy.add_argument("credential_env")
    copy.add_argument("output", type=Path)
    args = cli.parse_args()
    try:
        providers = load_directory(ROOT)
        if args.action == "list":
            print(json.dumps(list(providers.values()), ensure_ascii=True, indent=2))
            return
        if args.action == "models":
            print(json.dumps([
                {"provider": preset["id"], "name": preset["name"], "revision": preset["revision"], "status": preset["status"],
                 "alias": alias, **model}
                for preset in providers.values()
                for alias, model in sorted(preset["models"].items())
            ], ensure_ascii=True, indent=2))
            return
        if args.action == "discovery":
            print(json.dumps(load_discovery(DISCOVERY, providers), ensure_ascii=True, indent=2))
            return
        if args.action == "review":
            candidate = load_directory(args.directory)
            load_discovery(DISCOVERY, candidate)
            print(review_directory(providers, candidate) or "No catalog changes")
            return
        preset = providers.get(args.provider)
        if not preset or preset["status"] not in SELECTABLE:
            raise ValueError("The preset has no selectable route available for deployment")
        if not identifier(args.connection) or not credential_reference(args.credential_env):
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
