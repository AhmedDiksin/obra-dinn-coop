#!/usr/bin/env python3
"""Automated 9-gate co-op QA runner for obra-dinn-coop (Python 3.12 stdlib only).

Runs empirically against two isolated Return of the Obra Dinn instances provisioned
by tools/setup_instances.py. Reads local paths from local/config.json (no hardcoded
personal paths or usernames).

Usage:
    python3.12.exe tools/run_qa.py --gate all
    python3.12.exe tools/run_qa.py --gate handshake_and_snapshot
"""

from __future__ import annotations

import argparse
import concurrent.futures
import csv
import ctypes
from ctypes import wintypes
import importlib.util
import json
import math
import os
import re
import shutil
import subprocess
import sys
import threading
import time
import traceback
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

REPO_ROOT = Path(__file__).resolve().parent.parent
TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from bridge_client import BridgeClient, BridgeError  # noqa: E402

HOST_BRIDGE_PORT = 19001
CLIENT_BRIDGE_PORT = 19002
COOP_PORT = 27777
MIN_FREE_RAM_GB = 2.0

SW_SHOWMINNOACTIVE = 7
DETACHED_PROCESS = 0x00000008
CREATE_NEW_PROCESS_GROUP = 0x00000200
CREATE_BREAKAWAY_FROM_JOB = 0x01000000

ALL_GATES = [
    "scorer_self_test",
    "handshake_and_snapshot",
    "boarding_and_trunk_sync",
    "movement_puppet_and_ping",
    "first_memory_coop",
    "book_fates_and_lock_sync",
    "late_join_and_reconnect",
    "chaos_bad_wifi",
    "mutation_twins",
]

CRASH_PATTERNS = (
    "Unhandled Exception",
    "NullReferenceException",
    "MissingMethodException",
    "TypeLoadException",
    "InvalidProgramException",
    "Harmony patch failed",
    "FATAL:",
    "StackOverflowException",
    "AccessViolationException",
    "OutOfMemoryException",
)

BENIGN_LOG_SUBSTRINGS = (
    "isBatchMode",
    "SteamAPI_Init",
    "SteamAPI.Init",
    "DllCheck",
    "goldberg",
)


# --------------------------------------------------------------------------- config / utils


def load_config(config_path: Path) -> dict[str, Any]:
    if not config_path.is_file():
        return {}
    with config_path.open("r", encoding="utf-8") as fh:
        data = json.load(fh)
    return data if isinstance(data, dict) else {}


def _poll_sleep(seconds: float) -> None:
    """Cancellable event wait used strictly inside condition-polling loops."""
    threading.Event().wait(max(0.01, seconds))


def wait_until(
    predicate: Callable[[], Any],
    timeout_s: float,
    desc: str,
    interval_s: float = 0.15,
    health_cb: Callable[[], None] | None = None,
) -> Any:
    deadline = time.monotonic() + timeout_s
    last_err: Exception | None = None
    last_health = 0.0
    while True:
        now = time.monotonic()
        if health_cb is not None and (now - last_health >= 1.5):
            last_health = now
            health_cb()
        try:
            val = predicate()
            if val:
                return val
        except (BridgeError, OSError, TimeoutError, ConnectionError) as exc:
            last_err = exc
        if time.monotonic() >= deadline:
            extra = f" (last error: {last_err})" if last_err is not None else ""
            raise TimeoutError(f"Timed out after {timeout_s:.1f}s waiting for: {desc}{extra}")
        _poll_sleep(interval_s)


def dist3(a: dict[str, Any], b: dict[str, Any]) -> float:
    dx = float(a["x"]) - float(b["x"])
    dy = float(a["y"]) - float(b["y"])
    dz = float(a["z"]) - float(b["z"])
    return math.sqrt(dx * dx + dy * dy + dz * dz)


def read_crew_valid_fates(base_dir: Path, crew_ids: list[str]) -> dict[str, str]:
    """Read authoritative valid fateId values directly from local base resources.assets."""
    assets_path = base_dir / "ObraDinn_Data" / "resources.assets"
    if not assets_path.is_file():
        raise FileNotFoundError(f"resources.assets not found at {assets_path}")
    data = assets_path.read_bytes()
    result: dict[str, str] = {}
    for cid in crew_ids:
        pat = b"(?:^|\n)" + cid.encode("ascii") + rb",\d+,"
        m = re.search(pat, data)
        if not m:
            raise RuntimeError(f"Could not locate crew CSV row for '{cid}' in {assets_path}")
        chunk = data[m.start(): m.start() + 600].decode("utf-8", errors="replace").lstrip()
        row = next(csv.reader(chunk.splitlines()))
        if len(row) < 8 or not row[7].strip():
            raise RuntimeError(f"Unexpected CSV format for crew '{cid}': {row!r}")
        first_fate = row[7].split(",")[0].strip()
        result[cid] = first_fate
    return result


# --------------------------------------------------------------------------- scorer


def score_gate_output(
    gate_name: str,
    output_text: str,
    timed_out: bool = False,
    crash_markers: list[str] | None = None,
) -> str:
    """Real scorer function exercised by both live gates and scorer_self_test."""
    if timed_out:
        return "TIMEOUT"

    if crash_markers:
        return "FAIL"

    lower = output_text.lower()
    for pat in CRASH_PATTERNS:
        if pat.lower() in lower:
            return "FAIL"

    if "statehash mismatch" in lower:
        return "FAIL"

    result_lines = []
    for line in output_text.splitlines():
        s = line.strip()
        m = re.match(r"^RESULT:\s*(PASS|FAIL|TIMEOUT)\b", s, flags=re.IGNORECASE)
        if m:
            result_lines.append(m.group(1).upper())

    if len(result_lines) != 1:
        return "FAIL"

    status = result_lines[0]
    if status == "PASS":
        return "PASS"
    if status == "TIMEOUT":
        return "TIMEOUT"
    return "FAIL"


# --------------------------------------------------------------------------- gameslot & PID tracking


def _load_gameslot_module(coop_anything_dir: Path, state_dir: Path) -> Any | None:
    gs_path = coop_anything_dir / "tools" / "gameslot" / "gameslot.py"
    if not gs_path.is_file():
        return None
    os.environ["GAMESLOT_DIR"] = str(state_dir)
    spec = importlib.util.spec_from_file_location("coop_gameslot", gs_path)
    if spec is None or spec.loader is None:
        return None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def win32_process_info(pid: int) -> dict[str, Any] | None:
    if os.name != "nt":
        return None
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.OpenProcess.restype = wintypes.HANDLE
    k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    k32.CloseHandle.argtypes = [wintypes.HANDLE]
    k32.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
    k32.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
    k32.QueryFullProcessImageNameW.argtypes = [
        wintypes.HANDLE,
        wintypes.DWORD,
        wintypes.LPWSTR,
        ctypes.POINTER(wintypes.DWORD),
    ]

    PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
    h = k32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, int(pid))
    if not h:
        return None
    try:
        code = wintypes.DWORD()
        if not k32.GetExitCodeProcess(h, ctypes.byref(code)) or code.value != 259:  # STILL_ACTIVE
            return None
        ft_create, ft_exit, ft_kernel, ft_user = (
            wintypes.FILETIME(),
            wintypes.FILETIME(),
            wintypes.FILETIME(),
            wintypes.FILETIME(),
        )
        created = 0
        if k32.GetProcessTimes(h, ctypes.byref(ft_create), ctypes.byref(ft_exit), ctypes.byref(ft_kernel), ctypes.byref(ft_user)):
            created = (ft_create.dwHighDateTime << 32) | ft_create.dwLowDateTime
        buf = ctypes.create_unicode_buffer(1024)
        size = wintypes.DWORD(len(buf))
        name = ""
        if k32.QueryFullProcessImageNameW(h, 0, buf, ctypes.byref(size)):
            name = os.path.basename(buf.value).lower()
        return {"pid": int(pid), "name": name, "created": created}
    finally:
        k32.CloseHandle(h)


