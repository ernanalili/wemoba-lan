#!/usr/bin/env python3
"""
hdscenes_textures.py — 《全民超神》HDScenes.unity3d 贴图清单盘点、PNG 导出与 2× 超分安卓高画质重封工具。

支持子命令：
  1. inspect : 列出 HDScenes.unity3d（或直接从 --apk 读取）内部全部场景子文件与 Texture2D 清单、格式与分辨率统计。
               内置「UnityPy 优先 + 纯标准库 Unity 4.7 SerializedFile v9 二进制回退引擎」，即使未安装 UnityPy 也可开箱运行！
  2. export  : 将核心地图贴图（默认自动排除烘焙 Lightmap 与 <256px 粒子小遮罩，也支持 --all 全量导出）导出为 PNG，
               并生成带精确 (serialized_file, path_id) 映射的 manifest.json 供 2× 超分后无冲突重封。
  3. repack  : 读取 2× 超分后的 PNG 目录与 manifest.json，按指定安卓原生高画质格式（ETC2_RGB4 / ETC2_RGBA8 / AUTO_ETC2 / RGBA32）
               写回生成新的 HDScenes.unity3d（绝不原地覆盖输入文件）。

前置依赖说明：
  - inspect 子命令：仅需 Python 3.8+ 标准库（lzma, struct, zipfile, json, csv）。
  - export / repack 子命令（涉及 ETC1 解码与 ETC2 硬件纹理编码）：
      pip install UnityPy Pillow
    （UnityPy >= 1.10 会自动安装 texture2ddecoder 与 etcpak 编解码扩展；在未装 UnityPy 但已装 Pillow 的环境下，
      export 支持加 --uncompressed-only 先导出包内未采用 ETC 块压缩的 ARGB32/RGBA4444 贴图做连通性验证。）
"""

from __future__ import annotations

import argparse
import csv
import hashlib
import io
import json
import lzma
import os
import re
import struct
import sys
import zipfile
from collections import Counter, defaultdict
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Tuple

HDSCENES_APK_ENTRY = "assets/Res/HDScenes.unity3d"

TEX_FORMATS: Dict[int, str] = {
    1: "Alpha8",
    2: "ARGB4444",
    3: "RGB24",
    4: "RGBA32",
    5: "ARGB32",
    7: "RGB565",
    9: "R16",
    10: "DXT1",
    12: "DXT5",
    13: "RGBA4444",
    14: "BGRA32",
    30: "PVRTC_RGB2",
    31: "PVRTC_RGBA2",
    32: "PVRTC_RGB4",
    33: "PVRTC_RGBA4",
    34: "ETC_RGB4",
    35: "ATC_RGB4",
    36: "ATC_RGBA8",
    41: "EAC_R",
    42: "EAC_R_SIGNED",
    43: "EAC_RG",
    44: "EAC_RG_SIGNED",
    45: "ETC2_RGB4",
    46: "ETC2_RGB4_PUNCHTHROUGH_ALPHA",
    47: "ETC2_RGBA8",
    48: "ASTC_RGB_4x4",
    54: "ASTC_RGBA_4x4",
}

NAME_TO_TEX_FORMAT: Dict[str, int] = {v.upper(): k for k, v in TEX_FORMATS.items()}

try:
    import UnityPy  # type: ignore
    HAS_UNITYPY = True
except ImportError:
    UnityPy = None  # type: ignore
    HAS_UNITYPY = False

try:
    from PIL import Image  # type: ignore
    HAS_PILLOW = True
except ImportError:
    Image = None  # type: ignore
    HAS_PILLOW = False


def classify_texture_role(name: str) -> str:
    n = name.lower()
    if n.startswith("lightmap"):
        return "lightmap"
    if n.startswith("ground_"):
        return "ground"
    if any(
        k in n
        for k in (
            "building",
            "floor",
            "dalongdian",
            "xiaolongdian",
            "xiaoguaidian",
            "statue",
            "pillar",
            "zhanlan",
            "bridge",
            "tower",
            "wall",
            "object",
            "vestige",
            "stonemark",
            "5v5_hd_all",
        )
    ):
        return "building_props"
    if any(
        k in n
        for k in ("plant", "tree", "grass", "bush", "leaf", "vine", "frutex", "lotus", "rock", "stone", "bone")
    ):
        return "foliage_rock"
    return "vfx_water_other"


