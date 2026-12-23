#!/usr/bin/env python3
"""Package a spoiler-free release zip for obra-dinn-coop.

Usage:
    python3.12.exe tools/package_release.py [--version 0.2.0] [--build] [--out-dir local/dist]
"""

from __future__ import annotations

import argparse
import hashlib
import re
import subprocess
import sys
import zipfile
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT / "tools"))

import build as build_mod  # noqa: E402


def build_readme_txt(version: str) -> str:
    return (
        f"obra-dinn-coop v{version}\n"
        "========================\n"
        "\n"
        "Online two-player co-op investigation mod for Return of the Obra Dinn\n"
        "(Unity 2017.4.37 x86 Mono, BepInEx 5 + Harmony).\n"
        "\n"
        "INSTALL\n"
        "-------\n"
        "1. Own a legitimate PC copy of Return of the Obra Dinn (tested on v1.2.122).\n"
        "2. Install BepInEx 5 win_x86 (32-bit, tested with v5.4.23.6) into the game\n"
        "   folder and launch the game once so BepInEx initializes.\n"
        "3. Extract this zip into your game folder so these files are placed at:\n"
        "     BepInEx/plugins/ObraDinnCoop.dll\n"
        "     BepInEx/plugins/steam_api_coop.dll   (Valve's Steamworks library)\n"
        "4. Launch the game normally.\n"
        "\n"
        "Optional launch arguments:\n"
        "  --coop-save-dir=<path>      Use an isolated save folder for co-op play.\n"
        "  --coop-bridge-port=<port>   Disabled by default (0). Only for automated QA.\n"
        "\n"
        "HOW TO PLAY OVER STEAM\n"
        "----------------------\n"
        "Both players need Steam running and logged in, and this mod installed at the\n"
        "same version. No IP addresses or port forwarding.\n"
        "\n"
        "1. Both players start the game first. Steam shows you as playing \"Spacewar\".\n"
        "2. Host:  open Co-op from the Title or Pause menu and invite your friend.\n"
        "3. Guest: open Co-op from the Title or Pause menu to join (or accept in Steam chat).\n"
        "\n"
        "Start the game BEFORE accepting. If it is closed, Steam opens the real Spacewar.\n"
        "If invites fail: the host chooses Copy Lobby Code, and the guest chooses\n"
        "Direct IP / Lobby Code... -> Join Clipboard (or Enter IP or Lobby Code...).\n"
        "To turn Steam off: BepInEx/config/com.obra-dinn-coop.mod.cfg, Enabled = false.\n"
        "\n"
        "HOW TO PLAY OVER DIRECT IP\n"
        "--------------------------\n"
        "Host:  Title / Pause -> Co-op -> Direct IP / Lobby Code... -> Host UDP.\n"
        "Guest: Title / Pause -> Co-op -> Direct IP / Lobby Code... -> Join.\n"
        "\n"
        "Connectivity: Works over LAN, Tailscale/ZeroTier (recommended), or by\n"
        "forwarding UDP port 27777 on the Host's router.\n"
        "\n"
        "CONTROLS\n"
        "--------\n"
        "  Title / Pause -> Co-op  Open native Co-op menu (controller friendly)\n"
        "  R3 / F                  Follow partner's Logbook page on command\n"
        "  L3 / G                  Drop a 3D clue ping\n"
        "  T                       Quick chat on keyboard (Enter send, Esc cancel)\n"
        "  F9                      Toggle top-right corner HUD pill\n"
        "\n"
        "LICENSE\n"
        "-------\n"
        "MIT License - see LICENSE.txt included in this archive.\n"
    )


def verify_bridge_default_disabled(coop_config_path: Path) -> None:
    if not coop_config_path.is_file():
        raise RuntimeError(f"CoopConfig.cs not found: {coop_config_path}")
    text = coop_config_path.read_text(encoding="utf-8")

    # Ensure BridgePort auto-property has no non-zero initializer.
    prop_match = re.search(
        r"public\s+static\s+int\s+BridgePort\s*\{[^}]*\}(?:\s*=\s*([^;]+);)?",
        text,
    )
    if not prop_match:
        raise RuntimeError("Could not locate BridgePort property in CoopConfig.cs")
    init_val = prop_match.group(1)
    if init_val is not None and init_val.strip() != "0":
        raise RuntimeError(f"BridgePort must default to 0, found initializer: {init_val.strip()}")

    # Ensure Reset() explicitly assigns BridgePort = 0;
    if not re.search(r"\bBridgePort\s*=\s*0\s*;", text):
        raise RuntimeError("CoopConfig.cs does not explicitly reset BridgePort = 0;")

    # Ensure no non-zero unconditional assignment exists.
    assignments = re.findall(r"\bBridgePort\s*=\s*([^;]+);", text)
    for val in assignments:
        v = val.strip()
        if v not in ("0", "p"):
            raise RuntimeError(f"Unexpected BridgePort assignment in CoopConfig.cs: BridgePort = {v};")