def win32_avail_ram_gb() -> float | None:
    if os.name != "nt":
        return None

    class MEMORYSTATUSEX(ctypes.Structure):
        _fields_ = [
            ("dwLength", ctypes.c_ulong),
            ("dwMemoryLoad", ctypes.c_ulong),
            ("ullTotalPhys", ctypes.c_ulonglong),
            ("ullAvailPhys", ctypes.c_ulonglong),
            ("ullTotalPageFile", ctypes.c_ulonglong),
            ("ullAvailPageFile", ctypes.c_ulonglong),
            ("ullTotalVirtual", ctypes.c_ulonglong),
            ("ullAvailVirtual", ctypes.c_ulonglong),
            ("ullAvailExtendedVirtual", ctypes.c_ulonglong),
        ]

    ms = MEMORYSTATUSEX()
    ms.dwLength = ctypes.sizeof(ms)
    if ctypes.WinDLL("kernel32").GlobalMemoryStatusEx(ctypes.byref(ms)):
        return ms.ullAvailPhys / float(1024**3)
    return None


def list_running_obradinn_pids() -> list[int]:
    if os.name != "nt":
        return []
    ps_cmd = (
        "Get-Process -Name ObraDinn -ErrorAction SilentlyContinue | "
        "ForEach-Object { $_.Id }"
    )
    proc = subprocess.run(
        ["powershell", "-NoProfile", "-Command", ps_cmd],
        capture_output=True,
        text=True,
        check=False,
    )
    pids = []
    for line in proc.stdout.splitlines():
        s = line.strip()
        if s.isdigit():
            pids.append(int(s))
    return pids


@dataclass
class TrackedProc:
    label: str
    pid: int
    image_name: str
    created: int
    proc: subprocess.Popen[Any] | None = None


@dataclass
class GameSlotHandle:
    label: str
    slot_dir: Path
    bridge_port: int
    nick: str
    tracked: TrackedProc
    bridge: BridgeClient
    log_path: Path
    mutants: list[str] = field(default_factory=list)

    def alive(self) -> bool:
        info = win32_process_info(self.tracked.pid)
        return (
            info is not None
            and info["name"] == self.tracked.image_name
            and info["created"] == self.tracked.created
        )


