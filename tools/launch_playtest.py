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
import signal
import subprocess
import sys
import time
from pathlib import Path
from typing import Any, Dict, Tuple

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT / "tools"))

from bridge_client import BridgeClient  # noqa: E402

CREATE_NEW_PROCESS_GROUP = 0x00000200
DETACHED_PROCESS = 0x00000008
HOST_PORT = 19001
CLIENT_PORT = 19002
STOP_FLAG_NAME = "stop.flag"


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
        print(f"[INFO] {label} PID {pid} already exited.", flush=True)
        return
    if expected_start and actual != expected_start:
        print(
            f"[WARN] Refusing to kill {label} PID {pid}: StartTime mismatch "
            f"(expected={expected_start}, actual={actual}).",
            flush=True,
        )
        return
    subprocess.run(
        ["taskkill", "/PID", str(pid), "/T", "/F"],
        capture_output=True,
        text=True,
        timeout=10,
    )
    print(f"[OK] Stopped {label} PID {pid}.", flush=True)


def wait_for_bridge(label: str, port: int, timeout_s: float = 45.0) -> None:
    deadline = time.monotonic() + timeout_s
    last_err = ""
    while time.monotonic() < deadline:
        client = BridgeClient(port, host="127.0.0.1", timeout=3.0)
        try:
            res = client.call("ping", {})
            if res.get("pong") and res.get("mainThreadAlive"):
                print(
                    f"[OK] {label} bridge alive on 127.0.0.1:{port} (scene={res.get('scene')})",
                    flush=True,
                )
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


def clean_playtest_artifacts(playtest_dir: Path, keep_helpers: bool = True) -> None:
    if not keep_helpers:
        clear_dir(playtest_dir)
        return
    playtest_dir.mkdir(parents=True, exist_ok=True)
    exact_names = ("pids.json", STOP_FLAG_NAME, "p1_seen_chat.json", "p2_seen_chat.json")
    for name in exact_names:
        (playtest_dir / name).unlink(missing_ok=True)
    for pattern in ("*.png", "*_report.md", "*.jsonl"):
        for path in playtest_dir.glob(pattern):
            if path.is_file():
                path.unlink(missing_ok=True)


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


def launch_slot(
    slot_dir: Path,
    bridge_port: int,
    nick: str,
    detached: bool = True,
) -> Tuple[subprocess.Popen, Dict[str, Any]]:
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
    creationflags = CREATE_NEW_PROCESS_GROUP | DETACHED_PROCESS if detached else CREATE_NEW_PROCESS_GROUP
    proc = subprocess.Popen(
        args,
        cwd=str(slot_dir),
        creationflags=creationflags,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        close_fds=True,
    )
    time.sleep(0.3)
    start_time = get_process_start_time(proc.pid)
    return proc, {"pid": proc.pid, "start_time": start_time, "port": bridge_port, "nick": nick}


def print_stray_count() -> None:
    chk = subprocess.run(
        ["powershell", "-NoProfile", "-Command", "(Get-Process -Name 'ObraDinn' -ErrorAction SilentlyContinue | Measure-Object).Count"],
        capture_output=True,
        text=True,
        timeout=10,
    )
    print(f"STRAY_OBRADINN_COUNT={chk.stdout.strip()}", flush=True)


def cmd_start() -> int:
    cfg = load_config()
    instances_dir = Path(cfg["instances_dir"])
    playtest_dir = REPO_ROOT / "local" / "playtest"
    pids_file = playtest_dir / "pids.json"

    verify_source()
    if pids_file.is_file():
        print("[INFO] Stopping previous playtest PIDs first...", flush=True)
        cmd_stop()

    clean_playtest_artifacts(playtest_dir, keep_helpers=True)

    _, host_info = launch_slot(instances_dir / "host", HOST_PORT, "InspectorA", detached=True)
    _, client_info = launch_slot(instances_dir / "client", CLIENT_PORT, "InspectorB", detached=True)
    info = {"host": host_info, "client": client_info}
    pids_file.write_text(json.dumps(info, indent=2), encoding="utf-8")

    try:
        wait_for_bridge("host", HOST_PORT)
        wait_for_bridge("client", CLIENT_PORT)
    except Exception:
        cmd_stop()
        raise

    print(
        f"PLAYTEST_READY host_pid={host_info['pid']} host_port={HOST_PORT} "
        f"client_pid={client_info['pid']} client_port={CLIENT_PORT}",
        flush=True,
    )
    return 0


