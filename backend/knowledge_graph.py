"""版本化知识图谱数据包：加载、校验与多学科扩展。

知识网络不再写死在代码里，而是放在 ``backend/data/knowledge/*.json`` 的数据包中：

* 每个数据包声明 ``id`` / ``version`` / ``title`` / ``subject`` 与若干 ``concepts``、``edges``，
  可选 ``order``（学科排序）、``description``、``source``（``builtin`` 内置 / ``course`` 课程专属）、
  ``strands`` / ``stages``（声明的领域与学段）；
* 概念（节点）带 ``name``、``summary``、``keyPoints``、``aliases``、``generator``，以及可选的
  ``strand``（领域，如「数与代数」）与 ``stage``（学段，如「七年级上」）；
* 边是有类型的：``prerequisite``（先修，有向）与 ``related``（相关，无向）；
* 加载时校验：字段完整、名称唯一、别名不冲突、边两端存在、先修关系无环；
  数据包声明了 ``strands`` / ``stages`` 时，概念的 ``strand`` / ``stage`` 必须落在声明范围内；
* 同一 ``subject`` 的多个数据包合并为一个学科；``Graph.subject_meta`` 给出每个学科的标题、
  说明、数据包、知识点数、边数、学段、领域与修订号，供前端做学科切换。

新增学科或知识点只需追加一个 JSON 数据包（或往现有数据包追加节点/边），代码无需改动。
"""

from __future__ import annotations

import hashlib
import json
import re
from dataclasses import dataclass
from pathlib import Path

DATA_DIR = Path(__file__).resolve().parent / 'data' / 'knowledge'
SUPPORTED_VERSION = 2
EDGE_TYPES = ('prerequisite', 'related')
ALLOWED_GENERATORS = ('bank', 'linear', 'ineq', 'distribute', 'delta', 'complete', 'factor', 'formula')
MAX_PACK_BYTES = 512 * 1024
_NAME_RE = re.compile(r'^\S.{0,39}$')


class GraphError(ValueError):
    """Raised when a knowledge-graph data pack is malformed."""


@dataclass(frozen=True)
class Concept:
    name: str
    prereqs: tuple[str, ...]
    subject: str
    summary: str
    key_points: tuple[str, ...]
    aliases: tuple[str, ...] = ()
    generator: str = 'bank'
    stage: str = ''
    strand: str = ''
    related: tuple[str, ...] = ()


@dataclass(frozen=True)
class Graph:
    concepts: tuple[Concept, ...]
    edges: tuple[dict, ...]
    order: tuple[str, ...]
    by_name: dict
    aliases: dict
    subjects: tuple[str, ...]
    subject_meta: tuple[dict, ...]
    strands: tuple[str, ...]
    stages: tuple[str, ...]
    packs: tuple[str, ...]
    revision: str


def _text(value, limit: int) -> str:
    if not isinstance(value, str):
        raise GraphError('文本字段必须是字符串。')
    text = re.sub(r'\s+', ' ', value).strip()
    if len(text) > limit:
        raise GraphError(f'文本字段过长（上限 {limit}）：{text[:20]}…')
    return text


def _text_list(value, limit: int, item_limit: int, *, allow_empty: bool = True) -> tuple[str, ...]:
    if not isinstance(value, list):
        raise GraphError('列表字段必须是数组。')
    if not allow_empty and not value:
        raise GraphError('列表字段不能为空。')
    if len(value) > limit:
        raise GraphError(f'列表字段最多 {limit} 项。')
    rows = [_text(item, item_limit) for item in value]
    return tuple(item for item in rows if item)


def _parse_pack(path: Path) -> dict:
    raw = path.read_bytes()
    if len(raw) > MAX_PACK_BYTES:
        raise GraphError(f'数据包 {path.name} 超过 {MAX_PACK_BYTES} 字节上限。')
    try:
        data = json.loads(raw.decode('utf-8'))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise GraphError(f'数据包 {path.name} 不是有效的 UTF-8 JSON：{exc}') from None
    if not isinstance(data, dict):
        raise GraphError(f'数据包 {path.name} 顶层必须是对象。')
    version = data.get('version')
    if version != SUPPORTED_VERSION:
        raise GraphError(f'数据包 {path.name} 版本不受支持：{version!r}（需要 {SUPPORTED_VERSION}）。')
    pack_id = _text(data.get('id'), 60)
    title = _text(data.get('title'), 80)
    subject = _text(data.get('subject'), 30)
    description = _text(data.get('description') or '', 240)
    order = data.get('order', 0)
    if type(order) is not int or not -1000 <= order <= 1000:
        raise GraphError(f'数据包 {path.name} 的 order 必须是整数。')
    source = data.get('source', 'builtin')
    if source not in ('builtin', 'course'):
        raise GraphError(f'数据包 {path.name} 的 source 不受支持：{source!r}（仅 builtin / course）。')
    strands = _text_list(data.get('strands', []), 12, 20)
    stages = _text_list(data.get('stages', []), 12, 20)
    concepts = data.get('concepts')
    edges = data.get('edges', [])
    if not isinstance(concepts, list) or not concepts:
        raise GraphError(f'数据包 {path.name} 缺少 concepts 数组。')
    if not isinstance(edges, list):
        raise GraphError(f'数据包 {path.name} 的 edges 必须是数组。')
    return {'path': path, 'id': pack_id, 'title': title, 'subject': subject,
            'description': description, 'order': order, 'source': source,
            'strands': strands, 'stages': stages, 'concepts': concepts,
            'edges': edges, 'raw': raw}


