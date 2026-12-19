"""Offline acceptance vectors for the shipped Provider catalog and legacy selection."""

import copy
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))

from d_model_package import choose
from d_provider_presets import DISCOVERY, load, load_directory, load_discovery, review_directory


ROUTES = {
    "deepseek": ("r3", "flash", "deepseek-v4-flash", "https://api.deepseek.com/chat/completions"),
    "opencode.go": ("r1", "deepseek-flash", "deepseek-v4.1-flash",
                    "https://opencode.ai/inference/go/openai/v1/chat/completions"),
    "xiaomi.mimo": ("r2", "flash", "mimo-v2.6-flash", "https://api.xiaomimimo.com/v1/chat/completions"),
}
REFERENCES = {"anthropic.messages", "kimi", "openai.responses"}
DOCUMENTED = {
    "glm": ("r2", "glm-5-4", "glm-5.4", "https://open.bigmodel.cn/api/paas/v4/chat/completions"),
    "minimax": ("r2", "m3", "MiniMax-M3", "https://api.minimax.cn/anthropic/v1/messages"),
}
CREDENTIAL = "MW_MODEL_SECRET_P01_FIXTURE"


def presets(*args):
    return subprocess.run([sys.executable, str(ROOT / "scripts/d_provider_presets.py"), *args],
                          capture_output=True, text=True)


