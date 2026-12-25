#!/usr/bin/env python3
"""
verify_maps_and_tables.py - Static cross-asset referential integrity & grid topology verifier.

Checks:
  1. Scene name & graphics quality normalization:
     - WemobaPatcher.cs must NOT rewrite "moba3_s" to dangling "moba3" (must be "moba3_new").
     - WemobaGraphicsQuality.cs must normalize "moba2_y", "map1_y", and "moba_y".
  2. TDR foreign-key mapping completeness:
     - All open modes (1v1/1, 3v3/1901, 1902, 1908, 1913, 1914) exist in MapDesc.json.
     - After rule remapping (1902/1914 -> 1901 for PVPNatureGrowthDesc; 1914 -> 1902 for
       PVPHeroLevelDesc / PvpEquallyDesc), 100% have valid primary keys.
  3. 1908 (moba4) spatial grid topology & symmetry:
     - Parse ref-assets-dump/maps/moba4/mapbytes.bytes (60-byte = 15xInt32 header, CellLen=10000).
     - Parse _aramPath5X/Y.._aramPath8X/Y and cannon-minion Y overrides from
       client-patch/runtime/WemobaSurrenderAndModeRules.cs.
     - Assert len(_aramPath7) == len(_aramPath8) == 7 and len(_aramPath5) == len(_aramPath6).
     - Assert every waypoint and cannon-minion spawn coordinate maps to walkable cell (val == 0).
"""

import json
import os
import re
import struct
import sys
from typing import Dict, List, Set, Tuple


TOOLS_DIR = os.path.dirname(os.path.abspath(__file__))
WEMOBA_LAN_ROOT = os.path.dirname(TOOLS_DIR)

PATCHER_CS = os.path.join(WEMOBA_LAN_ROOT, "client-patch", "patcher", "WemobaPatcher.cs")
GRAPHICS_QUALITY_CS = os.path.join(WEMOBA_LAN_ROOT, "client-patch", "runtime", "WemobaGraphicsQuality.cs")
SURRENDER_RULES_CS = os.path.join(WEMOBA_LAN_ROOT, "client-patch", "runtime", "WemobaSurrenderAndModeRules.cs")
TABLES_DIR = os.path.join(WEMOBA_LAN_ROOT, "ref-assets-dump", "tables")
MAP_DESC_JSON = os.path.join(TABLES_DIR, "MapDesc.json")
MOBA4_GRID_BYTES = os.path.join(WEMOBA_LAN_ROOT, "ref-assets-dump", "maps", "moba4", "mapbytes.bytes")


def check_scene_and_graphics_normalization() -> List[str]:
    errors: List[str] = []

    if not os.path.isfile(PATCHER_CS):
        errors.append(f"[SceneNorm] Missing file: {PATCHER_CS}")
    else:
        with open(PATCHER_CS, "r", encoding="utf-8") as f:
            patcher_src = f.read()
        # Check that "moba3_s" is NOT rewritten to dangling "moba3"
        m_bad = re.search(
            r's\s*==\s*"moba3_s"[\s\S]{0,120}?ins\.Operand\s*=\s*"moba3"\s*;',
            patcher_src,
        )
        if m_bad:
            errors.append(
                '[SceneNorm] WemobaPatcher.cs rewrites "moba3_s" to dangling "moba3" '
                '(expected "moba3_new")'
            )

    if not os.path.isfile(GRAPHICS_QUALITY_CS):
        errors.append(f"[SceneNorm] Missing file: {GRAPHICS_QUALITY_CS}")
    else:
        with open(GRAPHICS_QUALITY_CS, "r", encoding="utf-8") as f:
            gq_src = f.read()
        for token in ("moba2_y", "map1_y", "moba_y"):
            if f'"{token}"' not in gq_src:
                errors.append(
                    f'[SceneNorm] WemobaGraphicsQuality.cs does not normalize "{token}"'
                )

    return errors


def _load_table_mainland_ids(table_name: str) -> Set[int]:
    json_path = os.path.join(TABLES_DIR, f"{table_name}.json")
    if os.path.isfile(json_path):
        with open(json_path, "r", encoding="utf-8") as f:
            doc = json.load(f)
        return {int(r["iMainlandID"]) for r in doc.get("records", []) if "iMainlandID" in r}

    if TOOLS_DIR not in sys.path:
        sys.path.insert(0, TOOLS_DIR)
    import data_compiler as dc  # type: ignore

    assets = dc.load_tdr_text_assets(dc.DEFAULT_APK)
    raw = assets.get(table_name)
    if not raw:
        raise FileNotFoundError(f"TDR table {table_name} not found in {TABLES_DIR} or APK")
    reg = dc.BidirectionalTdrCompiler(dc.DEFAULT_CS_ROOT)
    doc = reg.decode_table_lossless(table_name, raw)
    return {int(r["iMainlandID"]) for r in doc.get("records", []) if "iMainlandID" in r}