def cmd_serve() -> int:
    cfg = load_config()
    instances_dir = Path(cfg["instances_dir"])
    playtest_dir = REPO_ROOT / "local" / "playtest"
    pids_file = playtest_dir / "pids.json"
    stop_flag = playtest_dir / STOP_FLAG_NAME

    verify_source()
    if pids_file.is_file():
        print("[INFO] Stopping previous playtest PIDs first...", flush=True)
        cmd_stop()

    clean_playtest_artifacts(playtest_dir, keep_helpers=True)

    host_proc, host_info = launch_slot(instances_dir / "host", HOST_PORT, "InspectorA", detached=False)
    client_proc, client_info = launch_slot(instances_dir / "client", CLIENT_PORT, "InspectorB", detached=False)
    info = {"host": host_info, "client": client_info}
    pids_file.write_text(json.dumps(info, indent=2), encoding="utf-8")

    stop_requested = False

    def handle_signal(signum: int, _frame: Any) -> None:
        nonlocal stop_requested
        print(f"[INFO] Received signal {signum}; shutting down playtest instances...", flush=True)
        stop_requested = True

    signal.signal(signal.SIGINT, handle_signal)
    if hasattr(signal, "SIGTERM"):
        signal.signal(signal.SIGTERM, handle_signal)

    try:
        wait_for_bridge("host", HOST_PORT, timeout_s=60.0)
        wait_for_bridge("client", CLIENT_PORT, timeout_s=60.0)
        print(
            f"PLAYTEST_READY host_pid={host_info['pid']} host_port={HOST_PORT} "
            f"client_pid={client_info['pid']} client_port={CLIENT_PORT}",
            flush=True,
        )
        host_warned = False
        client_warned = False
        while not stop_requested and not stop_flag.exists():
            if not host_warned and host_proc.poll() is not None:
                print(f"[WARN] host exited unexpectedly rc={host_proc.returncode}", flush=True)
                host_warned = True
            if not client_warned and client_proc.poll() is not None:
                print(f"[WARN] client exited unexpectedly rc={client_proc.returncode}", flush=True)
                client_warned = True
            time.sleep(1.0)
        if stop_flag.exists():
            print("[INFO] stop.flag detected; shutting down playtest instances...", flush=True)
    finally:
        stop_tracked_pid("host", int(host_info.get("pid", 0)), str(host_info.get("start_time", "")))
        stop_tracked_pid("client", int(client_info.get("pid", 0)), str(client_info.get("start_time", "")))
        pids_file.unlink(missing_ok=True)
        stop_flag.unlink(missing_ok=True)
        print_stray_count()
        verify_source()
    return 0


def cmd_stop() -> int:
    playtest_dir = REPO_ROOT / "local" / "playtest"
    pids_file = playtest_dir / "pids.json"
    stop_flag = playtest_dir / STOP_FLAG_NAME
    if pids_file.is_file():
        playtest_dir.mkdir(parents=True, exist_ok=True)
        stop_flag.write_text("stop\n", encoding="utf-8")
        deadline = time.monotonic() + 5.0
        while pids_file.is_file() and time.monotonic() < deadline:
            time.sleep(0.25)
        if pids_file.is_file():
            info = json.loads(pids_file.read_text(encoding="utf-8"))
            for label in ("host", "client"):
                entry = info.get(label)
                if isinstance(entry, dict):
                    stop_tracked_pid(label, int(entry.get("pid", 0)), str(entry.get("start_time", "")))
            pids_file.unlink(missing_ok=True)
        else:
            print("[OK] Playtest daemon stopped gracefully via stop.flag.", flush=True)
        stop_flag.unlink(missing_ok=True)
    else:
        print("[INFO] No active pids.json found.", flush=True)

    print_stray_count()
    verify_source()
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Start/stop 2-instance Obra Dinn playtest session.")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--start", action="store_true", help="Launch host and client instances.")
    group.add_argument("--serve", action="store_true", help="Launch and hold host and client instances until stopped.")
    group.add_argument("--stop", action="store_true", help="Stop tracked host and client instances.")
    args = parser.parse_args()
    if args.start:
        return cmd_start()
    if args.serve:
        return cmd_serve()
    return cmd_stop()


if __name__ == "__main__":
    raise SystemExit(main())
