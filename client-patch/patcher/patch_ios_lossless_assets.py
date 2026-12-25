#!/usr/bin/env python3
"""
Cross-Platform Lossless Asset Backporter (iOS 1.21.1 IPA -> Android Unity 4.6.8p4 Res/*.bytes).

Read-only on source IPA and baseline APK. Rewrites target Texture2D objects in-place inside
SerializedFile v9 and repacks UnityWeb v3 with explicit 8-byte LZMA uncompressed size
(avoiding UnityPy's size=-1 bug that breaks Unity 4.6/4.7 LzmaDec).
"""

from __future__ import annotations

import argparse
import hashlib
import json
import lzma
import os
import struct
import sys
import zipfile
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path
from typing import Dict, List, Optional, Tuple

import numpy as np
from PIL import Image

KEEP_PVRTC5 = frozenset({
    "ice_021",
    "dazhaobing",
    "trail_021",
    "CFX_T_Anim7_Electricity",
    "electric_075",
})

FMT_RGB24 = 3
FMT_RGBA32 = 4
FMT_ARGB32 = 5
FMT_RGBA4444 = 13
FMT_PVRTC_RGB4 = 32
FMT_PVRTC_RGBA4 = 33
FMT_ETC_RGB4 = 34

FMT_NAMES = {
    3: "RGB24", 4: "RGBA32", 5: "ARGB32", 7: "RGB565", 13: "RGBA4444",
    32: "PVRTC_RGB4", 33: "PVRTC_RGBA4", 34: "ETC_RGB4",
}

PIPELINE_VERSION = "ios_lossless_v2_with_bindata"


def _read_cstr(buf: bytes, pos: int) -> Tuple[str, int]:
    end = buf.index(b"\x00", pos)
    return buf[pos:end].decode("utf-8", "ignore"), end + 1


def _read_len_str(buf: bytes, pos: int, bo: str) -> Tuple[str, int]:
    n = struct.unpack_from(bo + "i", buf, pos)[0]
    pos += 4
    return buf[pos : pos + n].decode("utf-8", "ignore"), pos + ((n + 3) & ~3)


def parse_unityweb(raw: bytes) -> Tuple[dict, bytes, List[Tuple[str, int, int]]]:
    p = 0
    sig, p = _read_cstr(raw, p)
    if sig != "UnityWeb":
        raise ValueError(f"Unsupported bundle signature: {sig}")
    stream_ver = struct.unpack_from(">I", raw, p)[0]; p += 4
    unity_ver, p = _read_cstr(raw, p)
    unity_rev, p = _read_cstr(raw, p)
    _, hdr_size, n_dl, level_cnt = struct.unpack_from(">IIII", raw, p); p += 16
    levels = [struct.unpack_from(">II", raw, p + i * 8) for i in range(level_cnt)]
    p += level_cnt * 8
    complete_sz, info_hdr_sz = struct.unpack_from(">II", raw, p); p += 8
    tail_pad = raw[p:hdr_size]
    lzma_stream = raw[hdr_size:]
    lzma_props = lzma_stream[:5]
    lzma_uncomp_sz = struct.unpack_from("<Q", lzma_stream, 5)[0]
    decomp = lzma.decompress(lzma_stream, format=lzma.FORMAT_ALONE)

    cnt = struct.unpack_from(">I", decomp, 0)[0]
    q = 4
    files: List[Tuple[str, int, int]] = []
    for _ in range(cnt):
        fn, q = _read_cstr(decomp, q)
        foff, fsz = struct.unpack_from(">II", decomp, q); q += 8
        files.append((fn, foff, fsz))
    hdr = {
        "sig": sig, "stream_ver": stream_ver, "unity_ver": unity_ver, "unity_rev": unity_rev,
        "hdr_size": hdr_size, "n_dl": n_dl, "level_cnt": level_cnt, "levels": levels,
        "complete_sz": complete_sz, "info_hdr_sz": info_hdr_sz, "tail_pad": tail_pad,
        "lzma_props": lzma_props, "lzma_uncomp_sz": lzma_uncomp_sz,
    }
    return hdr, decomp, files


