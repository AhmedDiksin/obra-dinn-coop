# 02 — Reverse Engineering: Book, Fates, Validation, Portraits & Save System

Verified directly against `<decomp>/Assembly-CSharp/` (read-only). All paths below are relative to `<decomp>/Assembly-CSharp/`. No raw code dumps are included; every class, field, method, enum, and line number cites its exact source location.

---

## 1. Book / Logbook Architecture

### Core Classes & Singletons

| Class | File | Lifetime / Access | Key Fields & Properties |
| --- | --- | --- | --- |
| `Book` | `Book.cs` | Additive `"Book"` scene (`Game.cs:100-103`); singleton `public static Book active` (`Book.cs:1816`), set in `OnEnable()` (`Book.cs:131`), cleared in `OnDisable()` (`Book.cs:138-141`). | `public static Book.BootRequest bootRequest` (`Book.cs:1819`); `public bool inAnim` (`Book.cs:11-17`); `public Popup topPopup` (`Book.cs:21-27`); `public static bool canClose` (`Book.cs:31-37`); `public bool inTutorial` (`Book.cs:55-61`); `public PageTemplate topActivePageTemplate` (`Book.cs:41-51`); private `bookSpec`, `bookContent`, `bookAction`, `bookAnim`, `bookmark`, `pageSpec`, `bookTut`, `fateEditor`, `faceChooser`, `listPanel`, `termDefiner`, `messagePanelLogic`, `stater` (`Stater<Book.State>`), `popupStack`, `pageHistory`, `atomQueue` (`Book.cs:1720-1801`). |
| `BookSpec` | `BookSpec.cs` | Owned by `Book` (`Book.cs:97`). | `chapterSpecs`, `pageSpecs`, `numNavigablePages`, `pageSpecsDict`, `glossaryEntries` (`BookSpec.cs:214-226`). Deterministic RNG `MersenneTwister twister = new MersenneTwister(0UL)` (`BookSpec.cs:232`) computes `GuessSpec` / `SkeletonCircleSpec` offsets. |
| `BookContent` | `BookContent.cs` | Owned by `Book` (`Book.cs:99`). | `public BookContent.Mod mod` (`BookContent.cs:927`); private `screenplayMomentId`, `focusDeckCrewId`, `folioRemaps`, `selection` (`BookContent.cs:909-918`). |
| `BookAction` | `BookAction.cs` | Owned by `Book` (`Book.cs:105`). | Dispatches button clicks (`Execute(PageSpec, PageItem)`, `BookAction.cs:20`) and folio pin clicks (`Execute(PageSpec, PageItem, PinSpec)`, `BookAction.cs:221`). |
| `BookAnim` | `BookAnim.cs` | `[RequireComponent(typeof(Book))]` (`BookAnim.cs:6`). | `isPlaying` (`BookAnim.cs:11-17`), `skippingEverything` (`BookAnim.cs:21-27`), `EndInstantly()` (`BookAnim.cs:264-271`), `DisableAllTransitions()` (`BookAnim.cs:293-303`), `SkipEverythingForOneFrame()` (`BookAnim.cs:30-33`). Allocates two `RenderTarget` buffers (`aTarget`, `bTarget`) in `OnEnable()` and frees them in `OnDisable()` (`BookAnim.cs:36-56`). |
| `BookTransition` | `BookTransition.cs` | Held by `BookAnim.Transitions` (`BookAnim.cs:626-651`). | `Type` enum: `Roll`, `TurnR`, `TurnL`, `FadeIn`, `Bleed`, `Open`, `Drop`, `Lift` (`BookTransition.cs:248-266`). `Begin(Texture, Texture, Vector2)` (`BookTransition.cs:90`), `Finish()` (`BookTransition.cs:184`). |
| `FateEditor` | `FateEditor.cs` | Owned by `Book` (`Book.cs:100`). | `Mode` (`Muster`, `Face`, `FateEditor.cs:791-797`), `Action` (`FateEditor.cs:800-820`), `TakeOverResult` (`None`, `TakingOverBook`, `FateEditor.cs:823-829`), `kCorrectGroupMaxSize = 3` (`FateEditor.cs:788`), private `SaveData.FaceData faceData` (`FateEditor.cs:782`). |
| `FaceChooser` | `FaceChooser.cs` | Owned by `Book` (`Book.cs:101`). | `Prep(string nameId_, OnFaceChosen)` (`FaceChooser.cs:17`), `Refresh(Dictionary<string, PageItem>, bool)` (`FaceChooser.cs:24`), `OnFolioPinClicked(FolioSpec.PinSpec)` (`FaceChooser.cs:67`). |
| `FaceLib` | `FaceLib.cs` | `ScriptableObject` loaded via `FaceLib.Load()` (`FaceLib.cs:9-12`). | `blankFace`, `List<FaceLib.Face> faces` (`index`, `id`, `spriteHi`, `spriteLo`, `sketchRect`, `FaceLib.cs:31-54`). |
| `Bookmark` | `Bookmark.cs` | Owned by `Book` (`Book.cs:98`). | `crewId`, `markedMoments` (`Bookmark.Moment[]`), `markedPages` (`Bookmark.Pos[]`), `valid` (`Bookmark.cs:21-27, 235-244`). Flags: `Pos` (`None=0, PinL=1, GoL=2, PinR=4, GoR=8, PinEither=5`, `Bookmark.cs:248-262`); `Moment` (`None, Cross, Skull`, `Bookmark.cs:265-273`). |
| `Folio` / `FolioSpec` | `Folio.cs`, `FolioSpec.cs` | UI components for Deck, Chart, and Sketch views. | `FolioSpec.Kind` (`Deck`, `Chart`, `Sketch`, `FolioSpec.cs:34-42`); `BeginRefresh()`, `SetFocusPin(string)`, `ShowPin(...)`, `EndRefresh()` (`Folio.cs:97-198`). |
| `TermDefiner` | `TermDefiner.cs` | Owned by `Book` (`Book.cs:102`). | `Show(BookSpec.GlossaryEntry)` (`TermDefiner.cs:14-18`), `Refresh(...)` (`TermDefiner.cs:21-25`). |
| `Manifest` | `Manifest.cs` | Lazy singleton `Manifest.it` (`Manifest.cs:162-172`); reloads if `Lang.generation` changes. | Loaded from `Resources` assets `Crew` (CSV), `FateBaseIds`, `FateEntIds` (`Manifest.cs:16, 23, 74`). Holds `crews`, `fates`, `ents`, and `rootFateNode`. |
| `Story` | `Story.cs` | Lazy singleton `Story.it` (`Story.cs:667`). | Loaded from `Resources` `Moments` CSV + `Presence` (`Story.cs:35, 62`) plus hardcoded `"d100-fina-m00-final"` (`Story.cs:61`). Enums: `Zest`, `CorpseType`, `ClimaxType`, `DeathType`, `Zone` (`Story.cs:682-736`). |
| `Tally` / `TallyInsurance` | `Tally.cs`, `TallyInsurance.cs` | Standalone `"Tally"` scene (`Game.cs:266-270`). | End-of-ship insurance claim sequence (`era == 2` -> `3` at `Tally.cs:90-92`). Reads `SaveData.it.faceRo` / `FindFaceDataForNameId` (`TallyInsurance.cs:225, 258`). Has `kPageCount = 23` (`TallyInsurance.cs:428`), `kNumClaimsPerPage = 3` (`TallyInsurance.cs:425`): title + 21 content pages (3 ship/cargo claims + 60 crew claims) + signature page. |

