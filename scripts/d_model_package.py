"""Review and assemble one explicitly selected model connection for maintenance restart."""

import argparse
import hashlib
import json
from pathlib import Path
import re
import tempfile
from urllib.parse import unquote, urlsplit
from uuid import uuid4

from c04b_package import package_remote
from c05_package import manifest, sha

PROTOCOLS = {
    "chat-completions": ("model.openai.chat", "mw_model_openai_chat"),
    "responses": ("model.openai.responses", "mw_model_openai_responses"),
    "messages": ("model.anthropic.messages", "mw_model_anthropic_messages"),
}
GO_ENDPOINT = "https://opencode.ai/inference/go/openai/v1/chat/completions"
GO_PATH = urlsplit(GO_ENDPOINT).path
MODEL_FIELDS = {"id", "protocol", "endpoint", "maxOutput", "timeoutMs", "idleMs"}


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate field in connection catalog")
        result[key] = value
    return result


def require(condition, message):
    if not condition:
        raise ValueError(message)


def identifier(value):
    return isinstance(value, str) and re.fullmatch(r"[A-Za-z][A-Za-z0-9_-]{0,63}", value)


def read_catalog(path):
    with path.open("rb") as stream:
        data = stream.read(65537)
    require(len(data) <= 65536, "Catalog exceeds 64 KiB")
    return json.loads(data, object_pairs_hook=unique_object)


def credential_reference(value):
    return isinstance(value, str) and re.fullmatch(r"MW_MODEL_SECRET_[A-Z0-9_]{1,64}", value)


def validate_model(model):
    require(isinstance(model, dict) and set(model) == MODEL_FIELDS,
            "Invalid or missing model configuration")
    endpoint, protocol, remote_model = (model[k] for k in ("endpoint", "protocol", "id"))
    require(isinstance(protocol, str) and protocol in PROTOCOLS, "Unsupported model protocol")
    require(isinstance(remote_model, str) and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}", remote_model),
            "Invalid request model ID")
    require(isinstance(endpoint, str) and endpoint.isascii()
            and not re.search(r"[\x00-\x20\x7f\\@?#]", endpoint), "Invalid request URL")
    url = urlsplit(endpoint)
    port = url.port
    fixture = url.scheme == "http"
    require(bool(url.path) and (port is None or port > 0), "Invalid request path or port")
    if fixture:
        require(port is not None and url.netloc == f"127.0.0.1:{port}",
                "HTTP is restricted to explicit loopback fixtures")
    else:
        require(url.scheme == "https" and url.hostname and
                re.fullmatch(r"[A-Za-z0-9.-]+(?::[0-9]+)?", url.netloc),
                "Remote endpoint must use HTTPS")
    require(type(model["maxOutput"]) is int and 1 <= model["maxOutput"] <= 8192
            and type(model["timeoutMs"]) is int and 50 <= model["timeoutMs"] <= 180000
            and type(model["idleMs"]) is int and 25 <= model["idleMs"] <= min(60000, model["timeoutMs"]),
            "Invalid output or timeout limit")
    path = unquote(url.path)
    go_namespace = url.hostname == "opencode.ai" and (path == "/inference/go" or path.startswith("/inference/go/"))
    go = (go_namespace and url.scheme == "https" and port in (None, 443)
          and url.path == GO_PATH and protocol == "chat-completions")
    require(not go_namespace or go, "OpenCode Go requires its verified Chat Completions route")
    return url, fixture, go


