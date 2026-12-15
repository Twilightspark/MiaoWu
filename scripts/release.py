"""Build offline QA candidates only. No automatic promotion to production."""
import json
import sys
import tarfile
import tempfile
from dataclasses import asdict
from hashlib import sha256
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED
from release_matrix import Row, resolve


def digest(data):
    return sha256(data).hexdigest()


def build(target, root):
    config = json.loads(Path('scripts/desktop-a.json').read_text())
    spec = config['targets'][target]
    windows = spec['os'] == 'windows'
    base = Path('build',spec['os'])
    suffix = '.exe' if windows else ''
    lock = Path('docs/examples/lock.json').read_bytes()
    slots = json.loads(lock)['slots']
    if windows:
        with ZipFile(base/'W04-win7-x64.zip') as z:
            z.extractall(root)
        with ZipFile('build/archive/A13-r2-1D46D6A0430A.zip') as old:
            earlier = old.read('mw_demo_echo.exe')
    else:
        earlier = Path('build/archive/A13-debian-echo').read_bytes()
        for path in (base/'stage').iterdir():
            if path.is_file():
                (root/path.name).write_bytes(path.read_bytes())
                (root/path.name).chmod(0o755)
    files = {name+suffix for name in config['system']}
    if windows:
        files.update(config['runtime'])
    requests = {name:(name,config['version']) for name in files}
    edges = {}
    for slot, item in slots.items():
        name, version, services = config['services'][item['plugin']]
        if item['version'] != version:
            raise ValueError(slot)
        requests[slot] = name+suffix, version
        for alias, dep in item['bindings'].items():
            if slots[dep]['scope'] != item['scope']:
                raise ValueError('cross-scope')
            if alias != 'page':
                edges.setdefault(slot,[]).append(dep)
    index = []
    platform = spec['os']+'-x64-'+spec['version']
    for release in ('previous','current'):
        data = {name:(root/name).read_bytes() for name,_ in requests.values()}
        if release == 'previous':
            data['mw_demo_echo'+suffix] = earlier
        rows = [Row(name,v,target,digest(data[name]),'A14-'+target,'candidate')
                for name,v in sorted(set(requests.values()))]
        selected, disabled, _ = resolve(spec,config['targets'],rows,requests,
            files.union(config['roots']),edges,{digest(b):b for b in data.values()},trial=True)
        if len(selected)!=len(requests) or disabled:
            raise ValueError('incomplete desktop')
        data.pop('MiaoWu'+suffix)
        data['lock.json'] = lock
        data['matrix.json'] = json.dumps(dict(target=spec,services=config['services'],
            slots={k:asdict(v) for k,v in selected.items()},channel='QA only'),sort_keys=True).encode()
        for name, content in data.items():
            dest = root/'bundles'/release/name
            dest.parent.mkdir(parents=True,exist_ok=True)
            dest.write_bytes(content)
            if name.startswith('mw_'):
                dest.chmod(0o755)
        index.append(dict(id=release,platform=platform,approved=True,data='demo-v1',
                          entry='mw_kernel'+suffix,files={k:digest(v) for k,v in data.items()}))
    encoded = json.dumps(index,sort_keys=True).encode()
    (root/'release-index.json').write_bytes(encoded)
    pin = digest(encoded)
    steps = ['--activate-installed . '+pin+' previous','--activate-installed . '+pin+' current',
             '--rollback-installed . '+pin]
    if windows:
        lines = ['@echo off','setlocal','cd /d "%~dp0"','set "PATH=%SystemRoot%\\System32;%SystemRoot%"',
                 'call run-w04.cmd --auto >nul','if errorlevel 1 goto fail',
                 'ver | findstr /L "'+spec['version']+'" >nul || goto fail']
        if target=='win7':
            lines += ['findstr /L "'+key+'" W04-result.txt >nul || goto fail'
                      for key in ['Service Pack 1']+spec['patches']]
        lines += ['MiaoWu.exe '+step+' >>W04-result.txt 2>&1 || goto fail' for step in steps]
        lines += ['echo A14=PASS>>W04-result.txt','goto done',':fail','echo A14=FAIL>>W04-result.txt',
                  ':done','type W04-result.txt','if /i not "%~1"=="--auto" pause',
                  'findstr /X "A14=PASS" W04-result.txt >nul','exit /b %errorlevel%']
        (root/'run-a14.cmd').write_bytes(('\r\n'.join(lines)+'\r\n').encode())
        out = base/('A14-'+target+'-x64.zip')
        with ZipFile(out,'w',ZIP_DEFLATED,compresslevel=1) as z:
            for path in root.rglob('*'):
                if path.is_file():
                    z.write(path,path.relative_to(root))
    else:
        (root/'run-a14.sh').write_text('set -eu\ncd "$(dirname "$0")"\n'+
            ''.join('./MiaoWu '+step+'\n' for step in steps))
        out = base/'A14-debian-x64.tar.gz'
        with tarfile.open(out,'w:gz') as tar:
            tar.add(root,arcname='.')
    print(out,digest(out.read_bytes()),pin)


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(dir='build') as tmp:
        build(sys.argv[1],Path(tmp))