Note on `Face.cs`: `Face` (`Face.cs:5`) is the 3D world-space face-detection `MonoBehaviour` used during zoom/examination (`IsOnScreen`, `CanSee`, `crewId`, `worldOrigin`, `worldForward`, `far`), not the book portrait UI.

### Pages, Chapters, Unlocks & Book Content Representation

- **Navigable page order** (`BookSpec.cs:11-23`): `title`, `preface`, `toc`, `maps`, `crew`, then for each `Story.Disaster` (`BookSpec.cs:16-20`, `AddChapter` at `BookSpec.cs:117-152`): `<disasterId>` (`Chapter`), each `<momentId>` (`Death`), `<disasterId>-disappear` (`Disappear`, if `disappearCrewIds.Length > 0`), `<disasterId>-disappear2` (`Disappear2`, if `disappearCrewIds.Length > 2`); followed by `glossary` and `last`.
- **Non-navigable / overlay pages** (`BookSpec.cs:24-33`): `air` (`Lift`), `desk` (`Drop`), `cover` (`Open`), `folio-chart` (`Roll`), `folio-deck` (`Roll`), `folio-sketch` (`Roll`), `scrollable-manifest` (`Roll`), `screenplay` (`Roll`), `message` (`Instant`).
- **Template enum** `BookSpec.TemplateId` (`BookSpec.cs:235-301`): `Base`, `Desk`, `Cover`, `Title`, `Preface`, `Toc`, `Maps`, `Crew`, `Chapter`, `Death`, `Disappear`, `Disappear2`, `Glossary`, `Last`, `FolioChart`, `FolioDeck`, `FolioSketch`, `ScrollableManifest`, `Screenplay`, `Message`, `EditFate`, `ListPanel`, `ChooseFace`, `DefineTerm`, `MessagePanel`, plus menu/tally templates (`SettingsMenu`, `TitleOcean`, `Controls`, `Credits`, `Profiles`, `TallyInsurance`, `TallyMessage`).
- **Popups** (managed via `popupStack` in `Book.cs:745-818, 1792`): `"EditFate"`, `"ChooseFace"`, `"ListPanel"`, `"DefineTerm"`, `"MessagePanel"`.
- **Folio sources** `BookSpec.FolioSource` (`BookSpec.cs:321-339`): `GlobalManifest`, `GlobalDeck`, `GlobalChart`, `GlobalSketch`, `DeathDeck`, `DeathSketch`, `ChapterChart`, `FocusDeck`.
- **How content is unlocked / gated**:
  - **Death pages**: `SaveData.it.momentRo[pageSpec.id].revealedPageInBook` (`BookContent.cs:108`, `BookSpec.cs:527`). Set by `Book.RevealNewPages(string momentId)` (`Book.cs:1205`).
  - **Chapter pages & chart**: `SaveData.it.disasterRo[id].revealedChartInBook` (`BookContent.cs:231`, `BookContent.cs:784`, set at `Book.cs:1229`). Office-zone chapters are withheld until `SaveData.it.generalRo.era == 3` (`BookContent.cs:227-230`).
  - **Disappearance pages & chapter tally**: `SaveData.it.disasterRo[id].revealedDisappearancesInBook` (`BookContent.cs:186, 236`, `BookSpec.cs:529`). Set by `Book.RevealCompleteChapter(string disasterId)` (`Book.cs:1278`). Auto-triggered in `MomentLogic` when `SaveData.it.GetWantRevealCompleteDisasterId()` returns a disaster where all moments are visited (`SaveData.cs:370-381`, `MomentLogic.cs:129-133`).
  - **Unblurred portraits**: Computed dynamically — **not** stored as a flag! `BookContent.GetClueStatus(string faceId)` (`BookContent.cs:859-876`) returns `Ignore` if `markedCorrect` or no clue moments, `Seen` if `BookContent.Eval(crew.clueMomentIds)` is true (boolean `&`/`|` prefix expression over `SaveData.it.HaveVisitedMoment(m) || Game.IsInMoment(m)`, `BookContent.cs:815-856`), else `NotYet` (applies `bookAssets.faceBlurMaterial`, `BookContent.cs:879-897`).
  - **Fate editing unlock**: `FateEditor.Refresh` enables editing the full sentence only when `SaveData.it.HaveVisitedClimax(faceData.id)` is true (`FateEditor.cs:93`, `SaveData.cs:262-278`: death moment visited, or all moments of disappear disaster visited); otherwise only `button-name` is editable once `HaveVisitedThisManyMoments(1)` (`FateEditor.cs:123-127`).
  - **Sketches & Manifest**: All 60 crew pins are shown on `GlobalSketch` (`BookContent.cs:767-770`); `DeathSketch` shows only crew with `Zest.Alive` or `Zest.Die` (`BookContent.cs:747-754`). `ScrollableManifest` iterates all crew (`BookContent.cs:400-417`).
  - **Glossary**: Static list of 17 entries added in `BookSpec` constructor (`BookSpec.cs:45-61`); no unlock gating (`BookContent.cs:242-252`). Note `BookContent.Consts.glossaryIds` only lists 16 IDs (`gloss0`..`gloss15`, `BookContent.cs:1087-1091`), so `BookContent.RefreshPage` stops at index 15 (`BookContent.cs:244-251`).
  - **Maps (`GlobalChart` / `GlobalDeck`)**: Charts show disasters where `HaveVisitedDisaster(id) || disasterRo[id].revealedChartInBook` (`BookContent.cs:784`); decks show visited moments and unlocked-unvisited moments while `Game.isExploring` (`BookContent.cs:637-656`).
  - **Bookmarks**: Single active crew ID in `SaveData.it.general.bookBookmarkedCrewId` (`Bookmark.cs:13-16, 33, 105`). `Bookmark.MarkCrewMember` recomputes `markedPages` and `markedMoments` from revealed pages (`Bookmark.cs:30-99`).
  - **Book close lock**: Player cannot close the book until `SaveData.it.generalRo.bookVisitedLastPage` is true (set on visiting `"last"`, `Book.cs:503-506`, checked in `Book.canClose` at `Book.cs:35` and `Book.Update()` at `Book.cs:177-187`).
  - **Final seal**: `Last` page radial fill is `GetNumFatesCorrect() / Manifest.it.crewCount` (`BookContent.cs:262-263`), blocked until `era == 3` (`BookContent.cs:264-267`).
  - **Note on `BookContent.Mod`** (`BookContent.cs:1095-1200`): Temporary animation-masking overlay (`hiddenPageSpecs`, `hiddenGuessPageSpecs`, `maskedCorrectFaceIds`, `hiddenFateCrewId`, `forceChapterTallyId`/`Count`, `forceFateSealCount`, `message`, `messageIcon`). Always cleared by `mod.Reset()` at the end of reveal sequences.