def choose(catalog, connection_id, model_id):
    require(identifier(connection_id) and identifier(model_id), "Invalid connection or model alias")
    index = read_catalog(catalog)
    require(isinstance(index, dict) and set(index) == {"format", "connections"}
            and type(index["format"]) is int and index["format"] == 1
            and isinstance(index["connections"], dict), "Invalid connection catalog")
    connection = index["connections"].get(connection_id)
    require(isinstance(connection, dict)
            and set(connection) == {"provider", "revision", "credentialEnv", "models"},
            "Invalid or missing connection")
    provider, revision, credential = (connection[k] for k in ("provider", "revision", "credentialEnv"))
    require(identifier(provider) and identifier(revision) and isinstance(credential, str),
            "Invalid provider or revision")
    require(isinstance(connection["models"], dict), "Invalid model list")
    model = connection["models"].get(model_id)
    url, fixture, go = validate_model(model)
    require(provider.lower() != "opencode-go" or go, "Go preset cannot target another product")
    if provider.lower() == "glm":
        require(not fixture and url.hostname == "open.bigmodel.cn" and url.port in (None, 443)
                and url.path == "/api/paas/v4/chat/completions" and model["protocol"] == "chat-completions",
                "GLM preset requires the domestic general API")
    if provider.lower() == "minimax":
        require(not fixture and url.hostname == "api.minimax.cn" and url.port in (None, 443)
                and url.path == "/anthropic/v1/messages" and model["protocol"] == "messages",
                "MiniMax preset requires the domestic Messages API")
    if provider.lower() == "kimi":
        require(not fixture and url.hostname == "api.moonshot.cn" and url.port in (None, 443)
                and url.path == "/v1/chat/completions" and model["protocol"] == "chat-completions",
                "Kimi preset requires the domestic Open Platform Chat API")
    if url.hostname in ("api.moonshot.cn", "api.moonshot.ai") and url.path == "/v1/chat/completions":
        require(not model["id"].startswith(("kimi-k3", "kimi-k2.7-code")),
                "This Kimi model requires preserved reasoning history")
    if fixture:
        require(not credential, "HTTP fixtures must not have credentials")
    else:
        require(credential_reference(credential), "Configure an environment variable reference for the credential")
    endpoint, protocol, remote_model = (model[k] for k in ("endpoint", "protocol", "id"))

    identity = [connection_id, provider, revision, credential, model_id, model]
    fingerprint = hashlib.sha256(json.dumps(identity, sort_keys=True).encode("ascii")).hexdigest()
    session = "remote-" + fingerprint[:32]
    route = {"endpoint": endpoint, "caller": "model", "scope": "personal", "revision": revision,
             "protocol": protocol, "model": remote_model, "credentialEnv": credential, "fixture": fixture,
             "openCodeGo": go, **{key: model[key] for key in ("maxOutput", "timeoutMs", "idleMs")}}
    adapter = {"connection": connection_id, "revision": revision, "model": remote_model}
    history = "Only this connection revision's separate session history and current input"
    public = {"provider": provider, "connection": connection_id, "model": remote_model,
              "protocol": protocol, "endpoint": endpoint, "session": session, "history": history,
              "approval": fingerprint}
    return route, adapter, public


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("catalog", type=Path)
    cli.add_argument("connection")
    cli.add_argument("model")
    cli.add_argument("--stage", type=Path)
    cli.add_argument("--output", type=Path)
    cli.add_argument("--platform", choices=("windows", "linux"))
    cli.add_argument("--approve", help="Fingerprint displayed when reviewing the selection")
    cli.add_argument("--check", action="store_true", help="Assemble an isolated smoke profile")
    args = cli.parse_args()
    try:
        route, adapter, public = choose(args.catalog, args.connection, args.model)
        if args.output is None:
            print(json.dumps(public, indent=2))
            return
        require(args.stage and args.platform, "Output requires stage and platform")
        require(args.approve == public["approval"], "Review and approve this exact selection before deployment")
        output = args.output.absolute()
        if output.exists() or output.is_symlink():
            raise ValueError("Select a new output directory")
        plugin, executable = PROTOCOLS[route["protocol"]]
        if route["openCodeGo"]:
            adapter["goSession"] = "mw-" + uuid4().hex
        with tempfile.TemporaryDirectory(prefix=".d-model-", dir=output.parent) as work:
            candidate = Path(work) / "candidate"
            package_remote(args.stage.resolve(), candidate, args.platform, "d-model", plugin, executable,
                           args.model, adapter, route, args.check, session=public["session"])
            config = candidate / "profile-d-model.json"
            manifest(candidate, args.platform, "custom-model", json.loads(config.read_bytes()),
                     {"d-model": sha(config)}, local_model=False)
            # Do not overwrite the active deployment. Each selection is built independently.
            candidate.rename(output)
    except (ValueError, OSError) as error:
        cli.error(str(error) if not isinstance(error, json.JSONDecodeError) else "Malformed connection JSON")


if __name__ == "__main__":
    main()
