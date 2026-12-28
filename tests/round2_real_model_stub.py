"""假模型服务器（仅回环、仅虚构内容）。

用于「真实本地服务 + 真实 WPF 桌面」的 5A/5B/5C 联调检查：桌面启动真实 `backend` 进程，
后端被配置为自定义提供商 `http://127.0.0.1:<port>/v1`，模型调用全部落到本脚本。
不连接任何外部服务，不读取真实资料或密钥；每个请求只记录到给定的 JSONL 日志。

可单独运行：python tests/round2_real_model_stub.py <log.jsonl>（打印 base URL 后常驻）。
被 tests/round2_real_desktop_check.py 以线程方式启动。
"""
from __future__ import annotations

import json
import re
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LESSON_TEXT = """# 《一次函数图像》教学设计

## 一、教学目标
1. 会用描点法画出一次函数的图像，理解图像是一条直线。
2. 能根据图像描述 k、b 对直线的影响。

## 二、教学重难点
重点：描点法画图与图象特征。难点：从图象中读取函数性质。

## 三、教学过程
（一）复习导入：一次函数的解析式。
（二）探究新知：描点、连线、观察图象。
（三）例题精讲：结合学情放慢讲解，突出例题步骤。
（四）课堂练习与小结。
"""

REVISE_TEXT = LESSON_TEXT + "\n## 五、修订说明\n本次生成已按教师的最新背景与要求调整例题与练习。\n"

PROGRESS_ITEMS = json.dumps(
    {"items": [{"topic": "一次函数图像", "state": "done"}, {"topic": "一次函数性质", "state": "partial"}]},
    ensure_ascii=False,
)

# ---- 第 6 阶段（隔离虚构数据）：成果版本 / 阶段依据 / 修改审阅 / 草稿带回聊天 ----
# 6A/2C：在途的新版教案。带 S6-HOLD 的要求会让假模型在回复前等待几秒，
# 让联验能在真实 /jobs 任务仍运行时点选“等待这个任务”。
S6_NEW_LESSON = """# 《一次函数图像》新版教案（S6 假模型生成）

## 一、教学目标
1. 会用描点法画出一次函数 y=kx+b 的图像，理解图像是一条直线。
2. 能结合图像说明 k、b 对直线位置的影响。

## 二、教学过程
（一）情境导入：用出租车计费问题引出一次函数。
（二）合作探究：描点、连线、观察图像。
（三）变式练习：根据图像判断 k、b 的符号。
（四）课堂小结：梳理图像与性质的联系。

## 三、课堂互动
互动时间 6 分钟：同桌互查描点结果并说明理由。
"""

S6_EXERCISE_TEXT = """【S6 假模型生成练习版】
1. 下列函数中，y 是 x 的一次函数的是（ ）
A. y=x²　B. y=2x-1　C. y=1/x　D. y=√x
2. 已知一次函数 y=kx+2 的图像经过点（1，5），求 k 的值。
3. 画出 y=-x+3 的图像，并说出它与两条坐标轴的交点。
"""

S6_DUP = "S6-同文：用待定系数法求一次函数解析式。"

# ---- 第 7 阶段（隔离虚构数据）：班级适配稿 / 归档标签建议 / 主动更新练习候选 ----
S7_ADAPT_TEXT = """S7模拟班级适配稿：按本班背景调整的例题与活动。
S7第二段：保留通用结构，例题坡度仅依据本班档案。
S7第三段：课堂小结采用本班适用偏好。"""
S7_CLASSIFY_TEXT = json.dumps({"tags": ["一次函数", "待定系数法", "S7归档检索"]}, ensure_ascii=False)
S7_UPDATE_TEXT = """S7模拟配套更新练习候选：
1. 依据当前采用教案的新版例题，完成一次函数图像辨析。
2. 说明 k、b 对图像的影响，并写出订正理由。
（此候选未自动采用，须由教师手动核对采用。）"""