def build_unityweb_v3(orig_hdr: dict, files_list: List[Tuple[str, bytes]]) -> bytes:
    cnt = len(files_list)
    dir_sz = 4 + sum(len(n.encode("utf-8")) + 1 + 8 for n, _ in files_list)
    first_off = (dir_sz + 3) & ~3
    cur = first_off
    offsets: List[int] = []
    for _, data in files_list:
        cur = (cur + 3) & ~3
        offsets.append(cur)
        cur += len(data)
    uncomp = bytearray(cur)
    struct.pack_into(">I", uncomp, 0, cnt)
    p = 4
    for (name, data), off in zip(files_list, offsets):
        nb = name.encode("utf-8") + b"\x00"
        uncomp[p : p + len(nb)] = nb; p += len(nb)
        struct.pack_into(">II", uncomp, p, off, len(data)); p += 8
        uncomp[off : off + len(data)] = data
    uncomp_bytes = bytes(uncomp)

    dict_sz = struct.unpack_from("<I", orig_hdr["lzma_props"], 1)[0]
    filters = [{"id": lzma.FILTER_LZMA1, "lc": 3, "lp": 0, "pb": 2, "dict_size": dict_sz}]
    comp_alone = lzma.compress(uncomp_bytes, format=lzma.FORMAT_ALONE, filters=filters)
    comp_raw = comp_alone[:5] + struct.pack("<Q", len(uncomp_bytes)) + comp_alone[13:]

    out = bytearray()
    out += orig_hdr["sig"].encode() + b"\x00"
    out += struct.pack(">I", orig_hdr["stream_ver"])
    out += orig_hdr["unity_ver"].encode() + b"\x00"
    out += orig_hdr["unity_rev"].encode() + b"\x00"
    comp_len = len(comp_raw)
    total_sz = orig_hdr["hdr_size"] + comp_len
    out += struct.pack(">IIII", total_sz, orig_hdr["hdr_size"], 1, 1)
    out += struct.pack(">II", comp_len, len(uncomp_bytes))
    out += struct.pack(">II", total_sz, first_off)
    out += orig_hdr["tail_pad"]
    if len(out) != orig_hdr["hdr_size"]:
        raise RuntimeError(f"UnityWeb header length mismatch: {len(out)} != {orig_hdr['hdr_size']}")
    out += comp_raw
    return bytes(out)


def parse_sf_v9(sf_bytes: bytes) -> dict:
    _, _, ver, doff = struct.unpack_from(">IIII", sf_bytes, 0)
    if ver != 9:
        raise ValueError(f"Expected SerializedFile v9, got {ver}")
    bo = ">" if sf_bytes[16] else "<"
    pos = sf_bytes.index(b"\x00", 20) + 1 + 4
    tcount = struct.unpack_from(bo + "i", sf_bytes, pos)[0]; pos += 4

    def skip_node(p: int) -> int:
        p = sf_bytes.index(b"\x00", p) + 1
        p = sf_bytes.index(b"\x00", p) + 1
        p += 20
        cc = struct.unpack_from(bo + "i", sf_bytes, p)[0]; pos_next = p + 4
        for _ in range(cc):
            pos_next = skip_node(pos_next)
        return pos_next

    for _ in range(tcount):
        pos = skip_node(pos + 4)
    big_id = struct.unpack_from(bo + "i", sf_bytes, pos)[0]; pos += 4
    ocount = struct.unpack_from(bo + "i", sf_bytes, pos)[0]; pos += 4

    objs = []
    texs: Dict[int, dict] = {}
    alpha_links: Dict[int, int] = {}
    for _ in range(ocount):
        ep = pos
        pid = struct.unpack_from(bo + ("q" if big_id else "i"), sf_bytes, pos)[0]
        pos += 8 if big_id else 4
        off, sz, tid, cid, is_dest = struct.unpack_from(bo + "IIihH", sf_bytes, pos)
        pos += 16
        objs.append((ep, pid, off, sz, tid, cid, is_dest))
        o = doff + off
        if cid == 28:
            tname, q = _read_len_str(sf_bytes, o, bo)
            w, h, csz, fmt_id = struct.unpack_from(bo + "iiii", sf_bytes, q)
            mip, is_read, read_allow, pad_b = struct.unpack_from("BBBB", sf_bytes, q + 16)
            img_cnt, tex_dim, filt, aniso, mip_bias, wrap, lm_fmt, cs, dlen = struct.unpack_from(
                bo + "iiiifiiii", sf_bytes, q + 20
            )
            px_off = q + 56
            texs[pid] = {
                "pid": pid, "name": tname, "w": w, "h": h, "fmt": fmt_id, "mip": bool(mip),
                "dlen": dlen, "px_off": px_off, "cs": cs, "wrap": wrap, "filt": filt,
                "sha256_16": hashlib.sha256(sf_bytes[px_off : px_off + dlen]).hexdigest()[:16],
            }
        elif cid == 21:
            _, p2 = _read_len_str(sf_bytes, o, bo)
            p2 += 8  # m_Shader PPtr
            kw_cnt = struct.unpack_from(bo + "i", sf_bytes, p2)[0]; p2 += 4
            for _ in range(kw_cnt):
                _, p2 = _read_len_str(sf_bytes, p2, bo)
            p2 += 4  # m_CustomRenderQueue
            te_cnt = struct.unpack_from(bo + "i", sf_bytes, p2)[0]; p2 += 4
            m_pid = a_pid = 0
            for _ in range(te_cnt):
                prop, p2 = _read_len_str(sf_bytes, p2, bo)
                tfid, tpid = struct.unpack_from(bo + "ii", sf_bytes, p2); p2 += 24
                if tfid == 0 and tpid != 0:
                    if prop == "_MainTex":
                        m_pid = tpid
                    elif prop in ("_AlphaTex", "_alphamask"):
                        a_pid = tpid
            if m_pid and a_pid:
                alpha_links[m_pid] = a_pid
    return {"bo": bo, "doff": doff, "big_id": big_id, "objs": objs, "texs": texs, "alpha_links": alpha_links}