### Opening, Closing & Detecting Book State Programmatically

- **Is book open?**: `Book.active != null && Book.active.isActiveAndEnabled` (same check used in `OfficeLogic.cs:540`). Also `Game.instance.activeSceneName == "Book"` (`Game.cs:145`, private field at `Game.cs:469`).
- **Active page & popup**:
  - Current page ID: private `Book.active.pageSpec.id` (`Book.cs:1735`) and `Book.active.pageSpec.templateId` (`BookSpec.cs:590`). Persistent last turnable page ID: `SaveData.it.generalRo.bookPageId` (written at `Book.cs:535`).
  - Active popup: `Book.active.topPopup` (`Book.cs:21-27`) — check `.name` (`"EditFate"`, `"ChooseFace"`, `"ListPanel"`, `"DefineTerm"`, `"MessagePanel"`).
  - Current state: private `Book.active.stater.curStateId` (`Book.State`: `Boot`, `Normal`, `InPopup`, `InAnim`, `Book.cs:1822-1832`).
  - Animation / tutorial running: `Book.active.inAnim` (`Book.cs:11-17`), `Book.active.inTutorial` (`Book.cs:55-61`).
- **Open book**: `Game.instance.ShowBook()` (`Game.cs:366-376`), which calls private `Game.ActivateScene(SceneManager.GetSceneByName("Book"))` if `!dialog.isPlayingFullscreen`. (Does **not** check `HaveWatchAndBook()` — that check is only on the input path at `Game.cs:152`.)
- **Close book (normal)**: `Game.instance.CloseBook()` (`Game.cs:379-388`) — **returns `false`** if `!Book.canClose` (i.e., `inAnim`, `bookTut.running`, `!bookVisitedLastPage`, or `flashing`, `Book.cs:35`).
- **Close book (forced, e.g. memory starting)**: See Section 3 below.

---

## 2. Fate Data Model & 3-Fate Validation

### Crew / Fate Data Structures

