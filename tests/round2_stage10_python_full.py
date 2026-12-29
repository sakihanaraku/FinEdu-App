"""Stage 10A: run every tests/test_*.py module in one unittest process.

Writes docs/round2/evidence/<name>.txt (UTF-8) and <name>.exit with the process exit code.
Isolated virtual data only; no real profile or online model is touched by the runner itself.
"""
import glob
import os
import shutil
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EVIDENCE = os.path.join(ROOT, 'docs', 'round2', 'evidence')
NAME = sys.argv[1] if len(sys.argv) > 1 else 'round2-python-full-stage10'


def main():
    mods = sorted('tests.' + os.path.splitext(os.path.basename(p))[0]
                  for p in glob.glob(os.path.join(ROOT, 'tests', 'test_*.py')))
    env = os.environ.copy()
    env.update({
        'PYTHONUTF8': '1',
        'PYTHONIOENCODING': 'utf-8',
        'PYTHONPATH': ROOT + os.pathsep + os.path.join(ROOT, 'tests'),
        'NO_PROXY': '127.0.0.1,localhost',
        'SQLITE3_DLL': 'C:/Program Files/Python312/DLLs/sqlite3.dll',
    })
    py = sys.executable
    t0 = time.time()
    try:
        p = subprocess.run([py, '-X', 'utf8', '-m', 'unittest', *mods], cwd=ROOT, env=env,
                           capture_output=True, timeout=3600)
        raw = p.stdout + b'\n' + p.stderr
        code = p.returncode
    except subprocess.TimeoutExpired as ex:
        raw = (ex.stdout or b'') + b'\n' + (ex.stderr or b'') + b'\nTIMEOUT\n'
        code = 124
    elapsed = time.time() - t0
    text = raw.decode('utf-8', errors='replace')
    tail = '\nMODULES=%d\nMODULES_LIST=%s\nexit=%s elapsed_s=%.1f\n' % (
        len(mods), ','.join(mods), code, elapsed)
    with open(os.path.join(EVIDENCE, NAME + '.txt'), 'w', encoding='utf-8', newline='\n') as f:
        f.write(text + tail)
    with open(os.path.join(EVIDENCE, NAME + '.exit'), 'w', encoding='utf-8', newline='\n') as f:
        f.write(str(code) + '\n')
    print('name=%s modules=%d exit=%s elapsed=%.1fs' % (NAME, len(mods), code, elapsed))
    for line in text.splitlines()[-6:]:
        print(line[:200])
    return code


if __name__ == '__main__':
    sys.exit(main())
