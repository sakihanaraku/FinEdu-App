"""Stage 10A: compare the current full Python run with baseline-python.txt by failing test id.

Parses the unittest output blocks (the baseline log was console-wrapped at 119 columns, so header
lines are joined until the dashes). Writes a human-readable comparison into docs/round2/evidence.
"""
import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EV = os.path.join(ROOT, 'docs', 'round2', 'evidence')
BASE = os.path.join(EV, 'baseline-python.txt')
NEW = os.path.join(EV, sys.argv[1] if len(sys.argv) > 1 else 'round2-python-full-stage10.txt')


def blocks(path):
    lines = open(path, encoding='utf-8', errors='replace').read().replace('\r', '').split('\n')
    starts = [i for i, l in enumerate(lines)
              if l.startswith('=' * 70) and i + 1 < len(lines) and re.match(r'(ERROR|FAIL): ', lines[i + 1])]
    out = {}
    for s, e in zip(starts, starts[1:] + [len(lines)]):
        j = s + 1
        buf = ''
        while j < len(lines) and not lines[j].startswith('-' * 70):
            buf += lines[j]
            j += 1
        m = re.match(r'(ERROR|FAIL): (.*?)(?: \((.*)\))?$', buf)
        if not m:
            continue
        raw = m.group(3) or m.group(2)
        key = raw
        if key.startswith('test_desktop_http_client'):
            key = 'tests.test_sharing_unified.UnifiedBridgeTests.test_desktop_http_client'
        body = lines[j + 1:e]
        exc = ''
        for l in body:
            ls = l.strip()
            if re.match(r'^[A-Za-z_.]*(Error|Exception|Exit|Timeout|Interrupt)[^ ]*:', ls):
                exc = ls[:240]
        out[key] = {'kind': m.group(1), 'reason': exc}
    return out


def summary_line(path):
    t = open(path, encoding='utf-8', errors='replace').read().split('\n')
    ran = next((l.strip() for l in t if l.startswith('Ran ')), '')
    failed = next((l.strip() for l in t if l.startswith(('OK', 'FAILED'))), '')
    skips = []
    for l in t:
        m = re.match(r'^(.*?) \.\.\. skipped \'(.*)\'$', l) or re.match(r'^(.*?) \.\.\. skipped$', l)
        if m:
            skips.append(l[:220])
    return ran, failed, skips


def main():
    b, n = blocks(BASE), blocks(NEW)
    br, bf, bs = summary_line(BASE)
    nr, nf, ns = summary_line(NEW)
    lines = []
    add = lines.append
    add('# Stage 10A Python 全套对比（baseline-python.txt vs %s）' % os.path.basename(NEW))
    add('')
    add('baseline : %s %s  (failing ids=%d)' % (br, bf, len(b)))
    add('current  : %s %s  (failing ids=%d)' % (nr, nf, len(n)))
    add('')
    new_only = sorted(set(n) - set(b))
    fixed = sorted(set(b) - set(n))
    shared = sorted(set(n) & set(b))
    add('## 1. 新增失败（当前失败、基线通过）: %d' % len(new_only))
    for k in new_only:
        add('  + %s | %s | %s' % (k, n[k]['kind'], n[k]['reason']))
    add('')
    add('## 2. 仍然失败（与基线相同的用例标识）: %d' % len(shared))
    for k in shared:
        add('  = %s | %s | %s' % (k, n[k]['kind'], n[k]['reason'] or b[k]['reason']))
    add('')
    add('## 3. 基线失败、当前通过: %d' % len(fixed))
    for k in fixed:
        add('  - %s | %s | baseline: %s' % (k, b[k]['kind'], b[k]['reason'][:160]))
    add('')
    add('## 4. 跳过用例')
    for s in ns:
        add('  current: ' + s)
    for s in bs:
        add('  baseline: ' + s)
    add('')
    text = '\n'.join(lines) + '\n'
    out = os.path.join(EV, 'stage10-python-comparison.txt')
    open(out, 'w', encoding='utf-8', newline='\n').write(text)
    json.dump({'baseline': b, 'current': n, 'newOnly': new_only, 'shared': shared, 'fixed': fixed},
              open(os.path.join(EV, 'stage10-python-comparison.json'), 'w', encoding='utf-8'),
              ensure_ascii=False, indent=1)
    print(text[:4000])
    print('written', out)
    return 0


if __name__ == '__main__':
    sys.exit(main())
