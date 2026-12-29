# -*- coding: utf-8 -*-
"""m11578 退回修复：对真实本地联验的「整份模型请求」做独立一致性审计。

证据来源（只读，全部是隔离临时数据目录 + 回环假模型产生的虚构内容）：
  docs/round2/evidence/round2-real-model-requests.jsonl
  —— tests/round2_real_model_stub.py 记录的真实模型 HTTP 请求（9 条：6 条备课生成 + 3 条进度 AI 提取）。

为什么需要这份审计：
  原真实联验只在 prompt 里找「40 分钟 / 45 分钟」是否出现，漏掉了同一份请求里
  「基础 prompt 的【课时与课型】45 分钟 · 新授课 + 追加块 课时：40 分钟」互相矛盾的情况。
  C# 检查（Round2RealServiceChecks.cs）已改为对整份请求做「必须包含 / 禁止包含 / 仅出现一次」断言；
  本脚本从落盘的 JSONL 再次独立复核同样的不变量，并生成 docs/round2/evidence/round2-real-request-audit.txt。

审计规则：
  - 备课生成（6 条）：基础 prompt 的【课时与课型】/学情说明 与追加的【教学背景与进度】块必须使用同一个
    有效课时/课题背景；整份请求（含上一版教案草稿、修改意见）不得出现被替换的旧值或临时值。
  - 进度 AI 提取（3 条）：只带班级/学科/年级/当前已确认进度/教师描述，不夹带学情背景、偏好或快照。
退出码 0 = 全部通过；1 = 有失败。用法：.venv\\Scripts\\python.exe -X utf8 tests\\round2_audit_model_requests.py
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "docs" / "round2" / "evidence" / "round2-real-model-requests.jsonl"
OUT = ROOT / "docs" / "round2" / "evidence" / "round2-real-request-audit.txt"

LEARNER = "通用学情：基础较弱"
CLASS_BG = "三班背景：需放慢讲解"
TEMP_BG = "临时背景：只讲例题"
TEMP_BG2 = "临时背景二：只做随堂练习"
DESIGN_MARK = "【教学背景与进度"
PROGRESS_MARK = "【教学进度提取】"
TEACHER_DESC = "教师描述：今天讲完了一次函数图像，一次函数性质只讲了一半"
CONFIRMED_PROGRESS = "当前已确认进度：一次函数图像（已完成）；一次函数性质（待讲）"

DESIGN = [
    dict(
        label="generation #1: one-time snapshot (40 min + temporary background); no old 45 minutes in the whole request",
        must=["【课时与课型】40 分钟 · 新授课", "学情说明：" + TEMP_BG, "课时：40 分钟", "课题背景：" + TEMP_BG,
              "本次为一次性任务快照", "班级：三班（八年级 2025）", "班级背景：" + CLASS_BG,
              "已确认长期偏好：无", "已确认实际授课进度：无"],
        forbid=["45 分钟", "学情说明：" + LEARNER, "课题背景：" + LEARNER, "课题背景：" + CLASS_BG, "【课时与课型】45"],
    ),
    dict(
        label="generation #2: restored persisted values (45 min + class background); no temporary 40 minutes / temporary background / snapshot",
        must=["【课时与课型】45 分钟 · 新授课", "学情说明：" + CLASS_BG, "课时：45 分钟", "课题背景：" + CLASS_BG,
              "班级背景：" + CLASS_BG, "已确认长期偏好：无", "已确认实际授课进度：无"],
        forbid=["40 分钟", "临时背景", "一次性任务快照", "学情说明：" + LEARNER, "35 分钟"],
    ),
    dict(
        label="generation #3: persistent change confirmed to 40 minutes; base prompt and appended block agree across the whole request",
        must=["【课时与课型】40 分钟 · 新授课", "学情说明：" + CLASS_BG, "课时：40 分钟", "课题背景：" + CLASS_BG],
        forbid=["45 分钟", "35 分钟", "临时背景", "一次性任务快照"],
    ),
    dict(
        label="generation #4: snapshot cleared before submit; 35 minutes / second temporary background dropped from the whole request",
        must=["【课时与课型】40 分钟 · 新授课", "学情说明：" + CLASS_BG, "课时：40 分钟", "课题背景：" + CLASS_BG],
        forbid=["35 分钟", TEMP_BG2, "一次性任务快照", "45 分钟", TEMP_BG],
    ),
    dict(
        label="generation #5: snapshot dropped by switching to another topic and back",
        must=["【课时与课型】40 分钟 · 新授课", "学情说明：" + CLASS_BG, "课时：40 分钟", "课题背景：" + CLASS_BG],
        forbid=["35 分钟", TEMP_BG2, "一次性任务快照", "45 分钟", TEMP_BG],
    ),
    dict(
        label="generation #6: snapshot dropped by reopening the teaching page",
        must=["【课时与课型】40 分钟 · 新授课", "学情说明：" + CLASS_BG, "课时：40 分钟", "课题背景：" + CLASS_BG],
        forbid=["35 分钟", TEMP_BG2, "一次性任务快照", "45 分钟", TEMP_BG],
    ),
]

PROGRESS = [
    dict(
        label="progress AI extraction #1: no confirmed progress yet; no learner background / preferences / snapshot leak",
        must=["【教学进度提取】", "班级：三班", "学科：数学；年级：八年级", "当前已确认进度：无", TEACHER_DESC],
        forbid=["已确认长期偏好", "课题背景：", "【课时与课型】", "一次性任务快照", CLASS_BG, LEARNER],
    ),
    dict(
        label="progress AI extraction #2: only confirmed progress is listed (pending item stays pending)",
        must=["【教学进度提取】", "班级：三班", "学科：数学；年级：八年级", CONFIRMED_PROGRESS, TEACHER_DESC],
        forbid=["已确认长期偏好", "课题背景：", "【课时与课型】", "一次性任务快照", CLASS_BG, LEARNER],
    ),
    dict(
        label="progress AI extraction #3: cancelled suggestion is not leaked as confirmed progress",
        must=["【教学进度提取】", "班级：三班", "学科：数学；年级：八年级", CONFIRMED_PROGRESS, TEACHER_DESC],
        forbid=["已确认长期偏好", "课题背景：", "【课时与课型】", "一次性任务快照", CLASS_BG, LEARNER, "待确认进度建议"],
    ),
]

DESIGN_ONCE = ["【课时与课型】", "学情说明：", "课题背景："]
PROGRESS_ONCE = ["【教学进度提取】", "教师描述：", "当前已确认进度："]


def audit_prompt(prompt: str, spec: dict, once: list[str], lines: list[str]) -> bool:
    ok = True
    for needle in spec["must"]:
        if needle not in prompt:
            ok = False
            lines.append("    MISSING : %r" % needle)
    for needle in spec["forbid"]:
        if needle in prompt:
            ok = False
            pos = prompt.find(needle)
            context = prompt[max(0, pos - 30):pos + len(needle) + 30].replace("\n", "\\n").replace("\r", "")
            lines.append("    FORBIDDEN: %r (at %d: ...%s...)" % (needle, pos, context))
    for needle in once:
        n = prompt.count(needle)
        if n != 1:
            ok = False
            lines.append("    ONCE    : %r appears %d times (expected 1)" % (needle, n))
    lines.append("    %s  %s" % ("PASS" if ok else "FAIL", spec["label"]))
    return ok


def main() -> int:
    lines: list[str] = []
    lines.append("[audit] source: docs/round2/evidence/round2-real-model-requests.jsonl")
    if not SRC.is_file():
        lines.append("[audit] FAIL: model request log not found; run tests/round2_real_desktop_check.py first")
        OUT.write_text("\n".join(lines) + "\n", encoding="utf-8")
        print("\n".join(lines))
        return 1
    rows = []
    for raw in SRC.read_text(encoding="utf-8").splitlines():
        if raw.strip():
            rows.append(json.loads(raw))
    prompts = [str(r.get("prompt") or "") for r in rows]
    design = [p for p in prompts if DESIGN_MARK in p]
    progress = [p for p in prompts if PROGRESS_MARK in p]
    other = [i + 1 for i, p in enumerate(prompts) if DESIGN_MARK not in p and PROGRESS_MARK not in p]
    lines.append("[audit] requests=%d design=%d progress=%d other=%s" % (len(rows), len(design), len(progress), other))

    failed = 0
    if len(rows) != 9 or len(design) != 6 or len(progress) != 3 or other:
        lines.append("[audit] FAIL: expected 9 requests = 6 lesson-prep generations + 3 progress extractions, no others")
        failed += 1

    lines.append("[audit] == lesson-prep generation requests (whole prompt: base + appended context + revision draft) ==")
    for i, p in enumerate(design):
        if i >= len(DESIGN):
            lines.append("    FAIL  unexpected extra design request #%d (len=%d)" % (i + 1, len(p)))
            failed += 1
            continue
        if not audit_prompt(p, DESIGN[i], DESIGN_ONCE, lines):
            failed += 1
    if len(design) < len(DESIGN):
        lines.append("[audit] FAIL: missing design requests (%d of %d)" % (len(design), len(DESIGN)))
        failed += 1

    lines.append("[audit] == progress AI extraction requests ==")
    for i, p in enumerate(progress):
        if i >= len(PROGRESS):
            lines.append("    FAIL  unexpected extra progress request #%d (len=%d)" % (i + 1, len(p)))
            failed += 1
            continue
        if not audit_prompt(p, PROGRESS[i], PROGRESS_ONCE, lines):
            failed += 1
    if len(progress) < len(PROGRESS):
        lines.append("[audit] FAIL: missing progress requests (%d of %d)" % (len(progress), len(PROGRESS)))
        failed += 1

    ok = failed == 0
    lines.append("[audit] RESULT: %s (%d design + %d progress requests audited, %d failed checks)"
                 % ("PASS" if ok else "FAIL", len(design), len(progress), failed))
    OUT.write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))
    return 0 if ok else 1


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