- **Crew count & IDs**: `Manifest.it.crewCount` loaded dynamically from `Resources/Crew` (`Manifest.cs:16-22, 176-182`). All 60 crew IDs are also listed explicitly in `Story.cs:63-71`: `captain`, `mate1`–`mate4`, `bosun`, `bosunmate`, `surgeon`, `surgeonmate`, `carp`, `carpmate`, `cook`, `butcher`, `gunner`, `gunnermate`, `purser`, `sea9`, `pass1`–`pass9`, `stewship`, `stewcap`, `stewm1`–`stewm4`, `mid1`–`mid3`, `top1`–`top9`, `topa`, `sea1`–`sea8`, `seaa`–`seaf`, `seag`.
- **No separate enum for cause of death or killer ID** — everything uses string IDs:
  - `SaveData.FaceData` (`SaveData.cs:992-1056`, keyed by **face/actual crew ID** `id`):
    - `string id` — actual crew member whose portrait/fate slot this is (`SaveData.cs:1012`).
    - `string nameId` — guessed identity entity ID; defaults to `"unknown"` (`SaveData.cs:997, 1018`). Can be a crew ID, `"unknown"`, or a generic role like `"?seaman"` (`Manifest.cs:130-137`, `FateEditor.cs:467`).
    - `string fateId` — defaults to `"unknown"` (`SaveData.cs:998, 1024`). **Encodes both cause and killer via `:` separator**:
      - Base fate ID: `Manifest.FateId_BaseId(fateId)` (substring before `:`, `Manifest.cs:407-415`).
      - Killer/attacker ID: `Manifest.FateId_KillerId(fateId)` (substring after `:`, or `null`, `Manifest.cs:418-426`).
      - Join helper: `Manifest.FateId_Join(fateId, killerId)` -> `baseId + ":" + killerId` (`Manifest.cs:429-432`).
      - `Manifest.Fate.hasKiller` is `text.Contains("-killer")` (`Manifest.cs:28`).
      - Non-crew killer entities (e.g. `"beast"`, `"enemy"`, `"unknown"`, `"?..."`) come from `Resources/FateEntIds` (`Manifest.cs:74-80, 117-138`); `canBeSubject` is false for `"beast"` and `"enemy"` (`Manifest.cs:80`).
      - Self-killer scrub: `Manifest.it.FateId_ScrubSelfKiller(entId, fateId)` strips `:killerId` if `killerId == ent.crew.id` (`Manifest.cs:435-448`).
    - `bool markedCorrect` — locked/confirmed flag (`SaveData.cs:1030`).
    - `int clueWarning` — tracks unblurred-face warning dialog count (`-1` = `SaveData.kClueWarningIgnore`, `SaveData.cs:773, 1036`).
    - `bool isTotallyUnknown` — computed: `nameId` empty/`"unknown"` AND `fateId` empty/`"unknown"` (`SaveData.cs:1040-1046`).
  - **No two-person fate field in `FaceData`**: Moments with `Story.DeathType.Crew2` (`Story.cs:722`) simply reference two separate `FaceData` entries (`dieCrewIds[0]` and `dieCrewIds[1]`, `BookSpec.cs:98-99`, `BookContent.cs:135-140`).
  - **Valid answers**: `Manifest.Crew.fateIds` (`string[]`, comma-split from CSV, `Manifest.cs:562, 917`). Checked by `Manifest.it.IsCorrectFate(crewId, fateId)` (`Manifest.cs:400-404`).

### Methods Called When a Player Edits Any Field

| User Action | Method (all in `FateEditor.cs` unless noted) | What It Mutates | Follow-Up |
| --- | --- | --- | --- |
| Pick face from Muster (`ChooseFace` popup) | `FateEditor.ApplyFaceChosen(FaceChooser.Choice choice, bool firstTime)` (`FateEditor.cs:42-68`) | If another `FaceData` already has `choice.nameId`, sets that old `faceData.nameId = "unknown"` (`FateEditor.cs:59`). Sets `this.faceData = SaveData.it.face[choice.faceId]` and `this.faceData.nameId = choice.nameId` (`FateEditor.cs:61-62`). | Calls `this.UpdateFateGuesses()`. |
| Pick subject/identity name inside `EditFate` | `FateEditor.OnListItemSelectSubject(ListPanel.Spec, ListPanel.Item)` (`FateEditor.cs:514-542`) | If `ent.crew != null`: clears any other `FaceData` holding that `nameId` to **`string.Empty`** (`FateEditor.cs:531` — see gotcha below!), sets `this.faceData.nameId = id`, runs `FateId_ScrubSelfKiller`. Else sets `this.faceData.nameId = ent.id`. | Plays `"scribble"`, calls `this.UpdateFateGuesses()`. |
| Pick fate/cause body inside `EditFate` | `FateEditor.OnListItemSelectedBody(ListPanel.Spec, ListPanel.Item)` (`FateEditor.cs:581-613`) | If leaf node has `fate != null`: preserves existing killer via `FateId_Join(fate.baseId, killerId)` if `fate.hasKiller`, else sets `fate.baseId` (`FateEditor.cs:589-596`). | Plays `"scribble"`, calls `this.UpdateFateGuesses()`. |
| Pick killer/attacker inside `EditFate` | `FateEditor.OnListItemSelectedKiller(ListPanel.Spec, ListPanel.Item)` (`FateEditor.cs:616-630`) | `this.faceData.fateId = Manifest.FateId_Join(this.faceData.fateId, ent.id)` (`FateEditor.cs:627`). | Plays `"scribble"`, calls `this.UpdateFateGuesses()`. |
| Dismiss/increment no-clue warning | `FateEditor.ShowFaceClueWarning(...)` (`FateEditor.cs:291-338`) | `faceData.clueWarning++` (`FateEditor.cs:313`). | Local UX warning only; consider keeping local rather than syncing. |
| Set bookmark | `Bookmark.MarkCrewMember(string crewId_)` (`Bookmark.cs:30-99`) | Sets `this.crewId` and `SaveData.it.general.bookBookmarkedCrewId`, recomputes `markedPages` & `markedMoments`. | Called from `FateEditor.OnFaceBookmarked` (`FateEditor.cs:282`) and `BookTutHost.TutSetBookmark` (`Book.cs:1640`). |
| Clear bookmark | `Bookmark.Clear()` (`Bookmark.cs:102-106`) | Sets `this.crewId = null` and `SaveData.it.general.bookBookmarkedCrewId = string.Empty`. | Called from `FateEditor.OnFaceBookmarked` (`FateEditor.cs:286`), `BookAction.OnBookmarkEdited` (`BookAction.cs:284`), `BookTutHost.TutClearBookmark` (`Book.cs:1634`). |

**Gotcha — duplicate-clear inconsistency**: `ApplyFaceChosen` clears a conflicting `FaceData.nameId` to `"unknown"` (`FateEditor.cs:59`), whereas `OnListItemSelectSubject` clears it to `string.Empty` (`FateEditor.cs:531`). Normalize null/`""` to `"unknown"` in snapshots and hashes.

### 3-Fate (and 2-Fate!) Validation & Side Effects

