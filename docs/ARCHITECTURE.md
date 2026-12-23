# Architecture Specification — `obra-dinn-coop`

This document defines the technical architecture, authority rules, wire protocol, canonical hashing schema, and JSON-RPC test bridge for **obra-dinn-coop**, grounded strictly in the verified reverse-engineering findings in:

- [00-environment.md](00-environment.md)
- [01-re-player-rendering.md](01-re-player-rendering.md)
- [02-re-book-saves.md](02-re-book-saves.md)
- [03-re-memories-world.md](03-re-memories-world.md)

---

## 1. Build Target & Runtime Constraints

- **Target game:** *Return of the Obra Dinn* `1.2.122`, Unity `2017.4.37.7911061`, Windows 32-bit (`x86`), Mono (`CLR 2.0.50727.1433`, `.NET 3.5` / `mscorlib 2.0.0.0`).
- **Mod loader:** BepInEx `5.4.23.6` (`win_x86`) + HarmonyX.
- **Compiler:** `tools/build.py` invokes Mono `mcs` with `-nostdlib` and references `<instances>/base/ObraDinn_Data/Managed/{mscorlib,System,System.Core,System.Xml,UnityEngine*,Assembly-CSharp,Assembly-CSharp-firstpass}.dll` plus `BepInEx/core/{BepInEx,0Harmony}.dll`.
- **Mandatory binary check:** `build.py` runs `monodis --assemblyref` on `ObraDinnCoop.dll` and fails if any assembly reference pulls `mscorlib 4.0.0.0` (only `mscorlib 2.0.0.0` is valid in Unity 2017.4).

---

## 2. Authority, Threading & Concurrency Model

| Subsystem | Authority | Transport | Notes |
| --- | --- | --- | --- |
| Local player position, yaw/pitch, held state | Owning client | Unreliable (20 Hz) | Interpolated on partner; static world coordinates on both `Ship` and `d0XX-*` scenes (`WaveMotion` moves `Sky`, not the ship). |
| Clue pings & quick chat | Initiator -> Host relay -> All | Reliable | `CluePing` places a depth-tested beacon + toast; `ChatMessage` displays in overlay and logs to bridge events. |
| Save file & canonical progression (`era`, `inventory`, `stats`, `moments`, `disasters`) | Host | Reliable | Guest never overwrites personal `P1`/`P2`/`P3` single-player slots. |
| Logbook Fate edits (`nameId`, `fateId`, `markedCorrect`) | Bidirectional, Host-ordered | Reliable | Host stamps monotonic `uint revision`. Confirmed (`markedCorrect == true`) fates are monotone and reject stale overwrites. |
| Scene / Memory transitions (`Ship`, `Office`, `d0XX-*`) | Host | Reliable | Guest sends `SceneTransitionRequest`; Host validates & broadcasts `SceneTransitionCommand` with `uint transitionEpoch`. |
| World `Prop` doors/drawers & `GhostReveal` | Host arbitration | Reliable | Identified by `Util.GetObjectPath` (`Prop`) or moment ID (`GhostReveal`). |

### Critical Runtime Rules
1. **Unscaled real-time pumping:** `Clock.play.running = false` sets `Time.timeScale = 0f` and `Time.fixedDeltaTime = 0f` whenever `Book`, `Pause`, or an Exploring `Dialog` opens. All networking (`UdpTransport`), keepalives, bridge queue draining, puppet smoothing, and beacon animations **must** run off `Time.realtimeSinceStartup` (never `Time.deltaTime` or `Clock.play`).
2. **Main-thread confinement:** Socket receive/accept threads enqueue raw messages into thread-safe queues only. Every Unity, `SaveData`, `Book`, `Game`, and Harmony operation executes strictly on the Unity main thread inside the `DontDestroyOnLoad` runner's `Update()`.
3. **Scoped re-entrancy guard (`ApplyGuard`):** Applying any incoming network state runs inside `using (ApplyGuard.Enter())` (`_depth++` / `finally { _depth--; }`). Every outbound Harmony postfix early-returns when `ApplyGuard.IsActive`.
4. **In-place `SaveData` mutation:** `FateEditor.faceData` caches a direct object reference to `SaveData.FaceData`. Never replace `SaveData.it.data` via `SetData()` while the book may be open; mutate existing `FaceData`/`MomentData`/`DisasterData` fields in place.

---

## 3. Save, Focus & Dual-Instance Isolation

