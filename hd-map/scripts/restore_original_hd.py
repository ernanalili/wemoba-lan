#!/usr/bin/env python3
"""
restore_original_hd.py — 安全无损替换 APK 中的 assets/Res/HDScenes.unity3d 为官方原版 HD 地图包。

核心特性：
1. 严格只读保护：通过 realpath 校验，绝不覆盖 --source-apk、--hdscenes-apk 或根目录原始包。
2. 原样流式封装：未改动条目直接透传原始 ZIP 压缩帧（零二次重压缩耗时），100% 保持原压缩方式。
3. Android 16 对齐兼容：对未压缩条目（ZIP_STORED，如 resources.arsc / .so）自动补齐 4 字节 / 16KB 页对齐，
   并自动剥离旧 META-INF 签名文件与旧 APK Signature Scheme v2/v3 签名块。
4. 双份存储诊断：自动检测目标 APK 内 Assembly-CSharp.dll 是否同时内嵌了 .mresource 'qmcs.hd.HDScenes.unity3d'
   并输出明确的运行时缓存与补丁提示。
"""

from __future__ import annotations

import argparse
import hashlib
import os
import shutil
import struct
import subprocess
import sys
import time
import zipfile
import zlib
from pathlib import Path
from typing import BinaryIO, Iterable, List, Optional, Tuple

HDSCENES_ENTRY = "assets/Res/HDScenes.unity3d"
MANAGED_DLL_ENTRY = "assets/bin/Data/Managed/Assembly-CSharp.dll"

LOCAL_FILE_HEADER_SIG = b"PK\x03\x04"
CENTRAL_DIR_HEADER_SIG = b"PK\x01\x02"
EOCD_SIG = b"PK\x05\x06"


def is_signature_entry(filename: str) -> bool:
    """判断是否为需要清理的旧 APK v1 签名或 Stamp 元数据条目。"""
    upper = filename.upper()
    if not upper.startswith("META-INF/"):
        return False
    base = upper.split("/")[-1]
    if base == "MANIFEST.MF":
        return True
    if base.endswith((".SF", ".RSA", ".DSA", ".EC", ".MF")):
        return True
    if base.startswith("SIG-"):
        return True
    if "STAMP-CERT" in upper:
        return True
    return False


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def read_raw_compressed_entry(fp: BinaryIO, info: zipfile.ZipInfo) -> Tuple[bytes, int]:
    """
    从源 ZIP 文件句柄直接读取指定条目的原始压缩数据帧（避免解压再重压），
    同时返回源条目通用位标志（修正流式 Data Descriptor 位以便写入定长头）。
    """
    fp.seek(info.header_offset)
    hdr = fp.read(30)
    if len(hdr) != 30 or hdr[:4] != LOCAL_FILE_HEADER_SIG:
        raise ValueError(f"损坏的 ZIP 本地文件头: {info.filename} @ {info.header_offset}")
    (
        _sig,
        _ver,
        flags,
        _comp,
        _mtime,
        _mdate,
        _crc,
        _csize,
        _usize,
        fn_len,
        extra_len,
    ) = struct.unpack("<4sHHHHHIIIHH", hdr)
    data_offset = info.header_offset + 30 + fn_len + extra_len
    fp.seek(data_offset)
    raw_data = fp.read(info.compress_size)
    if len(raw_data) != info.compress_size:
        raise ValueError(f"读取条目压缩流长度不完整: {info.filename}")
    # 清除 bit 3 (0x0008 Data Descriptor)，因为我们写入的 Local Header 已包含精确 CRC/size
    clean_flags = flags & ~0x0008
    return raw_data, clean_flags


