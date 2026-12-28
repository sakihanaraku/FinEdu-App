"""Interactive regression: an instance must not slip in during the Existing launcher's pause.

The launcher starts normally and stops at its single readiness pause. While it waits,
this test launches the real updated Fix executable from its own isolated temporary copy.
Pressing the key then exercises the post-pause recheck: exit 4, no second process.
"""

from __future__ import annotations

import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import time

from round2fix_existing_launcher_checks import (
    CMD,
    CREATE_NO_WINDOW,
    LAUNCHER_NAME,
    SOURCE_FIX,
    processes,
)


def sha256_text(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def owned(fix: Path) -> list[dict]:
    prefix = str(fix).lower()
    return [p for p in processes() if str(p.get("ExecutablePath") or "").lower().startswith(prefix)]


def main() -> int:
    if processes():
        raise AssertionError("Refusing to disturb existing FinEduApp processes")
    temp = Path(tempfile.mkdtemp(prefix="FinEdu-Fix-Existing-PauseRace-"))
    fix = temp / "FinEduRound2-Fix"
    shared_app = temp / "FinEduRound2-Final" / ".runtime" / "localappdata" / "FinEduApp"
    canary_profile = temp / "parent-localappdata-must-not-be-used"
    output_bytes = bytearray()
    proc: subprocess.Popen[bytes] | None = None
    reader: threading.Thread | None = None
    try:
        shutil.copytree(
            SOURCE_FIX, fix,
            ignore=shutil.ignore_patterns(".runtime", "__pycache__", "*.pyc"),
        )
        shared_app.mkdir(parents=True, exist_ok=False)
        env = os.environ.copy()
        env.pop("FINEDU_NO_PAUSE", None)
        env["LOCALAPPDATA"] = str(canary_profile)
        launcher = fix / LAUNCHER_NAME
        invocation = [CMD, "/d", "/c", str(launcher)]

        print("ISOLATED_LAYOUT=" + str(temp))
        print("COPIED_FIX_OPTIONAL_LAUNCHER_SHA256=" + sha256_text(launcher))
        print("COPIED_FIX_DLL_SHA256=" + sha256_text(fix / "FinEduApp.dll"))
        print("PRE_START_PROCESS_COUNT=0 FINEDU_NO_PAUSE=<unset>")
        proc = subprocess.Popen(
            invocation, cwd=fix, env=env, stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=CREATE_NO_WINDOW,
        )
        assert proc.stdout is not None

        def read_available_output() -> None:
            while True:
                chunk = os.read(proc.stdout.fileno(), 4096)
                if not chunk:
                    return
                output_bytes.extend(chunk)

        reader = threading.Thread(target=read_available_output, daemon=True)
        reader.start()

        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            # cmd localizes the prompt text but keeps the ". . . " suffix.
            if b"Press any key" in output_bytes or b". . . " in output_bytes:
                break
            if proc.poll() is not None:
                raise AssertionError(f"Launcher exited {proc.returncode} before the readiness pause")
            time.sleep(0.1)
        else:
            print("TIMEOUT_OUTPUT=" + repr(bytes(output_bytes[-2000:])))
            print(f"TIMEOUT_PROC_POLL={proc.poll()} ISOLATED_INSTANCE_COUNT={len(owned(fix))}")
            raise AssertionError("Launcher did not reach the interactive readiness pause")
        if proc.poll() is not None or owned(fix):
            raise AssertionError("Launcher must be waiting at pause with no FinEduApp instance yet")
        print("PAUSE_REACHED=True PROCESS_COUNT_AT_PAUSE=0")

        # User (or another entry point) starts the app while the first launcher is waiting.
        competitor = subprocess.Popen(
            [str(fix / "FinEduApp.exe")], cwd=fix, env=env, stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        deadline = time.monotonic() + 20
        live = []
        while time.monotonic() < deadline:
            live = owned(fix)
            if live:
                break
            time.sleep(0.2)
        if len(live) != 1:
            raise AssertionError(f"Expected one isolated competitor instance, got {live}")
        competitor_pid = int(live[0]["ProcessId"])
        if competitor_pid != competitor.pid:
            raise AssertionError(f"Started PID changed: Popen={competitor.pid}, observed={competitor_pid}")
        print(f"INSTANCE_STARTED_DURING_PAUSE_PID={competitor_pid}")

        # Continue the readiness pause. The post-pause check must see the new process
        # before start; there must be no second readiness prompt and no second instance.
        assert proc.stdin is not None
        proc.stdin.write(b"\r\n")
        proc.stdin.flush()
        code = proc.wait(timeout=20)
        reader.join(timeout=5)
        raw_output = bytes(output_bytes)
        prompt_count = raw_output.count(b". . . ")
        text = raw_output.decode("utf-8", errors="replace").replace("\r\n", "\n")
        print(f"LAUNCHER_EXIT_AFTER_KEY={code} READINESS_PROMPT_COUNT={prompt_count}")
        print("LAUNCHER_OUTPUT_AFTER_KEY_BEGIN")
        marker = text.find("[ERROR] One or more")
        print(text[marker:].rstrip() if marker >= 0 else text.rstrip())
        print("LAUNCHER_OUTPUT_AFTER_KEY_END")
        if code != 4:
            raise AssertionError(f"Post-pause running-process guard must exit 4, got {code}")
        if prompt_count != 1:
            raise AssertionError("The interactive normal path must show exactly one readiness pause")
        for phrase in [
            "One or more FinEduApp processes are already running",
            "minimized to the tray",
            "Stopped. No process was ended; nothing was launched or opened.",
        ]:
            if phrase not in text:
                raise AssertionError(f"Missing guard explanation after pause: {phrase}")
        after = owned(fix)
        if [int(p["ProcessId"]) for p in after] != [competitor_pid]:
            raise AssertionError(f"Launcher started a duplicate or changed processes: before=[{competitor_pid}] after={after}")
        print(f"AFTER_KEY_PROCESS_COUNT={len(after)} SAME_COMPETITOR_PID_ALIVE=True SECOND_INSTANCE_STARTED=False")
        if (fix / ".runtime").exists() or canary_profile.exists():
            raise AssertionError("The blocked launcher created its own runtime/profile or used the parent canary")
        print("RESULT=PASS post-pause recheck stops before start; one instance, one pause, no wait after check")
        return 0
    finally:
        if proc is not None and proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
        if reader is not None:
            reader.join(timeout=2)
        # Only the verified isolated executable path is ever in this cleanup.
        for rec in owned(fix):
            subprocess.run(["taskkill.exe", "/PID", str(rec["ProcessId"]), "/T", "/F"],
                           capture_output=True, timeout=20)
        if temp.exists():
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline and owned(fix):
                time.sleep(0.2)
            shutil.rmtree(temp, ignore_errors=True)
            if temp.exists():
                print(f"WARNING temporary directory needs manual cleanup: {temp}", file=sys.stderr)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:
        print(f"RESULT=FAIL: {exc}", file=sys.stderr)
        raise