class ProviderCatalogTest(unittest.TestCase):
    def test_inventory_and_selectable_models(self):
        inventory = presets("list")
        self.assertEqual(inventory.returncode, 0, inventory.stderr)
        rows = json.loads(inventory.stdout)
        self.assertEqual({row["id"] for row in rows}, ROUTES.keys() | DOCUMENTED.keys() | REFERENCES)
        self.assertEqual(len(rows), 8)
        self.assertTrue(all(not row["models"] for row in rows if row["id"] in REFERENCES))
        selectable = presets("models")
        self.assertEqual(selectable.returncode, 0, selectable.stderr)
        rows = json.loads(selectable.stdout)
        self.assertEqual(len(rows), 6)
        for row in rows:
            actual = (row["revision"], row["alias"], row["id"], row["endpoint"])
            if row["provider"] == "deepseek" and row["alias"] == "flash-current":
                self.assertEqual(actual, ("r3", "flash-current", "deepseek-flash", ROUTES["deepseek"][3]))
            elif row["provider"] in DOCUMENTED:
                self.assertEqual(actual, DOCUMENTED[row["provider"]])
                self.assertEqual(row["status"], "documented")
            else:
                self.assertEqual(actual, ROUTES[row["provider"]])

    def test_copied_routes_match_legacy_selection(self):
        with TemporaryDirectory() as work:
            for provider, (revision, alias, model, endpoint) in ROUTES.items():
                with self.subTest(provider=provider):
                    output = Path(work) / f"{provider}.json"
                    result = presets("copy", provider, "selected", CREDENTIAL, str(output))
                    self.assertEqual(result.returncode, 0, result.stderr)
                    route, adapter, public = choose(output, "selected", alias)
                    self.assertEqual(route, {
                        "endpoint": endpoint, "caller": "model", "scope": "personal", "revision": revision,
                        "protocol": "chat-completions", "model": model, "credentialEnv": CREDENTIAL,
                        "fixture": False, "openCodeGo": provider == "opencode.go",
                        "maxOutput": 512, "timeoutMs": 90000, "idleMs": 45000,
                    })
                    self.assertEqual(adapter, {"connection": "selected", "revision": revision, "model": model})
                    self.assertEqual(public["provider"], provider.replace(".", "-"))
                    self.assertNotIn(CREDENTIAL, json.dumps(public))
                    self.assertEqual(public, choose(output, "selected", alias)[2])

    def test_reference_copy_does_not_create_connection(self):
        with TemporaryDirectory() as work:
            for provider in sorted(REFERENCES):
                with self.subTest(provider=provider):
                    output = Path(work) / "blocked.json"
                    result = presets("copy", provider, "selected", CREDENTIAL, str(output))
                    self.assertEqual(result.returncode, 2)
                    self.assertIn("no selectable route", result.stderr)
                    self.assertFalse(output.exists())

    def test_invalid_preset_routes(self):
        changes = {
            "unknown protocol": {"protocol": "unknown"},
            "credential in URL": {"endpoint": "https://me@api.deepseek.com/chat/completions"},
            "foreign product": {"endpoint": "https://api.xiaomimimo.com/v1/chat/completions"},
            "wrong product path": {"endpoint": "https://api.deepseek.com/v1/chat/completions"},
            "remote HTTP": {"endpoint": "http://api.deepseek.com/chat/completions"},
            "loopback fixture": {"endpoint": "http://127.0.0.1:5000/chat"},
            "bad port": {"endpoint": "https://api.deepseek.com:100000/chat/completions"},
            "invalid limit": {"maxOutput": True},
            "invalid model id": {"id": "not a model"},
        }
        source = load(ROOT / "resources/providers/deepseek.json")
        with TemporaryDirectory() as work:
            path = Path(work) / "deepseek.json"
            for name, change in changes.items():
                with self.subTest(case=name):
                    preset = copy.deepcopy(source)
                    preset["models"]["flash"].update(change)
                    path.write_text(json.dumps(preset), encoding="utf-8")
                    with self.assertRaises(ValueError):
                        load(path)

    def test_duplicate_fields_and_wrong_format(self):
        source = ROOT / "resources/providers/deepseek.json"
        data = source.read_text(encoding="utf-8")
        with TemporaryDirectory() as work:
            path = Path(work) / source.name
            for invalid in (data.replace('"maxOutput": 512', '"maxOutput": 512, "maxOutput": 1'),
                            data.replace('"format": 1', '"format": true')):
                path.write_text(invalid, encoding="utf-8")
                with self.assertRaises(ValueError):
                    load(path)

    def test_go_protocol_and_product_path(self):
        source = load(ROOT / "resources/providers/opencode.go.json")
        with TemporaryDirectory() as work:
            path = Path(work) / "opencode.go.json"
            for change in ({"protocol": "responses"}, {"protocol": "messages"},
                           {"endpoint": "https://opencode.ai/zen/v1/chat/completions"}):
                with self.subTest(change=change):
                    preset = copy.deepcopy(source)
                    preset["models"]["deepseek-flash"].update(change)
                    path.write_text(json.dumps(preset), encoding="utf-8")
                    with self.assertRaises(ValueError):
                        load(path)

    def test_custom_fixture_protocols_keep_legacy_support(self):
        with TemporaryDirectory() as work:
            path = Path(work) / "custom.json"
            connection = {"provider": "fixture", "revision": "r1", "credentialEnv": "", "models": {}}
            for protocol in ("chat-completions", "responses", "messages"):
                connection["models"]["test"] = {
                    "id": "test", "protocol": protocol, "endpoint": "http://127.0.0.1:5000/sse",
                    "maxOutput": 64, "timeoutMs": 500, "idleMs": 250,
                }
                path.write_text(json.dumps({"format": 1, "connections": {"selected": connection}}), encoding="utf-8")
                self.assertTrue(choose(path, "selected", "test")[0]["fixture"])

    def test_go_and_direct_routes_keep_model_identity_isolated(self):
        with TemporaryDirectory() as work:
            path = Path(work) / "routes.json"
            base = {"id": "deepseek-flash", "maxOutput": 64, "timeoutMs": 500, "idleMs": 250,
                    "protocol": "chat-completions"}
            go = {"provider": "opencode-go", "revision": "r1", "credentialEnv": "MW_MODEL_SECRET_TEST_GO",
                  "models": {"test": {**base, "endpoint": ROUTES["opencode.go"][3]}}}
            direct = {"provider": "deepseek", "revision": "r1", "credentialEnv": "MW_MODEL_SECRET_TEST_DIRECT",
                      "models": {"test": {**base, "endpoint": ROUTES["deepseek"][3]}}}
            def save():
                path.write_text(json.dumps({"format": 1, "connections": {"go": go, "direct": direct}}), encoding="utf-8")
            save()
            go_route, _, go_public = choose(path, "go", "test")
            direct_route, _, direct_public = choose(path, "direct", "test")
            self.assertEqual(go_route["model"], direct_route["model"])
            self.assertNotEqual(go_route["credentialEnv"], direct_route["credentialEnv"])
            self.assertNotEqual(go_route["endpoint"], direct_route["endpoint"])
            self.assertNotEqual(go_public["session"], direct_public["session"])
            self.assertNotEqual(go_public["approval"], direct_public["approval"])
            self.assertTrue(go_route["openCodeGo"])
            self.assertFalse(direct_route["openCodeGo"])
            for endpoint, protocol in (
                ("https://opencode.ai/inference/openai/v1/chat/completions", "chat-completions"),
                ("https://opencode.ai/inference/go/openai/v1/responses", "responses"),
                ("https://opencode.ai/inference/go/anthropic/v1/messages", "messages"),
                ("https://opencode.ai:444/inference/go/openai/v1/chat/completions", "chat-completions"),
                ("https://opencode.ai/inference/%67o/openai/v1/chat/completions", "chat-completions"),
            ):
                with self.subTest(endpoint=endpoint):
                    go["models"]["test"].update(endpoint=endpoint, protocol=protocol)
                    save()
                    with self.assertRaises(ValueError):
                        choose(path, "go", "test")

    def test_glm_uses_domestic_general_route(self):
        with TemporaryDirectory() as work:
            path = Path(work) / "glm.json"
            result = presets("copy", "glm", "selected", CREDENTIAL, str(path))
            self.assertEqual(result.returncode, 0, result.stderr)
            route, _, _ = choose(path, "selected", "glm-5-4")
            self.assertEqual(route["endpoint"], DOCUMENTED["glm"][3])
            self.assertEqual(route["maxOutput"], 4096)
            catalog = json.loads(path.read_text(encoding="utf-8"))
            for endpoint in ("https://open.bigmodel.cn/api/coding/paas/v4/chat/completions",
                             "https://api.z.ai/api/paas/v4/chat/completions"):
                catalog["connections"]["selected"]["models"]["glm-5-4"]["endpoint"] = endpoint
                path.write_text(json.dumps(catalog), encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "domestic general API"):
                    choose(path, "selected", "glm-5-4")

    def test_minimax_uses_domestic_messages(self):
        with TemporaryDirectory() as work:
            path = Path(work) / "minimax.json"
            result = presets("copy", "minimax", "selected", CREDENTIAL, str(path))
            self.assertEqual(result.returncode, 0, result.stderr)
            route, _, _ = choose(path, "selected", "m3")
            self.assertEqual(route["endpoint"], DOCUMENTED["minimax"][3])
            self.assertEqual(route["protocol"], "messages")
            catalog = json.loads(path.read_text(encoding="utf-8"))
            for endpoint in ("https://api.minimax.io/anthropic/v1/messages",
                             "https://api.minimax.cn/anthropic/anthropic/v1/messages"):
                catalog["connections"]["selected"]["models"]["m3"]["endpoint"] = endpoint
                path.write_text(json.dumps(catalog), encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "domestic Messages API"):
                    choose(path, "selected", "m3")

    def test_kimi_preserved_history_scope(self):
        with TemporaryDirectory() as work:
            path = Path(work) / "kimi-custom.json"
            model = {"id": "kimi-k3.1-pro", "protocol": "chat-completions",
                     "endpoint": "https://api.moonshot.cn/v1/chat/completions",
                     "maxOutput": 512, "timeoutMs": 90000, "idleMs": 45000}
            connection = {"provider": "kimi", "revision": "r2", "credentialEnv": CREDENTIAL,
                          "models": {"text": model}}
            def save():
                path.write_text(json.dumps({"format": 1, "connections": {"selected": connection}}), encoding="utf-8")
            save()
            with self.assertRaisesRegex(ValueError, "preserved reasoning history"):
                choose(path, "selected", "text")
            model["id"] = "kimi-k2.6"
            save()
            self.assertEqual(choose(path, "selected", "text")[0]["model"], "kimi-k2.6")
            model["endpoint"] = "https://api.kimi.com/coding/v1/chat/completions"
            save()
            with self.assertRaisesRegex(ValueError, "domestic Open Platform Chat API"):
                choose(path, "selected", "text")

    def test_discovery_independent_of_chat_routes(self):
        result = presets("discovery")
        self.assertEqual(result.returncode, 0, result.stderr)
        sources = json.loads(result.stdout)["providers"]
        self.assertEqual({key: row.get("endpoint") for key, row in sources.items()}, {
            "deepseek": "https://api.deepseek.com/models",
            "glm": None,
            "kimi": "https://api.moonshot.cn/v1/models",
            "minimax": "https://api.minimax.cn/v1/models",
            "opencode.go": "https://opencode.ai/inference/go/v1/models",
            "xiaomi.mimo": "https://api.xiaomimimo.com/v1/models",
        })
        self.assertEqual(sources["glm"]["kind"], "pending")
        self.assertFalse(load(ROOT / "resources/providers/kimi.json")["models"])
        self.assertEqual(sources["kimi"]["auth"], "bearer")

    def test_pending_and_public_catalog_credentials(self):
        providers = load_directory(ROOT / "resources/providers")
        index = load_discovery(DISCOVERY, providers)
        with TemporaryDirectory() as work:
            path = Path(work) / "discovery.json"
            index["providers"]["glm"]["endpoint"] = "https://open.bigmodel.cn/api/paas/v4/models"
            path.write_text(json.dumps(index), encoding="utf-8")
            with self.assertRaises(ValueError):
                load_discovery(path, providers)
            del index["providers"]["glm"]["endpoint"]
            index["providers"]["opencode.go"]["kind"] = "public"
            path.write_text(json.dumps(index), encoding="utf-8")
            with self.assertRaises(ValueError):
                load_discovery(path, providers)
            index["providers"]["opencode.go"]["auth"] = "none"
            path.write_text(json.dumps(index), encoding="utf-8")
            self.assertEqual(load_discovery(path, providers), index)

    def test_review_requires_revision_for_changed_routes(self):
        providers = load_directory(ROOT / "resources/providers")
        result = presets("review", str(ROOT / "resources/providers"))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.strip(), "No catalog changes")
        candidate = copy.deepcopy(providers)
        candidate["deepseek"]["models"]["flash"]["maxOutput"] = 256
        with self.assertRaisesRegex(ValueError, "change the provider revision"):
            review_directory(providers, candidate)
        candidate["deepseek"]["revision"] = "r4"
        diff = review_directory(providers, candidate)
        self.assertTrue(any(line.startswith("-") and '"maxOutput": 512' in line for line in diff.splitlines()))
        self.assertTrue(any(line.startswith("+") and '"maxOutput": 256' in line for line in diff.splitlines()))


if __name__ == "__main__":
    unittest.main(verbosity=2)
