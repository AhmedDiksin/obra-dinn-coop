#!/usr/bin/env python3
"""Provision isolated Return of the Obra Dinn test instances (host & client).

Reads defaults from <repo>/local/config.json (gitignored) and never modifies
the original game installation or saves. Immutable game files are hardlinked
from <instances_dir>/base into each slot when on the same volume, while
per-instance mutable files (boot.config, Steam settings overrides, BepInEx,
saves, logs) are always created as independent private files/directories.
"""

from __future__ import annotations

import argparse
import configparser
import hashlib
import json
import os
import shutil
import stat
import sys
import zipfile
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, List, Optional, Tuple


@dataclass(frozen=True)
class SlotSpec:
    name: str
    account_name: str
    steam_id: str
    listen_port: int


SLOTS: Tuple[SlotSpec, ...] = (
    SlotSpec(
        name="host",
        account_name="ObraHost",
        steam_id="76561198000000001",
        listen_port=47584,
    ),
    SlotSpec(
        name="client",
        account_name="ObraGuest",
        steam_id="76561198000000002",
        listen_port=47585,
    ),
)

BOOT_CONFIG_REL = Path("ObraDinn_Data/boot.config")
STEAM_SETTINGS_DIR_REL = Path("ObraDinn_Data/Plugins/steam_settings/settings")
BEPINEX_ROOT_FILES = {"winhttp.dll", "doorstop_config.ini", ".doorstop_version", "changelog.txt"}
PRIVATE_DIRS = ("saves", "logs", "BepInEx", "BepInEx/config", "BepInEx/plugins")
REQUIRED_SINGLE_INSTANCE_KEY = "single-instance="


def repo_root() -> Path:
    return Path(__file__).resolve().parent.parent


def load_config(config_path: Path) -> Dict[str, str]:
    if not config_path.is_file():
        return {}
    with config_path.open("r", encoding="utf-8") as fh:
        data = json.load(fh)
    if not isinstance(data, dict):
        raise ValueError(f"Expected JSON object in {config_path}")
    return {str(k): str(v) for k, v in data.items()}


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest().upper()


def is_within(child: Path, parent: Path) -> bool:
    try:
        child.resolve().relative_to(parent.resolve())
        return True
    except ValueError:
        return False


def assert_disjoint_dirs(source_dir: Path, instances_dir: Path) -> None:
    src = source_dir.resolve()
    inst = instances_dir.resolve()
    if src == inst or is_within(inst, src) or is_within(src, inst):
        raise ValueError(
            f"Safety refusal: instances dir ({inst}) and source dir ({src}) overlap."
        )


def remove_file_if_exists(path: Path) -> None:
    """Unlink target before writing so we never mutate a hardlink peer."""
    if path.exists() or path.is_symlink():
        if path.is_dir() and not path.is_symlink():
            shutil.rmtree(path)
        else:
            # Clear read-only bit on Windows if present
            try:
                os.chmod(path, stat.S_IWRITE | stat.S_IREAD)
            except OSError:
                pass
            path.unlink()


