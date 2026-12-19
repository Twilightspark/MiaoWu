"""Stage an opt-in workbench with the three managed model adapters."""

import argparse
import json
from pathlib import Path
import shutil
import tempfile

from c04b_package import package_remote
from d_model_package import PROTOCOLS
from c03_package import sha

WIN7_TLS = {
    "libcrypto-1_1-x64.dll": "882c7b39886f2a73c6e4a7751e3ee7983cfebe15766c2c34a27e9255307cdf5e",
    "libssl-1_1-x64.dll": "a7178a07e81c3cf6a8a9b1f54bfb8fa273bafd6e0fcf2956a5bdb40a26ee412c",
    "msvcr100.dll": "ae3cb6c6afba9a4aa5c85f66023c35338ca579b30326dd02918f9d55259503d5",
}


def package(stage, output, platform, tls_runtime=None):
    suffix = ".exe" if platform == "windows" else ""
    runtime = stage.parent / "bin"
    if output.exists():
        raise ValueError("Use a new output directory")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as scratch_name:
        scratch = Path(scratch_name)
        payload = scratch / "payload"
        payload.mkdir()
        for protocol, (plugin, executable) in PROTOCOLS.items():
            profile = "workbench-chat-" + protocol
            product = scratch / protocol
            package_remote(stage, product, platform, profile, plugin, executable, "Online",
                           {"connection": "selected", "revision": "r1", "model": "selected"},
                           {"credentialEnv": "MW_MODEL_SECRET_WORKBENCH"}, False)
            descriptor = product / f"profile-{profile}.json"
            plan = json.loads(descriptor.read_text(encoding="utf-8"))
            for slot in ("model", "gateway"):
                plan["packages"][slot]["options"] = {}
            (payload / f"{profile}.json").write_text(json.dumps(plan, indent=2) + "\n", encoding="utf-8")
            for row in plan["packages"].values():
                name = row["manifest"]["entry"]
                shutil.copy2(product / name, payload / name)
        for name in ("mw_kernel", "mw_process_guard", "mw_workbench_preview"):
            shutil.copy2(runtime / (name + suffix), payload)
        if platform == "windows":
            for runtime_file in stage.glob("*.dll"):
                shutil.copy2(runtime_file, payload)
            shutil.copytree(stage / "platforms", payload / "platforms")
            for name, fingerprint in WIN7_TLS.items():
                choices = [stage / name, runtime / name]
                if tls_runtime:
                    choices.insert(0, tls_runtime / name)
                dll = next((path for path in choices if path.is_file() and sha(path) == fingerprint), None)
                if dll is None:
                    raise ValueError(f"Verified Win7 TLS file is required: {name}")
                shutil.copy2(dll, payload)
        payload.rename(output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("stage", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("platform", choices=["linux", "windows"])
    parser.add_argument("--tls-runtime", type=Path, help="Directory with the verified Windows TLS runtime")
    arguments = parser.parse_args()
    package(arguments.stage, arguments.output, arguments.platform, arguments.tls_runtime)
