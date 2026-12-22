# QA & Playthrough Verification Report (`v0.1.0`)

This report summarizes the spoiler-free automated QA suite and live 2-agent playthrough verification for `obra-dinn-coop` `v0.1.0` (Unity `2017.4.37` x86 Mono, BepInEx `v5.4.23.6`, Harmony).

> **Spoiler policy:** All gameplay references use generic labels (`Memory #1–#5`, `Fate #1–#3`, `Prop #1/#2`, `starting deck`, `lower deck`, `logbook`, `pocket watch`, `native in-game character model`).

## 1. Automated QA Gate Results (`tools/run_qa.py --gate all`)

All **9/9** automated gates passed:

| Gate | Result | Duration | Key Verification Notes |
| --- | --- | --- | --- |
| `scorer_self_test` | PASS | 0.00s | Internal QA scoring/oracle sanity checks |
| `handshake_and_snapshot` | PASS | 5.81s | Host/Guest handshake, RTT ~16.5ms, canonical `stateHash` matched |
| `boarding_and_trunk_sync` | PASS | 26.55s | Initial boarding and Prop #1/#2 / tool unlock sync, `stateHash` matched |
| `movement_puppet_and_ping` | PASS | 0.31s | `puppetVisible H=True C=True`, `errH=0.000m, errC=0.000m`, 3D ping sync verified |
| `first_memory_coop` | PASS | 4.99s | Memory #1–#2 entry, in-memory sync, and return `stateHash` matched |
| `book_fates_and_lock_sync` | PASS | 0.33s | Shared logbook edits, Fate #1–#3 lock confirmation, and overwrite rejection verified |
| `late_join_and_reconnect` | PASS | 3.55s | Rejoin catch-up snapshot applied, `stateHash` matched |
| `chaos_bad_wifi` | PASS | 6.33s | ~150ms RTT, 3% packet loss UDP proxy; 229 packets seen / 29 dropped, full convergence |
| `mutation_twins` | PASS | 25.31s | Both `drop_book_sync` and `drop_memory_sync` mutants reliably caught (failed expected sync oracles) |

## 2. Live 2-Agent Isolated Playthrough

A full end-to-end 2-agent playthrough was executed against isolated hardlinked game instances:

- **Endpoints**: Host on `127.0.0.1:19001`, Guest on `127.0.0.1:19002`.
- **Coordination**: Strictly in-game quick chat and 3D clue pings.
- **Coverage**: All 5 playthrough phases (`A–E`) completed, including:
  - Starting deck exploration and shared tool/prop progression.
  - 5 synchronized memory investigations (`Memory #1–#5`), alternating Host-initiated and Guest-initiated entries/exits.
  - Concurrent logbook editing, shared bookmarks, and Fate #1–#3 confirmation lock.
  - Mid-session disconnect and mid-memory rejoin catch-up pulling the rejoining player back into the active scene.
- **Latency & Parity**: Steady-state RTT ~16–20ms with exact `stateHash` parity across all synced checkpoints.

## 3. Issues Found & Verified Fixes

| Issue | Root Cause | Verified Fix |
| --- | --- | --- |
| Auto-opened logbook stalling memory transitions | An open logbook UI blocked smooth scene handoff during memory enter/exit | Added `BookSync.ForceCloseBookAndResumePlay()` and invoked it before synchronized memory transitions |
| Transient chapter-reveal `stateHash` mismatch after Memory #4 | Chart reveal events were conflated with chapter reveal state during sync | Separated `RevealKindChart` (`3`) from `RevealKindChapter` (`2`) in `BookSync.cs` |
| Spoiler-prone raw IDs in logbook update toasts | Incoming/outgoing sync notifications displayed raw entry identifiers | Replaced with generic messages (`"Partner updated a logbook entry."` / `"Partner updated N logbook entries."`) on both Host and Guest |
| Guest memory spawn overlap (`dist=0`) | Guest warped onto the exact same coordinates as Host when entering a memory | Added safe `0.85m` lateral/back offset validated against walkway/raycast checks, plus `< 0.65m` close-range camera cull |
| Minor test bridge readback gaps | Test scripts needed prop enumeration and immediate post-warp coordinates | Added `world.listProps` and immediate post-warp `player.warpTo` readback |
| Investigator avatar visual fidelity | Initial placeholder puppet used stacked primitives | Replaced with reconstructed native 1,827-vert / 67-bone `OneBit/Human` character rig, procedural stride/breathing/head-look/crouch animations, cloned 410-vert native pocket watch prop, and open 2-page 1-bit ledger prop |

## 4. Runtime & Build Cleanliness

- **BepInEx logs**: `0` errors and `0` warnings emitted by `ObraDinnCoop`.
- **Target runtime**: Assembly references verified via `monodis --assemblyref` (`mscorlib 2.0.0.0`, no `.NET 4.x` system refs).
- **Release safety**: `CoopConfig.BridgePort` defaults to `0` (test bridge disabled unless `--coop-bridge-port=<port>` is explicitly passed).
- **Process hygiene**: `0` stray `ObraDinn.exe` processes left running after tests.
- **Source integrity**: Original game installation SHA-256 verified untouched via `tools/setup_instances.py --verify-source`.