def _parse_concept(raw, pack: dict, index: int) -> Concept:
    where = f'{pack["id"]}#concepts[{index}]'
    if not isinstance(raw, dict):
        raise GraphError(f'{where} 必须是对象。')
    name = _text(raw.get('name', raw.get('id')), 40)
    if not name or not _NAME_RE.fullmatch(name):
        raise GraphError(f'{where} 缺少合法的 name。')
    if raw.get('id') not in (None, name):
        raise GraphError(f'{where} 的 id 必须与 name 一致（当前 {raw.get("id")!r} ≠ {name!r}）。')
    summary = _text(raw.get('summary'), 240)
    if not summary:
        raise GraphError(f'{where}「{name}」缺少 summary。')
    key_points = _text_list(raw.get('keyPoints', raw.get('key_points', [])), 8, 120, allow_empty=False)
    aliases = _text_list(raw.get('aliases', []), 8, 40)
    if name in aliases:
        raise GraphError(f'{where}「{name}」的别名不能与名称相同。')
    generator = raw.get('generator', 'bank')
    if generator not in ALLOWED_GENERATORS:
        raise GraphError(f'{where}「{name}」使用了未知生成器 {generator!r}。')
    stage = _text(raw.get('stage', ''), 20)
    strand = _text(raw.get('strand', ''), 20)
    return Concept(name=name, prereqs=(), subject=pack['subject'], summary=summary,
                   key_points=key_points, aliases=aliases, generator=generator,
                   stage=stage, strand=strand, related=())