# ---- 第 8 阶段（隔离虚构数据）：真实练习闭环 / 作业点评 / 追问更正候选 / 在线教练讨论 ----
S8_QUESTIONS = json.dumps({
    "title": "S8 一次函数练习",
    "questions": [
        {"id": 1, "type": "choice", "stem": "S8-Q1 下列函数中，y 是 x 的一次函数的是（ ）",
         "options": ["A. y=x²", "B. y=2x-1", "C. y=1/x", "D. y=√x"], "knowledge": "一次函数",
         "difficulty": "基础", "answer": "B", "explanation": "形如 y=kx+b（k≠0）的函数是一次函数。"},
        {"id": 2, "type": "fill", "stem": "S8-Q2 解方程 2x-3=8", "options": [], "knowledge": "一次函数",
         "difficulty": "基础", "answer": "x=5.5", "explanation": "移项得 2x=11，所以 x=5.5。"},
        {"id": 3, "type": "choice", "stem": "S8-Q3 二次函数 y=(x-1)²+2 的对称轴是（ ）",
         "options": ["A. x=1", "B. x=-1", "C. x=2", "D. x=-2"], "knowledge": "二次函数",
         "difficulty": "基础", "answer": "A", "explanation": "顶点式 y=a(x-h)²+k 的对称轴是 x=h。"},
    ],
}, ensure_ascii=False)

S8_DIAGNOSE = json.dumps({
    "items": [
        {"id": 1, "verdict": "correct", "score": 10, "max": 10, "errorType": "", "comment": "判断正确，一次函数的定义掌握得很好。"},
        {"id": 2, "verdict": "wrong", "score": 3, "max": 10, "errorType": "计算失误", "comment": "移项时符号处理有误，应得到 x=5.5。"},
        {"id": 3, "verdict": "wrong", "score": 0, "max": 10, "errorType": "概念理解", "comment": "顶点式的对称轴是 x=h，这里 h=1。"},
    ],
    "diagnosis": "一次函数定义已掌握，解方程与二次函数对称轴还需巩固。",
}, ensure_ascii=False)

S8_COACH_TEXT = """S8 在线教练回答：一次函数的图像是一条直线，斜率 k 表示每向右走 1 个单位纵坐标的变化量。
建议先回到定义 y=kx+b（k≠0），再结合 S8-Q2 的移项步骤做一次订正。"""

S8_REVIEW_TEXT = """S8 作业点评：本次共三题。
第1题 一次函数的定义判断有误，请重新看定义。
第2题 解方程 2x-3=8 时移项没有变号，应得到 x=5.5。
第3题 二次函数对称轴是 x=h=1，建议再读顶点式。
FINEDU_GRADE:{"score":55,"topics":["一次函数","二次函数"],"mistakes":["第1题 一次函数定义判断错误，请回顾一次函数定义。","第2题 一次函数解方程 2x-3=8 移项没变号，应得 x=5.5。"]}"""

S8_RECHECK_TEXT = """S8 复核：按原题与作答重新核对，第2题移项后两边同加 3 得 2x=11，x=5.5，该题判定有误，建议改为正确。
FINEDU_CORRECTION:{"action":"correct_evidence","questionNo":2,"to":"correct","reason":"misjudged","basis":"第2题学生作答 x=5.5 与参考答案一致，原判错误系批改失误。"}"""

S8_UPHOLD_TEXT = """S8 复核：你的写法与参考答案不同，但题目要求的是解方程，原判依据你的作答步骤中有移项符号错误，复核后仍维持原判；仅表达方式不同不构成改判依据。"""

S8_INSUFFICIENT_TEXT = """S8 材料不足：目前缺少你的实际作答和原题，无法给出分数或判断哪一题误判，请补充原题与作答后再点评。"""

S8_STUDIO_REVIEW_TEXT = S8_REVIEW_TEXT.replace("S8 作业点评", "S8 在线作业点评")

S8_STUDIO_RECHECK_TEXT = """S8 在线复核：重新依据原题与作答核对，第2题移项后得 2x=11，x=5.5，与参考答案一致，原判有误，建议改为正确。
FINEDU_CORRECTION:{"action":"correct_evidence","questionNo":2,"to":"correct","reason":"misjudged","basis":"第2题学生作答 x=5.5 与参考答案一致，原判错误系批改失误。"}"""