### `SaveIsolation` (`src/ObraDinnCoop/Sync/SaveIsolation.cs`)
- `SaveData.GetFilepath(string id, string subDir)` (Prefix):
  - When `--coop-save-dir=<path>` is active: redirect root from `Application.persistentDataPath` to `<path>` (preserving `subDir` such as `"Backup"`), call `Directory.CreateDirectory(dir)` (since `SaveData.Save` does not create directories), and skip original.
  - When connected as an online co-op guest without `--coop-save-dir`: redirect saves to `<persistentDataPath>/CoopSession` so personal `P1`/`P2`/`P3` profiles stay untouched.
- `Settings.Save()` / `Settings.Load()` (Prefix):
  - When `--coop-save-dir` is set: skip `PlayerPrefs.DeleteAll()` and registry reads/writes so concurrent instances never wipe each other's settings or `ActiveSave`.
- `Game.SaveActive(Game.SaveMilestone)` (Prefix):
  - Skip disk writes while connected as a co-op guest (Host is save authority).
- `Awards.Give(Awards.Id)` (Prefix):
  - Skip Steam achievement calls when `--coop-save-dir` is set (test isolation).

### `FocusAndInput` (`src/ObraDinnCoop/Sync/FocusAndInput.cs`)
- Sets `Application.runInBackground = true` in plugin `Awake()`.
- Prefixes `PreUpdater.OnApplicationFocus(bool)` so losing/regaining focus never snaps resolution back to `1600x900` or disrupts test mode.
- Prefixes `Game.OnApplicationFocus(bool)` in test mode (`--coop-save-dir` or `--coop-bridge-port`) to prevent spurious focus-loss autosaves.
- Prefixes `ScreenHelper.ApplyScreenResolution()` when `--coop-res=WxH` is provided (defaulting to keeping `Resolution.bufferW/H` strictly at `800x450`).
- Prefixes `RInput.UpdateMousePosition(bool)` and postfixes `RInput.set_mode(RInput.Mode)` + `ScreenHelper.Update()` to prevent cursor-lock fights when `--coop-bridge-port` is active or when the `F8` co-op overlay is open.
- Postfixes `RInput.GetAxis(int)`, `GetButton(int)`, `GetButtonDown(int)`, `GetButtonUp(int)` (and `GetButtonDownWhileMuted(int)`) for clean synthetic input pulses from the JSON-RPC bridge without OS mouse/keyboard simulation.

---

## 4. Networking & Wire Protocol (`src/ObraDinnCoop/Net/`)

### Transport Abstraction (`ICoopTransport`)
- `ReliableTransport` holds everything above raw datagrams: acks, resends, ordering, fragmentation, pings and timeouts. Subclasses only send and receive datagrams, so both links behave the same.
- `UdpTransport`: `System.Net.Sockets.UdpClient` (works on localhost, LAN, Tailscale/ZeroTier, port forwarding, and transparently routes through `coop-anything/tools/chaos` UDP relay).
- `SteamTransport`: `ISteamNetworkingMessages` over Valve's relay. See [Steam](#steam-srcobradinncoopsteam) below.

### Steam (`src/ObraDinnCoop/Steam/`)

- **Own DLL.** The game ships SDK 1.42, which has no `ISteamNetworkingMessages`. `SteamNative` loads SDK 1.64 as `steam_api_coop.dll` by full path and binds the flat C API. The file name must stay unique, because Windows resolves a bare `steam_api` by base name and the game's Steamworks.NET must not bind to our copy.
- **AppID 480** is set through `SteamAppId`/`SteamGameId` only while `SteamAPI_InitFlat` runs, then restored, because the game initializes its own Steam code later (on the first award or in Settings). Init runs on a worker thread since it can block when the Steam client is stuck.
- **`SteamService`** owns the lobby, invites and friends list, and raises events. `SessionManager` listens and creates the transport. Lobbies carry `obradinncoop=1` and the protocol version, because AppID 480 is shared by many games.
- **Peers as endpoints.** `SteamTransport` maps a peer to an `IPEndPoint`: address = Steam account id, port = a random connection id chosen by the guest and sent in front of each datagram (2 bytes, little-endian). A guest who rejoins therefore gets fresh sequence numbers, exactly like a new UDP source port.
- **Who may talk to us:** the host accepts lobby members only; the guest accepts the lobby owner only.
- **Leaving:** `LobbyChatUpdate` ends the session at once when a player leaves. A lost connection to Steam's servers alone does not; the 10 s transport timeout decides.
- **32-bit layout:** the sender identity in `SteamNetworkingMessage_t` is at offset 12 (checked against the real DLL under Proton).
- **Launch option:** `--coop-steam=0|1`. Test instances (`--coop-save-dir`, `--coop-bridge-port`) keep Steam off unless given `1`.
- **Known limit:** joining from Steam only works while the game is running; Steam would otherwise start the real Spacewar.