def is_core_upscale_candidate(rec: dict, min_size: int = 256, include_lightmaps: bool = False) -> bool:
    """筛选适合 2x 超分的核心地图贴图（排除烘焙光照贴图与细小粒子遮罩）。"""
    role = rec["role"]
    if not include_lightmaps and role == "lightmap":
        return False
    if max(rec["width"], rec["height"]) < min_size:
        return False
    if role == "vfx_water_other" and any(
        k in rec["name"].lower() for k in ("fire_", "cloud_", "mask_", "flare_", "line_", "default-particle")
    ):
        return False
    return True


def read_bundle_bytes(bundle_path: Optional[Path], apk_path: Optional[Path]) -> Tuple[bytes, str]:
    if apk_path is not None:
        if not apk_path.is_file():
            raise FileNotFoundError(f"找不到 APK 文件: {apk_path}")
        with zipfile.ZipFile(apk_path, "r") as zf:
            try:
                return zf.read(HDSCENES_APK_ENTRY), f"{apk_path}::{HDSCENES_APK_ENTRY}"
            except KeyError as exc:
                raise KeyError(f"APK 内未找到 {HDSCENES_APK_ENTRY}: {apk_path}") from exc
    if bundle_path is None or not bundle_path.is_file():
        raise FileNotFoundError(f"找不到 AssetBundle 文件: {bundle_path}")
    return bundle_path.read_bytes(), str(bundle_path)


def _read_cstr(buf: bytes, off: int) -> Tuple[str, int]:
    end = buf.find(b"\x00", off)
    if end < 0:
        raise ValueError(f"C 字符串未找到结尾 NUL @ {off}")
    return buf[off:end].decode("utf-8", errors="replace"), end + 1


def decompress_unityweb_bundle(raw: bytes) -> Tuple[dict, bytes, List[Tuple[str, int, int]]]:
    """纯标准库解析 Unity 4.x UnityWeb/UnityRaw 容器头并解压内部文件流。"""
    sig, off = _read_cstr(raw, 0)
    if sig not in ("UnityWeb", "UnityRaw"):
        raise ValueError(f"仅纯标准库回退引擎支持 UnityWeb/UnityRaw 容器（当前签名={sig!r}），请安装 UnityPy 处理 UnityFS。")

    stream_ver = struct.unpack_from(">I", raw, off)[0]
    off += 4
    unity_ver, off = _read_cstr(raw, off)
    unity_rev, off = _read_cstr(raw, off)
    min_streamed_bytes, header_size, n_levels_to_read, n_levels = struct.unpack_from(">IIII", raw, off)
    off += 16
    levels = []
    for _ in range(n_levels):
        csize, usize = struct.unpack_from(">II", raw, off)
        off += 8
        levels.append((csize, usize))
    complete_size = struct.unpack_from(">I", raw, off)[0]
    off += 4
    file_info_hdr_size = struct.unpack_from(">I", raw, off)[0]

    payload = raw[header_size:]
    if sig == "UnityWeb":
        # 标准 13 字节 LZMA Alone 头部 (5B props + 8B little-endian uncompressed size)
        decomp = lzma.decompress(payload)
    else:
        decomp = payload

    n_files = struct.unpack_from(">I", decomp, 0)[0]
    foff_cursor = 4
    files: List[Tuple[str, int, int]] = []
    for _ in range(n_files):
        fname, foff_cursor = _read_cstr(decomp, foff_cursor)
        sub_off, sub_size = struct.unpack_from(">II", decomp, foff_cursor)
        foff_cursor += 8
        files.append((fname, sub_off, sub_size))

    hdr_info = {
        "signature": sig,
        "stream_version": stream_ver,
        "unity_version": unity_ver,
        "unity_revision": unity_rev,
        "header_size": header_size,
        "levels": levels,
        "compressed_size": len(raw),
        "decompressed_size": len(decomp),
        "file_info_header_size": file_info_hdr_size,
        "complete_file_size": complete_size,
        "min_streamed_bytes": min_streamed_bytes,
    }
    return hdr_info, decomp, files


