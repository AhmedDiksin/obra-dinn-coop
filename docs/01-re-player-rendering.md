# 01 — Player, Input, Camera, Interactions, Rendering & 1-Bit Pipeline

Verified reverse-engineering reference from `<decomp>/Assembly-CSharp/` (`Assembly-CSharp.dll`, game version `1.2.122`, Unity `2017.4.37`). All paths below are relative to `<decomp>/Assembly-CSharp/`. No raw decompiled dumps are reproduced; every class, member, and line number was checked directly in source.

> **Legend:** `L##` = line number in the cited `.cs` file.

---

## 1. Player Controller & Transform

### Key Surprise: 2D Physics (`WalkwayMotor`), Not `CharacterMotorC`
`CharacterMotorC.cs` and `FPSInputControllerC.cs` exist in the assembly as **unused legacy scripts**. The real player controller referenced by `Player.motor` (`Player.cs:362`) is `WalkwayMotor`, which wraps a 2D `Rigidbody2D` (`WalkwayPhysical`) living on the `"Walkway"` physics layer (`WalkwayPhysical.cs:72-80`).

- **Coordinate convention:** XZ is the horizontal ground plane, Y is vertical up (`Extensions.cs:111-114` `ToVector3XZ`, `Extensions.cs:141-144` `ToVector2XZ`).
- `WalkwayPhysical.LateUpdate()` (`WalkwayPhysical.cs:242-274`) samples the active `Walkway` floor height, resolves any `WalkwayPortal` transition, and overwrites `slaveTransform.position = this.pos.ToVector3XZ(this.latestFloorHit.worldY) + this.slaveOffset` (`WalkwayPhysical.cs:272`). Setting `Player.transform.position` directly is reverted every frame in `LateUpdate()`.

### Singleton, Core Fields & State Reading

| State | Read Expression | Source |
| --- | --- | --- |
| Singleton | `Player.instance` (set in `OnEnable`, cleared in `OnDisable`) | `Player.cs:155-167, 399` |
| Foot position (world) | `Player.instance.footPos` (`transform.position + footOffset`) | `Player.cs:68-89` |
| Eye position (world) | `Player.instance.eyePos` (`transform.position + eyeOffset`) | `Player.cs:43-64` |
| Body yaw (deg) | `Player.instance.transform.rotation.eulerAngles.y` (or `look.eulerAngles.y`) | `Player.cs:94-99` |
| Camera pitch (deg) | `Player.instance.mainCamera.transform.localRotation.eulerAngles.x` (or `-cameraMouseLook.rotationY`) | `Player.cs:98`, `MouseLook.cs:76-78` |
| Combined look | `Player.instance.look` (`Quaternion.Euler(pitch, yaw, 0f)`) | `Player.cs:94-105` |
| Camera FOV / zoom | `Player.instance.mainCamera.fieldOfView`, `Player.cameraFovT` (`kFovMin = 40f`) | `Player.cs:9-19, 396` |
| Input / movement enabled | `Player.instance.inputEnabled`, `inputAndMovementEnabled`, `exploringNormally` | `Player.cs:109-135` |
| Crouch state | `HeadMotion.instance`: private `crouchT` (`0..1`, up to `-0.5f * Vector3.up`) and `crouchCountdown` (via reflection). Triggered by `CrouchForOneFrame()`. | `HeadMotion.cs:11, 48-57, 106-109, 142-145` |
| Ground / walkway / slope | `Player.instance.motor.physical.walkway` (`Walkway.id`), `latestFloorHit` (`valid`, `worldY`, `normal`), `publishedToTransformAtLeastOnce` | `WalkwayMotor.cs:9-15, 94`, `WalkwayPhysical.cs:10-22, 359`, `WalkwayFloor.cs:115-147` |
| Stairs / ladders | **No dedicated ladder/stair state or classes exist in `Assembly-CSharp`.** Stairs are sloped `WalkwayFloor` triangles (`WalkwayMotor.cs:55-59` slows movement based on `abs(dot(dir, floorNormal))`). Deck changes happen via `WalkwayPortal` rectangles (`WalkwayPortal.cs:43-58`). | `WalkwayMotor.cs:55-59`, `Walkway.cs:100-110` |
| Active scene & game mode | `SceneManager.GetActiveScene().name`, `Game.instance.mode` (`Exploring`, `InMoment`, `InOffice`, `Intro`), `Game.isExploring`, `Game.isInMoment`, `Game.isInOffice`, `Game.dialogIsPlaying`. Note: `Game.activeSceneName` (tracks `"Book"` / `"Pause"` overlays) is **private** (`Game.cs:469`). | `Game.cs:36-76, 454, 469, 488-498` |
| Overlay open (Book / Pause) | Book open: `Book.active != null` (or reflect `Game.activeSceneName == "Book"`). Pause open: `Game.activeSceneName == "Pause"` or `!Clock.play.running` while `Clock.menu.running`. | `Book.cs:131, 140, 1816`, `SceneRoot.cs:31-32`, `Clock.cs:72-116` |
| Watch state | `Player.instance.watchHand`: `mode` (`Exploring`, `InMoment`), `visible`, `inHunt`, `isNearCorpse`, `nearbyCorpseMomentId`, `exploringForce` (`None`, `Up`, `Down`), `dial` (`hourT`, `minuteT`). Private `state` (`WatchHand.State` enum: `DontHave`, `JustPickedUp`, `Exploring`, `ExploringChargingFast`, `ExploringChargingSlow`, `InMoment`, `InMomentCanHunt`, `InMomentIncepting`, `InHunt`, `InHuntPulling`) and private `anim` (`Lowered`, `RaisedOpen`, `RaisedClosed`, `ShakingOpen`, `ShakingClosed`). | `WatchHand.cs:11-17, 31-37, 55-87, 92-141, 532-564, 627-684` |
| Held / interacting hand | `Player.instance.hand`: `isUsing`, `curProp` (private), `mode` (private: `Normal`, `Using`, `Hiding`), `animSets` keys: `"Default"`, `"DoorHandle"`, `"Book"`, `"Ball"`, `"Lantern"`, `"Inspect"`. `Hand.instance` is private static (`Hand.cs:565`); use `Player.instance.hand`. | `Hand.cs:11-17, 47-52, 493, 529, 565, 729-737` |
| **Lantern** | **Not a held player item.** `Lantern` is a stationary world prop governed by `LanternPhantom.wantOn` (after moments visited). `"Lantern"` in `Hand.cs:51` is only an IK animation set for touching world lanterns. | `Lantern.cs:6-34`, `LanternPhantom.cs:5-25`, `Hand.cs:51` |

