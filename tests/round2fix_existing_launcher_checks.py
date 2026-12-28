"""Isolated regression for the optional Existing launcher's running-process guard.

Only a temporary sibling layout is created. The real Final runtime/profile is never
read, copied or launched. Cleanup targets only the FinEduApp process tree launched
from this run's verified temporary path.
"""

from __future__ import annotations

import ctypes
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time


REPO = Path(__file__).resolve().parent.parent
SOURCE_FIX = REPO / "dist" / "FinEduRound2-Fix"
LAUNCHER_NAME = "Start-FinEduRound2-Fix-Existing.cmd"
POWERSHELL = shutil.which("powershell.exe") or r"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"
CMD = os.environ.get("ComSpec") or r"C:\Windows\System32\cmd.exe"
CREATE_NO_WINDOW = 0x08000000


def ps(script: str) -> str:
    result = subprocess.run(
        [POWERSHELL, "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script],
        capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=20,
    )
    if result.returncode != 0:
        raise RuntimeError(f"PowerShell failed ({result.returncode}): {result.stderr.strip()}")
    return result.stdout.strip()


def processes() -> list[dict]:
    script = (
        "$items = @(Get-CimInstance Win32_Process -Filter \"Name='FinEduApp.exe'\" | "
        "Select-Object ProcessId,ExecutablePath,CommandLine); "
        "if ($items.Count -eq 0) { '[]' } else { $items | ConvertTo-Json -Compress }"
    )
    raw = ps(script)
    value = json.loads(raw)
    return value if isinstance(value, list) else [value]


def run_launcher(invocation: list[str], cwd: Path, env: dict[str, str], log: Path, timeout: int) -> int:
    # Redirect to a file rather than PIPE: the first successful `start` leaves the GUI
    # child owning inherited handles. A pipe would make the launcher call wait for EOF
    # until the app itself exited, even though cmd.exe had already returned.
    with log.open("wb") as output:
        result = subprocess.run(
            invocation, cwd=cwd, env=env, stdout=output, stderr=subprocess.STDOUT,
            timeout=timeout, creationflags=CREATE_NO_WINDOW,
        )
    return result.returncode


def main() -> int:
    if not (SOURCE_FIX / LAUNCHER_NAME).is_file() or not (SOURCE_FIX / "FinEduApp.exe").is_file():
        raise AssertionError("Updated Fix package or optional Existing launcher is missing")
    existing = processes()
    if existing:
        raise AssertionError(f"Refusing to disturb existing FinEduApp processes: {existing}")

    temp = Path(tempfile.mkdtemp(prefix="FinEdu-Fix-Existing-ProcessCheck-"))
    fix = temp / "FinEduRound2-Fix"
    final_app = temp / "FinEduRound2-Final" / ".runtime" / "localappdata" / "FinEduApp"
    canary_parent_profile = temp / "parent-localappdata-must-not-be-used"
    launched_pid: int | None = None
    try:
        shutil.copytree(
            SOURCE_FIX, fix,
            ignore=shutil.ignore_patterns(".runtime", "__pycache__", "*.pyc"),
        )
        final_app.mkdir(parents=True, exist_ok=False)
        env = os.environ.copy()
        env["FINEDU_NO_PAUSE"] = "1"
        env["LOCALAPPDATA"] = str(canary_parent_profile)
        launcher = fix / LAUNCHER_NAME
        invocation = [CMD, "/d", "/c", str(launcher)]
        first_log = temp / "first-launcher-output.txt"
        second_log = temp / "second-launcher-output.txt"

        print("ISOLATED_LAYOUT=" + str(temp))
        print("COPIED_FIX_OPTIONAL_LAUNCHER_SHA256=" + __import__("hashlib").sha256(launcher.read_bytes()).hexdigest())
        print("COPIED_FIX_DLL_SHA256=" + __import__("hashlib").sha256((fix / "FinEduApp.dll").read_bytes()).hexdigest())
        print("START_GUARD_EMPTY_PROCESS_LIST=[]")
        first_code = run_launcher(invocation, fix, env, first_log, timeout=30)
        print(f"FIRST_LAUNCH_EXIT={first_code}")
        if first_code != 0:
            print(first_log.read_text(encoding="utf-8", errors="replace"))
            raise AssertionError("Existing launcher should start when no FinEduApp process exists")
        deadline = time.monotonic() + 25
        while time.monotonic() < deadline:
            live = processes()
            ours = [p for p in live if str(p.get("ExecutablePath") or "").lower().startswith(str(fix).lower())]
            if ours:
                break
            time.sleep(0.2)
        else:
            raise AssertionError("Actual Fix process did not start from the isolated copy")
        if len(ours) != 1:
            raise AssertionError(f"Expected exactly one isolated FinEduApp process, got {ours}")
        launched_pid = int(ours[0]["ProcessId"])
        print(f"STARTED_PID={launched_pid} PATH_UNDER_TEMP={ours[0]['ExecutablePath']}")

        # Wait for the real custom window, then hide it to model the same hidden-process
        # state as the app's tray path (Hide keeps FinEduApp running under the same name).
        hwnd = 0
        for _ in range(80):
            handle_raw = ps(
                f"$p = Get-Process -Id {launched_pid} -ErrorAction Stop; "
                "$p.Refresh(); [string]$p.MainWindowHandle"
            )
            hwnd = int(handle_raw or "0")
            if hwnd:
                break
            time.sleep(0.2)
        if not hwnd:
            raise AssertionError("The real isolated Fix window did not appear")
        user32 = ctypes.windll.user32
        if not user32.ShowWindowAsync(ctypes.c_void_p(hwnd), 0):
            raise AssertionError("Could not hide the isolated Fix window for the hidden-process check")
        for _ in range(25):
            if not user32.IsWindowVisible(ctypes.c_void_p(hwnd)):
                break
            time.sleep(0.1)
        if user32.IsWindowVisible(ctypes.c_void_p(hwnd)):
            raise AssertionError("The isolated Fix window is still visible")
        print(f"HIDDEN_WINDOW_HWND={hwnd} IS_WINDOW_VISIBLE=False (tray path also keeps FinEduApp.exe alive while hidden)")

        started = time.monotonic()
        second_code = run_launcher(invocation, fix, env, second_log, timeout=15)
        elapsed_ms = round((time.monotonic() - started) * 1000)
        output = second_log.read_text(encoding="utf-8", errors="replace").replace("\r\n", "\n")
        print(f"SECOND_LAUNCH_EXIT={second_code} ELAPSED_MS={elapsed_ms}")
        print("SECOND_LAUNCH_OUTPUT_BEGIN")
        print(output.rstrip())
        print("SECOND_LAUNCH_OUTPUT_END")
        if second_code != 4:
            raise AssertionError(f"Running-process guard must stop with exit code 4, got {second_code}")
        required = [
            "One or more FinEduApp processes are already running",
            "minimized to the tray",
            "Fully exit ALL FinEduApp instances",
            "Stopped. No process was ended; nothing was launched or opened.",
        ]
        for phrase in required:
            if phrase not in output:
                raise AssertionError(f"Missing guard explanation: {phrase}")
        after = processes()
        ours_after = [p for p in after if str(p.get("ExecutablePath") or "").lower().startswith(str(fix).lower())]
        if [int(p["ProcessId"]) for p in ours_after] != [launched_pid]:
            raise AssertionError(f"Guard changed the isolated process list: before=[{launched_pid}] after={ours_after}")
        if not user32.IsWindowVisible(ctypes.c_void_p(hwnd)):
            hidden_still = True
        else:
            hidden_still = False
        print(f"AFTER_GUARD_PROCESS_COUNT={len(ours_after)} SAME_PID_ALIVE=True STILL_HIDDEN={hidden_still}")
        if not hidden_still:
            raise AssertionError("Guard unexpectedly restored or altered the hidden process")
        print("RESULT=PASS running FinEduApp guard stops before pause/launch and ends nothing")
        return 0
    finally:
        owned = [int(p["ProcessId"]) for p in processes()
                 if str(p.get("ExecutablePath") or "").lower().startswith(str(fix).lower())]
        # Only process trees whose executable was inside this run's unique temporary folder
        # are ever stopped. The launcher itself never stops any process.
        for pid in owned:
            subprocess.run(["taskkill.exe", "/PID", str(pid), "/T", "/F"],
                           capture_output=True, timeout=20)
        if owned:
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline:
                ours_live = [p for p in processes()
                             if str(p.get("ExecutablePath") or "").lower().startswith(str(fix).lower())]
                if not ours_live:
                    break
                time.sleep(0.2)
        if temp.exists():
            # The app can briefly release its isolated runtime/log handles after process exit.
            shutil.rmtree(temp, ignore_errors=True)
            if temp.exists():
                print(f"WARNING temporary directory needs manual cleanup: {temp}", file=sys.stderr)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:
        print(f"RESULT=FAIL: {exc}", file=sys.stderr)
        raise