- **Single authoritative method**: `public static FateEditor.TakeOverResult FateEditor.UpdateFateGuesses(Book book, string recentlyEditedFaceId)` (`FateEditor.cs:639-725`).
- **Validation logic**:
  1. Iterates `0..Manifest.it.crewCount - 1`, collecting every `crewId` where `!faceDataRo.markedCorrect && faceDataRo.id == faceDataRo.nameId && Manifest.it.IsCorrectFate(faceDataRo.id, faceDataRo.fateId)` (`FateEditor.cs:642-653`).
  2. **Important edge case (group size of 2!)**: `zone = (SaveData.it.general.era != 3) ? Story.Zone.Ship : Story.Zone.Office` (`FateEditor.cs:654`). Threshold `num = 3`, **EXCEPT when `zoneUnsolvedCount == 4 || zoneUnsolvedCount == 2`, where `num = 2`** (`FateEditor.cs:656-660`).
  3. If `list.Count >= num`, truncates to `num` entries, sorts `recentlyEditedFaceId` first (`FateEditor.cs:661-678`).
- **Side effects on lock (`list.Count == num`)**:
  1. Sets `SaveData.it.face[text].markedCorrect = true` for each entry (`FateEditor.cs:681-684`).
  2. Checks newly solved disasters -> `Awards.Give(disaster.solvedAwardId)` (`FateEditor.cs:685-696`).
  3. Checks total-solved milestones `6`, `15`, `30`, `45` -> `Awards.Give(Awards.Id.Any6/15/30/45)` (`FateEditor.cs:697-713`). Note `Awards.Give` calls `SteamUserStats.SetAchievement` + `StoreStats()` (`Awards.cs:23-24`).
  4. Calls `book.RevealCorrectGuesses(list)` (`FateEditor.cs:714`, defined at `Book.cs:1413-1562`), which:
     - Masks the newly locked faces via `bookContent.mod.AddMaskedCorrectFaceId(crewId)` (`Book.cs:1498`), queues `CloseAllPopupsInstantly(true)` after a 1s wait (`Book.cs:1468-1472`), plays audio `correct0`, `correct1`/`correct2`/`correct3`, `correct4`, flips to `"message"` -> each crew member's final page -> `"last"` (updating `forceFateSealCount`), resets `mod`, and calls `StartFlash()` (`Book.cs:1557-1560`).
     - If the whole ship zone is solved, plays an extra `"welldone_shipdone"` message with `help.PlayNextAudioClip()` (`Book.cs:1541-1556`).
     - Adds `"last"` to `pageHistory` (`Book.cs:1561`).
  5. Calls `Game.SaveActive(Game.SaveMilestone.CorrectFates)` (`FateEditor.cs:715`), which writes the save file + `"Recent"` backup + timestamped `"CorrectFates"` backup (`Game.cs:289-302`).
  6. Returns `TakeOverResult.TakingOverBook` (`FateEditor.cs:716`).
- **Side effects when not locking (`list.Count != num`)**:
  1. Calls `Game.SaveActive(Game.SaveMilestone.EditFate)` (`FateEditor.cs:718`).
  2. May trigger `book.RunTutorial(BookTut.Kind.FatesCheck, recentlyEditedFaceId)` if `!helpedBookFatesCheck && !GetHasUnknowns(recentlyEditedFaceId)` (`FateEditor.cs:719-723`).
- **Note on `Tally` / `Office` victory checks**:
  - `TallyInsurance` triggers `Awards.CheckForKillerCaptain()` -> `Awards.Give(Awards.Id.KillerCaptain)` on entering `Idle` (`TallyInsurance.cs:16-19`).
  - `OfficeLogic.CheckVictory` checks `GetNumFatesCorrect() == Manifest.it.crewCount` when closing the book or at boot (`OfficeLogic.cs:535-542`).

### Live UI Refresh When a Remote Edit Arrives

- `Book.RefreshAll()` (`Book.cs:586-593`) refreshes the active page template + base template (`RefreshPage(Normal)`) and calls `RefreshPopup(popup, false)` for every popup on `popupStack` (`EditFate`, `ChooseFace`, `DefineTerm`, `MessagePanel` at `Book.cs:560-575`).
- **Gotcha 1 (`ListPanel` is NOT refreshed)**: `RefreshPopup` (`Book.cs:551-577`) skips `ListPanel`. If a remote player locks a crew member while the local player has the subject/killer picker `ListPanel` open, stale items stay visible until closed or rebuilt. If a remote `markedCorrect` change touches a face currently open in `ListPanel`, either close back to `EditFate` or allow `UpdateFateGuesses` / `RevealCorrectGuesses` to close popups.
- **Gotcha 2 (`FateEditor.faceData` reference caching)**: `FateEditor` caches a direct reference to `SaveData.FaceData` (`FateEditor.cs:782`). **Never** replace `SaveData.it.data` via `SetData()` while the book may be open — mutate existing `SaveData.FaceData` instances in place via `SaveData.it.face[id]`.
- **Gotcha 3 (bookmark cache)**: Changing `SaveData.it.general.bookBookmarkedCrewId` directly does not update `Bookmark.crewId` / `markedPages` / `markedMoments` — always call `bookmark.MarkCrewMember(id)` or `bookmark.Clear()` (`Bookmark.cs:30, 102`), then `Book.active.RefreshAll()`.

---

## 3. Deterministic Snapshot, Hashing & Re-Entrancy-Safe Application

### Compact Serializable Book + Fate Snapshot Fields

**Critical**: `SaveData.Quick` populates `data.faces`, `data.moments`, and `data.disasters` **lazily** on first indexer access (`SaveData.cs:1620-1686`). Always enumerate canonically via `Manifest.it.IterateCrews()` (sorted by `crew.id`), `Story.it.IterateAllMoments()` (sorted by `moment.id`), and `0..Story.it.disasterCount - 1` (sorted by `disaster.id`).

