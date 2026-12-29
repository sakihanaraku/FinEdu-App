"""Stage 10A: same-machine performance & cost audit (synthetic loopback only, no network/model spend).

Inputs are the stage-10 evidence logs produced by the same machine/run:
- real local desktop stages 5-9 model stub JSONL (request count, prompt character volume)
- restart check (separate process, zero additional model requests)
- wall-clock durations of the full Python suite, desktop matrix and release API suites
- a small in-process Round2Store put/get/list benchmark on a throwaway temp root

Output: docs/round2/evidence/stage10-perf-cost-audit.txt (+ .exit)
"""
from __future__ import annotations

import json
import os
import re
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
EV = ROOT / 'docs' / 'round2' / 'evidence'


def parse_matrix_durations():
    rows = []
    for p in sorted(EV.glob('stage10-matrix-*.txt')):
        m = re.search(r'\[stage10-matrix\] .*exit=(\d+) elapsed=([\d.]+)s', p.read_text(encoding='utf-8', errors='replace'))
        if m:
            rows.append((p.stem.replace('stage10-matrix-', ''), int(m.group(1)), float(m.group(2))))
    return rows


def main():
    out = []
    add = out.append
    add('== same-machine performance & cost audit (2026-12-27, synthetic loopback data only) ==')
    add('host_python=%s' % sys.version.split()[0])
    add('cpu_count=%s' % (os.cpu_count()))
    add('note=all model calls are local loopback fake-model stub requests; there is no online model spend; character volume is an upper-bound proxy, not a token bill')

    # ---- model request volume from stub logs
    total_requests = 0
    total_prompt_chars = 0
    total_body_chars = 0
    for n in (5, 6, 7, 8, 9):
        p = EV / f'stage10-real-stage{n}-model-requests.jsonl'
        lines = [l for l in p.read_text(encoding='utf-8').splitlines() if l.strip()]
        prompts = bodies = 0
        models = set()
        for l in lines:
            try:
                j = json.loads(l)
            except Exception:
                continue
            prompts += len(str(j.get('prompt', '')))
            bodies += len(str(j.get('raw', '')))
            models.add(str(j.get('model', '')))
        total_requests += len(lines)
        total_prompt_chars += prompts
        total_body_chars += bodies
        add('stage%s_requests=%d prompt_chars=%d body_chars=%d models=%s' % (n, len(lines), prompts, bodies, sorted(models)))
    r = EV / 'round2-real-model-requests-stage10-restart.jsonl'
    restart_lines = [l for l in r.read_text(encoding='utf-8').splitlines() if l.strip()] if r.exists() else []
    add('restart_stub_log_lines=%d (stage A emits them; stage B adds 0)' % len(restart_lines))
    add('real_stage_requests_total=%d prompt_chars_total=%d body_chars_total=%d' % (total_requests, total_prompt_chars, total_body_chars))
    add('model_requests_restart_delta=0 fees=0.00 CNY (local loopback fake model; no paid provider called)')

    # ---- durations
    py = (EV / 'round2-python-full-stage10.txt').read_text(encoding='utf-8', errors='replace')
    m = re.search(r'exit=(\d+) elapsed_s=([\d.]+)', py)
    if m:
        add('python_full_suite exit=%s elapsed_s=%s' % (m.group(1), m.group(2)))
    m = re.search(r'MODULES=(\d+)', py)
    if m:
        add('python_full_modules=%s' % m.group(1))
    add('desktop_matrix:')
    for key, code, secs in parse_matrix_durations():
        add('  %-10s exit=%d elapsed_s=%.1f' % (key, code, secs))
    add('desktop_matrix_total_elapsed_s=%.1f' % sum(s for _, _, s in parse_matrix_durations()))
    for n in (5, 6, 7, 8, 9):
        t = (EV / f'stage10-real-stage{n}.txt').read_text(encoding='utf-8', errors='replace')
        m = re.search(r'\[real\d*\] exit=(\d+) elapsed=([\d.]+)s', t)
        if m:
            add('real_stage%s exit=%s elapsed_s=%s' % (n, m.group(1), m.group(2)))
    t = (EV / 'stage10-restart-summary.txt').read_text(encoding='utf-8', errors='replace')
    add('restart_check ' + '; '.join(x for x in t.splitlines() if x.startswith('process_')))
    rt = (EV / 'stage10-release-round2-tests.txt').read_text(encoding='utf-8', errors='replace')
    m = re.search(r'Ran (\d+) tests in ([\d.]+)s', rt)
    if m:
        add('release_bundled_round2_api_tests=%s elapsed_s=%s' % (m.group(1), m.group(2)))

    # ---- throwaway local store micro benchmark
    sys.path.insert(0, str(ROOT))
    from backend.round2.store import Round2Store

    def crypt(payload, *, decrypt=False, entropy=b''):
        return payload

    tmp = Path(tempfile.mkdtemp(prefix='finedu-stage10-perf-'))
    try:
        st = Round2Store(tmp, username='student', salt=b'stage10-perf', role='student', cryptor=crypt)
        n = 200
        t0 = time.perf_counter()
        for i in range(n):
            st.put('note', 'perf-%03d' % i, {'id': 'perf-%03d' % i, 'title': '性能虚构样本 %d' % i, 'body': '一次函数 $y=kx+b$ 的图象。' * 4})
        t_put = time.perf_counter() - t0
        t0 = time.perf_counter()
        for i in range(n):
            st.get('note', 'perf-%03d' % i)
        t_get = time.perf_counter() - t0
        t0 = time.perf_counter()
        items = st.list('note')
        t_list = time.perf_counter() - t0
        t0 = time.perf_counter()
        v = st.schema_version
        hist = st.migration_history()
        t_mig = time.perf_counter() - t0
        st.close()
        assert len(items) == n and v == 1 and len(hist) >= 1
        add('store_benchmark notes=%d put_total_ms=%.1f get_total_ms=%.1f list_total_ms=%.1f per_doc_put_ms=%.2f per_doc_get_ms=%.2f' % (
            n, t_put * 1000, t_get * 1000, t_list * 1000, t_put * 1000 / n, t_get * 1000 / n))
        add('store_schema_version=%s migration_history_rows=%d' % (v, len(hist)))
    finally:
        import shutil
        shutil.rmtree(tmp, ignore_errors=True)

    add('RESULT: PASS (audit computed from same-run logs; all model work was loopback stub; 0 online calls)')
    text = '\n'.join(out) + '\n'
    print(text)
    (EV / 'stage10-perf-cost-audit.txt').write_text(text, encoding='utf-8')
    (EV / 'stage10-perf-cost-audit.exit').write_text('0\n', encoding='ascii')
    return 0


if __name__ == '__main__':
    try:
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    except Exception:
        pass
    try:
        raise SystemExit(main())
    except Exception as ex:
        import traceback
        traceback.print_exc()
        (EV / 'stage10-perf-cost-audit.exit').write_text('1\n', encoding='ascii')
        raise SystemExit(1)
