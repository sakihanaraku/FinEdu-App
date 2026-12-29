"""Stage 10A: rerun stages 5-9 real desktop flows (real local backend subprocess + real WPF +
loopback fake model) and their request audits without overwriting any pre-stage-10 evidence.

Every driver/audit module is imported unchanged; only its module-level output paths are
redirected to stage10-real-* files.  A compact summary goes to evidence/stage10-real-summary.txt.
"""
from __future__ import annotations

import contextlib
import importlib
import io
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
EV = ROOT / "docs" / "round2" / "evidence"
sys.path.insert(0, str(ROOT))
sys.path.insert(0, str(ROOT / "tests"))

REAL = [
    ("5", "round2_real_desktop_check"),
    ("6", "round2_real_desktop_check_stage6"),
    ("7", "round2_real_desktop_check_stage7"),
    ("8", "round2_real_desktop_check_stage8"),
    ("9", "round2_real_desktop_check_stage9"),
]
AUDITS = [
    ("5", "round2_audit_model_requests"),
    ("6", "round2_audit_stage6_requests"),
    ("7", "round2_audit_stage7_requests"),
    ("8", "round2_audit_stage8_requests"),
    ("9", "round2_audit_stage9_requests"),
]


def redirect(mod, n: str, txt: Path):
    if hasattr(mod, "SRC"):
        mod.SRC = mod.STUB_LOG if hasattr(mod, "STUB_LOG") else EV / f"stage10-real-stage{n}-model-requests.jsonl"
    if hasattr(mod, "OUT"):
        mod.OUT = EV / f"stage10-real-audit-stage{n}.txt"
    if hasattr(mod, "OUT_EXIT"):
        mod.OUT_EXIT = EV / f"stage10-real-audit-stage{n}.exit"
    if hasattr(mod, "REAL"):
        mod.REAL = txt


def main() -> int:
    summary: list[str] = []
    ok = True
    wanted = {a for a in sys.argv[1:] if a in {"5", "6", "7", "8", "9"}}
    for n, name in REAL:
        if wanted and n not in wanted:
            continue
        mod = importlib.import_module(name)
        txt = EV / f"stage10-real-stage{n}.txt"
        mod.OUT_TXT = txt
        mod.OUT_EXIT = EV / f"stage10-real-stage{n}.exit"
        mod.STUB_LOG = EV / f"stage10-real-stage{n}-model-requests.jsonl"
        buf = io.StringIO()
        t0 = time.time()
        with contextlib.redirect_stdout(buf):
            try:
                code = mod.main()
            except Exception as ex:  # keep other stages running, report the failure verbatim
                import traceback
                traceback.print_exc(file=buf)
                code = 99
        elapsed = time.time() - t0
        out = buf.getvalue()
        (EV / f"stage10-real-stage{n}-driver.txt").write_text(out, encoding="utf-8")
        tail = [l for l in out.splitlines() if ("modelRequests=" in l or "Round2Real:" in l)]
        line = f"REAL stage{n} exit={code} driver_elapsed={elapsed:.1f}s | " + " || ".join(tail[-2:])
        print(line, flush=True)
        summary.append(line)
        if code != 0:
            ok = False

    for n, name in AUDITS:
        if wanted and n not in wanted:
            continue
        mod = importlib.import_module(name)
        txt = EV / f"stage10-real-stage{n}.txt"
        redirect(mod, n, txt)
        buf = io.StringIO()
        t0 = time.time()
        with contextlib.redirect_stdout(buf):
            try:
                code = mod.main()
            except Exception:
                import traceback
                traceback.print_exc(file=buf)
                code = 99
        elapsed = time.time() - t0
        out = buf.getvalue()
        audit_txt = EV / f"stage10-real-audit-stage{n}.txt"
        if not audit_txt.exists():
            audit_txt.write_text(out, encoding="utf-8")
        fails = [l for l in out.splitlines() if l.startswith("FAIL")]
        last = [l for l in out.splitlines() if "RESULT" in l]
        line = f"AUDIT stage{n} exit={code} elapsed={elapsed:.1f}s | " + (last[-1][:200] if last else "no RESULT line")
        if fails:
            line += " | FAILS: " + " || ".join(f[:200] for f in fails[:3])
        print(line, flush=True)
        summary.append(line)
        if code != 0:
            ok = False

    summary.append(f"RESULT passed={ok}")
    if not wanted:
        (EV / "stage10-real-summary.txt").write_text("\n".join(summary) + "\n", encoding="utf-8")
    else:
        (EV / ("stage10-real-rerun-" + "-".join(sorted(wanted)) + ".txt")).write_text("\n".join(summary) + "\n", encoding="utf-8")
    print("\n".join(summary))
    return 0 if ok else 1


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
