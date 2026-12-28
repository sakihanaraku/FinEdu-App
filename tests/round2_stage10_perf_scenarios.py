"""Stage 10A addendum: same-machine / same-synthetic-sample scenario benchmark.

Covers the requested five surfaces and reports request/response byte lengths:
  1. 欢迎区   GET /round2/bookmarks/overview?limit=4  (+ /round2/bookmarks/guidance)   HTTP (FastAPI ASGI)
  2. 目录     refs.notebook_outline(store, studio)   service call (legacy studio notebook fixture)
  3. 密集图   GET /round2/growth/map  (+ /round2/growth/feedback)                    HTTP
  4. 长历史   StudioStore.list_sessions(page, page_size=25)                          service call
  5. 回收站   GET /round2/trash                                                      HTTP
The SAME synthetic student store/root is used for every scenario (600 evidence events across
12 topics, 300 conversation bookmarks, 600 notebook entries via fixture, 600 studio sessions,
100 evidence items in trash). All data is disposable temp-dir synthetic; no network/model calls.
"""
from __future__ import annotations

import asyncio
import json
import shutil
import statistics
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
sys.path.insert(0, str(ROOT / 'tests'))

import httpx  # noqa: E402
from backend.round2 import bookmarks as bm, refs, trash  # noqa: E402
from backend.studio import StudioStore  # noqa: E402
from tests.round2_support import make_store, route_app  # noqa: E402

EV = ROOT / 'docs' / 'round2' / 'evidence'
TOPICS = ['一次函数', '二次函数', '一元二次方程', '勾股定理', '平行四边形', '相似三角形',
          '牛顿第一定律', '牛顿第二定律', '功和功率', '英语时态', '被动语态', '非谓语动词']
SUBJECTS = ['数学'] * 6 + ['物理'] * 3 + ['英语'] * 3


class NotebookStudio:
    """Read-only stand-in for the legacy StudioStore notebook list used by refs.notebook_outline."""
    def __init__(self, entries):
        self.entries = entries

    def list_entries(self, query):
        page = int(query.get('page') or 1)
        size = int(query.get('pageSize') or 20)
        rows = self.entries[(page - 1) * size: page * size]
        return {'items': rows, 'total': len(self.entries), 'hasMore': page * size < len(self.entries)}


def timed(fn, repeats=7):
    fn()  # warm-up
    samples = []
    last = None
    for _ in range(repeats):
        t0 = time.perf_counter()
        last = fn()
        samples.append((time.perf_counter() - t0) * 1000)
    return {'median_ms': round(statistics.median(samples), 2), 'min_ms': round(min(samples), 2),
            'max_ms': round(max(samples), 2), 'last': last}


