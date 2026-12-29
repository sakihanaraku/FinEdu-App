"""第7阶段真实本地服务 + 真实 WPF + 回环假模型联调入口（仅隔离虚构数据）。

与 5/6 阶段入口、日志和证据文件分开，不覆盖旧证据。不会访问线上模型、真实账号或真实资料。
"""
from __future__ import annotations

import os
import subprocess
import sys
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
EVIDENCE = ROOT / "docs" / "round2" / "evidence"
STUB_LOG = EVIDENCE / "round2-real-model-requests-stage7.jsonl"
OUT_TXT = EVIDENCE / "round2-real-desktop-7stage.txt"
OUT_EXIT = EVIDENCE / "round2-real-desktop-7stage.exit"
EXPORT_DIR = EVIDENCE / "stage7-exports"
EXE = ROOT / "tests" / "Round2Checks" / "bin" / "Release" / "net8.0-windows" / "Round2Checks.exe"
CSPROJ = ROOT / "tests" / "Round2Checks" / "Round2Checks.csproj"


def main() -> int:
    sys.path.insert(0, str(ROOT / "tests"))
    from round2_real_model_stub import base_url, make_stub

    EVIDENCE.mkdir(parents=True, exist_ok=True)
    EXPORT_DIR.mkdir(parents=True, exist_ok=True)
    if STUB_LOG.exists():
        STUB_LOG.unlink()
    print("[real7] building Round2Checks ...", flush=True)
    build = subprocess.run(["dotnet", "build", str(CSPROJ), "-c", "Release", "-v", "q", "--nologo"],
                           cwd=str(ROOT), stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    build_text = build.stdout.decode("utf-8", "replace")
    if build.returncode != 0:
        print(build_text)
        print("[real7] build failed:", build.returncode)
        return 2
    if not EXE.is_file():
        print("[real7] missing exe:", EXE)
        return 2
    server = make_stub(str(STUB_LOG))
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    url = base_url(server)
    env = dict(os.environ)
    env["ROUND2_MODEL_STUB_LOG"] = str(STUB_LOG)
    env["ROUND2_EXPORT_DIR"] = str(EXPORT_DIR)
    print("[real7] model stub at", url, flush=True)
    started = time.time()
    try:
        proc = subprocess.run([str(EXE), "--real", url, "7"], cwd=str(ROOT), env=env,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=600)
        output = proc.stdout.decode("utf-8", "replace")
        code = proc.returncode
    except subprocess.TimeoutExpired as exc:
        output = (exc.stdout or b"").decode("utf-8", "replace") + "\n[real7] TIMEOUT after 600s\n"
        code = 124
    finally:
        server.shutdown()
        server.server_close()
    elapsed = time.time() - started
    header = "[real7] exit=%s elapsed=%.1fs url=%s\n" % (code, elapsed, url)
    OUT_TXT.write_text(header + output, encoding="utf-8")
    OUT_EXIT.write_text(str(code), encoding="utf-8")
    requests = 0
    if STUB_LOG.exists():
        requests = sum(1 for line in STUB_LOG.read_text(encoding="utf-8").splitlines() if line.strip())
    print("[real7] exit=%s elapsed=%.1fs modelRequests=%d" % (code, elapsed, requests))
    print(output)
    print("[real7] evidence:", OUT_TXT.relative_to(ROOT), OUT_EXIT.relative_to(ROOT), STUB_LOG.relative_to(ROOT))
    return code


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
