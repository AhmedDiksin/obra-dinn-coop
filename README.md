# obra-dinn-coop

Online co-op investigation mod for **Return of the Obra Dinn** (Unity 2017.4.37 x86 Mono, BepInEx 5 + Harmony).

> **Work in progress.** Currently bootstrapping environment, isolated test tooling, and reverse-engineering documentation.

## Goals

- Two players explore the *Obra Dinn* together in real time with a 1-bit dithering-compatible remote investigator puppet and clue pings.
- Synchronized shared Logbook / Fates (live edits, identity/cause/killer sync, 3-fate confirmation locks, and full snapshot on late join).
- Synchronized *Memento Mortem* (Pocket Watch) memory transitions so both investigators experience flashbacks and inspect frozen dioramas together.
- Synchronized ship/world progression (boarding, trunk, Book & Watch pickup, doors, unlocked decks, discovered corpses).
- Direct IP:Port UDP networking (works over LAN, Tailscale/ZeroTier, or port forwarding) with a lightweight monochrome co-op overlay (`F8` menu, `G` ping clue, `T` quick chat).
- Automated multi-instance QA, network chaos testing, mutation twins, and a real 2-agent playthrough of the opening 10-15 minutes.

## Ground Rules

- **Code-only repository:** No game files, game assets, decompiled game source, credentials, or personal paths are ever committed. Every player must own their own copy of *Return of the Obra Dinn*.
- **Safe development:** Never modify the original game install or saves directly; use isolated hardlinked copies (`tools/setup_instances.py`).
- **License:** MIT (see [LICENSE](LICENSE)).
