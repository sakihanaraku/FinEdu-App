# 学科知识包（知识图谱数据包）

知识图谱已经与程序逻辑分离：`backend/knowledge_graph.py` 只负责**加载、校验、索引与查询**，
所有知识点与先修关系都放在 `backend/data/knowledge/*.json` 的学科知识包里。新增学科、
补充知识点、或将来由教师从教材中确认课程专属图谱，都只改数据包，不改引擎代码。

## 1. 目录与内置学科

| 数据包 | 学科 | 领域（strand） | 学段（stage） | 规模 |
| --- | --- | --- | --- | --- |
| `math-junior.json` | 数学 | 数与代数、图形与几何、统计与概率 | 七上–九下（6 个） | 47 概念、62 先修边、5 相关边 |
| `physics-junior.json` | 物理 | 力学、声与光、热学、电与磁、能源与可持续发展 | 八上–九下（4 个） | 42 概念、43 先修边、6 相关边 |
| `chemistry-junior.json` | 化学 | 科学探究与化学实验、身边的化学物质、物质构成的奥秘、物质的化学变化、化学与社会发展 | 九上、九下 | 29 概念、41 先修边、6 相关边 |

内置数据包共 118 个概念、163 条边（146 条先修 + 17 条相关），加载时合并为一张图，
按数据包的 `order` 字段排序（数学 1、物理 2、化学 3）。同一 `subject` 的多个数据包会合并为
一个学科（例如后续追加的校本数学包会并入「数学」）。

## 2. 数据包结构

每个 JSON 文件是一个学科知识包，顶层字段：

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `id` | 是 | 数据包唯一标识（≤60 字），全目录唯一 |
| `version` | 是 | 当前固定为 `2` |
| `title` | 是 | 学科标题，如「初中数学知识图谱」 |
| `subject` | 是 | 学科名，如「数学」；同一学科可有多份数据包 |
| `order` | 否 | 整数（-1000–1000），学科展示顺序，默认 0 |
| `source` | 否 | `builtin`（默认，内置）或 `course`（课程专属） |
| `description` | 否 | 学科说明（≤240 字） |
| `strands` | 否 | 声明的领域列表；声明后概念的 `strand` 必须落在其中 |
| `stages` | 否 | 声明的学段列表；声明后概念的 `stage` 必须落在其中 |
| `concepts` | 是 | 知识点（结构化对象）数组，非空 |
| `edges` | 否 | 关系边数组 |

### 2.1 知识点对象

每个知识点不再只是一个名称，而是结构化对象：

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `name` | 是 | 概念名称（≤40 字，全图唯一）；`id` 若出现必须与 `name` 相同 |
| `summary` | 是 | 一句话定义/说明（≤240 字） |
| `keyPoints` | 是 | 1–8 条核心要点（每条 ≤120 字），用于无提示回忆参考答案与变式提示 |
| `aliases` | 否 | 0–8 个别名/俗称（≤40 字），用于自由文本归档与错题归因 |
| `strand` | 否 | 所属领域，如「力学」「数与代数」 |
| `stage` | 否 | 所属学段，如「八年级上」 |
| `generator` | 否 | 变式题模板生成器，默认 `bank`；可选 `linear/ineq/distribute/delta/complete/factor/formula`（数学数值题型）；无对应生成器时回退概念自述题 |
| `subject` | 加载时写入 | 以所在数据包的 `subject` 为准 |

### 2.2 关系边

```json
{"from": "光的折射", "to": "透镜", "type": "prerequisite"}
```

* `prerequisite`（先修，有向）：`from` 是 `to` 的前置知识；同一对概念重复出现只记一次。
* `related`（相关，无向）：两个概念互相标注为相关，展示与推荐时双向可见。

### 2.3 最小示例

```json
{
  "id": "school-math",
  "version": 2,
  "title": "校本数学专题",
  "subject": "数学",
  "order": 9,
  "source": "course",
  "description": "教师从教材中确认的校本专题。",
  "strands": ["数与代数"],
  "stages": ["七年级上"],
  "concepts": [
    {
      "name": "校本应用题",
      "summary": "结合校园情境的列方程应用题。",
      "keyPoints": ["找等量关系", "设未知数", "检验答案"],
      "aliases": ["校园应用题"],
      "strand": "数与代数",
      "stage": "七年级上"
    }
  ],
  "edges": [
    {"from": "一元一次方程", "to": "校本应用题", "type": "prerequisite"}
  ]
}
```

## 3. 加载与校验

`knowledge_graph.load_graph(data_dir=None, *, extra_dirs=(), allowed_generators=...)`
与 `validate_graph(...)` 的校验规则：

