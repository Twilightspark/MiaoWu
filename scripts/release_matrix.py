"""Private offline resolver for a trusted, exact-version release matrix."""
from dataclasses import dataclass
from hashlib import sha256
import re


@dataclass(frozen=True)
class Row:
    package: str
    version: str
    target: str
    digest: str
    evidence: str
    status: str = 'passed'
    data: str = 'demo-v1'


def numeric(version):
    if not re.fullmatch(r'[0-9]+(?:[.][0-9]+)*', version):
        raise ValueError('unknown OS version')
    return tuple(map(int, version.split('.')))


def compatible(host, spec):
    # Approval is limited to an exact build unless an explicit upper bound exists.
    for key in ('arch', 'runtime', 'os'):
        if not spec.get(key) or host.get(key) != spec[key]:
            return False
    return (numeric(spec['version']) <= numeric(host.get('version','')) <=
            numeric(spec.get('maximum', spec['version'])) and
            host.get('sp', -1) >= spec['sp'] and
            isinstance(host.get('patches'), list) and
            set(spec['patches']) <= set(host['patches']))


def resolve(host, targets, matrix, requests, required, edges, blobs, previous=None,
            *, trial=False):
    """requests maps slots to exact (package, version). Edges are fixed slot references."""
    previous = previous or {}
    selected, excluded = {}, {}
    allowed = {'passed', 'candidate'} if trial else {'passed'}

    def choose(slot, key):
        matches = [r for r in matrix if (r.package,r.version) == key and
                   compatible(host, targets[r.target])]
        if len(matches) > 1:
            raise ValueError(f'{slot}: conflicting evidence')
        if not matches:
            return None
        row = matches[0]
        if row.digest in blobs and sha256(blobs[row.digest]).hexdigest() != row.digest:
            raise ValueError(f'{slot}: content mismatch')
        if (row.digest not in blobs or not row.evidence or row.status not in allowed
                or row.data != 'demo-v1'):
            return None
        return row

    for slot, old in previous.items():
        if choose(slot,(old.package,old.version)) != old:
            raise ValueError(f'{slot}: no verified rollback')
        selected[slot] = old
    for slot, key in requests.items():
        candidate = choose(slot,key)
        if candidate:
            selected[slot] = candidate
        else:
            excluded[slot] = 'retain' if slot in previous else 'disable'
    # Required closure includes optional packages reached by a mandatory dependency.
    needed = set(required)
    todo = list(needed)
    while todo:
        slot = todo.pop()
        if slot not in selected or slot in excluded:
            raise ValueError(f'{slot}: required package unavailable for {host["version"]}')
        for target in edges.get(slot, ()):
            if target not in needed:
                needed.add(target)
                todo.append(target)
    visiting, done = set(), set()

    def validate(slot):
        if slot in visiting:
            raise ValueError(f'{slot}: dependency cycle')
        if slot not in selected:
            raise ValueError(f'{slot}: dangling binding')
        if slot in done:
            return
        visiting.add(slot)
        for dependency in edges.get(slot, ()):
            validate(dependency)
        visiting.remove(slot)
        done.add(slot)

    for slot in selected:
        validate(slot)
    return selected, excluded, selected != previous
