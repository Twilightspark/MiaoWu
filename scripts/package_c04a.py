"""Assemble a Win7 model test package from the Windows test build."""
import argparse
from hashlib import sha256
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--card", choices=("C04a", "C04b", "C04c", "C04d"), default="C04a")
    parser.add_argument("--openssl-dir", type=Path, help="Local Qt-compatible TLS test runtime")
    parser.add_argument("--vc-runtime", type=Path, help="Local msvcr100.dll for OpenSSL builds that require it")
    args = parser.parse_args()
    if args.vc_runtime and (not args.openssl_dir or args.vc_runtime.name.lower() != "msvcr100.dll"):
        parser.error("--vc-runtime requires --openssl-dir and must point to msvcr100.dll")

    scripts = Path(__file__).resolve().parent
    build = scripts.parent / "build/windows"
    binaries = ("mw_model_gateway", "mw_sse_gateway", "mw_model_provider",
                "mw_system_bus", "mw_process_guard", "test_model")
    if args.card in ("C04b", "C04c", "C04d") or (build / "bin/mw_model_openai_chat.exe").is_file():
        binaries += ("mw_model_openai_chat",)
    if args.card in ("C04c", "C04d") or (build / "bin/mw_model_openai_responses.exe").is_file():
        binaries += ("mw_model_openai_responses", "mw_agent_default", "mw_storage_session")
    if args.card == "C04d" or (build / "bin/mw_model_anthropic_messages.exe").is_file():
        binaries += ("mw_model_anthropic_messages",)
    runtimes = ("Qt5Core", "Qt5Network", "libgcc_s_seh-1", "libstdc++-6", "libwinpthread-1")
    files = [build / "bin" / f"{name}.exe" for name in binaries]
    files += [build / "stage" / f"{name}.dll" for name in runtimes]
    files.append(build / "W04/Qt5Test.dll")
    if args.openssl_dir:
        files += [args.openssl_dir / name for name in
                  ("libssl-1_1-x64.dll", "libcrypto-1_1-x64.dll")]
    if args.vc_runtime:
        files.append(args.vc_runtime)

    entries = {path.name: path.read_bytes() for path in files}
    runner = scripts / "run-c04a.cmd"
    runner_name = f"run-{args.card.lower()}.cmd"
    entries[runner_name] = runner.read_text(encoding="ascii").replace("C04a", args.card).replace("\n", "\r\n").encode("ascii")
    hashes = [f"{sha256(content).hexdigest()}  {name}\r\n" for name, content in entries.items()]
    output = build / f"{args.card}-win7-x64.zip"
    with ZipFile(output, "w", ZIP_DEFLATED) as archive:
        for name, content in entries.items():
            archive.writestr(name, content)
        archive.writestr("SHA256.txt", "".join(hashes))
    print(output.name, sha256(output.read_bytes()).hexdigest())


if __name__ == "__main__":
    main()