| Section | Fields | Sync / Hash? | Notes |
| --- | --- | --- | --- |
| **Faces** (60 entries, sorted by `id`) | `id`, `nameId` (normalize `null`/`""` -> `"unknown"`), `fateId` (normalize `null`/`""` -> `"unknown"`), `markedCorrect` | **YES** (sync + hash) | Authoritative deduction state. Exclude `clueWarning` (per-player UX counter, `FateEditor.cs:295, 313`). |
| **Moments** (sorted by `id`) | `id`, `visitCount` (or `visited` bool + count), `unlocked`, `revealedGhosts`, `revealedPageInBook` | **YES** (sync + hash) | Unlocks death pages, deck pins, unblurred faces (`BookContent.cs:817`), and pullable corpses (`MomentLogic.cs:463`). |
| **Disasters** (sorted by `id`) | `id`, `revealedChartInBook`, `revealedDisappearancesInBook` | **YES** (sync + hash) | Unlocks chapter charts, tallies, and disappearance pages (`BookContent.cs:186, 231, 236`). |
| **General (shared world/book)** | `era` (`0`..`3`, `SaveData.cs:776-785`), `inventory` (sorted distinct strings, e.g. `"watch"`, `"manifest"`), `officePawReady`, `officePackageReady`, `officeHaveRevealedBook`, `officeEndedOnce`, `playerFemale` (if shared) | **YES** (sync + hash) | `era` controls `UpdateFateGuesses` zone (`FateEditor.cs:654`), title congrats, final seal block, and Office scene load (`Game.cs:227`). |
| **Stats** (sorted by `id`) | Key-value `data.stats` (e.g. `zone-complete-ship`, `zone-complete-office`, `#dia-*`, quest bits) | **YES** (selective or sorted) | `ShipEnder` checks `zone-complete-ship` (`ShipEnder.cs:26`). `UpdateZoneCompletion` recomputes zone completion (`SaveData.cs:299-316`). |
| **Book Bookmark** | `bookBookmarkedCrewId` (normalize `null` -> `""`) | Optional (per-player or shared) | Single shared bookmark slot in vanilla (`SaveData.cs:1200`). |
| **Local-only (exclude from hash)** | `playTime`, `lastVisitedMomentId`, `lastVisitedMomentExitPlayTime`, `exploringPlayerSpot*`, `momentPlayerSpot*`, `bookPageId`, `bookVisitedLastPage`, `helped*` tutorial flags, `clueWarning`, `diskDate` | **NO** | Diverge legitimately between peers; hashing these would cause false desyncs. |

### Canonical Apply Procedure & Re-Entrancy Guard

Use a scoped static re-entrancy counter (e.g. `int _applyDepth`, property `IsApplyingRemote => _applyDepth > 0`) wrapped in `try / finally`:

1. **Enter guard** (`_applyDepth++`). All outbound Harmony postfixes (`ApplyFaceChosen`, `OnListItemSelectSubject`, `OnListItemSelectedBody`, `OnListItemSelectedKiller`, `UpdateFateGuesses`, `MarkCrewMember`, `Clear`) early-return when `IsApplyingRemote`.
2. **Protect confirmed fates from stale overwrites**: For each incoming face entry, let `local = SaveData.it.face[entry.id]`:
   - If `local.markedCorrect && !entry.markedCorrect`: **reject overwrite** (monotone lock invariant; exception only on explicit `Rewind()` for `Story.Zone.Office` crews, `SaveData.cs:106-113`).
   - Otherwise mutate `local.nameId` (normalized), `local.fateId` (normalized), and `local.markedCorrect` **in place** (preserves `FateEditor.faceData` reference).
   - If an incoming entry is `markedCorrect = true`, also clear any *other* unlocked `FaceData` whose `nameId == entry.id` to `"unknown"` so no duplicate name assignment lingers.
3. **Apply moments, disasters, general flags, inventory, stats in place** using `SaveData.it.moment[id]`, `SaveData.it.disaster[id]`, `SaveData.it.general`, `SaveData.it.SetStat(...)`. Recompute `SaveData.it.UpdateZoneCompletion(Story.Zone.Ship)` and `Office` (`SaveData.cs:299-316`).
4. **Sync Bookmark (if shared)** via `bookmark.MarkCrewMember` / `bookmark.Clear` while inside the guard.
5. **Run validation / UI refresh**:
   - **If applying an authoritative remote lock batch** (`newlyLockedIds.Count > 0`): optionally call `Awards.Give(...)` (or suppress on guest if host-only achievements are desired), and if `Book.active != null && Book.active.isActiveAndEnabled` and not mid-reveal, call `Book.active.RevealCorrectGuesses(newlyLockedIds)` — OR simply call `Book.active.RefreshAll()` for silent catch-up on late join / reconnect.
   - **If applying a single non-locking remote edit**: do **not** call `Game.SaveActive` on guests (see Section 4); just call `Book.active.RefreshAll()` if the book is open.
6. **Exit guard** (`finally { _applyDepth--; }`).

### Gracefully Closing the Book When a Memory Starts

If a memory starts (e.g. remote-triggered `Game.LoadMomentScene(momentId)`) while the local player has the book open:
- Do **not** rely solely on `Game.instance.CloseBook()` (`Game.cs:379-388`) — it silently returns `false` if `!Book.canClose` (during `inAnim`, `bookTut.running`, `!bookVisitedLastPage`, or `flashing`, `Book.cs:35`).
- Safe forced close sequence before `LoadMomentScene` (or `ActivateScene` to play scene):
  1. If `Book.active != null`:
     - Access private `bookAnim`, `atomQueue`, `bookContent`, `skipNextBagCloseSound`, `bookTut`, and `CloseAllPopupsInstantly(bool)`.
     - Call `bookAnim.DisableAllTransitions()` (`BookAnim.cs:293-303`) so no `RenderTexture` stays bound to transition materials (`BookTransition.Finish`, `BookTransition.cs:184-211`).
     - Call `atomQueue.Clear()` (`Book.cs:1798`) and `bookContent.mod.Reset()` (`BookContent.cs:1161-1172`).
     - Call `bookAnim.EndInstantly()` if `bookAnim.isPlaying` (`BookAnim.cs:264-271`) — or clear `startTime = -1f` if skipping `OnAnimEnd` callbacks is safer.
     - Set `skipNextBagCloseSound = true` (`Book.cs:162-166`) if you don't want the bag sound during a cutscene transition.
     - Call `CloseAllPopupsInstantly(false)` (`Book.cs:887-900`).
  2. Call `Game.LoadMomentScene(momentId)` (`Game.cs:212-215`), which uses `LoadSceneMode.Single` and cleanly triggers `Book.OnDisable()` (`Book.cs:136-167`, clearing `Book.active = null`) and `BookAnim.OnDisable()` (`BookAnim.cs:52-56`, freeing `aTarget`/`bTarget`).