def parse_textures_stdlib(raw_bundle: bytes) -> Tuple[dict, List[dict], List[dict]]:
    """
    纯标准库解析 Unity 4.7 (SerializedFile format v9) 中所有子文件及 Texture2D (ClassID=28) 元数据与原始纹素偏移。
    """
    hdr_info, decomp, files = decompress_unityweb_bundle(raw_bundle)
    file_summaries: List[dict] = []
    textures: List[dict] = []

    for fname, foff, fsize in files:
        meta_size, sf_size, fmt_ver, data_off = struct.unpack_from(">IIII", decomp, foff)
        if fmt_ver != 9:
            raise ValueError(f"子文件 {fname} 的 SerializedFile 版本为 {fmt_ver}（非 Unity 4.x v9），请安装 UnityPy 解析。")
        endian = decomp[foff + 16]
        e = "<" if endian == 0 else ">"
        p = foff + 20
        sf_rev, p = _read_cstr(decomp, p)
        target_platform, type_tree_count, big_id_enabled, obj_count = struct.unpack_from(e + "iiii", decomp, p)
        p += 16
        if type_tree_count != 0:
            raise ValueError(f"子文件 {fname} 含有内嵌 TypeTree ({type_tree_count})，请安装 UnityPy 解析。")

        tex_in_file = 0
        for _ in range(obj_count):
            if big_id_enabled:
                path_id = struct.unpack_from(e + "q", decomp, p)[0]
                p += 8
            else:
                path_id = struct.unpack_from(e + "i", decomp, p)[0]
                p += 4
            byte_start, byte_size, _type_id, class_id, _destroyed = struct.unpack_from(e + "IIihH", decomp, p)
            p += 16

            if class_id == 28:  # Texture2D
                tex_in_file += 1
                ao = foff + data_off + byte_start
                q = ao
                nlen = struct.unpack_from(e + "I", decomp, q)[0]
                q += 4
                tname = decomp[q : q + nlen].decode("utf-8", errors="replace")
                q += nlen
                if (q - ao) % 4 != 0:
                    q += 4 - ((q - ao) % 4)
                w, h, complete_sz, fmt_id = struct.unpack_from(e + "iiii", decomp, q)
                q += 16
                mipmap, is_readable, read_allowed, _pad = struct.unpack_from("BBBB", decomp, q)
                q += 4
                img_cnt, tex_dim, filt, aniso, mip_bias, wrap, lm_fmt, color_space, data_len = struct.unpack_from(
                    e + "iiiifiiii", decomp, q
                )
                q += 36
                pixel_sha = hashlib.sha256(memoryview(decomp)[q : q + data_len]).hexdigest()[:16]
                fmt_name = TEX_FORMATS.get(fmt_id, f"Unknown({fmt_id})")
                rec = {
                    "serialized_file": fname,
                    "path_id": path_id,
                    "name": tname,
                    "width": w,
                    "height": h,
                    "format_id": fmt_id,
                    "format": fmt_name,
                    "mipmap": bool(mipmap),
                    "readable": bool(is_readable),
                    "read_allowed": bool(read_allowed),
                    "image_count": img_cnt,
                    "tex_dimension": tex_dim,
                    "filter_mode": filt,
                    "aniso_level": aniso,
                    "mip_bias": round(float(mip_bias), 4),
                    "wrap_mode": wrap,
                    "lightmap_format": lm_fmt,
                    "color_space": color_space,
                    "data_bytes": data_len,
                    "complete_image_size": complete_sz,
                    "sha256_16": pixel_sha,
                    "role": classify_texture_role(tname),
                    "_raw_data_offset": q,
                }
                rec["core_candidate"] = is_core_upscale_candidate(rec)
                textures.append(rec)

        file_summaries.append(
            {
                "name": fname,
                "offset": foff,
                "size": fsize,
                "format_version": fmt_ver,
                "unity_revision": sf_rev.replace("\n", "\\n"),
                "target_platform": target_platform,
                "object_count": obj_count,
                "texture2d_count": tex_in_file,
            }
        )

    return hdr_info, file_summaries, textures


def safe_export_filename(serialized_file: str, path_id: int, tex_name: str) -> str:
    stem = serialized_file.replace("BuildPlayer-", "").replace(".sharedAssets", "")
    clean_name = re.sub(r"[^A-Za-z0-9._-]+", "_", tex_name).strip("_") or "unnamed"
    return f"{stem}__{path_id}__{clean_name}.png"


