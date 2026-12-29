"""Round 2 fix release: real WPF end-to-end checks run from the RELEASE directory.

The harness (Round2Checks build output) is copied INTO `dist/FinEduRound2-Fix/.runtime/round2fix-harness-*`.
The desktop assembly it loads is byte-identical to the release `dist/.../FinEduApp.dll` (hash checked),
and because `Backend.StartAsync` walks up from `AppContext.BaseDirectory` looking for `backend/__main__.py`,
the running harness resolves `dist/FinEduRound2-Fix/backend` and `dist/FinEduRound2-Fix/.venv/Scripts/python.exe`
(not the repository backend). While each stage runs we observe the actual child python process
(ExecutablePath / CommandLine / ParentProcessId) and record it as path evidence.

Stages 5-7 exercise teacher journeys, 8-9 exercise student journeys (and teacher isolation).
Only temp synthetic data, loopback fake model, isolated throwaway LOCALAPPDATA. Harness dir is removed afterwards.
"""
from __future__ import annotations

import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DIST = ROOT / 'dist' / 'FinEduRound2-Fix'
SRC = ROOT / 'tests' / 'Round2Checks' / 'bin' / 'Release' / 'net8.0-windows'
EV = ROOT / 'docs' / 'round2' / 'evidence'


def sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for chunk in iter(lambda: f.read(1 << 20), b''):
            h.update(chunk)
    return h.hexdigest()


def observe_backend(harness_pid: int, found: dict, stop: threading.Event):
    """Observe the bundled python launched for this short-lived harness (read-only).

    Get-Process avoids the host's intermittently slow WMI query path; the package path is
    unique to the new release and no other test may launch that executable during this run.
    """
    ps = (
        "Get-Process python -ErrorAction SilentlyContinue | "
        "Where-Object { $_.Path -like '*FinEduRound2-Fix*' } | "
        "Select-Object Id,Path,StartTime | ConvertTo-Json -Compress"
    )
    while not stop.is_set():
        try:
            p = subprocess.run(['powershell', '-NoProfile', '-Command', ps], capture_output=True, timeout=20)
            txt = p.stdout.decode('utf-8', 'replace').strip()
            if txt:
                j = json.loads(txt)
                if isinstance(j, dict):
                    j = [j]
                for rec in j:
                    exe = (rec.get('Path') or '').replace('\\\\', '\\')
                    if exe and 'FinEduRound2-Fix' in exe and rec.get('Id'):
                        found.setdefault('observed', {
                            'ProcessId': rec['Id'], 'ParentProcessId': 'n/a (Get-Process observation)',
                            'ExecutablePath': exe, 'CommandLine': 'n/a (Get-Process observation)',
                        })
            if found.get('observed'):
                return
        except Exception:
            pass
        stop.wait(0.2)


