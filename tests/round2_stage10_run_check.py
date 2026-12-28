"""Stage 10A helper: run a desktop check executable, capture UTF-8 output + exit code into evidence.

usage: python tests/round2_stage10_run_check.py <evidence-name> <exe> [args...] [--timeout SECONDS]
Only starts the given isolated check executable; the checks themselves use temp profiles/loopback.
"""
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EVIDENCE = os.path.join(ROOT, 'docs', 'round2', 'evidence')
args = sys.argv[1:]
timeout = 1800
if '--timeout' in args:
    i = args.index('--timeout')
    timeout = int(args[i + 1])
    del args[i:i + 2]
name, exe = args[0], args[1]
rest = args[2:]
env = os.environ.copy()
env.update({
    'PYTHONUTF8': '1',
    'PYTHONIOENCODING': 'utf-8',
    'NO_PROXY': '127.0.0.1,localhost',
    'SQLITE3_DLL': 'C:/Program Files/Python312/DLLs/sqlite3.dll',
})
t0 = time.time()
try:
    p = subprocess.run([exe, *rest], cwd=ROOT, env=env, capture_output=True, timeout=timeout)
    raw = p.stdout + b'\n' + p.stderr
    code = p.returncode
except subprocess.TimeoutExpired as ex:
    raw = (ex.stdout or b'') + b'\n' + (ex.stderr or b'') + b'\nTIMEOUT\n'
    code = 124
elapsed = time.time() - t0
# The check harnesses print UTF-8 (Console.OutputEncoding = UTF8) but may contain bytes from child tools.
text = raw.decode('utf-8', errors='replace').replace('\r\n', '\n')
with open(os.path.join(EVIDENCE, name + '.txt'), 'w', encoding='utf-8', newline='\n') as f:
    f.write(text)
    f.write('\n[stage10-run] exe=%s args=%s exit=%s elapsed=%.1fs\n' % (exe, ' '.join(rest), code, elapsed))
with open(os.path.join(EVIDENCE, name + '.exit'), 'w', encoding='utf-8', newline='\n') as f:
    f.write(str(code) + '\n')
print('name=%s exit=%s elapsed=%.1fs' % (name, code, elapsed))
for line in text.splitlines()[-8:]:
    print(line[:240])
sys.exit(code)