def write_private_bytes(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    remove_file_if_exists(path)
    with path.open("wb") as fh:
        fh.write(data)


def write_private_text(path: Path, text: str) -> None:
    write_private_bytes(path, text.encode("utf-8"))


def copy_private_file(src: Path, dst: Path) -> None:
    dst.parent.mkdir(parents=True, exist_ok=True)
    remove_file_if_exists(dst)
    shutil.copy2(src, dst)


def find_default_bepinex_zip(tools_dir: Optional[Path]) -> Optional[Path]:
    if not tools_dir or not tools_dir.is_dir():
        return None
    candidates = sorted(tools_dir.glob("BepInEx_win_x86_*.zip"))
    if not candidates:
        candidates = sorted(tools_dir.glob("BepInEx_x86_*.zip"))
    return candidates[-1] if candidates else None


def verify_source(
    source_dir: Path,
    expected_exe_sha256: str,
    base_dir: Optional[Path] = None,
) -> None:
    exe = source_dir / "ObraDinn.exe"
    if not exe.is_file():
        raise FileNotFoundError(f"Source executable not found: {exe}")

    actual_hash = sha256_file(exe)
    expected = expected_exe_sha256.upper()
    if actual_hash != expected:
        raise RuntimeError(
            f"Source ObraDinn.exe SHA-256 mismatch!\n"
            f"  Expected: {expected}\n"
            f"  Actual:   {actual_hash}"
        )

    boot_cfg = source_dir / BOOT_CONFIG_REL
    if not boot_cfg.is_file():
        raise FileNotFoundError(f"Source boot.config not found: {boot_cfg}")

    boot_text = boot_cfg.read_text(encoding="utf-8", errors="replace")
    if REQUIRED_SINGLE_INSTANCE_KEY not in boot_text:
        raise RuntimeError(
            f"Source boot.config appears modified (missing '{REQUIRED_SINGLE_INSTANCE_KEY}'): {boot_cfg}"
        )

    if base_dir is not None and (base_dir / BOOT_CONFIG_REL).is_file():
        base_boot = (base_dir / BOOT_CONFIG_REL).read_bytes()
        src_boot = boot_cfg.read_bytes()
        if base_boot != src_boot:
            raise RuntimeError(
                f"Base boot.config differs from source boot.config! "
                f"Check hardlink isolation immediately."
            )

    print(f"[OK] Source ObraDinn.exe SHA-256 matches: {actual_hash}")
    print(f"[OK] Source boot.config intact (contains '{REQUIRED_SINGLE_INSTANCE_KEY}').")


def count_files(root: Path) -> int:
    return sum(1 for p in root.rglob("*") if p.is_file())


def ensure_base_copy(
    source_dir: Path,
    base_dir: Path,
    expected_exe_sha256: str,
) -> None:
    expected = expected_exe_sha256.upper()
    base_exe = base_dir / "ObraDinn.exe"
    base_boot = base_dir / BOOT_CONFIG_REL
    src_boot = source_dir / BOOT_CONFIG_REL

    if base_dir.is_dir() and base_exe.is_file() and base_boot.is_file():
        if (
            sha256_file(base_exe) == expected
            and base_boot.read_bytes() == src_boot.read_bytes()
            and count_files(base_dir) == count_files(source_dir)
        ):
            print(f"[OK] Base instance already valid: {base_dir}")
            return
        print(f"[WARN] Base instance incomplete or stale; rebuilding {base_dir} ...")
        shutil.rmtree(base_dir)

    print(f"[INFO] Copying source into base instance: {base_dir}")
    base_dir.parent.mkdir(parents=True, exist_ok=True)
    shutil.copytree(source_dir, base_dir, copy_function=shutil.copy2)

    actual = sha256_file(base_exe)
    if actual != expected:
        raise RuntimeError(
            f"Copied base ObraDinn.exe SHA-256 mismatch: expected {expected}, got {actual}"
        )
    print(f"[OK] Base instance created ({count_files(base_dir)} files, hash verified).")


def is_private_base_relpath(rel_posix: str) -> bool:
    lower = rel_posix.lower()
    if lower == BOOT_CONFIG_REL.as_posix().lower():
        return True
    steam_prefix = STEAM_SETTINGS_DIR_REL.as_posix().lower() + "/"
    if lower.startswith(steam_prefix):
        return True
    if lower in {name.lower() for name in BEPINEX_ROOT_FILES}:
        return True
    for top in ("bepinex/", "saves/", "logs/"):
        if lower.startswith(top):
            return True
    return False


def link_or_copy(src: Path, dst: Path) -> str:
    dst.parent.mkdir(parents=True, exist_ok=True)
    remove_file_if_exists(dst)
    try:
        os.link(src, dst)
        return "hardlink"
    except OSError:
        shutil.copy2(src, dst)
        return "copy"


def strip_single_instance(raw_text: str) -> str:
    newline = "\r\n" if "\r\n" in raw_text else "\n"
    lines = raw_text.splitlines()
    kept = [line for line in lines if not line.strip().startswith(REQUIRED_SINGLE_INSTANCE_KEY)]
    return newline.join(kept) + (newline if raw_text.endswith(("\n", "\r\n")) or kept else "")


def extract_bepinex_zip(bepinex_zip: Path, slot_dir: Path) -> List[Path]:
    extracted: List[Path] = []
    slot_resolved = slot_dir.resolve()
    with zipfile.ZipFile(bepinex_zip, "r") as zf:
        for info in zf.infolist():
            if info.is_dir():
                target_dir = (slot_dir / info.filename).resolve()
                if not is_within(target_dir, slot_resolved):
                    raise ValueError(f"Unsafe zip directory path: {info.filename}")
                target_dir.mkdir(parents=True, exist_ok=True)
                continue

            target = (slot_dir / info.filename).resolve()
            if not is_within(target, slot_resolved):
                raise ValueError(f"Unsafe zip entry path: {info.filename}")
            with zf.open(info, "r") as src_fh:
                write_private_bytes(target, src_fh.read())
            extracted.append(target)
    return extracted


def configure_bepinex_cfg(cfg_path: Path) -> None:
    cfg = configparser.ConfigParser(interpolation=None)
    cfg.optionxform = str  # preserve exact BepInEx key casing

    if cfg_path.is_file():
        cfg.read(cfg_path, encoding="utf-8")

    if not cfg.has_section("Logging.Console"):
        cfg.add_section("Logging.Console")
    cfg.set("Logging.Console", "Enabled", "false")

    if not cfg.has_section("Logging.Disk"):
        cfg.add_section("Logging.Disk")
    cfg.set("Logging.Disk", "Enabled", "true")
    cfg.set("Logging.Disk", "WriteUnityLog", "true")

    from io import StringIO

    buf = StringIO()
    cfg.write(buf)
    write_private_text(cfg_path, buf.getvalue())


def assert_not_hardlinked_to_base(slot_file: Path, base_file: Optional[Path]) -> None:
    st_slot = slot_file.stat()
    if base_file is not None and base_file.exists():
        if os.path.samefile(slot_file, base_file):
            raise RuntimeError(
                f"Hardlink isolation violation: {slot_file} shares inode with {base_file}"
            )
    if st_slot.st_nlink > 1:
        raise RuntimeError(
            f"Hardlink isolation violation: private file {slot_file} has st_nlink={st_slot.st_nlink}"
        )


def provision_slot(
    base_dir: Path,
    slot_dir: Path,
    spec: SlotSpec,
    bepinex_zip: Path,
    force: bool,
) -> None:
    if force and slot_dir.exists():
        print(f"[INFO] Removing existing slot (--force-reprovision): {slot_dir}")
        shutil.rmtree(slot_dir)

    if slot_dir.exists() and not force:
        print(f"[INFO] Slot already exists, refreshing private files: {slot_dir}")
    else:
        slot_dir.mkdir(parents=True, exist_ok=True)

    linked = 0
    copied = 0
    for src_path in sorted(base_dir.rglob("*")):
        if not src_path.is_file():
            continue
        rel = src_path.relative_to(base_dir)
        rel_posix = rel.as_posix()
        if is_private_base_relpath(rel_posix):
            continue
        dst_path = slot_dir / rel
        if not dst_path.exists() or force:
            mode = link_or_copy(src_path, dst_path)
            if mode == "hardlink":
                linked += 1
            else:
                copied += 1

    # Private directories
    for rel_dir in PRIVATE_DIRS:
        (slot_dir / rel_dir).mkdir(parents=True, exist_ok=True)

    # Private boot.config with single-instance= removed
    base_boot = base_dir / BOOT_CONFIG_REL
    slot_boot = slot_dir / BOOT_CONFIG_REL
    updated_boot = strip_single_instance(base_boot.read_text(encoding="utf-8", errors="replace"))
    write_private_text(slot_boot, updated_boot)
    assert_not_hardlinked_to_base(slot_boot, base_boot)

    # Private steam_settings/settings/* overrides if present in base
    base_steam_dir = base_dir / STEAM_SETTINGS_DIR_REL
    steam_overridden: List[Path] = []
    if base_steam_dir.is_dir():
        slot_steam_dir = slot_dir / STEAM_SETTINGS_DIR_REL
        slot_steam_dir.mkdir(parents=True, exist_ok=True)
        for src_file in sorted(base_steam_dir.iterdir()):
            if src_file.is_file():
                dst_file = slot_steam_dir / src_file.name
                copy_private_file(src_file, dst_file)
                assert_not_hardlinked_to_base(dst_file, src_file)

        overrides = {
            "account_name.txt": f"{spec.account_name}\n",
            "user_steam_id.txt": f"{spec.steam_id}\n",
            "listen_port.txt": f"{spec.listen_port}\n",
        }
        for filename, content in overrides.items():
            target = slot_steam_dir / filename
            write_private_text(target, content)
            base_peer = base_steam_dir / filename
            assert_not_hardlinked_to_base(target, base_peer if base_peer.exists() else None)
            steam_overridden.append(target)

    # Unpack BepInEx privately into slot
    extracted = extract_bepinex_zip(bepinex_zip, slot_dir)
    for f in extracted:
        assert_not_hardlinked_to_base(f, base_dir / f.relative_to(slot_dir))

    # Configure BepInEx logging (disk on, console off)
    bep_cfg = slot_dir / "BepInEx" / "config" / "BepInEx.cfg"
    configure_bepinex_cfg(bep_cfg)
    assert_not_hardlinked_to_base(bep_cfg, None)

    print(
        f"[OK] Slot '{spec.name}' provisioned at {slot_dir} "
        f"(linked={linked}, copied={copied}, bepinex_files={len(extracted)}, "
        f"steam_overrides={len(steam_overridden)}, steam_id={spec.steam_id}, port={spec.listen_port})"
    )


def parse_args(argv: Optional[List[str]] = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Provision isolated hardlinked Return of the Obra Dinn test instances."
    )
    parser.add_argument(
        "--config",
        type=Path,
        default=repo_root() / "local" / "config.json",
        help="Path to local JSON config (default: <repo>/local/config.json).",
    )
    parser.add_argument("--source", type=Path, help="Override source_game_dir.")
    parser.add_argument("--instances-dir", type=Path, help="Override instances_dir.")
    parser.add_argument("--bepinex-zip", type=Path, help="Path to BepInEx 5 win_x86 zip.")
    parser.add_argument("--expected-exe-sha256", help="Override expected ObraDinn.exe SHA-256.")
    parser.add_argument(
        "--verify-source",
        action="store_true",
        help="Verify source ObraDinn.exe SHA-256 and boot.config are untouched and exit.",
    )
    parser.add_argument(
        "--force-reprovision",
        action="store_true",
        help="Delete and recreate host and client slots from base.",
    )
    return parser.parse_args(argv)


def main(argv: Optional[List[str]] = None) -> int:
    args = parse_args(argv)
    cfg = load_config(args.config)

    source_raw = args.source or cfg.get("source_game_dir")
    if not source_raw:
        print("[ERROR] Missing source_game_dir (set in local/config.json or pass --source).", file=sys.stderr)
        return 2
    source_dir = Path(source_raw)

    expected_sha = args.expected_exe_sha256 or cfg.get("expected_exe_sha256")
    if not expected_sha:
        print("[ERROR] Missing expected_exe_sha256 (set in local/config.json or pass --expected-exe-sha256).", file=sys.stderr)
        return 2

    instances_raw = args.instances_dir or cfg.get("instances_dir")
    instances_dir = Path(instances_raw) if instances_raw else repo_root() / "local" / "instances"
    base_dir = instances_dir / "base"

    if args.verify_source:
        verify_source(source_dir, expected_sha, base_dir=base_dir if base_dir.is_dir() else None)
        return 0

    assert_disjoint_dirs(source_dir, instances_dir)
    verify_source(source_dir, expected_sha)

    tools_dir = Path(cfg["tools_dir"]) if cfg.get("tools_dir") else repo_root() / "local" / "tools"
    bepinex_zip = args.bepinex_zip or find_default_bepinex_zip(tools_dir)
    if not bepinex_zip or not bepinex_zip.is_file():
        print(
            f"[ERROR] BepInEx win_x86 zip not found (checked {tools_dir}; pass --bepinex-zip).",
            file=sys.stderr,
        )
        return 2

    print(f"[INFO] Using BepInEx archive: {bepinex_zip}")
    ensure_base_copy(source_dir, base_dir, expected_sha)

    for spec in SLOTS:
        provision_slot(
            base_dir=base_dir,
            slot_dir=instances_dir / spec.name,
            spec=spec,
            bepinex_zip=bepinex_zip,
            force=args.force_reprovision,
        )

    # Final safety verification that source remained untouched
    verify_source(source_dir, expected_sha, base_dir=base_dir)
    print("[DONE] All instances provisioned cleanly.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