# ---- 第 9 阶段（仅隔离虚构数据）：真实练习闭环产生可比证据 / 提示使用记录 / 真实有效讨论 ----
def _s9_questions(marker: str, topic: str, rows: list[tuple[str, list[str], str, str]]) -> str:
    questions = []
    for index, (stem, options, answer, explanation) in enumerate(rows, start=1):
        questions.append({
            "id": index, "type": "choice", "stem": f"{marker} {stem}", "options": options,
            "knowledge": topic, "difficulty": "基础", "answer": answer, "explanation": explanation,
        })
    return json.dumps({"title": f"{marker} 对比练习", "questions": questions}, ensure_ascii=False)


S9_COMPARE_QUESTIONS = _s9_questions("S9-COMPARE", "一次函数", [
    ("Q1 下列函数中，y 是 x 的一次函数的是（ ）", ["A. y=x²", "B. y=2x-1", "C. y=1/x", "D. y=√x"], "B",
     "形如 y=kx+b（k≠0）的函数是一次函数。"),
    ("Q2 一次函数 y=3x-2 的斜率 k 是（ ）", ["A. 3", "B. -2", "C. 2", "D. -3"], "A",
     "一次函数 y=kx+b 中 x 的系数 k 就是斜率。"),
    ("Q3 一次函数 y=-x+4 中，y 随 x 增大而（ ）", ["A. 增大", "B. 减小", "C. 不变", "D. 无法确定"], "B",
     "k=-1<0 时，y 随 x 增大而减小。"),
    ("Q4 一次函数 y=2x+1 的图像与 y 轴的交点坐标是（ ）", ["A. (0,1)", "B. (1,0)", "C. (0,2)", "D. (2,0)"], "A",
     "令 x=0 得 y=1，所以与 y 轴交于 (0,1)。"),
])

S9_HINT_QUESTIONS = _s9_questions("S9-HINT", "一元二次方程", [
    ("Q1 一元二次方程 x²-5x+6=0 的两根是（ ）", ["A. 2 和 3", "B. -2 和 -3", "C. 1 和 6", "D. -1 和 -6"], "A",
     "因式分解得 (x-2)(x-3)=0，所以 x=2 或 x=3。"),
    ("Q2 一元二次方程 x²=4 的解是（ ）", ["A. x=2", "B. x=-2", "C. x=±2", "D. x=4"], "C",
     "直接开平方得 x=±2。"),
    ("Q3 方程 x²-2x+1=0 的判别式 Δ 的值是（ ）", ["A. 0", "B. 1", "C. 4", "D. -4"], "A",
     "Δ=b²-4ac=4-4=0。"),
    ("Q4 一元二次方程 x²-3x+2=0 的两根之和是（ ）", ["A. 3", "B. -3", "C. 2", "D. -2"], "A",
     "由韦达定理，两根之和等于 -b/a = 3。"),
])

# 第 9 阶段密集个人地图（桌面窄屏用）：七轮真实练习，每轮 4 道不同知识点的模拟题。
# 这些名字都是初中数学的常见专题，题干是虚构模拟题，只由回环假模型返回，不来自真实资料。
S9_DENSE_TOPICS = [
    ["数据的收集与整理", "统计初步", "概率初步", "用样本估计总体"],
    ["平面直角坐标系", "勾股定理", "平行四边形", "全等三角形"],
    ["三角形", "线段与角", "相交线与平行线", "有理数"],
    ["有理数运算", "实数", "二次根式", "代数式"],
    ["整式加减", "整式乘法", "乘法公式", "因式分解"],
    ["分式", "分式方程", "反比例函数", "一元一次不等式"],
    ["二元一次方程组", "圆", "公式法", "配方法"],
]


def _s9_dense_questions(round_no: int) -> str:
    topics = S9_DENSE_TOPICS[max(0, min(round_no, len(S9_DENSE_TOPICS)) - 1)]
    questions = []
    for index, topic in enumerate(topics, start=1):
        questions.append({
            "id": index, "type": "choice",
            "stem": f"S9-DENSE-{round_no} Q{index} 关于「{topic}」的模拟题（ ）",
            "options": ["A. 选项甲", "B. 选项乙", "C. 选项丙", "D. 选项丁"], "knowledge": topic,
            "difficulty": "基础", "answer": "A",
            "explanation": f"S9-DENSE-{round_no}-Q{index}-EXPLANATION：关于「{topic}」的完整解析，仅应在提交并诊断后出现。",
        })
    return json.dumps({"title": f"S9-DENSE-{round_no} 密集练习", "questions": questions}, ensure_ascii=False)


