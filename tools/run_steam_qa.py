#!/usr/bin/env python3
"""Steam lobby/invite/relay QA with two real game copies (Python 3 stdlib only; Windows or Linux + Proton).

One PC can only be signed in to one Steam account, so the two test instances load a mock Steam DLL
(tools/steam_mock) and act as two Steam users. The mod under test is the normal build.

    python tools/run_steam_qa.py              # two players over the mock
    python tools/run_steam_qa.py --loss 15    # the same with 15% packet loss
    python tools/run_steam_qa.py --real       # one player on the real, running Steam client: open a lobby, leave

Needs tools/setup_instances.py and tools/build.py to have run. Optional keys in local/config.json:
    mingw_cc   32-bit MinGW compiler for the mock (default: i686-w64-mingw32-gcc/clang on PATH or
               local/tools/llvm-mingw/bin)
    proton     path to a Proton folder (Linux only)
"""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path
from typing import Any, Callable

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT / "tools"))

import build as build_mod  # noqa: E402
from bridge_client import BridgeClient, BridgeError  # noqa: E402

IS_WINDOWS = os.name == "nt"
LOCAL = REPO_ROOT / "local"
MOCK_ACCOUNT_BASE = 0x0110000100000000 + 900000000


def wait_for(what: str, fn: Callable[[], Any], timeout: float) -> Any:
    deadline = time.monotonic() + timeout
    last: Any = None
    while time.monotonic() < deadline:
        try:
            last = fn()
            if last:
                return last
        except (BridgeError, OSError, TimeoutError) as exc:
            last = exc
        time.sleep(0.1)
    raise AssertionError(f"timed out after {timeout:.0f}s waiting for {what} (last: {last})")


def check(cond: bool, message: str) -> None:
    if not cond:
        raise AssertionError(message)


class Player:
    def __init__(self, slot: str, user: int, port: int, config: dict, instances: Path):
        self.slot, self.user, self.port, self.config = slot, user, port, config
        self.dir = instances / slot
        self.prefix = LOCAL / "proton" / str(480000 + user)  # Proton expects an AppID-like number in the path
        self.log = self.dir / "BepInEx" / "LogOutput.log"
        self.bridge = BridgeClient(port)
        self.proc: subprocess.Popen | None = None

    def start(self, extra: list[str]) -> None:
        saves = self.dir / "saves"
        self.log.unlink(missing_ok=True)
        args = [
            str(self.dir / "ObraDinn.exe"),
            "-screen-width", "960", "-screen-height", "540", "-screen-fullscreen", "0",
            f"--coop-bridge-port={self.port}",
            f"--coop-save-dir={saves if IS_WINDOWS else 'Z:' + str(saves)}",
            "--coop-steam=1",
            *extra,
        ]
        env = dict(os.environ)
        if not IS_WINDOWS:
            self.prefix.mkdir(parents=True, exist_ok=True)
            steam_root = Path.home() / ".local/share/Steam"
            env.update(
                STEAM_COMPAT_CLIENT_INSTALL_PATH=str(steam_root),
                STEAM_COMPAT_DATA_PATH=str(self.prefix),
                WINEDLLOVERRIDES="winhttp=n,b",
                WINEDEBUG="-all",
            )
            args = [sys.executable, str(Path(self.config["proton"]) / "proton"), "waitforexitandrun", *args]
        with open(LOCAL / f"steam_qa_{self.slot}.log", "wb") as out:
            self.proc = subprocess.Popen(args, cwd=self.dir, env=env, stdout=out, stderr=out)

    def call(self, method: str, **params: Any) -> Any:
        try:
            return self.bridge.call(method, params)
        except (OSError, TimeoutError):
            self.bridge.close()
            raise

    def coop(self) -> dict:
        return self.call("coop.status")

    def steam(self) -> dict:
        return self.call("coop.steamStatus")

    def wait_ready(self) -> None:
        def ready() -> bool:
            if self.proc and self.proc.poll() is not None:
                raise SystemExit(f"ERROR: {self.slot} exited at startup, see local/steam_qa_{self.slot}.log")
            return self.steam()["state"] == "Ready"

        wait_for(f"{self.slot}: Steam ready", ready, 60)

    def wait_state(self, state: str, timeout: float = 15) -> None:
        wait_for(f"{self.slot}: session {state}", lambda: self.coop()["state"] == state, timeout)

    def stop(self) -> None:
        self.bridge.close()
        if not self.proc:
            return
        if IS_WINDOWS:
            self.proc.kill()
        else:
            # Kills only this slot's private Wine prefix.
            server = Path(self.config["proton"]) / "files" / "bin" / "wineserver"
            subprocess.run([str(server), "-k"], env={**os.environ, "WINEPREFIX": str(self.prefix / "pfx")}, check=False)
        try:
            self.proc.wait(15)
        except subprocess.TimeoutExpired:
            self.proc.kill()
        self.proc = None


