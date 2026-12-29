"""Stage 10A: whole-process restart check for the stage-8 correction (isolated synthetic data only).

Process A: Round2Checks.exe --real <loopback stub> 8   (complete stage-8 real flow; writes snapshot)
Process B: Round2Checks.exe --real <loopback stub> 10b (new OS process, same throwaway profile)

Both processes share ONLY a fresh temp LOCALAPPDATA profile (FINEDU_TEST_PROFILE_DIR) that this
driver deletes afterwards.  The loopback fake model stub is local; no online model is called.
Evidence: docs/round2/evidence/stage10-restart-*.txt / .json / .exit
"""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
EVIDENCE = ROOT / "docs" / "round2" / "evidence"
STUB_LOG = EVIDENCE / "round2-real-model-requests-stage10-restart.jsonl"
EXE = ROOT / "tests" / "Round2Checks" / "bin" / "Release" / "net8.0-windows" / "Round2Checks.exe"
CSPROJ = ROOT / "tests" / "Round2Checks" / "Round2Checks.csproj"


def count_lines(path: Path) -> int:
    try:
        return sum(1 for line in path.read_text(encoding="utf-8").splitlines() if line.strip())
    except OSError:
        return 0


def run_phase(tag: str, arg: str, env: dict, url: str, timeout: int):
    started = time.time()
    out_txt = EVIDENCE / f"stage10-restart-process-{tag}.txt"
    out_exit = EVIDENCE / f"stage10-restart-process-{tag}.exit"
    try:
        proc = subprocess.run([str(EXE), "--real", url, arg], cwd=str(ROOT), env=env,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=timeout)
        output = proc.stdout.decode("utf-8", "replace")
        code = proc.returncode
    except subprocess.TimeoutExpired as exc:
        output = (exc.stdout or b"").decode("utf-8", "replace") + f"\n[stage10-restart] TIMEOUT after {timeout}s\n"
        code = 124
    elapsed = time.time() - started
    header = f"[stage10-restart] phase={tag} mode={arg} exit={code} elapsed={elapsed:.1f}s url={url}\n"
    out_txt.write_text(header + output, encoding="utf-8")
    out_exit.write_text(str(code), encoding="utf-8")
    print(f"[stage10-restart] phase={tag} mode={arg} exit={code} elapsed={elapsed:.1f}s", flush=True)
    return code, elapsed, output


def main() -> int:
    sys.path.insert(0, str(ROOT / "tests"))
    from round2_real_model_stub import base_url, make_stub

    EVIDENCE.mkdir(parents=True, exist_ok=True)
    build = subprocess.run(["dotnet", "build", str(CSPROJ), "-c", "Release", "-v", "q", "--nologo"],
                           cwd=str(ROOT), stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    build_text = build.stdout.decode("utf-8", "replace")
    (EVIDENCE / "stage10-restart-build.txt").write_text(build_text, encoding="utf-8")
    if build.returncode != 0:
        print(build_text[-4000:])
        print("[stage10-restart] build failed:", build.returncode)
        return 2
    if not EXE.is_file():
        print("[stage10-restart] missing exe:", EXE)
        return 2
    if STUB_LOG.exists():
        STUB_LOG.unlink()

    profile = Path(tempfile.mkdtemp(prefix="finedu-stage10-restart-"))
    (profile / "FinEduApp").mkdir(parents=True, exist_ok=True)
    state_path = profile / "stage10-state.json"
    env = dict(os.environ)
    env.update({
        "PYTHONUTF8": "1", "PYTHONIOENCODING": "utf-8", "NO_PROXY": "127.0.0.1,localhost",
        "SQLITE3_DLL": "C:/Program Files/Python312/DLLs/sqlite3.dll",
        "ROUND2_MODEL_STUB_LOG": str(STUB_LOG),
        "FINEDU_TEST_PROFILE_DIR": str(profile),
        "ROUND2_STAGE10_STATE": str(state_path),
    })
    env.pop("LOCALAPPDATA", None)  # the test process itself installs the throwaway LOCALAPPDATA

    server = make_stub(str(STUB_LOG))
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    url = base_url(server)
    lines: list[str] = []
    ok = False
    try:
        lines.append(f"profile={profile} (throwaway, deleted by driver)")
        lines.append(f"stub={url} log={STUB_LOG.name}")
        code_a, elapsed_a, _ = run_phase("a-stage8", "8", env, url, 1200)
        a_lines = count_lines(STUB_LOG)
        state_ok = state_path.is_file()
        if state_ok:
            snapshot = state_path.read_text(encoding="utf-8")
            (EVIDENCE / "stage10-restart-state.json").write_text(snapshot, encoding="utf-8")
            try:
                state_obj = json.loads(snapshot)
                lines.append("state_keys=" + ",".join(sorted(state_obj.keys())))
            except ValueError:
                state_ok = False
                lines.append("state_json_invalid=True")
        lines.append(f"process_a exit={code_a} elapsed={elapsed_a:.1f}s state_written={state_ok} stub_lines={a_lines}")

        code_b, elapsed_b, _ = run_phase("b-restart", "10b", env, url, 900)
        b_lines = count_lines(STUB_LOG)
        lines.append(f"process_b exit={code_b} elapsed={elapsed_b:.1f}s stub_lines={b_lines} (delta={b_lines - a_lines})")
        lines.append("note=process B is a separate OS process with a fresh backend; it read process A's persisted state from the shared throwaway profile and made no model request")
        ok = code_a == 0 and code_b == 0 and state_ok and b_lines == a_lines
    finally:
        server.shutdown()
        server.server_close()
        shutil.rmtree(profile, ignore_errors=True)
    lines.append(f"RESULT passed={ok}")
    (EVIDENCE / "stage10-restart-summary.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))
    return 0 if ok else 1


if __name__ == "__main__":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    raise SystemExit(main())