def decode_uncompressed_to_pil(raw_pixels: bytes, width: int, height: int, fmt_id: int):
    """在未安装 UnityPy 但已装 Pillow 时，解码非 ETC 块压缩的 ARGB32/RGBA32/RGB24/RGBA4444/RGB565 贴图（翻转 Unity 底左原点）。"""
    if not HAS_PILLOW:
        raise RuntimeError("当前 Python 环境未安装 Pillow (PIL)，无法写出 PNG 图像。")

    if fmt_id == 4:  # RGBA32
        need = width * height * 4
        img = Image.frombytes("RGBA", (width, height), raw_pixels[:need])
    elif fmt_id == 5:  # ARGB32
        need = width * height * 4
        src = raw_pixels[:need]
        rgba = bytearray(need)
        rgba[0::4] = src[1::4]
        rgba[1::4] = src[2::4]
        rgba[2::4] = src[3::4]
        rgba[3::4] = src[0::4]
        img = Image.frombytes("RGBA", (width, height), bytes(rgba))
    elif fmt_id == 3:  # RGB24
        need = width * height * 3
        img = Image.frombytes("RGB", (width, height), raw_pixels[:need])
    elif fmt_id == 13:  # RGBA4444 (little-endian uint16: R4 G4 B4 A4 -> high to low or Unity nibble order)
        need = width * height * 2
        src = raw_pixels[:need]
        rgba = bytearray(width * height * 4)
        j = 0
        for i in range(0, need, 2):
            val = src[i] | (src[i + 1] << 8)
            r = ((val >> 12) & 0xF) * 17
            g = ((val >> 8) & 0xF) * 17
            b = ((val >> 4) & 0xF) * 17
            a = (val & 0xF) * 17
            rgba[j : j + 4] = bytes((r, g, b, a))
            j += 4
        img = Image.frombytes("RGBA", (width, height), bytes(rgba))
    else:
        raise RuntimeError(f"格式 {TEX_FORMATS.get(fmt_id, str(fmt_id))} 需要 UnityPy (texture2ddecoder) 解码。")

    return img.transpose(Image.FLIP_TOP_BOTTOM)