def patch_sf_v9_by_pid(sf_bytes: bytes, sf_info: dict, pid_reps: Dict[int, Tuple[int, int, int, bool, bytes]]) -> bytes:
    bo, doff, big_id = sf_info["bo"], sf_info["doff"], sf_info["big_id"]
    new_data = bytearray()
    new_meta = bytearray(sf_bytes[:doff])
    for ep, pid, off, sz, tid, cid, is_dest in sf_info["objs"]:
        if len(new_data) % 8 != 0:
            new_data += b"\x00" * (8 - (len(new_data) % 8))
        new_off = len(new_data)
        obj_bytes = sf_bytes[doff + off : doff + off + sz]
        if cid == 28 and pid in pid_reps:
            nw, nh, nfmt, nmip, npix = pid_reps[pid]
            nlen = struct.unpack_from(bo + "i", obj_bytes, 0)[0]
            q = 4 + ((nlen + 3) & ~3)
            _, is_read, read_allow, pad_b = struct.unpack_from("BBBB", obj_bytes, q + 16)
            img_cnt, tex_dim, filt, aniso, mip_bias, wrap, lm_fmt, cs, old_dlen = struct.unpack_from(
                bo + "iiiifiiii", obj_bytes, q + 20
            )
            tail_after = obj_bytes[q + 56 + old_dlen :]
            rebuilt = bytearray(obj_bytes[:q])
            rebuilt += struct.pack(bo + "iiii", nw, nh, len(npix), nfmt)
            rebuilt += struct.pack("BBBB", 1 if nmip else 0, is_read, read_allow, pad_b)
            rebuilt += struct.pack(bo + "iiiifiiii", img_cnt, tex_dim, filt, aniso, mip_bias, wrap, lm_fmt, cs, len(npix))
            rebuilt += npix
            if len(npix) % 4 != 0:
                rebuilt += b"\x00" * (4 - (len(npix) % 4))
            if len(tail_after) > 3:
                rebuilt += tail_after
            obj_bytes = bytes(rebuilt)
        new_data += obj_bytes
        struct.pack_into(bo + "II", new_meta, ep + (8 if big_id else 4), new_off, len(obj_bytes))
    struct.pack_into(">I", new_meta, 4, doff + len(new_data))
    return bytes(new_meta) + bytes(new_data)


