"""第9阶段回环假模型请求的独立审计（只读证据 JSONL，不启动服务、不发请求）。

与 C# 联验中的运行时断言分开，重新核对
docs/round2/evidence/round2-real-model-requests-stage9.jsonl 与
docs/round2/evidence/round2-real-desktop-9stage.txt：
31 条请求的明确归类（10 次练习生成 + 10 次诊断 + 10 次交教练 + 1 次真实 studio 讨论）、
只有学生主动操作真实 WPF 练习闭环/主动提问才产生请求；浏览、筛选、局部拓展、纠错预览
与确认、重建、学习档案直达、密集窄屏交互、教师被拒都零新增请求。
其中前 3 轮为 9A 对比练习（A 全错无提示 → B 全对无提示 → C 每题点开本地提示后全对），
之后 1 次真实教练提问（S9-STUDIO）自动入图，再 7 轮真实练习得到 30+ 个密集节点供窄屏验证。
用法：.venv\\Scripts\\python.exe -X utf8 tests\\round2_audit_stage9_requests.py
"""
from __future__ import annotations

import json
import sys
from collections import Counter
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
EVIDENCE = ROOT / "docs" / "round2" / "evidence"
SRC = EVIDENCE / "round2-real-model-requests-stage9.jsonl"
OUT = EVIDENCE / "round2-real-request-audit-stage9.txt"
OUT_EXIT = EVIDENCE / "round2-real-request-audit-stage9.exit"
REAL = EVIDENCE / "round2-real-desktop-9stage.txt"

EXPECTED_KINDS = {
    "practice-generate": 10,
    "practice-diagnose": 10,
    "practice-coach": 10,
    "studio-coach": 1,
}
DENSE_TOPICS = [
    ["数据的收集与整理", "统计初步", "概率初步", "用样本估计总体"],
    ["平面直角坐标系", "勾股定理", "平行四边形", "全等三角形"],
    ["三角形", "线段与角", "相交线与平行线", "有理数"],
    ["有理数运算", "实数", "二次根式", "代数式"],
    ["整式加减", "整式乘法", "乘法公式", "因式分解"],
    ["分式", "分式方程", "反比例函数", "一元一次不等式"],
    ["二元一次方程组", "圆", "公式法", "配方法"],
]
BASE_ROUNDS = [
    {"title": "S9-COMPARE-A", "marker": "S9-COMPARE", "answers": "S9-WRONG-", "hinted": False},
    {"title": "S9-COMPARE-B", "marker": "S9-COMPARE", "answers": "S9-RIGHT-", "hinted": False},
    {"title": "S9-HINT-C", "marker": "S9-HINT", "answers": "S9-RIGHT-", "hinted": True},
]
DENSE_ROUNDS = [
    {"title": f"S9-DENSE-{n}", "marker": f"S9-DENSE-{n}", "answers": "S9-RIGHT-", "hinted": False,
     "topics": DENSE_TOPICS[n - 1]}
    for n in range(1, 8)
]
ROUNDS = BASE_ROUNDS + DENSE_ROUNDS
STUDIO_INDEX = 9
STUDIO_MARKER = "S9-STUDIO"
STUDIO_QUESTION = "请讲讲二次函数的图像和对称轴"

REAL_MARKERS = [
    "empty new-user growth feedback ok",
    "stop/resume reminders real WPF + backend ok",
    "graph default personal / subject view read-only switching ok",
    "practice attempt A ok",
    "practice attempt B ok",
    "practice attempt C ok",
    "personal map valid-contact/filter/node detail/local suggestion preview ok",
    "real WPF studio discussion → automatic 二次函数 map node (discussed, pending verification) ok",
    "回到原对话 located the original studio session/turn without new model requests",
    "verification skip/restore real WPF + backend ok",
    "reminders real WPF + backend ok",
    "self-report vs actual answers: gentle WPF hint only, no rewrite of self-report/profile",
    "classification correction → exclude record → rebuild: map updated, excluded evidence not revived, originals kept, zero model",
    "dense personal map ready from real WPF practice: nodes=32 extraStubRequests=21 answers=40",
    "archive shortcut → same personal map ok: nodes=32",
    "narrow dense map 960x700 interaction ok",
    "REAL STAGE-9 CHECKS PASSED",
]


def norm(value: object) -> str:
    return str(value or "").replace("\r\n", "\n").replace("\r", "\n")


def round_start(index: int) -> int:
    """Round index for the 10 practice loops in the log order (0-2 base, 3-9 dense)."""
    return 3 * index if index < 3 else 10 + 3 * (index - 3)