1. 文件为 UTF-8 JSON、不超过 512 KB，`version` 必须为 2，`order` 为整数，`source` 仅 `builtin`/`course`；
2. `id`、`title`、`subject` 必填；`concepts` 非空；
3. 每个概念字段完整：`name` 合法、`summary` 非空、`keyPoints` 非空、`generator` 在已注册白名单内；
4. 概念名称全图唯一；别名不得与任何概念名冲突，也不得同时指向两个概念；
5. 数据包声明了 `strands` / `stages` 时，概念的 `strand` / `stage` 必须落在声明范围内；
6. 边的两端必须存在、不得自环、类型只能是 `prerequisite` / `related`；
7. 先修关系不得成环，报错会给出环路径（如 `A → B → A`）；
8. 跨目录合并时数据包 `id` 不得重复；`extra_dirs` 中不存在的目录会被跳过。

命令行校验（等价于 `validate_graph`）：

```powershell
.\.venv\Scripts\python.exe -m backend.knowledge_graph
.\.venv\Scripts\python.exe -m backend.knowledge_graph backend\data\knowledge <课程包目录>
```

输出摘要包含 `packs`、`revision`（全部数据包内容的 sha256 前 12 位）、`concepts`、`edges`、
`subjects`、`subjectMeta`（每学科的 `name/title/description/packs/sources/concepts/edges/strands/stages/revision`）。

## 4. 引擎与接口

* `learning_coach` 启动时调用 `kg.load_graph()`，得到 `GRAPH`、`CONCEPTS`、`_CONCEPTS`、`_ALIASES`、
  `_CONCEPT_ORDER`、`_GRAPH_EDGES`、`_SUBJECT_META`；`resolve_concept` / `match_concept` 返回
  精确 1.0 / 别名 0.95 / 包含 0.8 / 未知 0 的匹配置信度。
* `GET /coach/knowledge?subject=<学科>&focus=<知识点>`：`subject` 为空返回全部学科（含学习档案里
  未匹配图谱的自定义知识点，学科记为「其他」）；指定学科时只返回该学科节点与该学科内部的边；
  未知学科返回 422 `未知学科，请重新选择。`。响应新增 `subject` 与 `subjects`（每学科的
  `title/description/packs/sources/concepts/edges/strands/stages/revision/learned/mistakes`），
  `meta` 包含整体 `revision/packs/subjects/strands/stages/concepts/edges` 与 `subjectMeta`。
* 桌面端「知识图谱」页顶部是学科切换条（`CoachSubject_all` / `CoachSubject_数学` / `CoachSubject_物理` /
  `CoachSubject_化学`），切换时重新请求 `GET /coach/knowledge?subject=…`；全部视图里每个知识点前
  显示学科名，详情显示「学科 · 学段 · 领域」。`source` 含 `course` 的学科会标注「含课程专属内容」。
* 物理、化学等非数学学科没有数学验证闸门，`variant_brief` 会标记 `aiSupported=false`，
  `POST /coach/variants/ai-generate` 不调用模型，直接由概念要点生成无提示回忆自评题
  （每题对应一个 `keyPoints` 要点），避免把模型额度浪费在必然被数学闸门拒绝的候选题上。

## 5. 课程专属知识包（教师工作台衔接）

数据包格式已经为「教材工作台 → 课程专属图谱 → 学生学习引擎」预留了接口：

1. **抽取（未来）**：教师在教材工作台导入教材后，由模型从章节目录/正文抽取候选知识点
   （`name/summary/keyPoints/aliases/strand/stage`）与候选先修/相关边，写成与内置包相同的
   JSON 结构（`source: "course"`，`id` 如 `course-<projectId>`），此时仅为草稿。
2. **人工确认（未来）**：教师在工作台里逐条确认、合并、改名或删除候选节点/边，确认后的结果
   才允许发布；校验直接复用 `knowledge_graph.validate_graph` / `load_graph` 的规则
   （唯一性、端点存在、无环、领域/学段声明）。
3. **发布与加载（当前接缝已就绪）**：确认后的课程包放入课程包目录，由
   `load_graph(extra_dirs=[课程包目录])` 与内置包合并；同 `subject` 自动并入该学科，
   新 `subject` 自动成为新的可选学科，`subjectMeta.sources` 会同时含 `builtin` 与 `course`，
   前端据此显示「含课程专属内容」。当前 `learning_coach` 只加载内置目录，尚未接入
   教师账户下的课程包存储与学生选课关系，这是下一步工作，不需要再改数据格式或校验逻辑。