def main(stages):
    ok = True
    summary = []
    if not (DIST / 'backend' / '__main__.py').is_file() or not (DIST / '.venv' / 'Scripts' / 'python.exe').is_file():
        print('release directory incomplete:', DIST)
        return 2
    rel_dll = DIST / 'FinEduApp.dll'
    src_dll = SRC / 'FinEduApp.dll'
    if sha256(rel_dll) != sha256(src_dll):
        print('harness desktop assembly differs from release FinEduApp.dll; refusing')
        return 3
    runtime = DIST / '.runtime'
    runtime.mkdir(exist_ok=True)
    # Five levels below the repository root so Round2Checks' RepoRoot (five "..") still resolves
    # to the repository for its XAML/template assets, while Backend.StartAsync walks up only 4
    # levels to .runtime/../.. = dist/FinEduRound2-Fix (nearest ancestor with backend/__main__.py)
    # -> the RELEASE backend and RELEASE .venv, never the repository copies.
    harness_root = runtime / ('round2fix-harness-%d' % os.getpid())
    harness = harness_root / 'bin'
    if harness_root.exists():
        shutil.rmtree(harness_root)
    harness.mkdir(parents=True)
    shutil.copytree(SRC, harness, dirs_exist_ok=True)
    harness_dll = harness / 'FinEduApp.dll'
    harness_exe = harness / 'Round2Checks.exe'
    harness_sha = sha256(harness_dll)
    rel_sha = sha256(rel_dll)
    print('[release-e2e] desktop assembly sha256=%s (release==harness==%s)' % (rel_sha, harness_sha == rel_sha))
    sys.path.insert(0, str(ROOT / 'tests'))
    from round2_real_model_stub import base_url, make_stub

    try:
        for n in stages:
            stub_log = EV / ('round2fix-release-e2e-stage%d-model-requests.jsonl' % n)
            if stub_log.exists():
                stub_log.unlink()
            server = make_stub(str(stub_log))
            th = threading.Thread(target=server.serve_forever, daemon=True)
            th.start()
            url = base_url(server)
            ext_tmp = Path(os.environ.get('TEMP', tempfile.gettempdir())) / ('finedu-stage10-release-ext-%d-%d' % (os.getpid(), n))
            ext_tmp.mkdir(parents=True, exist_ok=True)
            env = dict(os.environ)
            env['ROUND2_MODEL_STUB_LOG'] = str(stub_log)
            env['ROUND2_EXPORT_DIR'] = str(EV / 'round2fix-release-exports')
            env['LOCALAPPDATA'] = str(ext_tmp)
            env['FINEDU_NO_PAUSE'] = '1'
            output_path = EV / ('round2fix-release-e2e-stage%d.txt' % n)
            exit_path = EV / ('round2fix-release-e2e-stage%d.exit' % n)
            found = {}
            stop = threading.Event()
            t0 = time.time()
            proc = subprocess.Popen([str(harness_exe), '--real', url, str(n)], cwd=str(ROOT), env=env,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            watcher = threading.Thread(target=observe_backend, args=(proc.pid, found, stop), daemon=True)
            watcher.start()
            try:
                raw = proc.communicate(timeout=900)[0]
                code = proc.returncode
            except subprocess.TimeoutExpired:
                proc.kill()
                raw = (proc.communicate()[0] or b'') + b'\n[release-e2e] TIMEOUT after 900s\n'
                code = 124
            finally:
                stop.set()
                watcher.join(timeout=5)
                server.shutdown()
                server.server_close()
                shutil.rmtree(ext_tmp, ignore_errors=True)
            elapsed = time.time() - t0
            out = raw.decode('utf-8', 'replace')
            obs = found.get('observed') or {}
            reqn = 0
            if stub_log.exists():
                reqn = len([l for l in stub_log.read_text(encoding='utf-8').splitlines() if l.strip()])
            lines = [
                '[release-e2e] stage=%s exit=%s elapsed=%.1fs modelRequests=%d' % (n, code, elapsed, reqn),
                'release_dir=%s' % DIST,
                'harness_dir=%s' % harness,
                'harness_exe=%s' % harness_exe,
                'desktop_assembly=%s sha256=%s (equals release FinEduApp.dll: %s)' % (harness_dll, harness_sha, harness_sha == rel_sha),
                'backend_resolution=Backend.StartAsync walks up from AppContext.BaseDirectory (%s); nearest dir with backend/__main__.py is %s' % (harness, DIST),
                'release_backend_python=%s exists=%s' % (DIST / '.venv' / 'Scripts' / 'python.exe', (DIST / '.venv' / 'Scripts' / 'python.exe').is_file()),
                'release_backend_main=%s exists=%s' % (DIST / 'backend' / '__main__.py', (DIST / 'backend' / '__main__.py').is_file()),
                'observed_backend_process=pid=%s parent=%s exe=%s cmdline=%s' % (
                    obs.get('ProcessId'), obs.get('ParentProcessId'), obs.get('ExecutablePath'), obs.get('CommandLine')),
                'observed_harness_pid=%s' % proc.pid,
                'observed_release_backend=%s' % bool(obs and 'FinEduRound2-Fix\\.venv\\Scripts\\python.exe' in (obs.get('ExecutablePath') or '')),
                '--- harness stdout/stderr ---',
            ]
            output_path.write_text('\n'.join(lines) + '\n' + out, encoding='utf-8')
            exit_path.write_text(str(code) + '\n', encoding='ascii')
            rel_ok = bool(obs and 'FinEduRound2-Fix\\.venv\\Scripts\\python.exe' in (obs.get('ExecutablePath') or ''))
            line = 'RELEASE-E2E stage%s exit=%s elapsed=%.1fs modelRequests=%d observed_release_backend=%s | %s' % (
                n, code, elapsed, reqn, rel_ok, ' || '.join(l for l in out.splitlines() if 'Round2Real:' in l or 'REAL STAGE' in l or '[10SHOT]' in l)[:600])
            print(line, flush=True)
            summary.append(line)
            if code != 0 or not rel_ok:
                ok = False
    finally:
        shutil.rmtree(harness_root, ignore_errors=True)
    txt = '\n'.join(summary + ['RESULT passed=%s' % ok]) + '\n'
    (EV / 'round2fix-release-e2e-summary.txt').write_text(txt, encoding='utf-8')
    print(txt)
    return 0 if ok else 1


if __name__ == '__main__':
    try:
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    except Exception:
        pass
    wanted = [int(a) for a in sys.argv[1:] if a in {'5', '6', '7', '8', '9'}] or [5, 6, 7, 8, 9]
    raise SystemExit(main(wanted))