def cmd_inspect(args: argparse.Namespace) -> int:
    raw_bundle, src_desc = read_bundle_bytes(args.bundle, args.apk)
    bundle_sha256 = hashlib.sha256(raw_bundle).hexdigest()
    hdr_info, file_summaries, textures = parse_textures_stdlib(raw_bundle)

    clean_textures = [{k: v for k, v in t.items() if not k.startswith("_")} for t in textures]

    if args.format == "json":
        payload = {
            "source": src_desc,
            "sha256": bundle_sha256,
            "engine_backend": "UnityPy+stdlib_v9" if HAS_UNITYPY else "stdlib_v9_fallback",
            "header": hdr_info,
            "files": file_summaries,
            "texture_count": len(clean_textures),
            "total_texture_bytes": sum(t["data_bytes"] for t in clean_textures),
            "textures": clean_textures,
        }
        out_text = json.dumps(payload, ensure_ascii=False, indent=2)
        if args.output:
            args.output.parent.mkdir(parents=True, exist_ok=True)
            args.output.write_text(out_text + "\n", encoding="utf-8")
            print(f"[成功] 已写出 JSON 贴图清单: {args.output} ({len(clean_textures)} 张 Texture2D)")
        else:
            print(out_text)
        return 0

    if args.format == "csv":
        fieldnames = [
            "serialized_file",
            "path_id",
            "name",
            "width",
            "height",
            "format",
            "format_id",
            "mipmap",
            "aniso_level",
            "filter_mode",
            "data_bytes",
            "role",
            "core_candidate",
            "sha256_16",
        ]
        buf = io.StringIO()
        writer = csv.DictWriter(buf, fieldnames=fieldnames, extrasaction="ignore")
        writer.writeheader()
        writer.writerows(clean_textures)
        if args.output:
            args.output.parent.mkdir(parents=True, exist_ok=True)
            args.output.write_text(buf.getvalue(), encoding="utf-8")
            print(f"[成功] 已写出 CSV 贴图清单: {args.output} ({len(clean_textures)} 张 Texture2D)")
        else:
            sys.stdout.write(buf.getvalue())
        return 0

    # 默认人类可读完整统计 + 明细表
    total_tex_bytes = sum(t["data_bytes"] for t in clean_textures)
    core_list = [t for t in clean_textures if t["core_candidate"]]
    by_fmt = defaultdict(lambda: [0, 0])
    by_res = defaultdict(lambda: [0, 0])
    by_role = defaultdict(lambda: [0, 0])
    for t in clean_textures:
        by_fmt[t["format"]][0] += 1
        by_fmt[t["format"]][1] += t["data_bytes"]
        by_res[f"{t['width']}x{t['height']}"][0] += 1
        by_res[f"{t['width']}x{t['height']}"][1] += t["data_bytes"]
        by_role[t["role"]][0] += 1
        by_role[t["role"]][1] += t["data_bytes"]

    print("=== HDScenes.unity3d 资产与贴图盘点报告 ===")
    print(f"  输入源       : {src_desc}")
    print(f"  SHA-256      : {bundle_sha256}")
    print(f"  解析后端     : {'UnityPy (已安装)' if HAS_UNITYPY else '纯标准库 SerializedFile v9 解析引擎 (UnityPy 未安装)'} | Pillow={'已安装' if HAS_PILLOW else '未安装'}")
    print(f"  容器签名/版本: {hdr_info['signature']} v{hdr_info['stream_version']} | Unity {hdr_info['unity_revision']} | 流式关卡数={len(hdr_info['levels'])}")
    print(f"  包体大小     : 压缩态 {hdr_info['compressed_size']:,} B ({hdr_info['compressed_size']/1024/1024:.2f} MiB) -> "
          f"LZMA 解压态 {hdr_info['decompressed_size']:,} B ({hdr_info['decompressed_size']/1024/1024:.2f} MiB)")
    print(f"  Texture2D 总计: {len(clean_textures)} 张, 原始纹素 {total_tex_bytes:,} B ({total_tex_bytes/1024/1024:.2f} MiB) | "
          f"核心 2x 超分候选: {len(core_list)} 张 ({sum(t['data_bytes'] for t in core_list)/1024/1024:.2f} MiB)")

    print("\n[1] 内部 SerializedFile 子文件清单:")
    for idx, sf in enumerate(file_summaries):
        print(f"  [{idx}] {sf['name']:36s} size={sf['size']:11,d} B | objects={sf['object_count']:6,d} | Texture2D={sf['texture2d_count']:3d}")

    print("\n[2] 贴图压缩格式分布:")
    for fmt_name, (cnt, sz) in sorted(by_fmt.items(), key=lambda x: -x[1][1]):
        print(f"  - {fmt_name:16s}: {cnt:4d} 张 | {sz:12,d} B ({sz/1024/1024:6.2f} MiB)")

    print("\n[3] 贴图分辨率分布:")
    for res_str, (cnt, sz) in sorted(by_res.items(), key=lambda x: -x[1][1]):
        print(f"  - {res_str:16s}: {cnt:4d} 张 | {sz:12,d} B ({sz/1024/1024:6.2f} MiB)")

    print("\n[4] 美术职能分类:")
    for role_str, (cnt, sz) in sorted(by_role.items(), key=lambda x: -x[1][1]):
        print(f"  - {role_str:16s}: {cnt:4d} 张 | {sz:12,d} B ({sz/1024/1024:6.2f} MiB)")

    shown = clean_textures if not args.core_only else core_list
    if args.limit > 0:
        shown = shown[: args.limit]
    print(f"\n[5] 贴图明细列表（显示 {len(shown)} / {len(clean_textures)} 张）:")
    print(f"  {'子文件':34s} {'PathID':>6s}  {'贴图名称':34s} {'分辨率':>10s}  {'格式':10s} {'Mip':5s} {'Aniso':>5s} {'角色':15s} {'大小(B)':>10s}")
    for t in shown:
        print(
            f"  {t['serialized_file']:34s} {t['path_id']:6d}  {t['name']:34s} "
            f"{t['width']:4d}x{t['height']:<5d}  {t['format']:10s} {str(t['mipmap']):5s} "
            f"{t['aniso_level']:5d} {t['role']:15s} {t['data_bytes']:10,d}"
        )
    return 0


