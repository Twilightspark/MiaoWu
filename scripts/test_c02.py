"""Run the two C02 fixture profiles and check rejection paths."""
import json
import os
import subprocess
import sys
import time
from pathlib import Path

root = Path(sys.argv[1]).resolve()
digests = json.loads((root / "profiles.json").read_text())
windows = os.name == "nt"
suffix = ".exe" if windows else ""
environment = dict(os.environ, QT_QPA_PLATFORM="windows" if windows else "xcb",
                   LOCALAPPDATA=str(root / "data"), XDG_DATA_HOME=str(root / "data"))


def command(name, fingerprint=None, mode="--check-profile"):
    return [root / ("MiaoWu" + suffix), mode, name, fingerprint or digests[name]]


def verify(name, status, fingerprint=None, mode="--check-profile"):
    result = subprocess.run(command(name, fingerprint, mode), env=environment,
                            capture_output=True, text=True, timeout=45)
    print(name, result.returncode, result.stdout, result.stderr, flush=True)
    assert result.returncode == status
    if status == 0:
        assert "activated epoch 2" in result.stdout and "stopped residual=0" in result.stdout
    return result


if __name__ == "__main__":
    output = root / "first.out"
    with output.open("w+") as log, subprocess.Popen(command("check-echo"), env=environment,
                                                    stdout=log, stderr=subprocess.STDOUT) as first:
        end = time.monotonic() + 25
        while time.monotonic() < end and first.poll() is None:
            if "activated epoch 1" in output.read_text():
                break
            time.sleep(0.02)
        else:
            raise AssertionError(output.read_text())
        assert "Profile already running" in verify("check-echo", 3).stderr
        assert first.wait(40) == 0
    print(output.read_text(), flush=True)
    assert "activated epoch 2" in output.read_text() and "stopped residual=0" in output.read_text()
    verify("check-desktop", 0)
    verify("bad-config", 3)
    verify("missing-package", 3)
    verify("check-echo", 3, "0" * 64)
    verify("check-echo", 3, mode="--profile")
