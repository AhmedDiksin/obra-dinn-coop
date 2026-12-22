# 00 — Environment, Tooling & Baseline Verification

This document records the verified Phase 0 baseline for **obra-dinn-coop**: game identity, isolated multi-instance provisioning, BepInEx 5 loader confirmation, assembly decompilation, and test harness checks.

All development and QA run inside isolated hardlinked copies under `<repo>/local/instances/`. The original game install (`<game dir>`) and saves are never modified.

## Game Identity

| Property | Value |
| --- | --- |
| Title | *Return of the Obra Dinn* |
| Game Version | `1.2.122` (logged at startup by Unity) |
| Engine / Unity Version | Unity `2017.4.37.7911061` (`ObraDinn.exe` & `UnityPlayer.dll` FileVersion) |
| Architecture | 32-bit x86 Windows PE (`0x014C`) |
| Scripting Backend | Mono (`CLR runtime version: 2.0.50727.1433`, `mscorlib 2.0.0.0`, `Supports SRE: True`) |
| `ObraDinn.exe` Size | `639,488` bytes |
| `ObraDinn.exe` SHA-256 | `26FBC9FFA777E169EF849770978DBC4690B5B4AA35B608FE4C79ADD56886BB77` |
| Install Footprint | `349` files, `2,181,812,232` bytes (~2.03 GiB) |
| Steam App ID | `653530` (from `SteamManager` & `steam_appid.txt`) |
| Steamworks.NET | `12.0.0` (Steamworks SDK `1.42`, Steam API DLL `04.28.51.07`) |
| Internal Render Buffer | `800x450` (`Resolution.bufferW` / `bufferH`), target output `1600x900` |
| Input Middleware | Rewired (`Rewired_Core.dll`, `Rewired_Windows.dll`, `Rewired_DirectInput.dll`) |

### `boot.config` Finding

`<game dir>/ObraDinn_Data/boot.config` contains:

```ini
wait-for-native-debugger=0
single-instance=
```

Removing the `single-instance=` line in the **private** `boot.config` of each provisioned slot allows two `ObraDinn.exe` instances to run concurrently without modifying `ObraDinn.exe` or `<game dir>`.

## Toolchain & Official Downloads

All downloaded archives and extracted tools live under `<repo>/local/tools/` (gitignored).

| Tool | Version | Official URL | File | Size (bytes) | SHA-256 |
| --- | --- | --- | --- | ---: | --- |
| BepInEx 5 (`win_x86`) | `v5.4.23.6` | `https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_win_x86_5.4.23.6.zip` | `BepInEx_win_x86_5.4.23.6.zip` | `641457` | `A4024DAFACA5D3784097E34B3C2921415030C0B461E52F30053ED8914BE9622D` |
| dnSpyEx (`netframework`) | `v6.6.0` | `https://github.com/dnSpyEx/dnSpy/releases/download/v6.6.0/dnSpy-netframework.zip` | `dnSpy-netframework-6.6.0.zip` | `31956698` | `2EADB7F4931AD1882D10477CF57185D288CACC6E3ABF9958E7AE73C0A0F31DD1` |

Additional local toolchain components:
- Python `3.12` (stdlib only for `<repo>/tools/setup_instances.py`).
- Windows .NET Framework `4.8.x` (registry `Release = 534296`) — runs `dnSpy.Console.exe` without requiring a separate .NET runtime download.
- Mono toolchain available for compiling BepInEx/Harmony plugins targeting `.NET 3.5` / `mscorlib 2.0.0.0`.

## Isolated Instance Provisioning (`tools/setup_instances.py`)

`<repo>/tools/setup_instances.py` reads defaults from `<repo>/local/config.json` (gitignored) and supports `--source`, `--instances-dir`, `--bepinex-zip`, `--expected-exe-sha256`, `--verify-source`, and `--force-reprovision`.

- Verifies `<game dir>/ObraDinn.exe` SHA-256 and `<game dir>/ObraDinn_Data/boot.config` (`single-instance=` intact).
- Copies `<game dir>` cleanly into `<repo>/local/instances/base` (`349` files, hash verified).
- Provisions `<repo>/local/instances/host` and `<repo>/local/instances/client`:
  - `344` immutable files hardlinked from `base` (falls back to copy only if hardlink fails).
  - Private (unlinked first, inode & `st_nlink == 1` asserted) `ObraDinn_Data/boot.config` with `single-instance=` removed.
  - Private `ObraDinn_Data/Plugins/steam_settings/settings/` overrides when present in `base`:
    - `host`: `account_name.txt` = `ObraHost`, `user_steam_id.txt` = `76561198000000001`, `listen_port.txt` = `47584`
    - `client`: `account_name.txt` = `ObraGuest`, `user_steam_id.txt` = `76561198000000002`, `listen_port.txt` = `47585`
  - Private BepInEx `5.4.23.6` install (`22` files: `winhttp.dll`, `doorstop_config.ini`, `.doorstop_version`, `changelog.txt`, `BepInEx/core/*`).
  - Private `BepInEx/config/BepInEx.cfg` with `[Logging.Console] Enabled = false`, `[Logging.Disk] Enabled = true`, and `[Logging.Disk] WriteUnityLog = true`.
  - Private empty `saves/`, `logs/`, and `BepInEx/plugins/` directories.

## Dual-Instance Launch Verification

Both `host` and `client` were launched detached with `-screen-width 960 -screen-height 540 -screen-fullscreen 0 -popupwindow -logFile <slot>/logs/unity.log` (host first until `LogOutput.log` appeared, then client).