# ---- scenarios, run in order on one pair of games ------------------------------------------------


def host_lobby(host: Player) -> str:
    host.call("coop.steamHost")
    return wait_for("lobby", lambda: (lambda s: s["lobbyId"] if s["lobbyPhase"] == "Hosting" else None)(host.steam()), 30)


def connect(host: Player, guest: Player) -> str:
    lobby = host_lobby(host)
    guest.call("coop.steamJoin", lobby=lobby)
    guest.wait_state("Connected")
    host.wait_state("Connected")
    return lobby


def disconnect_both(host: Player, guest: Player) -> None:
    guest.call("coop.disconnect")
    host.call("coop.disconnect")


def scenario_nick_from_steam(host: Player, guest: Player) -> None:
    check(host.coop()["nick"] == "Mock One", f"host nick {host.coop()['nick']!r}")
    check(guest.coop()["nick"] == "Mock Tw\u00f3", f"guest nick {guest.coop()['nick']!r} (UTF-8 marshalling)")


def scenario_join_by_code(host: Player, guest: Player) -> None:
    connect(host, guest)
    h, g = host.coop(), guest.coop()
    check(h["transport"] == g["transport"] == "steam", "not on the Steam transport")
    check(h["isHost"] and g["isGuest"], "wrong roles")
    check(h["peerNick"] == g["nick"] and g["peerNick"] == h["nick"], "nicknames not exchanged")
    wait_for("RTT", lambda: guest.coop()["rttMs"] > 0, 10)


def scenario_game_state_crosses(host: Player, guest: Player) -> None:
    host.call("menu.startNewGame", skipIntro=True)
    wait_for("host on Ship", lambda: host.call("state").get("player"), 40)
    wait_for("guest on Ship", lambda: guest.call("state").get("player"), 40)
    wait_for("identical state hash", lambda: host.call("state")["stateHash"] == guest.call("state")["stateHash"], 20)

    def near(viewer: Player, mover: Player) -> bool:
        pos, partner = mover.call("state")["player"], viewer.call("coop.getPartner")
        seen = partner["pos"]
        return partner["hasPose"] and all(abs(float(pos[a]) - float(seen[a])) < 0.5 for a in "xyz")

    wait_for("host sees guest's position", lambda: near(host, guest), 15)
    wait_for("guest sees host's position", lambda: near(guest, host), 15)


def scenario_chat_both_ways(host: Player, guest: Player) -> None:
    for src, dst in ((host, guest), (guest, host)):
        text = f"hello from {src.slot}"
        src.call("coop.chat", text=text)
        wait_for(text, lambda: any(c["text"] == text for c in dst.call("events")["chat"]), 10)


def scenario_quick_rejoin(host: Player, guest: Player) -> None:
    # Same SteamID, new connection, well inside the 10 s timeout of the old one.
    lobby = host.steam()["lobbyId"]
    guest.call("coop.disconnect")
    host.wait_state("Hosting", 3)
    guest.call("coop.steamJoin", lobby=lobby)
    guest.wait_state("Connected", 8)
    host.wait_state("Connected", 8)
    scenario_chat_both_ways(host, guest)


def scenario_host_leaves(host: Player, guest: Player) -> None:
    host.call("coop.disconnect")
    guest.wait_state("Disconnected", 3)
    check(guest.steam()["lobbyPhase"] == "None", "guest still in the lobby")


def scenario_invite(host: Player, guest: Player) -> None:
    host.call("coop.steamHost")
    host.call("coop.steamInvite", friend=str(MOCK_ACCOUNT_BASE + guest.user))  # sent while the lobby is still opening
    wait_for("invite", lambda: guest.steam()["inviteFrom"] == "Mock One", 15)
    guest.call("coop.steamAcceptInvite")
    guest.wait_state("Connected")
    check(guest.steam()["inviteFrom"] == "", "invite not cleared")
    disconnect_both(host, guest)


def scenario_friend_list_shows_host(host: Player, guest: Player) -> None:
    host_lobby(host)
    wait_for("host listed as joinable", lambda: guest.steam()["friendsHosting"] == ["Mock One"], 15)
    host.call("coop.disconnect")
    wait_for("host no longer listed", lambda: guest.steam()["friendsHosting"] == [], 15)


def scenario_dead_lobby(host: Player, guest: Player) -> None:
    lobby = host_lobby(host)
    host.call("coop.disconnect")
    guest.call("coop.steamJoin", lobby=lobby)
    wait_for("join error", lambda: guest.coop()["lastError"], 10)
    check(guest.coop()["state"] == "Disconnected", "guest stuck connecting")


def scenario_foreign_lobby(host: Player, guest: Player) -> None:
    # AppID 480 is shared, so a lobby can belong to a completely different game.
    guest.call("coop.steamJoin", lobby=str(0x0186000000000000 | 0xFE))
    wait_for("join error", lambda: "not an Obra Dinn" in guest.coop()["lastError"], 10)
    check(guest.steam()["lobbyPhase"] == "None", "guest still in the foreign lobby")


