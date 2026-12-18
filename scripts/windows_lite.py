"""Build Windows online distribution using the previously verified workbench runtime."""
import hashlib, json, os, shutil, subprocess, zipfile
from pathlib import Path
from windows_install_update import write_update_files

root = Path(__file__).resolve().parents[1]
out = Path(os.environ.get('MW_ONLINE_OUT', root/'build/windows-online')).resolve()
src = out/'payload'
src.mkdir(parents=True,exist_ok=True)
qt = Path(os.environ.get('MW_QT', 'D:/Software/IDE/QT/5.15.2/mingw81_64'))
tools = Path(os.environ.get('MW_MINGW', 'D:/Software/IDE/QT/Tools/mingw810_64/bin'))
os.environ['PATH'] = str(tools) + os.pathsep + os.environ['PATH']

def sha(p):
    with p.open('rb') as f:
        return hashlib.file_digest(f,'sha256').hexdigest()

archive = root/'build/archive/F20/F20-joint-r12-win7-x64.zip'
if sha(archive) != 'd3c751ab29f5e9f87f2aa83d44fad4d1079a2a73c5ca604a996006fbda6f2c2b':
    raise ValueError('unexpected runtime')
adapters = {'model':'mw_model_openai_chat.exe','gateway':'mw_sse_gateway.exe'}
binaries = set(adapters.values()) | {'libcrypto-1_1-x64.dll','libssl-1_1-x64.dll','mw_kernel.exe'}
for name in binaries:
    shutil.copyfile(root/'build/windows/bin'/name,src/name)
# These exact TLS builds use the VC10 runtime already verified in the C04a Win7 kit.
tls_runtime = {
    'libcrypto-1_1-x64.dll': '882c7b39886f2a73c6e4a7751e3ee7983cfebe15766c2c34a27e9255307cdf5e',
    'libssl-1_1-x64.dll': 'a7178a07e81c3cf6a8a9b1f54bfb8fa273bafd6e0fcf2956a5bdb40a26ee412c',
    'msvcr100.dll': 'ae3cb6c6afba9a4aa5c85f66023c35338ca579b30326dd02918f9d55259503d5',
}
for name in ('libcrypto-1_1-x64.dll', 'libssl-1_1-x64.dll'):
    if sha(src/name) != tls_runtime[name]:
        raise ValueError(f'Unverified TLS runtime {name}')
with zipfile.ZipFile(root/'build/archive/C04a/C04a-win7-x64.zip') as runtime:
    vc_runtime = runtime.read('msvcr100.dll')
    if hashlib.sha256(vc_runtime).hexdigest() != tls_runtime['msvcr100.dll']:
        raise ValueError('Unverified VC10 runtime')
    (src/'msvcr100.dll').write_bytes(vc_runtime)
binaries.add('msvcr100.dll')
with zipfile.ZipFile(archive) as z:
    plan = json.loads(z.read('profile-f20-joint-solo.json'))
    packages = plan['packages']
    bindings = plan['lock']['slots']
    names = {p['manifest']['entry'] for k,p in packages.items() if k!='model'}
    names.update(n for n in z.namelist() if n.endswith('.dll') or n.startswith(
        ('contributions-joint-solo/','strategy-joint-solo/')) and not n.endswith('/'))
    names.update(['approved-quarter-template.pptx','runner.json',
                  'evaluation-fixture.json','workbench-joint-solo.json','workbench-index-joint-solo.json',
                  'mw_code_runner.exe','mw_code_review.exe','mw_project.exe','mw_knowledge.exe',
                  'mw_ui_knowledge.exe','mw_memory.exe','mw_process_guard.exe','mw_work_backup.exe'])
    for name in sorted(names):
        z.extract(name,src)