### Driving Player Movement, Pose, Look & Actions Programmatically
Do **not** synthesize OS mouse/keyboard input. Use the game's own C# APIs:

1. **Teleport / `setPose`:**
   - `Player.instance.footPos = targetFootPos;` calls `WalkwayMotor.WarpToFootPos(footPos)` -> `WalkwayPhysical.WarpTo(footPos)` (`Player.cs:85-88`, `WalkwayMotor.cs:74-77`, `WalkwayPhysical.cs:193-205`).
   - Or `Player.instance.DropToFloor(wantFootPos)` (`Player.cs:212-225`) to raycast down `1f` ignoring `"Player"` layer before warping.
   - **Gotcha:** `WalkwaySet.GetBestSample(footPos)` (`WalkwaySet.cs:16-31`) only considers triangles with `worldY < footPos.y + 0.1f`. If warping onto a deck from below, add `+0.2f` (or higher) to `footPos.y` so the right `Walkway` is selected.
   - **Gotcha:** `MomentLogic.cs:141-144` (final exploring state) auto-warps back to `PlayerStart` if `position.ToVector2XZ().sqrMagnitude > 900f` (30 m radius).
   - **Gotcha:** `Walkway.noclip` is static private (`Walkway.cs:172`); per-motor noclip is exposed via `player.motor.physical.noclip = true/false` (`WalkwayPhysical.cs:155-175`), which disables all 2D colliders on the player.
   - **Gotcha:** `Strider` tracks position delta for footstep audio and head bob; call `player.GetComponent<Strider>().SilenceForOneFrame()` (`Strider.cs:49-52`) on teleport to suppress phantom footsteps.
2. **Smooth movement / `moveTo`:**
   - `Player.instance.MoveToFootPos(targetFootPos)` -> `WalkwayPhysical.MoveTo(pos2D)` (`Player.cs:194-197`, `WalkwayMotor.cs:68-71`, `WalkwayPhysical.cs:178-182`), which calls `Rigidbody2D.MovePosition` so walls/doors collide normally.
   - Alternatively, inject synthetic horizontal/vertical axes through Harmony hooks on `RInput.GetAxis(0)` (strafe X) and `RInput.GetAxis(1)` (forward Z) so `WalkwayMotor.Update()` (`WalkwayMotor.cs:31-64`) runs naturally with FOV scaling, slope slowdown, and `runCharge`.
3. **Look / `lookAt`:**
   - `Player.instance.look = Quaternion.LookRotation(targetWorldPos - Player.instance.eyePos);` (`Player.cs:100-104`).
   - Calls `cameraMouseLook.Look(q)` (sets pitch, clamped only during `Update()`, wrapped to `[-180, 180]`) and `playerMouseLook.Look(q)` (sets yaw on `Player.transform`).
   - Also prefer `Look(q)` over injecting look axes: `MouseLook.Smoother.Zero()` (`MouseLook.cs:196-199`) resets `count = 0`, which can cause division-by-zero (`NaN`) in `average` (`MouseLook.cs:203-214`) if read before `Add()` refills it.
   - Respect `LookLimiter` (`LookLimiter.cs:5-32`) in office/seated scenes (clamps `localEulerAngles.y` in `LateUpdate()`).
   - `Player.look` setter works cleanly even when `mouseLook.waitFrames > 0` (`MouseLook.cs:28-34, 92-116`).
4. **Open/Close Book:**
   - `Game.instance.ShowBook()` (`Game.cs:366-376`) activates the additive `"Book"` scene (blocked if `dialog.isPlayingFullscreen`).
   - `Game.instance.CloseBook()` (`Game.cs:379-388`) checks `Book.canClose` (`Book.cs:31-37`).
   - Or inject `RInput.GetButtonDown(28)` (`Game.cs:142-156`), which also honors `Game.canOpenBook` and `SaveData.it.HaveWatchAndBook()`.