---

## 4. Save & Load System

### Path Resolution, Format & Encryption

- **Path resolution**: `private static string SaveData.GetFilepath(string id, string subDir = "")` (`SaveData.cs:695-704`):
  - Root directory: `Application.persistentDataPath` (no `SteamRemoteStorage` usage anywhere in `Assembly-CSharp`).
  - Optional subdirectory: `Path.Combine(persistentDataPath, subDir)` — only `"Backup"` is used (`SaveData.cs:725`).
  - Filename: `"ObraDinnSave-" + id + ".txt"` (`SaveData.cs:697, 703`).
  - Note: `CustomLogHandler` also writes `Application.persistentDataPath + "/output.log"` (`CustomLogHandler.cs:11`).
- **Save directory creation gotcha**: `SaveData.Save(string id)` calls `File.WriteAllText(filepath, ...)` directly (`SaveData.cs:494`) **without** calling `Directory.CreateDirectory`. Only `MakeBackup` creates its directory (`SaveData.cs:726-730`).
- **Profile slots** (`ProfilesMenu.cs:116-125`): 3 fixed slots: `"P1"`, `"P2"`, `"P3"`. Active slot ID is `public static string Settings.activeSaveId = "P1"` (`Settings.cs:202`).
- **Serialization & encryption format**:
  1. `SaveData.Data` (`general`, `inventory`, `moments`, `disasters`, `faces`, `stats`, `SaveData.cs:1435-1454`) is serialized to XML using `XmlSerializerHelper.SerializeObject` with **`ISO-8859-1`** encoding (`XmlSerializerHelper.cs:12-32`).
  2. Encrypted with `TeaEncryptor` (XXTEA variant, delta `2654435769U`, `6 + 52/n` rounds, UTF-8 bytes, Base64 output, `TeaEncryptor.cs:23-48`). Key in `SaveData.Container.unencryptedData` (`SaveData.cs:1532, 1537`) is `"d080-esca-m00-bosun".Substring(0, 8) + "d090-fate-m00-mate1".Substring(0, 8)` (16 chars: `"d080-escd090-fat"`).
  3. Wrapped in XML root `<ObraDinnSaveData>` (`SaveData.Container`, `SaveData.cs:1521-1567`): `version = 2` (`SaveData.kVersion`, `SaveData.cs:770`), `date` (`year/month/day/hour/minute/second`), `data` (Base64 ciphertext), and `dataHash` (lowercase MD5 hex of UTF-8 `data` with `"\u200c\u200b"` separators, `SaveData.cs:1544-1557`).
  4. On `Load(id)` failure, `SaveData.Load` catches any exception, calls `this.Reset()`, and returns `false` (`SaveData.cs:500-523`).
- **`SaveGuard`**: `public interface SaveGuard` (`SaveGuard.cs:4-9`, `bool canSave { get; }`) is **completely unused** anywhere in `Assembly-CSharp`.
- **`PlayerPrefs` / `Settings` gotcha**: `Settings.Save()` calls **`PlayerPrefs.DeleteAll()`** (`Settings.cs:138`) before writing `OutputMode`, `Volume`, `Monitor`, `InvertY`, `LookSpeedX`, `LookSpeedY`, `ActiveSave`, `Language` (`Settings.cs:139-147`). Two instances under the same OS user share Windows registry `PlayerPrefs`. `Settings.Load()` is called in `TitleRoot.Start()` (`TitleRoot.cs:14`) and `Settings.Save()` from `SettingsMenu.cs:218-294`.

### Autosave & Manual Save Triggers

All game autosaves funnel through `Game.SaveActive(Game.SaveMilestone milestone = Normal)` (`Game.cs:289-302`), which writes the active slot, makes a `"Recent"` backup, and adds `"EditFate"` or timestamped `"CorrectFates"` backups:

| Call Site | Milestone | Trigger |
| --- | --- | --- |
| `FateEditor.cs:715` | `CorrectFates` | 2 or 3 fates locked correct |
| `FateEditor.cs:718` | `EditFate` | Fate edited without locking |
| `Game.cs:170` | `Normal` | Opening Pause menu |
| `Game.cs:422` | `Normal` | `OnApplicationFocus(false)` |
| `GhostReveal.cs:173` | `Normal` | Exiting ghost-reveal sequence |
| `MomentLogic.cs:299` | `Normal` | Entering `MomentLogic.State.Music` |
| `MomentLogic.cs:656` | `Normal` | Returning from moment to exploring scene |
| `OfficeLogic.cs:145, 282, 420` | `Normal` | Office milestones (`Package`, `PawReady`, `WaitForCredits`) |
| `Tally.cs:91` | `Normal` | Finishing Tally mail scene (`era = 3`) |
| `ProfilesMenu.cs:204` | Direct `saveInfo.data.Save(id)` | Rewind confirmed on profile menu |
| `ProfilesMenu.cs:347-348, 352-353` | `MakeBackup` + `Copy`/`Delete` | Profile copy/delete ops |

### `SaveIsolation` Hook Points