def cmd_export(args: argparse.Namespace) -> int:
    raw_bundle, src_desc = read_bundle_bytes(args.bundle, args.apk)
    _hdr, decomp, _files = decompress_unityweb_bundle(raw_bundle)
    _, _, textures = parse_textures_stdlib(raw_bundle)

    selected = []
    for t in textures:
        if args.all:
            keep = True
        else:
            keep = is_core_upscale_candidate(t, min_size=args.min_size, include_lightmaps=args.include_lightmaps)
        if args.uncompressed_only and t["format_id"] not in (3, 4, 5, 13):
            keep = False
        if keep:
            selected.append(t)

    if not selected:
        print("[提示] 当前筛选条件下没有匹配的贴图可导出。")
        return 0

    needs_etc = any(t["format_id"] not in (3, 4, 5, 13) for t in selected)
    if not HAS_PILLOW:
        print(
            "[缺少依赖] 导出 PNG 需要安装 Pillow 与 UnityPy：\n"
            "  pip install UnityPy Pillow\n"
            "（当前环境未检测到 PIL / Pillow，已拒绝联网自动安装。）",
            file=sys.stderr,
        )
        return 2
    if needs_etc and not HAS_UNITYPY:
        print(
            f"[缺少依赖] 待导出的 {len(selected)} 张贴图中包含 ETC_RGB4/ETC2 硬件压缩纹理，解码需要 UnityPy：\n"
            "  pip install UnityPy Pillow\n"
            "（提示：若仅想在未装 UnityPy 的当前环境测试导出非 ETC 贴图，可加 --uncompressed-only。）",
            file=sys.stderr,
        )
        return 2

    out_dir: Path = args.output_dir
    out_dir.mkdir(parents=True, exist_ok=True)

    unitypy_lookup = {}
    if HAS_UNITYPY:
        env = UnityPy.load(raw_bundle)
        for asset in env.assets:
            sf_name = getattr(asset, "name", "") or ""
            for obj in asset.objects.values():
                if obj.type.name == "Texture2D":
                    unitypy_lookup[(sf_name, obj.path_id)] = obj

    manifest_items = []
    for t in selected:
        fname = safe_export_filename(t["serialized_file"], t["path_id"], t["name"])
        out_png = out_dir / fname
        key = (t["serialized_file"], t["path_id"])
        if HAS_UNITYPY and key in unitypy_lookup:
            tex_obj = unitypy_lookup[key].read()
            img = tex_obj.image
            img.save(out_png)
        else:
            raw_off = t["_raw_data_offset"]
            raw_pix = decomp[raw_off : raw_off + t["data_bytes"]]
            img = decode_uncompressed_to_pil(raw_pix, t["width"], t["height"], t["format_id"])
            img.save(out_png)

        manifest_items.append(
            {
                "png": fname,
                "serialized_file": t["serialized_file"],
                "path_id": t["path_id"],
                "name": t["name"],
                "orig_width": t["width"],
                "orig_height": t["height"],
                "orig_format": t["format"],
                "orig_format_id": t["format_id"],
                "orig_mipmap": t["mipmap"],
                "role": t["role"],
            }
        )

    manifest_path = out_dir / "manifest.json"
    manifest_payload = {
        "source": src_desc,
        "exported_count": len(manifest_items),
        "recommended_upscale_scale": 2,
        "recommended_repack_format": "AUTO_ETC2",
        "items": manifest_items,
    }
    manifest_path.write_text(json.dumps(manifest_payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"[成功] 已导出 {len(manifest_items)} 张贴图至 {out_dir}")
    print(f"  映射清单: {manifest_path}")
    return 0


def choose_target_texture_format(target_spec: str, orig_format_id: int, pil_img) -> str:
    spec = target_spec.upper()
    if spec != "AUTO_ETC2":
        return spec
    # AUTO_ETC2: 原格式含 Alpha 通道（RGBA4444/ARGB32/RGBA32/ETC2_RGBA8）或 PNG 存在半透明像素时选 ETC2_RGBA8，其余不透明选 ETC2_RGB4
    alpha_formats = {1, 2, 4, 5, 12, 13, 14, 31, 33, 36, 46, 47, 54}
    if orig_format_id in alpha_formats:
        return "ETC2_RGBA8"
    if pil_img.mode in ("RGBA", "LA"):
        extrema = pil_img.getextrema()
        alpha_extrema = extrema[-1]
        if alpha_extrema[0] < 255:
            return "ETC2_RGBA8"
    return "ETC2_RGB4"


def cmd_repack(args: argparse.Namespace) -> int:
    raw_bundle, src_desc = read_bundle_bytes(args.bundle, args.apk)
    out_bundle: Path = args.output
    if args.bundle is not None and out_bundle.resolve() == args.bundle.resolve():
        print("[安全拦截] --output 严禁覆盖输入 --bundle 原文件！", file=sys.stderr)
        return 2
    if args.apk is not None and out_bundle.resolve() == args.apk.resolve():
        print("[安全拦截] --output 严禁覆盖输入 --apk 原文件！", file=sys.stderr)
        return 2
    if out_bundle.exists() and not args.force_output:
        print(f"[安全拦截] 输出文件已存在: {out_bundle}（如需覆盖输出副本请加 --force-output）", file=sys.stderr)
        return 2

    manifest_path = args.input_dir / "manifest.json"
    if not manifest_path.is_file():
        print(f"[错误] 在 {args.input_dir} 中未找到 export 生成的 manifest.json。", file=sys.stderr)
        return 1

    if not HAS_UNITYPY or not HAS_PILLOW:
        print(
            "[缺少依赖] repack 重编码 Android ETC2/RGBA32 纹理并重封 LZMA AssetBundle 需要 UnityPy 与 Pillow：\n"
            "  pip install UnityPy Pillow\n"
            "（当前环境缺少 UnityPy，已按约束拒绝自动联网安装。）",
            file=sys.stderr,
        )
        return 2

    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    item_map: Dict[Tuple[str, int], dict] = {
        (it["serialized_file"], int(it["path_id"])): it for it in manifest.get("items", [])
    }

    env = UnityPy.load(raw_bundle)
    tex_fmt_enum = UnityPy.enums.TextureFormat
    replaced = 0

    for asset in env.assets:
        sf_name = getattr(asset, "name", "") or ""
        for obj in asset.objects.values():
            if obj.type.name != "Texture2D":
                continue
            key = (sf_name, int(obj.path_id))
            if key not in item_map:
                continue
            it = item_map[key]
            png_path = args.input_dir / it["png"]
            if not png_path.is_file():
                continue

            img = Image.open(png_path)
            if args.max_size > 0 and (img.width > args.max_size or img.height > args.max_size):
                scale = min(args.max_size / img.width, args.max_size / img.height)
                new_w = max(4, int(round(img.width * scale / 4)) * 4)
                new_h = max(4, int(round(img.height * scale / 4)) * 4)
                img = img.resize((new_w, new_h), Image.Resampling.LANCZOS)

            fmt_str = choose_target_texture_format(args.format, int(it.get("orig_format_id", 34)), img)
            if not hasattr(tex_fmt_enum, fmt_str):
                raise ValueError(f"当前 UnityPy 版本不支持目标 TextureFormat: {fmt_str}")
            target_enum = getattr(tex_fmt_enum, fmt_str)

            tex = obj.read()
            if args.mipmap == "enable":
                tex.m_MipMap = True
            elif args.mipmap == "disable":
                tex.m_MipMap = False

            if args.aniso_level >= 0:
                tex.m_TextureSettings.m_Aniso = args.aniso_level

            mip_count = None
            if getattr(tex, "m_MipMap", False):
                import math
                mip_count = int(math.floor(math.log2(max(img.width, img.height)))) + 1
                if hasattr(tex, "m_MipCount"):
                    tex.m_MipCount = mip_count

            try:
                if mip_count and mip_count > 1:
                    tex.set_image(img, target_format=target_enum, mipmap_count=mip_count)
                else:
                    tex.set_image(img, target_format=target_enum)
            except TypeError:
                tex.m_TextureFormat = target_enum
                tex.image = img

            tex.save()
            replaced += 1

    out_bundle.parent.mkdir(parents=True, exist_ok=True)
    saved_bytes = env.file.save(packer="lzma")
    out_bundle.write_bytes(saved_bytes)
    print(f"[成功] 已从 {src_desc} 重封 {replaced} 张高清贴图 -> {out_bundle} ({len(saved_bytes):,} B / {len(saved_bytes)/1024/1024:.2f} MiB)")
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="《全民超神》HDScenes.unity3d 贴图清单盘点 (inspect)、PNG 导出 (export) 与安卓高清格式重封 (repack) 工具。"
    )
    sub = parser.add_subparsers(dest="command", required=True)

    def add_source_args(p: argparse.ArgumentParser) -> None:
        grp = p.add_mutually_exclusive_group(required=True)
        grp.add_argument("--bundle", type=Path, help="HDScenes.unity3d 文件路径（只读）")
        grp.add_argument("--apk", type=Path, help="直接从指定 APK 内读取 assets/Res/HDScenes.unity3d（只读）")

    # 1. inspect
    p_ins = sub.add_parser("inspect", help="解析并列出 HDScenes.unity3d 内部场景文件与全部 Texture2D 清单（零外部依赖可用）")
    add_source_args(p_ins)
    p_ins.add_argument("--format", choices=("table", "json", "csv"), default="table", help="输出格式（默认 table）")
    p_ins.add_argument("--output", type=Path, help="将 JSON 或 CSV 结果写入指定文件")
    p_ins.add_argument("--core-only", action="store_true", help="明细表仅显示推荐 2x 超分的核心地表/建筑/植被贴图")
    p_ins.add_argument("--limit", type=int, default=0, help="限制明细表打印行数（0 为显示全部）")
    p_ins.set_defaults(func=cmd_inspect)

    # 2. export
    p_exp = sub.add_parser("export", help="导出核心地图贴图为 PNG + manifest.json 供 2x 超分流水线使用")
    add_source_args(p_exp)
    p_exp.add_argument("--output-dir", required=True, type=Path, help="PNG 与 manifest.json 导出目录")
    p_exp.add_argument("--all", action="store_true", help="导出全部 193 张贴图（默认仅导出排除 Lightmap 与小遮罩后的核心地图贴图）")
    p_exp.add_argument("--min-size", type=int, default=256, help="核心贴图最小边长阈值（默认 256）")
    p_exp.add_argument("--include-lightmaps", action="store_true", help="在核心导出中包含 LightmapColor/Scale 光照贴图")
    p_exp.add_argument(
        "--uncompressed-only",
        action="store_true",
        help="仅导出非 ETC 块压缩贴图（ARGB32/RGBA4444 等，可在未装 UnityPy 仅装 Pillow 时运行测试）",
    )
    p_exp.set_defaults(func=cmd_export)

    # 3. repack
    p_rep = sub.add_parser("repack", help="将超分后的 PNG 目录按指定安卓格式重写入新的 HDScenes.unity3d")
    add_source_args(p_rep)
    p_rep.add_argument("--input-dir", required=True, type=Path, help="包含超分后 PNG 与 manifest.json 的目录")
    p_rep.add_argument("--output", required=True, type=Path, help="输出新 HDScenes.unity3d 路径（严禁覆盖原文件）")
    p_rep.add_argument(
        "--format",
        choices=("AUTO_ETC2", "ETC2_RGB4", "ETC2_RGBA8", "RGBA32", "RGB24"),
        default="AUTO_ETC2",
        help="目标安卓纹理格式（默认 AUTO_ETC2：不透明用 ETC2_RGB4，带透明通道用 ETC2_RGBA8）",
    )
    p_rep.add_argument(
        "--max-size",
        type=int,
        default=2048,
        help="单张贴图最大边长封顶（默认 2048 以保护 32 位 Unity 4.7 内存水位；传 4096 或 0 可放开至 4K）",
    )
    p_rep.add_argument(
        "--mipmap",
        choices=("keep", "enable", "disable"),
        default="keep",
        help="MipMap 策略（默认 keep 保持原贴图开关；enable 可配合各向异性过滤消除远处摩尔纹）",
    )
    p_rep.add_argument(
        "--aniso-level",
        type=int,
        default=9,
        help="写回贴图的各向异性采样等级 m_Aniso（默认 9 强化斜视角地面清晰度；传 -1 保持原值）",
    )
    p_rep.add_argument("--force-output", action="store_true", help="允许覆盖已存在的 --output 输出副本")
    p_rep.set_defaults(func=cmd_repack)

    return parser


def main(argv: Optional[Iterable[str]] = None) -> int:
    parser = build_parser()
    args = parser.parse_args(list(argv) if argv is not None else None)
    try:
        return args.func(args)
    except Exception as exc:
        print(f"[错误] {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
