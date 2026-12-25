#!/usr/bin/env python3
"""
Backport lossless Texture2D assets from iOS Data/resources.assets into Android
assets/bin/Data/<32-hex> single-object SerializedFile v9 files.

Covers:
  - 23 in-battle HP/MP/minion/progress bar textures (incl. _alpha)
  - 11 HUD/bar/FastCall textures (incl. FastCall_alpha via S2 split)
  - 2 built-in hero _DiffuseWarpTex lightwarp LUTs
  - 10 built-in xiongmao (incl. _alpha via S2 split) & MapScenePic 2 preview textures
"""

from __future__ import annotations

import hashlib
import math
import os
import struct
import zipfile
from typing import Dict, List, Tuple

import numpy as np

from patch_ios_lossless_assets import (
    FMT_ARGB32,
    FMT_ETC_RGB4,
    FMT_NAMES,
    FMT_RGB24,
    FMT_RGBA32,
    FMT_RGBA4444,
    parse_sf_v9,
    patch_sf_v9_by_pid,
)

BINDATA_TARGET_NAMES = frozenset({
    # In-battle HP / MP / minion / progress bars
    "DF_hero_hp_2", "enemy_hp", "enemy_hp_2", "enemy_hp_2_alpha",
    "hero_hp", "hero_hp_2", "hero_mp",
    "player_hp", "player_hp_2", "player_hp_2_alpha", "player_mp",
    "progress_bar_green", "progress_bar_green_alpha",
    "progress_bar_hd", "progress_bar_hd_alpha",
    "progress_bar_red", "progress_bar_red_alpha",
    "progress_bar_yellow", "progress_bar_yellow_alpha",
    "small_di", "small_di_alpha", "small_enemyteam", "small_myteam",
    # High-frequency HUD & bars
    "FastCall", "xiabianlan", "dingbulan-", "dingbulan-_alpha",
    "PVP_5v5_line", "PVP_5v5_line_alpha",
    "Moba_UIcommon_green", "Moba_UIcommon_green_alpha",
    "bg", "bg_alpha",
    # Built-in hero lightwarp LUTs
    "juggernaut_lightwarp_new_g+", "crystalmaiden_lightwarp",
    # Built-in xiongmao & level preview artworks
    "champions_xiongmao", "champions_xiongmao01", "champions_xiongmao02",
    "MapScenePic 2",
})

BINDATA_ALPHA_COMPANIONS = frozenset({"FastCall_alpha", "champions_xiongmao02_alpha"})


def _decode_rgba4444(raw: bytes, w: int, h: int) -> np.ndarray:
    u16 = np.frombuffer(raw[: w * h * 2], dtype="<u2").reshape(h, w)
    return np.stack(
        [((u16 >> 12) & 0xF) * 17, ((u16 >> 8) & 0xF) * 17, ((u16 >> 4) & 0xF) * 17, (u16 & 0xF) * 17],
        axis=-1,
    ).astype(np.uint8)


def _decode_argb32(raw: bytes, w: int, h: int) -> np.ndarray:
    a = np.frombuffer(raw[: w * h * 4], dtype=np.uint8).reshape(h, w, 4)
    return np.stack([a[:, :, 1], a[:, :, 2], a[:, :, 3], a[:, :, 0]], axis=-1)


def _psnr_rgba(a: np.ndarray, b: np.ndarray) -> float:
    diff = a.astype(np.float64) - b.astype(np.float64)
    mse = float(np.mean(diff * diff))
    return float("inf") if mse == 0.0 else 10.0 * math.log10(255.0 * 255.0 / mse)


def _match_by_psnr(at: dict, apix: bytes, cands: List[Tuple[dict, bytes]]) -> Tuple[dict, bytes]:
    if at["fmt"] != FMT_RGBA4444:
        raise RuntimeError(f"Ambiguous duplicate '{at['name']}' expects RGBA4444 for PSNR matching")
    a_rgba = _decode_rgba4444(apix, at["w"], at["h"])
    scored = []
    for it, ipix in cands:
        if it["fmt"] != FMT_ARGB32:
            continue
        i_rgba = _decode_argb32(ipix, it["w"], it["h"])
        scored.append((_psnr_rgba(i_rgba, a_rgba), it, ipix))
    scored.sort(key=lambda x: x[0], reverse=True)
    if not scored or scored[0][0] < 25.0:
        raise RuntimeError(f"PSNR match failed for '{at['name']}' {at['w']}x{at['h']}: best={scored[0][0] if scored else None}")
    if len(scored) > 1 and (scored[0][0] - scored[1][0]) < 10.0:
        raise RuntimeError(f"Ambiguous PSNR gap for '{at['name']}': {scored[0][0]:.2f} vs {scored[1][0]:.2f}")
    return scored[0][1], scored[0][2]