---

## 2. Input, Focus & Resolution

### `RInput` / Rewired Abstraction (`RInput.cs`)
Every gameplay and UI script reads input exclusively through static methods on `RInput` (wrapping `ReInput.players.GetPlayer(0)`). `RInput.mode` (`Play`, `Ui`, `Help`, `RInput.cs:12-34, 371-379`) enables the matching Rewired controller map and applies `actionMask`.

| Action ID | Type | Verified Usage in `Assembly-CSharp` |
| ---: | --- | --- |
| `0` | Axis | Move Left/Right (strafe X) — `WalkwayMotor.cs:32`, `FlyCamera.cs:23`, `FPSInputControllerC.cs:22` |
| `1` | Axis | Move Forward/Back (Z) — `WalkwayMotor.cs:31`, `FlyCamera.cs:22`, `FPSInputControllerC.cs:22` |
| `2` | Axis | Look Horizontal (yaw) — `MouseLook.cs:35`, `FlyCamera.cs:15` |
| `3` | Axis | Look Vertical (pitch) — `MouseLook.cs:36`, `FlyCamera.cs:16` |
| `4` | Button | **Primary Interact / Use / Watch / Skip Dialog** — `Hand.cs:104`, `WatchHand.cs:282, 322, 352, 373, 395`, `OfficeLogic.cs:464`, `GhostReveal.cs:130`, `Dialog.cs:149`, `MomentLogic.cs:145, 787` |
| `10` | Button | UI Confirm / Book action — `Book.cs:225, 329, 334, 432`, `OfficeLogic.cs:184`, `Credits.cs:136` |
| `17`, `44` | Button | UI Back / Cancel — `Book.cs:432`, `FolioNav.cs:88`, `ListPanel.cs:289`, `Intro.cs:61` |
| `18`, `19` | Axis | UI Horizontal / Vertical (stick cursor / pages) — `Book.cs:370`, `RInput.cs:256-257`, `TallyInsurance.cs:29, 33` |
| `21`, `51` | Button | Book Prev Page / List Up — `Book.cs:349`, `ListPanel.cs:281` |
| `22`, `52` | Button | Book Next Page / List Down — `Book.cs:338`, `ListPanel.cs:285` |
| `27` | Button | Pause / Back (SettingsMenu) — `Game.cs:157`, `SettingsMenu.cs:136` |
| `28` | Button | Toggle Book — `Game.cs:142`, `Book.cs:376` |
| `37`, `38` | Button/Axis | Scroll / List repeat — `FolioNav.cs:73`, `ListPanel.cs:281, 285`, `Scrollable.cs:46, 54` |
| `47`, `48` | Axis | UI Mouse delta X / Y — `RInput.cs:251-252` |
| `49` | Axis | Scroll wheel — `FolioNav.cs:73`, `Scrollable.cs:33` |
| `50` | Button | Book TOC Jump — `Book.cs:360` |
| `53` | Button | **Zoom / Examine Face** (also held with `4` for 15 s = stuck reset in `MomentLogic.cs:145-152`) — `Zoomer.cs:44, 51` |
| `11`, `12`, `31`-`33`, `39`, `40` | Button | Debug menu / Impatient shortcuts — `DebugMenu.cs:108-131`, `Impatient.cs:11, 19` |

**Clean injection strategy:**
- Maintain a plugin-side synthetic input queue (per-frame button-down pulses, held button bitmask, axis overrides) and **postfix** `RInput.GetAxis(int)`, `RInput.GetButton(int)`, `RInput.GetButtonDown(int)`, `RInput.GetButtonUp(int)` (`RInput.cs:74-110`). For `Book.cs:225` / `BookAnim.cs:193`, also consider `GetButtonDownWhileMuted(int)` (`RInput.cs:131-135`).
- Note `RInput.muted` (`RInput.cs:211-217`) gates normal reads until `mutedUntilFrame`. Your postfix can decide whether to respect `muted` or bypass it in test mode.
- Avoid invoking `Rewired.Player` internals directly; hooking `RInput` covers all 161 call sites in `Assembly-CSharp`.

### Focus Loss, Cursor Lock & Background Ticking
- **`Application.runInBackground`:** Never set anywhere in `Assembly-CSharp`. **Set `Application.runInBackground = true` in your BepInEx plugin `Awake()`** so dual unfocused instances keep running `Update`, `FixedUpdate`, networking, and rendering.
- **`Game.OnApplicationFocus(bool focus)` (`Game.cs:418-424`):** Does **NOT** pause the game. On focus loss (`!focus && this.canOpenPauseMenu`), it calls `Game.SaveActive(Game.SaveMilestone.Normal)`. In automated dual-instance testing, consider skipping this prefix or keeping test saves isolated to avoid unexpected disk writes when switching focus.
- **`PreUpdater.OnApplicationFocus(bool focus)` (`PreUpdater.cs:26-37`):**
  - Stores `this.appHasFocus = focus`.
  - On `focus == true`: calls `ScreenHelper.ApplyScreenResolution()` (which snaps window size back to `1600x900`!).
  - On `focus == false`: calls `RInput.UpdateMousePosition(false)`.