# Knowledge can still search sources. Its local-only inference permission is never
# transferred to a network provider. The solo profile has no team inference roles.
bindings['knowledge']['bindings'].pop('localModel')
packages['knowledge']['grants']['call'].remove('localModel')
packages['chat']['options']['model']['value']='Online'
model=packages['model']
model['manifest'].update(plugin='model.openai.chat',entry=adapters['model'],activation='startup',
    needs={'transport':dict(service='model.sse@1',required=True,features=['stream'])})
model.update(sha256=sha(src/adapters['model']),options={})
model['grants']['call']=['transport']
bindings['model'].update(plugin='model.openai.chat',bindings={'transport':'gateway'})
packages['gateway']=dict(
    manifest=dict(model['manifest'],plugin='system.model.sse',entry=adapters['gateway'],
                  activation='demand',provides=['model.sse@1'],needs={}),
    sha256=sha(src/adapters['gateway']),options={},writer=False,secretEnv=['MW_MODEL_SECRET_ONLINE'],
    grants=dict(provide=['model.sse@1'],call=[],publish=[],subscribe=[]))
bindings['gateway']=dict(bindings['model'],plugin='system.model.sse',bindings={})
for row in packages.values():
    if sha(src/row['manifest']['entry'])!=row['sha256']:raise ValueError(row['manifest']['entry'])
workbench = packages['workbench']
workbench_file = workbench['manifest']['entry']
shutil.copyfile(root/'build/windows/bin'/workbench_file, src/workbench_file)
workbench['sha256'] = sha(src/workbench_file)
preview = 'mw_workbench_preview.exe'
shutil.copyfile(root/'build/windows/bin'/preview, src/preview)
fonts = root/'src/plugins/ui/workbench/fonts'
shutil.copyfile(fonts/'MiSans-LICENSE.pdf', src/'MiSans-LICENSE.pdf')
shutil.copyfile(fonts/'NOTICE.txt', src/'MiSans-NOTICE.txt')
(out/'online_profile.h').write_text('constexpr char profileTemplate[] = R"mw('+
    json.dumps(plan,separators=(',',':'))+')mw";\nconstexpr char kernelDigest[]="'+sha(src/'mw_kernel.exe')+'";\n')
shutil.copyfile(root/'assets/MiaoWu.ico',src/'MiaoWu.ico')
(out/'start.rc').write_text('1 ICON "payload/MiaoWu.ico"\n')
subprocess.run([tools/'windres.exe','start.rc','start.o'],cwd=out,check=True)
subprocess.run([tools/'g++.exe','-std=c++17','-O2','-s','-mwindows','-Wall','-DQT_NO_DEBUG',
    '-I.', *['-I'+str(qt/'include'/p) for p in ('','QtWidgets','QtCore','QtGui','QtNetwork')],
    root/'src/app/model_start_win.cpp','start.o','-L'+str(qt/'lib'),
    '-lQt5Widgets','-lQt5Network','-lQt5Gui','-lQt5Core','-o',src/'MiaoWu.exe'],cwd=out,check=True)
names.update(binaries|{'MiaoWu.exe','MiaoWu.ico',preview,'MiSans-LICENSE.pdf','MiSans-NOTICE.txt'})
if names!={p.relative_to(src).as_posix() for p in src.rglob('*') if p.is_file()} or any(
        'model_local' in n or n.endswith('.gguf') for n in names):
    raise ValueError('unexpected payload')
(out/'SHA256SUMS.txt').write_text(''.join(f'{sha(src/n)}  {n}\n' for n in sorted(names)))
lines = [f'  Delete "$INSTDIR\\{Path(n)}"' for n in sorted(names-{'MiaoWu.exe'})]
dirs = {d for n in names for d in Path(n).parents if d!=Path('.')}
for d in sorted(dirs,key=lambda p:len(p.parts),reverse=True):
    lines.append(f'  RMDir "$INSTDIR\\{d}"')
body=(root/'scripts/windows_lite.nsi.in').read_text(encoding='utf8')
(out/'setup.nsi').write_text(body.replace('@DELETE@','\n'.join(lines)),encoding='utf-8-sig')
write_update_files(out, names)
print(len(names),'files')