def main():
    root = Path(tempfile.mkdtemp(prefix='finedu-stage10-perf-faces-'))
    history_root = root / 'history'
    history_root.mkdir()
    out = []
    add = out.append
    add('== Stage 10A addendum: scenario performance on the same machine / same synthetic sample ==')
    add('host_python=%s cpu_count=%s' % (sys.version.split()[0], __import__('os').cpu_count()))
    add('note=all measurements in-process on this machine, synthetic data only; wall-clock includes Python/ASGI/loopback overhead; response_bytes are UTF-8 JSON sizes of the actual response payload')
    try:
        store = make_store(root, role='student', username='student-perf')
        app = route_app(store)
        add('sample_root=%s (temp, deleted at end)' % 'finedu-stage10-perf-faces-*')

        async def setup_and_measure():
            transport = httpx.ASGITransport(app=app)
            async with httpx.AsyncClient(base_url='http://t', transport=transport) as c:
                # ---------- seed evidence: 600 events, 12 topics x 50 ----------
                t0 = time.perf_counter()
                for i in range(600):
                    body = {'sourceKey': 'perf-ev-%04d' % i, 'source': 'practice', 'subject': SUBJECTS[i % 12],
                            'topic': TOPICS[i % 12], 'outcome': 'correct' if i % 3 else 'wrong',
                            'question': '性能虚构题目 %04d：求一次函数/二次函数/几何或英语要点' % i,
                            'answer': '虚构作答 %04d' % i, 'difficulty': '基础'}
                    r = await c.post('/round2/evidence/events', json=body)
                    if r.status_code not in (200, 201):
                        raise RuntimeError('seed evidence failed: %s %s' % (r.status_code, r.text[:300]))
                add('seed_evidence=600 (12 topics x 50), elapsed_s=%.2f' % (time.perf_counter() - t0))

                # ---------- seed 300 conversation bookmarks (studio=None -> active) ----------
                from backend.round2.bookmarks import KIND_BOOKMARK
                for i in range(300):
                    doc = {'id': 'perf-bm-%04d' % i, 'targetKind': 'conversation', 'targetId': 'perf-sess-%04d' % i,
                           'turnId': '', 'title': '虚构欢迎书签 %04d' % i, 'subject': SUBJECTS[i % 12],
                           'topic': TOPICS[i % 12], 'preview': '虚构预览 %04d：最近会话和永久书签合并展示，不掺入今日学习。' % i,
                           'note': '', 'createdAt': '2026-12-01T08:00:%02d' % (i % 60),
                           'updatedAt': '2026-12-27T08:%02d:%02d' % (i // 60, i % 60)}
                    store.put(KIND_BOOKMARK, doc['id'], doc)

                # ---------- 1. welcome ----------
                r = await c.get('/round2/bookmarks/overview', params={'limit': 4})
                warm = r.json()
                add('welcome_overview status=%s total=%s items=%s' % (r.status_code, warm.get('total'), len(warm.get('items', []))))
                add('welcome_overview_guidance status=%s' % (await c.get('/round2/bookmarks/guidance')).status_code)
                samples = []
                for _ in range(7):
                    t0 = time.perf_counter(); r = await c.get('/round2/bookmarks/overview', params={'limit': 4}); samples.append((time.perf_counter() - t0) * 1000)
                add('welcome:/round2/bookmarks/overview?limit=4 sample=300 bookmarks median_ms=%.2f min_ms=%.2f max_ms=%.2f response_bytes=%d' % (
                    statistics.median(samples), min(samples), max(samples), len(r.content)))
                gsamples = []
                for _ in range(7):
                    t0 = time.perf_counter(); gr = await c.get('/round2/bookmarks/guidance'); gsamples.append((time.perf_counter() - t0) * 1000)
                add('welcome:/round2/bookmarks/guidance median_ms=%.2f response_bytes=%d' % (statistics.median(gsamples), len(gr.content)))

                # ---------- 3. dense growth map ----------
                r = await c.get('/round2/growth/map'); gm = r.json()
                add('growth_map status=%s nodes=%s response_bytes=%d' % (r.status_code, len(gm.get('nodes', [])), len(r.content)))
                samples = []
                for _ in range(7):
                    t0 = time.perf_counter(); r = await c.get('/round2/growth/map'); samples.append((time.perf_counter() - t0) * 1000)
                add('dense_map:/round2/growth/map sample=600 evidence/12 topics median_ms=%.2f min_ms=%.2f max_ms=%.2f response_bytes=%d' % (
                    statistics.median(samples), min(samples), max(samples), len(r.content)))
                samples = []
                for _ in range(7):
                    t0 = time.perf_counter(); r = await c.get('/round2/growth/feedback'); samples.append((time.perf_counter() - t0) * 1000)
                add('dense_map:/round2/growth/feedback median_ms=%.2f min_ms=%.2f max_ms=%.2f response_bytes=%d' % (
                    statistics.median(samples), min(samples), max(samples), len(r.content)))
                node_id = gm['nodes'][0]['id']
                t0 = time.perf_counter(); r = await c.get('/round2/growth/map/nodes/' + node_id); node_ms = (time.perf_counter() - t0) * 1000
                add('dense_map_node_detail status=%s first_node=1 node_records_ms=%.2f response_bytes=%d' % (r.status_code, node_ms, len(r.content)))
                samples = []
                for _ in range(7):
                    t0 = time.perf_counter(); r = await c.get('/round2/evidence/events'); samples.append((time.perf_counter() - t0) * 1000)
                add('evidence_list:/round2/evidence/events median_ms=%.2f response_bytes=%d' % (statistics.median(samples), len(r.content)))

                # ---------- 5. recycle bin: move 100 evidence docs into trash, then list ----------
                t0 = time.perf_counter()
                moved = 0
                for i in range(100):
                    try:
                        trash.move_to_trash(store, source_kind='evidence', source_id='perf-ev-%04d' % i, now=None)
                        moved += 1
                    except Exception as ex:
                        add('trash_move_warn i=%d %s' % (i, type(ex).__name__)); break
                add('seed_trash moved=%d elapsed_s=%.2f' % (moved, time.perf_counter() - t0))
                r = await c.get('/round2/trash'); tj = r.json()
                add('trash_list status=%s items=%s response_bytes=%d' % (r.status_code, len(tj.get('items', [])), len(r.content)))
                samples = []
                for _ in range(7):
                    t0 = time.perf_counter(); r = await c.get('/round2/trash'); samples.append((time.perf_counter() - t0) * 1000)
                add('recycle_bin:/round2/trash sample=100 trashed evidence median_ms=%.2f min_ms=%.2f max_ms=%.2f response_bytes=%d' % (
                    statistics.median(samples), min(samples), max(samples), len(r.content)))

        asyncio.run(setup_and_measure())

        # ---------- 2. notebook directory (600 entries via read-only fixture studio) ----------
        entries = []
        for i in range(600):
            subj = SUBJECTS[i % 12]; topic = TOPICS[i % 12]
            entries.append({'id': 'perf-nb-%04d' % i, 'subject': subj, 'knowledge': topic,
                            'plainText': '性能虚构摘录 %04d：%s 的要点、例题与易错点。' % (i, topic),
                            'blocks': [{'type': 'paragraph', 'text': '性能虚构摘录正文 %04d' % i}],
                            'note': ('虚构备注 %d' % i) if i % 4 == 0 else '', 'mastery': 'unmarked', 'tags': ['重点'] if i % 5 == 0 else [],
                            'createdAt': '2026-12-01T08:00:00Z', 'updatedAt': '2026-12-01T08:00:00Z'})
        nb = timed(lambda: refs.notebook_outline(store, NotebookStudio(entries)))
        nbjson = json.dumps(nb['last'], ensure_ascii=False).encode('utf-8')
        add('directory:refs.notebook_outline sample=600 entries/12 subjects median_ms=%s min_ms=%s max_ms=%s response_bytes=%d total=%s pagesScanned=%s' % (
            nb['median_ms'], nb['min_ms'], nb['max_ms'], len(nbjson), nb['last'].get('total'), nb['last'].get('pagesScanned')))

        # ---------- 4. long history: 600 studio sessions, page 24 x 25 ----------
        studio = StudioStore(history_root, username='student-perf', salt=b'stage10-perf-history', role='student')
        t0 = time.perf_counter()
        for i in range(600):
            studio.create_session({'title': '性能虚构历史会话 %04d' % i, 'subject': SUBJECTS[i % 12], 'topic': TOPICS[i % 12]})
        add('seed_history sessions=600 elapsed_s=%.2f' % (time.perf_counter() - t0))
        h = timed(lambda: studio.list_sessions(24, 25))
        hj = json.dumps(h['last'], ensure_ascii=False).encode('utf-8')
        add('long_history:StudioStore.list_sessions(page=24,pageSize=25) sample=600 sessions median_ms=%s min_ms=%s max_ms=%s response_bytes=%d total=%s hasMore=%s pageItems=%s' % (
            h['median_ms'], h['min_ms'], h['max_ms'], len(hj), h['last'].get('total'), h['last'].get('hasMore'), len(h['last'].get('items', []))))
        h1 = timed(lambda: studio.list_sessions(1, 25))
        add('long_history:StudioStore.list_sessions(page=1,pageSize=25) median_ms=%s response_bytes=%d' % (
            h1['median_ms'], len(json.dumps(h1['last'], ensure_ascii=False).encode('utf-8'))))
        add('RESULT: PASS (5 requested surfaces measured; response_bytes recorded; synthetic temp sample)')
    finally:
        shutil.rmtree(root, ignore_errors=True)

    text = '\n'.join(out) + '\n'
    print(text)
    (EV / 'stage10-perf-scenarios.txt').write_text(text, encoding='utf-8')
    (EV / 'stage10-perf-scenarios.exit').write_text('0\n', encoding='ascii')
    return 0


if __name__ == '__main__':
    try:
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    except Exception:
        pass
    try:
        raise SystemExit(main())
    except Exception:
        import traceback
        traceback.print_exc()
        (EV / 'stage10-perf-scenarios.exit').write_text('1\n', encoding='ascii')
        raise SystemExit(1)