def load_graph(data_dir=None, *, extra_dirs=(), allowed_generators=ALLOWED_GENERATORS) -> Graph:
    """Load and validate every ``*.json`` pack in ``data_dir`` plus optional ``extra_dirs``.

    ``data_dir`` defaults to the bundled directory and must exist; ``extra_dirs`` are optional
    (for example a teacher-published course pack directory) and are skipped when absent.
    All packs are merged into one graph; pack ids must be unique across directories.
    """
    primary = Path(data_dir) if data_dir is not None else DATA_DIR
    if not primary.is_dir():
        raise GraphError(f'知识图谱数据目录不存在：{primary}')
    directories = [primary] + [Path(item) for item in extra_dirs]
    packs: list[dict] = []
    for directory in directories:
        if not directory.is_dir():
            continue
        paths = sorted(directory.glob('*.json'))
        if not paths and directory == primary:
            raise GraphError(f'知识图谱数据目录为空：{directory}')
        packs.extend(_parse_pack(path) for path in paths)
    if not packs:
        raise GraphError(f'知识图谱数据目录为空：{primary}')
    packs.sort(key=lambda pack: (pack['order'], pack['path'].name))
    seen_packs: set[str] = set()
    for pack in packs:
        if pack['id'] in seen_packs:
            raise GraphError(f'数据包 id 重复：{pack["id"]}')
        seen_packs.add(pack['id'])
    raw_concepts: list[tuple[Concept, str]] = []
    raw_edges: list[tuple[str, str, str, str]] = []
    subjects: list[str] = []
    strands: list[str] = []
    stages: list[str] = []
    revision = hashlib.sha256()
    for pack in packs:
        revision.update(pack['raw'])
        if pack['subject'] not in subjects:
            subjects.append(pack['subject'])
        seen_names: set[str] = set()
        for index, raw in enumerate(pack['concepts']):
            concept = _parse_concept(raw, pack, index)
            where = f'{pack["id"]}#concepts[{index}]'
            if pack['strands'] and concept.strand not in pack['strands']:
                raise GraphError(f'{where}「{concept.name}」的 strand {concept.strand!r} 未在数据包 strands 中声明。')
            if pack['stages'] and concept.stage not in pack['stages']:
                raise GraphError(f'{where}「{concept.name}」的 stage {concept.stage!r} 未在数据包 stages 中声明。')
            if concept.name in seen_names:
                raise GraphError(f'数据包 {pack["id"]} 中概念重复：{concept.name}')
            seen_names.add(concept.name)
            if concept.generator not in allowed_generators:
                raise GraphError(f'「{concept.name}」的生成器 {concept.generator} 未注册。')
            raw_concepts.append((concept, pack['id']))
            if concept.strand and concept.strand not in strands:
                strands.append(concept.strand)
            if concept.stage and concept.stage not in stages:
                stages.append(concept.stage)
        for index, raw in enumerate(pack['edges']):
            where = f'{pack["id"]}#edges[{index}]'
            if not isinstance(raw, dict):
                raise GraphError(f'{where} 必须是对象。')
            source = _text(raw.get('from', raw.get('source')), 40)
            target = _text(raw.get('to', raw.get('target')), 40)
            edge_type = raw.get('type', 'prerequisite')
            if edge_type not in EDGE_TYPES:
                raise GraphError(f'{where} 使用了未知边类型 {edge_type!r}。')
            if not source or not target:
                raise GraphError(f'{where} 缺少 from / to。')
            raw_edges.append((source, target, edge_type, pack['id']))

    names: list[str] = []
    concepts: dict[str, Concept] = {}
    aliases: dict[str, str] = {}
    for concept, _pack_id in raw_concepts:
        if concept.name in concepts:
            raise GraphError(f'不同数据包中存在同名概念：{concept.name}')
        names.append(concept.name)
        concepts[concept.name] = concept
    for concept, _pack_id in raw_concepts:
        for alias in concept.aliases:
            if alias in concepts:
                raise GraphError(f'别名「{alias}」与概念名称冲突。')
            if alias in aliases and aliases[alias] != concept.name:
                raise GraphError(f'别名「{alias}」同时指向「{aliases[alias]}」与「{concept.name}」。')
            aliases[alias] = concept.name

    prereqs: dict[str, list[str]] = {name: [] for name in names}
    related: dict[str, list[str]] = {name: [] for name in names}
    edges: list[dict] = []
    seen_edges: set[tuple[str, str, str]] = set()
    for source, target, edge_type, pack_id in raw_edges:
        if source not in concepts or target not in concepts:
            missing = source if source not in concepts else target
            raise GraphError(f'数据包 {pack_id} 的边引用了不存在的概念：{missing}')
        if source == target:
            raise GraphError(f'数据包 {pack_id} 的边不能指向自身：{source}')
        if edge_type == 'related':
            key = ('related', *sorted((source, target)))
        else:
            key = ('prerequisite', source, target)
        if key in seen_edges:
            continue
        seen_edges.add(key)
        edges.append({'from': source, 'to': target, 'type': edge_type})
        if edge_type == 'prerequisite':
            prereqs[target].append(source)
        else:
            if target not in related[source]:
                related[source].append(target)
            if source not in related[target]:
                related[target].append(source)

    # Cycle check on prerequisite edges (iterative DFS, deterministic order).
    state: dict[str, int] = {}
    for start in names:
        if state.get(start):
            continue
        stack: list[tuple[str, int]] = [(start, 0)]
        path: list[str] = [start]
        state[start] = 1
        while stack:
            node, cursor = stack[-1]
            deps = prereqs[node]
            if cursor >= len(deps):
                state[node] = 2
                stack.pop()
                path.pop()
                continue
            stack[-1] = (node, cursor + 1)
            nxt = deps[cursor]
            mark = state.get(nxt, 0)
            if mark == 1:
                cycle = ' → '.join(path[path.index(nxt):] + [nxt]) if nxt in path else f'{node} → {nxt}'
                raise GraphError(f'先修关系存在环：{cycle}')
            if mark == 0:
                state[nxt] = 1
                path.append(nxt)
                stack.append((nxt, 0))

    ordered: list[Concept] = []
    for name in names:
        base = concepts[name]
        ordered.append(Concept(
            name=base.name, prereqs=tuple(prereqs[name]), subject=base.subject,
            summary=base.summary, key_points=base.key_points, aliases=base.aliases,
            generator=base.generator, stage=base.stage, strand=base.strand,
            related=tuple(related[name])))
    subject_meta = []
    for subject in subjects:
        own_packs = [pack for pack in packs if pack['subject'] == subject]
        own_ids = {pack['id'] for pack in own_packs}
        own_concepts = [concept for concept, pack_id in raw_concepts if pack_id in own_ids]
        own_names = {concept.name for concept in own_concepts}
        own_edges = [edge for edge in edges if edge['from'] in own_names and edge['to'] in own_names]
        titles = list(dict.fromkeys(pack['title'] for pack in own_packs))
        descriptions = list(dict.fromkeys(pack['description'] for pack in own_packs if pack['description']))
        own_strands = list(dict.fromkeys(
            [value for pack in own_packs for value in pack['strands']]
            + [concept.strand for concept in own_concepts if concept.strand]))
        own_stages = list(dict.fromkeys(
            [value for pack in own_packs for value in pack['stages']]
            + [concept.stage for concept in own_concepts if concept.stage]))
        digest = hashlib.sha256()
        for pack in own_packs:
            digest.update(pack['raw'])
        subject_meta.append({
            'name': subject, 'title': '、'.join(titles), 'description': ' '.join(descriptions),
            'packs': [pack['id'] for pack in own_packs],
            'sources': list(dict.fromkeys(pack['source'] for pack in own_packs)),
            'concepts': len(own_concepts), 'edges': len(own_edges),
            'strands': own_strands, 'stages': own_stages,
            'revision': digest.hexdigest()[:12],
        })
    return Graph(
        concepts=tuple(ordered), edges=tuple(edges), order=tuple(names),
        by_name={concept.name: concept for concept in ordered}, aliases=dict(aliases),
        subjects=tuple(subjects), subject_meta=tuple(subject_meta),
        strands=tuple(strands), stages=tuple(stages),
        packs=tuple(pack['id'] for pack in packs), revision=revision.hexdigest()[:12])