1. **Test isolation (`--coop-save-dir=<path>`)**:
   - Prefix `SaveData.GetFilepath(string id, string subDir)` (`SaveData.cs:695`): rewrite root from `Application.persistentDataPath` to `<path>` (keeping `subDir` when non-empty), call `Directory.CreateDirectory(dir)`, and return `false` to skip original. Covers `Save`, `Load`, `CanLoad`, `MakeBackup`, `Copy`, `Delete`, `ProfilesMenu`, and `TitleRoot` in one place.
   - Prefix `Settings.Save()` and `Settings.Load()` (`Settings.cs:136, 151`) when `--coop-save-dir` is active (or override `ActiveSave` in memory) so `PlayerPrefs.DeleteAll()` never wipes the owner's real preferences/active slot.
   - Optional prefix on `CustomLogHandler` constructor (`CustomLogHandler.cs:9`) to redirect `output.log` if desired.
2. **Online co-op guest profile safety**:
   - Prefix `Game.SaveActive(Game.SaveMilestone)` (`Game.cs:289`): when connected as a co-op **guest**, skip saving (or redirect writes to an ephemeral session ID such as `"coop-session"` inside the isolated mod dir) so the guest's `P1`/`P2`/`P3` single-player slots are never overwritten.
   - Also guard `ProfilesMenu.ExecuteOp` / `ConfirmRewind` (or keep co-op sessions from setting `Settings.activeSaveId` to a real slot).
   - Host remains canonical save authority; late-joining guests receive an in-memory snapshot applied via the Section 3 procedure without touching disk.

---

## 5. Harmony Hook Candidates Table

| Target `Type.Method(args)` | File:Line | Hook Type | Intent | Gotchas |
| --- | --- | --- | --- | --- |
| `SaveData.GetFilepath(string id, string subDir)` | `SaveData.cs:695` | Prefix | Redirect all save/backup/copy/delete/profile paths to `--coop-save-dir=<path>`. | Must call `Directory.CreateDirectory` because `SaveData.Save` does not (`SaveData.cs:494`). Private static method. |
| `Settings.Save()` / `Settings.Load()` | `Settings.cs:136, 151` | Prefix | Prevent `PlayerPrefs.DeleteAll()` (`Settings.cs:138`) from clobbering owner registry prefs in dual-instance QA. | Keep `Settings.activeSaveId` in memory for isolated slots. |
| `Game.SaveActive(Game.SaveMilestone)` | `Game.cs:289` | Prefix | Suppress or redirect guest saves during online co-op; keep host authoritative. | Also hit by `OnApplicationFocus(false)` (`Game.cs:422`) and `Pause` (`Game.cs:170`). `SaveGuard` is unused. |
| `FateEditor.ApplyFaceChosen(FaceChooser.Choice, bool)` | `FateEditor.cs:42` | Postfix (via delegate/callback) | Emit identity edit delta for face assigned from Muster. | Actually mutates inside an async closure after `ShowFaceClueWarning` (`FateEditor.cs:48-67`)! Better to hook the compiler-generated callback or wrap `UpdateFateGuesses` + diff snapshot. |
| `FateEditor.OnListItemSelectSubject(ListPanel.Spec, ListPanel.Item)` | `FateEditor.cs:514` | Prefix/Postfix | Capture subject/nameId edit (and duplicate-face clear) for network sync. | Clears old face's `nameId` to `""` (`FateEditor.cs:531`) instead of `"unknown"`. Skip when `IsApplyingRemote`. |
| `FateEditor.OnListItemSelectedBody(ListPanel.Spec, ListPanel.Item)` | `FateEditor.cs:581` | Prefix/Postfix | Capture base `fateId` edit (only when leaf node `fate != null`). | Preserves `:killerId` when `fate.hasKiller` (`FateEditor.cs:589-592`). Skip when `IsApplyingRemote`. |
| `FateEditor.OnListItemSelectedKiller(ListPanel.Spec, ListPanel.Item)` | `FateEditor.cs:616` | Prefix/Postfix | Capture `:killerId` edit. | Calls `UpdateFateGuesses` right after (`FateEditor.cs:629`). Skip when `IsApplyingRemote`. |
| `FateEditor.UpdateFateGuesses(Book, string)` | `FateEditor.cs:639` | Prefix / Postfix | Central chokepoint for **all** fate edits & 2/3-fate locks (including Muster closure!). | Diffing `FaceData` before/after (or sending the edited `FaceData` + locked list) catches all 4 edit paths cleanly. Guard `IsApplyingRemote` and optionally gate `Awards.Give` on guests. Remember `num = 2` when `zoneUnsolvedCount == 4 \|\| 2` (`FateEditor.cs:657`). |
| `Bookmark.MarkCrewMember(string)` / `Bookmark.Clear()` | `Bookmark.cs:30, 102` | Postfix | Sync shared bookmark changes (if desired). | Skip when `IsApplyingRemote`; constructor also calls `MarkCrewMember` (`Bookmark.cs:15`). |
| `Book.RevealNewPages(string)` | `Book.cs:1191` | Postfix | Notify peers that `revealedPageInBook` / `revealedChartInBook` flipped true. | `momentData.revealedPageInBook` is set at line 1205; `disasterData.revealedChartInBook` at line 1229. |
| `Book.RevealCompleteChapter(string)` | `Book.cs:1268` | Postfix | Notify peers that `revealedDisappearancesInBook` flipped true. | Set at line 1278. |
| `Book.RefreshAll()` | `Book.cs:586` | Call site (no patch needed) | Refresh open book UI after applying remote state. | Does **not** rebuild an open `ListPanel` (`Book.cs:551-577`); handle stale picker items explicitly. |
| `Awards.Give(Awards.Id)` | `Awards.cs:10` | Prefix | Optional suppression in `--coop-save-dir` test instances / headless QA. | Calls `SteamUserStats.SetAchievement` + `StoreStats()` (`Awards.cs:23-24`). |
| `Game.LoadMomentScene(string)` | `Game.cs:212` | Prefix | Force-close animating/tutorial book safely before entering a memory. | `Book.CloseBook()` refuses when `!Book.canClose` (`Game.cs:382`, `Book.cs:35`). Call `DisableAllTransitions`, clear `atomQueue`, `mod.Reset()`, `CloseAllPopupsInstantly(false)`. |