- **`RInput.UpdateMousePosition(bool appHasFocus)` (`RInput.cs:232-260`):**
  - When `!appHasFocus`, unlocks and shows cursor (`CursorLockMode.None`, `Cursor.visible = true`) and returns early.
  - When `appHasFocus`, **always** forces `Cursor.lockState = CursorLockMode.Locked` and `Cursor.visible = false`.
- **`RInput.mode` setter (`RInput.cs:18-34`):** Unconditionally sets `Cursor.lockState = CursorLockMode.None; Cursor.lockState = CursorLockMode.Locked;` on every mode change — even in `Ui` mode or while unfocused!
- **`ScreenHelper.Update()` (`ScreenHelper.cs:41`):** Unconditionally sets `Cursor.visible = false;` every frame.
- **`Time.timeScale` / `Clock` (`Clock.cs:72-116, 220-231`):** `Clock.play.running = false` sets `Time.timeScale = 0f` and `Time.fixedDeltaTime = 0f` (only changed by `SceneRoot.Activate()`, `SceneRoot.cs:31-32`, when switching to `"Pause"` or `"Book"` overlays — **never** on focus loss). `Clock.menu` uses `Time.realtimeSinceStartup` (`Clock.cs:299`).

### Resolution Control (`Resolution.cs`, `ScreenHelper.cs`)
- Internal 1-bit buffer is hardcoded: `Resolution.bufferW = 800`, `Resolution.bufferH = 450` (`Resolution.cs:9-25`), `targetOutputW = 1600`, `targetOutputH = 900` (`Resolution.cs:92-95`).
- `ScreenHelper.Start()` (`ScreenHelper.cs:9-16`) briefly sets fullscreen native res, then `ScreenHelper.ApplyScreenResolution()` (`ScreenHelper.cs:45-118`) is called by `Game.Awake()` (`Game.cs:92`), `TitleRoot.Start()` -> `ScreenHelper.Boot()` (`TitleRoot.cs:38`, `ScreenHelper.cs:25`), `PreUpdater.OnApplicationFocus(true)` (`PreUpdater.cs:31`), `Monitor.Update()` on `-`/`=` (`Monitor.cs:74`), `ScreenHelper.Update()` (`ScreenHelper.cs:39`), and `SettingsMenu` (`SettingsMenu.cs:255`).
- In windowed mode (`!Screen.fullScreen`), `ApplyScreenResolution()` **hardcodes `1600x900`** (`ScreenHelper.cs:47-48, 87`) and overrides Unity's `-screen-width` / `-screen-height` CLI args (matching the Phase 0 finding in `00-environment.md`).
- **Safe test-mode override:** Prefix `ScreenHelper.ApplyScreenResolution()` to substitute a configured width/height (e.g., `800x450` or `960x540` — exact integer or clean 16:9 ratio) and keep `Screen.SetResolution(w, h, false)` + `Application.targetFrameRate` intact. **Do NOT alter `Resolution.bufferW` / `bufferH`** (`800x450`), because UI canvases (`CustomCanvasResolution.cs:14, 39`), `RenderTargetPool` (`RenderTargetPool.cs:30-33`), `MouseCursor` (`MouseCursor.cs:56`), and dither shaders all assume `800x450`.
- Also note `CommandLine.cs` recognizes bare flags (without leading `-`): `log`, `30fps`, `60fps`, `freefps`, `syncfps` (`CommandLine.cs:18-64`).

---

## 3. 1-Bit Dithering Pipeline & Remote Player Puppet

### Pipeline Architecture (`Monitor.cs`, `OneBit.cs`, `OneBitAssets.cs`, `RenderLayer.cs`)
1. `Monitor.OnPreRender()` (`Monitor.cs:25-34`) sets `_BlackColor` / `_WhiteColor` from `Settings` (`Settings.monitors`, `Settings.cs:191-199`) and calls `this.oneBit.RenderForMonitor(this.finalTarget)`.
2. `OneBit.Start()` (`OneBit.cs:77-202`) disables direct rendering of `sourceCamera` (`enabled = false`), forces `RenderingPath.DeferredLighting`, and builds 4 `RenderLayer` passes for `OneBit.Mode.Lined`:
   - `blurMapRenderLayer` (`OneBit.cs:116-124`): layer `"BlurMap"`, `Forward`, `farClipPlane = 50f`, `occlusionCulling = true`, `0.3x` scale RT.
   - `examinerMaskRenderLayer` (`OneBit.cs:125-133`): layer `"ExaminerMask"`, `VertexLit`, `farClipPlane = 50f`, `occlusionCulling = false`.
   - `skyRenderLayer` (`OneBit.cs:134-143`): layer `"Sky"`, `VertexLit`, `farClipPlane = 100f`, `occlusionCulling = false`, scales camera pos by `(0.05, 0.1, 0.05)`.
   - `defaultRenderLayer` (`OneBit.cs:144-152`): **everything except** `"BlurMap" | "ExaminerMask" | "Sky" | "UI"`, `ClearFlags.Depth`, `DeferredLighting`, `farClipPlane = 50f`, `occlusionCulling = true`.
