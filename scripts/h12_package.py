from pathlib import Path
import shutil,hashlib,zipfile,tarfile,subprocess,sys,tempfile

def sha(p):
    return hashlib.file_digest(p.open('rb'),'sha256').hexdigest()

def inventory(root):
    return ''.join(f'{sha(p)}  {p.relative_to(root).as_posix()}\n' for p in sorted(root.rglob('*'))
                   if p.is_file() and p!=root/'SHA256SUMS.txt')

def unpack(p,root):
    if p.suffix=='.zip':
        with zipfile.ZipFile(p) as z:
            z.extractall(root)
    else:
        with tarfile.open(p) as z:
            z.extractall(root,filter='data')

def pack(root,output):
    (root/'SHA256SUMS.txt').write_text(inventory(root),encoding='ascii',newline='\n')
    if output.suffix=='.zip':
        with zipfile.ZipFile(output,'x',zipfile.ZIP_DEFLATED) as z:
            for f in sorted(root.rglob('*')):
                if f.is_file():
                    z.write(f,f.relative_to(root))
    else:
        with tarfile.open(output,'x:gz') as z:
            z.add(root,arcname='.')
    print(output,sha(output),flush=True)

def verify(package,work):
    root=work/'tool'
    unpack(package,root)
    for line in (root/'SHA256SUMS.txt').read_text().splitlines():
        pin,name=line.split('  ')
        if sha(root/name)!=pin:
            raise ValueError(name)
    for name,dir in [('H06','base'),('H07','update')]:
        source,=root.glob(name+'-*')
        unpack(source,work/dir)
    subprocess.run([sys.executable,'-E','-s','-B','h12_lifecycle.py','--help'],cwd=root,check=True)
    subprocess.run([sys.executable,'-E','-s','-B','verify_h12.py',work/'base',work/'update',
                    root/'compatibility.json',work/'result'],cwd=root,check=True)

if __name__=='__main__':
    if sys.argv[1]=='verify':
        verify(Path(sys.argv[2]),Path(sys.argv[3]).absolute())
    else:
        source,output=map(Path,sys.argv[1:])
        with tempfile.TemporaryDirectory(dir=output.parent) as folder:
            root=Path(folder)
            for file in source.iterdir():
                if file.name in ('matrix.sha256','compatibility.json') or file.name.startswith(('H06-','H07-')):
                    shutil.copy2(file,root)
            for name in ['d_capabilities.py','h10_release_policy.py','h11_release.py','h12_lifecycle.py','verify_h12.py']:
                shutil.copy2(Path(__file__).with_name(name),root)
            if output.suffix=='.zip':
                shutil.copy2(Path(__file__).with_name('h12_portable_win.ps1'),root)
            shutil.copy2('docs/22-portable-installation.md',root)
            pack(root,output)
