"""Generate NSIS operations from the files an installer owns."""

from pathlib import Path
import shutil


def write_update_files(out: Path, files):
    paths = sorted(set(files) | {"Uninstall.exe"})
    directories = {
        parent.as_posix()
        for name in paths
        for parent in Path(name).parents
        if parent != Path(".")
    }
    ordered_dirs = sorted(directories, key=lambda name: (name.count("/"), name))
    macros = {
        "CheckUpdateDirectories": ("CheckDestinationDirectory", ordered_dirs),
        "CheckUpdateFiles": ("CheckDestinationFile", paths),
        "CheckWritableUpdateFiles": ("CheckUpdateFileWritable", paths),
        "CreateUpdateDirectories": ("CreateUpdateDirectory", ordered_dirs),
        "BackupUpdateFiles": ("BackupUpdateFile", paths),
        "InstallUpdateFiles": ("InstallUpdateFile", paths),
        "RemovePartialUpdateFiles": ("RemovePartialUpdate", paths),
        "RestoreUpdateFiles": ("RestoreUpdateFile", paths),
        "DeleteStagedUpdateFiles": ("DeleteStagedUpdateFile", paths),
        "RemoveStagedUpdateDirectories": ("RemoveStagedUpdateDirectory", reversed(ordered_dirs)),
    }
    lines = []
    for macro, (operation, names) in macros.items():
        lines.append(f"!macro {macro}")
        for name in names:
            windows_name = name.replace("/", "\\")
            lines.append(f'  !insertmacro {operation} "{windows_name}"')
        lines.append("!macroend")
    (out / "update-files.nsh").write_text("\n".join(lines) + "\n", encoding="ascii")
    shutil.copyfile(Path(__file__).with_suffix(".nsh"), out / "windows_install_update.nsh")
