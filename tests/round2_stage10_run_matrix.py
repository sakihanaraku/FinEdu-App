"""Stage 10A: run the whole desktop matrix sequentially and capture UTF-8 evidence per project.

usage: python tests/round2_stage10_run_matrix.py [name-filter ...]
Each check executable is the built Release binary (see round2-stage10-desktop-build-final.txt).
"""
import os
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EV = os.path.join(ROOT, 'docs', 'round2', 'evidence')

MATRIX = [
    ('motion', 'MotionChecks', [], 1800),
    ('quote', 'QuoteChecks', [], 900),
    ('desktop', 'DesktopChecks', [], 1200),
    ('excerpt', 'ExcerptChecks', [], 600),
    ('teaching', 'TeachingChecks', [], 900),
    ('drawer', 'DrawerChecks', [], 900),
    ('studio', 'StudioChecks', [], 900),
    ('study', 'StudyChecks', [], 1200),
    ('studybrief', 'StudyBriefChecks', [], 600),
    ('round2', 'Round2Checks', [], 3000),
]


def find_exe(name):
    for tfm in ('net8.0-windows', 'net8.0'):
        p = os.path.join(ROOT, 'tests', name, 'bin', 'Release', tfm, name + '.exe')
        if os.path.isfile(p):
            return p
    raise FileNotFoundError(name)


def main():
    wanted = [a.lower() for a in sys.argv[1:]]
    env = os.environ.copy()
    env.update({'PYTHONUTF8': '1', 'PYTHONIOENCODING': 'utf-8',
                'NO_PROXY': '127.0.0.1,localhost',
                'SQLITE3_DLL': 'C:/Program Files/Python312/DLLs/sqlite3.dll'})
    results = []
    for key, name, args, timeout in MATRIX:
        if wanted and key not in wanted:
            continue
        exe = find_exe(name)
        out_name = 'stage10-matrix-' + key
        # Every check gets a throwaway LOCALAPPDATA so no legacy harness (MotionChecks in
        # particular constructs an unauthenticated Backend) can ever read/write the real profile.
        profile = tempfile.mkdtemp(prefix='finedu-stage10-matrix-')
        os.makedirs(os.path.join(profile, 'FinEduApp'), exist_ok=True)
        run_env = dict(env)
        run_env['LOCALAPPDATA'] = profile
        t0 = time.time()
        try:
            p = subprocess.run([exe, *args], cwd=ROOT, env=run_env, capture_output=True, timeout=timeout)
            raw = p.stdout + b'\n' + p.stderr
            code = p.returncode
        except subprocess.TimeoutExpired as ex:
            raw = (ex.stdout or b'') + b'\n' + (ex.stderr or b'') + b'\nTIMEOUT\n'
            code = 124
        elapsed = time.time() - t0
        text = raw.decode('utf-8', errors='replace').replace('\r\n', '\n')
        shutil.rmtree(profile, ignore_errors=True)
        with open(os.path.join(EV, out_name + '.txt'), 'w', encoding='utf-8', newline='\n') as f:
            f.write(text)
            f.write('\n[stage10-matrix] exe=%s args=%s exit=%s elapsed=%.1fs localappdata=isolated-temp\n' % (exe, ' '.join(args), code, elapsed))
        with open(os.path.join(EV, out_name + '.exit'), 'w', encoding='utf-8', newline='\n') as f:
            f.write(str(code) + '\n')
        summary = [l for l in text.splitlines() if ('passed' in l and 'failed' in l) or l.startswith('FAIL')]
        print('%-10s exit=%-3s %6.1fs | %s' % (key, code, elapsed, ' || '.join(s[:260] for s in summary[-6:])), flush=True)
        results.append((key, code))
    print('MATRIX_RESULT ' + ' '.join('%s=%s' % r for r in results))
    return 0 if all(c == 0 for _, c in results) else 1


if __name__ == '__main__':
    try:
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    except Exception:
        pass
    sys.exit(main())