### Packet Envelope (Little-Endian)
| Offset | Type | Field | Description |
| ---: | --- | --- | --- |
| `0` | `ushort` | `magic` | Fixed `0x4F44` (`"OD"`) |
| `2` | `byte` | `version` | Protocol version `1` |
| `3` | `byte` | `flags` | Bit `0`: `Reliable`, Bit `1`: `AckOnly`, Bit `2`: `Fragment` |
| `4` | `ushort` | `seq` | Sender packet sequence (for reliable ack & ordering) |
| `6` | `ushort` | `ack` | Latest reliable `seq` received from peer |
| `8` | `uint` | `ackBits` | 32-bit ack bitfield for `ack - 1` .. `ack - 32` |
| `12` | `byte` | `msgType` | Message ID below |
| `13` | `byte[]` | `payload` | Raw payload (or fragment header `{ uint msgId, ushort fragIdx, ushort fragCount }` + chunk `<= 1000` bytes) |

- **Reliability:** Unacknowledged `Reliable` packets resend every `120 ms` (unscaled real time). `Fragment` messages reassemble by `(msgId, fragCount)` and deliver once complete. Ordered reliable messages use `uint reliableOrder` inside the payload stream or sender sequencing queue where needed.
- **Keepalive & Timeout:** `Ping` sent every `1.0 s` with `double sentRealTime` (for exact RTT ms computation). Peer drops cleanly after `10.0 s` silence.
- **Session Identity:** `Hello` sends `protocolVersion`, `gameVersion` (`"1.2.122"`), `playerNick`, and random `uint sessionClientId` (supporting clean reconnect).

### Message Types
| ID | Name | Channel | Direction | Purpose |
| ---: | --- | --- | --- | --- |
| `0x01` | `Hello` | Reliable | Client -> Host | Handshake with version, nick, client ID |
| `0x02` | `Welcome` | Reliable | Host -> Client | Accept/reject, assigned `playerId`, Host nick, `transitionEpoch`, `fateRevision` |
| `0x03` | `Ping` | Unreliable | Both | Heartbeat + RTT probe |
| `0x04` | `Pong` | Unreliable | Both | RTT reply |
| `0x05` | `Disconnect` | Reliable | Both | Graceful leave notification |
| `0x10` | `PlayerPose` | Unreliable | Both | `scene`, `pos (x,y,z)`, `yaw`, `pitch`, `crouchT`, `heldState` (`Free`/`Book`/`Watch`/`Using`), `playerId` |
| `0x11` | `CluePing` | Reliable | Both | `scene`, `pos (x,y,z)`, `label`, `senderNick`, `pingId` |
| `0x12` | `ChatMessage` | Reliable | Both | `senderNick`, `text`, `timestamp` |
| `0x20` | `FullSnapshot` | Reliable (Frag) | Host -> Client | Complete canonical snapshot (`world`, `moments`, `disasters`, `faces`, `props`, `activeScene`, `bookmark`, `revision`, `transitionEpoch`) |
| `0x21` | `RequestResync` | Reliable | Client -> Host | Requests `FullSnapshot` |
| `0x30` | `FateEditRequest` | Reliable | Client -> Host | Batch of edited `FaceData` (`id`, `nameId`, `fateId`, `markedCorrect`) + `recentlyEditedFaceId` |
| `0x31` | `FateStateBroadcast` | Reliable | Host -> All | Authoritative `uint revision`, edited/locked `FaceData[]`, `newlyLockedIds[]` |
| `0x32` | `BookmarkUpdate` | Reliable | Both | `crewId` (empty to clear) |
| `0x33` | `BookRevealUpdate` | Reliable | Host -> Client | `kind` (`Page`/`Chapter`), `id` (`momentId`/`disasterId`) |
| `0x40` | `SceneTransitionRequest` | Reliable | Client -> Host | `targetScene` (`d0XX-*` / `"Ship"` / `"Office"`), `fast`, `reason` |
| `0x41` | `SceneTransitionCommand` | Reliable | Host -> All | `uint transitionEpoch`, `targetScene`, `fast`, `preSnapshot` |
| `0x42` | `MomentVisitUpdate` | Reliable | Host -> Client | `momentId`, `visitCount`, `unlocked`, `revealedGhosts`, `revealedPageInBook` |
| `0x43` | `GhostRevealSync` | Reliable | Both | `momentId`, `phase` (`Start`/`Complete`) |
| `0x50` | `WorldPropUpdate` | Reliable | Both | `scene`, `objectPath`, `boolParam`, `boolValue`, `used` |
| `0x51` | `InventoryAndStatUpdate` | Reliable | Host -> Client | `inventory[]`, `era`, `officeFlags`, `statUpdates[]` |

