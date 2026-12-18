"""Publish the first-party offline SDK source bound to an approved runtime catalog."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import stat
import tempfile

from c05_package import archive, write_json
from d_capabilities import checked_path

ROOT_FILES = {"CMakeLists.txt", "LICENSE", "README.md"}
ASSETS = {"MiaoWu.ico", "MiaoWu.png", "brand.qrc", "windows.rc"}
PLATFORM_SOURCES = {"src/platform/random_token.h", "src/platform/linux/random_token.cpp",
                    "src/platform/win/random_token.cpp"}
SOURCE_EXTENSIONS = {".cpp", ".h", ".inc", ".in", ".txt", ".qrc", ".cmake", ".md", ".json", ".jsonl"}
SCRIPT_EXTENSIONS = {".py", ".ps1", ".cmd", ".sh", ".txt", ".json", ".cpp"}
REQUIRED = ROOT_FILES | PLATFORM_SOURCES | {
    "src/sdk/plugin_host.h", "src/protocol/envelope.cpp", "src/kernel/profile.cpp",
    "src/plugins/system/bus/bus_host.cpp", "src/plugins/demo/echo/main.cpp",
    "src/app/launcher.cpp", "assets/brand.qrc", "assets/MiaoWu.ico",
    "docs/contracts/directions.json", "docs/schemas/frame.schema.json",
    "scripts/build.sh", "scripts/build.ps1", "resources/skills/skill-miaowu-extension.txt",
}
PATH = re.compile(r"[A-Za-z0-9_-][A-Za-z0-9_.-]*(?:/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*")
RELEASE = re.compile(r"[a-z][a-z0-9-]{0,47}")
DIGEST = re.compile(r"[0-9a-f]{64}")
SENSITIVE_NAME = re.compile(r"(?:^|[./_-])(?:secrets?|credentials?|passwords?|tokens?|private-key)(?:$|[./_-])", re.I)
SECRET = re.compile(
    rb"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----"
    rb"|(?:sk-(?:proj-|ant-|live-)?[A-Za-z0-9_-]{24,}|gh[pousr]_[A-Za-z0-9]{30,})"
    rb"|(?i:api[_-]?key|api[_-]?token|access[_-]?token|secret[_-]?key)\s*[:=]\s*[\"'][A-Za-z0-9_./+=-]{20,}[\"']"
)
ALLOWED_PROTOCOL_DOCS = {"contracts", "schemas", "examples"}
LIMIT = 8 * 1024 * 1024


def sha(data):
    return hashlib.sha256(data).hexdigest()


def clean_relative(name):
    return bool(PATH.fullmatch(name)) and all(not part.endswith(".") and part not in {".", ".."}
                                             for part in name.split("/"))


def content_allowed(relative):
    name = relative.as_posix()
    if not clean_relative(name) or (SENSITIVE_NAME.search(name) and name not in PLATFORM_SOURCES):
        return False
    if len(relative.parts) == 1:
        return name in ROOT_FILES
    root, component = relative.parts[:2]
    if root == "assets":
        return len(relative.parts) == 2 and component in ASSETS
    if root == "docs":
        return relative.suffix in SOURCE_EXTENSIONS and (
            component in ALLOWED_PROTOCOL_DOCS or
            (len(relative.parts) == 2 and (re.fullmatch(r"[0-9]{2}-[a-z0-9-]+\.md", component) or component == "README.md"))
        )
    if root == "scripts":
        return len(relative.parts) == 2 and relative.suffix in SCRIPT_EXTENSIONS
    if root == "resources":
        if component == "templates":
            return len(relative.parts) == 5 and relative.parts[2:4] == ("mwtable", "v1") and \
                relative.name in {"CMakeLists.txt", "main.cpp", "README.md", "guide.txt", "contract.json", "sample.mwtable"}
        return component in {"skills", "providers"} and relative.suffix in {".txt", ".json"}
    return root in {"src", "tests", "cmake"} and relative.suffix in SOURCE_EXTENSIONS


def is_link(path, info):
    return path.is_symlink() or bool(getattr(info, "st_file_attributes", 0) & 0x400)


def file_identity(info):
    return (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns, info.st_nlink)


def public_files(repo, relative=Path()):
    root = repo / relative
    for path in sorted(root.iterdir()):
        name = relative / path.name
        parts = name.parts
        if len(parts) == 1 and path.name not in ROOT_FILES | {"assets", "docs", "src", "tests", "cmake", "resources", "scripts"}:
            continue
        if path.name.startswith(".") or path.name in {"build", "__pycache__", "history"}:
            continue
        info = path.lstat()
        if is_link(path, info):
            raise ValueError(f"Linked release input: {name.as_posix()}")
        if stat.S_ISDIR(info.st_mode):
            if len(parts) == 2 and ((parts[0] == "docs" and parts[1] not in ALLOWED_PROTOCOL_DOCS)
                                    or parts[0] in {"assets", "scripts"}):
                continue
            yield from public_files(repo, name)
        elif content_allowed(name):
            if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or info.st_size > LIMIT:
                raise ValueError(f"Unsupported release input: {name.as_posix()}")
            data = path.read_bytes()
            afterward = path.lstat()
            if is_link(path, afterward) or file_identity(afterward) != file_identity(info) or len(data) != info.st_size:
                raise ValueError(f"Release input changed: {name.as_posix()}")
            if path.suffix not in {".png", ".ico"} and SECRET.search(data):
                raise ValueError(f"Credential marker in release input: {name.as_posix()}")
            yield name.as_posix(), data


def inventory_bytes(rows):
    return "".join(f"{row['sha256']}  {row['bytes']}  {name}\n"
                   for name, row in sorted(rows.items())).encode("ascii")


def runtime_core(runtime, approved):
    raw = checked_path(runtime, "candidate.json", approved).read_bytes()
    report = json.loads(raw)
    platform = report["platform"]
    if platform not in {"windows", "linux"} or report["wire"] != "MW/2":
        raise ValueError("Unrecognized release platform or wire version")
    suffix = ".exe" if platform == "windows" else ""
    names = ["MiaoWu", "mw_kernel", "mw_system_bus", "mw_process_guard"]
    pins = report["programs_and_resources"]
    inventory = {}
    for short in names:
        name = short + suffix
        path = checked_path(runtime, name, pins[name])
        data = path.read_bytes()
        if sha(data) != pins[name]:
            raise ValueError(f"Core changed while recording: {name}")
        inventory[name] = {"sha256": pins[name], "bytes": len(data)}
    return platform, inventory


def assemble(repo, runtime, approval, release, revision, destination, export=None):
    if not RELEASE.fullmatch(release) or not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise ValueError("Choose a release identity and its base commit")
    if not DIGEST.fullmatch(approval) or destination.exists() or destination.is_symlink():
        raise ValueError("Choose a new destination and an approved runtime SHA-256")
    if export and (export.exists() or export.is_symlink() or export.resolve().is_relative_to(destination.resolve())):
        raise ValueError("Choose a new archive path outside the release directory")
    platform, running = runtime_core(runtime, approval)
    with tempfile.TemporaryDirectory(prefix=".mw-source-", dir=destination.parent) as tmp:
        work = Path(tmp) / "candidate"
        work.mkdir()
        rows = {}
        folded = set()
        for name, payload in public_files(repo):
            if name.casefold() in folded:
                raise ValueError(f"Case collision in release input: {name}")
            folded.add(name.casefold())
            rows[name] = {"sha256": sha(payload), "bytes": len(payload)}
            target = work / "source" / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(payload)
            if platform == "linux" and target.suffix == ".sh":
                target.chmod(0o755)
        if not REQUIRED.issubset(rows):
            raise ValueError(f"Missing mandatory release input: {sorted(REQUIRED - rows.keys())[0]}")
        if len(rows) > 1024 or sum(row["bytes"] for row in rows.values()) > 48 * 1024 * 1024:
            raise ValueError("Source release exceeds the offline publication limit")
        metadata = {
            "format": 1, "release": release, "platform": platform, "wire": "MW/2",
            "sourceRevision": revision, "runtimeCatalogSha256": approval, "core": running,
            "coreSha256": sha(inventory_bytes(running)), "treeSha256": sha(inventory_bytes(rows)),
            "dependencies": {"license": "Apache-2.0", "cmake": "3.24", "language": "C++17", "generator": "Ninja",
                             "qt": "5.15.2" if platform == "windows" else "5.15.15",
                             "compiler": "MinGW-8.1" if platform == "windows" else "GCC-14",
                             "zlib": "system-development", "llama": "optional-external-b4514"},
            "options": {"BUILD_TESTING": "OFF", "CMAKE_BUILD_TYPE": "Release", "MW_LLAMA_SOURCE": ""},
            "files": rows,
        }
        write_json(work / "source-manifest.json", metadata)
        (work / "README.txt").write_text(
            "See source/resources/skills/skill-miaowu-extension.txt. Verify source-manifest.json with its approved digest.\n"
            "The source tree contains project code and public contracts. Supply Qt, zlib development files, CMake, Ninja and a supported compiler.\n"
            "The base commit identifies repository provenance. treeSha256 identifies the exact supplied source, including subsequent worktree changes.\n"
            "TLS test credentials, model weights and optional external toolchains are supplied separately when needed.\n",
            encoding="ascii", newline="\n")
        work.rename(destination)
    print("source_manifest_sha256="+sha((destination/"source-manifest.json").read_bytes()))
    print("runtime_core_sha256="+metadata["coreSha256"])
    print("source_tree_sha256="+metadata["treeSha256"])
    print("files="+str(len(rows)))
    if export:
        archive(destination, export, platform)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("repo", "runtime", "destination"):
        parser.add_argument(name, type=Path)
    parser.add_argument("--approve", required=True)
    parser.add_argument("--release", required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--archive", type=Path)
    args = parser.parse_args()
    try:
        assemble(args.repo.resolve(strict=True), args.runtime.resolve(strict=True), args.approve,
                 args.release, args.revision, args.destination, args.archive)
    except (OSError, KeyError, ValueError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
