import json
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

from backend import knowledge_graph as kg
from backend import learning_coach as lc
from tests.test_coach import _seed


def _dt(day: str, hour: int = 15) -> datetime:
    year, month, date_ = (int(part) for part in day.split('-'))
    return datetime(year, month, date_, hour, 0, tzinfo=timezone(timedelta(hours=8)))


def _write_pack(directory: Path, name: str, pack: dict) -> Path:
    directory.mkdir(parents=True, exist_ok=True)
    path = directory / name
    path.write_text(json.dumps(pack, ensure_ascii=False), encoding='utf-8')
    return path


def _pack(pack_id='mini', subject='数学', concepts=None, edges=None, version=2):
    return {'id': pack_id, 'version': version, 'title': '迷你图谱', 'subject': subject,
            'concepts': concepts if concepts is not None else [
                {'name': '甲', 'summary': '甲概念', 'keyPoints': ['甲要点'], 'aliases': ['甲别名']}],
            'edges': edges or []}


class KnowledgeGraphPackTests(unittest.TestCase):
    def test_bundled_pack_is_valid_and_larger_than_the_old_constant(self):
        summary = kg.validate_graph()
        self.assertTrue(summary['ok'])
        self.assertEqual(summary['packs'], ['math-junior', 'physics-junior', 'chemistry-junior'])
        self.assertGreaterEqual(summary['concepts'], 110)
        self.assertGreater(summary['prerequisiteEdges'], summary['concepts'] - 1)
        self.assertGreaterEqual(summary['relatedEdges'], 3)
        self.assertEqual(summary['subjects'], ['数学', '物理', '化学'])
        self.assertEqual(set(summary['strands']), {
            '数与代数', '图形与几何', '统计与概率',
            '力学', '声与光', '热学', '电与磁', '能源与可持续发展',
            '科学探究与化学实验', '身边的化学物质', '物质构成的奥秘', '物质的化学变化', '化学与社会发展'})
        self.assertIn('九年级下', summary['stages'])
        self.assertIn('八年级上', summary['stages'])
        self.assertEqual(len(summary['revision']), 12)
        meta = {item['name']: item for item in summary['subjectMeta']}
        self.assertEqual(list(meta), ['数学', '物理', '化学'])
        self.assertEqual((meta['数学']['concepts'], meta['物理']['concepts'], meta['化学']['concepts']),
                         (47, 42, 29))
        self.assertEqual(meta['物理']['title'], '初中物理知识图谱')
        self.assertEqual(meta['化学']['sources'], ['builtin'])
        self.assertEqual(meta['物理']['stages'], ['八年级上', '八年级下', '九年级上', '九年级下'])
        self.assertIn('力学', meta['物理']['strands'])
        self.assertIn('物质构成的奥秘', meta['化学']['strands'])

    def test_concepts_are_complete_and_acyclic(self):
        graph = kg.load_graph()
        self.assertEqual(len(graph.concepts), len(lc.CONCEPTS))
        for concept in graph.concepts:
            self.assertTrue(concept.summary, concept.name)
            self.assertTrue(concept.key_points, concept.name)
            self.assertTrue(concept.subject, concept.name)
            self.assertIn(concept.generator, kg.ALLOWED_GENERATORS)
            for prereq in concept.prereqs:
                self.assertIn(prereq, graph.by_name, concept.name)
                self.assertNotEqual(prereq, concept.name)
        self.assertIn('勾股定理', graph.by_name)
        self.assertIn('平行线', graph.aliases)
        self.assertEqual(graph.by_name['勾股定理'].prereqs, ('三角形', '平方根'))
        # 名称、别名不冲突；先修链无环（加载时已校验，这里再确认祖先顺序）。
        self.assertEqual(lc._ancestors('勾股定理'), ['线段与角', '三角形', '平方根'])
        self.assertIn('勾股定理', lc._dependents('平方根'))
        # 每个学科的先修边都落在本学科内，相关边与先修边分开统计。
        for concept in graph.concepts:
            for prereq in concept.prereqs:
                self.assertEqual(graph.by_name[prereq].subject, concept.subject, concept.name)
        self.assertEqual(graph.by_name['透镜'].prereqs, ('光的折射',))
        self.assertEqual(graph.by_name['欧姆定律'].prereqs, ('电压', '电阻'))
        self.assertEqual(graph.by_name['中和反应'].prereqs, ('常见的酸', '常见的碱'))
        self.assertIn('水', ''.join(graph.by_name['水的组成'].key_points))
        self.assertIn('比热', ''.join(graph.by_name['比热容'].key_points))

    def test_resolve_and_match_concept_report_confidence(self):
        self.assertEqual(lc.resolve_concept('负数移项'), '负数移项')
        self.assertEqual(lc.resolve_concept('移项要变号'), '移项')
        self.assertEqual(lc.resolve_concept('用配方法解一元二次方程'), '一元二次方程')
        self.assertEqual(lc.resolve_concept('平行线'), '相交线与平行线')
        self.assertEqual(lc.resolve_concept('抽样调查'), '数据的收集与整理')
        self.assertEqual(lc.resolve_concept('自定义专题'), '自定义专题')
        self.assertEqual(lc.resolve_concept('  '), '')
        self.assertEqual(lc.match_concept('负数移项'),
                         {'concept': '负数移项', 'confidence': 1.0, 'method': 'exact'})
        self.assertEqual(lc.match_concept('平行线')['method'], 'alias')
        self.assertEqual(lc.match_concept('平行线')['confidence'], 0.95)
        self.assertEqual(lc.match_concept('用配方法解一元二次方程')['method'], 'substring')
        self.assertEqual(lc.match_concept('自定义专题')['confidence'], 0.0)
        # 跨学科的自由文本同样能归到对应学科的概念。
        self.assertEqual(lc.resolve_concept('速率'), '速度')
        self.assertEqual(lc.resolve_concept('欧姆定律'), '欧姆定律')
        self.assertEqual(lc.resolve_concept('电解水'), '水的组成')
        self.assertEqual(lc.match_concept('合金'),
                         {'concept': '金属材料', 'confidence': 0.95, 'method': 'alias'})
        self.assertEqual(lc._CONCEPTS[lc.resolve_concept('速率')].subject, '物理')
        self.assertEqual(lc._CONCEPTS[lc.resolve_concept('电解水')].subject, '化学')

    def test_graph_view_exposes_stage_strand_and_typed_edges(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            graph = lc.graph_view(root, '勾股定理', now=_dt('2026-12-25'))
            nodes = {node['id']: node for node in graph['nodes']}
            self.assertIn('勾股定理', nodes)
            self.assertEqual(nodes['勾股定理']['stage'], '八年级上')
            self.assertEqual(nodes['勾股定理']['strand'], '图形与几何')
            self.assertEqual(nodes['勾股定理']['prerequisites'], ['三角形', '平方根'])
            edges = {(edge['from'], edge['to'], edge['type']) for edge in graph['edges']}
            self.assertIn(('三角形', '勾股定理', 'prerequisite'), edges)
            self.assertIn(('一次函数', '一元一次方程', 'related'), edges)
            self.assertIn(('等式性质', '移项', 'prerequisite'), edges)
            trace = [row['name'] for row in graph['trace']]
            self.assertEqual(trace[-1], '勾股定理')
            self.assertLess(trace.index('平方根'), trace.index('勾股定理'))
            self.assertLess(trace.index('三角形'), trace.index('勾股定理'))
            self.assertIn('先补齐前置', graph['advice'])
            self.assertEqual(graph['meta']['revision'], lc.graph_meta()['revision'])
            self.assertEqual(graph['meta']['packs'], ['math-junior', 'physics-junior', 'chemistry-junior'])
            self.assertEqual(graph['subject'], '')
            self.assertEqual([item['name'] for item in graph['subjects']], ['数学', '物理', '化学'])

    def test_graph_view_filters_by_subject(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            graph = lc.graph_view(root, subject='物理', now=_dt('2026-12-25'))
            self.assertEqual(graph['subject'], '物理')
            self.assertTrue(graph['nodes'])
            self.assertEqual({node['subject'] for node in graph['nodes']}, {'物理'})
            self.assertEqual(len(graph['nodes']), 42)
            ids = {node['id'] for node in graph['nodes']}
            self.assertIn('欧姆定律', ids)
            self.assertNotIn('勾股定理', ids)
            edges = {(edge['from'], edge['to'], edge['type']) for edge in graph['edges']}
            self.assertIn(('电压', '欧姆定律', 'prerequisite'), edges)
            self.assertIn(('密度', '比热容', 'related'), edges)
            self.assertTrue(all(edge['from'] in ids and edge['to'] in ids for edge in graph['edges']))
            physics = next(item for item in graph['subjects'] if item['name'] == '物理')
            self.assertEqual((physics['concepts'], physics['edges']), (42, 49))
            self.assertEqual(physics['title'], '初中物理知识图谱')
            math = next(item for item in graph['subjects'] if item['name'] == '数学')
            self.assertGreaterEqual(math['learned'], 1)  # 种子数据里的数学概念已计入已学
            focused = lc.graph_view(root, '透镜', subject='物理', now=_dt('2026-12-25'))
            self.assertEqual([row['name'] for row in focused['trace']],
                             ['光的直线传播', '光的折射', '透镜'])
            self.assertIn('先补齐前置', focused['advice'])
            chem = lc.graph_view(root, subject='化学', now=_dt('2026-12-25'))
            self.assertEqual({node['subject'] for node in chem['nodes']}, {'化学'})
            self.assertEqual(len(chem['nodes']), 29)
            # 未知学科直接拒绝；全部视图仍保留学习档案里的自定义知识点。
            with self.assertRaises(lc.CoachError) as caught:
                lc.graph_view(root, subject='生物')
            self.assertEqual((caught.exception.message, caught.exception.status), ('未知学科，请重新选择。', 422))
            with self.assertRaises(lc.CoachError):
                lc.graph_view(root, subject=['物理'])
            # 聚焦另一个学科的知识点时，当前学科视图不会泄露该节点。
            other = lc.graph_view(root, '勾股定理', subject='物理', now=_dt('2026-12-25'))
            self.assertEqual(other['focus'], '勾股定理')
            self.assertEqual(other['trace'], [])

    def test_new_pack_can_be_added_without_code_changes(self):
        with tempfile.TemporaryDirectory() as folder:
            directory = Path(folder)
            _write_pack(directory, 'a.json', _pack('pack-a', '数学', [
                {'name': '新概念', 'summary': '一个新概念', 'keyPoints': ['要点'], 'aliases': ['新别名'],
                 'strand': '数与代数', 'stage': '七年级上'},
            ]))
            _write_pack(directory, 'b.json', _pack('pack-b', '物理', [
                {'name': '速度', 'summary': '路程与时间之比', 'keyPoints': ['v=s/t'], 'aliases': ['速率']},
            ], edges=[{'from': '新概念', 'to': '速度', 'type': 'prerequisite'},
                      {'from': '新概念', 'to': '速度', 'type': 'related'}]))
            graph = kg.load_graph(directory)
            self.assertEqual(graph.packs, ('pack-a', 'pack-b'))
            self.assertEqual(graph.subjects, ('数学', '物理'))
            self.assertEqual(graph.by_name['速度'].prereqs, ('新概念',))
            self.assertIn('新概念', graph.by_name['速度'].related)
            self.assertEqual(kg.find_concept(graph, '速率'), '速度')
            self.assertEqual(len(graph.order), 2)
            self.assertEqual([item['sources'] for item in graph.subject_meta], [['builtin'], ['builtin']])

    def test_course_packs_merge_through_extra_dirs_and_keep_provenance(self):
        with tempfile.TemporaryDirectory() as folder:
            course = Path(folder) / 'course'
            _write_pack(course, 'school.json', {
                'id': 'school-math', 'version': 2, 'title': '校本数学专题', 'subject': '数学',
                'order': 9, 'source': 'course', 'description': '教师从教材中确认的校本专题。',
                'strands': ['数与代数'], 'stages': ['七年级上'],
                'concepts': [
                    {'name': '校本应用题', 'summary': '结合校园情境的列方程应用题。',
                     'keyPoints': ['找等量关系', '设未知数', '检验答案'], 'aliases': ['校园应用题'],
                     'strand': '数与代数', 'stage': '七年级上'},
                ],
                'edges': [{'from': '一元一次方程', 'to': '校本应用题', 'type': 'prerequisite'}],
            })
            graph = kg.load_graph(extra_dirs=[course, Path(folder) / 'missing'])
            self.assertEqual(graph.packs, ('math-junior', 'physics-junior', 'chemistry-junior', 'school-math'))
            self.assertEqual(graph.by_name['校本应用题'].prereqs, ('一元一次方程',))
            math = next(item for item in graph.subject_meta if item['name'] == '数学')
            self.assertEqual(math['packs'], ['math-junior', 'school-math'])
            self.assertEqual(math['sources'], ['builtin', 'course'])
            self.assertEqual(math['concepts'], 48)
            self.assertEqual(math['title'], '初中数学知识图谱、校本数学专题')
            # 仅含课程包的目录也能独立加载（不依赖内置目录）。
            solo = Path(folder) / 'solo'
            _write_pack(solo, 'info.json', {
                'id': 'info-tech', 'version': 2, 'title': '信息科技课程图谱', 'subject': '信息科技',
                'order': 10, 'source': 'course',
                'concepts': [
                    {'name': '数据编码', 'summary': '用二进制表示文字、图像与声音。',
                     'keyPoints': ['二进制', '编码与解码', '数据压缩']},
                ],
                'edges': [],
            })
            standalone = kg.load_graph(solo)
            self.assertEqual(standalone.subjects, ('信息科技',))
            self.assertEqual(standalone.packs, ('info-tech',))
            self.assertEqual(standalone.subject_meta[0]['sources'], ['course'])
            # 两个目录里出现同一个数据包 id 会被拒绝。
            with self.assertRaises(kg.GraphError) as caught:
                kg.load_graph(extra_dirs=[course, course])
            self.assertIn('重复', str(caught.exception))

    def test_invalid_packs_are_rejected_with_clear_errors(self):
        cases = []
        with tempfile.TemporaryDirectory() as folder:
            base = Path(folder)
            _write_pack(base / 'cycle', 'x.json', _pack('cycle', '数学', [
                {'name': 'A', 'summary': 'a', 'keyPoints': ['a']},
                {'name': 'B', 'summary': 'b', 'keyPoints': ['b']}],
                edges=[{'from': 'A', 'to': 'B', 'type': 'prerequisite'},
                       {'from': 'B', 'to': 'A', 'type': 'prerequisite'}]))
            _write_pack(base / 'missing', 'x.json', _pack('missing', '数学', edges=[
                {'from': '甲', 'to': '不存在', 'type': 'prerequisite'}]))
            _write_pack(base / 'alias', 'x.json', _pack('alias', '数学', [
                {'name': '甲', 'summary': 'a', 'keyPoints': ['a'], 'aliases': ['乙']},
                {'name': '乙', 'summary': 'b', 'keyPoints': ['b']}]))
            _write_pack(base / 'version', 'x.json', _pack('version', version=99))
            _write_pack(base / 'generator', 'x.json', _pack('generator', concepts=[
                {'name': '甲', 'summary': 'a', 'keyPoints': ['a'], 'generator': 'magic'}]))
            _write_pack(base / 'self', 'x.json', _pack('self', edges=[
                {'from': '甲', 'to': '甲', 'type': 'prerequisite'}]))
            _write_pack(base / 'edge', 'x.json', _pack('edge', edges=[
                {'from': '甲', 'to': '甲', 'type': 'unknown'}]))
            bad_source = _pack('source', '数学')
            bad_source['source'] = 'magic'
            _write_pack(base / 'source', 'x.json', bad_source)
            bad_strand = _pack('strand', '数学', [
                {'name': '甲', 'summary': 'a', 'keyPoints': ['a'], 'strand': '图形与几何'}])
            bad_strand['strands'] = ['数与代数']
            _write_pack(base / 'strand', 'x.json', bad_strand)
            bad_stage = _pack('stage', '数学', [
                {'name': '甲', 'summary': 'a', 'keyPoints': ['a'], 'stage': '七年级上'}])
            bad_stage['stages'] = ['八年级上']
            _write_pack(base / 'stage', 'x.json', bad_stage)
            for name, expected in (('cycle', '环'), ('missing', '不存在'), ('alias', '冲突'),
                                   ('version', '版本'), ('generator', '未知生成器'), ('self', '自身'),
                                   ('edge', '未知边类型'), ('source', 'source 不受支持'),
                                   ('strand', '未在数据包 strands 中声明'),
                                   ('stage', '未在数据包 stages 中声明')):
                with self.subTest(case=name):
                    with self.assertRaises(kg.GraphError) as caught:
                        kg.load_graph(base / name)
                    self.assertIn(expected, str(caught.exception))
            with self.assertRaises(kg.GraphError):
                kg.load_graph(base / 'does-not-exist')


if __name__ == '__main__':
    unittest.main()