def verify_dll_assembly_refs(dll_path: Path, config: dict) -> None:
    if not dll_path.is_file():
        raise RuntimeError(f"DLL not found: {dll_path}")

    monodis = build_mod.find_tool(
        config,
        "mono_monodis",
        ["monodis.exe", "monodis"],
        [
            r"D:\Mono\bin\monodis.exe",
            r"C:\Program Files\Mono\bin\monodis.exe",
            r"C:\Program Files (x86)\Mono\bin\monodis.exe",
        ],
    )
    ok, ref_out = build_mod.check_assembly_refs(monodis, dll_path)
    if not ok:
        raise RuntimeError(ref_out)

    # Extra strictness: reject ANY .NET 4.x assembly reference in the manifest.
    current_version: str | None = None
    bad_refs: list[str] = []
    for line in ref_out.splitlines():
        m_ver = re.match(r"^\s*\d+:\s*Version=(\S+)", line)
        if m_ver:
            current_version = m_ver.group(1)
            continue
        m_name = re.match(r"^\s*Name=(.+?)\s*$", line)
        if m_name and current_version is not None:
            name = m_name.group(1)
            if current_version.startswith("4."):
                bad_refs.append(f"{name} {current_version}")
    if bad_refs:
        raise RuntimeError(f"Release DLL contains forbidden .NET 4.x references: {bad_refs}\n{ref_out}")

    print("OK: assembly references verified (mscorlib 2.0.0.0, no .NET 4.x refs)")


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser(description="Package a spoiler-free obra-dinn-coop release zip")
    parser.add_argument("--version", default="0.2.0", help="Release version string (default: 0.2.0)")
    parser.add_argument("--build", action="store_true", help="Run tools/build.py --no-deploy first")
    parser.add_argument("--out-dir", type=Path, default=REPO_ROOT / "local" / "dist", help="Output directory")
    parser.add_argument("--config", type=Path, default=REPO_ROOT / "local" / "config.json")
    args = parser.parse_args()

    if args.build:
        build_script = REPO_ROOT / "tools" / "build.py"
        cmd = [sys.executable, str(build_script), "--no-deploy"]
        print(f"Running build: {' '.join(cmd)}")
        proc = subprocess.run(cmd, cwd=str(REPO_ROOT), check=False)
        if proc.returncode != 0:
            print(f"ERROR: build failed with exit code {proc.returncode}", file=sys.stderr)
            return proc.returncode

    config = build_mod.load_config(args.config)
    dll_path = REPO_ROOT / "local" / "build" / "ObraDinnCoop.dll"
    coop_config_path = REPO_ROOT / "src" / "ObraDinnCoop" / "CoopConfig.cs"
    license_path = REPO_ROOT / "LICENSE"

    if not license_path.is_file():
        print(f"ERROR: LICENSE file not found at {license_path}", file=sys.stderr)
        return 2

    try:
        verify_dll_assembly_refs(dll_path, config)
        verify_bridge_default_disabled(coop_config_path)
        print("OK: CoopConfig.BridgePort defaults to 0 (disabled in release builds)")
    except RuntimeError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 3

    out_dir: Path = args.out_dir if args.out_dir.is_absolute() else (REPO_ROOT / args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    zip_path = out_dir / f"ObraDinnCoop-v{args.version}.zip"

    readme_bytes = build_readme_txt(args.version).replace("\r\n", "\n").encode("utf-8")
    license_bytes = license_path.read_bytes()
    dll_bytes = dll_path.read_bytes()
    steam_bytes = build_mod.ensure_steam_dll().read_bytes()

    entries = [
        ("BepInEx/plugins/ObraDinnCoop.dll", dll_bytes),
        (f"BepInEx/plugins/{build_mod.STEAM_DLL_NAME}", steam_bytes),
        ("LICENSE.txt", license_bytes),
        ("README.txt", readme_bytes),
    ]

    with zipfile.ZipFile(zip_path, mode="w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for arcname, data in entries:
            info = zipfile.ZipInfo(filename=arcname, date_time=(2026, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            zf.writestr(info, data)

    digest = sha256_file(zip_path)
    zip_size = zip_path.stat().st_size

    print(f"\nCreated release archive: {zip_path} ({zip_size} bytes)")
    print(f"SHA-256: {digest}")
    print("\nManifest:")
    with zipfile.ZipFile(zip_path, mode="r") as zf:
        infos = zf.infolist()
        if len(infos) != len(entries):
            raise RuntimeError(f"Expected exactly {len(entries)} zip entries, found {len(infos)}")
        for info in infos:
            print(
                f"  {info.filename:36s}  uncompressed={info.file_size:8d}  compressed={info.compress_size:8d}"
            )

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
