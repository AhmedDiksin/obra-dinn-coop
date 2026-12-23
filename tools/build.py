#!/usr/bin/env python3
"""Build ObraDinnCoop.dll targeting Unity 2017.4.37 / .NET 3.5 / mscorlib 2.0.0.0.

Usage:
    python3.12.exe tools/build.py [--no-deploy] [--config local/config.json]
"""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import re
import shutil
import subprocess
import sys
import urllib.request
import zipfile
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent

# Valve's 32-bit Steamworks SDK 1.64 redistributable, taken from the Steamworks.NET release. It is never
# committed. The mod loads it under its own name so it cannot be confused with the game's steam_api.dll.
STEAM_DLL_NAME = "steam_api_coop.dll"
STEAM_DLL_SHA256 = "fdafb7c65ec7d4182b42bf92cc8671c68e4dc547cc6e613899d2618a47eb65da"
STEAM_ZIP_URL = (
    "https://github.com/rlabrecque/Steamworks.NET/releases/download/2025.164.1/"
    "Steamworks.NET-Standalone_2025.164.1.zip"
)
STEAM_ZIP_MEMBER = "Windows-x86/steam_api.dll"


def load_config(config_path: Path) -> dict:
    if config_path.is_file():
        with config_path.open("r", encoding="utf-8") as f:
            return json.load(f)
    return {}


def find_tool(config: dict, config_key: str, exe_names: list[str], fallback_paths: list[str]) -> str | None:
    cfg_val = config.get(config_key)
    if cfg_val and Path(cfg_val).is_file():
        return str(cfg_val)
    for name in exe_names:
        found = shutil.which(name)
        if found:
            return found
    for fb in fallback_paths:
        if Path(fb).is_file():
            return fb
    return None


def ensure_steam_dll() -> Path:
    """Return the pinned Steam DLL in local/tools, downloading it on first use."""
    path = REPO_ROOT / "local" / "tools" / STEAM_DLL_NAME
    if not path.is_file():
        print(f"Downloading {STEAM_ZIP_URL}")
        with urllib.request.urlopen(STEAM_ZIP_URL, timeout=60) as resp:
            archive = zipfile.ZipFile(io.BytesIO(resp.read()))
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(archive.read(STEAM_ZIP_MEMBER))
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    if digest != STEAM_DLL_SHA256:
        raise RuntimeError(f"{path} has SHA-256 {digest}, expected {STEAM_DLL_SHA256}")
    return path


def find_dotnet_csc() -> list[str] | None:
    """Command for the Roslyn compiler inside the newest installed .NET SDK, if any."""
    dotnet = shutil.which("dotnet")
    if not dotnet:
        return None
    proc = subprocess.run([dotnet, "--list-sdks"], capture_output=True, text=True, check=False)
    for line in reversed(proc.stdout.splitlines()):
        m = re.match(r"^(\S+) \[(.+)\]$", line.strip())
        if m:
            csc = Path(m.group(2)) / m.group(1) / "Roslyn" / "bincore" / "csc.dll"
            if csc.is_file():
                return [dotnet, str(csc)]
    return None


def collect_sources(src_root: Path) -> list[str]:
    files = sorted(str(p) for p in src_root.rglob("*.cs") if p.is_file())
    if not files:
        raise RuntimeError(f"No C# source files found under {src_root}")
    return files


def collect_references(instances_dir: Path) -> list[str]:
    managed_dir = instances_dir / "base" / "ObraDinn_Data" / "Managed"
    bepinex_core_dir = instances_dir / "host" / "BepInEx" / "core"

    if not managed_dir.is_dir():
        raise RuntimeError(f"Managed directory not found: {managed_dir}")
    if not bepinex_core_dir.is_dir():
        raise RuntimeError(f"BepInEx core directory not found: {bepinex_core_dir}")

    refs: list[Path] = []
    required_managed = [
        "mscorlib.dll",
        "System.dll",
        "System.Core.dll",
        "System.Xml.dll",
        "Assembly-CSharp.dll",
        "Assembly-CSharp-firstpass.dll",
    ]
    for name in required_managed:
        p = managed_dir / name
        if not p.is_file():
            raise RuntimeError(f"Required managed reference missing: {p}")
        refs.append(p)

    # All UnityEngine*.dll modules (ensures Core, UI, IMGUI, ImageConversion, ScreenCapture, Physics, etc.)
    unity_dlls = sorted(managed_dir.glob("UnityEngine*.dll"))
    if not unity_dlls:
        raise RuntimeError(f"No UnityEngine*.dll found in {managed_dir}")
    refs.extend(unity_dlls)

    for name in ["BepInEx.dll", "0Harmony.dll"]:
        p = bepinex_core_dir / name
        if not p.is_file():
            raise RuntimeError(f"Required BepInEx reference missing: {p}")
        refs.append(p)

    return [str(p) for p in refs]