def scenario_udp_still_works(host: Player, guest: Player) -> None:
    host.call("coop.host", port=27877)
    guest.call("coop.join", host="127.0.0.1", port=27877)
    guest.wait_state("Connected")
    check(guest.coop()["transport"] == "udp", "not on UDP")
    disconnect_both(host, guest)


def scenario_guest_crash(host: Player, guest: Player) -> None:
    connect(host, guest)
    guest.stop()
    host.wait_state("Hosting", 20)


SCENARIOS = [
    scenario_nick_from_steam,
    scenario_join_by_code,
    scenario_game_state_crosses,
    scenario_chat_both_ways,
    scenario_quick_rejoin,
    scenario_host_leaves,
    scenario_invite,
    scenario_friend_list_shows_host,
    scenario_dead_lobby,
    scenario_foreign_lobby,
    scenario_udp_still_works,
    scenario_guest_crash,
]


def check_log(player: Player) -> None:
    text = player.log.read_text(encoding="utf-8", errors="replace")
    bad = [ln for ln in text.splitlines() if "Exception" in ln or "[Error  :Obra Dinn Co-op]" in ln]
    check(not bad, f"{player.slot} log has errors: {bad[:3]}")


def build_mock(config: dict) -> Path:
    cc = build_mod.find_tool(
        config,
        "mingw_cc",
        ["i686-w64-mingw32-gcc", "i686-w64-mingw32-clang"],
        [str(LOCAL / "tools/llvm-mingw/bin/i686-w64-mingw32-clang"), str(LOCAL / "tools/llvm-mingw/bin/i686-w64-mingw32-clang.exe")],
    )
    if not cc:
        raise SystemExit("ERROR: no 32-bit MinGW compiler (set mingw_cc in local/config.json)")
    out = LOCAL / "build" / "steam_api_mock.dll"
    src = REPO_ROOT / "tools" / "steam_mock" / "steam_api_mock.c"
    subprocess.run([cc, "-O1", "-shared", "-static", "-o", str(out), str(src), "-lws2_32"], check=True)
    return out


def run_real(host: Player) -> None:
    host.start([])
    host.wait_ready()
    s = host.steam()
    check(s["appId"] == 480 and s["loggedOn"], f"unexpected Steam status {s}")
    host_lobby(host)
    check(host.coop()["transport"] == "steam", "not on the Steam transport")
    host.call("coop.disconnect")
    check(host.steam()["lobbyPhase"] == "None", "still in the lobby")
    check_log(host)
    print("PASS real Steam: ready as AppID 480, lobby opened and closed")


def run_mock(host: Player, guest: Player, loss: int, only: str) -> int:
    scenarios = [s for s in SCENARIOS if only in s.__name__]
    for p in (host, guest):
        p.start([f"--mock-steam-user={p.user}", f"--mock-steam-loss={loss}"])
    for p in (host, guest):
        p.wait_ready()
    for scenario in scenarios:
        name = scenario.__name__.removeprefix("scenario_")
        t0 = time.monotonic()
        try:
            scenario(host, guest)
        except (AssertionError, BridgeError, OSError, TimeoutError, KeyError) as exc:
            print(f"FAIL {name}: {type(exc).__name__}: {exc}")
            return 1
        print(f"PASS {name} ({time.monotonic() - t0:.1f}s)", flush=True)
    check_log(host)
    check_log(guest)
    print(f"ALL {len(scenarios)} SCENARIOS PASSED (loss {loss}%)")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--loss", type=int, default=0, help="mock packet loss in percent")
    parser.add_argument("--only", help="run scenarios whose name contains this text")
    parser.add_argument("--real", action="store_true", help="single-instance check against the real Steam client")
    args = parser.parse_args()

    config = build_mod.load_config(LOCAL / "config.json")
    if not IS_WINDOWS and not config.get("proton"):
        raise SystemExit('ERROR: set "proton" in local/config.json to a Proton folder')
    instances = Path(config.get("instances_dir", LOCAL / "instances"))
    host = Player("host", 1, 19001, config, instances)
    guest = Player("client", 2, 19002, config, instances)
    players = [host] if args.real else [host, guest]

    dll = build_mod.ensure_steam_dll() if args.real else build_mock(config)
    try:
        for p in players:
            shutil.copy2(dll, p.dir / "BepInEx" / "plugins" / build_mod.STEAM_DLL_NAME)
        if args.real:
            run_real(host)
            return 0
        return run_mock(host, guest, args.loss, args.only or "")
    finally:
        for p in players:
            p.stop()
            shutil.copy2(build_mod.ensure_steam_dll(), p.dir / "BepInEx" / "plugins" / build_mod.STEAM_DLL_NAME)


if __name__ == "__main__":
    raise SystemExit(main())
