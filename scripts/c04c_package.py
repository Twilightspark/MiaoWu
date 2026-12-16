"""Assemble a separately approved OpenAI Responses desktop profile."""
import argparse
from pathlib import Path

from c04b_package import package_remote


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("stage", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("platform", choices=("windows", "linux"))
    target = cli.add_mutually_exclusive_group(required=True)
    target.add_argument("--fixture-port", type=int, metavar="PORT")
    target.add_argument("--openai-model", metavar="MODEL")
    cli.add_argument("--check", action="store_true")
    args = cli.parse_args()
    fixture = args.fixture_port is not None
    if fixture and not 1 <= args.fixture_port <= 65535:
        cli.error("--fixture-port must be between 1 and 65535")
    model = "fixture-model" if fixture else args.openai_model
    if not model or len(model) > 128:
        cli.error("--openai-model must contain between 1 and 128 characters")

    adapter = {"connection": "approved", "revision": "r1", "model": model}
    route = {
        "endpoint": (f"http://127.0.0.1:{args.fixture_port}/v1/responses" if fixture
                     else "https://api.openai.com/v1/responses"),
        "caller": "model", "scope": "personal", "revision": "r1", "protocol": "responses",
        "model": model, "credentialEnv": "" if fixture else "MW_MODEL_SECRET_OPENAI",
        "fixture": fixture, "openCodeGo": False,
        "maxOutput": 64 if fixture else 512, "timeoutMs": 90000, "idleMs": 45000,
    }
    package_remote(args.stage, args.output, args.platform,
                   "c04c-fixture" if fixture else "c04c-openai", "model.openai.responses",
                   "mw_model_openai_responses", "OpenAI-Responses", adapter, route, args.check)


if __name__ == "__main__":
    main()
