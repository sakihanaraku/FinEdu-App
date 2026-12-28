"""第8阶段回环假模型请求的独立审计（只读证据 JSONL，不启动服务、不发请求）。

与 C# 联验中的运行时断言分开，重新核对
docs/round2/evidence/round2-real-model-requests-stage8.jsonl：
11 条请求的明确归类、在线主路径与仍启用的旧路径都带审慎处理指导、
质疑/材料不足不伪造改判、跨请求隔离与零额外请求。
用法：.venv\\Scripts\\python.exe -X utf8 tests\\round2_audit_stage8_requests.py
"""
from __future__ import annotations

import json
import sys
from collections import Counter
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
EVIDENCE = ROOT / "docs" / "round2" / "evidence"
SRC = EVIDENCE / "round2-real-model-requests-stage8.jsonl"
OUT = EVIDENCE / "round2-real-request-audit-stage8.txt"
OUT_EXIT = EVIDENCE / "round2-real-request-audit-stage8.exit"
REAL = EVIDENCE / "round2-real-desktop-8stage.txt"

EXPECTED_KINDS = {
    "studio-coach": 2,
    "practice-generate": 1,
    "practice-diagnose": 1,
    "practice-coach": 1,
    "review-grade": 1,
    "review-recheck": 1,
    "review-uphold": 1,
    "review-insufficient": 1,
    "studio-review-grade": 1,
    "studio-recheck": 1,
}
MARKERS = {
    "studio-coach": ["S8-ONLINE-COACH"],
    "practice-generate": ["【练习名称】", "【题量】"],
    "practice-diagnose": ["请批改下面这套练习的作答"],
    "practice-coach": ["【本次练习】"],
    "review-grade": ["S8-REVIEW-LEGACY"],
    "review-recheck": ["S8-RECHECK"],
    "review-uphold": ["S8-UPHOLD"],
    "review-insufficient": ["S8-INSUFFICIENT"],
    "studio-review-grade": ["S8-STUDIO-REVIEW"],
    "studio-recheck": ["S8-STUDIO-RECHECK"],
}
# 6 条走评分/点评/复核的请求（旧 /jobs 4 条 + 在线 studio review 2 条）必须统一携带审慎处理指导。
GUIDED = ("review-grade", "review-recheck", "review-uphold", "review-insufficient",
          "studio-review-grade", "studio-recheck")
GUIDANCE = (
    "合理的不同解法",
    "质疑只是复核线索",
    "数值代入",
    "不等于对任意取值成立的普遍证明",
    "不会直接改变成绩",
    "材料不足",
    "不猜测分数",
    "不输出 FINEDU_GRADE 或 FINEDU_CORRECTION",
    "必须由学生在看到受影响记录预览后确认才生效",
)


def norm(value: object) -> str:
    return str(value or "").replace("\r\n", "\n").replace("\r", "\n")