def check_assembly_refs(monodis: str | None, dll_path: Path) -> tuple[bool, str]:
    if monodis:
        cmd = [monodis, "--assemblyref", str(dll_path)]
    else:
        cmd = ["dotnet", "run", str(REPO_ROOT / "tools" / "asmrefs.cs"), "--", str(dll_path)]
    proc = subprocess.run(
        cmd,
        capture_output=True,
        text=True,
        check=False,
    )
    output = proc.stdout + ("\n" + proc.stderr if proc.stderr.strip() else "")
    if proc.returncode != 0:
        return False, f"monodis failed (exit {proc.returncode}):\n{output}"

    # Parse blocks:
    # 1: Version=2.0.0.0
    #     Name=mscorlib
    mscorlib_versions: list[str] = []
    current_version: str | None = None
    bad_system_versions: list[str] = []

    for line in proc.stdout.splitlines():
        m_ver = re.match(r"^\s*\d+:\s*Version=(\S+)", line)
        if m_ver:
            current_version = m_ver.group(1)
            continue
        m_name = re.match(r"^\s*Name=(.+?)\s*$", line)
        if m_name and current_version is not None:
            name = m_name.group(1)
            if name == "mscorlib":
                mscorlib_versions.append(current_version)
            elif name in ("System", "System.Core", "System.Xml") and current_version.startswith("4."):
                bad_system_versions.append(f"{name} {current_version}")

    if not mscorlib_versions:
        return False, f"Could not find mscorlib reference in monodis output:\n{output}"

    bad_mscorlib = [v for v in mscorlib_versions if v != "2.0.0.0"]
    if bad_mscorlib or bad_system_versions:
        details = []
        if bad_mscorlib:
            details.append(f"invalid mscorlib versions: {bad_mscorlib} (expected ['2.0.0.0'])")
        if bad_system_versions:
            details.append(f"invalid .NET 4.x refs: {bad_system_versions}")
        return False, "Assembly ref verification FAILED: " + "; ".join(details) + "\n" + output

    return True, output


def compile_mcs(mcs: list[str], output_dll: Path, refs: list[str], sources: list[str]) -> subprocess.CompletedProcess:
    output_dll.parent.mkdir(parents=True, exist_ok=True)
    # Use a response file to avoid Windows command-line length limits.
    rsp_path = output_dll.parent / "build.rsp"
    lines = [
        "-target:library",
        "-noconfig",
        "-nostdlib",
        "-debug:portable",
        "-optimize+",
        "-langversion:3",
        "-warn:2",
        f'-out:"{output_dll}"',
    ]
    for r in refs:
        lines.append(f'-r:"{r}"')
    for s in sources:
        lines.append(f'"{s}"')
    rsp_path.write_text("\n".join(lines) + "\n", encoding="utf-8")

    # Try with -sdk:2 first; fall back cleanly without -sdk:2 if mcs rejects it with -nostdlib.
    cmd = [*mcs, f"@{rsp_path}"]
    return subprocess.run(cmd, capture_output=True, text=True, check=False)


def compile_csc35(csc: str, output_dll: Path, refs: list[str], sources: list[str]) -> subprocess.CompletedProcess:
    output_dll.parent.mkdir(parents=True, exist_ok=True)
    rsp_path = output_dll.parent / "build_csc35.rsp"
    lines = [
        "/target:library",
        "/noconfig",
        "/nostdlib+",
        "/debug:pdbonly",
        "/optimize+",
        f'/out:"{output_dll}"',
    ]
    for r in refs:
        lines.append(f'/r:"{r}"')
    for s in sources:
        lines.append(f'"{s}"')
    rsp_path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return subprocess.run([csc, f"@{rsp_path}"], capture_output=True, text=True, check=False)