def _write_verified_sf9(
    arcname: str,
    orig_raw: bytes,
    ainfo: dict,
    pid: int,
    nw: int,
    nh: int,
    nfmt: int,
    nmip: bool,
    npix: bytes,
    out_file: str,
    old_desc: str,
    kind: str,
    tex_name: str,
    vram_old: int,
) -> dict:
    new_sf = patch_sf_v9_by_pid(orig_raw, ainfo, {pid: (nw, nh, nfmt, nmip, npix)})
    vinfo = parse_sf_v9(new_sf)
    vt = vinfo["texs"][pid]
    px_sha = hashlib.sha256(npix).hexdigest()[:16]
    if (vt["w"], vt["h"], vt["fmt"], vt["mip"], vt["dlen"]) != (nw, nh, nfmt, nmip, len(npix)):
        raise RuntimeError(f"{arcname}: Texture2D header verification failed")
    if vt["sha256_16"] != px_sha:
        raise RuntimeError(f"{arcname}: Texture2D pixel SHA-256 mismatch after patch")
    os.makedirs(os.path.dirname(out_file), exist_ok=True)
    with open(out_file, "wb") as f:
        f.write(new_sf)
    return {
        "arcname": arcname,
        "local_path": out_file,
        "asset_kind": "bindata_sf9",
        "orig_bytes": len(orig_raw),
        "new_bytes": len(new_sf),
        "sha256": hashlib.sha256(new_sf).hexdigest(),
        "sf_size": len(new_sf),
        "vram_old": vram_old,
        "vram_new": len(npix),
        "textures": [{
            "name": tex_name,
            "pid": pid,
            "kind": kind,
            "old": old_desc,
            "new": f"{nw}x{nh} {FMT_NAMES.get(nfmt, nfmt)} mip={nmip}",
            "sha256_16": px_sha,
        }],
    }


def backport_bindata_32hex(ipa_path: str, base_apk: str, out_dir: str) -> List[dict]:
    watch_all = BINDATA_TARGET_NAMES | BINDATA_ALPHA_COMPANIONS
    watch_bytes = [s.encode("utf-8") for s in watch_all]

    with zipfile.ZipFile(ipa_path, "r") as zi:
        res_raw = zi.read("Payload/gods.app/Data/resources.assets")
    rsf = parse_sf_v9(res_raw)
    ipa_by_name: Dict[str, List[Tuple[dict, bytes]]] = {}
    for t in rsf["texs"].values():
        if t["name"] in BINDATA_TARGET_NAMES and t["fmt"] in (FMT_RGB24, FMT_RGBA32, FMT_ARGB32):
            ipa_by_name.setdefault(t["name"], []).append((t, res_raw[t["px_off"] : t["px_off"] + t["dlen"]]))

    apk_items: Dict[str, List[Tuple[str, bytes, dict, dict]]] = {}
    with zipfile.ZipFile(base_apk, "r") as za:
        for info in sorted(za.infolist(), key=lambda x: x.filename):
            fn = info.filename
            if not fn.startswith("assets/bin/Data/"):
                continue
            rel = fn[len("assets/bin/Data/") :]
            if "/" in rel or len(rel) != 32:
                continue
            raw = za.read(fn)
            if len(raw) < 32 or struct.unpack_from(">I", raw, 8)[0] != 9:
                continue
            if not any(wb in raw for wb in watch_bytes):
                continue
            try:
                sf = parse_sf_v9(raw)
            except Exception:
                continue
            if len(sf["objs"]) != 1 or len(sf["texs"]) != 1:
                continue
            at = next(iter(sf["texs"].values()))
            if at["name"] in watch_all and at["fmt"] in (FMT_ETC_RGB4, FMT_RGBA4444):
                apk_items.setdefault(at["name"], []).append((fn, raw, sf, at))

    results: List[dict] = []
    for name in sorted(BINDATA_TARGET_NAMES):
        if name not in apk_items or name not in ipa_by_name:
            continue
        ipa_cands = ipa_by_name[name]
        alpha_name = name + "_alpha"
        alpha_apk = apk_items.get(alpha_name, [])

        for fn, araw, ainfo, at in apk_items[name]:
            exact = [c for c in ipa_cands if c[0]["w"] == at["w"] and c[0]["h"] == at["h"]]
            if len(exact) == 1:
                it, ipix = exact[0]
            elif len(exact) > 1:
                it, ipix = _match_by_psnr(at, araw[at["px_off"] : at["px_off"] + at["dlen"]], exact)
            elif len(ipa_cands) == 1 and len(apk_items[name]) == 1:
                it, ipix = ipa_cands[0]
            else:
                continue

            out_main = os.path.join(out_dir, fn)
            old_desc = f"{at['w']}x{at['h']} {FMT_NAMES.get(at['fmt'], at['fmt'])}"

            if it["fmt"] in (FMT_ARGB32, FMT_RGBA32) and alpha_name in BINDATA_ALPHA_COMPANIONS and len(alpha_apk) == 1:
                afn, a_araw, a_ainfo, a_at = alpha_apk[0]
                arr = np.frombuffer(ipix[: it["w"] * it["h"] * 4], dtype=np.uint8).reshape(it["h"], it["w"], 4)
                if it["fmt"] == FMT_ARGB32:
                    rgb_px = arr[:, :, 1:4].tobytes()
                    a_px = np.repeat(arr[:, :, 0:1], 3, axis=-1).tobytes()
                else:
                    rgb_px = arr[:, :, 0:3].tobytes()
                    a_px = np.repeat(arr[:, :, 3:4], 3, axis=-1).tobytes()
                results.append(_write_verified_sf9(
                    fn, araw, ainfo, at["pid"], it["w"], it["h"], FMT_RGB24, False, rgb_px,
                    out_main, old_desc, "bindata_s2_main", name, at["dlen"],
                ))
                results.append(_write_verified_sf9(
                    afn, a_araw, a_ainfo, a_at["pid"], it["w"], it["h"], FMT_RGB24, False, a_px,
                    os.path.join(out_dir, afn), f"{a_at['w']}x{a_at['h']} {FMT_NAMES.get(a_at['fmt'], a_at['fmt'])}",
                    "bindata_s2_alpha", alpha_name, a_at["dlen"],
                ))
            else:
                results.append(_write_verified_sf9(
                    fn, araw, ainfo, at["pid"], it["w"], it["h"], it["fmt"], it["mip"], ipix,
                    out_main, old_desc, "bindata_direct_lossless", name, at["dlen"],
                ))

    results.sort(key=lambda x: x["arcname"])
    return results
