# obra-dinn-coop

Online two-player co-op investigation mod for **Return of the Obra Dinn** (`v0.2.0`, Unity `2017.4.37` x86 Mono, BepInEx 5 + Harmony).

Explore the ship together in real time, share clues and logbook deductions, and step through pocket-watch memory scenes side by side over Steam or a direct UDP connection.

## Features

- **Steam invites, no port forwarding**: Host a friends-only Steam lobby from the `F8` menu, invite a friend from the in-game list, and play over Valve's relay network.
- **Authentic native 1-bit rigged investigator model**: Reconstructed from an existing in-game 1,827-vert `OneBit/Human` humanoid rig (67 bones) with grounded stance, procedural walking stride, idle breathing, head look tracking, crouch, `< 0.65m` close-range camera cull, open 2-page 1-bit ledger pose, and cloned native pocket watch pose.
- **3D Clue Pings (`G` key)**: Drop a native 1-bit sparkle beacon with a world tag and toast alert so your partner can immediately spot points of interest.
- **Collaborative Shared Logbook & Deductions**: Keep both logbooks open simultaneously without freezing your partner. Shares bookmarks, live deduction edits, host-authoritative conflict resolution, synchronized confirmation locks, and spoiler-safe update toasts.
- **Synchronized Pocket-Watch Memory Investigations**: Either Host or Guest can initiate or exit a memory scene. Host-authoritative lockstep transitions place the Guest at a safe non-overlapping offset (`0.85m`) and automatically close open logbooks before switching scenes.
- **Synchronized World & Progression**: Shares tool unlocks, doors/props, and unlocked ship areas across both players.
- **Seamless Disconnect & Rejoin Catch-Up**: A full canonical snapshot pulls a rejoining partner directly into the active scene with identical world and logbook state.
- **Minimalist 1-bit Monochrome Overlay**: Unobtrusive `F8` co-op menu, `T` quick chat, top-right partner status and RTT pill, and bottom-left toast stack styled to match the game's 1-bit aesthetic.

## Installation

1. Own a legitimate PC copy of *Return of the Obra Dinn* (tested against game version `1.2.122`).
2. Install **BepInEx 5 `win_x86`** (32-bit; tested with `v5.4.23.6`) into your game directory and launch the game once so BepInEx generates its folder structure.
3. Extract `ObraDinnCoop-v0.2.0.zip` into the game folder so that these files are in place:
   ```text
   <GameFolder>/BepInEx/plugins/ObraDinnCoop.dll
   <GameFolder>/BepInEx/plugins/steam_api_coop.dll
   ```
4. Launch the game normally.

### Saves & Security Notes

- **Normal saves work out of the box.** To keep a separate co-op profile without touching your single-player saves, launch with:
  ```text
  --coop-save-dir=<path>
  ```
- **Test bridge disabled by default.** The automated JSON-RPC bridge is compiled off in normal play (`BridgePort = 0`) and only binds when `--coop-bridge-port=<port>` is explicitly passed.

## How to Play Online

### Over Steam (recommended)

Both players need Steam running and logged in, and the same version of this mod.

1. **Both players start the game first.** The mod connects to Steam on its own; Steam shows you as playing *Spacewar*.
2. **Host:** press `F8` and click **INVITE** next to your friend. This opens the lobby and sends the invite.
3. **Guest:** press `F8` and click **JOIN**, or accept the invite in Steam chat.

Good to know:

- Start the game *before* accepting an invite. If the game is closed, Steam opens the real Spacewar instead.
- If invites don't arrive, the host can click **COPY LOBBY CODE** and send the code; the guest pastes it into **JOIN IP** and clicks **JOIN**.
- The lobby is friends-only and holds two players.
- To turn Steam off, set `Enabled = false` under `[Steam]` in `BepInEx/config/com.obra-dinn-coop.mod.cfg`.

The mod uses AppID 480 (*Spacewar*, Valve's public sample app), the usual way for mods to get Steam lobbies and relay for a game that has no multiplayer of its own. It loads its own `steam_api_coop.dll` and leaves the game's `steam_api.dll`, saves and achievements alone.

### Hosting by IP

1. Launch the game and press **`F8`** to open the Co-op menu.
2. Enter your nickname and a UDP port (default: **`27777`**).
3. Click **`HOST`**.

### Joining by IP

1. Launch the game and press **`F8`**.
2. Enter the Host's IP address and UDP port (default: **`27777`**).
3. Click **`JOIN`**.

### Connectivity Options (direct IP)

- **LAN**: Use the Host's local network IP directly.
- **Tailscale / ZeroTier (recommended)**: Zero-config virtual private network — no router configuration required.
- **Direct Internet**: Forward UDP port **`27777`** (or your chosen port) on the Host's router.

### Controls

| Key | Action |
| --- | --- |
| `F8` | Toggle Co-op menu (Host / Join / Disconnect) |
| `T` | Quick chat (press `Enter` to send, `Esc` to cancel) |
| `G` | Drop a 3D clue ping at your gaze/position |

## Verification Summary

`obra-dinn-coop` `v0.1.0` was verified spoiler-free across both automated tests and live co-op play:

- **9/9 automated QA gates passing** (`tools/run_qa.py --gate all`), covering handshake/snapshot sync, world/prop progression, puppet rendering and pings, synchronized memory transitions, shared logbook edits and locks, reconnect catch-up, UDP chaos testing (~150ms RTT / 3% packet loss), and mutation twins.
- **Full 5-phase live 2-agent playthrough** coordinating via in-game chat and pings with exact `stateHash` parity across all synced checkpoints and zero errors from `ObraDinnCoop`.

See [docs/04-qa-and-playthrough-report.md](docs/04-qa-and-playthrough-report.md) for the full technical verification report.

## Building from Source & Testing

Requires Python 3.12 and one of: Mono (`mcs` + `monodis`), the .NET SDK 10 or newer, or .NET Framework 3.5 `csc.exe` + `monodis` targeting `mscorlib 2.0.0.0` (Unity `2017.4.37` / .NET 3.5).

- `tools/setup_instances.py` — Provision isolated hardlinked host/client test instances without modifying your original game install.
- `tools/build.py` — Compile `src/ObraDinnCoop` into `local/build/ObraDinnCoop.dll`, verify `mscorlib 2.0.0.0` assembly references via `monodis`, and optionally deploy to test instances.
- `tools/run_steam_qa.py` — Two real game copies over a mock Steam DLL (`--loss 15` adds packet loss), or `--real` for a one-player check against the running Steam client. Works on Windows and on Linux with Proton.
- `tools/run_qa.py` — Run the 9 automated QA gates (`--gate all` or individual gates).
- `tools/package_release.py` — Verify assembly refs and release-safe defaults, then produce `local/dist/ObraDinnCoop-v<version>.zip`. The Steam DLL is downloaded from the Steamworks.NET release and checked against a pinned SHA-256; it is not in this repository.
- `docs/` — Architecture notes, reverse-engineering references, and QA report:
  - [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
  - [docs/00-environment.md](docs/00-environment.md)
  - [docs/04-qa-and-playthrough-report.md](docs/04-qa-and-playthrough-report.md)

## Ground Rules

- **Code-only repository:** No game files, game assets, decompiled game source, credentials, or personal paths are ever committed. Every player must own their own copy of *Return of the Obra Dinn*.
- **Safe development:** Never modify the original game install or saves directly; use isolated hardlinked copies (`tools/setup_instances.py`).
- **License:** MIT (see [LICENSE](LICENSE)).