---

## 5. Canonical State Snapshot & Hashing

`CanonicalState` builds deterministic UTF-8 key-value JSON and SHA-256 digests (`stateHash`, plus per-bucket `worldHash`, `bookHash`, `fatesHash`, `memoriesHash`, `propsHash`).

- **Enumeration rule:** Never rely on `SaveData.it.data.*` list order (lists are populated lazily on indexer access). Always iterate:
  1. `Manifest.it.IterateCrews()` sorted ordinally by `crew.id` (60 entries). Normalize `null`/`""` -> `"unknown"` for both `nameId` and `fateId`.
  2. `Story.it.IterateAllMomentIds(false)` sorted ordinally (49 entries).
  3. `0..Story.it.disasterCount - 1` sorted ordinally by `disaster.id` (10 chapters `d000`..`d090`).
  4. `inventory`: distinct strings sorted ordinally.
  5. `stats`: sorted ordinally by `id`, excluding `#dia-*` (local dialog-seen counters).
  6. `props`: on `"Ship"`, sorted `(objectPath, boolValue, used)` for tracked `Prop` animators.
- **Excluded local-only fields:** `playTime`, `lastVisitedMomentExitPlayTime`, `exploringPlayerSpot*`, `momentPlayerSpot*`, `bookPageId`, `bookVisitedLastPage`, `playerFemale`, `helped*`, `clueWarning`, `#dia-*`.
- **Note on validation batch size:** `FateEditor.UpdateFateGuesses` locks `3` correct fates normally, **or `2`** when `zoneUnsolvedCount == 4 || zoneUnsolvedCount == 2`. Both sides share the exact same `era` and `markedCorrect` counts, so locks stay identical.

---

## 6. 1-Bit Puppet, Clue Pings & Co-op UI

- **Remote Player Puppet (`RemotePlayerPuppet.cs`):**
  - Assigned strictly to Unity layer **`"Crew"`** (never `"Player"`, which is soloed during `SetSoloWatch(true)`).
  - Parented at scene root (never under `Vis` culling targets).
  - Composite silhouette (torso, shoulders, head/hat, facing visor, held indicator for Book vs Watch vs Free) using cloned native scene material + `Sectioner.SectionMesh(mesh)` for inked 1-bit outlines, `ShadowCastingMode.Off`, zero colliders.
  - Smoothly interpolated on unscaled real time; hidden when partner is in a different scene or disconnected.
- **Clue Ping Beacon (`G` key / `coop.pingClue`):**
  - Raycasts from local camera center (ignoring `"Player"` / `"Crew"` / `"Glass"`).
  - Syncs `CluePing` to partner.
  - Renders native depth-tested pulsing star-burst via `OneBit.linedSettings.sparkle*` inside a guarded `OneBit.Render` Prefix (`styleId == defaultStyleId`, after `Sparkle.LateUpdate()`), plus a crisp fallback 3D pulsing marker and toast notification (`"Partner pinged: <label>"`). All animation uses `Time.realtimeSinceStartup` (`Global_OneBit_Time` freezes at `20f` in memories).
- **Monochrome IMGUI Overlay (`CoopOverlayUI.cs`):**
  - `F8`: toggle Co-op panel (Host Port, Join IP:Port, Nickname, connection state, RTT ms, Force Resync, Quick Chat input, keybind legend).
  - `T`: quick-open chat input.
  - `G`: ping what you are looking at.
  - Subtle corner status pill when connected (`Partner: Ship (Book) | 4 ms`).
  - Temporary event toasts for joins, disconnects, clue pings, corpse reveals, memory entries, fate edits, and 2/3-fate locks.

---

## 7. Memory Co-op & Edge-Case Handling

