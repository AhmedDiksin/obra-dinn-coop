# 03 — Memento Mortem (Watch), Memories, Ship Progression & Steam

Empirically verified technical reference from `<decomp>/Assembly-CSharp/`, `<decomp>/Assembly-CSharp-firstpass/`, and read-only inspection of `<repo>/local/instances/base/ObraDinn_Data/` (`globalgamemanagers`, `resources.assets`, `level1`). All line numbers refer to the dnSpyEx decompilation under `<decomp>`.

---

## 1. Scenes, Lifecycle & World Root Architecture

### Build Scenes (`globalgamemanagers`, 57 total)

| Index | Scene Path | Purpose |
| ---: | --- | --- |
| `00` | `Assets/Scenes/Title.unity` | Title screen (`TitleRoot`, `ProfilesMenu`, `SettingsMenu`) |
| `01` | `Assets/Scenes/Ship.unity` | Exploring *Obra Dinn* (`Game.Mode.Exploring`, `MomentLogic` with `id = "d100-fina-m00-final"`) |
| `02` | `Assets/Scenes/Office.unity` | Post-ship insurance office (`Game.Mode.InOffice`, `OfficeLogic`) |
| `03` | `Assets/Scenes/Intro.unity` | New-game notice, dispatch letter & intro narration (`Intro`) |
| `04` | `Assets/Scenes/Pause.unity` | Loaded **additively** by `Game.Start()` (`Game.cs:104-107`) |
| `05` | `Assets/Scenes/Book.unity` | Loaded **additively** by `Game.Start()` (`Game.cs:100-103`) |
| `06` | `Assets/Scenes/Credits.unity` | End credits (`Credits`) |
| `07` | `Assets/Scenes/Tally.unity` | Departure tally & watch/book wrap-up (`Tally`, `TallyInsurance`) |
| `08`–`56` | `Assets/Moments/Scenes/d0XX-*.unity` | **49 separate memory diorama scenes** (`Game.Mode.InMoment`) |

### Singletons & Core Roots

- **`Game`** (`Game.cs:9-510`): singleton `Game.instance` (`Game.cs:36`), set in `Awake()` (`Game.cs:91`). Holds `mode` (`Exploring`, `InMoment`, `InOffice`, `Intro`; `Game.cs:488-498`), `playSceneRoot`, `dialog`, `activeSceneName`, and serialized `allSceneNames` (`Game.cs:485`).
  - `Start()` (`Game.cs:97-121`) loads `"Book"` and `"Pause"` with `LoadSceneMode.Additive` if not already loaded, and sets `dialog.useMenuClock = true` when `mode == Game.Mode.Exploring`.
  - `ActivateScene(Scene)` (`Game.cs:183-209`) toggles loaded scenes via each scene's root `SceneRoot.Activate(bool)` (`SceneRoot.cs:21-43`), updates `Game.instance.activeSceneName`, and calls `Monitor.BlackOut(2)`.
- **`SceneRoot`** (`SceneRoot.cs:5-91`): per-scene root controlling `awakeInactive`, `oneBit` (`OneBit`), `clockMode` (`Play` or `Menu`), and `inputMode` (`RInput.Mode`).
  - `Activate(true)` (`SceneRoot.cs:23-34`) logs `"Activating scene: " + base.name`, enables `OneBit`, sets `Clock.menu.running` / `Clock.play.running`, and assigns `RInput.mode`.
  - `SetOneBitEnabled(bool)` (`SceneRoot.cs:46-69`) ensures only the `ClockMode.Play` scene's `AudioListener` stays enabled when `Game.instance != null`.
- **`SceneFinalizer`** (`SceneFinalizer.cs:5-9`): editor/build marker holding only `public string hash;`.
- **`Boot`** (`Boot.cs:5-81`): `[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]` (`Boot.cs:8-9`) installs `CustomLogHandler` when `CommandLine.log` is set, logs version/command line, and logs `SystemInfo`.
- **`Clock`** (`Clock.cs:5-343`):
  - `Clock.play` (`Clock.cs:72-82`, `SystemCore`) controls **`Time.timeScale`** and **`Time.fixedDeltaTime`** (`Clock.cs:226-231`): setting `Clock.play.running = false` sets `Time.timeScale = 0f; Time.fixedDeltaTime = 0f;`.
  - `Clock.menu` (`Clock.cs:86-97`, `CustomCore`) advances from `Time.realtimeSinceStartup` via `PreUpdater` (`Clock.cs:296-317`).
- **`Monitor`** (`Monitor.cs:5-199`): frame-counted blackout via `Monitor.BlackOut(int numFrames)` (`Monitor.cs:18-22`) and `Monitor.blackingOut` (`Monitor.cs:9-15`).
- **`Player`** (`Player.cs:5-432`): singleton `Player.instance` (`Player.cs:399`). `Start()` (`Player.cs:170-191`) restores `SaveData.it.GetPlayerExploringSpot()` when `Game.isExploring`, otherwise calls `WarpToPlayerStart()`.

### Scene Transition Map (`LoadSceneMode.Single`)

Every non-additive transition calls `SceneManager.LoadScene(..., LoadSceneMode.Single)`:

| Method | Target Scene | Triggered By |
| --- | --- | --- |
| `Game.LoadIntro()` (`Game.cs:245-249`) | `"Intro"` | `TitleRoot.Update()` when save slot does not exist (`TitleRoot.cs:77-84`) |
| `Game.LoadStartingShip()` (`Game.cs:238-242`) | `"Ship"` | `Intro` after `"intro"` dialog finishes or `DebugMenu.WantSkip()` (`Intro.cs:49-52`, `68-75`) |
| `Game.LoadExploringScene()` (`Game.cs:224-235`) | `"Office"` if `era == 3`, else `"Ship"` | `MomentLogic` exit (`MomentLogic.cs:657`), `Tally` end (`Tally.cs:92`), `Game.LoadSave()` (`Game.cs:283`) |
| `Game.LoadMomentScene(string momentId)` (`Game.cs:212-215`) | `momentId` (`d0XX-*`) | `MomentLogic` enter/incept/pull (`MomentLogic.cs:178`, `478`, `525`), `OfficeLogic` (`OfficeLogic.cs:345`), `Game.LoadSave()` (`Game.cs:279`) |
| `Game.LoadTally()` (`Game.cs:266-270`) | `"Tally"` | `ShipEnder` after boatman departure dialog (`ShipEnder.cs:161-164`) |
| `Game.LoadCredits()` (`Game.cs:259-263`) | `"Credits"` | `OfficeLogic` after `"the-end"` dialog (`OfficeLogic.cs:424-427`), `TitleRoot` credits button (`TitleRoot.cs:146`) |
| `Game.LoadTitle()` (`Game.cs:252-256`) | `"Title"` | `SettingsMenu.onQuit` (`Game.cs:412-415`), `Credits` (`Credits.cs:93`, `138`), `QuestAtom.Action.Kind.QuitToTitle` (`QuestAtom.cs:261-264`) |