def _s9_diagnose(verdicts: list[str], diagnosis: str) -> str:
    items = []
    for index, verdict in enumerate(verdicts, start=1):
        if verdict == "correct":
            items.append({"id": index, "verdict": verdict, "score": 10, "max": 10, "errorType": "", "comment": "判定正确。"})
        else:
            items.append({"id": index, "verdict": verdict, "score": 0, "max": 10, "errorType": "概念理解", "comment": "这道题还需订正。"})
    return json.dumps({"items": items, "diagnosis": diagnosis}, ensure_ascii=False)


S9_COMPARE_WRONG = _s9_diagnose(["wrong"] * 4, "S9 对比练习：本次 4 题均未答对，需订正。")
S9_COMPARE_RIGHT = _s9_diagnose(["correct"] * 4, "S9 对比练习：本次 4 题均答对。")
S9_HINT_RIGHT = _s9_diagnose(["correct"] * 4, "S9 提示练习：本次 4 题均答对。")
S9_COACH_TEXT = "S9 模拟教练记忆分析：本次练习只说明这几道题的情况，不代表整章掌握。"
S9_STUDIO_TEXT = """S9 在线教练回答：二次函数的图像是一条抛物线，对称轴是 x=-b/(2a)。
先看顶点式 y=a(x-h)²+k，再回到一般式配方。"""


def _draft_paragraphs(prompt: str) -> dict[int, str]:
    paras: dict[int, str] = {}
    for line in prompt.splitlines():
        m = re.match(r"^\[(\d+)\] (.*)$", line)
        if m:
            paras[int(m.group(1))] = m.group(2)
    return paras


def _s6_suggestion(prompt: str) -> str:
    """按提示里的结构生成 fake「成果修改建议」/「局部选段修改」JSON（仅虚构内容）。"""
    if "【局部选段修改｜replace】" in prompt:
        m = re.search(r"^目标段落下标：(\d+)$", prompt, re.M)
        s = re.search(r"^选中原文（整段）：(.*)$", prompt, re.M)
        idx = int(m.group(1)) if m else 0
        selected = s.group(1) if s else ""
        edits = [{"op": "replace", "index": idx, "find": selected,
                  "text": selected + "（S6局部改写：补充追问与变式）"}]
        return json.dumps({"edits": edits}, ensure_ascii=False)
    if "【局部选段修改｜insert】" in prompt:
        m = re.search(r"^目标段落下标：(\d+)$", prompt, re.M)
        idx = int(m.group(1)) if m else 0
        edits = [{"op": "insert", "index": idx, "find": "",
                  "text": "S6局部插入：用待定系数法解一道变式题。"}]
        return json.dumps({"edits": edits}, ensure_ascii=False)
    paras = _draft_paragraphs(prompt)
    edits = []
    if "只改同文第二处" in prompt:
        idxs = [i for i, t in paras.items() if t == S6_DUP]
        if len(idxs) >= 2:
            edits.append({"op": "replace", "index": idxs[-1], "find": S6_DUP, "occurrence": 2,
                          "text": "S6-同文（第二处）：先设 y=kx+b，再代入两点坐标求出 k 与 b。"})
        return json.dumps({"edits": edits}, ensure_ascii=False)
    for i in sorted(paras):
        t = paras[i]
        if t.startswith("S6-A："):
            edits.append({"op": "replace", "index": i, "find": t,
                          "text": "S6-A：复习一次函数的概念与平面直角坐标系"})
            edits.append({"op": "insert", "index": i, "find": "",
                          "text": "S6-INS：随堂小练：画出 y=2x+1 的图像。"})
        elif t.startswith("S6-C："):
            edits.append({"op": "replace", "index": i, "find": t,
                          "text": "S6-C：分析斜率与截距对图像的影响"})
        elif t.startswith("S6-DEL："):
            edits.append({"op": "delete", "index": i, "find": t, "text": ""})
    return json.dumps({"edits": edits}, ensure_ascii=False)


