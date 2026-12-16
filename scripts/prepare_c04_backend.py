"""Verify and prepare the fixed llama.cpp b4514 static CPU source."""
import argparse
import hashlib
from pathlib import Path
import tarfile

SHA = "c7739973083314cd1e9528f34f75bab493120c2f001f9f8f8f2d7bc32537ddb2"


def prepare(archive, destination):
    with archive.open("rb") as stream:
        if hashlib.file_digest(stream,"sha256").hexdigest() != SHA:
            raise ValueError("Unapproved llama.cpp archive")
    destination.mkdir(parents=True,exist_ok=False)
    with tarfile.open(archive,"r:gz") as source:
        source.extractall(destination,filter="data")
    root = destination / "llama.cpp-b4514"
    registry = root / "ggml/src/ggml-backend-reg.cpp"
    source = registry.read_text(encoding="utf8").replace("#include <filesystem>\n","")
    source = source[:source.index("// Dynamic loading\n")] + """// MiaoWu packages only a static CPU backend.
ggml_backend_reg_t ggml_backend_load(const char *) { return nullptr; }
void ggml_backend_unload(ggml_backend_reg_t) {}
void ggml_backend_load_all() {}
void ggml_backend_load_all_from_path(const char *) {}
"""
    registry.write_bytes(source.encode("utf8"))
    return root


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive",type=Path)
    parser.add_argument("destination",type=Path)
    args = parser.parse_args()
    print(prepare(args.archive,args.destination))