def check_tdr_foreign_keys() -> List[str]:
    errors: List[str] = []

    if not os.path.isfile(MAP_DESC_JSON):
        return [f"[TDR-FK] Missing {MAP_DESC_JSON}"]

    with open(MAP_DESC_JSON, "r", encoding="utf-8") as f:
        map_desc = json.load(f)
    map_ids: Set[int] = {int(r["iID"]) for r in map_desc.get("records", []) if "iID" in r}

    # Open modes: 1v1 (1), 3v3 (1901), 1902, 1908, 1913, 1914
    open_modes = {
        "1v1": 1,
        "3v3": 1901,
        "1901": 1901,
        "1902": 1902,
        "1908": 1908,
        "1913": 1913,
        "1914": 1914,
    }
    for label, mid in open_modes.items():
        if mid not in map_ids:
            errors.append(f"[TDR-FK] Open mode {label} (MapDesc iID={mid}) missing in MapDesc.json")

    try:
        nature_ids = _load_table_mainland_ids("PVPNatureGrowthDesc")
        level_ids = _load_table_mainland_ids("PVPHeroLevelDesc")
        equally_ids = _load_table_mainland_ids("PvpEquallyDesc")
    except Exception as exc:
        return errors + [f"[TDR-FK] Failed to load TDR tables: {exc}"]

    # Rule mapping:
    # - PVPNatureGrowthDesc: 1901, 1902 -> 1901, 1914 -> 1901
    for mode_id in (1901, 1902, 1914):
        mapped = 1901 if mode_id in (1902, 1914) else mode_id
        if mapped not in nature_ids:
            errors.append(
                f"[TDR-FK] PVPNatureGrowthDesc missing primary key iMainlandID={mapped} (for mode {mode_id})"
            )

    # - PVPHeroLevelDesc & PvpEquallyDesc: 1 (1v1), 1902, 1908, 1913, 1914 -> 1902
    for mode_id in (1, 1902, 1908, 1913, 1914):
        mapped = 1902 if mode_id == 1914 else mode_id
        if mapped not in level_ids:
            errors.append(
                f"[TDR-FK] PVPHeroLevelDesc missing primary key iMainlandID={mapped} (for mode {mode_id})"
            )
        if mapped not in equally_ids:
            errors.append(
                f"[TDR-FK] PvpEquallyDesc missing primary key iMainlandID={mapped} (for mode {mode_id})"
            )

    return errors


def _parse_moba4_grid(grid_path: str) -> Tuple[int, int, int, bytes]:
    with open(grid_path, "rb") as f:
        raw = f.read()
    if len(raw) < 60:
        raise ValueError(f"Binary grid {grid_path} too short ({len(raw)} bytes, need >= 60-byte header)")
    # 60-byte header = 15 x Int32 LE: [0]=mapId(1908), [1]=cellLen(10000), [2]=rows(80), [3]=cols(313)
    hdr = struct.unpack_from("<15i", raw, 0)
    cell_len = hdr[1]
    rows = hdr[2]
    cols = hdr[3]
    vals = raw[60 : 60 + rows * cols]
    if len(vals) != rows * cols:
        raise ValueError(f"Expected {rows * cols} grid bytes in {grid_path}, got {len(vals)}")
    return cell_len, rows, cols, vals


def _parse_int_array(src: str, var_name: str) -> List[int]:
    m = re.search(rf"\b{re.escape(var_name)}\s*=\s*new\s+int\[\]\s*\{{([^}}]+)\}}", src)
    if not m:
        raise ValueError(f"Array {var_name} not found in {SURRENDER_RULES_CS}")
    return [int(x.strip()) for x in m.group(1).split(",") if x.strip()]