def decode_pvrtc4_rgb(raw_bytes: bytes, w: int, h: int) -> np.ndarray:
    bw, bh = max(2, w // 4), max(2, h // 4)
    packets = np.frombuffer(raw_bytes[: bw * bh * 8], dtype="<u4").reshape(bw * bh, 2)
    ys, xs = np.mgrid[0:bw, 0:bw]
    morton = np.zeros((bw, bw), dtype=np.int32)
    b = 0
    while (1 << b) < bw:
        morton |= (((ys >> b) & 1) << (2 * b)) | (((xs >> b) & 1) << (2 * b + 1))
        b += 1
    mod_bits = packets[morton, 0]
    col_word = packets[morton, 1]
    mode = (col_word & 1).astype(np.int32)

    def unpack_a(cw: np.ndarray) -> np.ndarray:
        opaque = ((cw >> 15) & 1).astype(bool)
        r_o = (cw >> 10) & 0x1F; g_o = (cw >> 5) & 0x1F; b_o = (cw >> 1) & 0x0F
        r_o = (r_o << 3) | (r_o >> 2); g_o = (g_o << 3) | (g_o >> 2); b_o = (b_o << 4) | b_o
        r_t = (cw >> 8) & 0x0F; g_t = (cw >> 4) & 0x0F; b_t = (cw >> 1) & 0x07
        r_t = (r_t << 4) | r_t; g_t = (g_t << 4) | g_t; b_t = (b_t << 5) | (b_t << 2) | (b_t >> 1)
        return np.stack([np.where(opaque, r_o, r_t), np.where(opaque, g_o, g_t), np.where(opaque, b_o, b_t)], axis=-1).astype(np.int32)

    def unpack_b(cw: np.ndarray) -> np.ndarray:
        opaque = ((cw >> 31) & 1).astype(bool)
        r_o = (cw >> 26) & 0x1F; g_o = (cw >> 21) & 0x1F; b_o = (cw >> 16) & 0x1F
        r_o = (r_o << 3) | (r_o >> 2); g_o = (g_o << 3) | (g_o >> 2); b_o = (b_o << 3) | (b_o >> 2)
        r_t = (cw >> 24) & 0x0F; g_t = (cw >> 20) & 0x0F; b_t = (cw >> 16) & 0x0F
        r_t = (r_t << 4) | r_t; g_t = (g_t << 4) | g_t; b_t = (b_t << 4) | b_t
        return np.stack([np.where(opaque, r_o, r_t), np.where(opaque, g_o, g_t), np.where(opaque, b_o, b_t)], axis=-1).astype(np.int32)

    ca, cb = unpack_a(col_word), unpack_b(col_word)
    py, px = np.arange(h), np.arange(w)
    by0 = ((py - 2) // 4) % bh; by1 = (by0 + 1) % bh; wy = ((py - 2) % 4)[:, None, None]
    bx0 = ((px - 2) // 4) % bw; bx1 = (bx0 + 1) % bw; wx = ((px - 2) % 4)[None, :, None]

    def bilerp(grid: np.ndarray) -> np.ndarray:
        c00, c10 = grid[by0[:, None], bx0[None, :]], grid[by0[:, None], bx1[None, :]]
        c01, c11 = grid[by1[:, None], bx0[None, :]], grid[by1[:, None], bx1[None, :]]
        return ((c00 * (4 - wx) + c10 * wx) * (4 - wy) + (c01 * (4 - wx) + c11 * wx) * wy) // 16

    ia, ib = bilerp(ca), bilerp(cb)
    shift = (((py % 4)[:, None] * 4 + (px % 4)[None, :]) * 2).astype(np.uint32)
    mval = ((mod_bits[(py // 4)[:, None], (px // 4)[None, :]] >> shift) & 3).astype(np.int32)
    pmode = mode[(py // 4)[:, None], (px // 4)[None, :]]
    wt = np.where(pmode == 0, np.array([0, 3, 5, 8])[mval], np.array([0, 4, 4, 8])[mval])[:, :, None]
    return np.clip((ia * (8 - wt) + ib * wt) // 8, 0, 255).astype(np.uint8)


def build_rgb24_mipchain(base_rgb: np.ndarray) -> bytes:
    parts = [base_rgb.tobytes()]
    h, w = base_rgb.shape[:2]
    img = Image.fromarray(base_rgb, mode="RGB")
    while w > 1 or h > 1:
        w, h = max(1, w // 2), max(1, h // 2)
        parts.append(np.asarray(img.resize((w, h), Image.LANCZOS), dtype=np.uint8).tobytes())
    return b"".join(parts)


def _process_one_bundle(args: Tuple[str, bytes, bytes, str]) -> Optional[dict]:
    rel, apk_raw, ipa_raw, out_file = args
    ahdr, abuf, afiles = parse_unityweb(apk_raw)
    _, ibuf, ifiles = parse_unityweb(ipa_raw)

    # Index ALL IPA textures by name (preserving duplicates like 32x32 vs 512x512 'circle')
    ipa_by_name: Dict[str, List[Tuple[dict, bytes]]] = {}
    for _, ioff, isz in ifiles:
        isf = ibuf[ioff : ioff + isz]
        iinfo = parse_sf_v9(isf)
        for it in iinfo["texs"].values():
            ipa_by_name.setdefault(it["name"], []).append((it, isf[it["px_off"] : it["px_off"] + it["dlen"]]))

    new_files: List[Tuple[str, bytes]] = []
    entries_log: List[dict] = []
    vram_old = vram_new = 0

    for fn, aoff, asz in afiles:
        asf = abuf[aoff : aoff + asz]
        ainfo = parse_sf_v9(asf)
        pid_reps: Dict[int, Tuple[int, int, int, bool, bytes]] = {}
        texs_by_name: Dict[str, List[dict]] = {}
        for at in ainfo["texs"].values():
            texs_by_name.setdefault(at["name"], []).append(at)

        for apid, at in ainfo["texs"].items():
            name = at["name"]
            if name not in ipa_by_name:
                continue
            cands = ipa_by_name[name]
            exact = [c for c in cands if c[0]["w"] == at["w"] and c[0]["h"] == at["h"]]
            if len(exact) == 1:
                it, ipix = exact[0]
            elif len(cands) == 1 and len(texs_by_name[name]) == 1:
                it, ipix = cands[0]
            else:
                continue
            is_lossless = (
                (it["fmt"] in (FMT_ARGB32, FMT_RGBA32, FMT_RGB24) and at["fmt"] in (FMT_ETC_RGB4, FMT_RGBA4444))
                or (it["w"] * it["h"] > at["w"] * at["h"] and it["fmt"] == FMT_RGBA32)
            )
            is_pvrtc5 = (name in KEEP_PVRTC5) and (it["fmt"] == FMT_PVRTC_RGB4) and (it["w"] * it["h"] > at["w"] * at["h"])
            if not is_lossless and not is_pvrtc5:
                continue

            if is_pvrtc5:
                rgb_base = decode_pvrtc4_rgb(ipix, it["w"], it["h"])
                npix = build_rgb24_mipchain(rgb_base) if at["mip"] else rgb_base.tobytes()
                pid_reps[apid] = (it["w"], it["h"], FMT_RGB24, at["mip"], npix)
                vram_old += at["dlen"]; vram_new += len(npix)
                entries_log.append({
                    "name": name, "pid": apid, "kind": "pvrtc5_rgb24",
                    "old": f"{at['w']}x{at['h']} {FMT_NAMES.get(at['fmt'], at['fmt'])}",
                    "new": f"{it['w']}x{it['h']} RGB24 mip={at['mip']}",
                    "sha256_16": hashlib.sha256(npix).hexdigest()[:16],
                })
                continue

            # Resolve exact _AlphaTex PathID via Material binding (fallback only to exact-size match)
            alpha_pid = ainfo["alpha_links"].get(apid, 0)
            if alpha_pid == 0 and (name + "_alpha") in texs_by_name:
                cands = [c for c in texs_by_name[name + "_alpha"] if c["w"] == at["w"] and c["h"] == at["h"]]
                if len(cands) == 1:
                    alpha_pid = cands[0]["pid"]

            if it["fmt"] in (FMT_ARGB32, FMT_RGBA32) and alpha_pid in ainfo["texs"]:
                # Strategy S2: keep Material/Shader untouched, write lossless RGB24 + RGB24 grayscale _AlphaTex
                al_t = ainfo["texs"][alpha_pid]
                arr = np.frombuffer(ipix[: it["w"] * it["h"] * 4], dtype=np.uint8).reshape(it["h"], it["w"], 4)
                if it["fmt"] == FMT_ARGB32:
                    rgb_px = arr[:, :, 1:4].tobytes()
                    a_px = np.repeat(arr[:, :, 0:1], 3, axis=-1).tobytes()
                else:
                    rgb_px = arr[:, :, 0:3].tobytes()
                    a_px = np.repeat(arr[:, :, 3:4], 3, axis=-1).tobytes()
                pid_reps[apid] = (it["w"], it["h"], FMT_RGB24, False, rgb_px)
                pid_reps[alpha_pid] = (it["w"], it["h"], FMT_RGB24, False, a_px)
                vram_old += at["dlen"] + al_t["dlen"]; vram_new += len(rgb_px) + len(a_px)
                entries_log.append({
                    "name": name, "pid": apid, "alpha_pid": alpha_pid, "kind": "s2_split_lossless",
                    "old": f"{at['w']}x{at['h']} {FMT_NAMES.get(at['fmt'], at['fmt'])}+A",
                    "new": f"{it['w']}x{it['h']} RGB24+RGB24_A",
                    "sha256_16": hashlib.sha256(rgb_px).hexdigest()[:16],
                    "alpha_sha256_16": hashlib.sha256(a_px).hexdigest()[:16],
                })
            else:
                # Direct lossless drop-in (ARGB32 / RGBA32 / RGB24, preserving exact mipmap chain from IPA)
                # For flare_134 where IPA has mip=True & APK mip=False, keeping IPA's exact (mip, ipix) is valid & crisp
                pid_reps[apid] = (it["w"], it["h"], it["fmt"], it["mip"], ipix)
                vram_old += at["dlen"]; vram_new += len(ipix)
                entries_log.append({
                    "name": name, "pid": apid, "kind": "direct_lossless",
                    "old": f"{at['w']}x{at['h']} {FMT_NAMES.get(at['fmt'], at['fmt'])}",
                    "new": f"{it['w']}x{it['h']} {FMT_NAMES.get(it['fmt'], it['fmt'])} mip={it['mip']}",
                    "sha256_16": hashlib.sha256(ipix).hexdigest()[:16],
                })

        if pid_reps:
            new_sf = patch_sf_v9_by_pid(asf, ainfo, pid_reps)
            # Independent self-verification of every patched SF before repacking
            vinfo = parse_sf_v9(new_sf)
            if len(vinfo["objs"]) != len(ainfo["objs"]):
                raise RuntimeError(f"{rel}: object count changed!")
            for v_ep, v_pid, v_off, v_sz, _, v_cid, _ in vinfo["objs"]:
                if v_pid in pid_reps:
                    nw, nh, nfmt, nmip, npix = pid_reps[v_pid]
                    vt = vinfo["texs"][v_pid]
                    if (vt["w"], vt["h"], vt["fmt"], vt["mip"], vt["dlen"]) != (nw, nh, nfmt, nmip, len(npix)):
                        raise RuntimeError(f"{rel} pid={v_pid}: texture header mismatch after patch")
                    if vt["sha256_16"] != hashlib.sha256(npix).hexdigest()[:16]:
                        raise RuntimeError(f"{rel} pid={v_pid}: pixel SHA-256 mismatch after patch")
            new_files.append((fn, new_sf))
        else:
            new_files.append((fn, asf))

    if not entries_log:
        return None

    repacked = build_unityweb_v3(ahdr, new_files)
    # Round-trip verify UnityWeb header & LZMA explicit uncompressed size
    rhdr, _, rfiles = parse_unityweb(repacked)
    if rhdr["lzma_uncomp_sz"] == 0xFFFFFFFFFFFFFFFF or rhdr["lzma_uncomp_sz"] <= 0:
        raise RuntimeError(f"{rel}: invalid LZMA uncompressed size {rhdr['lzma_uncomp_sz']}")
    if len(rfiles) != len(afiles):
        raise RuntimeError(f"{rel}: inner file count mismatch")

    os.makedirs(os.path.dirname(out_file), exist_ok=True)
    with open(out_file, "wb") as f:
        f.write(repacked)

    return {
        "arcname": "assets/" + rel,
        "local_path": out_file,
        "orig_bytes": len(apk_raw),
        "new_bytes": len(repacked),
        "sha256": hashlib.sha256(repacked).hexdigest(),
        "lzma_uncomp_sz": rhdr["lzma_uncomp_sz"],
        "vram_old": vram_old,
        "vram_new": vram_new,
        "textures": entries_log,
    }


def _file_fingerprint(path: str) -> str:
    st = os.stat(path)
    return f"{os.path.abspath(path)}:{st.st_size}:{int(st.st_mtime)}"


def main() -> int:
    ap = argparse.ArgumentParser(description="Backport lossless & screened high-res textures from iOS IPA to Android Res/*.bytes")
    ap.add_argument("--ipa", required=True, help="Read-only iOS 1.21.1 IPA path")
    ap.add_argument("--base-apk", required=True, help="Read-only Android baseline APK path")
    ap.add_argument("--out-dir", required=True, help="Output/cache directory for patched Res/*.bytes + manifest.json")
    ap.add_argument("--workers", type=int, default=min(8, os.cpu_count() or 4))
    ap.add_argument("--force", action="store_true", help="Ignore cache and rebuild all bundles")
    args = ap.parse_args()

    out_dir = Path(args.out_dir).resolve()
    manifest_path = out_dir / "manifest.json"
    bindata_script = Path(__file__).with_name("patch_ios_bindata_assets.py")
    self_sha = hashlib.sha256(
        Path(__file__).read_bytes() + (bindata_script.read_bytes() if bindata_script.is_file() else b"")
    ).hexdigest()[:16]
    cache_key = {
        "pipeline_version": PIPELINE_VERSION,
        "script_sha": self_sha,
        "ipa": _file_fingerprint(args.ipa),
        "base_apk": _file_fingerprint(args.base_apk),
    }

    if not args.force and manifest_path.is_file():
        try:
            cached = json.loads(manifest_path.read_text(encoding="utf-8"))
            if cached.get("cache_key") == cache_key and all(
                os.path.isfile(b["local_path"]) and hashlib.sha256(Path(b["local_path"]).read_bytes()).hexdigest() == b["sha256"]
                for b in cached.get("bundles", [])
            ):
                print(
                    f"[ios_lossless] Cache HIT ({len(cached['bundles'])} bundles, "
                    f"+{cached['total_bundle_delta_bytes']/1024/1024:.2f} MB APK, manifest={manifest_path})"
                )
                return 0
        except Exception:
            pass

    out_dir.mkdir(parents=True, exist_ok=True)
    jobs: List[Tuple[str, bytes, bytes, str]] = []
    with zipfile.ZipFile(args.ipa, "r") as zi, zipfile.ZipFile(args.base_apk, "r") as za:
        apk_set = set(za.namelist())
        for info in sorted(zi.infolist(), key=lambda x: x.filename):
            if not info.filename.startswith("Payload/gods.app/Data/Raw/Res/") or not info.filename.endswith(".bytes"):
                continue
            rel = info.filename[len("Payload/gods.app/Data/Raw/") :]
            if not (rel.startswith("Res/UI_BG_") or rel in ("Res/effect_high.bytes", "Res/effect_low.bytes") or rel.startswith("Res/char_")):
                continue
            apk_name = "assets/" + rel
            if apk_name not in apk_set:
                continue
            if za.getinfo(apk_name).CRC == info.CRC:
                continue
            out_file = str(out_dir / rel)
            jobs.append((rel, za.read(apk_name), zi.read(info.filename), out_file))

    results: List[dict] = []
    with ProcessPoolExecutor(max_workers=args.workers) as pool:
        for res in pool.map(_process_one_bundle, jobs):
            if res is not None:
                res["asset_kind"] = "unityweb_bundle"
                results.append(res)

    # Also backport lossless HUD / HP-bar / FastCall / built-in lightwarp & preview 32-hex bin/Data assets
    from patch_ios_bindata_assets import backport_bindata_32hex
    bindata_results = backport_bindata_32hex(args.ipa, args.base_apk, str(out_dir))
    results.extend(bindata_results)

    results.sort(key=lambda x: x["arcname"])
    total_orig = sum(b["orig_bytes"] for b in results)
    total_new = sum(b["new_bytes"] for b in results)
    total_tex = sum(len(b["textures"]) for b in results)
    manifest = {
        "cache_key": cache_key,
        "bundle_count": len(results),
        "res_bundle_count": len(results) - len(bindata_results),
        "bindata_count": len(bindata_results),
        "texture_count": total_tex,
        "total_orig_bytes": total_orig,
        "total_new_bytes": total_new,
        "total_bundle_delta_bytes": total_new - total_orig,
        "bundles": results,
    }
    manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False), encoding="utf-8")
    print(
        f"[ios_lossless] Built & verified {len(results)} entries "
        f"({len(results) - len(bindata_results)} Res/*.bytes + {len(bindata_results)} bin/Data 32-hex, {total_tex} textures): "
        f"{total_orig/1024/1024:.2f} MB -> {total_new/1024/1024:.2f} MB "
        f"(delta=+{(total_new-total_orig)/1024/1024:.2f} MB), manifest={manifest_path}"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
