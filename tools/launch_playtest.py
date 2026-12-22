#!/usr/bin/env python3
"""Start and cleanly stop a live 2-instance Obra Dinn co-op playtest session.

Reads defaults from <repo>/local/config.json. Never touches the owner's install
or kills processes by image name; only tracked PIDs whose StartTime matches are
terminated.
"""

from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
import time
from pathlib import Path
from typing import Dict, Any

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT / "tools"))

from bridge_client import BridgeClient  # noqa: E402

CREATE_NEW_PROCESS_GROUP = 0x00000200
DETACHED_PROCESS = 0x00000008
HOST_PORT = 19001
CLIENT_PORT = 19002


def load_config() -> Dict[str, Any]:
    cfg_path = REPO_ROOT / "local" / "config.json"
    with cfg_path.open("r", encoding="utf-8") as fh:
        return json.load(fh)


def get_process_start_time(pid: int) -> str:
    cmd = (
        f"$p = Get-Process -Id {pid} -ErrorAction SilentlyContinue; "
        "if ($p) { $p.StartTime.ToUniversalTime().ToString('o') }"
    )
    proc = subprocess.run(
        ["powershell", "-NoProfile", "-Command", cmd],
        capture_output=True,
        text=True,
        timeout=10,
    )
    return proc.stdout.strip()


def stop_tracked_pid(label: str, pid: int, expected_start: str) -> None:
    if pid <= 0:
        return
    actual = get_process_start_time(pid)
    if not actual:
        print(f"[INFO] {label} PID {pid} already exited.")
        return
    if expected_start and actual != expected_start:
        print(
            f"[WARN] Refusing to kill {label} PID {pid}: StartTime mismatch "
            f"(expected={expected_start}, actual={actual})."
        )
        return
    subprocess.run(
        ["taskkill", "/PID", str(pid), "/T", "/F"],
        capture_output=True,
        text=True,
        timeout=10,
    )
    print(f"[OK] Stopped {label} PID {pid}.")


def wait_for_bridge(label: str, port: int, timeout_s: float = 45.0) -> None:
    deadline = time.monotonic() + timeout_s
    last_err = ""
    while time.monotonic() < deadline:
        client = BridgeClient("127.0.0.1", port, timeout=3.0)
        try:
            res = client.call("ping", {})
            if res.get("pong") and res.get("mainThreadAlive"):
                print(f"[OK] {label} bridge alive on 127.0.0.1:{port} (scene={res.get('scene')})")
                return
        except Exception as exc:
            last_err = str(exc)
        finally:
            client.close()
        time.sleep(0.4)
    raise RuntimeError(f"{label} bridge on port {port} did not become ready: {last_err}")


def clear_dir(path: Path) -> None:
    if path.exists():
        shutil.rmtree(path)
    path.mkdir(parents=True, exist_ok=True)


def verify_source() -> None:
    proc = subprocess.run(
        [sys.executable, str(REPO_ROOT / "tools" / "setup_instances.py"), "--verify-source"],
        capture_output=True,
        text=True,
        timeout=30,
    )
    print(proc.stdout.strip())
    if proc.returncode != 0:
        raise RuntimeError(f"Source verification failed: {proc.stderr.strip()}")


def launch_slot(slot_dir: Path, bridge_port: int, nick: str) -> Dict[str, Any]:
    exe = slot_dir / "ObraDinn.exe"
    saves_dir = slot_dir / "saves"
    clear_dir(saves_dir)
    args = [
        str(exe),
        "-screen-width", "800",
        "-screen-height", "450",
        "-screen-fullscreen", "0",
        "-popupwindow",
        f"--coop-bridge-port={bridge_port}",
        f"--coop-save-dir={saves_dir}",
        "--coop-res=800x450",
        f"--coop-nick={nick}",
    ]
    proc = subprocess.Popen(
        args,
        cwd=str(slot_dir),
        creationflags=CREATE_NEW_PROCESS_GROUP | DETACHED_PROCESS,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        close_fds=True,
    )
    time.sleep(0.3)
    start_time = get_process_start_time(proc.pid)
    return {"pid": proc.pid, "start_time": start_time, "port": bridge_port, "nick": nick}


def cmd_start() -> int:
    cfg = load_config()
    instances_dir = Path(cfg["instances_dir"])
    playtest_dir = REPO_ROOT / "local" / "playtest"
    pids_file = playtest_dir / "pids.json"

    verify_source()
    if pids_file.is_file():
        print("[INFO] Stopping previous playtest PIDs first...")
        cmd_stop()

    clear_dir(playtest_dir)

    host_info = launch_slot(instances_dir / "host", HOST_PORT, "InspectorA")
    client_info = launch_slot(instances_dir / "client", CLIENT_PORT, "InspectorB")
    info = {"host": host_info, "client": client_info}
    pids_file.write_text(json.dumps(info, indent=2), encoding="utf-8")

    try:
        wait_for_bridge("host", HOST_PORT)
        wait_for_bridge("client", CLIENT_PORT)
    except Exception:
        cmd_stop()
        raise

    print(f"PLAYTEST_READY host_pid={host_info['pid']} host_port={HOST_PORT} client_pid={client_info['pid']} client_port={CLIENT_PORT}")
    return 0


def cmd_stop() -> int:
    pids_file = REPO_ROOT / "local" / "playtest" / "pids.json"
    if pids_file.is_file():
        info = json.loads(pids_file.read_text(encoding="utf-8"))
        for label in ("host", "client"):
            entry = info.get(label)
            if isinstance(entry, dict):
                stop_tracked_pid(label, int(entry.get("pid", 0)), str(entry.get("start_time", "")))
        pids_file.unlink(missing_ok=True)
    else:
        print("[INFO] No active pids.json found.")

    chk = subprocess.run(
        ["powershell", "-NoProfile", "-Command", "(Get-Process -Name 'ObraDinn' -ErrorAction SilentlyContinue | Measure-Object).Count"],
        capture_output=True,
        text=True,
        timeout=10,
    )
    print(f"STRAY_OBRADINN_COUNT={chk.stdout.strip()}")
    verify_source()
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Start/stop 2-instance Obra Dinn playtest session.")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--start", action="store_true", help="Launch host and client instances.")
    group.add_argument("--stop", action="store_true", help="Stop tracked host and client instances.")
    args = parser.parse_args()
    if args.start:
        return cmd_start()
    return cmd_stop()


if __name__ == "__main__":
    raise SystemExit(main())