def main() -> int:
    parser = argparse.ArgumentParser(description="Build and deploy ObraDinnCoop.dll")
    parser.add_argument("--config", type=Path, default=REPO_ROOT / "local" / "config.json")
    parser.add_argument("--no-deploy", action="store_true", help="Compile and verify only; do not copy to instances")
    parser.add_argument("--use-csc35", action="store_true", help="Force .NET Framework 3.5 csc.exe instead of Mono mcs")
    args = parser.parse_args()

    config = load_config(args.config)
    instances_dir = Path(config.get("instances_dir", REPO_ROOT / "local" / "instances"))
    src_root = REPO_ROOT / "src" / "ObraDinnCoop"
    output_dll = REPO_ROOT / "local" / "build" / "ObraDinnCoop.dll"

    sources = collect_sources(src_root)
    refs = collect_references(instances_dir)

    mcs = find_tool(
        config,
        "mono_mcs",
        ["mcs.bat", "mcs"],
        [r"D:\Mono\bin\mcs.bat", r"C:\Program Files\Mono\bin\mcs.bat", r"C:\Program Files (x86)\Mono\bin\mcs.bat"],
    )
    monodis = find_tool(
        config,
        "mono_monodis",
        ["monodis.exe", "monodis"],
        [r"D:\Mono\bin\monodis.exe", r"C:\Program Files\Mono\bin\monodis.exe", r"C:\Program Files (x86)\Mono\bin\monodis.exe"],
    )
    csc35 = find_tool(
        config,
        "csc35",
        [],
        [r"C:\Windows\Microsoft.NET\Framework64\v3.5\csc.exe", r"C:\Windows\Microsoft.NET\Framework\v3.5\csc.exe"],
    )

    dotnet_csc = find_dotnet_csc()
    if not monodis and not dotnet_csc:
        print("ERROR: neither monodis nor the .NET SDK found; cannot verify assembly references.", file=sys.stderr)
        return 2
    # mcs and Roslyn take the same options here.
    compiler = [mcs] if mcs else dotnet_csc

    print(f"Building {len(sources)} source files -> {output_dll}")
    print(f"Using {len(refs)} references from {instances_dir}")

    proc: subprocess.CompletedProcess | None = None
    compiler_used = ""

    if not args.use_csc35 and compiler:
        compiler_used = " ".join(compiler)
        proc = compile_mcs(compiler, output_dll, refs, sources)
        if proc.stdout.strip():
            print(proc.stdout.strip())
        if proc.stderr.strip():
            print(proc.stderr.strip(), file=sys.stderr)

        if proc.returncode == 0:
            ok, ref_out = check_assembly_refs(monodis, output_dll)
            if ok:
                print(f"OK: Compiled with {compiler_used}")
                print("--- monodis --assemblyref ---")
                print(ref_out.strip())
            else:
                print(f"WARNING: {ref_out}", file=sys.stderr)
                if csc35:
                    print(f"Falling back to .NET 3.5 compiler: {csc35}", file=sys.stderr)
                    compiler_used = csc35
                    proc = compile_csc35(csc35, output_dll, refs, sources)
                    if proc.stdout.strip():
                        print(proc.stdout.strip())
                    if proc.stderr.strip():
                        print(proc.stderr.strip(), file=sys.stderr)
                    if proc.returncode != 0:
                        return proc.returncode
                    ok2, ref_out2 = check_assembly_refs(monodis, output_dll)
                    if not ok2:
                        print(f"ERROR: {ref_out2}", file=sys.stderr)
                        return 3
                    print("--- monodis --assemblyref ---")
                    print(ref_out2.strip())
                else:
                    return 3
        else:
            print(f"ERROR: Compiler failed with exit code {proc.returncode}", file=sys.stderr)
            return proc.returncode
    elif csc35:
        compiler_used = csc35
        proc = compile_csc35(csc35, output_dll, refs, sources)
        if proc.stdout.strip():
            print(proc.stdout.strip())
        if proc.stderr.strip():
            print(proc.stderr.strip(), file=sys.stderr)
        if proc.returncode != 0:
            return proc.returncode
        ok, ref_out = check_assembly_refs(monodis, output_dll)
        if not ok:
            print(f"ERROR: {ref_out}", file=sys.stderr)
            return 3
        print(f"OK: Compiled with {compiler_used}")
        print("--- monodis --assemblyref ---")
        print(ref_out.strip())
    else:
        print("ERROR: No C# compiler found (Mono mcs, .NET SDK or .NET 3.5 csc.exe).", file=sys.stderr)
        return 2

    size = output_dll.stat().st_size
    print(f"Built artifact: {output_dll} ({size} bytes)")

    steam_dll = ensure_steam_dll()
    if not args.no_deploy:
        targets = [instances_dir / slot / "BepInEx" / "plugins" for slot in ("host", "client")]
        for extra in config.get("deploy_dirs", []):
            if extra:
                targets.append(Path(extra))
        for plugins_dir in targets:
            plugins_dir.mkdir(parents=True, exist_ok=True)
            dst = plugins_dir / output_dll.name
            shutil.copy2(output_dll, dst)
            shutil.copy2(steam_dll, plugins_dir / STEAM_DLL_NAME)
            print(f"Deployed -> {dst} (+ {STEAM_DLL_NAME})")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