class QaHarness:
    def __init__(self, config_path: Path):
        self.cfg = load_config(config_path)
        self.instances_dir = Path(self.cfg.get("instances_dir", REPO_ROOT / "local" / "instances"))
        self.base_dir = self.instances_dir / "base"
        self.host_dir = self.instances_dir / "host"
        self.client_dir = self.instances_dir / "client"
        self.logs_dir = REPO_ROOT / "local" / "logs"
        self.failures_dir = REPO_ROOT / "local" / "qa_failures"
        self.logs_dir.mkdir(parents=True, exist_ok=True)
        self.failures_dir.mkdir(parents=True, exist_ok=True)

        default_coop_anything = REPO_ROOT.parent / "coop-anything"
        self.coop_anything_dir = Path(self.cfg.get("coop_anything_dir", default_coop_anything))
        self.gameslot_state = REPO_ROOT / "local" / "gameslot"
        self.gameslot_state.mkdir(parents=True, exist_ok=True)
        self.owner = f"obra-qa-{os.getpid()}"
        self.gs = _load_gameslot_module(self.coop_anything_dir, self.gameslot_state)
        self._lease_held = False

        self.tracked: dict[int, TrackedProc] = {}
        self.host: GameSlotHandle | None = None
        self.client: GameSlotHandle | None = None
        self.relay_proc: subprocess.Popen[Any] | None = None
        self.relay_info: dict[str, Any] | None = None
        self.notes: list[str] = []

    def acquire_slots(self) -> None:
        foreign = [p for p in list_running_obradinn_pids() if p not in self.tracked]
        if foreign:
            raise RuntimeError(
                f"Refusing to start: untracked ObraDinn.exe process(es) already running: {foreign}"
            )
        free_gb = win32_avail_ram_gb()
        if free_gb is not None and free_gb < MIN_FREE_RAM_GB:
            raise RuntimeError(
                f"Insufficient free RAM: {free_gb:.2f} GB < {MIN_FREE_RAM_GB:.2f} GB required"
            )
        if self.gs is not None:
            ok, slots, msg = self.gs.try_acquire(self.owner, 1800, 2, time.time())
            if not ok:
                raise RuntimeError(f"gameslot acquire failed: {msg}")
            self._lease_held = True
            print(f"[HARNESS] gameslot acquired: slots={slots}")
        else:
            print("[HARNESS] WARNING: coop-anything gameslot not found; using RAM guard + PID tracker only.")

    def release_slots(self) -> None:
        self.stop_relay()
        self.stop_pair()
        if self._lease_held and self.gs is not None:
            try:
                self.gs.release(owner=self.owner)
                print("[HARNESS] gameslot released.")
            except Exception as exc:
                print(f"[HARNESS] WARNING: gameslot release failed: {exc}")
            self._lease_held = False

    def _spawn_game(
        self,
        label: str,
        slot_dir: Path,
        bridge_port: int,
        nick: str,
        mutants: list[str] | None = None,
        clear_saves: bool = False,
    ) -> GameSlotHandle:
        free_gb = win32_avail_ram_gb()
        if free_gb is not None and free_gb < MIN_FREE_RAM_GB:
            raise RuntimeError(f"RAM guard triggered before launching {label}: {free_gb:.2f} GB free")

        exe = slot_dir / "ObraDinn.exe"
        if not exe.is_file():
            raise FileNotFoundError(f"Instance executable not found: {exe}")

        saves_dir = slot_dir / "saves"
        if clear_saves and saves_dir.exists():
            shutil.rmtree(saves_dir)
        saves_dir.mkdir(parents=True, exist_ok=True)
        (slot_dir / "logs").mkdir(parents=True, exist_ok=True)

        log_path = slot_dir / "BepInEx" / "LogOutput.log"
        if log_path.exists():
            try:
                log_path.unlink()
            except OSError:
                pass

        cmd = [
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
        if mutants:
            cmd.append(f"--coop-mutant={','.join(mutants)}")

        si = subprocess.STARTUPINFO()
        si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        si.wShowWindow = SW_SHOWMINNOACTIVE

        flags = DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP
        try:
            proc = subprocess.Popen(
                cmd,
                cwd=str(slot_dir),
                startupinfo=si,
                creationflags=flags | CREATE_BREAKAWAY_FROM_JOB,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                close_fds=True,
            )
        except OSError:
            proc = subprocess.Popen(
                cmd,
                cwd=str(slot_dir),
                startupinfo=si,
                creationflags=flags,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                close_fds=True,
            )

        info = wait_until(
            lambda: win32_process_info(proc.pid),
            timeout_s=5.0,
            desc=f"{label} process start metadata (pid={proc.pid})",
            interval_s=0.05,
        )
        tp = TrackedProc(
            label=label,
            pid=proc.pid,
            image_name=info["name"],
            created=info["created"],
            proc=proc,
        )
        self.tracked[proc.pid] = tp
        if self._lease_held and self.gs is not None:
            try:
                self.gs.register_pid(owner=self.owner, pid=proc.pid)
            except Exception as exc:
                print(f"[HARNESS] WARNING: gameslot register_pid failed for {proc.pid}: {exc}")

        bridge = BridgeClient(port=bridge_port, timeout=20.0)
        handle = GameSlotHandle(
            label=label,
            slot_dir=slot_dir,
            bridge_port=bridge_port,
            nick=nick,
            tracked=tp,
            bridge=bridge,
            log_path=log_path,
            mutants=list(mutants or []),
        )

        # Wait until bridge responds to ping and reports mainThreadAlive.
        last_ping_err: list[str] = [""]

        def check_ready() -> bool:
            if not handle.alive():
                raise RuntimeError(f"{label} (pid={tp.pid}) exited prematurely during startup")
            try:
                pong = bridge.ping(timeout=2.0)
                if isinstance(pong, dict) and pong.get("pong") and pong.get("mainThreadAlive"):
                    return True
                last_ping_err[0] = f"pong={pong!r}"
                return False
            except (OSError, TimeoutError, ConnectionError, BridgeError) as exc:
                last_ping_err[0] = f"{type(exc).__name__}: {exc}"
                bridge.close()
                return False

        try:
            wait_until(
                check_ready,
                timeout_s=60.0,
                desc=f"{label} bridge ready on port {bridge_port}",
                interval_s=0.25,
            )
        except TimeoutError as exc:
            raise TimeoutError(f"{exc} (last ping: {last_ping_err[0]})") from exc
        # Wait until Title scene is loaded so game singletons are ready.
        wait_until(
            lambda: bridge.call("state", {}, timeout=5.0).get("activeScene") not in ("", None),
            timeout_s=30.0,
            desc=f"{label} active scene initialized",
            interval_s=0.25,
        )
        print(f"[HARNESS] Launched {label} (pid={tp.pid}, port={bridge_port}, mutants={handle.mutants})")
        return handle

    def _kill_tracked(self, tp: TrackedProc) -> None:
        info = win32_process_info(tp.pid)
        if info is None:
            return
        if info["name"] != tp.image_name or info["created"] != tp.created:
            print(
                f"[HARNESS] SKIP kill pid={tp.pid}: identity mismatch "
                f"(expected {tp.image_name}@{tp.created}, got {info['name']}@{info['created']})"
            )
            return
        subprocess.run(
            ["taskkill", "/PID", str(tp.pid), "/T", "/F"],
            capture_output=True,
            text=True,
            check=False,
        )
        # Wait until process is gone.
        deadline = time.monotonic() + 10.0
        while time.monotonic() < deadline:
            now_info = win32_process_info(tp.pid)
            if now_info is None or now_info["created"] != tp.created:
                break
            _poll_sleep(0.1)
        print(f"[HARNESS] Stopped {tp.label} (pid={tp.pid})")

    def start_pair(
        self,
        clear_saves: bool = True,
        host_mutants: list[str] | None = None,
        client_mutants: list[str] | None = None,
    ) -> tuple[GameSlotHandle, GameSlotHandle]:
        self.stop_pair()
        self.host = self._spawn_game(
            label="host",
            slot_dir=self.host_dir,
            bridge_port=HOST_BRIDGE_PORT,
            nick="Host",
            mutants=host_mutants,
            clear_saves=clear_saves,
        )
        self.client = self._spawn_game(
            label="client",
            slot_dir=self.client_dir,
            bridge_port=CLIENT_BRIDGE_PORT,
            nick="Guest",
            mutants=client_mutants,
            clear_saves=clear_saves,
        )
        return self.host, self.client

    def stop_pair(self) -> None:
        for slot in (self.client, self.host):
            if slot is not None:
                try:
                    slot.bridge.close()
                except Exception:
                    pass
                self._kill_tracked(slot.tracked)
                self.tracked.pop(slot.tracked.pid, None)
        self.client = None
        self.host = None

    def health_check(self) -> None:
        for slot in (self.host, self.client):
            if slot is None:
                continue
            if not slot.alive():
                raise RuntimeError(f"{slot.label} (pid={slot.tracked.pid}) crashed / exited unexpectedly!")

    def start_chaos_relay(self, target_port: int = COOP_PORT, profile: str = "bad_wifi") -> dict[str, Any]:
        self.stop_relay()
        chaos_py = self.coop_anything_dir / "tools" / "chaos" / "chaos.py"
        if not chaos_py.is_file():
            raise FileNotFoundError(f"chaos.py not found at {chaos_py}")
        info_file = self.logs_dir / "chaos_relay_info.json"
        pkt_log = self.logs_dir / "chaos_relay.jsonl"
        for p in (info_file, pkt_log):
            if p.exists():
                p.unlink()

        cmd = [
            sys.executable, "-I",
            str(chaos_py), "relay",
            "--target", f"127.0.0.1:{target_port}",
            "--profile", profile,
            "--info-file", str(info_file),
            "--log", str(pkt_log),
        ]
        self.relay_proc = subprocess.Popen(
            cmd,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
        )
        wait_until(
            lambda: info_file.is_file() and info_file.stat().st_size > 10,
            timeout_s=10.0,
            desc="chaos relay info file",
            interval_s=0.1,
        )
        self.relay_info = json.loads(info_file.read_text(encoding="utf-8"))
        # Tune to ~150 ms RTT (75 ms one-way each direction), jitter, reorder, and 3% base loss.
        self._chaos_call("set_params", {
            "params": {
                "latency_ms": 75.0,
                "jitter_ms": 25.0,
                "loss": 0.03,
                "reorder": 0.03,
                "duplicate": 0.01,
            }
        })
        print(f"[CHAOS] Relay started: {self.relay_info}")
        return self.relay_info

    def _chaos_call(self, method: str, params: dict[str, Any] | None = None) -> Any:
        if not self.relay_info:
            raise RuntimeError("Chaos relay not running")
        rpc_port = int(self.relay_info["rpc"])
        chaos_dir = str(self.coop_anything_dir / "tools" / "chaos")
        if chaos_dir not in sys.path:
            sys.path.insert(0, chaos_dir)
        import relay as chaos_relay  # type: ignore
        return chaos_relay.ChaosClient(rpc_port).call(method, **(params or {}))

    def stop_relay(self) -> dict[str, Any] | None:
        stats = None
        if self.relay_info is not None:
            try:
                stats = self._chaos_call("stats")
            except Exception:
                pass
            try:
                self._chaos_call("shutdown")
            except Exception:
                pass
            self.relay_info = None
        if self.relay_proc is not None:
            try:
                self.relay_proc.wait(timeout=5.0)
            except subprocess.TimeoutExpired:
                self.relay_proc.kill()
            self.relay_proc = None
        return stats

    def connect_pair(self, join_port: int = COOP_PORT) -> tuple[dict[str, Any], dict[str, Any]]:
        assert self.host is not None and self.client is not None
        h_status = self.host.bridge.call("coop.host", {"port": COOP_PORT, "nick": "Host"})
        if h_status.get("state") not in ("Hosting", "Connected"):
            raise AssertionError(f"Host failed to listen: {h_status}")
        self.client.bridge.call("coop.join", {"host": "127.0.0.1", "port": join_port, "nick": "Guest"})

        def both_connected() -> tuple[dict[str, Any], dict[str, Any]] | None:
            hs = self.host.bridge.call("coop.status")
            cs = self.client.bridge.call("coop.status")
            if hs.get("connected") and cs.get("connected"):
                return hs, cs
            return None

        hs, cs = wait_until(
            both_connected,
            timeout_s=20.0,
            desc=f"both peers connected (join_port={join_port})",
            interval_s=0.15,
            health_cb=self.health_check,
        )
        # Wait for initial RTT sample (Ping runs every 1s).
        wait_until(
            lambda: float(self.client.bridge.call("coop.status").get("rttMs", 0.0)) > 0.0,
            timeout_s=6.0,
            desc="client RTT measurement > 0",
            interval_s=0.2,
            health_cb=self.health_check,
        )
        hs = self.host.bridge.call("coop.status")
        cs = self.client.bridge.call("coop.status")
        return hs, cs

    def wait_states_converge(
        self,
        timeout_s: float = 20.0,
        expected_scene: str | None = None,
        hash_keys: tuple[str, ...] = ("stateHash",),
        desc: str = "stateHash convergence",
    ) -> tuple[dict[str, Any], dict[str, Any]]:
        assert self.host is not None and self.client is not None

        def check() -> tuple[dict[str, Any], dict[str, Any]] | None:
            hs = self.host.bridge.call("state")
            cs = self.client.bridge.call("state")
            if expected_scene is not None:
                if hs.get("activeScene") != expected_scene or cs.get("activeScene") != expected_scene:
                    return None
            for k in hash_keys:
                if not hs.get(k) or hs.get(k) != cs.get(k):
                    return None
            return hs, cs

        return wait_until(
            check,
            timeout_s=timeout_s,
            desc=desc,
            interval_s=0.2,
            health_cb=self.health_check,
        )

    def ensure_on_ship_connected(self) -> None:
        if self.host is None or self.client is None or not self.host.alive() or not self.client.alive():
            self.start_pair(clear_saves=True)
        hs = self.host.bridge.call("coop.status")
        cs = self.client.bridge.call("coop.status")
        if not (hs.get("connected") and cs.get("connected")):
            self.connect_pair(join_port=COOP_PORT)
        h_state = self.host.bridge.call("state")
        if h_state.get("activeScene") != "Ship":
            self.host.bridge.call("menu.startNewGame", {"skipIntro": True, "slot": "P1"})
            self.wait_states_converge(timeout_s=30.0, expected_scene="Ship", desc="both enter Ship")

    def capture_failure_artifacts(self, gate_name: str, exc: BaseException) -> Path:
        out_dir = self.failures_dir / gate_name
        if out_dir.exists():
            shutil.rmtree(out_dir)
        out_dir.mkdir(parents=True, exist_ok=True)

        (out_dir / "error.txt").write_text(
            "".join(traceback.format_exception(type(exc), exc, exc.__traceback__)),
            encoding="utf-8",
        )

        h_state = None
        c_state = None
        for label, slot in (("host", self.host), ("client", self.client)):
            if slot is None:
                continue
            try:
                st = slot.bridge.call("state", {}, timeout=5.0)
                (out_dir / f"{label}_state.json").write_text(json.dumps(st, indent=2, sort_keys=True), encoding="utf-8")
                if label == "host":
                    h_state = st
                else:
                    c_state = st
            except Exception as e:
                (out_dir / f"{label}_state.json").write_text(json.dumps({"error": str(e)}), encoding="utf-8")
            try:
                ev = slot.bridge.call("events", {"sinceSeq": 0, "limit": 200}, timeout=5.0)
                (out_dir / f"{label}_events.json").write_text(json.dumps(ev, indent=2, sort_keys=True), encoding="utf-8")
            except Exception as e:
                (out_dir / f"{label}_events.json").write_text(json.dumps({"error": str(e)}), encoding="utf-8")
            try:
                if slot.log_path.is_file():
                    lines = slot.log_path.read_text(encoding="utf-8", errors="replace").splitlines()
                    (out_dir / f"{label}_bepinex_tail.log").write_text("\n".join(lines[-200:]) + "\n", encoding="utf-8")
            except Exception:
                pass

        diff: dict[str, Any] = {}
        if isinstance(h_state, dict) and isinstance(c_state, dict):
            all_keys = sorted(set(h_state.keys()) | set(c_state.keys()))
            for k in all_keys:
                if h_state.get(k) != c_state.get(k):
                    diff[k] = {"host": h_state.get(k), "client": c_state.get(k)}
        (out_dir / "diff.json").write_text(json.dumps(diff, indent=2, sort_keys=True), encoding="utf-8")
        return out_dir

    def audit_bepinex_logs(self) -> list[str]:
        issues: list[str] = []
        for label, slot_dir in (("host", self.host_dir), ("client", self.client_dir)):
            lp = slot_dir / "BepInEx" / "LogOutput.log"
            if not lp.is_file():
                continue
            lines = lp.read_text(encoding="utf-8", errors="replace").splitlines()
            for idx, line in enumerate(lines, start=1):
                if any(b.lower() in line.lower() for b in BENIGN_LOG_SUBSTRINGS):
                    continue
                is_coop_err = (
                    ("[Error" in line or "[Fatal" in line)
                    and ("ObraDinnCoop" in line or "Obra Dinn Co-op" in line or "Harmony" in line)
                )
                is_exc = any(pat in line for pat in (
                    "Harmony patch failed",
                    "NullReferenceException",
                    "MissingMethodException",
                    "TypeLoadException",
                    "InvalidProgramException",
                )) and ("ObraDinnCoop" in line or "Obra Dinn Co-op" in line or (idx > 1 and "ObraDinnCoop" in lines[idx - 2]))
                if is_coop_err or is_exc:
                    issues.append(f"{label}:{idx}: {line.strip()}")
        return issues


# --------------------------------------------------------------------------- gates


def gate_scorer_self_test(_h: QaHarness) -> str:
    cases = [
        ("missing_result_line", "All assertions ran\nNo summary here\n", False, None, "FAIL"),
        ("timeout_overrides_pass", "RESULT: PASS\n", True, None, "TIMEOUT"),
        ("crash_marker_overrides_pass", "NullReferenceException in foo\nRESULT: PASS\n", False, None, "FAIL"),
        ("explicit_crash_list", "RESULT: PASS\n", False, ["host:12: [Error: ObraDinnCoop] boom"], "FAIL"),
        ("statehash_mismatch", "stateHash mismatch host=abc client=def\nRESULT: PASS\n", False, None, "FAIL"),
        ("valid_pass", "checks ok\nRESULT: PASS\n", False, None, "PASS"),
    ]
    for name, txt, timed_out, crashes, expected in cases:
        got = score_gate_output(name, txt, timed_out=timed_out, crash_markers=crashes)
        if got != expected:
            raise AssertionError(f"Scorer case '{name}' returned {got}, expected {expected}")
    return f"All {len(cases)} scorer self-test cases matched expected verdict."


def gate_handshake_and_snapshot(h: QaHarness) -> str:
    host, client = h.start_pair(clear_saves=True)
    h_ping = host.bridge.ping()
    c_ping = client.bridge.ping()
    h_ver = host.bridge.call("version")
    c_ver = client.bridge.call("version")
    if h_ver.get("protocolVersion") != c_ver.get("protocolVersion"):
        raise AssertionError(f"Protocol version mismatch: {h_ver} vs {c_ver}")
    if h_ver.get("gameVersion") != "1.2.122":
        raise AssertionError(f"Unexpected game version: {h_ver}")

    hs, cs = h.connect_pair(join_port=COOP_PORT)
    if hs.get("peerNick") != "Guest" or cs.get("peerNick") != "Host":
        raise AssertionError(f"Peer nick mismatch: host={hs}, client={cs}")

    h.notes.append(f"handshake RTT: host={hs.get('rttMs')}ms client={cs.get('rttMs')}ms")

    host.bridge.call("menu.startNewGame", {"skipIntro": True, "slot": "P1"})
    h_st, c_st = h.wait_states_converge(
        timeout_s=35.0,
        expected_scene="Ship",
        hash_keys=("stateHash", "worldHash", "bookHash", "memoriesHash", "propsHash"),
        desc="both peers loaded into Ship with matching canonical hashes",
    )
    return (
        f"Connected Host<->Guest (rttH={hs.get('rttMs')}ms, rttC={cs.get('rttMs')}ms), "
        f"both on Ship, stateHash={h_st['stateHash'][:12]}... == {c_st['stateHash'][:12]}..."
    )


def gate_boarding_and_trunk_sync(h: QaHarness) -> str:
    h.ensure_on_ship_connected()
    assert h.host is not None and h.client is not None

    # Inspect initial Ship state (includeInactive=True confirms WatchBox starts behind WatchBox Phantom).
    inter = h.host.bridge.call("player.listInteractables", {"includeInactive": True})
    props = inter.get("props", [])
    watch_candidates = [
        p for p in props
        if "watchbox" in (p.get("name", "") + " " + p.get("path", "")).lower()
    ]
    if not watch_candidates:
        raise AssertionError(f"Could not locate WatchBox prop even with includeInactive=true. Total props={len(props)}")
    wb_path = watch_candidates[0]["path"]
    wb_initial_active = bool(watch_candidates[0].get("active"))
    h.notes.append(f"WatchBox initial active={wb_initial_active}, path={wb_path}")
    print(f"[BOARDING] WatchBox initial active={wb_initial_active} ({wb_path})")

    hw = h.host.bridge.call("world.getState")
    if "watch" not in hw.get("inventory", []) or "manifest" not in hw.get("inventory", []):
        # Real vanilla quest-watch sequence: 'check-start' triggers PhantomGoAfter on WatchBox Phantom
        # once the player stands on deck and looks at (12.97, 0.56, 1.11) (Captain's cabin doorway).
        if not wb_initial_active:
            q_info = h.host.bridge.call("world.inspectQuest", {"id": "quest-watch"})
            look_pos = (12.97, 0.56, 1.11)
            for q in q_info.get("quests", []):
                for atom in q.get("atoms", []):
                    if atom.get("id") == "check-start":
                        for cond in atom.get("conditions", []):
                            if cond.get("lookAtPos"):
                                parts = [float(v) for v in cond["lookAtPos"].split(",")]
                                if len(parts) == 3:
                                    look_pos = (parts[0], parts[1], parts[2])
            # Stand ~2.5m forward of the LookAt point at cabin deck height (+0.2f for WalkwaySet).
            h.host.bridge.call("player.warpTo", {"x": look_pos[0] - 2.5, "y": look_pos[1] - 0.5 + 0.2, "z": look_pos[2]})
            h.host.bridge.call("player.lookAt", {"x": look_pos[0], "y": look_pos[1], "z": look_pos[2]})
            print(f"[BOARDING] Triggering quest-watch check-start looking at {look_pos}")

            def watchbox_activated() -> bool:
                h.host.bridge.call("player.lookAt", {"x": look_pos[0], "y": look_pos[1], "z": look_pos[2]})
                cur = h.host.bridge.call("player.listInteractables", {"includeInactive": False})
                for p in cur.get("props", []):
                    if p.get("path") == wb_path:
                        return True
                return False

            wait_until(
                watchbox_activated,
                timeout_s=15.0,
                desc="quest-watch check-start activates WatchBox Phantom",
                interval_s=0.25,
                health_cb=h.health_check,
            )
            # Confirm watchbox-reachable=1 also synced to Client!
            wait_until(
                lambda: any(s.get("id") == "watchbox-reachable" and s.get("val") == 1 for s in h.client.bridge.call("world.getState").get("stats", [])),
                timeout_s=10.0,
                desc="Client receives watchbox-reachable=1",
                interval_s=0.2,
                health_cb=h.health_check,
            )
            print("[BOARDING] WatchBox Phantom flipped active on Host & watchbox-reachable=1 synced to Client!")

        # Warp into rowboat 1.5m from WatchBox so Propmaster plays cleanly (warp=False avoids bobbing snap loop).
        h.host.bridge.call("player.warpTo", {"x": -4.9, "y": -3.73, "z": 7.9})
        h.host.bridge.call("player.lookAt", {"x": -3.45, "y": -3.39, "z": 8.22})
        res = h.host.bridge.call("world.interactProp", {"path": wb_path, "warp": False})
        print(f"[BOARDING] Interacted with WatchBox: {res}")

        # Real WatchBox animation is 15.972s:
        #   - ~10.5s: OnAnimEvent("tookbook") calls Game.RevealBook(false), pausing Clock.play.
        #   - Closing the Book resumes the final ~5.4s, hitting state "Open" -> PropPickup.ApplyTaken() -> GiveInventory("watch").
        #   - Note: vanilla 1.2.122 never calls GiveInventory("manifest") (Game.OnInventoryReceived check is legacy/unused).
        closed_book_once = [False]

        def check_trunk_progress() -> dict[str, Any]:
            st = h.host.bridge.call("world.getState")
            inv = set(st.get("inventory", []))
            if "watch" in inv:
                return st
            try:
                bs = h.host.bridge.call("book.getState")
                if bs.get("open"):
                    if not closed_book_once[0]:
                        print("[BOARDING] WatchBox opened Book (tookbook event); closing Book to resume animation.")
                        closed_book_once[0] = True
                    h.host.bridge.call("book.close", {"force": True})
            except BridgeError:
                pass
            return {}

        wait_until(
            check_trunk_progress,
            timeout_s=35.0,
            desc="Host acquires watch from 16s WatchBox sequence",
            interval_s=0.35,
            health_cb=h.health_check,
        )
        # Ensure book is closed on both peers.
        for slot in (h.host, h.client):
            try:
                if slot.bridge.call("book.getState").get("open"):
                    slot.bridge.call("book.close", {"force": True})
            except BridgeError:
                pass
        h.notes.append("Vanilla 1.2.122 WatchBox grants 'watch' only (GiveInventory('manifest') is unused in Assembly-CSharp).")

    def both_have_items() -> tuple[dict[str, Any], dict[str, Any]] | None:
        hw_s = h.host.bridge.call("world.getState")
        cw_s = h.client.bridge.call("world.getState")
        h_inv = set(hw_s.get("inventory", []))
        c_inv = set(cw_s.get("inventory", []))
        if "watch" in h_inv and "watch" in c_inv:
            if hw_s.get("watchState") != "DontHave" and cw_s.get("watchState") != "DontHave":
                return hw_s, cw_s
        return None

    hw_ok, cw_ok = wait_until(
        both_have_items,
        timeout_s=20.0,
        desc="both Host and Client have watch and watchState != DontHave",
        interval_s=0.25,
        health_cb=h.health_check,
    )
    h_st, c_st = h.wait_states_converge(
        timeout_s=15.0,
        expected_scene="Ship",
        hash_keys=("worldHash", "propsHash", "stateHash"),
        desc="worldHash/propsHash/stateHash match after WatchBox",
    )
    return (
        f"Host watchState={hw_ok['watchState']} inv={hw_ok['inventory']}; "
        f"Client watchState={cw_ok['watchState']} inv={cw_ok['inventory']}; "
        f"stateHash={h_st['stateHash'][:12]}... match"
    )


def gate_movement_puppet_and_ping(h: QaHarness) -> str:
    h.ensure_on_ship_connected()
    assert h.host is not None and h.client is not None

    # Use safe visible spots on the upper deck relative to Host's current position,
    # or known Ship deck center spots; remember +0.2f Y offset for WalkwaySet.GetBestSample.
    h_cur = h.host.bridge.call("state").get("player")
    if not h_cur:
        raise AssertionError("No active player on Host")
    # Dismiss any lingering exploring dialog (e.g. boatman "Hoy!") and ensure book is closed.
    for slot in (h.host, h.client):
        try:
            if slot.bridge.call("book.getState").get("open"):
                slot.bridge.call("book.close", {"force": True})
        except BridgeError:
            pass
        try:
            slot.bridge.call("memory.skipDialog")
        except BridgeError:
            pass

    # Distinct visible spots on the open deck right outside the Captain's cabin door (+0.2f Y offset).
    hx, hy, hz = 8.0, 0.0, 0.8
    cx, cy, cz = 11.2, 0.0, 0.8

    # Fall back to offset around current spot if deck warp fails to stay on deck.
    h.host.bridge.call("player.warpTo", {"x": hx, "y": hy + 0.2, "z": hz})
    h.client.bridge.call("player.warpTo", {"x": cx, "y": cy + 0.2, "z": cz})

    # Re-read actual settled footPos and make them look at each other's chest height.
    def wait_poses_synced() -> tuple[dict[str, Any], dict[str, Any], float, float] | None:
        h_s = h.host.bridge.call("state")
        c_s = h.client.bridge.call("state")
        hp = h.host.bridge.call("coop.getPartner")
        cp = h.client.bridge.call("coop.getPartner")
        if not (hp.get("puppetVisible") and cp.get("puppetVisible")):
            return None
        if not h_s.get("player") or not c_s.get("player"):
            return None
        d_h = dist3(hp["pos"], c_s["player"])
        d_c = dist3(cp["pos"], h_s["player"])
        if d_h < 0.5 and d_c < 0.5:
            return hp, cp, d_h, d_c
        return None

    hp, cp, d_h, d_c = wait_until(
        wait_poses_synced,
        timeout_s=12.0,
        desc="both report puppetVisible=true and pos error < 0.5m",
        interval_s=0.15,
        health_cb=h.health_check,
    )

    h_pl = h.host.bridge.call("state")["player"]
    c_pl = h.client.bridge.call("state")["player"]
    # Face each other (look at chest height y + 1.15).
    h.host.bridge.call("player.lookAt", {"x": c_pl["x"], "y": c_pl["y"] + 1.15, "z": c_pl["z"]})
    h.client.bridge.call("player.lookAt", {"x": h_pl["x"], "y": h_pl["y"] + 1.15, "z": h_pl["z"]})

    # Client triggers a clue ping right beside itself so Host sees both puppet & ping in one frame.
    ping_x = round(c_pl["x"] + 0.6, 2)
    ping_y = round(c_pl["y"] + 0.3, 2)
    ping_z = round(c_pl["z"], 2)
    sent_ping = h.client.bridge.call("coop.pingClue", {
        "x": ping_x, "y": ping_y, "z": ping_z,
        "label": "QA-Deck-Clue", "scene": "Ship",
    })

    def host_received_ping() -> dict[str, Any] | None:
        pings = h.host.bridge.call("coop.getPings").get("pings", [])
        for p in pings:
            if p.get("label") == "QA-Deck-Clue" and p.get("scene") == "Ship":
                if dist3(p["pos"], {"x": ping_x, "y": ping_y, "z": ping_z}) < 0.1:
                    return p
        return None

    recv_ping = wait_until(
        host_received_ping,
        timeout_s=8.0,
        desc="Host receives QA-Deck-Clue ping from Client",
        interval_s=0.15,
        health_cb=h.health_check,
    )

    # Capture screenshot from Host looking at Client puppet & ping.
    shot_path = h.logs_dir / "qa_puppet_deck.png"
    shot = h.host.bridge.call("screenshot", {"path": str(shot_path)})
    if not shot_path.is_file() or shot_path.stat().st_size < 1000:
        raise AssertionError(f"Screenshot invalid: {shot}")

    return (
        f"puppetVisible H={hp['puppetVisible']} C={cp['puppetVisible']} "
        f"(errH={d_h:.3f}m, errC={d_c:.3f}m), ping matched ({recv_ping['label']} id={sent_ping['pingId']}), "
        f"shot={shot_path.name} ({shot_path.stat().st_size}B)"
    )


def _skip_dialog_and_exit_to_ship(h: QaHarness, target_scene: str) -> None:
    assert h.host is not None and h.client is not None
    h.host.bridge.call("memory.exit")
    wait_until(
        lambda: h.host.bridge.call("state").get("activeScene") == "Ship"
        and h.client.bridge.call("state").get("activeScene") == "Ship",
        timeout_s=25.0,
        desc=f"both exit {target_scene} back to Ship",
        interval_s=0.25,
        health_cb=h.health_check,
    )
    # Complete any active GhostReveal on Host (and verify Client clears too).
    hm = h.host.bridge.call("memory.getState")
    if hm.get("hasGhostReveal"):
        h.host.bridge.call("ghost.completeReveal", {"momentId": target_scene})
    wait_until(
        lambda: not h.host.bridge.call("memory.getState").get("hasGhostReveal")
        and not h.client.bridge.call("memory.getState").get("hasGhostReveal"),
        timeout_s=10.0,
        desc="GhostReveal cleared on both peers",
        interval_s=0.2,
        health_cb=h.health_check,
    )


def gate_first_memory_coop(h: QaHarness) -> str:
    h.ensure_on_ship_connected()
    assert h.host is not None and h.client is not None

    mem1 = "d090-fate-m03-captain"
    h.host.bridge.call("watch.useCorpse", {"momentId": mem1, "fast": True})

    wait_until(
        lambda: h.host.bridge.call("state").get("activeScene") == mem1
        and h.client.bridge.call("state").get("activeScene") == mem1,
        timeout_s=30.0,
        desc=f"both enter {mem1}",
        interval_s=0.25,
        health_cb=h.health_check,
    )

    # Skip dialogue if active on either peer.
    for slot in (h.host, h.client):
        try:
            slot.bridge.call("memory.skipDialog")
        except BridgeError:
            pass

    # Position both slightly offset facing each other inside the frozen diorama.
    h_p0 = h.host.bridge.call("state").get("player") or {"x": 0.0, "y": 0.0, "z": 0.0}
    h.host.bridge.call("player.warpTo", {"x": h_p0["x"] - 1.2, "y": h_p0["y"] + 0.2, "z": h_p0["z"]})
    h.client.bridge.call("player.warpTo", {"x": h_p0["x"] + 1.2, "y": h_p0["y"] + 0.2, "z": h_p0["z"]})

    wait_until(
        lambda: h.host.bridge.call("coop.getPartner").get("puppetVisible")
        and h.client.bridge.call("coop.getPartner").get("puppetVisible"),
        timeout_s=12.0,
        desc=f"both see partner puppet inside {mem1}",
        interval_s=0.15,
        health_cb=h.health_check,
    )
    hp_pos = h.host.bridge.call("state")["player"]
    cp_pos = h.client.bridge.call("state")["player"]
    h.host.bridge.call("player.lookAt", {"x": cp_pos["x"], "y": cp_pos["y"] + 1.15, "z": cp_pos["z"]})
    h.client.bridge.call("player.lookAt", {"x": hp_pos["x"], "y": hp_pos["y"] + 1.15, "z": hp_pos["z"]})

    host_shot = h.logs_dir / "qa_memory_host.png"
    client_shot = h.logs_dir / "qa_memory_client.png"
    h.host.bridge.call("screenshot", {"path": str(host_shot)})
    h.client.bridge.call("screenshot", {"path": str(client_shot)})
    if not host_shot.is_file() or not client_shot.is_file():
        raise AssertionError("Memory screenshots missing")

    _skip_dialog_and_exit_to_ship(h, mem1)
    h_st, c_st = h.wait_states_converge(
        timeout_s=20.0,
        expected_scene="Ship",
        hash_keys=("memoriesHash", "stateHash"),
        desc=f"memoriesHash/stateHash match after exiting {mem1}",
    )

    # Guest-initiated corpse trigger routed through Host.
    mem2 = "d090-fate-m02-topa"
    g_res = h.client.bridge.call("watch.useCorpse", {"momentId": mem2, "fast": True})
    if g_res.get("mode") != "request":
        raise AssertionError(f"Expected Guest watch.useCorpse mode='request', got {g_res}")
    wait_until(
        lambda: h.host.bridge.call("state").get("activeScene") == mem2
        and h.client.bridge.call("state").get("activeScene") == mem2,
        timeout_s=30.0,
        desc=f"Guest-initiated entry loads both into {mem2}",
        interval_s=0.25,
        health_cb=h.health_check,
    )
    _skip_dialog_and_exit_to_ship(h, mem2)
    h_st2, c_st2 = h.wait_states_converge(
        timeout_s=20.0,
        expected_scene="Ship",
        hash_keys=("memoriesHash", "stateHash"),
        desc=f"memoriesHash/stateHash match after Guest-initiated {mem2}",
    )
    return (
        f"Host->'{mem1}' puppetVisible OK, Guest->'{mem2}' routed OK, "
        f"both returned to Ship (memoriesHash={h_st2['memoriesHash'][:12]}..., stateHash={h_st2['stateHash'][:12]}...)"
    )


def gate_book_fates_and_lock_sync(h: QaHarness) -> str:
    h.ensure_on_ship_connected()
    assert h.host is not None and h.client is not None

    # 1. Host edits captain.
    h.host.bridge.call("book.setFate", {"faceId": "captain", "nameId": "captain", "fateId": "shot"})
    h.wait_states_converge(timeout_s=12.0, hash_keys=("fatesHash",), desc="fatesHash match after Host edit captain")
    cb = h.client.bridge.call("book.getState")
    cap_c = next((f for f in cb.get("nonUnknownFaces", []) if f["id"] == "captain"), None)
    if not cap_c or cap_c.get("nameId") != "captain" or cap_c.get("fateId") != "shot":
        raise AssertionError(f"Client did not receive Host captain edit: {cap_c}")

    # 2. Client edits topa.
    h.client.bridge.call("book.setFate", {"faceId": "topa", "nameId": "topa", "fateId": "clubbed"})
    h.wait_states_converge(timeout_s=12.0, hash_keys=("fatesHash",), desc="fatesHash match after Client edit topa")
    hb = h.host.bridge.call("book.getState")
    topa_h = next((f for f in hb.get("nonUnknownFaces", []) if f["id"] == "topa"), None)
    if not topa_h or topa_h.get("nameId") != "topa" or topa_h.get("fateId") != "clubbed":
        raise AssertionError(f"Host did not receive Client topa edit: {topa_h}")

    # 3. Concurrent edit race (Host & Client edit same face simultaneously).
    def edit_host() -> Any:
        return h.host.bridge.call("book.setFate", {"faceId": "mate1", "nameId": "mate1", "fateId": "drowned"})

    def edit_client() -> Any:
        return h.client.bridge.call("book.setFate", {"faceId": "mate1", "nameId": "mate1", "fateId": "burned"})

    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
        f1 = pool.submit(edit_host)
        f2 = pool.submit(edit_client)
        f1.result(timeout=15.0)
        f2.result(timeout=15.0)

    h.wait_states_converge(timeout_s=12.0, hash_keys=("fatesHash",), desc="fatesHash converges after concurrent race")

    # 4. Read 3 valid fates dynamically from local base resources.assets and confirm 3-fate lock!
    valid_fates = read_crew_valid_fates(h.base_dir, ["captain", "topa", "seab"])
    h.host.bridge.call("book.setFate", {"faceId": "captain", "nameId": "captain", "fateId": valid_fates["captain"]})
    h.client.bridge.call("book.setFate", {"faceId": "topa", "nameId": "topa", "fateId": valid_fates["topa"]})
    h.wait_states_converge(timeout_s=12.0, hash_keys=("fatesHash",), desc="2 valid fates synced before 3rd lock")
    # 3rd valid fate triggers lock!
    h.host.bridge.call("book.setFate", {"faceId": "seab", "nameId": "seab", "fateId": valid_fates["seab"]})

    def both_locked_3() -> tuple[dict[str, Any], dict[str, Any]] | None:
        hb_s = h.host.bridge.call("book.getState")
        cb_s = h.client.bridge.call("book.getState")
        if hb_s.get("solvedCount", 0) >= 3 and cb_s.get("solvedCount", 0) >= 3:
            h_locked = {f["id"] for f in hb_s.get("nonUnknownFaces", []) if f.get("markedCorrect")}
            c_locked = {f["id"] for f in cb_s.get("nonUnknownFaces", []) if f.get("markedCorrect")}
            if {"captain", "topa", "seab"}.issubset(h_locked) and h_locked == c_locked:
                return hb_s, cb_s
        return None

    hb_ok, cb_ok = wait_until(
        both_locked_3,
        timeout_s=15.0,
        desc="3 fates locked identically on both Host and Client",
        interval_s=0.2,
        health_cb=h.health_check,
    )

    # 5. Overwrite attempt against confirmed fate MUST NOT un-lock it!
    h.host.bridge.call("book.setFate", {"faceId": "captain", "nameId": "unknown", "fateId": "unknown"})
    h.client.bridge.call("book.setFate", {"faceId": "topa", "nameId": "unknown", "fateId": "unknown"})
    h_st, c_st = h.wait_states_converge(timeout_s=12.0, hash_keys=("fatesHash", "stateHash"), desc="post-overwrite convergence")
    hb_after = h.host.bridge.call("book.getState")
    cb_after = h.client.bridge.call("book.getState")
    if hb_after.get("solvedCount") != 3 or cb_after.get("solvedCount") != 3:
        raise AssertionError(f"Confirmed fates were unlocked! host={hb_after.get('solvedCount')} client={cb_after.get('solvedCount')}")
    for label, bstate in (("host", hb_after), ("client", cb_after)):
        cap = next((f for f in bstate["nonUnknownFaces"] if f["id"] == "captain"), None)
        if not cap or not cap.get("markedCorrect"):
            raise AssertionError(f"{label} captain no longer markedCorrect: {cap}")

    return (
        f"Host/Client/race edits converged, 3-fate lock verified (solvedCount=3 on both), "
        f"overwrite rejected, fatesHash={h_st['fatesHash'][:12]}..."
    )


def gate_late_join_and_reconnect(h: QaHarness) -> str:
    h.ensure_on_ship_connected()
    assert h.host is not None and h.client is not None

    h.client.bridge.call("coop.disconnect")
    wait_until(
        lambda: not h.client.bridge.call("coop.status").get("connected")
        and not h.host.bridge.call("coop.status").get("connected"),
        timeout_s=10.0,
        desc="both peers observe disconnect",
        interval_s=0.15,
        health_cb=h.health_check,
    )

    # While solo, Host changes a fate AND visits a memory (d090-fate-m01-seab).
    h.host.bridge.call("book.setFate", {"faceId": "bosun", "nameId": "bosun", "fateId": "shot"})
    mem = "d090-fate-m01-seab"
    h.host.bridge.call("watch.useCorpse", {"momentId": mem, "fast": True})
    wait_until(
        lambda: h.host.bridge.call("state").get("activeScene") == mem,
        timeout_s=25.0,
        desc=f"Host solo enters {mem}",
        interval_s=0.25,
        health_cb=h.health_check,
    )
    h_pre = h.host.bridge.call("state")

    # Client reconnects and must receive FullSnapshot + catch up to Host's scene & hashes!
    h.connect_pair(join_port=COOP_PORT)
    h_st, c_st = h.wait_states_converge(
        timeout_s=35.0,
        expected_scene=mem,
        hash_keys=("stateHash", "worldHash", "bookHash", "fatesHash", "memoriesHash"),
        desc=f"reconnected Client catches up to Host in {mem} with matching stateHash",
    )

    # Cleanly return both to Ship for subsequent gates.
    _skip_dialog_and_exit_to_ship(h, mem)
    h.wait_states_converge(timeout_s=20.0, expected_scene="Ship", hash_keys=("stateHash",), desc="both back on Ship after reconnect")
    return (
        f"Client caught up from disconnect to Host in '{mem}' (visited={c_st.get('visitedMomentCount')}), "
        f"stateHash={h_st['stateHash'][:12]}... == {c_st['stateHash'][:12]}..."
    )


def gate_chaos_bad_wifi(h: QaHarness) -> str:
    h.ensure_on_ship_connected()
    assert h.host is not None and h.client is not None

    # Disconnect direct session and bring up chaos relay in front of Host.
    h.client.bridge.call("coop.disconnect")
    wait_until(
        lambda: not h.client.bridge.call("coop.status").get("connected"),
        timeout_s=8.0,
        desc="client disconnected before chaos relay",
        interval_s=0.15,
        health_cb=h.health_check,
    )

    info = h.start_chaos_relay(target_port=COOP_PORT, profile="bad_wifi")
    relay_port = int(info["listen"])
    stats: dict[str, Any] | None = None
    try:
        hs, cs = h.connect_pair(join_port=relay_port)
        h.notes.append(f"chaos connected RTT: host={hs.get('rttMs')}ms client={cs.get('rttMs')}ms")

        # Movement through relay (open deck outside Captain's cabin).
        h.host.bridge.call("player.warpTo", {"x": 8.0, "y": 0.2, "z": 0.8})
        h.client.bridge.call("player.warpTo", {"x": 11.2, "y": 0.2, "z": 0.8})
        wait_until(
            lambda: h.host.bridge.call("coop.getPartner").get("puppetVisible")
            and h.client.bridge.call("coop.getPartner").get("puppetVisible"),
            timeout_s=15.0,
            desc="puppetVisible under bad_wifi chaos",
            interval_s=0.25,
            health_cb=h.health_check,
        )

        # Chat through relay.
        msg = "chaos-hello-150ms"
        h.client.bridge.call("coop.chat", {"text": msg})
        wait_until(
            lambda: any(c.get("text") == msg for c in h.host.bridge.call("events", {"sinceSeq": 0, "limit": 50}).get("chat", [])),
            timeout_s=12.0,
            desc="Host receives chat through chaos relay",
            interval_s=0.2,
            health_cb=h.health_check,
        )

        # Clue ping through relay.
        h.client.bridge.call("coop.pingClue", {"x": 0.5, "y": 2.5, "z": -14.0, "label": "Chaos-Ping", "scene": "Ship"})
        wait_until(
            lambda: any(p.get("label") == "Chaos-Ping" for p in h.host.bridge.call("coop.getPings").get("pings", [])),
            timeout_s=12.0,
            desc="Host receives clue ping through chaos relay",
            interval_s=0.2,
            health_cb=h.health_check,
        )

        # Book fate edit through relay.
        h.client.bridge.call("book.setFate", {"faceId": "cook", "nameId": "cook", "fateId": "crushed"})
        h.wait_states_converge(timeout_s=20.0, hash_keys=("fatesHash",), desc="fatesHash converges under chaos")

        # Memory enter & exit through relay.
        mem = "d090-fate-m03-captain"
        h.host.bridge.call("watch.useCorpse", {"momentId": mem, "fast": True})
        wait_until(
            lambda: h.host.bridge.call("state").get("activeScene") == mem
            and h.client.bridge.call("state").get("activeScene") == mem,
            timeout_s=35.0,
            desc=f"both enter {mem} under chaos",
            interval_s=0.3,
            health_cb=h.health_check,
        )
        _skip_dialog_and_exit_to_ship(h, mem)
        h_st, c_st = h.wait_states_converge(
            timeout_s=25.0,
            expected_scene="Ship",
            hash_keys=("stateHash", "worldHash", "bookHash", "fatesHash", "memoriesHash"),
            desc="full stateHash convergence after chaos memory exit",
        )
    finally:
        stats = h.stop_relay()

    dropped = 0
    seen = 0
    if isinstance(stats, dict):
        for d in ("c2s", "s2c"):
            ds = stats.get(d, {})
            seen += int(ds.get("seen", 0))
            dropped += int(ds.get("dropped", 0))
    return (
        f"Survived bad_wifi chaos (~150ms RTT, jitter, reorder, 3% loss; seen={seen}, dropped={dropped}), "
        f"stateHash={h_st['stateHash'][:12]}... == {c_st['stateHash'][:12]}..."
    )


def gate_mutation_twins(h: QaHarness) -> str:
    # Twin 1: drop_book_sync MUST fail book fate sync oracle.
    h.start_pair(clear_saves=True, host_mutants=["drop_book_sync"], client_mutants=["drop_book_sync"])
    h.connect_pair(join_port=COOP_PORT)
    assert h.host is not None and h.client is not None
    h.host.bridge.call("menu.startNewGame", {"skipIntro": True, "slot": "P1"})
    wait_until(
        lambda: h.host.bridge.call("state").get("activeScene") == "Ship"
        and h.client.bridge.call("state").get("activeScene") == "Ship",
        timeout_s=30.0,
        desc="drop_book_sync twin both on Ship",
        interval_s=0.25,
        health_cb=h.health_check,
    )
    h.host.bridge.call("book.setFate", {"faceId": "captain", "nameId": "captain", "fateId": "shot"})
    caught_book = False
    try:
        wait_until(
            lambda: any(
                f["id"] == "captain" and f.get("fateId") == "shot"
                for f in h.client.bridge.call("book.getState").get("nonUnknownFaces", [])
            ),
            timeout_s=6.0,
            desc="drop_book_sync client receives fate edit (expected to FAIL)",
            interval_s=0.2,
            health_cb=h.health_check,
        )
    except TimeoutError:
        caught_book = True
    if not caught_book:
        raise AssertionError("MUTATION TWIN ESCAPED: drop_book_sync still synced book fate!")

    # Twin 2: drop_memory_sync MUST fail memory enter sync oracle.
    h.start_pair(clear_saves=True, host_mutants=["drop_memory_sync"], client_mutants=["drop_memory_sync"])
    h.connect_pair(join_port=COOP_PORT)
    assert h.host is not None and h.client is not None
    h.host.bridge.call("menu.startNewGame", {"skipIntro": True, "slot": "P1"})
    wait_until(
        lambda: h.host.bridge.call("state").get("activeScene") == "Ship",
        timeout_s=25.0,
        desc="drop_memory_sync twin host on Ship",
        interval_s=0.25,
        health_cb=h.health_check,
    )
    mem_twin = "d090-fate-m03-captain"
    h.host.bridge.call("watch.useCorpse", {"momentId": mem_twin, "fast": True})
    wait_until(
        lambda: h.host.bridge.call("state").get("activeScene") == mem_twin,
        timeout_s=25.0,
        desc=f"drop_memory_sync twin host enters {mem_twin}",
        interval_s=0.25,
        health_cb=h.health_check,
    )
    caught_mem = False
    try:
        wait_until(
            lambda: h.client.bridge.call("state").get("activeScene") == mem_twin,
            timeout_s=6.0,
            desc=f"drop_memory_sync client follows host into {mem_twin} (expected to FAIL)",
            interval_s=0.2,
            health_cb=h.health_check,
        )
    except TimeoutError:
        caught_mem = True
    if not caught_mem:
        raise AssertionError(f"MUTATION TWIN ESCAPED: drop_memory_sync still synced entry into {mem_twin}!")

    h.stop_pair()
    return "Both mutation twins CAUGHT (drop_book_sync=FAIL, drop_memory_sync=FAIL)"


GATE_FUNCS: dict[str, Callable[[QaHarness], str]] = {
    "scorer_self_test": gate_scorer_self_test,
    "handshake_and_snapshot": gate_handshake_and_snapshot,
    "boarding_and_trunk_sync": gate_boarding_and_trunk_sync,
    "movement_puppet_and_ping": gate_movement_puppet_and_ping,
    "first_memory_coop": gate_first_memory_coop,
    "book_fates_and_lock_sync": gate_book_fates_and_lock_sync,
    "late_join_and_reconnect": gate_late_join_and_reconnect,
    "chaos_bad_wifi": gate_chaos_bad_wifi,
    "mutation_twins": gate_mutation_twins,
}


def run_single_gate(h: QaHarness, gate_name: str) -> tuple[str, float, str]:
    print(f"\n=== GATE: {gate_name} ===")
    t0 = time.monotonic()
    timed_out = False
    detail = ""
    raw_lines: list[str] = []
    crash_markers: list[str] = []
    try:
        detail = GATE_FUNCS[gate_name](h)
        raw_lines.append(detail)
        if gate_name not in ("scorer_self_test", "mutation_twins"):
            crash_markers = h.audit_bepinex_logs()
        raw_lines.append("RESULT: PASS")
    except TimeoutError as exc:
        timed_out = True
        detail = str(exc)
        raw_lines.append(detail)
        raw_lines.append("RESULT: TIMEOUT")
        art = h.capture_failure_artifacts(gate_name, exc)
        print(f"[ARTIFACTS] Saved failure diagnostics -> {art}")
    except Exception as exc:
        detail = f"{type(exc).__name__}: {exc}"
        raw_lines.append(detail)
        raw_lines.append("RESULT: FAIL")
        if gate_name != "scorer_self_test":
            art = h.capture_failure_artifacts(gate_name, exc)
            print(f"[ARTIFACTS] Saved failure diagnostics -> {art}")

    verdict = score_gate_output(gate_name, "\n".join(raw_lines), timed_out=timed_out, crash_markers=crash_markers)
    elapsed = time.monotonic() - t0
    if crash_markers and verdict == "FAIL":
        detail = f"{detail} | BepInEx errors: {crash_markers[:3]}"
    print(f"[{gate_name}] {detail} ({elapsed:.2f}s)")
    print(f"RESULT: {verdict}")
    return verdict, elapsed, detail


def main() -> int:
    parser = argparse.ArgumentParser(description="Run obra-dinn-coop 9-gate automated QA suite")
    parser.add_argument("--config", type=Path, default=REPO_ROOT / "local" / "config.json")
    parser.add_argument("--gate", default="all", help=f"Gate name or 'all'. Choices: {', '.join(ALL_GATES)}")
    args = parser.parse_args()

    if args.gate == "all":
        gates = list(ALL_GATES)
    elif args.gate in GATE_FUNCS:
        gates = [args.gate]
    else:
        print(f"Unknown gate: {args.gate}. Valid: all, {', '.join(ALL_GATES)}", file=sys.stderr)
        return 2

    h = QaHarness(args.config)
    results: list[tuple[str, str, float, str]] = []
    needs_games = any(g != "scorer_self_test" for g in gates)

    try:
        if needs_games:
            h.acquire_slots()
        for g in gates:
            verdict, elapsed, detail = run_single_gate(h, g)
            results.append((g, verdict, elapsed, detail))
    finally:
        if needs_games:
            h.release_slots()

    # Final summary.
    passed = sum(1 for _, v, _, _ in results if v == "PASS")
    failed = sum(1 for _, v, _, _ in results if v == "FAIL")
    timed_out = sum(1 for _, v, _, _ in results if v == "TIMEOUT")
    print("\n================ QA SUMMARY ================")
    for g, v, elapsed, detail in results:
        print(f"  {g:<26s}  {v:<7s}  {elapsed:6.2f}s  {detail}")
    print(f"TOTAL: {passed}/{len(results)} PASS, {failed} FAIL, {timed_out} TIMEOUT")
    if h.notes:
        print("NOTES:")
        for n in h.notes:
            print(f"  - {n}")
    return 0 if (failed == 0 and timed_out == 0) else 1


if __name__ == "__main__":
    raise SystemExit(main())