def validate_graph(data_dir=None, *, extra_dirs=(), allowed_generators=ALLOWED_GENERATORS) -> dict:
    """Validate a data directory and return a small summary (raises :class:`GraphError`)."""
    graph = load_graph(data_dir, extra_dirs=extra_dirs, allowed_generators=allowed_generators)
    return {'ok': True, 'packs': list(graph.packs), 'revision': graph.revision,
            'concepts': len(graph.concepts), 'edges': len(graph.edges),
            'prerequisiteEdges': sum(1 for edge in graph.edges if edge['type'] == 'prerequisite'),
            'relatedEdges': sum(1 for edge in graph.edges if edge['type'] == 'related'),
            'subjects': list(graph.subjects), 'subjectMeta': [dict(item) for item in graph.subject_meta],
            'strands': list(graph.strands), 'stages': list(graph.stages)}


def find_concept(graph: Graph, name: str, limit: int = 40) -> str:
    """Resolve a free-form knowledge name to a concept; unknown names are returned unchanged."""
    text = str(name or '').strip()
    if not text:
        return ''
    text = text[:limit]
    if text in graph.by_name:
        return text
    if text in graph.aliases:
        return graph.aliases[text]
    hits = []
    for concept in graph.concepts:
        if concept.name in text or (len(text) >= 2 and text in concept.name):
            hits.append(concept.name)
        elif any(len(alias) >= 2 and alias in text for alias in concept.aliases):
            hits.append(concept.name)
    if hits:
        # 名称更长、更具体的概念优先；同长时取定义顺序靠后的（通常是更上位的知识点）。
        hits.sort(key=lambda item: (-len(item), -graph.order.index(item)))
        return hits[0]
    return text


def match_concept(graph: Graph, name: str, limit: int = 40) -> dict:
    """Resolve ``name`` with a confidence score: exact 1.0, alias 0.95, substring 0.8."""
    text = str(name or '').strip()[:limit]
    if not text:
        return {'concept': '', 'confidence': 0.0, 'method': 'empty'}
    if text in graph.by_name:
        return {'concept': text, 'confidence': 1.0, 'method': 'exact'}
    if text in graph.aliases:
        return {'concept': graph.aliases[text], 'confidence': 0.95, 'method': 'alias'}
    resolved = find_concept(graph, text, limit)
    if resolved in graph.by_name:
        return {'concept': resolved, 'confidence': 0.8, 'method': 'substring'}
    return {'concept': resolved, 'confidence': 0.0, 'method': 'unknown'}


def main(argv=None) -> int:
    """CLI: ``python -m backend.knowledge_graph [dir [extra_dir ...]]`` validates packs."""
    import argparse
    import sys

    parser = argparse.ArgumentParser(description='校验知识图谱数据包（结构、别名、先修环、学科声明）。')
    parser.add_argument('dirs', nargs='*', help='数据包目录；省略时校验内置目录，多个目录会合并校验')
    args = parser.parse_args(argv)
    try:
        if args.dirs:
            summary = validate_graph(args.dirs[0], extra_dirs=args.dirs[1:])
        else:
            summary = validate_graph()
    except GraphError as exc:
        print(f'校验失败：{exc}', file=sys.stderr)
        return 1
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