Note: `Game.IsValidScene(string sceneName)` (`Game.cs:311-315`) checks `SceneUtility.GetBuildIndexByScenePath("Assets/Moments/Scenes/" + sceneName + ".unity") >= 0`. `Game.IsInMoment(string momentId)` (`Game.cs:218-221`) checks `momentId.StartsWith("d0") && SceneManager.GetSceneByName(momentId).isLoaded`.

### Programmatic New Game / Continue from Title

1. Normal UI path (`TitleRoot.cs:66-86`, `178-194`; `ProfilesMenu.cs:113-122`, `181-185`):
   - `TitleRoot` waits for `wantLoadSaveId != null` and waits until `oceanAudioOneShot` and `musicAudioOneShot` finish their 2-second fade-out (`TitleRoot.cs:71`, `183-190`).
   - Then it sets `Settings.activeSaveId = wantLoadSaveId`, calls `SaveData.it.Reset()`, and calls `Game.LoadSave(id)` if `SaveData.CanLoad(id)` else `Game.LoadIntro()`.
   - Profile IDs are `"P1"`, `"P2"`, `"P3"` (`ProfilesMenu.cs:120`), stored at `Path.Combine(Application.persistentDataPath, "ObraDinnSave-" + id + ".txt")` (`SaveData.cs:695-704`).
2. Fast programmatic start (mod / QA harness):
   - **New Game (skipping Intro):** Set `Settings.activeSaveId = "P1"`, `SaveData.it.Reset()`, optionally set `SaveData.it.general.playerFemale`, and call `Game.LoadStartingShip()`.
   - **New Game (normal Intro):** Call `titleRoot.OnProfilesDone("P1")` (waits ~2s audio fade) or directly `Settings.activeSaveId = "P1"; SaveData.it.Reset(); Game.LoadIntro();`.
   - **Continue:** Call `Game.LoadSave("P1")` (`Game.cs:273-286`), which restores either `momentPlayerSpotId` (`Game.LoadMomentScene`) or the exploring scene (`Game.LoadExploringScene`).
   - Note on `Intro.cs`: `Intro.playerFemale` (`Intro.cs:10`, `108`) toggles on every `Start()` starting from `DateTime.Now.Second % 2 < 1`, so host and client will independently roll random gender unless synchronized.

### `OfficeLogic` & `Ferry`

- **`OfficeLogic`** (`OfficeLogic.cs:7-808`): `MonoBehaviour, WatchHost` on `Office.unity`. Drives the post-ship ending flow via `Stater<OfficeLogic.State>`: `Intro` (34.1s after `"office-intro"` dialog, `OfficeLogic.cs:126`, `735`) -> `ReceivingPackage` -> `Package` (sets `officePackageReady = true`) -> `OpeningPackage` -> `ReadingLetter` -> if `completedShipZoneCorrectly`: `PawClosed` -> `OpeningPaw` -> `PawOpen` -> `GettingWatch` -> `PawReady` (sets `officePawReady = true`, allows entering `d070-save-*` bargain memories via `WatchHost.StartEnterMoment`) -> `WaitingForVictory` / `Victory` (awards `Awards.Id.GoodEnding`) -> `WaitForCredits` -> `Game.LoadCredits()`. If unsolved, `ReadingLetter` transitions directly to `Failure` (awards `Awards.Id.BadEnding`) -> `WaitForCredits`.
- **`Ferry`** (`Ferry.cs:5-87`): rowboat in `Ship.unity`. In `Update()` (`Ferry.cs:34-60`) it moves its world transform by `baseMatrix * WaveMotion.GetFerryBase() * WaveMotion.GetFerryMatrix()`, drives `leanAnimator` floats `"BlendX"` / `"BlendY"`, and applies a `HeadMotion.Id.FromWaves` offset when the camera is inside its `BoxCollider` bounds (`Ferry.cs:53-59`).

---

## 2. First 10–15 Minutes Map (Verified Sequence & Progression Gates)

### Step-by-Step Gameplay Flow

1. **Title Screen (`Title.unity`, index `00`)**
   - `TitleRoot` shows main page (`"settings"`, `"begin"`, `"quit"`). Clicking `"button-begin"` opens `ProfilesMenu` (`TitleRoot.cs:138-142`). Choosing slot `"P1"`/`"P2"`/`"P3"` sets `wantLoadSaveId`, fades audio 2s, then calls `Game.LoadIntro()` (empty slot) or `Game.LoadSave(id)` (existing slot).
2. **Intro (`Intro.unity`, index `03`)**
   - `Stater<Intro.State>`: `Notice` (30s auto / button `17` after 1s) -> `Black` (2s / button `17`) -> `Dispatch` (30s / button `17` after 1s) -> `Dialog` (plays `"intro"`, gendered audio clip) -> `Game.LoadStartingShip()` (`Intro.cs:13-53`).
3. **Arrival on *Obra Dinn* (`Ship.unity`, index `01`, `era = 0`)**
   - Player spawns at `PlayerStart` (`Player.cs:182`) near the `Ferry` rowboat (`Ferry.cs`), `Boatpuller` (`ShipEnder.cs:185`), and `Ferry-Walkway`.
   - Note: `Book` cannot be opened (`Game.cs:152`) and `WatchHand` starts in `State.DontHave` (`WatchHand.cs:219-222`) until `SaveData.it.HaveInventory("watch")` is true (`SaveData.cs:221-224`).
   - Ship `WaveMotion` (`WaveMotion.cs:37-50`) keeps the ship mesh static and instead rotates/moves `Sky` and adjusts `WaveMotion.gravityDir`.
4. **Watch Box / Book & Pocket Watch Pickup (`WatchBox`, `WatchBox Phantom`, `quest-watch`)**
   - Verified objects in `level1`: `WatchBox`, `WatchBox Phantom`, `PropPickup` (drives `SaveData.it.GiveInventory(inventoryId)` when its animator reaches `takenAnimState`; `PropPickup.cs:21-45`), and `Quest` id `"quest-watch"` (`check-start`, `check-abort`, `too-heavy-1` / `watch-too-heavy-1`, `too-heavy-2` / `watch-too-heavy-2`, `too-heavy-2-abort`, `too-heavy-3` / `watch-too-heavy-3`, `too-heavy-3-go`).
   - `WatchBox.OnAnimEvent` (`WatchBox.cs:9-24`):
     - `"playsound open"` disables `proxityBlockerWalkwayPusher`.
     - `"tookbook"` calls `ShowBookNextFrame()` -> `Game.instance.RevealBook(false)` (`WatchBox.cs:36`).
     - `"nearend"` calls `Monitor.BlackOut(30)` and re-enables `proxityBlockerWalkwayPusher`.
   - When `SaveData.it.GiveInventory("manifest")` fires, `Game.OnInventoryReceived` calls `ShowBook()` (`Game.cs:397-403`).
   - When `SaveData.it.GiveInventory("watch")` fires, `WatchHand.OnInventoryReceived` transitions `WatchHand` to `State.JustPickedUp` (raises closed watch for 3s, then enters `State.Exploring`; `WatchHand.cs:240-248`, `423-429`).