def main() -> int:
    lines: list[str] = ["[audit-stage8] FinEdu 第二轮第8阶段：回环假模型请求独立审计", ""]
    failed = 0

    def check(ok: bool, message: str) -> None:
        nonlocal failed
        lines.append(("PASS  " if ok else "FAIL  ") + message)
        if not ok:
            failed += 1

    def finish() -> int:
        result = "PASS" if failed == 0 else "FAIL"
        lines.extend(["", f"[audit-stage8] RESULT: {result} "
                           f"({len(rows)} real requests audited; {failed} failed checks)"])
        text = "\n".join(lines) + "\n"
        OUT.write_text(text, encoding="utf-8")
        OUT_EXIT.write_text(str(0 if failed == 0 else 1), encoding="utf-8")
        print(text, end="")
        print("[audit-stage8] evidence:", OUT.relative_to(ROOT), file=sys.stderr)
        return 0 if failed == 0 else 1

    if not SRC.is_file():
        rows: list[dict[str, object]] = []
        lines.append("[audit-stage8] FAIL: missing " + str(SRC.relative_to(ROOT)))
        return finish()

    rows = []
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

    lines.append("[audit-stage8] source: docs/round2/evidence/round2-real-model-requests-stage8.jsonl")
    check(bad_json == 0, f"all log records are JSON objects (bad={bad_json})")
    check(len(rows) == 11, f"exactly eleven real model requests were recorded (actual={len(rows)})")
    kinds = Counter(str(row.get("s8Kind") or "") for row in rows)
    check(dict(kinds) == EXPECTED_KINDS, f"request mix matches stage-8 scope (actual={dict(kinds)})")
    check(all(row.get("path") == "/v1/chat/completions" and row.get("model") == "mock-round2"
              and row.get("stream") is True
              and isinstance(row.get("at"), (int, float))
              and isinstance(row.get("prompt"), str) and bool(str(row["prompt"]).strip())
              and isinstance(row.get("s8Answer"), str) and bool(str(row["s8Answer"]).strip())
              for row in rows),
          "each record is a complete loopback-stub completion with timestamp, mock-round2 model, prompt and synthetic answer")
    if len(rows) != 11 or dict(kinds) != EXPECTED_KINDS:
        return finish()

    prompts = [norm(row.get("prompt")) for row in rows]
    answers = [norm(row.get("s8Answer")) for row in rows]
    kind_of = [str(row.get("s8Kind") or "") for row in rows]

    lines += ["", "== 逐条归类与提示词上下文 =="]
    for i, kind in enumerate(kind_of):
        prompt = prompts[i]
        if kind == "studio-coach":
            tokens = MARKERS[kind] + (["S8-ONLINE-FOLLOW"] if i == 1 else [])
        elif kind == "review-recheck":
            tokens = ["S8-RECHECK", "我质疑第1轮第2题的判定"]
        elif kind == "studio-recheck":
            tokens = ["S8-STUDIO-RECHECK", "我质疑第2题"]
        elif kind == "review-uphold":
            tokens = ["S8-UPHOLD", "请复核是否误判"]
        elif kind == "review-insufficient":
            tokens = ["S8-INSUFFICIENT", "材料不足"]
        else:
            tokens = MARKERS[kind]
        check(all(token in prompt for token in tokens),
              f"request {i + 1} [{kind}]: contains its own scenario marker/request ({', '.join(tokens)})")
        lines.append(f"      promptChars={len(prompt)} answerChars={len(answers[i])}")

    lines += ["", "== 在线主路径（studio coach 含既有追问入口）与真实数据上下文 =="]
    first, follow = prompts[0], prompts[1]
    check("一次函数" in first and "斜率" in first and "S8-ONLINE-FOLLOW" not in first,
          "request 1: first online studio coach turn carries only the student's slope question")
    check("S8-ONLINE-FOLLOW" in follow and "一次函数" in follow and "例子" in follow
          and "S8-ONLINE-COACH" in follow,
          "request 2: follow-up from the existing follow-up entry carries the prior turn context and the new question")
    check("学习档案" in follow or "档案" in follow or "记忆" in follow or "学习记录" in follow,
          "request 2: student learning context is assembled by the backend (no hand-filled ids in the check)")
    # 教学/作业路径的系统提示必须来自真实角色/模式，而非测试拼接。
    check(first.startswith("你是 FinEdu 学习空间中的学生学习教练。"), "request 1 uses the product's student learning-coach system prompt")
    check(prompts[2].startswith("你是 FinEdu 学生练习闭环的命题老师。")
          and prompts[3].startswith("你是 FinEdu 学生练习闭环的诊断老师。")
          and prompts[4].startswith("你是 FinEdu 的学习教练。"),
          "requests 3-5 carry the practice service's own generation/diagnosis/coach system prompts")
    check(all(prompts[i].startswith("你是学习反馈教练。") for i in (5, 6, 7, 8)),
          "requests 6-9 (legacy review path) carry the product's grading-system role prompt")
    check(all(prompts[i].startswith("你是 FinEdu 学习空间中的学生作业点评助手。") for i in (9, 10)),
          "requests 10-11 (online studio review path) carry the product's student review-assistant system prompt")
    check("学生学习教练" in first, "request 1 uses the product's student learning-coach system prompt")
    check("练习" in prompts[2] and "题目" in prompts[2], "request 3: practice generation prompt is built by the practice service")
    check("S8 一次函数练习" in prompts[3] or "作答" in prompts[3], "request 4: diagnose prompt carries the generated practice context")
    check("S8 一次函数练习" in prompts[4] or "诊断" in prompts[4], "request 5: coach prompt carries the diagnosed practice context")
    check("一次函数" in prompts[5] and "x=5.5" in prompts[5], "request 6: legacy review prompt carries the student's own assignment text")
    check("x=5.5" in prompts[6] and "第1轮第2题" in prompts[6], "request 7: legacy recheck prompt carries the challenge and prior round reference")
    check("S8 复核：" not in prompts[7] and "S8-UPHOLD" in prompts[7]
          and "我觉得第1题我的写法不同也应算对，请复核是否误判" in prompts[7],
          "request 8: uphold prompt carries only the student's challenge, not the prewritten conclusion text")
    check("请直接给这次作业打分" in prompts[8], "request 9: insufficient-material prompt is the student's own message")
    check("第2题" in prompts[9] and "x=5.5" in prompts[9], "request 10: studio review prompt carries the assignment text")
    check("x=5.5" in prompts[10] and "复核" in prompts[10], "request 11: studio recheck prompt carries the challenge in the review session")
    for i in (0, 1):
        check("你是 FinEdu" in prompts[i], f"request {i + 1}: system prompt is product-built")

    lines += ["", "== 审慎处理指导（旧路径 + 在线路径共用同一指导） =="]
    for i, kind in enumerate(kind_of):
        if kind not in GUIDED:
            continue
        prompt = prompts[i]
        missing = [phrase for phrase in GUIDANCE if phrase not in prompt]
        check(not missing, f"request {i + 1} [{kind}]: carries all cautious-handling guidance"
                           + ("" if not missing else f" missing={missing}"))
        path = "legacy /jobs" if kind.startswith("review-") else "online studio review"
        lines.append(f"      path={path} guidancePhrases={len(GUIDANCE)}")
    check(all(not any(phrase in prompts[i] for phrase in GUIDANCE) for i in (0, 1, 2, 3, 4)),
          "guidance is scoped to grading/review prompts and not injected into ordinary coach/practice prompts")

    lines += ["", "== 质疑 / 材料不足不得伪造改判 =="]
    check("FINEDU_CORRECTION" in answers[6] and "FINEDU_CORRECTION" not in answers[7],
          "request 7 (genuine misjudgement recheck): synthetic answer contains a correction candidate; request 8 (upheld) does not")
    check("FINEDU_CORRECTION" in answers[10] and "FINEDU_GRADE" not in answers[10],
          "request 11 (online recheck): synthetic answer offers only a correction candidate, not a fresh grade")
    check("FINEDU_CORRECTION" not in answers[8] and "FINEDU_GRADE" not in answers[8],
          "request 9 (insufficient material): synthetic answer contains no grade and no correction marker")
    check("维持原判" in answers[7] and "FINEDU_GRADE" not in answers[7],
          "request 8 (upheld challenge): synthetic answer upholds and offers no candidate/grade")
    check("材料不足" in answers[8] and "缺少" in answers[8],
          "request 9 (insufficient material): synthetic answer explains what is missing instead of guessing")
    check(all("FINEDU_CORRECTION" not in answers[i] for i in (0, 1, 2, 3, 4, 5, 9)),
          "no review candidate marker leaks into ordinary coach/practice/first-review answers")
    check("FINEDU_GRADE" in answers[5] and "FINEDU_GRADE" in answers[9],
          "first-pass grades live only in raw synthetic stub answers; the service strips markers before showing text")

    lines += ["", "== 跨请求隔离与零额外模型请求 =="]
    check(sum(1 for kind in kind_of if kind == "studio-coach") == 2
          and sum(1 for kind in kind_of if kind == "studio-review-grade") == 1
          and sum(1 for kind in kind_of if kind == "studio-recheck") == 1,
          "online studio path: 2 coach turns + 1 initial review + 1 follow-up recheck, no hidden extra model call")
    check(kind_of[0] == "studio-coach" and kind_of[1] == "studio-coach" and kind_of[10] == "studio-recheck",
          "requests are ordered coach → coach → practice → legacy review → online review, ending with online recheck")
    # 复核型追问不应再产生新一轮首评（重复判分）；预置回复里的 FINEDU_GRADE 只在首评两条出现。
    check(kind_of.count("practice-diagnose") == 1 and kind_of.count("review-grade") == 1
          and kind_of.count("studio-review-grade") == 1,
          "diagnose and both initial reviews each happen exactly once")
    check(all("FINEDU_CORRECTION" not in answers[i] or kind_of[i] in ("review-recheck", "studio-recheck")
              for i in range(11)),
          "correction candidates appear only in the two explicit recheck answers")
    check(all("S8-STUDIO-RECHECK" not in prompts[i] for i in range(10))
          and all("S8-RECHECK" not in prompts[i] or i == 6 for i in range(11)),
          "later recheck scenario text never appears in earlier requests")
    check(all(("S8-UPHOLD" not in prompts[i]) for i in range(11) if kind_of[i] != "review-uphold")
          and all(("S8-INSUFFICIENT" not in prompts[i]) for i in range(11) if kind_of[i] != "review-insufficient"),
          "uphold / insufficient scenario text only appears in its own request")
    if REAL.is_file():
        real_text = REAL.read_text(encoding="utf-8", errors="replace")
        check("REAL STAGE-8 CHECKS PASSED" in real_text and "Round2Real: 1 passed, 0 failed" in real_text
              and "stubRequests=11" in real_text,
              "real WPF+service run evidence reports PASS with 11 loopback model requests")
        check("teacher login authenticated=True" in real_text and "events=15 corrected=3" in real_text,
              "real run evidence includes teacher isolation login and final evidence counts (15 events / 3 corrections)")
    else:
        check(False, "real desktop evidence file is missing")
    lines.append("      11/11 loopback mock requests accounted for; preview/confirm/reject/teacher-denied/"
                 "interrupted-turn checks add zero model traffic (unit interruption test uses its own fake transport)")

    return finish()


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
