"""Download and verify the approved C04 Qwen weight."""
import argparse
import hashlib
from pathlib import Path
import subprocess

NAME = "qwen2.5-0.5b-instruct-q4_k_m.gguf"
URL = f"https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct-GGUF/resolve/main/{NAME}"
SIZE = 491_400_032
SHA = "74a4da8c9fdbcd15bd1f6d01d621410d31c6fc00986f5eb687824e7b93d7a9db"


def verified(path):
    if path.stat().st_size != SIZE:
        return False
    with path.open("rb") as stream:
        return hashlib.file_digest(stream,"sha256").hexdigest() == SHA


def fetch(output):
    output.mkdir(parents=True,exist_ok=True)
    target = output / NAME
    candidate = output / (NAME+".part")
    if target.exists():
        if not verified(target):
            raise ValueError("Existing model has an incorrect size or SHA-256")
        return target
    if not candidate.exists() or candidate.stat().st_size != SIZE:
        subprocess.run(["curl","-fLsS","--retry","2","--continue-at","-",
                        "--output",str(candidate),URL],check=True)
    if not verified(candidate):
        raise ValueError("Downloaded model failed the size or SHA-256 check")
    candidate.replace(target)
    return target


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output",type=Path)
    print(fetch(parser.parse_args().output))