5. **Captain's Cabin & Chapter X (*The End*) Chain**
   - In `level1`, the four Chapter X bodies exist as skeleton/corpse boxes: `corpsebox_captain` / `crew_skel_captain`, `corpsebox_topa` / `crew_skel_topa`, `corpsebox_seab` / `crew_skel_seab`, `corpsebox_mate1` / `crew_skel_mate1`.
   - **Order (verified in `Moments` CSV):**
     1. **`d090-fate-m03-captain` (`X.4`, `location_room_captain_inside`, die=`captain`, clear=`white`)**: Initial corpse in the Captain's quarters. Enter via slow watch charge (2.4s). On exit, `GhostReveal` reveals the trail to the next body(s). Note: **`pull` is empty** in `Moments` CSV for all Chapter X scenes (the `unlock` column lists `topa` / `mate1`, and `Story.cs:58` parses it into an unused parameter).
     2. **`d090-fate-m02-topa` (`X.3`, `location_room_captain_inside`, die=`topa`)** and **`d090-fate-m01-seab` (`X.2`, `location_room_captain_inside`, die=`seab`)**.
     3. **`d090-fate-m00-mate1` (`X.1`, `location_room_captain_outside`, die=`mate1`)**: **Key progression gate!** Verified in `level1` right beside `d090-fate-m00-mate1`: `grate` (`TagOpen`), `deck_c`, `deck_d`, and `watchbox-reachable` — visiting `d090-fate-m00-mate1` unlocks the `Phantom` grate/lower-deck access on the ship (`Phantom.Method.AfterMomentVisited`, `Phantom.cs:11-18`).