3. `OneBit.Render()` (`OneBit.cs:314-557`) allocates `ARGB32` `RenderTextureReadWrite.Linear` `RenderTexture`s (`800x450`, 24-bit depth via `RenderTargetPool.cs:52-63`), renders the layers, sets global shader uniforms (`Global_OneBit_Camera*`, `Global_OneBit_Time`, `_DitherTex`, `_DitherOffset`, `_HumanAmbientLight`, `_CameraFrustumPlane0..5`, `_CustomZBufferParams`, `_ViewProjInv`, `_DitherSphereCorners`), and runs:
   - `materials.post` (`finalizeLinedShader`, pass 0 `kPassPostDecode`, `OneBit.cs:403`)
   - Optional `distortVignette` (`OneBit.cs:405-409`)
   - Optional `sparkle` (`OneBit.cs:410-425`)
   - Optional `glow` (human glow blur+combine when `applyHumanGlow && !nether`, `OneBit.cs:426-439`)
   - Optional overlay / examiner composite (`OneBit.cs:440-485`, `UiDitherHelper.cs:8-16` sets `basicSettings.ditherOffset` for scrolled 2D UI)
   - `style.Apply(...)`: `Default` runs 11-step `wernessClassic` error diffusion on `SourceChannel.R` + resolve (`OneBit.cs:162-166, 574-614`); `Upscale` runs `lineScale2x` at `2x` (`1600x900`) (`OneBit.cs:167-182`).
   - Final `warpDefault` or `warpNether` (`OneBit.cs:497-523`) + optional `curtain` transition (`OneBit.cs:524-538`).
4. `Monitor.OnRenderImage()` (`Monitor.cs:79-127`) blits `finalTarget` to screen through `monitorMaterial` (mapping 1-bit output to `_BlackColor` / `_WhiteColor`).

### Unity Layers Verified in `Assembly-CSharp`
`"BlurMap"`, `"Clearing"`, `"Crew"`, `"ExaminerMask"`, `"ExitPortal"`, `"Glass"`, `"Ignore Raycast"`, `"Player"`, `"Sky"`, `"UI"`, `"Walkway"`.

- **CRITICAL:** The `"Player"` layer is **not** excluded by `defaultRenderLayer` (`OneBit.cs:147`), and it IS the **only** layer rendered during `MomentLogic.SetSoloWatch(true)` (`MomentLogic.cs:822-831`, `OneBit.cs:376-379`). Put remote player puppets on the **`"Crew"`** layer (or `"Default"`), **never** on `"Player"` — otherwise they would bleed into the watch-only transition cutout and get ignored by `Player.CanSee()` / `Hand` / `CorpseBoxFinder` raycasts! (`Face.cs:27` already ignores `"Crew"`, `"Player"`, `"BlurMap"`, `"ExitPortal"`, `"Glass"`.)

### Shaders & Standard Unity Materials Caveat
- Because `defaultRenderLayer` uses `RenderingPath.DeferredLighting` and `finalizeLinedShader` unpacks channel-encoded flags (evidenced by `DebugLinedRenderMode` values `Main`, `BlurMap`, `Diffuse`, `Sections`, `Wires`, `Depth`, `FlagSky`, `FlagWatchHand`, `FlagDust`, `FlagDitherError`, `FlagDitherBayer`, `ForMomentPhoto` at `OneBit.cs:692-720`), standard Unity shaders (`Standard`, `Unlit/Color`) are **not** confirmed from C# decomp alone to write the exact flag/channel encoding Obra Dinn expects.
- **Note:** Exact shader source/HLSL is not in `Assembly-CSharp`; empirical in-game visual testing is required before relying on any non-native shader.
- **Recommended native-looking Remote Player Puppet strategy:**
  1. Prefer **cloning a native material already present in the scene** (e.g., from a `"Crew"` / `Corpse` / `Player` `SkinnedMeshRenderer`, or a `Lantern` material which modulates `material.color = num * Color.white` at `Lantern.cs:46`). Native crew/human materials already participate in `_HumanAmbientLight` (`OneBit.cs:331`), `_HumanCorpseWatchHand` (`CorpseBox.cs:71`), and `applyHumanGlow` (`OneBit.cs:426-439`).
  2. For silhouette clarity without requiring external asset bundles: build a composite capsule/box/head/visor/held-item rig using **native cloned materials**, OR clone an inactive/existing character mesh (`Corpse` / `Face` / `SkinnedMeshRenderer` in scene; note `Corpse` only stores `public string crewId;`, `Corpse.cs:8`). Run `Sectioner.SectionMesh(mesh)` (`Sectioner.cs:21-61`) on any procedurally created mesh so vertex colors `r`/`b` carry valid section-edge hashes for Obra Dinn's crisp inked outlines!
  3. Set `shadowCastingMode = ShadowCastingMode.Off` (matching `Hand.cs:36`, `WatchHand.cs:178`) or test shadows visually, and disable any colliders on the puppet so it doesn't interfere with `PropScore`, `CorpseBoxFinder`, `Face`, or `Walkway` raycasts.