def _prompt_of(body: dict) -> str:
    parts = []
    for message in body.get("messages") or []:
        content = message.get("content") if isinstance(message, dict) else None
        if isinstance(content, str):
            parts.append(content)
        elif isinstance(content, list):
            for block in content:
                if isinstance(block, dict) and isinstance(block.get("text"), str):
                    parts.append(block["text"])
    return "\n".join(parts)


def make_stub(log_path: str) -> ThreadingHTTPServer:
    """Build a loopback OpenAI-compatible stub bound to an ephemeral port (not started yet)."""

    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *args):  # keep the console quiet; requests go to the JSONL log
            return

        def _send(self, code: int, payload: dict) -> None:
            data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):  # noqa: N802 (stdlib handler API)
            if self.path.split("?")[0].rstrip("/").endswith("/models"):
                self._send(200, {
                    "object": "list",
                    "data": [{"id": "mock-round2", "object": "model", "name": "Mock Round2",
                              "input_modalities": ["text"], "output_modalities": ["text"]}],
                })
            else:
                self._send(404, {"error": {"message": "model stub: unknown path " + self.path}})

        def do_POST(self):  # noqa: N802
            length = int(self.headers.get("Content-Length") or 0)
            raw = self.rfile.read(length) if length else b""
            try:
                body = json.loads(raw.decode("utf-8") or "{}")
            except ValueError:
                body = {}
            prompt = _prompt_of(body)
            record = {"at": time.time(), "path": self.path, "model": body.get("model"),
                      "stream": body.get("stream"), "prompt": prompt}
            if not self.path.split("?")[0].rstrip("/").endswith("/chat/completions"):
                with open(log_path, "a", encoding="utf-8") as handle:
                    handle.write(json.dumps(record, ensure_ascii=False) + "\n")
                self._send(404, {"error": {"message": "model stub: unknown path " + self.path}})
                return
            recorded = False
            if "【教学进度提取】" in prompt:
                answer = PROGRESS_ITEMS
                record["s6Kind"] = "progress"
            elif "【教案新版生成】" in prompt:
                # 先落盘请求记录再等待（被等待的任务在途期间，联验要能从日志看到它已发出且仍只有这一笔）。
                record["s6Kind"] = "lesson-gen"
                with open(log_path, "a", encoding="utf-8") as handle:
                    handle.write(json.dumps(record, ensure_ascii=False) + "\n")
                recorded = True
                if "S6-HOLD" in prompt:
                    time.sleep(6.0)
                answer = S6_NEW_LESSON
            elif "【阶段成果生成｜练习｜" in prompt:
                answer = S6_EXERCISE_TEXT
                record["s6Kind"] = "stage-exercise"
            elif "【成果修改建议】" in prompt or "【局部选段修改｜" in prompt:
                answer = _s6_suggestion(prompt)
                record["s6Kind"] = "edit-suggestion"
                record["s6Answer"] = answer  # 回环假模型的虚构回复原文（便于审计请求与结果的一致性）。
            elif "【班级适配稿生成｜" in prompt:
                answer = S7_ADAPT_TEXT
                record["s7Kind"] = "adaptation"
                record["s7Answer"] = answer
            elif "【教学资源分类】" in prompt:
                answer = S7_CLASSIFY_TEXT
                record["s7Kind"] = "classification"
                record["s7Answer"] = answer
            elif "【配套练习主动更新】" in prompt:
                answer = S7_UPDATE_TEXT
                record["s7Kind"] = "companion-update"
                record["s7Answer"] = answer
            elif "S8-UPHOLD" in prompt:
                answer = S8_UPHOLD_TEXT
                record["s8Kind"] = "review-uphold"
                record["s8Answer"] = answer
            elif "S8-INSUFFICIENT" in prompt:
                answer = S8_INSUFFICIENT_TEXT
                record["s8Kind"] = "review-insufficient"
                record["s8Answer"] = answer
            elif "S8-STUDIO-RECHECK" in prompt:
                answer = S8_STUDIO_RECHECK_TEXT
                record["s8Kind"] = "studio-recheck"
                record["s8Answer"] = answer
            elif "S8-STUDIO-REVIEW" in prompt:
                answer = S8_STUDIO_REVIEW_TEXT
                record["s8Kind"] = "studio-review-grade"
                record["s8Answer"] = answer
            elif "S8-RECHECK" in prompt:
                # 旧入口的复核追问：只给待确认的更正候选，不出成绩行（不新增评分轮）。
                answer = S8_RECHECK_TEXT
                record["s8Kind"] = "review-recheck"
                record["s8Answer"] = answer
            elif "S8-REVIEW" in prompt:
                answer = S8_REVIEW_TEXT
                record["s8Kind"] = "review-grade"
                record["s8Answer"] = answer
            elif "请批改下面这套练习的作答" in prompt:
                if "S9-DENSE-" in prompt:
                    answer = S9_COMPARE_RIGHT
                    record["s9Kind"] = "practice-diagnose"
                    record["s9Answer"] = answer
                elif "S9-COMPARE" in prompt:
                    answer = S9_COMPARE_RIGHT if "S9-RIGHT" in prompt else S9_COMPARE_WRONG
                    record["s9Kind"] = "practice-diagnose"
                    record["s9Answer"] = answer
                elif "S9-HINT" in prompt:
                    answer = S9_HINT_RIGHT
                    record["s9Kind"] = "practice-diagnose"
                    record["s9Answer"] = answer
                else:
                    answer = S8_DIAGNOSE
                    record["s8Kind"] = "practice-diagnose"
                    record["s8Answer"] = answer
            elif "【练习名称】" in prompt and "【题量】" in prompt:
                if "S9-DENSE-" in prompt:
                    dense_no = int(re.search(r"S9-DENSE-(\d+)", prompt).group(1))
                    answer = _s9_dense_questions(dense_no)
                    record["s9Kind"] = "practice-generate"
                    record["s9Answer"] = answer
                elif "S9-COMPARE" in prompt:
                    answer = S9_COMPARE_QUESTIONS
                    record["s9Kind"] = "practice-generate"
                    record["s9Answer"] = answer
                elif "S9-HINT" in prompt:
                    answer = S9_HINT_QUESTIONS
                    record["s9Kind"] = "practice-generate"
                    record["s9Answer"] = answer
                else:
                    answer = S8_QUESTIONS
                    record["s8Kind"] = "practice-generate"
                    record["s8Answer"] = answer
            elif "【本次练习】" in prompt:
                if "S9-COMPARE" in prompt or "S9-HINT" in prompt or "S9-DENSE-" in prompt:
                    answer = S9_COACH_TEXT
                    record["s9Kind"] = "practice-coach"
                    record["s9Answer"] = answer
                else:
                    answer = S8_COACH_TEXT
                    record["s8Kind"] = "practice-coach"
                    record["s8Answer"] = answer
            elif "S9-STUDIO" in prompt:
                answer = S9_STUDIO_TEXT
                record["s9Kind"] = "studio-coach"
                record["s9Answer"] = answer
            elif "S8-ONLINE" in prompt:
                answer = S8_COACH_TEXT
                record["s8Kind"] = "studio-coach"
                record["s8Answer"] = answer
            elif "修订" in prompt and "【教学背景与进度" in prompt:
                answer = REVISE_TEXT
                record["s6Kind"] = "stage5-revise"
            else:
                answer = LESSON_TEXT
                record["s6Kind"] = "chat-or-lesson"
            if not recorded:
                with open(log_path, "a", encoding="utf-8") as handle:
                    handle.write(json.dumps(record, ensure_ascii=False) + "\n")
            self._send(200, {
                "id": "chatcmpl-round2-stub",
                "object": "chat.completion",
                "created": int(time.time()),
                "model": body.get("model") or "mock-round2",
                "choices": [{"index": 0, "message": {"role": "assistant", "content": answer},
                             "finish_reason": "stop"}],
                "usage": {"prompt_tokens": 12, "completion_tokens": 24, "total_tokens": 36},
            })

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    server.daemon_threads = True
    return server


def base_url(server: ThreadingHTTPServer) -> str:
    return "http://127.0.0.1:%d/v1" % server.server_address[1]


def main() -> int:
    if len(sys.argv) < 2:
        print("usage: round2_real_model_stub.py <log.jsonl>")
        return 2
    server = make_stub(sys.argv[1])
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    print(base_url(server), flush=True)
    try:
        while True:
            time.sleep(3600)
    except KeyboardInterrupt:
        pass
    finally:
        server.shutdown()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
