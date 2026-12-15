"""W03 selector vectors. P12/P13 exercise the real transaction via UpdateTest."""
import json
from dataclasses import replace
from pathlib import Path
from hashlib import sha256
from release_matrix import Row, resolve

targets = json.loads(Path('scripts/desktop-a.json').read_text())['targets']
w = targets['win7']
d = targets['debian']
m = targets['windows']
blobs = {}
rows = []


def add(name, version, target, status='passed'):
    body = (name+version+target).encode()
    h = sha256(body).hexdigest()
    blobs[h] = body
    rows.append(Row(name,version,target,h,'fixture',status))
    return name, version


one = add('echo','1.0.0','win7')
two = add('echo','1.1.0','windows')
add('echo','1.1.0','debian')
theme = add('theme','2.0.0','windows')
old = add('theme','1.0.0','win7')
pending = add('echo','1.2.0','win7','pending')
page = add('page','1.0.0','win7')


def run(req, required=(), host=w, matrix=rows, previous=None, edges=None, data=blobs):
    return resolve(host,targets,matrix,req,required,edges or {},data,previous)


def deny(*args, **kwargs):
    try:
        run(*args,**kwargs)
    except ValueError:
        return
    raise AssertionError('unexpected acceptance')


both = dict(echoA=one,echoB=one)
initial = run(both,both)[0]
assert len(initial)==2
deny(both,both,edges=dict(echoA=['echoB'],echoB=['echoA']))
deny(both,both,edges=dict(echoA=['missing']))
deny(dict(echoA=two),both,previous=initial)
assert run(dict(echoA=two),['echoA'],d)[0]['echoA'].target=='debian'
assert len(run(dict(a=two,b=theme),['a','b'],m)[0])==2
assert run(dict(t=theme))==({},dict(t='disable'),False)
for extra in ({},dict(echoB=one)):
    deny(dict(pageA=page,echoA=two,**extra),['pageA'],edges=dict(pageA=['echoA']))
deny(dict(a=pending),['a'])
for patches in (None,[]):
    deny(both,both,dict(w,patches=patches))
deny(dict(t=old),data={**blobs,rows[4].digest:b'bad'})
deny(both,['guard'])
deny(both,both,dict(w,runtime='unknown'))
for change in (dict(status='revoked'),dict(data='incompatible'),dict(evidence='')):
    deny(both,both,matrix=[replace(rows[0],**change)],previous=initial)
deny(both,both,matrix=rows+[rows[0]])
deny(both,both,dict(w,sp=0))
deny(both,both,dict(w,arch='x86'))
prior = run(dict(t=old))[0]
result, excluded, changed = run(dict(t=theme,echoA=one),previous=prior)
assert result['t']==prior['t'] and excluded==dict(t='retain') and changed
print('PASS P01-P11 P14 P15 selector checks')
