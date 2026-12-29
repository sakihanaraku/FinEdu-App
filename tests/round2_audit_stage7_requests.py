"""第 7 阶段回环假模型请求的独立审计（只读证据 JSONL，不启动服务、不发请求）。

与 C# 联验中的运行时断言分开，重新核对 docs/round2/evidence/round2-real-model-requests-stage7.jsonl：
3 条班级适配、1 条显式归档分类、1 条配套主动更新，以及跨请求的资料隔离。
用法：.venv\\Scripts\\python.exe -X utf8 tests\\round2_audit_stage7_requests.py
"""
from __future__ import annotations

import json
import sys
from collections import Counter
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "docs" / "round2" / "evidence" / "round2-real-model-requests-stage7.jsonl"
OUT = ROOT / "docs" / "round2" / "evidence" / "round2-real-request-audit-stage7.txt"

V1 = "共同例题：一次函数的描点与连线。\n通用讲解：k 决定直线倾斜方向，b 决定与 y 轴交点。\n课堂小结：同桌互查描点结果。"
V2 = "共同例题：用两点确定一次函数图像。\n通用讲解：k 与 b 对图像位置的影响。\n课堂小结：分层巩固与订正。"
V3 = "第3版教案正文：一次函数图像与分层任务。\nS7仅收藏独有词：只应保存在归档，不进入仅收藏或通用导出。"
V4 = "第4版教案正文：一次函数图像与错例诊断。\n课堂检测改为错例辨析与理由表达。"
E1 = "第一套配套练习正文：依据第2版教案的巩固题与变式。"


def norm(value: object) -> str:
    return str(value or "").replace("\r\n", "\n").replace("\r", "\n")


