# -*- coding: utf-8 -*-
"""第 6 阶段（6A/6B/6C + 2C）真实本地联验的「整份模型请求」独立审计（只读、只含虚构内容）。

证据来源（隔离临时数据目录 + 回环假模型产生的虚构内容）：
  docs/round2/evidence/round2-real-model-requests-stage6.jsonl
  —— tests/round2_real_model_stub.py 记录的 9 条真实模型 HTTP 请求：
       1 条练习版阶段生成（只依据绑定教案第 2 版）
       1 条在途新版教案生成（S6-HOLD；带当前草稿与教师要求）
       5 条成果修改建议（整篇 ×2、同文第二处 ×1、局部选段替换 ×1、局部选段插入 ×1）
       2 条教师导师聊天（带“互动时间：8 分钟”草稿引用 ×1、无关问题不带引用 ×1）
  —— 与 5 阶段日志（round2-real-model-requests.jsonl）完全分开，不覆盖旧证据。

为什么需要这份审计：
  C# 联验在运行时断言了界面上看到的状态与若干 prompt 片段；本脚本从落盘的 JSONL 再独立复核：
  · 每条请求只带它该带的材料（旧版本 S6-V1 / 其它草稿 / 其它任务要求不得泄漏到别的请求）；
  · 阶段生成请求只带绑定版本原文；在途教案生成请求带当前保存草稿与教师要求；
  · 修改建议请求带精确的当前草稿段落清单；回环假模型的虚构回复（s6Answer）必须与这份请求自洽
    （replace/delete 的 find 逐字等于所给段落；occurrence=2 指向同文第二处；选段 index 与原文一致）；
  · 教师聊天请求带已保存的 8 分钟草稿引用；无关问题请求完全不带草稿正文。

退出码 0 = 全部通过；1 = 有失败。
用法：.venv\\Scripts\\python.exe -X utf8 tests\\round2_audit_stage6_requests.py
"""
from __future__ import annotations

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "docs" / "round2" / "evidence" / "round2-real-model-requests-stage6.jsonl"
OUT = ROOT / "docs" / "round2" / "evidence" / "round2-real-request-audit-stage6.txt"

V1_MARK = "S6-V1："
V2_MARK = "S6-V2："
V2 = "S6-V2：第二版教案正文（已采用）。\nS6-V2：教学目标：理解一次函数 y=kx+b 的图像是一条直线。\nS6-V2：互动时间 12 分钟：同桌互查描点结果。"
NEW_LESSON_MARK = "新版教案（S6 假模型生成）"
HOLD_REQ = "S6-HOLD 请把互动时间改为 6 分钟"

S6A1 = "S6-A：复习一次函数的概念"
S6B1 = "S6-B：用描点法画出一次函数的图像"
S6C1 = "S6-C：分析斜率与截距"
S6DEL = "S6-DEL：旧版补充阅读材料（待删除）"
S6E1 = "S6-E：课堂小结与分层作业"
WHOLE_DRAFT = [S6A1, S6B1, S6C1, S6DEL, S6E1]
S6A2 = "S6-A：复习一次函数的概念与平面直角坐标系"
S6INS = "S6-INS：随堂小练：画出 y=2x+1 的图像。"
S6C2 = "S6-C：分析斜率与截距对图像的影响"
S6DUP = "S6-同文：用待定系数法求一次函数解析式。"
S6X = "S6-X：设一次函数解析式为 y=kx+b。"
S6Y = "S6-Y：代入已知点坐标解方程组。"
S6Z = "S6-Z：检验并写出结论。"
OCC_DRAFT = [S6DUP, S6X, S6Y, S6DUP, S6Z]
S6SUFFIX = "（S6局部改写：补充追问与变式）"
S6LOCALINS = "S6局部插入：用待定系数法解一道变式题。"
CHAT_DRAFT = "S6-CHAT：一次函数图像教案草稿。\nS6-CHAT：互动时间：8 分钟（同桌互查描点结果）。\nS6-CHAT：作业：完成课本第 32 页第 1、2 题。"
Q8 = "请帮我检查这份教案草稿的互动时间安排是否合理"
QWEATHER = "今天天气怎么样？"

CLASSIFY = {
    "【阶段成果生成｜练习｜依据教案第2版】": "stage-exercise",
    "【教案新版生成】": "lesson-gen",
    "【成果修改建议】": "edit-suggestion",
    "【局部选段修改｜": "edit-suggestion",
}