- Both processes stayed alive simultaneously for over 6 seconds and initialized through `Activating scene: Title Root` and `RenderTarget.Temp` allocation (`#0..#2 800x450 ARGB32`).
- Representative `BepInEx/LogOutput.log` lines (identical loader sequence on both `host` and `client`):
  ```text
  [Message:   BepInEx] BepInEx 5.4.23.6 - ObraDinn (12/19/2022 9:31:38 PM)
  [Info   :   BepInEx] Running under Unity v2017.4.37.7911061
  [Info   :   BepInEx] CLR runtime version: 2.0.50727.1433
  [Info   :   BepInEx] Supports SRE: True
  [Info   :   BepInEx] System platform: Windows
  [Message:   BepInEx] Preloader started
  [Info   :   BepInEx] Loaded 1 patcher method from [BepInEx.Preloader 5.4.23.6]
  [Info   :   BepInEx] 1 patcher plugin loaded
  [Info   :   BepInEx] Patching [UnityEngine.CoreModule] with [BepInEx.Chainloader]
  [Message:   BepInEx] Preloader finished
  [Warning:  HarmonyX] AccessTools.Property: Could not find property for type UnityEngine.Application and name isBatchMode
  [Message:   BepInEx] Chainloader ready
  [Message:   BepInEx] Chainloader started
  [Info   :   BepInEx] 0 plugins to load
  [Message:   BepInEx] Chainloader startup complete
  [Info   : Unity Log] Version 1.2.122
  [Info   : Unity Log] Activating scene: Title Root
  [Info   : Unity Log] ApplyScreenResolution: 1600x900 windowed (native 3840x2160)
  ```
- **Observed quirks (worth remembering for QA):**
  - The single `HarmonyX` warning about `UnityEngine.Application.isBatchMode` is expected on Unity 2017.4 (that property was introduced in later Unity versions) and did not interfere with loading.
  - Even when `-screen-width 960 -screen-height 540` is passed, the game runs its own `ApplyScreenResolution: 1600x900 windowed`.
  - No separate `logs/unity.log` file was written; `BepInEx/LogOutput.log` captures the full Unity log output cleanly because `WriteUnityLog = true` is enabled.
- Teardown stopped only the two tracked PIDs (checked PID + `StartTime`); verified `0` stray `ObraDinn.exe` processes remained.
- Re-ran `tools/setup_instances.py --verify-source`: confirmed `<game dir>/ObraDinn.exe` SHA-256 matched and `<game dir>/ObraDinn_Data/boot.config` still contained `single-instance=`.

## Assembly Decompilation Summary

Decompiled from `<repo>/local/instances/base/ObraDinn_Data/Managed/` using `dnSpy.Console.exe --no-color --sdk-project` (exit code `0` for both assemblies) into `<repo>/local/decomp/` (gitignored).

| Assembly | Output Directory | `.cs` Files | Error Marker Hits | Notes |
| --- | --- | ---: | ---: | --- |
| `Assembly-CSharp.dll` (`1,035,264` B) | `local/decomp/Assembly-CSharp/` | `370` | `0` | `295` root game types + `71` `Rewired`, `2` `UnityEngine`, `1` `Consolation`, `1` `Properties` |
| `Assembly-CSharp-firstpass.dll` (`325,120` B) | `local/decomp/Assembly-CSharp-firstpass/` | `368` | `0` | Steamworks.NET bindings (`60` `Steam*` files, `367` root files + `1` `Properties`) |

Key top-level game systems identified in `Assembly-CSharp`:
- **Core / lifecycle / scenes:** `Game`, `Boot`, `TitleRoot`, `SceneRoot`, `SceneFinalizer`, `Version`, `SteamManager`, `OfficeLogic`, `Intro`, `Ferry`, `Credits`
- **Player & movement:** `Player`, `PlayerStart`, `CharacterMotorC`, `FPSInputControllerC`, `MouseLook`, `Hand`, `Lantern`, `Walkway*`
- **Logbook / Fates / Manifest:** `Book`, `BookContent`, `BookSpec`, `BookAnim`, `BookTransition`, `FateEditor`, `Manifest`, `Face`, `FaceChooser`, `FaceLib`, `Tally`, `Folio*`
- **Pocket Watch / Memories:** `WatchHand`, `WatchHost`, `WatchBox`, `NullWatchHost`, `MomentLogic`, `MomentPhotographer`, `Corpse`, `CorpseBox`, `Story`, `Quest*`
- **Save & settings:** `SaveData`, `SaveGuard`, `Settings`, `SettingsMenu`, `ProfilesMenu`, `Resolution`, `RInput`, `TeaEncryptor`
- **1-bit rendering & UI:** `OneBit`, `OneBitAssets`, `UiDitherHelper`, `RenderTarget`, `RenderTargetPool`, `Popup`, `Dialog`, `Lang`, `Door`, `OcclusionDoor`, `ExitPortal`

## `coop-anything` Verification Tool Checks

Executed with Python `3.12 -I` against the local `coop-anything` checkout:

| Tool | Command | Result | Exit Code |
| --- | --- | --- | ---: |
| `chaos` | `python3.12 -I <coop-anything>/tools/chaos/run_tests.py` | `Ran 20 tests in 46.460s` (`OK`), `12` mutants caught, `profiles_gen.h up to date`, `ALL OK (C++ cross-check skipped: cmake not found on PATH)` | `0` |
| `gameslot` | `python3.12 -I <coop-anything>/tools/gameslot/run_tests.py` | `18 checks, 13 twins, 0 failed`, `ALL OK` | `0` |

Note: `cmake` is not currently on `PATH`, so only the Python tests and header freshness check ran for `chaos` (the C# BepInEx mod will consume the chaos profiles directly via Python/UDP harness or C# port anyway).