def dos_datetime(dt_tuple: Tuple[int, int, int, int, int, int]) -> Tuple[int, int]:
    year, month, day, hour, minute, second = dt_tuple
    year = max(1980, min(2107, year))
    dos_date = ((year - 1980) << 9) | (month << 5) | day
    dos_time = (hour << 11) | (minute << 5) | (second // 2)
    return dos_time, dos_date


def strip_padding_extra(extra: bytes) -> bytes:
    """移除旧的 zipalign 0xD935 填充扩展字段或尾部零填充，保留有效扩展块。"""
    if not extra:
        return b""
    out = bytearray()
    pos = 0
    n = len(extra)
    while pos + 4 <= n:
        header_id, data_size = struct.unpack_from("<HH", extra, pos)
        if pos + 4 + data_size > n:
            break
        # 0xD935 是 Android zipalign 专用对齐填充块 ID
        if header_id != 0xD935:
            out.extend(extra[pos : pos + 4 + data_size])
        pos += 4 + data_size
    return bytes(out)


def build_aligned_extra(base_extra: bytes, current_offset: int, fn_len: int, align: int) -> bytes:
    """为 ZIP_STORED 条目构造对齐填充扩展字段，使数据区起始偏移满足 align（4B 或 16384B）整除。"""
    clean = strip_padding_extra(base_extra)
    if align <= 1:
        return clean
    data_start = current_offset + 30 + fn_len + len(clean)
    rem = data_start % align
    if rem == 0:
        return clean
    pad_needed = (align - rem) % align
    if pad_needed < 4:
        # 若不足一个标准 TLV 头（4 字节），对于纯零填充扩展可直接补零字节，或加一个完整对齐周期
        pad_needed += align
    payload_len = pad_needed - 4
    return clean + struct.pack("<HH", 0xD935, payload_len) + (b"\x00" * payload_len)


def compress_replacement_payload(raw_bytes: bytes, compress_type: int) -> bytes:
    if compress_type == zipfile.ZIP_STORED:
        return raw_bytes
    if compress_type == zipfile.ZIP_DEFLATED:
        comp = zlib.compressobj(level=6, method=zlib.DEFLATED, wbits=-15)
        return comp.compress(raw_bytes) + comp.flush()
    raise ValueError(f"不支持的目标 ZIP 压缩方式: {compress_type}")


def inspect_dll_embedded_hd(zf: zipfile.ZipFile, hd_magic_64: Optional[bytes] = None) -> dict:
    """只读检查 APK 内 Assembly-CSharp.dll 是否内嵌了 HDScenes.unity3d (.mresource)。"""
    result = {
        "has_dll": False,
        "dll_size": 0,
        "has_unityweb_embed": False,
        "embed_offset": -1,
        "embed_size": 0,
        "embed_sha256_prefix": "",
        "matches_replacement": False,
    }
    try:
        dll_info = zf.getinfo(MANAGED_DLL_ENTRY)
    except KeyError:
        return result

    result["has_dll"] = True
    result["dll_size"] = dll_info.file_size
    dll_bytes = zf.read(MANAGED_DLL_ENTRY)
    # 检索 UnityWeb\x00\x00\x00\x00\x033.x.x\x004.7.1f1 特征头
    marker = b"UnityWeb\x00\x00\x00\x00\x033.x.x\x00"
    idx = dll_bytes.find(marker)
    if idx >= 4:
        embed_len = struct.unpack_from("<I", dll_bytes, idx - 4)[0]
        if 1_000_000 < embed_len <= len(dll_bytes) - idx:
            embed_slice = memoryview(dll_bytes)[idx : idx + embed_len]
            sha_pref = hashlib.sha256(embed_slice).hexdigest()[:16]
            result["has_unityweb_embed"] = True
            result["embed_offset"] = idx
            result["embed_size"] = embed_len
            result["embed_sha256_prefix"] = sha_pref
            if hd_magic_64 and bytes(embed_slice[:64]) == hd_magic_64:
                result["matches_replacement"] = True
    return result


def find_signing_tools() -> dict:
    """探测本机可用的签名与对齐工具（不联网下载）。"""
    tools = {
        "zipalign": shutil.which("zipalign"),
        "apksigner": shutil.which("apksigner"),
        "jarsigner": shutil.which("jarsigner") or ("/usr/bin/jarsigner" if os.path.exists("/usr/bin/jarsigner") else None),
        "keytool": shutil.which("keytool") or ("/usr/bin/keytool" if os.path.exists("/usr/bin/keytool") else None),
    }
    # 补充扫描常见 macOS Android SDK 路径
    sdk_roots = [
        Path.home() / "Library/Android/sdk/build-tools",
        Path("/opt/homebrew/share/android-commandlinetools/build-tools"),
        Path("/usr/local/share/android-sdk/build-tools"),
    ]
    for root in sdk_roots:
        if root.is_dir():
            versions = sorted(root.iterdir(), reverse=True)
            for ver_dir in versions:
                if not tools["zipalign"] and (ver_dir / "zipalign").exists():
                    tools["zipalign"] = str(ver_dir / "zipalign")
                if not tools["apksigner"] and (ver_dir / "apksigner").exists():
                    tools["apksigner"] = str(ver_dir / "apksigner")
    return tools


def print_signing_guide(output_apk: Path, tools: dict) -> None:
    signed_apk = output_apk.with_name(output_apk.stem + "-signed.apk")
    keystore_hint = output_apk.parent / "debug.keystore"
    print("\n=== APK 重签名指引（Android 16 推荐 APK Signature Scheme v2/v3） ===")
    print(f"本机工具探测: apksigner={tools['apksigner'] or '未找到'}, "
          f"zipalign={tools['zipalign'] or '未找到'}, "
          f"jarsigner={tools['jarsigner'] or '未找到'}")
    print("\n[方式 A：推荐 Android SDK apksigner（支持 Android 11~16 强制的 v2/v3 签名）]")
    print(f"  1) 若尚无测试证书，可用 keytool 生成：")
    print(f"     keytool -genkeypair -v -keystore \"{keystore_hint}\" -alias androiddebugkey "
          f"-keyalg RSA -keysize 2048 -validity 10000 -storepass android -keypass android "
          f"-dname \"CN=Android Debug,O=Android,C=US\"")
    print(f"  2) 使用 apksigner 完成 v1+v2+v3 签名（本脚本输出已内置 4B/16KB STORED 对齐）：")
    print(f"     apksigner sign --ks \"{keystore_hint}\" --ks-key-alias androiddebugkey "
          f"--ks-pass pass:android --key-pass pass:android --out \"{signed_apk}\" \"{output_apk}\"")
    if tools["jarsigner"]:
        print("\n[方式 B：本机已有 jarsigner（仅生成 v1 JAR 签名，适用于旧系统或中间校验；Android 11+ 装机仍需 apksigner v2）]")
        print(f"     \"{tools['jarsigner']}\" -verbose -sigalg SHA256withRSA -digestalg SHA-256 "
              f"-keystore \"{keystore_hint}\" -storepass android -keypass android \"{output_apk}\" androiddebugkey")


def run_optional_jarsigner(output_apk: Path, keystore: Path, alias: str, storepass: str, tools: dict) -> None:
    if tools["apksigner"]:
        signed_apk = output_apk.with_name(output_apk.stem + "-signed.apk")
        cmd = [
            tools["apksigner"], "sign",
            "--ks", str(keystore),
            "--ks-key-alias", alias,
            "--ks-pass", f"pass:{storepass}",
            "--key-pass", f"pass:{storepass}",
            "--out", str(signed_apk),
            str(output_apk),
        ]
        print(f"[签名] 调用本机 apksigner -> {signed_apk}")
        subprocess.run(cmd, check=True)
        return
    if tools["jarsigner"]:
        cmd = [
            tools["jarsigner"],
            "-sigalg", "SHA256withRSA",
            "-digestalg", "SHA-256",
            "-keystore", str(keystore),
            "-storepass", storepass,
            "-keypass", storepass,
            str(output_apk),
            alias,
        ]
        print(f"[签名] 本机未装 apksigner，调用 jarsigner 写入 v1 签名 -> {output_apk}")
        subprocess.run(cmd, check=True)
        return
    raise RuntimeError("本机未检测到 apksigner 或 jarsigner，无法自动执行 --sign。")


def validate_safe_paths(
    source_apk: Path,
    hd_input: Path,
    output_apk: Path,
    force_output: bool,
    dry_run: bool,
) -> None:
    if not source_apk.is_file():
        raise FileNotFoundError(f"找不到 --source-apk: {source_apk}")
    if not hd_input.is_file():
        raise FileNotFoundError(f"找不到原版 HD 输入文件: {hd_input}")

    src_real = source_apk.resolve()
    hd_real = hd_input.resolve()
    out_real = output_apk.resolve()

    if out_real in (src_real, hd_real):
        raise ValueError("安全拦截：--output-apk 严禁指向 --source-apk 或原版输入文件本身！")

    # 额外保护：严禁写入同目录下任何已存在的只读母包（如根目录 game-adventure-*.apk / base.apk.1）
    protected_names = {
        "game-adventure-v54.apk",
        "game-adventure-v55-merged-a16.apk",
        "base.apk",
        "base.apk.1",
    }
    if out_real.name in protected_names:
        raise ValueError(f"安全拦截：输出文件名 {out_real.name} 与受保护母包同名，请改用新文件名并输出至 out/ 目录！")

    if not dry_run and out_real.exists() and not force_output:
        raise FileExistsError(
            f"输出文件已存在: {output_apk}（为防误覆盖，默认拒绝覆盖；如需覆盖输出副本请加 --force-output）"
        )


def load_replacement_hdscenes(hdscenes_apk: Optional[Path], hdscenes_file: Optional[Path]) -> Tuple[bytes, str]:
    if hdscenes_apk is not None:
        with zipfile.ZipFile(hdscenes_apk, "r") as zf:
            try:
                data = zf.read(HDSCENES_ENTRY)
            except KeyError as exc:
                raise KeyError(f"在 {hdscenes_apk} 中未找到 {HDSCENES_ENTRY}") from exc
        return data, f"{hdscenes_apk}::{HDSCENES_ENTRY}"
    assert hdscenes_file is not None
    data = hdscenes_file.read_bytes()
    return data, str(hdscenes_file)


def replace_hdscenes_in_apk(
    source_apk: Path,
    replacement_bytes: bytes,
    replacement_desc: str,
    output_apk: Path,
    dry_run: bool = False,
) -> dict:
    if not replacement_bytes.startswith((b"UnityWeb", b"UnityRaw", b"UnityFS")):
        raise ValueError(
            f"替换文件不是有效的 Unity AssetBundle（头部字节={replacement_bytes[:12]!r}）: {replacement_desc}"
        )

    rep_sha256 = sha256_bytes(replacement_bytes)
    rep_crc32 = zlib.crc32(replacement_bytes) & 0xFFFFFFFF

    with zipfile.ZipFile(source_apk, "r") as src_zf:
        infos = src_zf.infolist()
        try:
            orig_hd_info = src_zf.getinfo(HDSCENES_ENTRY)
        except KeyError as exc:
            raise KeyError(f"在 --source-apk ({source_apk}) 中未找到 {HDSCENES_ENTRY}") from exc

        orig_hd_bytes = src_zf.read(HDSCENES_ENTRY)
        orig_hd_sha256 = sha256_bytes(orig_hd_bytes)
        stripped_sigs = [i.filename for i in infos if is_signature_entry(i.filename)]
        kept_entries = [i for i in infos if not is_signature_entry(i.filename)]
        dll_diag = inspect_dll_embedded_hd(src_zf, replacement_bytes[:64])

    comp_method_names = {
        zipfile.ZIP_STORED: "ZIP_STORED (0, 未压缩直存)",
        zipfile.ZIP_DEFLATED: "ZIP_DEFLATED (8, Deflate 压缩)",
    }

    print("=== 原版 HDScenes.unity3d 替换审计摘要 ===")
    print(f"  源 APK (--source-apk)     : {source_apk} ({source_apk.stat().st_size:,} B)")
    print(f"  原版来源                  : {replacement_desc}")
    print(f"  目标输出 (--output-apk)   : {output_apk}")
    print(f"  源包 HDScenes.unity3d     : {orig_hd_info.file_size:,} B (压缩后 {orig_hd_info.compress_size:,} B), "
          f"CRC=0x{orig_hd_info.CRC:08x}, SHA256={orig_hd_sha256[:16]}...")
    print(f"  替换 HDScenes.unity3d     : {len(replacement_bytes):,} B, "
          f"CRC=0x{rep_crc32:08x}, SHA256={rep_sha256[:16]}...")
    print(f"  保持原有 ZIP 压缩方式     : {comp_method_names.get(orig_hd_info.compress_type, str(orig_hd_info.compress_type))}")
    print(f"  ZIP 总条目 / 保留 / 清理  : {len(infos)} / {len(kept_entries)} / 清理旧签名 {len(stripped_sigs)} 项 {stripped_sigs}")

    if dll_diag["has_unityweb_embed"]:
        print(
            f"\n[重要运行时提示] 检测到 {MANAGED_DLL_ENTRY} ({dll_diag['dll_size']:,} B) 偏移 {dll_diag['embed_offset']} 处"
            f"同时内嵌了 .mresource 'qmcs.hd.HDScenes.unity3d' ({dll_diag['embed_size']:,} B, SHA256={dll_diag['embed_sha256_prefix']}...)。\n"
            f"  -> 根据 graphics-audit.md 审计结论，V55 启动时 EnsureEmbeddedHdResources() 会优先从 Assembly-CSharp.dll 释放地图包。\n"
            f"  -> 本脚本已按要求无损替换 APK 内的 {HDSCENES_ENTRY}；在最终合入 C# IL 补丁构建时，请按 graphics-audit.md 第 6.1 节"
            f"同步替换 DLL 内嵌资源并更新缓存文件名为 HDScenes_{rep_sha256[:8]}.unity3d。"
        )

    summary = {
        "source_size": source_apk.stat().st_size,
        "orig_hd_size": orig_hd_info.file_size,
        "new_hd_size": len(replacement_bytes),
        "compress_type": orig_hd_info.compress_type,
        "stripped_signatures": stripped_sigs,
        "kept_count": len(kept_entries),
        "rep_sha256": rep_sha256,
        "output_size": 0,
    }

    if dry_run:
        est_delta = len(replacement_bytes) - orig_hd_info.compress_size
        print(f"\n[DRY-RUN] 预检通过！未写入任何磁盘文件。预计输出 APK 大小约 {source_apk.stat().st_size + est_delta:,} B。")
        return summary

    output_apk.parent.mkdir(parents=True, exist_ok=True)
    tmp_output = output_apk.with_suffix(output_apk.suffix + f".tmp.{os.getpid()}")

    t0 = time.time()
    central_dir_records: List[bytes] = []

    try:
        rep_compressed = compress_replacement_payload(replacement_bytes, orig_hd_info.compress_type)
        with open(source_apk, "rb") as src_fp, open(tmp_output, "wb") as out_fp:
            for info in kept_entries:
                fn_bytes = info.filename.encode("utf-8")
                is_target = info.filename == HDSCENES_ENTRY

                if is_target:
                    payload = rep_compressed
                    crc = rep_crc32
                    csize = len(rep_compressed)
                    usize = len(replacement_bytes)
                    comp_type = orig_hd_info.compress_type
                    # 保留 UTF-8 文件名位 (0x0800)，清除 Data Descriptor 位 (0x0008)
                    flags = (info.flag_bits | 0x0800) & ~0x0008
                else:
                    payload, raw_flags = read_raw_compressed_entry(src_fp, info)
                    crc = info.CRC & 0xFFFFFFFF
                    csize = info.compress_size
                    usize = info.file_size
                    comp_type = info.compress_type
                    flags = raw_flags

                local_header_offset = out_fp.tell()
                if comp_type == zipfile.ZIP_STORED:
                    align = 16384 if info.filename.endswith(".so") else 4
                    extra_local = build_aligned_extra(info.extra, local_header_offset, len(fn_bytes), align)
                else:
                    extra_local = strip_padding_extra(info.extra)

                dos_time, dos_date = dos_datetime(info.date_time)
                extract_ver = max(20 if comp_type == zipfile.ZIP_DEFLATED else 10, info.extract_version)
                create_ver = max(extract_ver, info.create_version)

                local_hdr = struct.pack(
                    "<4sHHHHHIIIHH",
                    LOCAL_FILE_HEADER_SIG,
                    extract_ver,
                    flags,
                    comp_type,
                    dos_time,
                    dos_date,
                    crc,
                    csize,
                    usize,
                    len(fn_bytes),
                    len(extra_local),
                )
                out_fp.write(local_hdr)
                out_fp.write(fn_bytes)
                out_fp.write(extra_local)
                out_fp.write(payload)

                extra_cd = strip_padding_extra(info.extra)
                comment_bytes = info.comment or b""
                cd_hdr = struct.pack(
                    "<4sHHHHHHIIIHHHHHII",
                    CENTRAL_DIR_HEADER_SIG,
                    create_ver,
                    extract_ver,
                    flags,
                    comp_type,
                    dos_time,
                    dos_date,
                    crc,
                    csize,
                    usize,
                    len(fn_bytes),
                    len(extra_cd),
                    len(comment_bytes),
                    0,  # disk number start
                    info.internal_attr,
                    info.external_attr,
                    local_header_offset,
                )
                central_dir_records.append(cd_hdr + fn_bytes + extra_cd + comment_bytes)

            cd_offset = out_fp.tell()
            for rec in central_dir_records:
                out_fp.write(rec)
            cd_size = out_fp.tell() - cd_offset

            eocd = struct.pack(
                "<4sHHHHIIH",
                EOCD_SIG,
                0,
                0,
                len(central_dir_records),
                len(central_dir_records),
                cd_size,
                cd_offset,
                0,
            )
            out_fp.write(eocd)

        # 完整性强校验：校验新 APK 的 Central Directory、目标条目 SHA-256 及全包 CRC
        with zipfile.ZipFile(tmp_output, "r") as verify_zf:
            bad_member = verify_zf.testzip()
            if bad_member is not None:
                raise RuntimeError(f"输出 APK ZIP CRC 校验失败，损坏条目: {bad_member}")
            out_hd = verify_zf.read(HDSCENES_ENTRY)
            if sha256_bytes(out_hd) != rep_sha256:
                raise RuntimeError("输出 APK 内 HDScenes.unity3d SHA-256 校验不一致！")
            rem_sigs = [n for n in verify_zf.namelist() if is_signature_entry(n)]
            if rem_sigs:
                raise RuntimeError(f"旧签名清理不彻底: {rem_sigs}")

        os.replace(tmp_output, output_apk)
    except Exception:
        if tmp_output.exists():
            tmp_output.unlink()
        raise

    elapsed = time.time() - t0
    out_size = output_apk.stat().st_size
    summary["output_size"] = out_size
    print(f"\n[成功] 已生成新 APK: {output_apk}")
    print(f"  输出大小 : {out_size:,} B ({out_size / 1024 / 1024:.2f} MiB, 较源包 {out_size - summary['source_size']:+,d} B)")
    print(f"  ZIP 校验 : 全量 {len(kept_entries)} 项 CRC-32 与原版 HDScenes SHA-256 校验 100% 通过（耗时 {elapsed:.2f}s）")
    return summary


def parse_args(argv: Optional[Iterable[str]] = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="将目标 APK 中的 assets/Res/HDScenes.unity3d 安全无损替换为官方原版 HDScenes.unity3d。"
    )
    parser.add_argument(
        "--source-apk",
        required=True,
        type=Path,
        help="待替换地图的源 APK 路径（只读，如 game-adventure-v55-merged-a16.apk）",
    )
    src_group = parser.add_mutually_exclusive_group(required=True)
    src_group.add_argument(
        "--hdscenes-apk",
        type=Path,
        help="提供原版 assets/Res/HDScenes.unity3d 的参考 APK 路径（只读，如 game-adventure-v54.apk）",
    )
    src_group.add_argument(
        "--hdscenes-file",
        type=Path,
        help="直接指定单独的原版或 2x 超分重封后 HDScenes.unity3d 文件路径（只读）",
    )
    parser.add_argument(
        "--output-apk",
        required=True,
        type=Path,
        help="输出新 APK 路径（建议位于 wemoba-lan/hd-map/out/，严禁与输入文件相同）",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="仅执行预检、哈希比对与 ZIP 结构核查，不写入任何输出文件",
    )
    parser.add_argument(
        "--force-output",
        action="store_true",
        help="允许覆盖已存在的 --output-apk 输出副本（仍严禁覆盖输入源 APK）",
    )
    parser.add_argument(
        "--sign",
        action="store_true",
        help="若提供 --keystore，替换完成后自动调用本机检测到的 apksigner 或 jarsigner 签名",
    )
    parser.add_argument("--keystore", type=Path, help="配合 --sign 使用的密钥库路径 (.keystore / .jks)")
    parser.add_argument("--ks-alias", default="androiddebugkey", help="密钥别名（默认 androiddebugkey）")
    parser.add_argument("--ks-pass", default="android", help="密钥库密码（默认 android）")
    return parser.parse_args(list(argv) if argv is not None else None)


def main(argv: Optional[Iterable[str]] = None) -> int:
    args = parse_args(argv)
    hd_input = args.hdscenes_apk if args.hdscenes_apk is not None else args.hdscenes_file
    assert hd_input is not None

    try:
        validate_safe_paths(
            source_apk=args.source_apk,
            hd_input=hd_input,
            output_apk=args.output_apk,
            force_output=args.force_output,
            dry_run=args.dry_run,
        )
        rep_bytes, rep_desc = load_replacement_hdscenes(args.hdscenes_apk, args.hdscenes_file)
        tools = find_signing_tools()
        replace_hdscenes_in_apk(
            source_apk=args.source_apk,
            replacement_bytes=rep_bytes,
            replacement_desc=rep_desc,
            output_apk=args.output_apk,
            dry_run=args.dry_run,
        )
        if not args.dry_run and args.sign:
            if not args.keystore or not args.keystore.is_file():
                raise FileNotFoundError("--sign 需要配合有效的 --keystore 密钥库文件路径。")
            run_optional_jarsigner(args.output_apk, args.keystore, args.ks_alias, args.ks_pass, tools)
        print_signing_guide(args.output_apk, tools)
        return 0
    except Exception as exc:
        print(f"[错误] {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