def check_moba4_grid_and_symmetry() -> List[str]:
    errors: List[str] = []

    if not os.path.isfile(MOBA4_GRID_BYTES):
        return [f"[Moba4Grid] Missing {MOBA4_GRID_BYTES}"]
    if not os.path.isfile(SURRENDER_RULES_CS):
        return [f"[Moba4Grid] Missing {SURRENDER_RULES_CS}"]

    cell_len, rows, cols, grid = _parse_moba4_grid(MOBA4_GRID_BYTES)
    if cell_len != 10000:
        errors.append(f"[Moba4Grid] Unexpected CellLen={cell_len} (expected 10000)")

    with open(SURRENDER_RULES_CS, "r", encoding="utf-8") as f:
        src = f.read()

    paths: Dict[int, Tuple[List[int], List[int]]] = {}
    for pid in (5, 6, 7, 8):
        xs = _parse_int_array(src, f"_aramPath{pid}X")
        ys = _parse_int_array(src, f"_aramPath{pid}Y")
        if len(xs) != len(ys):
            errors.append(f"[Moba4Grid] _aramPath{pid}X ({len(xs)}) != _aramPath{pid}Y ({len(ys)})")
        paths[pid] = (xs, ys)

    # Symmetry assertions
    if len(paths[7][0]) != 7 or len(paths[8][0]) != 7:
        errors.append(
            f"[Moba4Grid] Symmetry mismatch: len(_aramPath7)={len(paths[7][0])}, "
            f"len(_aramPath8)={len(paths[8][0])} (both must be 7)"
        )
    if len(paths[5][0]) != len(paths[6][0]):
        errors.append(
            f"[Moba4Grid] Symmetry mismatch: len(_aramPath5)={len(paths[5][0])}, "
            f"len(_aramPath6)={len(paths[6][0])} (must be equal)"
        )

    def check_point(label: str, x: int, y: int) -> None:
        col = x // cell_len
        row = y // cell_len
        if not (0 <= row < rows and 0 <= col < cols):
            errors.append(f"[Moba4Grid] {label} ({x}, {y}) -> ({col}, {row}) out of bounds ({cols}x{rows})")
            return
        val = grid[row * cols + col]
        if val != 0:
            errors.append(f"[Moba4Grid] {label} ({x}, {y}) -> ({col}, {row}) blocked: val={val} (expected 0)")

    for pid in (5, 6, 7, 8):
        xs, ys = paths[pid]
        for idx, (x, y) in enumerate(zip(xs, ys)):
            check_point(f"_aramPath{pid}[{idx}]", x, y)

    # Cannon minion spawn override coordinates (explicit X/Y for Blue Path6 & Red Path5)
    m_cannon_y = re.search(r"monster\.Y\s*=\s*(?:\(grp\.iMonsterNum\s*==\s*1\)\s*\?\s*)?(\d+)", src)
    m_blue_x = re.search(r"grp\.iSeekPathID\s*==\s*6[^\n;]*?monster\.X\s*=\s*(\d+)", src, re.S)
    m_red_x = re.search(r"grp\.iSeekPathID\s*==\s*5[^\n;]*?monster\.X\s*=\s*(\d+)", src, re.S)
    if m_cannon_y:
        cannon_y = int(m_cannon_y.group(1))
        red_x = int(m_red_x.group(1)) if m_red_x else paths[5][0][0]
        blue_x = int(m_blue_x.group(1)) if m_blue_x else paths[6][0][0]
        check_point("CannonSpawnRed", red_x, cannon_y)
        check_point("CannonSpawnBlue", blue_x, cannon_y)
    else:
        errors.append("[Moba4Grid] Cannon minion Y override expression not found in WemobaSurrenderAndModeRules.cs")

    return errors


def main() -> None:
    all_errors: List[str] = []
    checks = [
        ("Scene & Graphics Normalization", check_scene_and_graphics_normalization),
        ("TDR Foreign-Key Completeness", check_tdr_foreign_keys),
        ("1908 (moba4) Grid Topology & Symmetry", check_moba4_grid_and_symmetry),
    ]

    for title, fn in checks:
        errs = fn()
        if errs:
            print(f"[FAIL] {title}: {len(errs)} issue(s)")
            for e in errs:
                print(f"  - {e}")
            all_errors.extend(errs)
        else:
            print(f"[PASS] {title}")

    print("--------------------------------------------------------------------------------")
    if all_errors:
        print(f"SUMMARY: FAILED with {len(all_errors)} violation(s).")
        sys.exit(1)
    print("SUMMARY: ALL CHECKS PASSED (0 violations).")
    sys.exit(0)


if __name__ == "__main__":
    main()