- **Forced safe Book close:** Before executing any remote-driven `Game.LoadMomentScene(target)`, if `Book.active != null`:
  1. `bookAnim.DisableAllTransitions()`
  2. `atomQueue.Clear()`
  3. `bookContent.mod.Reset()`
  4. If `bookAnim.isPlaying`, `bookAnim.EndInstantly()`
  5. Set `skipNextBagCloseSound = true`
  6. `CloseAllPopupsInstantly(false)`
- **Apply `preSnapshot` before scene load:** `CorpseBox.Awake()` caches `alreadyUnlocked_` and `alreadyVisited_` once on load; always apply incoming snapshot state **before** calling `Game.LoadMomentScene(target)`.
- **Transition serialization:** Gate concurrent requests behind `uint transitionEpoch`; queue pending scene command if `Monitor.blackingOut` or scene load is in progress.
- **Spirit trails (`GhostReveal`):** Broadcast `Start` and `Complete` so `VaporTrail` never stalls waiting solely on one player's `Player.CanSee()` check.
- **Mutation test switches (`--coop-mutant=`):**
  - `drop_book_sync`: suppresses outbound/inbound fate edits & lock sync.
  - `drop_memory_sync`: suppresses memory transition commands.
  - `drop_world_sync`: suppresses world prop & inventory/stat replication.

---

## 8. Loopback JSON-RPC Bridge (`CoopBridgeServer.cs`)

- **Security:** Completely disabled unless `--coop-bridge-port=<port>` is passed. Binds strictly to `127.0.0.1`.
- **Protocol:** Newline-delimited UTF-8 JSON (`{"id": 1, "method": "ping", "params": {...}}` -> `{"id": 1, "ok": true, "result": {...}}` or `{"id": 1, "ok": false, "error": "..."}`).
- **`ping`:** Answered directly on the TCP transport thread with `msSinceLastFrame`, `scene`, and `mainThreadAlive`.
- **Main-thread queue:** All other methods execute on the Unity main thread (`Update()`), capped at `4` requests per frame, with per-request server-side timeout (`15 s`) and clean UTF-8 error reporting.
- **Core methods (Slice 2A):**
  - `ping`, `version`, `state`, `events`, `screenshot`
  - `coop.host`, `coop.join`, `coop.disconnect`, `coop.status`, `coop.chat`, `coop.requestResync`, `coop.steamStatus`, `coop.steamHost`, `coop.steamJoin`, `coop.steamInvite`, `coop.steamAcceptInvite`
  - `menu.startNewGame`, `menu.continue`
  - `player.listInteractables`, `player.warpTo`, `player.moveTo`, `player.lookAt`, `input.press`, `time.setScale`
- **Extended methods (registered cleanly by Slice 2B/2C via `CoopBridgeServer.Register(...)`):**
  - `coop.pingClue`, `coop.getPartner`, `world.getState`, `world.interactProp`
  - `book.open`, `book.close`, `book.getState`, `book.setFate`, `book.setBookmark`
  - `watch.listCorpses`, `watch.useCorpse`, `memory.getState`, `memory.exit`

---

## 9. File Layout & Slice Ownership

```text
src/ObraDinnCoop/
  Plugin.cs                  (Slice 2A)
  CoopConfig.cs              (Slice 2A)
  Net/
    ICoopTransport.cs        (Slice 2A)
    Protocol.cs              (Slice 2A)
    ReliableTransport.cs
    UdpTransport.cs          (Slice 2A)
    SteamTransport.cs
    SessionManager.cs        (Slice 2A)
  Steam/
    SteamNative.cs
    SteamService.cs
  Bridge/
    CoopBridgeServer.cs      (Slice 2A)
  Sync/
    ApplyGuard.cs            (Slice 2A)
    SaveIsolation.cs         (Slice 2A)
    FocusAndInput.cs         (Slice 2A)
    CanonicalState.cs        (Slice 2A)
    FlightRecorder.cs        (Slice 2A)
    RemotePlayerPuppet.cs    (Slice 2B)
    PlayerSync.cs            (Slice 2B)
    WorldSync.cs             (Slice 2B)
    BookSync.cs              (Slice 2C)
    MemorySync.cs            (Slice 2C)
  UI/
    CoopOverlayUI.cs         (Slice 2B)
tools/
  setup_instances.py         (Phase 0)
  build.py                   (Slice 2A)
  bridge_client.py           (Slice 2A)
  run_qa.py                  (Phase 3)
  run_steam_qa.py
  steam_mock/                (test-only Steam DLL)
  asmrefs.cs                 (assembly reference check without Mono)
  launch_playtest.py         (Phase 4)
  package_release.py         (Phase 5)
```
