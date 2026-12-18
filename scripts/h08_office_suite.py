"""Round-trip approved, macro-free Office copies through an optional local suite."""
import argparse
from decimal import Decimal, InvalidOperation
from hashlib import sha256
from pathlib import Path, PurePosixPath
import json
import os
import re
import shutil
import subprocess
import tempfile
from xml.etree import ElementTree
from zipfile import BadZipFile, ZipFile

FILTERS={"docx":"Office Open XML Text","xlsx":"Calc MS Excel 2007 XML","pptx":"Impress MS PowerPoint 2007 XML"}
NAMES={
    "w":"http://schemas.openxmlformats.org/wordprocessingml/2006/main",
    "x":"http://schemas.openxmlformats.org/spreadsheetml/2006/main",
    "a":"http://schemas.openxmlformats.org/drawingml/2006/main",
}
LIMIT=16*1024*1024
DIGEST=re.compile(r"[a-f0-9]{64}")


def encode(value):
    return json.dumps(value,sort_keys=True,ensure_ascii=False,separators=(",",":")).encode()


def sha(content):
    return sha256(content).hexdigest()


def local(path, want_file=True):
    resolved=path.resolve(strict=True)
    if path.is_symlink() or (not resolved.is_file() if want_file else not resolved.is_dir()):
        raise ValueError("Choose a plain local input or work directory")
    return resolved


def inspect(source):
    source=local(source)
    extension=source.suffix.lower().lstrip(".")
    if extension not in FILTERS or source.stat().st_size>LIMIT:
        raise ValueError("Choose a supported macro-free OOXML artifact")
    raw=source.read_bytes()
    with ZipFile(source) as archive:
        members=archive.infolist()
        names={item.filename for item in members}
        if len(members)>2048 or len(names)!=len(members) or sum(item.file_size for item in members)>32*1024*1024:
            raise ValueError("Archive bounds exceeded")
        for item in members:
            file=PurePosixPath(item.filename)
            if file.is_absolute() or ".." in file.parts or "\\" in item.filename or item.flag_bits&1 or (
                re.search(r"(?i)(vba|activex|embeddings/|externallinks/|attachedtemplate)",item.filename)
            ):
                raise ValueError("Package contains executable, linked, encrypted or redirected content")
            if file.suffix in {".rels",".xml"}:
                data=archive.read(item)
                if b"<!DOCTYPE" in data.upper() or b"<!ENTITY" in data.upper():
                    raise ValueError("Unapproved XML declaration")
                if re.search(rb"(?i)(macroEnabled|\b(?:DDEAUTO|INCLUDETEXT|INCLUDEPICTURE|WEBSERVICE|RTD|CALL|REGISTER\.ID)\s*\()",data):
                    raise ValueError("Dynamic or macro-enabled document content refused")
                if file.suffix==".rels":
                    for node in ElementTree.fromstring(data):
                        if node.get("TargetMode","").lower()=="external" or "://" in node.get("Target",""):
                            raise ValueError("External relationship refused")
        def xml(name):
            return ElementTree.fromstring(archive.read(name))
        if extension=="docx":
            document=xml("word/document.xml")
            outline=["".join(node.text or "" for node in p.findall(".//w:t",NAMES)).strip()
                     for p in document.findall(".//w:p",NAMES)]
            semantic=[item for item in outline if item]
        elif extension=="pptx":
            slides=sorted((name for name in names if re.fullmatch(r"ppt/slides/slide[0-9]+\.xml",name)),
                          key=lambda name:int(re.search(r"[0-9]+",name).group()))
            semantic=[[text for text in ("".join(node.text or "" for node in p.findall(".//a:t",NAMES)).strip()
                       for p in xml(name).findall(".//a:p",NAMES)) if text] for name in slides]
        else:
            strings=[]
            if "xl/sharedStrings.xml" in names:
                strings=["".join(item.itertext()) for item in xml("xl/sharedStrings.xml").findall(".//x:si",NAMES)]
            sheets=sorted(name for name in names if re.fullmatch(r"xl/worksheets/sheet[0-9]+\.xml",name))
            semantic=[]
            for name in sheets:
                cells=[]
                for cell in xml(name).findall(".//x:c",NAMES):
                    kind=cell.get("t","n")
                    value=cell.findtext("x:v",default="",namespaces=NAMES)
                    formula=cell.findtext("x:f",namespaces=NAMES)
                    if formula and (not re.fullmatch(r"[A-Za-z0-9$():+/*^., =<>%\-]{1,256}",formula) or
                                    any(name.upper() not in {"SUM","AVERAGE","COUNT","MAX","MIN","IF","ROUND","ABS"}
                                        for name in re.findall(r"([A-Za-z][A-Za-z0-9_.]*)\s*\(",formula))):
                        raise ValueError("Formula exceeds the approved offline subset")
                    if kind=="s":
                        value=strings[int(value)]
                    elif kind=="inlineStr":
                        value="".join(node.text or "" for node in cell.findall(".//x:t",NAMES))
                    elif kind=="n" and value and formula is None:
                        try:
                            value=str(Decimal(value).normalize())
                        except InvalidOperation:
                            pass
                    if value or formula:
                        cells.append([cell.get("r"),"formula" if formula else "value",formula or value])
                semantic.append(cells)
        if not semantic:
            raise ValueError("Could not derive the reviewed document structure")
    return {"format":extension,"sha256":sha(raw),"semanticSha256":sha(encode(semantic)),"parts":len(semantic)}