def main() -> int:
    lines: list[str] = ["[audit-stage9] FinEdu 第二轮第9阶段：回环假模型请求独立审计", ""]
    failed = 0

    def check(ok: bool, message: str) -> None:
        nonlocal failed
        lines.append(("PASS  " if ok else "FAIL  ") + message)
        if not ok:
            failed += 1

    def finish() -> int:
        result = "PASS" if failed == 0 else "FAIL"
        lines.extend(["", f"[audit-stage9] RESULT: {result} "
                           f"({len(rows)} real requests audited; {failed} failed checks)"])
        text = "\n".join(lines) + "\n"
        OUT.write_text(text, encoding="utf-8")
        OUT_EXIT.write_text(str(0 if failed == 0 else 1), encoding="utf-8")
        print(text, end="")
        print("[audit-stage9] evidence:", OUT.relative_to(ROOT), file=sys.stderr)
        return 0 if failed == 0 else 1

    if not SRC.is_file():
        rows: list[dict[str, object]] = []
        lines.append("[audit-stage9] FAIL: missing " + str(SRC.relative_to(ROOT)))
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

    lines.append("[audit-stage9] source: docs/round2/evidence/round2-real-model-requests-stage9.jsonl")
    check(bad_json == 0, f"all log records are JSON objects (bad={bad_json})")
    check(len(rows) == 31, f"exactly thirty-one real model requests were recorded (actual={len(rows)})")
    kinds = Counter(str(row.get("s9Kind") or "") for row in rows)
    check(dict(kinds) == EXPECTED_KINDS, f"request mix matches stage-9 scope (actual={dict(kinds)})")
    check(all(row.get("path") == "/v1/chat/completions" and row.get("model") == "mock-round2"
              and row.get("stream") is True
              and isinstance(row.get("at"), (int, float))
              and isinstance(row.get("prompt"), str) and bool(str(row["prompt"]).strip())
              and isinstance(row.get("s9Answer"), str) and bool(str(row["s9Answer"]).strip())
              for row in rows),
          "each record is a complete loopback-stub completion with timestamp, mock-round2 model, prompt and synthetic answer")
    if len(rows) != 31 or dict(kinds) != EXPECTED_KINDS:
        return finish()

    prompts = [norm(row.get("prompt")) for row in rows]
    answers = [norm(row.get("s9Answer")) for row in rows]
    kind_of = [str(row.get("s9Kind") or "") for row in rows]
    order = ["practice-generate", "practice-diagnose", "practice-coach"] * 3 + ["studio-coach"] \
        + ["practice-generate", "practice-diagnose", "practice-coach"] * 7
    check(kind_of == order,
          "request order: 3 comparison/hint practice loops (generate → diagnose → coach) → 1 real studio discussion → 7 dense practice loops (generate → diagnose → coach)")

    lines += ["", "== 逐轮归类与提示词上下文（10 轮真实 WPF 练习 + 1 次真实教练提问） =="]
    for index, rnd in enumerate(ROUNDS):
        start = round_start(index)
        title, marker, ans, hinted = rnd["title"], rnd["marker"], rnd["answers"], rnd["hinted"]
        gen, diag, coach = prompts[start], prompts[start + 1], prompts[start + 2]
        gen_ans, diag_ans, coach_ans = answers[start], answers[start + 1], answers[start + 2]
        other_titles = [other["title"] for other in ROUNDS if other["title"] != title and other["title"] in gen]
        check(not other_titles and title in gen,
              f"request {start + 1} [practice-generate {title}]: carries its own round title and no other round title")
        check("【练习名称】" in gen and "【题量】" in gen,
              f"request {start + 1} [practice-generate {title}]: built by the real practice generation prompt")
        check(marker in gen_ans and len(gen_ans) > 100,
              f"request {start + 1} [practice-generate {title}]: synthetic answer is the generated question set ({len(gen_ans)} chars)")
        if "topics" in rnd:
            check(all(t in gen_ans for t in rnd["topics"]),
                  f"request {start + 1} [practice-generate {title}]: answer covers its four distinct topics {rnd['topics']}")
        elif hinted:
            check("一元二次方程" in gen_ans, f"request {start + 1} [practice-generate {title}]: answer covers 一元二次方程")
        else:
            check("一次函数" in gen_ans, f"request {start + 1} [practice-generate {title}]: answer covers 一次函数")

        other_in_diag = [other["title"] for other in ROUNDS if other["title"] != title and other["title"] in diag]
        check("请批改下面这套练习的作答" in diag and marker in diag,
              f"request {start + 2} [practice-diagnose {title}]: built by the real diagnosis prompt for this round's questions")
        check(not other_in_diag and f"我的作答：{ans}1" in diag and f"我的作答：{ans}4" in diag,
              f"request {start + 2} [practice-diagnose {title}]: carries the student's own answers {ans}1..4 for this round only")
        wrong = "S9-RIGHT-" if ans == "S9-WRONG-" else "S9-WRONG-"
        check(wrong not in diag, f"request {start + 2} [practice-diagnose {title}]: no answers from a different round leak in")
        check(f"【本次练习】{title}（数学）" in coach and coach.count("【本次练习】") == 1,
              f"request {start + 3} [practice-coach {title}]: the handoff block is built for this round only")
        check("S9 模拟教练记忆分析" in coach_ans and len(coach_ans) > 20,
              f"request {start + 3} [practice-coach {title}]: synthetic answer is the loopback coach memory reply")
        lines.append(f"      round {title}: promptChars={len(gen)}/{len(diag)}/{len(coach)} "
                     f"answerChars={len(gen_ans)}/{len(diag_ans)}/{len(coach_ans)}")

    lines += ["", "== 真实 WPF 教练提问（有效讨论，自动入图） =="]
    studio = prompts[STUDIO_INDEX]
    check(kind_of[STUDIO_INDEX] == "studio-coach" and STUDIO_MARKER in studio and STUDIO_QUESTION in studio,
          "request 10 [studio-coach]: carries the student's own question about 二次函数")
    check(all(other["title"] not in studio for other in ROUNDS) and "【本次练习】" not in studio,
          "request 10 [studio-coach]: carries no practice-round scenario text from earlier rounds")
    check("学习档案" in studio and "二次函数" in answers[STUDIO_INDEX] and "S9 在线教练回答" in answers[STUDIO_INDEX],
          "request 10 [studio-coach]: product-built coach prompt includes the learning context; synthetic answer is the loopback reply about 二次函数")

    lines += ["", "== 跨请求隔离（生成/诊断为当轮专用；教练上下文只累积已发生的真实证据） =="]
    for index, rnd in enumerate(ROUNDS):
        start = round_start(index)
        for kind, prompt in (("generate", prompts[start]), ("diagnose", prompts[start + 1])):
            others = [other["title"] for other in ROUNDS if other["title"] != rnd["title"] and other["title"] in prompt]
            check(not others, f"request {start + 1 if kind == 'generate' else start + 2} [{kind} {rnd['title']}]: no later/other round title leaks into a single-round prompt"
                              + ("" if not others else f" found={others}"))
    check(all(other["title"] not in studio for other in ROUNDS),
          "the later studio question prompt never carries practice-round text")
    check(all("S9-STUDIO" not in prompts[i] for i in range(len(prompts)) if i != STUDIO_INDEX),
          "the real studio question text never appears in any practice request")
    check(all("S8-ONLINE" not in p and "S8-REVIEW" not in p and "S8-RECHECK" not in p for p in prompts),
          "stage-8 scenario markers never leak into stage-9 requests")
    hint_presence = [i for i, p in enumerate(prompts) if "S9-HINT Q1" in p and kind_of[i] != "practice-coach"]
    check(hint_presence == [7], "the S9-HINT question text appears only in round C's own diagnose prompt (generated after its generate request)")

    lines += ["", "== 提示/难度记录：不伪造，也不出现在命题/诊断提示词中 =="]
    check(all("hintUsed" not in p for p in prompts),
          "no prompt injects a fabricated hintUsed field (hint usage is recorded in evidence from real WPF clicks, not asked of the model)")
    real = REAL.is_file()
    if real:
        real_text = REAL.read_text(encoding="utf-8", errors="replace")
        missing = [m for m in REAL_MARKERS if m not in real_text]
        check(not missing, "real WPF+service evidence contains every required PASS section" + ("" if not missing else f" missing={missing}"))
        check("Round2Real: 1 passed, 0 failed" in real_text, "real run reports 1 passed, 0 failed")
        check("stubRequests=31" in real_text and "answers=40" in real_text and "nodes=32" in real_text
              and "change=0%→100%" in real_text and "hinted=使用了提示" in real_text,
              "real WPF+service evidence reports 31 loopback requests, 40 real practice answers, 32 dense-map nodes, the comparable 0%→100% change and the hinted round label")
        check("narrow dense map 960x700 interaction ok" in real_text and "nodes=32" in real_text.split("narrow dense map 960x700 interaction ok", 1)[1][:80],
              "real evidence includes the dense narrow-window interaction section with all 32 nodes")
        check("FAIL" not in real_text, "real WPF+service run has no FAIL line")
        log_lines = [line for line in real_text.splitlines() if "[9R " in line]
        check(len(log_lines) >= 17, f"real run printout shows the per-section PASS logs ({len(log_lines)} logged lines)")
    else:
        check(False, "real desktop evidence file is missing")
    lines.append("      31/31 loopback mock requests accounted for: 10 real WPF practice loops (3 requests each) + 1 explicit studio question;"
                 " every read-only step and every rejected teacher call was asserted to add zero model requests in the real run.")
    return finish()


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
