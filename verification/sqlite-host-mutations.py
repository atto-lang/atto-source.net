"""Mutation sensitivity of the actual .NET/SQLite bounded trace oracle.

Only temporary copies of the pinned public provider are mutated. A mutant
must compile cleanly and fail a test assertion, not fail to load or compile.
"""
import os
from pathlib import Path
import resource
import subprocess
import sys
import tempfile

provider = Path(sys.argv[1]).resolve() / 'native'
dll = Path(sys.argv[2]).resolve()
original = (provider / 'sqlite_local_store.c').read_text()
mutants = {
    'ignore-payload-identity': (
        '&&(n==0||(payload&&!memcmp(payload,b,n)))',
        '&&(n==0||payload!=NULL)'),
    'ignore-count-cap': (
        'if(max_pending>0){',
        'if(max_pending>0&&max_pending==INT64_MAX){'),
    'corrupt-new-sequence': (
        'o.status=ATTO_SQLITE_OK;o.version=next;return o;',
        'o.status=ATTO_SQLITE_OK;o.version=next;o.change_sequence++;return o;'),
    'corrupt-conflict-version': (
        'o.status=ATTO_SQLITE_CONFLICT;o.version=cur;return o;',
        'o.status=ATTO_SQLITE_CONFLICT;o.version=cur+1;return o;'),
}
resource.setrlimit(resource.RLIMIT_CORE, (0, 0))

def run(source, label):
    with tempfile.TemporaryDirectory(prefix='atto-sqlite-mutant-') as tmp:
        tmp = Path(tmp)
        file = tmp / 'store.c'
        file.write_text(source)
        lib = tmp / 'libatto_sqlite_host.so'
        subprocess.run(['cc','-std=c11','-Wall','-Wextra','-Werror','-O2','-fPIC','-shared',
                        '-I'+str(provider),str(file),str(provider/'sqlite_owned_gate.c'),
                        '-lsqlite3','-o',str(lib)], check=True)
        env = os.environ.copy()
        env['LD_LIBRARY_PATH'] = str(tmp)
        p = subprocess.run(['dotnet',str(dll)], env=env, cwd=tmp,
                           text=True,capture_output=True,timeout=45)
        if label == 'control':
            assert p.returncode==0 and '1039 total assertions' in p.stdout, (p.returncode,p.stdout,p.stderr)
            print('PASS original provider control')
        else:
            assert p.returncode!=0 and 'InvalidOperationException: assertion ' in p.stderr, (label,p.returncode,p.stdout,p.stderr)
            print('REJECT',label)

run(original, 'control')
for label,(before,after) in mutants.items():
    assert original.count(before)==1, (label,original.count(before))
    run(original.replace(before,after,1),label)
print(f'PASS actual .NET host mutation sensitivity: {len(mutants)}/{len(mutants)} compiled mutants rejected')