def execute(command, directory=None):
    result=subprocess.run([str(arg) for arg in command],cwd=directory,capture_output=True,timeout=90)
    if result.returncode:
        message=(result.stderr or result.stdout).decode(errors="replace").strip().splitlines()
        raise ValueError((message[-1][:260] if message else "Local suite failed"))
    return result.stdout.decode(errors="replace").strip()


def bridge(args, *parameters):
    if os.name!="nt":
        raise ValueError("Microsoft Office is unavailable on this platform")
    powershell=args.powershell or Path(os.environ.get("SystemRoot","C:/Windows"))/"System32/WindowsPowerShell/v1.0/powershell.exe"
    powershell=local(powershell)
    helper=local(Path(__file__).with_name("h08_microsoft_bridge.ps1"))
    return json.loads(execute([powershell,"-NoProfile","-NonInteractive","-File",helper,*parameters]).splitlines()[-1])


def backend(args):
    if args.suite=="microsoft":
        if os.name!="nt":
            return {"suite":"microsoft","status":"unavailable","mode":"file"}
        result=bridge(args,"-Action","probe")
        return {**result,"status":"available" if any(result["formats"].values()) else "unavailable","mode":"file"}
    path=args.program
    if path is None or not path.exists():
        return {"suite":"libreoffice","status":"unavailable","mode":"file"}
    program=local(path)
    if not args.program_pin or not DIGEST.fullmatch(args.program_pin) or sha(program.read_bytes())!=args.program_pin:
        raise ValueError("LibreOffice executable requires its approved digest")
    version=execute([program,"--version"]).splitlines()[0]
    return {"suite":"libreoffice","status":"available","version":version,"programSha256":args.program_pin}


def reviewed(args,info,source):
    probe=backend(args)
    if probe["status"]!="available" or (args.suite=="microsoft" and not probe["formats"][info["format"]]):
        return {**probe,"status":"unavailable","mode":"file","suiteLaunches":0}
    suffix="."+info["format"]
    with tempfile.TemporaryDirectory(prefix="miaowu-office-",dir=args.work) as temporary:
        project=Path(temporary)
        incoming=project/("input"+suffix)
        shutil.copyfile(source,incoming)
        if sha(incoming.read_bytes())!=info["sha256"]:
            raise ValueError("Source bytes changed before the suite opened its copy")
        if args.suite=="microsoft":
            output=project/("reviewed"+suffix)
            result=bridge(args,"-Action","roundtrip","-Format",info["format"],"-InputFile",incoming,"-OutputFile",output)
            version=result["version"]
        else:
            destination=project/"output"
            destination.mkdir()
            execute([local(args.program),"-env:UserInstallation="+(project/"profile").as_uri(),"--headless","--nologo",
                     "--nodefault","--nofirststartwizard","--convert-to",info["format"]+":"+FILTERS[info["format"]],
                     "--outdir",destination,incoming],project)
            output=destination/incoming.name
            version=probe["version"]
        observed=inspect(output)
        if inspect(incoming)!=info or inspect(source)!=info:
            raise ValueError("The copy or the original changed unexpectedly")
        proof={"format":1,"suite":args.suite,"version":version,"source":info,"reopened":observed,"suiteLaunches":1,
               "status":"reviewed" if info["semanticSha256"]==observed["semanticSha256"] else "needsReview"}
        approval={key:value for key,value in proof.items() if key!="reopened"}
        approval["reopenedSemantic"]=observed["semanticSha256"]
        approval["destination"]=str(args.output) if args.output else None
        proof["approvalSha256"]=sha(encode(approval))
        if args.action=="export":
            if proof["status"]!="reviewed" or args.approve!=proof["approvalSha256"]:
                raise ValueError("Exact export approval and semantic match are required")
            with tempfile.NamedTemporaryFile(prefix=".office-export-",dir=args.output.parent,delete=False) as final:
                staged=Path(final.name)
                final.write(output.read_bytes())
                final.flush()
                os.fsync(final.fileno())
            try:
                os.link(staged,args.output)
            finally:
                staged.unlink()
            proof["status"]="published"
        return proof


def main():
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("action",choices=("probe","review","export"))
    cli.add_argument("suite",choices=("microsoft","libreoffice"))
    cli.add_argument("--source",type=Path)
    cli.add_argument("--work",type=Path)
    cli.add_argument("--program",type=Path)
    cli.add_argument("--program-pin")
    cli.add_argument("--powershell",type=Path)
    cli.add_argument("--output",type=Path)
    cli.add_argument("--approve")
    args=cli.parse_args()
    try:
        if args.action=="probe":
            result=backend(args)
        else:
            if not args.source or not args.work:
                raise ValueError("Choose an input artifact and a private work folder")
            args.work=local(args.work,want_file=False)
            args.source=local(args.source)
            if args.output:
                if args.output.is_symlink() or args.output.exists() or args.output.suffix.lower()!=args.source.suffix.lower():
                    raise ValueError("The destination must be a new file of the same format")
                args.output=local(args.output.parent,want_file=False)/args.output.name
            if args.action=="export" and (args.output is None or not DIGEST.fullmatch(args.approve or "")):
                raise ValueError("Choose a new output and supply the reviewed approval digest")
            result=reviewed(args,inspect(args.source),args.source)
        print(json.dumps(result,ensure_ascii=True,sort_keys=True))
    except (OSError,ValueError,KeyError,IndexError,TypeError,BadZipFile,ElementTree.ParseError,subprocess.SubprocessError) as error:
        cli.error(str(error))


if __name__=="__main__":
    main()