6. **Below-Deck Exploration & First Chained Corpse-Hunt Memories**
   - Ship deck gates found in `level1` (driven by `Phantom` / `Prop` + `Animator`):
     - `gate_a_door0`, `gate_a_door1`, `gate_ab_aft`, `gate_ab_fore`
     - `gate_b_door_fore`, `gate_b_door_mate1`, `gate_bc_aft`, `gate_bc_fore`
     - `gate_cd_aft`, `gate_cd_fore`, `door_lazarette`
   - First non-Chapter-X corpses & chains players reach below decks (`Moments` CSV):
     - **Chapter I (*Loose Cargo*):** `body_seag` -> `d000-stow-m00-seag` (`I.1`, Cargo Deck) -> **`pull`** `d000-stow-m01-stowaway` (`I.2`, `corpse=moved`, `skel=X`).
     - **Chapter II (*A Bitter Cold*):** `body_seac` -> `d010-cold-m00-seac` (`II.1`, Gun Deck) -> **`pull`** `d010-cold-m01-sea4` (`II.2`, Surgeon's Office) -> **`pull`** `d010-cold-m02-cow` (`II.3`, Orlop Deck, `skel=X`).
     - **Chapter III (*Murder*):** `body_pass2` -> `d020-shel-m00-pass2` (`III.1`, Cargo Deck) -> `d020-shel-m02-pass9` (`III.2`, Main Deck) -> `d020-shel-m03-top6` (`III.3`, Mate 1 Cabin / Main Deck).
   - **Ship Completion & Departure (`ShipEnder.cs:24-167`):**
     - Once every `Story.Zone.Ship` moment is visited, `SaveData.UpdateZoneCompletion(Story.Zone.Ship)` (`SaveData.cs:299-316`) sets stat `"zone-complete-ship" = 1`.
     - `ShipEnder` sets `SaveData.it.general.era = 1`, waits for any `RevealCompleteChapter` book animation, activates `liveRain` (`ShipEnder.cs:70`, `84`), plays thunder + boatman callout dialog, and lets the player leave at `ferryTrigger` by staring at `boatPullerGo` until `EnderClick` reaches `1f` (10s charge; `EnderClick.cs:68`, `105`), which sets `era = 2` and calls `Game.LoadTally()`.

### Complete `Moments` Table (49 scenes, verified from `resources.assets`)

| Scene ID | Part | Die | Pull (inside scene) | Corpse | Skel | Clear | Location |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `d000-stow-m00-seag` | I.1 | `seag` | — | — | | white | `location_deck_cargo` |
| `d000-stow-m01-stowaway` | I.2 | `-` | `d000-stow-m00-seag` | `moved` | `X` | white | `location_deck_cargo` |
| `d010-cold-m00-seac` | II.1 | `seac` | — | `moved` | | white | `location_deck_gun` |
| `d010-cold-m01-sea4` | II.2 | `sea4` | `d010-cold-m00-seac` | `moved` | | white | `location_room_surgeon` |
| `d010-cold-m02-cow` | II.3 | `-` | `d010-cold-m01-sea4` | — | `X` | black | `location_deck_orlop` |
| `d020-shel-m00-pass2` | III.1 | `pass2` | — | `moved` | | black | `location_deck_cargo` |
| `d020-shel-m02-pass9` | III.2 | `pass9` | `d020-shel-m00-pass2` | — | | white | `location_deck_main` |
| `d020-shel-m03-top6` | III.3 | `top6` | `d020-shel-m02-pass9` | `moved` | `X` | black | `location_room_mate1_window`, `location_deck_main` |
| `d030-laun-m00-top7` | IV.1 | `top7` | — | `inceptive` | | black | `location_sea_open` |
| `d030-laun-m01-seae` | IV.2 | `seae` | `d030-laun-m00-top7` | `inceptive` | | black | `location_sea_open` |
| `d030-laun-m02-stewm2` | IV.3 | `stewm2` | `d030-laun-m01-seae`, `d030-laun-m00-top7` | `inceptive` | | black | `location_sea_open` |
| `d030-laun-m03-pass6` | IV.4 | `pass6` | `d030-laun-m02-stewm2`, `d030-laun-m01-seae`, `d030-laun-m00-top7` | `moved` | | black | `location_sea_open` |
| `d030-laun-m04-pass7` | IV.5 | `pass7` | `d030-laun-m03-pass6` | `moved` | | black | `location_sea_open` |
| `d030-laun-m05-mate2` | IV.6 | `mate2` | `d030-laun-m04-pass7` | `moved` | | black | `location_sea_port` |
| `d040-merm-m00-pass8` | V.1 | `pass8, seaa` | `d030-laun-m05-mate2` | — | | white | `location_deck_main` |
| `d040-merm-m01-cook` | V.2 | `cook` | `d040-merm-m00-pass8` | — | | white | `location_deck_gun` |
| `d040-merm-m02-sea8` | V.3 | `sea8` | `d040-merm-m01-cook` | — | | black | `location_deck_orlop` |
| `d040-merm-m03-sea6` | V.4 | `sea6` | `d040-merm-m02-sea8` | — | `X` | black | `location_deck_cargo` |
| `d050-ride-m00-top1` | VI.1 | `top1` | — | — | | black | `location_rigging` |
| `d050-ride-m01-top9` | VI.2 | `top9` | `d050-ride-m00-top1` | — | | black | `location_deck_main` |
| `d050-ride-m02-carpmate` | VI.3 | `carpmate` | `d050-ride-m01-top9` | — | | black | `location_deck_gun` |
| `d050-ride-m03-surgeonmate` | VI.4 | `surgeonmate, top4` | `d050-ride-m02-carpmate` | — | | black | `location_deck_orlop` |
| `d050-ride-m04-mid3` | VI.5 | `mid3` | `d050-ride-m03-surgeonmate` | — | | black | `location_deck_orlop` |
| `d050-ride-m05-butcher` | VI.6 | `butcher` | `d050-ride-m04-mid3` | — | | black | `location_deck_orlop` |
| `d050-ride-m06-stewship` | VI.7 | `stewship` | `d050-ride-m05-butcher` | — | `X` | black | `location_deck_orlop_walk` |
| `d050-ride-m07-carp` | VI.8 | `carp` | — | `moved` | `X` | black | `location_deck_cargo` |
| `d060-krak-m00-sea3` | VII.1 | `sea3` | — | — | | black | `location_deck_main` |
| `d060-krak-m01-pass5` | VII.2 | `pass5` | `d060-krak-m00-sea3` | — | `X` | black | `location_deck_gun_bow` |
| `d060-krak-m02-sea7` | VII.3 | `sea7` | — | — | | black | `location_deck_gun` |
| `d060-krak-m03-gunner` | VII.4 | `gunner, seaf` | `d060-krak-m02-sea7` | — | | black | `location_deck_gun` |
| `d060-krak-m04-stewm3` | VII.5 | `stewm3` | `d060-krak-m03-gunner` | — | `X` | black | `location_deck_gun` |
| `d060-krak-m05-mid1` | VII.6 | `mid1` | — | — | | black | `location_deck_main` |
| `d060-krak-m06-top3` | VII.7 | `top3` | `d060-krak-m05-mid1` | — | | black | `location_deck_main` |
| `d060-krak-m07-pass1` | VII.8 | `pass1` | `d060-krak-m06-top3` | `moved` | `X` | white | `location_room_captain_inside`, `location_deck_main` |
| `d070-save-m00-stewcap` | VIII.1 | `stewcap` | — | `inceptive` | | black | `location_room_lazarette` |
| `d070-save-m01-mermaid3` | VIII.2 | `-` | `d070-save-m00-stewcap` | `inceptive` | | black | `location_room_lazarette` |
| `d070-save-m02-mermaid2` | VIII.3 | `-` | `d070-save-m01-mermaid3` | `inceptive` | | black | `location_room_lazarette` |
| `d070-save-m03-mate3` | VIII.4 | `mate3` | `d070-save-m02-mermaid2` | `inceptive` | | black | `location_room_lazarette` |
| `d070-save-m04-monkey` | VIII.5 | `-` | `d070-save-m03-mate3` | — | `X` | black | `location_room_lazarette` |
| `d080-esca-m00-bosun` | IX.1 | `bosun` | — | — | | black | `location_room_officermess` |
| `d080-esca-m01-stewm1` | IX.2 | `stewm1` | `d080-esca-m00-bosun` | — | | black | `location_deck_poop` |
| `d080-esca-m02-top2` | IX.3 | `top2` | `d080-esca-m01-stewm1` | — | | black | `location_deck_poop` |
| `d080-esca-m03-gunnermate` | IX.4 | `gunnermate` | `d080-esca-m02-top2` | — | | black | `location_deck_gun_aft` |
| `d080-esca-m04-mate4` | IX.5 | `mate4` | `d080-esca-m03-gunnermate` | — | | black | `location_deck_gun_aft` |
| `d080-esca-m05-mid2` | IX.6 | `mid2` | `d080-esca-m04-mate4` | — | `X` | black | `location_room_midshipmen` |
| `d090-fate-m00-mate1` | X.1 | `mate1` | — | — | `X` | white | `location_room_captain_outside` |
| `d090-fate-m01-seab` | X.2 | `seab` | — | — | `X` | white | `location_room_captain_inside` |
| `d090-fate-m02-topa` | X.3 | `topa` | — | — | `X` | white | `location_room_captain_inside` |
| `d090-fate-m03-captain` | X.4 | `captain` | — | — | `X` | white | `location_room_captain_inside` |

Note: `d070` has `Story.Zone.Office` (`Story.cs:124`); all other disasters belong to `Story.Zone.Ship` (`Story.cs:497`). Also note `d060-krak-m07-pass1` and `d090-fate-*` are `clear=white`; `Story.cs:61` adds the synthetic exploring moment `"d100-fina-m00-final"`.

---

## 3. Memento Mortem (Pocket Watch) & Memory Architecture

### Targeting & Watch Activation

1. **`CorpseBox`** (`CorpseBox.cs:6-115`): attaches to each corpse with `visitMomentId`, `localBounds`, `inceptive`, `focusGo`, `focusBurstPos`, `vaporMesh`, `corpseGos`, `corpseMaterials`.
   - `Awake()` (`CorpseBox.cs:54-64`) caches `alreadyUnlocked_` and `alreadyVisited_` from `SaveData.it.momentRo[this.visitMomentId]` (never re-read after `Awake()`!).
   - `canVisit` = `(alreadyVisited_ || inceptive) && alreadyUnlocked_` (`CorpseBox.cs:45-51`).
2. **`CorpseBoxFinder`** (`CorpseBoxFinder.cs:7-162`): raycasts from `playerCamera` up to `kReachDistMax = 1.9f` (`kReachDistMin = 0.5f`), checks `worldBounds` + `localBounds` + viewport rect + `Physics.SphereCastNonAlloc` ignoring `Player` and `Glass` layers (`CorpseBoxFinder.cs:21`, `83`). Filters: `All`, `OnlyUnlocked`, `OnlyLocked`, `OnlyCanVisit`.
3. **`WatchHand`** (`WatchHand.cs:7-745`): `Stater<WatchHand.State>` with states `DontHave`, `JustPickedUp`, `Exploring`, `ExploringChargingFast`, `ExploringChargingSlow`, `InMoment`, `InMomentCanHunt`, `InMomentIncepting`, `InHunt`, `InHuntPulling` (`WatchHand.cs:636-658`).
   - In `State.Exploring` (`WatchHand.cs:249-304`): raises watch closed if unvisited or open/shaking if visited (`GetMomentHasLockedPullableCorpseInside`, `WatchHand.cs:268`). Pressing button `4` enters `ExploringChargingFast` (if visited) or `ExploringChargingSlow` (if unvisited; waits for `"event-opened"` anim event, can cancel with button `4` before completion; `WatchHand.cs:314-339`).
   - Cooldown after returning from a memory: if `SaveData.it.generalRo.justFinishedMoment` (`playTime <= lastVisitedMomentExitPlayTime + 0.1f`, `SaveData.cs:1294-1300`), `WatchHand` starts open and blocks activation for `2f` seconds (`WatchHand.cs:205-211`, `280`).
4. **`Curtain` & `WatchHost`** (`Curtain.cs:5-209`, `WatchHost.cs:4-32`, `NullWatchHost.cs:5-71`):
   - `WatchHost` is implemented by `MomentLogic` and `OfficeLogic` (and stubbed by `NullWatchHost`).
   - Slow entry duration is `2.4f` (`MomentLogic.cs:159`, `OfficeLogic.cs:315`), playing `chargingAudioClip` and interpolating `forwardCurtainStaterProp` to `1f` before `EnterMomentCommit`. Fast entry skips the curtain charge (`0f`) and calls `Monitor.BlackOut(1)` + `exploringSoundEnviron.FadeOut(0.5f)`.
   - `EnterMomentCommit` waits `stateTime > 0.1f && curtain.exploringSoundEnviron.fadedOut` then calls `Game.LoadMomentScene(this.enterMomentId)` (`MomentLogic.cs:176-179`).

### Inside-Memory `MomentLogic` State Machine (`isFinal == false`)

| State | Behavior & Exact Transitions (`MomentLogic.cs:190-674`) |
| --- | --- |
| `InMomentBoot` | Immediate transition to `ChapterTitles`. |
| `ChapterTitles` | Sets `lastVisitedMomentId = this.id`. Sets `exitPortal.mode`: `ClosedInvisible` if `wantHunt`, `Open` if `haveVisitedMoment`, else `Closed`. If resuming `momentPlayerSpotId == this.id`: jumps to `Wander` (if `revealedPageInBook`) or `StartMusic`. First visit skips straight to `Dialog`. Revisit plays `"chapter-title"` dialog. |
| `Dialog` | Plays `dialogId` with `dialogAudioClip` (audio-only flashback/dialogue phase; player input disabled via `Player.instance.DisableInputForOneFrame()`). Can skip with button `4` only if `haveVisitedMoment \|\| haveSeenMomentDialog` (`#dia-<id> > 0`). |
| `StartMusic` | Calls `dialog.SwitchToAudioOnly()`, waits until `!Monitor.blackingOut`, starts `musicAudioOneShot` (`AudioPauseEcho` attached). |
| `Music` | **Auto-saves** on enter (`Game.SaveActive`). Player can walk freely, inspect faces, open Book (`Game.AllowBookForOneFrame()`). Records `momentPlayerSpot` every frame. Transitions to `Wander` (revisit) or `PrepRevealingBookPages` (first visit) when `musicAudioOneShot.time > musicAudioClip.length - musicOutroll - 7f` (or `Impatient.WantSkip("moment")` konami code, `Impatient.cs:63`), OR to `ExitMomentDoor` if `exitPortal.outsideT > 0f`. |
| `PrepRevealingBookPages` | **7-second forced transition** (`SetDurations(7f, 0f)`), blocks pause menu, fades strider & reverse curtain, blacks out, jumps to `RevealingBookPages` when music ends or `time > length - 2f`. |
| `RevealingBookPages` | Calls `AddVisitCountToSaveData()` (`visitCount++` & `UpdateZoneCompletion`), then `Game.instance.RevealNewBookPages(this.id)` (which opens the additive `Book` scene and calls `Book.RevealNewPages`; `Book.cs:1191-1265`). |
| `InBookAfterReveal` | Waits for `Book.active == null`. If `wantHunt`, goes to `Wander` (solo-watch spotlight for 2s); else goes to `OpeningExitPortal` (3s blackout, opens `exitPortal` at `1s` with `PlayOpenAudio()`). |
| `Wander` | Loops `wanderNormalAudioClip` or `wanderCorpseAudioClip`. Player inspects faces, opens Book, or walks through `exitPortal` (`outsideT > 0f` -> `ExitMomentDoor`). Stores `momentPlayerSpot` every frame. |
| `InHunt` | Triggered from `WatchHand` (`InMomentCanHunt`, button `4` on shaking closed watch). Stops dialog/music/wander audio, enables `oneBit.linedSettings.nether = true`, hides `exitPortal` & all `CorpseBox`es except `pullableCorpseBox`, pulses nether ring every `3f` seconds. |
| `PullCorpse` | Plays `pullCorpseAudioClip`, launches `pullCorpseBox.vaporMesh`, disables movement. At **`3f`s**: sets `SaveData.it.moment[visitMomentId].unlocked = true`; if `inceptive`, transitions to `PullCorpseLoadInceptive` -> `Game.LoadMomentScene(visitMomentId)`, else `ReturnToExploring`. |
| `ExitMomentIncept` | Triggered by `WatchHand.InMomentIncepting` on a `CorpseBox` with `canVisit == true` (`inceptive` or already visited & unlocked). Runs `1s` curtain + `2s` nether burst, then calls `Game.LoadMomentScene(visitMomentId)`. |
| `ExitMomentDoor` / `ReturnToExploring` | `1s` reverse curtain & fade-out, then waits for `chargingAudioDone` and `musicAudioOneShot.done`. Sets `lastVisitedMomentExitPlayTime = playTime`, increments `visitCount` if not yet added, clears `momentPlayerSpot`, calls `Game.SaveActive()`, and calls `Game.LoadExploringScene()`. |

Note: `MomentLogic.pullableCorpseBox` is cleared to `null` on `Start()` if `alreadyUnlocked || alreadyVisited` (`MomentLogic.cs:193-196`).

### Face Inspection (`Zoomer` & `Examiner`)

- **`Zoomer`** (`Zoomer.cs:7-159`): active only when `Player.instance.exploringNormally && RInput.GetButton(53)` (hold zoom). Smoothly damps FOV to `40f` and checks up to 3 expensive raycasted `Face` components per frame (`Face.cs:41-93`, max dist `4f` or `6f` if `far`).
- **`Examiner`** (`Examiner.cs:6-240`): local-only overlay camera/canvas that shows the crew sketch zoomed on the face (`Book.bootRequest.examiningFaceId = curFace.crewId`, `Examiner.cs:58`), with blur determined by `BookContent.GetClueStatus(crewId) == NotYet` (`Examiner.cs:60`). Zero network mutation—purely local UI unless synced as a co-op clue ping!

### Exit Portal & Spirit-Trail (`GhostReveal`)

- **`ExitPortal`** (`ExitPortal.cs:6-85`): `outsideT` computes `Util.LerpScale(localPlayerEyePos.x, -0.1f, -2f, 0f, 1f)` only when `openGo.activeSelf` (`ExitPortal.cs:34-45`). Walking out past `x < -0.1f` immediately triggers `ExitMomentDoor` (`MomentLogic.cs:321`, `371`).
- **`GhostReveal`** (`GhostReveal.cs:6-311`): runs on `Ship.unity` `Start()` if `pathsRoot.transform.Find(SaveData.it.general.lastVisitedMomentId)` exists and `!momentRo[lastVisitedMomentId].revealedGhosts` (`GhostReveal.cs:27-37`).
  - Finds each `Corpse` named `"body_" + stop.crewId`, builds a `VaporMesh`, and **hides** non-`inceptiveHost` corpses (`corpse.gameObject.SetActive(false)`, `GhostReveal.cs:50-53`).
  - `WaitingToLaunchTrail`: locks player movement, forces watch up, plays pulse audio every `2f`s (except muted for `d040-merm-m00-pass8` before `revealedDisappearancesInBook`; `GhostReveal.cs:187`), waits for button `4` after `1f`s.
  - `TrailInFlight`: `VaporTrail` advances **only while `Player.CanSee(trailHead)`** (except first `5f`m of `"butcher"` path; `VaporTrail.cs:43-49`, `129-140`). When each `VaporMesh` finishes covering its body, `corpse.gameObject.SetActive(true)`. On exit, sets `revealedGhosts = true` and calls `Game.SaveActive()`.

### Co-op Design Analysis & Edge Cases

Because every memory is a **standalone `LoadSceneMode.Single` Unity scene**, Host and Client **CAN both occupy the exact same memory diorama simultaneously**, see each other's puppets and clue pings, and inspect faces independently — **IF** the co-op layer coordinates scene transitions explicitly. Key findings & pitfalls:

1. **Coordinate frames match 1:1:** On `Ship.unity`, `WaveMotion` moves `Sky` instead of the ship (`WaveMotion.cs:44-46`), so all ship positions are static world coordinates. Only `Ferry` moves in world space (`Ferry.cs:36-38`). Inside memories, there is no ship wave displacement on geometry. Note that `Player.Start()` spawns at `PlayerStart` inside memories (`Player.cs:188`), so both players start near the same spot (disable player-to-player collision!).
2. **`Clock.play.running = false` sets `Time.timeScale = 0f`:** Opening the Book, opening Pause, **or** triggering an Exploring `Dialog` (because `dialog.useMenuClock == true`, `Game.cs:108-111`, `Dialog.cs:90-94`) freezes `Time.timeScale` locally!
   - **Rule:** Never drive networking on `Update()` + `Time.deltaTime` or `Clock.play`. Pump networking on unscaled time (`Time.realtimeSinceStartup` / `Clock.menu` / `PreUpdater`).
   - Decide whether Book/Pause keeps `Time.timeScale = 1f` for the other player or is intentionally local-input-only (recommended: override `Clock.play.running` or decouple `Player.enableInput` when connected).
3. **Forced memory transitions & `ExitPortal`:**
   - Walking through `ExitPortal` immediately pulls *only* the local player into `ExitMomentDoor` -> `Game.LoadExploringScene()`. For synchronized co-op ("party follows host" / shared memory room): intercept `ExitMomentDoor`, `EnterMomentCommit`, `PullCorpse` (`3f`s completion), and `ExitMomentIncept` so either Host authority broadcasts `LoadScene(sceneId)` or a soft ready-check/teleport brings the partner along cleanly.
   - `PrepRevealingBookPages` forces the Book open after music ends (`MomentLogic.cs:310-320`, `527-554`). Both players need to advance through `RevealingBookPages` without hanging if one player already had Book/Pause open (check `Book.active != null && Game.instance.activeSceneName == "Book"`).
4. **Guest triggers a corpse:** If Client triggers `WatchHand` on a corpse, Client sends `REQ_ENTER_MOMENT(momentId, fast)` to Host; Host validates (`SaveData` / not mid-transition / `Game.IsValidScene`), broadcasts `CMD_ENTER_MOMENT(momentId, fast)` to both peers.
5. **Partner mid-fade / blackout:** Guard transition commands behind a sequence counter (`transitionEpoch`) and wait until `SceneManager.GetActiveScene().name == targetScene` and `Monitor.blackingOut == false` before releasing `Player` input or sending `READY`.
6. **Late join while Host is in a memory:** On connect, Host sends full snapshot (`era`, `activeScene` = `d0XX-*` or `"Ship"`, `momentState`, `inventory`, `moments`, `disasters`, `faces`, `stats`). Client sets `SaveData`, calls `Game.LoadMomentScene(hostMomentId)`, and spawns at Host's spot (or `PlayerStart`). **Edge case:** if Host already entered `InHunt` or `PullCorpse`, `CorpseBox.Awake()` only reads `SaveData.it.momentRo[id]` once—apply `SaveData` **before** loading the scene!
7. **`GhostReveal` on Ship return:** `GhostReveal.Init()` hides unrevealed corpses (`SetActive(false)`), locks movement, and gates `VaporTrail` progression on `Player.CanSee()` (`VaporTrail.cs:131`). In co-op, either (a) sync `GhostReveal` start/launch and `revealedGhosts = true` so both peers reveal together (allowing `anyPlayerCanSee`), or (b) have Host drive the reveal and apply `revealedGhosts = true` + `corpse.SetActive(true)` to the guest once done.

---

## 4. World & Ship Progression State Store

### Persisted State in `SaveData.Data` (`SaveData.cs:829-1454`)

This is the **complete** persisted world state serialized in `ObraDinnSave-P*.txt` (TEA-encrypted XML inside `SaveData.Container`, `SaveData.cs:1521-1567`):

1. **`GeneralData`** (`SaveData.cs:1119-1311`):
   - `gameVersion` (`string`)
   - `era` (`int`): `0` = `kEraShipSomeUnvisited`, `1` = `kEraShipAllVisited`, `2` = `kEraTally`, `3` = `kEraOffice` (`SaveData.cs:776-785`)
   - `playTime` (`float`), `lastVisitedMomentExitPlayTime` (`float`), `lastVisitedMomentId` (`string`)
   - `exploringPlayerSpotValid` (`bool`), `exploringPlayerSpotFootPos` (`Vector3`), `exploringPlayerSpotLook` (`Quaternion`)
   - `momentPlayerSpotId` (`string`), `momentPlayerSpotFootPos` (`Vector3`), `momentPlayerSpotLook` (`Quaternion`)
   - `bookPageId` (`string`), `bookVisitedLastPage` (`bool`), `bookBookmarkedCrewId` (`string`)
   - `officePawReady`, `officePackageReady`, `officeHaveRevealedBook`, `officeEndedOnce` (`bool`)
   - Tutorial flags (`helpedZoom`, `helpedZoomBook`, `helpedWatchBook`, `helpedStartHunt`, `helpedBookUsage`, `helpedBookFaceBlur`, `helpedBookFaceClear`, `helpedBookFatesCheck`, `helpedBookDifficulty`, `helpedBookBookmarks`)
   - `playerFemale` (`bool`)
2. **`inventory`** (`List<string>`, `SaveData.cs:1441`): verified item IDs include `"watch"` (`SaveData.cs:223`) and `"manifest"` (`Game.cs:399`).
3. **`moments`** (`List<MomentData>`, `SaveData.cs:831-909`, 49 real moments):
   - `id` (`string`), `visitCount` (`int`, `visited` is `visitCount != 0`), `unlocked` (`bool`), `revealedGhosts` (`bool`), `revealedPageInBook` (`bool`).
4. **`disasters`** (`List<DisasterData>`, `SaveData.cs:941-972`, 10 chapters `d000`..`d090`):
   - `id` (`string`), `revealedChartInBook` (`bool`), `revealedDisappearancesInBook` (`bool`).
5. **`faces`** (`List<FaceData>`, `SaveData.cs:992-1056`, 60 crew):
   - `id` (`string`), `nameId` (`string`, default `"unknown"`), `fateId` (`string`, default `"unknown"`), `markedCorrect` (`bool`), `clueWarning` (`int`).
6. **`stats`** (`List<StatData>`, `SaveData.cs:1088-1116`, arbitrary `string id` -> `int val`):
   - Includes `Quest` running bitmasks (`quest.id` -> `runningBits`, e.g., `"quest-watch"`, `"quest-demoend"`; `Quest.cs:39`, `66`), `Phantom.externalStatId` (`"watchbox-reachable"`, etc.; `Phantom.cs:29`, `57`), dialog seen counters (`"#dia-" + dialogId`; `Dialog.cs:96`), `"zone-complete-ship"`, `"zone-complete-office"` (`SaveData.cs:315`), and `"demo-end"` (`MomentLogic.cs:719`).
   - Virtual `GetStat` prefixes (computed, not stored): `"#mom-visitCount-"`, `"#mom-unlocked-"`, `"#inv-"` (`SaveData.cs:447-461`).

### Non-Persisted / Scene-Local Mutable World State

| System | Class | Mutated State | Sync Strategy |
| --- | --- | --- | --- |
| Physical doors / drawers / watch box | `Prop` (`Prop.cs:6-231`) + `Animator` | `used` (`bool`), `animator.GetBool(useInfo.boolParameterName)`, state name | Broadcast `PropUse(objectPath, boolVal)` when `Propmaster.StartSequence` fires (`PropStartup` sets initial state on scene load). |
| Occlusion portals | `OcclusionDoor` (`OcclusionDoor.cs:5-38`) | Derived from `Animator` tag `openInTag` | Automatically follows synced `Animator` state. |
| Deck gates & progressive ship geometry | `Phantom` (`Phantom.cs:5-91`) | Child `"before"`/`"closed"` vs `"after"`/`"open"` active state; `externalStatId` | Derived from `SaveData.momentRo` + `stats`; call `Phantom.Force(bool)` live when a moment/stat updates on Ship. |
| Lanterns | `Lantern` / `LanternPhantom` (`Lantern.cs`, `LanternPhantom.cs`) | `on` (`bool`, derived from `turnOnAfterMomentIds` visited) | Derived from `SaveData.momentRo`. |
| Visibility partitions | `VisHiderPartition` (`VisHiderPartition.cs:6-54`) | `requiredMomentHasBeenVisited` (`bool`, from `afterMomentId`) | Derived from `SaveData.momentRo`; refresh via `CheckMomentVisited()`. |
| Rain / storm / boatman | `ShipEnder` (`ShipEnder.cs:5-247`), `LiveRain` (`LiveRain.cs:6-160`) | Derived from `era` and `"zone-complete-ship"` (`liveRain.gameObject.SetActive(true)`) | Derived from `SaveData`; drop positions are purely local visual noise. |
| Steam achievements | `Awards` (`Awards.cs:7-210`) | 16 achievements (`Awards.Id` `Any6`..`GoodEnding`) | Fire on both peers when milestone hits (`Awards.Give`). |

### Deterministic Snapshot & Hash Schema

For `world` / `memories` / `corpses` snapshot hashing (excluding **local** fields `playTime`, `lastVisitedMomentExitPlayTime`, `exploringPlayerSpot*`, `momentPlayerSpot*`, `bookPageId`, `bookBookmarkedCrewId`, `playerFemale`, `helped*`, and `#dia-*` stats):

- **`world`:** `{ era: int, inventory: sorted string[], officeFlags: uint8 (pawReady|packageReady|haveRevealedBook|endedOnce), stats: sorted (id, val)[] excluding "#dia-*" }`
- **`memories`:** ordered array over `Story.it.IterateAllMomentIds(false)` (49 entries, fixed index `0..48`):
  - Per-moment bitmask: `bit0 = visited (visitCount > 0)`, `bit1 = unlocked`, `bit2 = revealedGhosts`, `bit3 = revealedPageInBook` (plus optional `visitCount` if needed).
  - Per-disaster bitmask (10 chapters `d000`..`d090`): `bit0 = revealedChartInBook`, `bit1 = revealedDisappearancesInBook`.
- **`corpses`:** subset/projection of `memories` bits (`unlocked`, `revealedGhosts`) + current `activeScene` (`"Ship"` / `"Office"` / `d0XX-*`) + active `GhostReveal` state (`idle` / `waiting` / `inFlight` / `done`) + sorted list of non-default `Prop` animator bool states on `Ship`.

---

## 5. `SteamManager` & `Steamworks.NET` Usage

### Calls in `Assembly-CSharp`

Steam is referenced in **only two files** across the entire game (`SteamManager.cs` and `Awards.cs`):

- **`SteamManager`** (`SteamManager.cs:8-138`):
  - `Awake()`: `DontDestroyOnLoad`, `Packsize.Test()`, `DllCheck.Test()`, `SteamAPI.RestartAppIfNecessary((AppId_t)653530U)` (catches `DllNotFoundException`), `this.m_bInitialized = SteamAPI.Init()`.
  - `OnEnable()`: sets `SteamClient.SetWarningMessageHook(...)`.
  - `Update()`: calls `SteamAPI.RunCallbacks()`.
  - `OnDestroy()`: calls `SteamAPI.Shutdown()`.
- **`Awards`** (`Awards.cs:7-210`):
  - `SteamUserStats.SetAchievement(steamName)` + `SteamUserStats.StoreStats()` (`Awards.cs:23-24`).
  - `SteamUserStats.GetAchievement(steamName, out flag)` (`Awards.cs:35`).
  - `SteamUserStats.RequestCurrentStats()` (`Awards.cs:135`).
  - `SteamUserStats.ClearAchievement(steamName)` + `SteamUserStats.StoreStats()` (`Awards.cs:155`, `167`).
- Zero overlay, lobby, matchmaking, cloud, workshop, or networking calls exist in vanilla `Assembly-CSharp`.

### Dual-Instance Goldberg Safety & Networking API (`Assembly-CSharp-firstpass`)

- **Steamworks.NET version:** `12.0.0`, **Steamworks SDK:** `1.42`, expected Valve `steam_api.dll` size `227616` bytes (`Version.cs:9-18`).
- **Emulator confirmed:** `<repo>/local/instances/base/ObraDinn_Data/Plugins/steam_api.dll` is `1,483,776` bytes and contains both `goldberg` and `steam_settings`.
  - **Expected warning:** `DllCheck.Test()` (`SteamManager.cs:58-61`) compares against `227616` bytes and logs an error under Goldberg; this is non-fatal and `SteamAPI.Init()` proceeds.
- **Private per-slot isolation verified:**
  - `host`: `account_name.txt = ObraHost`, `user_steam_id.txt = 76561198000000001`, `listen_port.txt = 47584`, `language.txt = english`.
  - `client`: `account_name.txt = ObraGuest`, `user_steam_id.txt = 76561198000000002`, `listen_port.txt = 47585`, `language.txt = english`.
  - Dual local instances have distinct SteamIDs and listen ports, so Goldberg LAN/P2P runs safely side-by-side.
- **Available networking interface:**
  - **`ISteamNetworkingMessages`:** **NOT present** (added in newer SDKs).
  - **`ISteamNetworkingSockets` / `SteamNetworkingSockets`:** **NOT present**.
  - **Legacy `SteamNetworking` (`ISteamNetworking`) IS present** (`SteamNetworking.cs:6-162`): exposes `SendP2PPacket`, `IsP2PPacketAvailable`, `ReadP2PPacket`, `AcceptP2PSessionWithUser`, `CloseP2PSessionWithUser`, `GetP2PSessionState`, and `SNetListenSocket_t` / `SNetSocket_t` APIs, plus `SteamMatchmaking` (`ELobbyType`, `LobbyCreated_t`, `LobbyEnter_t`, etc.) if Steam lobbies are desired later.
  - Recommendation: Keep **UDP loopback / LAN transport** as the primary deterministic transport (already proven for dual-instance QA & chaos testing), with an optional `ISteamNetworking` P2P adapter for online play later.

---

## 6. Harmony Hook Candidates

| Target `Type.Method(args)` | Patch | Co-op Intent | Gotchas |
| --- | --- | --- | --- |
| `Game.LoadMomentScene(string momentId)` (`Game.cs:212`) | Prefix | Host-authoritative gate: broadcast `CMD_LOAD_SCENE(momentId)` and synchronize peer entry; prevent solo desync. | Called from `MomentLogic`, `OfficeLogic`, and `Game.LoadSave`. Guard re-entrancy when applying remote command. |
| `Game.LoadExploringScene()` (`Game.cs:224`) | Prefix | Coordinate return to `"Ship"` / `"Office"` when exiting a memory or finishing `Tally`. | Checks `SaveData.it.general.era == 3`. Ensure `era` is synced before calling. |
| `Game.ActivateScene(Scene scene)` (`Game.cs:183`) | Prefix/Postfix | Track local `Book`/`Pause` open state without freezing the partner's world. | `SceneRoot.Activate` sets `Clock.play.running = false` (`Time.timeScale = 0f`)! |
| `Clock.SystemCore.running` (setter, `Clock.cs:226`) | Prefix | Optionally keep `Time.timeScale = 1f` when Book/Pause/Dialog opens during co-op session. | Verify `Player.enableInput` (`Player.cs:28`) and `Game.Update()` (`Game.cs:152`) still respect local overlay state. |
| `MomentLogic.StartEnterMoment(string, bool)` (`MomentLogic.cs:715`) | Prefix | Intercept watch-triggered memory entry; Guest sends request to Host. | On `isFinal`, checks `Game.IsValidScene` and starts `2.4f`s slow charge (`EnterMomentStartSlow`). |
| `MomentLogic.StartHunt()` (`MomentLogic.cs:728`) | Prefix/Postfix | Broadcast Corpse-Hunt phase so both peers enter `InHunt` with nether ring & hidden non-target `CorpseBox`es. | `InHunt` disables `exitPortal` and hides other `CorpseBox`es (`MomentLogic.cs:411-418`). |
| `MomentLogic.StartPullCorpse(CorpseBox)` (`MomentLogic.cs:734`) | Prefix/Postfix | Sync corpse pull VFX (`VaporMesh`) and the `3f`s `unlocked = true` milestone. | `PullCorpse` auto-loads inceptive scene if `corpseBox.inceptive` (`MomentLogic.cs:464-466`). |
| `MomentLogic.StartInception(CorpseBox)` (`MomentLogic.cs:741`) | Prefix | Coordinate inception jump from inside one memory to another. | `ExitMomentIncept` runs `1s` curtain + `2s` burst then calls `LoadMomentScene`. |
| `MomentLogic.AddVisitCountToSaveData()` (`MomentLogic.cs:757`) | Postfix | Replicate `visitCount++`, `UpdateZoneCompletion`, and resulting `world`/`memories` delta. | Guarded by `haveAddedVisitCountToSaveData` per scene instance. |
| `GhostReveal.CreateStater()` / `Init()` (`GhostReveal.cs:25`, `120`) | Postfix | Sync spirit-trail reveal launch, `revealedGhosts = true`, and corpse visibility. | `VaporTrail.Update` checks `Player.CanSee()` (`VaporTrail.cs:131`); patch or broadcast completion so guest isn't stuck. |
| `Propmaster.StartSequence(Prop)` (`Propmaster.cs:113`) | Postfix | Broadcast interactive doors, drawers, grates, and watch-box animation toggles. | Identify `Prop` by deterministic hierarchy path (`Util.GetObjectPath`). Ignore remote echo. |
| `PropPickup.ApplyTaken()` (`PropPickup.cs:30`) | Postfix | Replicate `"watch"` / `"manifest"` acquisition immediately. | Triggers `SaveData.it.onInventoryReceived`, which opens Book for `"manifest"` (`Game.cs:399`). |
| `SaveData.GiveInventory(string)` (`SaveData.cs:227`) | Postfix | Sync inventory grants (`"watch"`, `"manifest"`). | Invokes `onInventoryReceived`; suppress duplicate dialog/book popup on remote replay if needed. |
| `SaveData.SetStat(string, int)` (`SaveData.cs:467`) | Postfix | Sync `Quest` bitmasks, `Phantom.externalStatId`, `"zone-complete-ship"`. | Filter out local-only `"#dia-*"` stats unless intentionally shared. |
| `Phantom.Force(bool)` (`Phantom.cs:41`) | Postfix | Apply live deck-gate / ship-geometry swaps when progression updates. | Calls `SaveData.it.SetStat(externalStatId, ...)` when `externalStatId` is non-empty (guard echo!). |
| `ShipEnder.Start()` / `Update()` (`ShipEnder.cs:18`, `170`) | Postfix | Coordinate storm transition (`era = 1`, `liveRain`) and boatman departure (`era = 2`, `Game.LoadTally()`). | Departure uses `EnderClick` 10s gaze charge (`EnderClick.cs:68`). |
| `Examiner.UpdateForCurFace()` / `Start()` (`Examiner.cs:19`, `110`) | Postfix | Optional co-op clue ping when inspecting a crew `Face` (`curFace.crewId`). | Purely local UI otherwise; `Book.bootRequest.examiningFaceId` is local. |
| `TitleRoot.OnProfilesDone(string)` (`TitleRoot.cs:178`) | Prefix | Hook/automate profile selection for quick co-op join & QA harness. | Normal flow waits for 2s audio fade-out (`TitleRoot.cs:71`). |
| `Awards.Give(Awards.Id)` (`Awards.cs:10`) | Prefix | Optional relay so both players unlock milestone achievements together. | Safe no-op if `!SteamManager.Initialized`. |