def main() -> int:
    lines: list[str] = ["[audit-stage7] FinEdu 第二轮第7阶段：回环假模型请求独立审计", ""]
    failed = 0

    def check(ok: bool, message: str) -> None:
        nonlocal failed
        lines.append(("PASS  " if ok else "FAIL  ") + message)
        if not ok:
            failed += 1

    if not SRC.is_file():
        lines.append("[audit-stage7] FAIL: missing " + str(SRC.relative_to(ROOT)))
        text = "\n".join(lines) + "\n"
        OUT.write_text(text, encoding="utf-8")
        print(text, end="")
        return 1

    rows: list[dict[str, object]] = []
    bad_json = 0
    for line in SRC.read_text(encoding="utf-8").splitlines():
        if not line.strip():
            continue
        try:
            value = json.loads(line)
            if isinstance(value, dict):
                rows.append(value)
            else:
                bad_json += 1
        except json.JSONDecodeError:
            bad_json += 1

    lines.append("[audit-stage7] source: docs/round2/evidence/round2-real-model-requests-stage7.jsonl")
    check(bad_json == 0, f"all log records are JSON objects (bad={bad_json})")
    check(len(rows) == 5, f"exactly five real model requests were recorded (actual={len(rows)})")
    kinds = Counter(str(row.get("s7Kind") or "") for row in rows)
    check(kinds == {"adaptation": 3, "classification": 1, "companion-update": 1},
          f"request mix is 3 class adaptations + 1 explicit archive classification + 1 companion update (actual={dict(kinds)})")
    check(all(row.get("path") == "/v1/chat/completions" and row.get("model") == "mock-round2" and row.get("stream") is True
              and isinstance(row.get("at"), (int, float)) and isinstance(row.get("prompt"), str) and bool(str(row["prompt"]).strip())
              and isinstance(row.get("s7Answer"), str) and bool(str(row["s7Answer"]).strip()) for row in rows),
          "each record is a complete loopback-stub completion with timestamp, mock-round2 model, prompt and synthetic answer")
    if len(rows) != 5 or kinds != {"adaptation": 3, "classification": 1, "companion-update": 1}:
        text = "\n".join(lines) + "\n"
        OUT.write_text(text, encoding="utf-8")
        print(text, end="")
        return 1

    prompts = [norm(row.get("prompt")) for row in rows]
    answers = [norm(row.get("s7Answer")) for row in rows]
    lines += ["", "== 7A 班级适配 =="]
    own = [
        ("七年级 · 三班 · 2027", "七年级", "三班", "S7七年级三班独立背景：只调整基础例题", "七年级三班只调整基础例题",
         ["S7八年级三班独立背景", "S7九年级五班独立背景", "八年级三班增加小组实验", "九年级五班精简课堂小结",
          "八年级 · 三班 · 2027", "九年级 · 五班 · 2027"]),
        ("八年级 · 三班 · 2027", "八年级", "三班", "S7八年级三班独立背景：只做小组实验", "八年级三班增加小组实验",
         ["S7七年级三班独立背景", "S7九年级五班独立背景", "七年级三班只调整基础例题", "九年级五班精简课堂小结",
          "七年级 · 三班 · 2027", "九年级 · 五班 · 2027"]),
        ("九年级 · 五班 · 2027", "九年级", "五班", "S7九年级五班独立背景：只精简课堂小结", "九年级五班精简课堂小结",
         ["S7七年级三班独立背景", "S7八年级三班独立背景", "七年级三班只调整基础例题", "八年级三班增加小组实验",
          "七年级 · 三班 · 2027", "八年级 · 三班 · 2027"]),
    ]
    for i, (label, grade, name, background, request, forbidden) in enumerate(own):
        prompt = prompts[i]
        check(prompt.count("【班级适配稿生成｜") == 1 and f"【班级适配稿生成｜{label}】" in prompt
              and prompt.count("【仅目标班级资料】") == 1,
              f"request {i + 1}: exactly one adaptation for the selected display archive [{label}]")
        check(f"年级：{grade}；学年：2027" in prompt and f"目标班级档案：{name}" in prompt
              and f"班级背景：{background}" in prompt and f"【教师本次适配要求】\n{request}" in prompt,
              f"request {i + 1}: uses only that archive's grade/name/background and the teacher's own adaptation request")
        check(f"【通用教案｜第1版】\n{V1}" in prompt, f"request {i + 1}: contains the complete selected general lesson v1 body")
        check(all(token not in prompt for token in forbidden),
              f"request {i + 1}: contains no other class's archive background, teacher request, display label or same-name grade data")
        check("七阶段隔离虚构学情" not in prompt, f"request {i + 1}: excludes the broad project learner note")
        check(all(token not in prompt for token in (V2, V3, V4, E1, "S7未采用草稿正文", "S7跨年复用副本已改正文",
                                                    "S7人工检索词", "S7其他班专属正文")),
              f"request {i + 1}: does not carry later versions, favorite-only body, drafts, archive tags, reused copy or other-class project")
        check(answers[i].startswith("S7模拟班级适配稿："), f"request {i + 1}: synthetic adaptation answer is recorded separately from the request")
        lines.append(f"      promptChars={len(prompt)} own={label} cross-class-isolated=true")

    lines += ["", "== 7B 显式归档分类 =="]
    classification = prompts[3]
    check(classification.count("【教学资源分类】") == 1 and "标题：S7 一次函数成果联验（虚构）" in classification,
          "request 4: one explicit classification call for the deliberately archived resource")
    check(f"归档正文：\n{V2}" in classification and "现有标签：" in classification,
          "request 4: includes the complete archived v2 snapshot body for suggested tags")
    check(all(token not in classification for token in (V1, V3, V4, E1, "S7仅收藏独有词", "S7未采用草稿正文",
                                                         "S7跨年复用副本已改正文", "S7人工检索词", "S7其他班专属正文",
                                                         "S7七年级三班独立背景", "S7八年级三班独立背景", "S7九年级五班独立背景")),
          "request 4: excludes old/other versions, favorite-only body, draft, manual tags, reused copy, other-class project/backgrounds")
    try:
        classification_answer = json.loads(answers[3])
        suggested = classification_answer.get("tags") if isinstance(classification_answer, dict) else None
    except json.JSONDecodeError:
        suggested = None
    check(isinstance(suggested, list) and len(suggested) == 3 and all(isinstance(x, str) and x for x in suggested)
          and "S7归档检索" in suggested,
          f"request 4: synthetic answer is a JSON tag suggestion only (tags={suggested})")
    check("S7归档检索" not in classification and "S7人工检索词" not in "\n".join(prompts),
          "AI tag suggestion and later teacher-corrected tags are not fed back into any model prompt")
    lines.append(f"      promptChars={len(classification)} archiveBody=V2 favoriteOnlyNeverSent=true")

    lines += ["", "== 7C 配套成果主动更新 =="]
    companion = prompts[4]
    check(companion.count("【配套练习主动更新】") == 1 and "【当前采用教案｜第4版】" in companion
          and "【原配套练习｜基于第2版教案（仅作参考）】" in companion,
          "request 5: one explicit update uses adopted lesson v4 and clearly labels the old exercise as based on v2")
    check(f"【当前采用教案｜第4版】\n{V4}" in companion and f"【原配套练习｜基于第2版教案（仅作参考）】\n{E1}" in companion,
          "request 5: includes the complete adopted v4 lesson and the old first exercise reference body")
    check(V2 not in companion and "S7模拟配套更新练习候选" not in companion,
          "request 5: old v2 lesson body and the not-yet-generated candidate are absent")
    check(all(token not in companion for token in (V1, V3, "S7仅收藏独有词", "S7未采用草稿正文", "S7跨年复用副本已改正文",
                                                    "S7人工检索词", "S7其他班专属正文", "S7模拟班级适配稿",
                                                    "S7七年级三班独立背景", "S7八年级三班独立背景", "S7九年级五班独立背景",
                                                    "S7顺序审计", "ZL94")),
          "request 5: excludes old/favorite-only/draft/reused/archive-tag content, class data and the independent Plan-94 audit project")
    check("S7模拟配套更新练习候选" in answers[4] and "S7模拟班级适配稿" not in answers[4],
          "request 5: recorded synthetic answer is a companion-update candidate, not an adaptation")
    lines.append(f"      promptChars={len(companion)} currentLesson=v4 oldExerciseBasedOn=v2 candidateNotInPrompt=true")

    lines += ["", "== 跨请求资料隔离与零意外请求 =="]
    check(all(V1 in prompts[i] for i in range(3)) and all(V1 not in prompts[i] for i in (3, 4)),
          "general v1 lesson appears only in the three adaptation requests")
    check(V2 in prompts[3] and all(V2 not in prompts[i] for i in (0, 1, 2, 4)),
          "old general v2 full body appears only in the archive classification request")
    check(all(V3 not in prompt for prompt in prompts) and all("S7仅收藏独有词" not in prompt for prompt in prompts),
          "favorite-only v3 body never entered any model request")
    check(V4 in prompts[4] and all(V4 not in prompts[i] for i in (0, 1, 2, 3)),
          "new general v4 body was sent only for the explicit companion update")
    check(E1 in prompts[4] and all(E1 not in prompts[i] for i in (0, 1, 2, 3)),
          "first exercise appears only in the companion update as the old reference")
    check(all(DRAFT not in prompt for prompt in prompts for DRAFT in ("S7未采用草稿正文", "S7顺序审计未确认草稿", "ZL94")),
          "no unconfirmed draft was sent to any model request")
    check(all(token not in prompt for prompt in prompts for token in ("S7跨年复用副本已改正文", "S7人工检索词", "S7其他班专属正文",
                                                                       "S7归档检索", "S7模拟班级适配稿", "S7模拟配套更新练习候选")),
          "reused copy edits, manual/AI tags, other-class project and generated candidate bodies never appear in prompts")
    check("S7人工检索词" not in "\n".join(answers) and "S7其他班专属正文" not in "\n".join(answers),
          "synthetic model answers do not contain locally searched tags or other-class lesson bodies")
    check(sum("【班级适配稿生成｜" in prompt for prompt in prompts) == 3
          and sum("【教学资源分类】" in prompt for prompt in prompts) == 1
          and sum("【配套练习主动更新】" in prompt for prompt in prompts) == 1,
          "only the three explicit AI buttons caused model traffic; adoption/export/search/restart/audit scenario added none")
    lines.append("      5/5 loopback mock requests accounted for; later Plan-94 manual confirm/adopt/restart/export and class export are local-only")
    result = "PASS" if failed == 0 else "FAIL"
    lines += ["", f"[audit-stage7] RESULT: {result} (5 real requests audited: 3 class adaptations + 1 explicit classification + 1 companion update; {failed} failed checks)"]
    text = "\n".join(lines) + "\n"
    OUT.write_text(text, encoding="utf-8")
    print(text, end="")
    print("[audit-stage7] evidence:", OUT.relative_to(ROOT), file=sys.stderr)
    return 0 if failed == 0 else 1


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