def kind_of(prompt: str) -> str:
    for mark, kind in CLASSIFY.items():
        if mark in prompt:
            return kind
    return "chat"


def draft_paragraphs(prompt: str) -> list[str]:
    out: list[str] = []
    for line in prompt.splitlines():
        m = re.match(r"^\[(\d+)\] (.*)$", line)
        if m:
            out.append(m.group(2))
    return out


def check(lines: list[str], label: str, cond: bool, detail: str = "") -> bool:
    lines.append("    %s  %s%s" % ("PASS" if cond else "FAIL", label, (" :: " + detail) if (detail and not cond) else ""))
    return cond


def main() -> int:
    lines: list[str] = []
    failed = 0
    lines.append("[audit-stage6] source: docs/round2/evidence/round2-real-model-requests-stage6.jsonl")
    if not SRC.is_file():
        lines.append("[audit-stage6] FAIL: stage6 model request log not found; run tests/round2_real_desktop_check_stage6.py first")
        OUT.write_text("\n".join(lines) + "\n", encoding="utf-8")
        print("\n".join(lines))
        return 1
    rows = [json.loads(raw) for raw in SRC.read_text(encoding="utf-8").splitlines() if raw.strip()]
    prompts = [str(r.get("prompt") or "") for r in rows]
    kinds = [kind_of(p) for p in prompts]
    counts = {k: kinds.count(k) for k in ("stage-exercise", "lesson-gen", "edit-suggestion", "chat")}
    lines.append("[audit-stage6] requests=%d kinds=%s" % (len(rows), counts))
    if not check(lines, "exactly 9 requests: 1 stage-exercise + 1 lesson-gen + 5 edit-suggestions + 2 tutor chats", len(rows) == 9 and counts == {"stage-exercise": 1, "lesson-gen": 1, "edit-suggestion": 5, "chat": 2}):
        failed += 1
    if not check(lines, "all requests go to the OpenAI-compatible chat-completions path of the loopback mock model",
                 all(str(r.get("path", "")).rstrip("/").endswith("/chat/completions") and r.get("model") == "mock-round2" for r in rows)):
        failed += 1
    if len(rows) != 9:
        OUT.write_text("\n".join(lines) + "\n", encoding="utf-8")
        print("\n".join(lines))
        return 1

    def must_not(prompt: str, label: str, needles: list[str]) -> bool:
        bad = [n for n in needles if n in prompt]
        return check(lines, label, not bad, "leaked: " + repr(bad))

    # ------------------------------------------------------------------ #1 练习版阶段生成
    p = prompts[0]
    lines.append("\n[1] stage-exercise: 只依据绑定的教案第 2 版生成练习")
    failed += not check(lines, "kind is the exercise stage generation", kinds[0] == "stage-exercise")
    for s in ("【阶段成果生成｜练习｜依据教案第2版】", V2, "【练习唯一依据的教案（第2版）】", "请仅依据以上第2版教案生成完整练习成果"):
        failed += not check(lines, "contains %r" % s[:40], s in p)
    failed += not must_not(p, "no unbound v1 / generated v3 lesson / later drafts", [V1_MARK, NEW_LESSON_MARK, "S6-HOLD", "S6-A：", S6DUP, "S6-CHAT"])

    # ------------------------------------------------------------------ #2 在途新版教案生成
    p = prompts[1]
    lines.append("\n[2] lesson-gen: 在途新版教案，带教师要求与当前保存草稿（v2）")
    failed += not check(lines, "kind is the in-flight new lesson generation", kinds[1] == "lesson-gen")
    for s in ("【教案新版生成】", "教师本次修改要求：" + HOLD_REQ, "【当前教案草稿】\n" + V2):
        failed += not check(lines, "contains %r" % s[:40], s in p)
    failed += not must_not(p, "no v1/old review drafts/chat draft leak", [V1_MARK, "S6-A：", S6DUP, "S6-CHAT", "S6-INS：", NEW_LESSON_MARK])

    # ------------------------------------------------------------------ #3 #4 AI 整篇修改建议（两次）
    for idx in (2, 3):
        p = prompts[idx]
        lines.append("\n[%d] edit-suggestion (whole draft): 四处增删改建议" % (idx + 1))
        failed += not check(lines, "kind is a whole-draft edit suggestion", kinds[idx] == "edit-suggestion" and "【成果修改建议】" in p)
        req = "教师要求：请按建议修改：补充坐标系、替换C段、删除旧阅读材料，并增加随堂小练"
        failed += not check(lines, "carries the whole-draft teacher requirement", req in p)
        paras = draft_paragraphs(p)
        failed += not check(lines, "draft paragraph listing is exactly the five-paragraph saved draft", paras == WHOLE_DRAFT, repr(paras))
        failed += not must_not(p, "no v1/v2 lesson text, generated lesson, chat draft or occurrence draft", [V1_MARK, V2_MARK, NEW_LESSON_MARK, "S6-CHAT", S6DUP, "S6-X：", "互动时间：8 分钟", "只改同文第二处"])
        ans = json.loads(rows[idx].get("s6Answer") or "{}")
        edits = ans.get("edits") or []
        ops = [e.get("op") for e in edits]
        failed += not check(lines, "model answer is four edits: replace, insert, replace, delete", ops == ["replace", "insert", "replace", "delete"], repr(ops))
        ok_anchors = bool(edits) and all(
            (e["index"] == 0 and e["find"] == S6A1 and e["text"] == S6A2) if e["op"] == "replace" and e["index"] == 0 else True for e in edits)
        failed += not check(lines, "replace(0) is anchored to paragraph 0's exact text and rewrites it", ok_anchors)
        ok_ins = bool(edits) and any(e["op"] == "insert" and e["index"] == 0 and e["find"] == "" and e["text"] == S6INS for e in edits)
        failed += not check(lines, "insert(0) adds the exercise paragraph after paragraph 0", ok_ins)
        ok_c = bool(edits) and any(e["op"] == "replace" and e["index"] == 2 and e["find"] == S6C1 and e["text"] == S6C2 for e in edits)
        failed += not check(lines, "replace(2) is anchored to paragraph 2's exact text", ok_c)
        ok_del = bool(edits) and any(e["op"] == "delete" and e["index"] == 3 and e["find"] == S6DEL for e in edits)
        failed += not check(lines, "delete(3) is anchored to paragraph 3's exact text", ok_del)
        failed += not check(lines, "every edit's find text is verbatim present in that request's own draft listing",
                            all((e["op"] == "insert" and e["find"] == "") or (0 <= e["index"] < len(paras) and paras[e["index"]] == e["find"]) for e in edits))

    # ------------------------------------------------------------------ #5 同文第二处
    p = prompts[4]
    lines.append("\n[5] edit-suggestion: 同文第二处（occurrence=2）")
    failed += not check(lines, "carries the occurrence-2 teacher requirement", kinds[4] == "edit-suggestion" and "教师要求：只改同文第二处：把第二处改成先设一般式再代入" in p)
    failed += not check(lines, "draft listing is exactly the occurrence draft with both identical paragraphs", draft_paragraphs(p) == OCC_DRAFT, repr(draft_paragraphs(p)))
    failed += not must_not(p, "no whole-draft/v2/v1/generated/chat text leaks", [V1_MARK, V2_MARK, NEW_LESSON_MARK, "S6-CHAT", "S6-DEL：", "请按建议修改", "互动时间：8 分钟"])
    ans = json.loads(rows[4].get("s6Answer") or "{}")
    edits = ans.get("edits") or []
    failed += not check(lines, "model answer is one replace at index 3, occurrence 2, anchored to the identical text",
                        len(edits) == 1 and edits[0]["op"] == "replace" and edits[0]["index"] == 3 and edits[0].get("occurrence") == 2
                        and edits[0]["find"] == S6DUP and edits[0]["text"] == "S6-同文（第二处）：先设 y=kx+b，再代入两点坐标求出 k 与 b。")
    failed += not check(lines, "the occurrence-2 edit is consistent with the request draft: two identical occurrences exist and index 3 is the second",
                        draft_paragraphs(p).count(S6DUP) == 2 and [i for i, t in enumerate(draft_paragraphs(p)) if t == S6DUP] == [0, 3])

    # ------------------------------------------------------------------ #6 局部选段替换
    p = prompts[5]
    lines.append("\n[6] edit-suggestion: 局部选段 AI 替换（目标段落下标 3）")
    failed += not check(lines, "kind is selection replace", kinds[5] == "edit-suggestion" and "【局部选段修改｜replace】" in p)
    for s in ("目标段落下标：3\n", "选中原文（整段）：" + S6DUP + "\n", "教师要求：把选中段落改写得更具体\n", "只输出一条建议，绝不改动其他段落或同文的其他位置"):
        failed += not check(lines, "contains %r" % s[:36], s in p)
    failed += not check(lines, "draft listing is exactly the occurrence draft (the selected paragraph is literally paragraph 3)", draft_paragraphs(p) == OCC_DRAFT)
    failed += not must_not(p, "no v1/v2/generated/chat or other request's requirement leaks", [V1_MARK, V2_MARK, NEW_LESSON_MARK, "S6-CHAT", "S6-DEL：", "请按建议修改", "只改同文第二处", "在选段下方插入一道变式题提醒", "互动时间：8 分钟"])
    ans = json.loads(rows[5].get("s6Answer") or "{}")
    edits = ans.get("edits") or []
    failed += not check(lines, "model answer is one replace at index 3 with find=full selected paragraph and the rewritten text",
                        len(edits) == 1 and edits[0]["op"] == "replace" and edits[0]["index"] == 3 and edits[0]["find"] == S6DUP and edits[0]["text"] == S6DUP + S6SUFFIX)
    tab = re.search(r"^选中原文（整段）：(.*)$", p, re.M)
    failed += not check(lines, "selected paragraph equals the paragraph at that index in the request's own draft listing",
                        bool(tab) and tab.group(1) == draft_paragraphs(p)[3] == S6DUP)

    # ------------------------------------------------------------------ #7 局部选段插入
    p = prompts[6]
    lines.append("\n[7] edit-suggestion: 局部选段 AI 插入（目标段落下标 1）")
    failed += not check(lines, "kind is selection insert", kinds[6] == "edit-suggestion" and "【局部选段修改｜insert】" in p)
    for s in ("目标段落下标：1\n", "选中原文（整段）：" + S6X + "\n", "教师要求：在选段下方插入一道变式题提醒\n", "op 必须是 insert；index 必须是上面的目标下标"):
        failed += not check(lines, "contains %r" % s[:36], s in p)
    failed += not check(lines, "draft listing is exactly the occurrence draft (the selected paragraph is literally paragraph 1)", draft_paragraphs(p) == OCC_DRAFT)
    failed += not must_not(p, "no v1/v2/generated/chat or other request's requirement leaks", [V1_MARK, V2_MARK, NEW_LESSON_MARK, "S6-CHAT", "S6-DEL：", "请按建议修改", "只改同文第二处", "把选中段落改写得更具体", "互动时间：8 分钟"])
    ans = json.loads(rows[6].get("s6Answer") or "{}")
    edits = ans.get("edits") or []
    failed += not check(lines, "model answer is one insert at index 1 with empty find and only the new paragraph text",
                        len(edits) == 1 and edits[0]["op"] == "insert" and edits[0]["index"] == 1 and edits[0]["find"] == "" and edits[0]["text"] == S6LOCALINS)
    tab = re.search(r"^选中原文（整段）：(.*)$", p, re.M)
    failed += not check(lines, "selected paragraph equals the paragraph at that index in the request's own draft listing",
                        bool(tab) and tab.group(1) == draft_paragraphs(p)[1] == S6X)

    # ------------------------------------------------------------------ #8 教师聊天：带 8 分钟草稿引用
    p = prompts[7]
    lines.append("\n[8] tutor chat: 带回已保存的 8 分钟草稿引用 + 相关问题")
    failed += not check(lines, "kind is a tutor chat turn (no outcome-AI suggestion marker)", kinds[7] == "chat" and "【成果修改建议】" not in p and "【局部选段修改｜" not in p)
    for s in ("【当前任务｜来源：本轮教师输入】\n" + Q8, "【引用文本｜来源：本轮提问中引用的文本（用户主动选择，共 1 项）】",
              "【引用 · 教案成果草稿（尚未形成版本） · 课题：一次函数图像（六阶段联验）", CHAT_DRAFT):
        failed += not check(lines, "contains %r" % s[:44], s in p)
    failed += not check(lines, "the saved 8-minute draft appears exactly once as the quote", p.count(CHAT_DRAFT) == 1 and p.count("互动时间：8 分钟") == 1)
    failed += not must_not(p, "no earlier lesson/review drafts leak into the tutor request", [V1_MARK, V2_MARK, NEW_LESSON_MARK, "S6-DEL：", "S6-同文：", "S6-A：", S6X, "S6-INS：", S6LOCALINS])
    failed += not check(lines, "the question itself is sent unchanged and is not the other chat question", p.count(Q8) == 1 and QWEATHER not in p)

    # ------------------------------------------------------------------ #9 教师聊天：无关问题不带草稿
    p = prompts[8]
    lines.append("\n[9] tutor chat: 无关问题（不带草稿引用）")
    failed += not check(lines, "kind is a tutor chat turn", kinds[8] == "chat")
    failed += not check(lines, "carries the unrelated question as the current task", "【当前任务｜来源：本轮教师输入】\n" + QWEATHER in p and p.count(QWEATHER) == 1 and p.count("【当前任务｜来源：本轮教师输入】") == 1)
    failed += not must_not(p, "carries no saved/current outcome draft text and no draft quote block", [CHAT_DRAFT, "互动时间：8 分钟", "S6-CHAT：", "【引用文本｜", "【引用 · 教案成果草稿", V1_MARK, V2_MARK, NEW_LESSON_MARK, "S6-DEL：", "S6-同文：", "S6-A：", S6X, S6LOCALINS])
    # 真实服务在教师多轮会话里会附上本会话上一轮的相关历史（第 1 问、第 1 答）。上一问的措辞可以出现在历史里，
    # 但不得出现在本轮任务/引用里，更不得带上当时引用的草稿正文。
    hist_label = "【相关历史｜来源：本会话第 1 轮「备课讨论」的教师提问（相关对话）】\n" + Q8
    failed += not check(lines, "the previous tutor question appears only as multi-turn related history (not as the current task and not as a quote)",
                        p.count(Q8) == 1 and hist_label in p and p.index(hist_label) < p.index("【当前任务｜来源：本轮教师输入】\n" + QWEATHER))
    failed += not check(lines, "the previous assistant turn in related history is the generic loopback reply, carrying none of the draft text",
                        "【相关历史｜来源：本会话第 1 轮「备课讨论」的助手回答（相关对话）】\n# 《一次函数图像》教学设计" in p)

    # ------------------------------------------------------------------ 跨请求隔离（全局）
    lines.append("\n[cross-request isolation]")
    def only_here(needle: str, allowed: list[int]) -> bool:
        hit = [i + 1 for i, p in enumerate(prompts) if needle in p]
        return check(lines, "%r appears only in request(s) %s (actual %s)" % (needle[:24], allowed, hit), hit == allowed)
    failed += not only_here(V2_MARK, [1, 2])
    failed += not only_here(V1_MARK, [])
    failed += not only_here("S6-HOLD", [2])
    failed += not only_here("S6-A：", [3, 4])
    failed += not only_here("S6-DEL：", [3, 4])
    failed += not only_here("S6-INS：", [])  # 插入的随堂小练只存在于假模型回复/合并预览，任何请求都不得预带
    failed += not only_here(S6DUP, [5, 6, 7])
    failed += not only_here(S6X, [5, 6, 7])
    failed += not only_here(NEW_LESSON_MARK, [])
    failed += not only_here(CHAT_DRAFT, [8])
    failed += not only_here("互动时间：8 分钟", [8])
    failed += not only_here("【引用文本｜", [8])
    failed += not only_here(Q8, [8, 9])  # 第 9 条只在“相关历史”里带上上一轮提问（见上），不在本轮任务/引用里
    failed += not only_here(QWEATHER, [9])
    failed += not only_here("请按建议修改", [3, 4])
    failed += not only_here("只改同文第二处", [5])
    failed += not only_here("把选中段落改写得更具体", [6])
    failed += not only_here("在选段下方插入一道变式题提醒", [7])

    ok = failed == 0
    lines.append("\n[audit-stage6] RESULT: %s (9 real requests audited: 1 stage-exercise + 1 lesson-gen + 5 edit-suggestions + 2 tutor chats; %d failed checks)" % ("PASS" if ok else "FAIL", failed))
    OUT.write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))
    return 0 if ok else 1


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