- **Recommended 3D Clue Ping Beacon strategy:**
  1. **Native built-in option (single active ping):** `OneBit.linedSettings` has a built-in pulsing depth-tested screen-space `sparkle` pass (`OneBit.cs:410-425`, driven by `Sparkle.cs:24-74`). Setting `sparkle`, `sparkleScreenPos`, `sparkleScreenRadius`, `sparkleSpinTime`, `sparkleBeamCount`, `sparkleHoleCount`, `sparkleDepth01`, and `sparkleTestDepth = true` draws a crisp native star-burst directly in the 1-bit pipeline! **Caveat:** `Sparkle.ShowBestSparkle` (`Sparkle.cs:24-74`) only drives one sparkle at a time and runs in `LateUpdate()` — disable/override or apply after `Sparkle.LateUpdate()` (e.g., prefix on `OneBit.Render`).
  2. **Multi-beacon / 3D pillar option:** Spawn a thin vertical mesh / octahedron using a cloned bright native material (e.g., modulated toward white via `material.color` or emissive native shader, plus `Sectioner.SectionMesh`) and pulse its scale vertically.
  3. **Diagnostic / crisp post-1-bit overlay option:** `DebugDrawer.World(...)` (`Monitor.cs:122-125`, `DebugDrawer.cs:49-66, 346-361`) draws lines/circles/text using `Resources.Load<Shader>("Surfacing/DebugLine")` **after** the 1-bit pass directly to `destination` (so it's sharp and color-tinted, not dithered). **Gotcha:** `DebugDrawer.enabled` returns `Debug.isDebugBuild` (`DebugDrawer.cs:40-46`), so it is disabled in release builds unless Harmony-patched.

### Occlusion, Culling & Diorama Caveats
- **Far clip:** `defaultRenderLayer` hardcodes `farClipPlane = 50f` (`OneBit.cs:151`). Anything beyond 50 m is clipped regardless of `sourceCamera.farClipPlane`.
- **Unity occlusion culling:** `defaultRenderLayer.occlusionCulling = true` (`OneBit.cs:150`). `OcclusionDoor` (`OcclusionDoor.cs:5-38`) drives `OcclusionPortal.open` from animator tag `openInTag`. Inside closed rooms, remote puppets behind closed doors are legitimately occluded.
- **Custom visibility culling (`Vis` / `VisHider`):**
  - `Vis.Update()` (`Vis.cs:35-86`) toggles `GameObject.SetActive` based on which `VisRegion` boxes contain `Player.instance.mainCamera.transform.position` and which `OcclusionPortal`s are open. **Do not parent puppets/beacons under `Vis` targets** — parent them at scene root (or `DontDestroyOnLoad`) so they aren't silently disabled.
  - `VisHider` (`VisHider.cs:6-66`) toggles ship partition objects based on `VisHiderPartition.afterMomentId` visited state.
- **Frozen memory dioramas (`Game.isInMoment`):**
  - `Global_OneBit_Time` is frozen at `20f` (`OneBit.cs:326`), so animated shaders depending on `Global_OneBit_Time` stop moving in memories! Use `Time.realtimeSinceStartup` / `_RealTime` (`OneBit.cs:329`) or C# `Transform` animation in `Update()` for pulsing beacons and puppet motion.
  - During watch-hunt/reveal transitions, `OneBit.linedSettings.nether = true` (`OneBit.cs:503-510`) disables `applyHumanGlow` (`OneBit.cs:426`) and switches to `warpNether`.
  - During `SetSoloWatch(true)` (`MomentLogic.cs:822-831`), `soloLayerBits` restricts rendering to `"Player"` layer only and skips the overlay pass (`OneBit.cs:356, 376-379`).
  - `Examiner` (`Examiner.cs:100-107`) renders a separate sketch canvas onto `overlayTexture` when zooming on a `Face`.

---

## 4. World Interactions

Obra Dinn has **no single generic raycast/clickable prompt interface**. Interactions are split across **five** distinct systems:

| System | Types & Files | Discovery & Scoring | Activation |
| --- | --- | --- | --- |
| **1. IK Hand Props** (doors, trunks/drawers, watch box, pickups, lanterns, canned anims) | `Hand.cs`, `Propmaster.cs`, `Prop.cs`, `PropScore.cs`, `PropPickup.cs`, `PropStartup.cs`, `CannedAnim.cs`, `Door.cs`, `WatchBox.cs` | `Hand.allPropsInLevel` (`Hand.cs:490`, public `List<Prop>`). `PropScore.Set(...)` (`PropScore.cs:40-68`): checks `dist <= reachRadius` (`2f`), `viewAngle <= viewAngleMax` (`30f` default, `90f` hold, `360f` if `ignoreViewAngle`), min distance² `>= 0.16f`, and `SphereCastNonAlloc` radius `0.05f` ignoring `"Player"`. `Prop.canUse` checks `activeInStateName` and `!once \|\| !used` (`Prop.cs:20-26`). | Normally `RInput.GetButtonDown(4)` when `touchGripStatus.distToGrip < (moveIntoPosition ? 0.25f : 0.01f)` (`Hand.cs:104-107`). Direct C# call: **`player.GetComponent<Propmaster>().StartSequence(prop)`** (`Propmaster.cs:113-139`). `PropPickup` grants inventory (`"watch"`, `"manifest"`) automatically once `modelAnimator` enters `takenAnimState` (`PropPickup.cs:21-45`). |
| **2. Doors (state & occlusion)** | `Door.cs`, `OcclusionDoor.cs`, `SoundDoor.cs` | `Door` only holds `lockIcon` (`Beam`/`Cross`, `Door.cs:18-27`). Door open/close state lives on the `Prop`'s `Animator` (checked via `OcclusionDoor.IsOpen` / `SoundDoor.IsOpen`, `OcclusionDoor.cs:9-15`, `SoundDoor.cs:9-15`). | Activate its `Prop` via `Propmaster.StartSequence(prop)` or toggle `prop.animator.SetBool(prop.useInfo.boolParameterName, true/false)`. |
| **3. Corpses & Memory Watch** | `WatchHand.cs`, `CorpseBox.cs`, `CorpseBoxFinder.cs`, `WatchHost.cs`, `MomentLogic.cs` | `WatchHand.corpseBoxFinder.allCorpseBoxesInLevel` (`CorpseBoxFinder.cs:125`, public `List<CorpseBox>`). `CorpseBoxFinder.Search(filter)` (`CorpseBoxFinder.cs:17-106`): ray from camera center, `localBounds`/`worldBounds` intersect, `dist <= 1.9f`, viewport focus rect, `SphereCastNonAlloc` radius `0.01f` ignoring `"Player" \| "Glass"`. | Normally `RInput.GetButtonDown(4)` (`WatchHand.cs:282, 322, 352, 373, 395`). Direct C# via `watchHand.host` (`WatchHost` interface, `WatchHost.cs:4-32`): `StartEnterMoment(momentId, fast)`, `StartHunt()`, `StartInception(corpseBox)`, `StartPullCorpse(corpseBox)`. |
| **4. Office Desk Items** | `OfficeLogic.cs`, `DeskBox.cs`, `DeskBoxFinder.cs` | `DeskBoxFinder.Search()` (`DeskBoxFinder.cs:16-46`): camera center ray against `DeskBox.localBounds`, viewport focus rect `(0.4, 0.3, 0.2, 0.3)`. | `OfficeLogic.CheckDeskBoxActionId(actionId)` (`OfficeLogic.cs:462-465`): requires `focus.charge >= 0.1f`, `!OneBit.GetOverlayIsVisible()`, and `RInput.GetButtonDown(4)`. |
| **5. Ferry / Rowboat Exit & Special Triggers** | `ShipEnder.cs`, `Ferry.cs`, `EnderClick.cs`, `QuestTrigger.cs`, `QuestLookAt.cs`, `GhostReveal.cs`, `ExitPortal.cs` | `ShipEnder`: `ferryTrigger.containsPlayer && boatPullerLookAt.seenByPlayer` (`ShipEnder.cs:9-15`, max dist `3f`, `QuestLookAt.cs:17`). `Ferry.cs` only drives wave bobbing via `HeadMotion.Id.FromWaves` (`Ferry.cs:34-60`). `ExitPortal.outsideT` tracks eye position relative to portal (`ExitPortal.cs:34-45`). | `ShipEnder` auto-charges `EnderClick` (`10s` charge after `1.5s` stare) with **no button press**, then sets `era = 2` and calls `Game.LoadTally()` (`ShipEnder.cs:104-165`). `GhostReveal` waits for `RInput.GetButtonDown(4)` after `1s` (`GhostReveal.cs:130`). |

### Notes for `player.listInteractables` & `player.interact`
- **Discovery (`player.listInteractables`):** Aggregate:
  1. `player.hand.allPropsInLevel` (filter `isActiveAndEnabled && canUse`; include name, `Util.GetObjectPath`, `grip.position`, distance, `handAnimsId`, `useInfo.boolParameterName`, `useInfo.stateName`, `useInfo.once`, `PropPickup` inventoryId if present).
  2. `player.watchHand.corpseBoxFinder.allCorpseBoxesInLevel` (filter `activeInHierarchy`; include `visitMomentId`, `worldBounds.center`, distance, `alreadyUnlocked`, `alreadyVisited`, `canVisit`, `inceptive`).
  3. Active `DeskBox`es (when `Game.isInOffice`; include `actionId`, `transform.position`).
  4. `ShipEnder` (when `era >= 1` and `ferryTrigger` active).
- **Activation (`player.interact`):** Do **not** rely on `touchGripStatus.distToGrip` being satisfied immediately for `Prop`s — look directly at `grip.position` and call `player.GetComponent<Propmaster>().StartSequence(prop)` (or move within `reachRadius` first so `CannedAnim` / door `standHere` doesn't snap across a room). For `CorpseBox`, verify range/filter and call `watchHand.host.StartEnterMoment` / `StartInception` / `StartPullCorpse` (or inject `RInput.GetButtonDown(4)` once looking at the box so the full `WatchHand` animation state machine stays synchronized!).
- **CannedAnim gotcha:** `CannedAnim.Start()` registers late props via `Hand.AddLateLevelProp(sequence.prop)` (`CannedAnim.cs:33`). Those props live in `hand.allPropsInLevel` automatically after `Start()` runs. Also `Propmaster.Update()` disables player input every frame while interacting (`Propmaster.cs:42`) and `CannedAnim.Update()` hides hand/watch during playback (`CannedAnim.cs:53-57`).
- **Co-op sync note:** `Prop.StartReset()` (`Prop.cs:84-109`) only checks `preventResetWorldBounds.Contains(Player.instance.transform.position)` for the **local** player; sync door/prop animator bools explicitly across peers if shared world state is desired.

---

## 5. Harmony Hook Candidates Table

| Target `Type.Method(args)` | Patch Kind | Intent | Gotchas |
| --- | --- | --- | --- |
| `PreUpdater.OnApplicationFocus(bool)` | Prefix | Prevent `appHasFocus = false` cursor unlock and prevent `ScreenHelper.ApplyScreenResolution()` snapping window back to `1600x900` on refocus. | Always set `Application.runInBackground = true` in plugin `Awake()` too. |
| `Game.OnApplicationFocus(bool)` | Prefix | Suppress auto-save spam on focus loss during dual-instance QA. | Only skip in test mode; keep normal behavior in release if desired. |
| `ScreenHelper.ApplyScreenResolution()` | Prefix | Override hardcoded `1600x900` windowed size in test mode (e.g. `800x450` / `960x540`). | Never change `Resolution.bufferW`/`bufferH` (`800x450`). Must still set `QualitySettings.vSyncCount` and `Application.targetFrameRate`. |
| `RInput.GetAxis(int)` | Postfix | Inject synthetic move (`0`, `1`), look (`2`, `3`), UI (`18`, `19`) axes for headless RPC control. | Respect `RInput.muted` or bypass explicitly; clear per-frame overrides safely. Guard `MouseLook.Smoother.Zero()` `NaN` by using `Player.look` instead of look axes when possible. |
| `RInput.GetButton(int)` / `GetButtonDown(int)` / `GetButtonUp(int)` | Postfix | Inject synthetic interact (`4`), zoom (`53`), book (`28`), pause (`27`), UI (`10`, `17`, `21`, `22`, `44`, `50`-`52`). | Clear `GetButtonDown`/`Up` pulse after the frame ends; avoid re-entrancy with `CheckMask`. Also check `GetButtonDownWhileMuted(int)` for Book tutorial skip (`Book.cs:225`). |
| `RInput.UpdateMousePosition(bool)` | Prefix | Skip `Cursor.lockState = CursorLockMode.Locked` when running unfocused / in test mode so host/client don't fight over the OS cursor. | Also note `RInput.mode` setter (`RInput.cs:23-24`) independently locks cursor! |
| `RInput.set_mode(RInput.Mode)` | Postfix | Release `Cursor.lockState` in test mode after `RInput.mode` changes. | Null-check `ReInput.players` during early boot. |
| `Propmaster.StartSequence(Prop)` | Postfix | Observe local player prop interactions (doors, drawers, pickups, canned anims) for co-op sync & RPC events. | `prop` may be a `CannedAnim` prop or a `Prop` with `resetDelay >= 0`. Avoid triggering `StartSequence` recursively when applying remote door sync. |
| `Prop.Reset()` / `Prop.SetUsed()` | Postfix | Observe auto-closing door resets for co-op state sync. | `Reset()` is an `IEnumerator` coroutine — patch the `MoveNext()` state machine or hook `animator.SetBool` / `StartReset` instead. |
| `WatchHand.Start()` / `OneBit.Render(RenderTexture, OneBit.StyleId)` | Postfix / Prefix | Inject remote puppet updates, drive `oneBit.linedSettings.sparkle*` beacon cleanly right before rendering (after `Sparkle.LateUpdate()`). | `OneBit.Render` runs per frame on `Monitor.OnPreRender` and also when `MomentPhotographer` calls `RenderForTexture` — guard with `styleId == defaultStyleId` or `this == Game.instance.playSceneRoot.oneBit` so beacons aren't baked into logbook thumbnails! |
| `DebugDrawer.get_enabled()` | Postfix | Optionally force `true` in test builds so `DebugDrawer.World` crisp post-1-bit lines/labels work without `Debug.isDebugBuild`. | Only enable when actively drawing debug overlays/beacons; verify `Surfacing/DebugLine` shader exists in build. |
| `SceneRoot.Activate(bool)` | Postfix | Track active play/Book/Pause overlay transitions cleanly without reflecting private `Game.activeSceneName`. | Fires for additive `"Book"` and `"Pause"` scenes as well as primary scenes; check `sceneRoot.gameObject.scene.name`. |
| `MomentLogic.StartEnterMoment(string, bool)` / `StartHunt()` / `StartInception(CorpseBox)` / `StartPullCorpse(CorpseBox)` | Postfix | Observe scene/memory transitions triggered via pocket watch for co-op sync & teleport coordination. | `StartEnterMoment` can return early if `!Game.IsValidScene(id)` (`MomentLogic.cs:717-721`). |
