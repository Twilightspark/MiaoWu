"""Run after the Release build. stdout is JSONL with raw monotonic nanoseconds."""
import json
import os
from pathlib import Path
import subprocess

win = os.name == 'nt'
platform = 'windows' if win else 'debian'
base = Path('build', platform).resolve()
suffix = '.exe' if win else ''
env = dict(os.environ, MW_TEST_GUARD=str(base/'bin'/('mw_process_guard'+suffix)))
if win:
    import psutil
    env.pop("MW_TEST_GUARD", None)
    env['PATH'] = str(base/'stage') + os.pathsep + env['PATH']


def rss(pid):
    if win:
        proc = psutil.Process(pid)
        processes = [proc] + proc.children(recursive=True)
        row["names"] = [p.name() for p in processes]
        return [p.memory_info().rss for p in processes]
    path = Path('/proc', str(pid))
    children = (path/'task'/str(pid)/'children').read_text().split()
    own = int((path/'statm').read_text().split()[1])*os.sysconf('SC_PAGE_SIZE')
    return [own] + [v for child in children for v in rss(child)]


cmd = [base/'src/kernel'/('mw_budget'+suffix), base/'bin'/('mw_system_bus'+suffix)]
failed = []
with subprocess.Popen(cmd, env=env, stdout=subprocess.PIPE, text=True) as process:
    seen = []
    for line in process.stdout:
        kind, count, size, *samples = line.split()
        if kind == 'isolated':
            assert count == '1' and int(size) >= 63
            print(json.dumps(dict(isolated=1, flood=int(size))))
            seen.append(kind)
            continue
        count, size = int(count), int(size)
        times = list(map(int, samples))
        assert len(times) == 1000
        seen.append(kind)
        row = dict(platform=platform, kind=kind, idle=count, bytes=size, ns=times)
        row.update({f'p{p}':sorted(times)[p*10-1]/1e6 for p in (50,95,99)})
        if kind == 'ipc' and size == 1024:
            row['rss'] = rss(process.pid)
            assert len(row['rss']) >= count + 3
            row['MiB'] = sum(row['rss']) / 1048576
            if row['MiB'] > {1:float('inf'),10:350,30:900}[count]:
                failed.append(f'rss-{count}')
        if kind != 'local' and row['p99'] >= (2 if size == 1024 and kind == 'ipc' else 4):
            failed.append(f'{kind}-{count}-{size}')
        print(json.dumps(row), flush=True)
    assert process.wait() == 0 and seen == ['local']*2+['ipc']*6+['pressure','isolated'], seen
print(json.dumps(dict(over_budget=failed)))
raise SystemExit(2 if failed else 0)
