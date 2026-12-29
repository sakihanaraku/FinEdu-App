"""独立复核第7阶段真实导出留下的 Word/Markdown 文件（只读证据，不发网络/模型请求）。

使用 python-docx 真正打开最终真实本地服务+WPF联验保留的 .docx，同时逐字读同名 .md：
  1. 改采 v3、练习仍基于 v2（原场景，保留）；
  2. 采用 v2 + 第一套练习 → 确认未采用 v3 → 真实进程重启 → 导出；
  3. 选七年级三班，导出该班已采用适配稿正式正文。
用法（需含 python-docx 的隔离依赖 Python）：
  <bundled python> -X utf8 tests/round2_audit_stage7_exports.py
"""
from __future__ import annotations

import hashlib
import json
import re
import sys
from pathlib import Path

from docx import Document

ROOT = Path(__file__).resolve().parent.parent
REAL_LOG = ROOT / "docs" / "round2" / "evidence" / "round2-real-desktop-7stage.txt"
OUT = ROOT / "docs" / "round2" / "evidence" / "round2-stage7-export-audit.txt"
MANIFEST = ROOT / "docs" / "round2" / "evidence" / "round2-stage7-export-audit.json"

MAIN_TITLE = "S7 一次函数成果联验（虚构） · 组合导出"
V1 = "共同例题：一次函数的描点与连线。\n通用讲解：k 决定直线倾斜方向，b 决定与 y 轴交点。\n课堂小结：同桌互查描点结果。"
V2 = "共同例题：用两点确定一次函数图像。\n通用讲解：k 与 b 对图像位置的影响。\n课堂小结：分层巩固与订正。"
V3 = "第3版教案正文：一次函数图像与分层任务。\nS7仅收藏独有词：只应保存在归档，不进入仅收藏或通用导出。"
V4 = "第4版教案正文：一次函数图像与错例诊断。\n课堂检测改为错例辨析与理由表达。"
E1 = "第一套配套练习正文：依据第2版教案的巩固题与变式。"
ADAPTED = "S7模拟班级适配稿：按本班背景调整的例题与活动。\nS7第二段：保留通用结构，例题坡度仅依据本班档案。\nS7第三段：课堂小结采用本班适用偏好。"
AUDIT_TITLE = "S7 顺序审计·采用二版与第一套练习（虚构）"
AUDIT_V1 = "S7顺序审计第一版旧稿：只作第二版的前身，不能进入重启后的正式导出。"
AUDIT_V2 = "S7顺序审计第二版教案正文：采用两点法描图，并进行分层巩固。\nS7顺序审计第二版独有段落：重启后仍只导出这一版教案。"
AUDIT_V3 = "S7顺序审计第三版未采用正文：虽然已确认成候选，但绝不能进入重启后的旧选择导出。"
AUDIT_DRAFT = "S7顺序审计未确认草稿：暗号ZL94，不是任何正式版本，重启导出绝不能带出。"
AUDIT_E1 = "S7顺序审计第一套练习正文：明确依据第二版教案的课内巩固与变式。"


def norm(value: str) -> str:
    return value.replace("\r\n", "\n").replace("\r", "\n")


def md_from_blocks(title: str, blocks: list[tuple[str, str]]) -> str:
    out = [f"# {title}", ""]
    for heading, body in blocks:
        out += [f"## {heading}", "", body, ""]
    return "\n".join(out).rstrip() + "\n"


