"""6A/6B/6C + 2C 真实本地服务 + 真实 WPF 桌面联调入口（隔离虚构数据 + 回环假模型）。

与 5 阶段入口（tests/round2_real_desktop_check.py）分开：使用独立的假模型请求日志与证据文件，
不覆盖 5 阶段的任何证据。

1. 在 127.0.0.1 临时端口起 OpenAI 兼容假模型（tests/round2_real_model_stub.py），
   请求与虚构回复记录到 docs/round2/evidence/round2-real-model-requests-stage6.jsonl；
2. 运行 Round2Checks.exe --real <baseUrl> 6：TestProfile 把 LOCALAPPDATA 指向临时目录
   （真实 backend 子进程继承），经真实 Backend.StartAsync/Login 登录本地 teacher，
   驱动真实 MainWindow 完成 6A/6B/6C + 2C 场景；
3. 完整输出、退出码写入 docs/round2/evidence/round2-real-desktop-6stage.{txt,exit}。

不会访问线上服务、真实账号/密钥、生产数据或其他项目。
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
STUB_LOG = EVIDENCE / "round2-real-model-requests-stage6.jsonl"
OUT_TXT = EVIDENCE / "round2-real-desktop-6stage.txt"
OUT_EXIT = EVIDENCE / "round2-real-desktop-6stage.exit"
EXE = ROOT / "tests" / "Round2Checks" / "bin" / "Release" / "net8.0-windows" / "Round2Checks.exe"
CSPROJ = ROOT / "tests" / "Round2Checks" / "Round2Checks.csproj"


def main() -> int:
    sys.path.insert(0, str(ROOT / "tests"))
    from round2_real_model_stub import base_url, make_stub

    EVIDENCE.mkdir(parents=True, exist_ok=True)
    if STUB_LOG.exists():
        STUB_LOG.unlink()

    print("[real6] building Round2Checks ...", flush=True)
    build = subprocess.run(["dotnet", "build", str(CSPROJ), "-c", "Release", "-v", "q", "--nologo"],
                           cwd=str(ROOT), stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    build_text = build.stdout.decode("utf-8", "replace")
    if build.returncode != 0:
        print(build_text)
        print("[real6] build failed:", build.returncode)
        return 2
    if not EXE.is_file():
        print("[real6] missing exe:", EXE)
        return 2

    server = make_stub(str(STUB_LOG))
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    url = base_url(server)
    env = dict(os.environ)
    env["ROUND2_MODEL_STUB_LOG"] = str(STUB_LOG)
    print("[real6] model stub at", url, flush=True)
    started = time.time()
    try:
        proc = subprocess.run([str(EXE), "--real", url, "6"], cwd=str(ROOT), env=env,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=420)
        output = proc.stdout.decode("utf-8", "replace")
        code = proc.returncode
    except subprocess.TimeoutExpired as exc:
        output = (exc.stdout or b"").decode("utf-8", "replace") + "\n[real6] TIMEOUT after 420s\n"
        code = 124
    finally:
        server.shutdown()
        server.server_close()
    elapsed = time.time() - started
    header = "[real6] exit=%s elapsed=%.1fs url=%s\n" % (code, elapsed, url)
    OUT_TXT.write_text(header + output, encoding="utf-8")
    OUT_EXIT.write_text(str(code), encoding="utf-8")
    requests = 0
    if STUB_LOG.exists():
        requests = sum(1 for line in STUB_LOG.read_text(encoding="utf-8").splitlines() if line.strip())
    print("[real6] exit=%s elapsed=%.1fs modelRequests=%d" % (code, elapsed, requests))
    print(output)
    print("[real6] evidence:", OUT_TXT.relative_to(ROOT), OUT_EXIT.relative_to(ROOT), STUB_LOG.relative_to(ROOT))
    return code


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