def docx_expected(title: str, blocks: list[tuple[str, str]]) -> list[str]:
    paras = [title]
    for heading, body in blocks:
        paras += [heading, *body.split("\n")]
    return paras


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main() -> int:
    lines: list[str] = ["[audit-stage7-exports] FinEdu 第二轮第7阶段实际导出文件独立复核", ""]
    failures = 0
    manifest: list[dict[str, object]] = []

    def check(ok: bool, message: str) -> None:
        nonlocal failures
        lines.append(("PASS  " if ok else "FAIL  ") + message)
        if not ok:
            failures += 1

    if not REAL_LOG.is_file():
        print("missing real stage7 evidence log", file=sys.stderr)
        return 1
    log_text = norm(REAL_LOG.read_text(encoding="utf-8"))
    lines.append("[audit-stage7-exports] source: docs/round2/evidence/round2-real-desktop-7stage.txt")
    check("REAL STAGE-7 CHECKS PASSED" in log_text and "Round2Real: 1 passed, 0 failed" in log_text,
          "final real WPF + local backend + loopback model evidence reports PASS")

    markers = {
        "adopted-v3-exercise-e1": r"7C real files docx=(?P<docx>.+?) \(\d+ bytes.*? md=(?P<md>.+?) \(\d+ bytes",
        "adopted-v2-first-exercise": r"7C Plan94 real files docx=(?P<docx>.+?) \(\d+ bytes.*? md=(?P<md>.+?) \(\d+ bytes",
        "selected-class-adaptation": r"7C class real files docx=(?P<docx>.+?) \(\d+ bytes.*? md=(?P<md>.+?) \(\d+ bytes",
    }
    paths: dict[str, tuple[Path, Path]] = {}
    for name, pattern in markers.items():
        matches = list(re.finditer(pattern, log_text))
        if len(matches) != 1:
            check(False, f"{name}: exactly one retained file pair is logged for the final run (found={len(matches)})")
            continue
        docx_path = Path(matches[0].group("docx"))
        md_path = Path(matches[0].group("md"))
        paths[name] = (docx_path, md_path)
    audit_dir = (ROOT / "docs" / "round2" / "evidence" / "stage7-exports" / "audited-scenarios").resolve()
    check(len(paths) == 3, "all three final real export pairs were located in the successful run log")

    def verify(name: str, label: str, title: str, variants: list[list[tuple[str, str]]], forbidden: list[str]) -> None:
        nonlocal failures
        lines.extend(["", f"== {label} =="])
        if name not in paths:
            check(False, f"{name}: evidence pair unavailable")
            return
        docx_path, md_path = paths[name]
        check(docx_path.is_file() and md_path.is_file(), f"{name}: both retained files exist ({docx_path.name}, {md_path.name})")
        check(docx_path.resolve().parent == audit_dir and md_path.resolve().parent == audit_dir
              and docx_path.suffix == ".docx" and md_path.suffix == ".md" and docx_path.stem == md_path.stem,
              f"{name}: retained Word/Markdown pair is under audited-scenarios with matching role-named stem")
        if not (docx_path.is_file() and md_path.is_file()):
            return
        try:
            document = Document(str(docx_path))
            paragraphs = [norm(p.text) for p in document.paragraphs]
            markdown = norm(md_path.read_text(encoding="utf-8"))
        except Exception as exc:  # noqa: BLE001 - audit must report unreadable actual artifacts
            check(False, f"{name}: real files open successfully with python-docx and UTF-8 (error={exc})")
            return
        check(True, f"{name}: opened actual docx with python-docx ({len(paragraphs)} paragraphs) and read Markdown UTF-8")
        expected_docx_variants = [docx_expected(title, blocks) for blocks in variants]
        expected_md_variants = [md_from_blocks(title, blocks) for blocks in variants]
        check(paragraphs in expected_docx_variants,
              f"{name}: docx paragraphs match the exact whitelist (title + chosen content headings/bodies), with no extra paragraph")
        check(markdown in expected_md_variants,
              f"{name}: Markdown equals the exact whitelist (title + chosen content headings/bodies), with no extra line")
        for token, where in [(t, w) for w in ("docx", "md") for t in forbidden]:
            haystack = "\n".join(paragraphs) if where == "docx" else markdown
            check(norm(token) not in haystack, f"{name}: {where} excludes forbidden content [{token[:34]}{'…' if len(token) > 34 else ''}]")
        for where, haystack in (("docx", "\n".join(paragraphs)), ("md", markdown)):
            for prompt_meta in ("轻提示", "仍基于更早", "通用回落", "明确回落", "本班已采用", "通用已采用", "已失效", "不阻断导出"):
                check(prompt_meta not in haystack, f"{name}: {where} excludes UI prompt/metadata [{prompt_meta}]")
        lines.extend([f"      docx={docx_path}", f"      md={md_path}", f"      bytes={docx_path.stat().st_size}/{md_path.stat().st_size}"])
        for paragraph in paragraphs:
            lines.append("      DOCX| " + paragraph.replace("\n", "\\n"))
        for paragraph in markdown.splitlines():
            if paragraph:
                lines.append("      MD| " + paragraph)
        manifest.append({
            "group": name, "label": label, "title": title, "docx": str(docx_path), "md": str(md_path),
            "docxSha256": sha256(docx_path), "mdSha256": sha256(md_path),
            "paragraphs": paragraphs, "markdown": markdown,
        })

    verify(
        "adopted-v3-exercise-e1", "场景一（保留）：改采第3版教案 + 仍基于第2版的第一套练习",
        MAIN_TITLE,
        [
            [("教案 · S7 一次函数成果联验（虚构）（第3版）", V3), ("练习 · 第一套配套练习（第1版）", E1)],
            [("练习 · 第一套配套练习（第1版）", E1), ("教案 · S7 一次函数成果联验（虚构）（第3版）", V3)],
        ],
        [V2, V4, "S7未采用草稿正文", ADAPTED, "S7其他班专属正文", "S7模拟配套更新练习候选", AUDIT_TITLE, AUDIT_V2,
         AUDIT_E1, "S7跨年复用独立课题（虚构）", "S7跨年复用副本已改正文", "S7人工检索词", "S7归档检索"],
    )
    if manifest:
        first = manifest[0]
        check(first["paragraphs"] is not None and V3 in "\n".join(first["paragraphs"]) and E1 in "\n".join(first["paragraphs"]),
              "adopted-v3-exercise-e1: required adopted v3 lesson and first exercise bodies are present in opened Word content")
        check(V2 not in "\n".join(first["paragraphs"]) and V4 not in "\n".join(first["paragraphs"]),
              "adopted-v3-exercise-e1: old lesson v2 and later unrelated v4 are absent")

    verify(
        "adopted-v2-first-exercise", "场景二（新增）：采用第2版 + 第一套练习 → 未采用第3版 → 真实重启 → 导出",
        AUDIT_TITLE + " · 组合导出",
        [
            [("教案 · " + AUDIT_TITLE + "（第2版）", AUDIT_V2), ("练习 · 第一套配套练习（第1版）", AUDIT_E1)],
            [("练习 · 第一套配套练习（第1版）", AUDIT_E1), ("教案 · " + AUDIT_TITLE + "（第2版）", AUDIT_V2)],
        ],
        [AUDIT_V1, AUDIT_V3, AUDIT_DRAFT, "（第3版）", "第3版教案正文", "ZL94", V1, V2, V3, V4, E1, ADAPTED,
         "S7其他班专属正文", "S7模拟配套更新练习候选", "S7人工检索词", "S7归档检索", "S7跨年复用独立课题（虚构）", MAIN_TITLE],
    )
    if len(manifest) >= 2:
        second = manifest[1]
        check(AUDIT_V2 in "\n".join(second["paragraphs"]) and AUDIT_E1 in "\n".join(second["paragraphs"]),
              "adopted-v2-first-exercise: opened restarted Word contains adopted second-version lesson and first-exercise bodies")
        check("第2版" in "\n".join(second["paragraphs"]) and AUDIT_V3 not in "\n".join(second["paragraphs"])
              and AUDIT_DRAFT not in "\n".join(second["paragraphs"]),
              "adopted-v2-first-exercise: only second-version lesson is present; generated-but-unadopted third version and ZL94 draft are absent")

    verify(
        "selected-class-adaptation", "场景三（选班补充）：选择七年级三班后导出该班已采用适配稿正式正文",
        MAIN_TITLE,
        [[("教案 · S7 一次函数成果联验（虚构）（第1版）", ADAPTED)]],
        [V1, V2, V3, V4, E1, AUDIT_TITLE, AUDIT_V2, AUDIT_E1, "S7其他班专属正文", "S7模拟配套更新练习候选",
         "S7人工检索词", "S7归档检索", "S7跨年复用独立课题（虚构）", "S7跨年复用副本已改正文"],
    )
    if len(manifest) >= 3:
        third = manifest[2]
        check(ADAPTED in "\n".join(third["paragraphs"]) and "S7模拟班级适配稿" in third["markdown"],
              "selected-class-adaptation: actual Word and Markdown contain the full adopted class-c3 adaptation body")
        check(V4 not in "\n".join(third["paragraphs"]) and "S7其他班专属正文" not in "\n".join(third["paragraphs"]),
              "selected-class-adaptation: general v4 and other-class adopted lesson do not replace the selected class's body")

    lines += ["", "== 留存检查 =="]
    check(len(manifest) == 3, f"three actual Word/Markdown pairs were independently opened and audited (actual={len(manifest)})")
    docx_ids = {p[0].stem.split("-")[-1] for p in paths.values()} if len(paths) == 3 else set()
    check(len(docx_ids) == 3, f"each group has its own export id and distinct retained files (ids={sorted(docx_ids)})")
    check(all(len(p[0].read_bytes()) > 500 and p[0].suffix == ".docx" for p in paths.values()),
          "all three retained Word files are non-empty OOXML documents opened by python-docx")
    check(all(len(p[1].read_text(encoding="utf-8")) > 100 for p in paths.values()),
          "all three retained Markdown files are non-empty UTF-8 bodies")
    result = "PASS" if failures == 0 else "FAIL"
    lines += ["", f"[audit-stage7-exports] RESULT: {result} (3 real export pairs audited: original v3+e1, restarted v2+e1 without unadopted v3/draft, selected-class adopted adaptation; {failures} failed checks)"]
    text = "\n".join(lines) + "\n"
    OUT.write_text(text, encoding="utf-8")
    MANIFEST.write_text(json.dumps({
        "result": result, "realLog": str(REAL_LOG), "failures": failures, "artifacts": manifest,
    }, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(text, end="")
    print("[audit-stage7-exports] evidence:", OUT.relative_to(ROOT), MANIFEST.relative_to(ROOT), file=sys.stderr)
    return 0 if failures == 0 else 1


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
