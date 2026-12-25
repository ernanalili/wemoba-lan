#!/usr/bin/env python3
"""
Fast, lossless APK repackager that:
1. Reads baseline APK strictly read-only;
2. Strips old META-INF/* signature entries;
3. Copies untouched entries using raw compressed streams (zero re-compression loss or slowness)
   while preserving 4-byte alignment for any ZIP_STORED entries;
4. Replaces/adds the specified patched entries (Assembly-CSharp.dll, WemobaLanRuntime.dll,
   mainData, HDScenes.unity3d).
"""

import json
import os
import struct
import sys
import zlib
import zipfile

# 32-bit DBT / Android 11-17 crash-prone third-party native SDKs & bloatware stripped from APK.
# NEVER strip: libmain.so, libunity.so, libmono.so, libtprt.so, libCheat.so, libMSDK.so,
# libapollo.so, libapollo_voice.so (UnityPlayerNativeActivity.onCreate -> ApolloVoiceEngine.<clinit>
# calls System.exit(1) if missing, and C# VoiceManager.Awake also depends on it),
# libcftutils.so, libnetworkhelper.so, libwtecdh.so, assets/__tpinfo.tsa.
STRIPPED_TOXIC_ENTRIES = frozenset({
    "lib/armeabi-v7a/libtersafe.so",
    "lib/armeabi-v7a/libBugly.so",
    "lib/armeabi-v7a/libtpnsSecurity.so",
    "lib/armeabi-v7a/libtpnsWatchdog.so",
    "lib/armeabi-v7a/libxguardian.so",
    "lib/armeabi-v7a/libMMCodecSdk.so",
    "lib/armeabi-v7a/libmmcodec-eglbuffer-4-1-1.so",
    "lib/armeabi-v7a/libmmcodec-eglbuffer-4-2-2.so",
    "lib/armeabi-v7a/libmmcodec-eglbuffer-4-4.so",
    "lib/armeabi-v7a/libmmcodec-mp4muxer.so",
    "lib/armeabi-v7a/libmmcodec-recorder.so",
    "lib/armeabi-v7a/libmmcodec-swcodec.so",
    "lib/armeabi-v7a/libomx-recorder-4-1-1.so",
    "lib/armeabi-v7a/libomx-recorder-4-2-2.so",
    "lib/armeabi-v7a/libomx-recorder-4-4-3.so",
    "lib/armeabi-v7a/libomx-recorder-4-4.so",
    "assets/plugins/qmi/ScreenRecorderPlugin.apk",
    "assets/MidasPay.zip",
})


def copy_raw_entry(src_fp, info: zipfile.ZipInfo, dst_zf: zipfile.ZipFile) -> None:
    # Read local file header at info.header_offset to locate exact start of raw compressed payload
    src_fp.seek(info.header_offset)
    hdr = src_fp.read(30)
    if len(hdr) != 30 or hdr[:4] != b"PK\x03\x04":
        raise RuntimeError(f"Invalid local ZIP header for {info.filename}")
    fname_len, extra_len = struct.unpack("<HH", hdr[26:30])
    data_offset = info.header_offset + 30 + fname_len + extra_len
    src_fp.seek(data_offset)
    raw_bytes = src_fp.read(info.compress_size)
    if len(raw_bytes) != info.compress_size:
        raise RuntimeError(f"Short read on {info.filename}")

    out_info = zipfile.ZipInfo(filename=info.filename, date_time=info.date_time)
    out_info.compress_type = info.compress_type
    out_info.CRC = info.CRC
    out_info.file_size = info.file_size
    out_info.compress_size = info.compress_size
    out_info.internal_attr = info.internal_attr
    out_info.external_attr = info.external_attr
    out_info.create_system = info.create_system
    # Exclude bit 3 (data descriptor) since we know exact CRC & sizes up front
    out_info.flag_bits = info.flag_bits & ~0x08

    # For resources.arsc, convert DEFLATED -> ZIP_STORED and align payload strictly to 4 bytes
    # (required by Android 11–17 when targetSdk >= 30 and harmless/faster on all versions).
    if out_info.filename == "resources.arsc" and out_info.compress_type != zipfile.ZIP_STORED:
        raw_bytes = zlib.decompress(raw_bytes, -zlib.MAX_WBITS)
        out_info.compress_type = zipfile.ZIP_STORED
        out_info.file_size = len(raw_bytes)
        out_info.compress_size = len(raw_bytes)
        out_info.CRC = zlib.crc32(raw_bytes) & 0xFFFFFFFF

    # Maintain 4-byte alignment for any uncompressed (ZIP_STORED) entry
    if out_info.compress_type == zipfile.ZIP_STORED:
        fname_bytes = out_info.filename.encode("utf-8")
        cur_pos = dst_zf.start_dir
        next_data_pos = cur_pos + 30 + len(fname_bytes)
        pad = (4 - (next_data_pos % 4)) % 4
        out_info.extra = b"\x00" * pad
    else:
        out_info.extra = b""

    dst_zf.fp.seek(dst_zf.start_dir)
    out_info.header_offset = dst_zf.fp.tell()
    dst_zf.fp.write(out_info.FileHeader(False))
    dst_zf.fp.write(raw_bytes)
    dst_zf.start_dir = dst_zf.fp.tell()
    dst_zf.filelist.append(out_info)
    dst_zf.NameToInfo[out_info.filename] = out_info


def write_new_file_entry(dst_zf: zipfile.ZipFile, arcname: str, local_path: str, compress_level: int = 6) -> None:
    with open(local_path, "rb") as f:
        payload = f.read()

    zinfo = zipfile.ZipInfo(filename=arcname, date_time=(2026, 1, 1, 0, 0, 0))
    zinfo.compress_type = zipfile.ZIP_DEFLATED
    zinfo.external_attr = 0o644 << 16
    dst_zf.writestr(zinfo, payload, compress_type=zipfile.ZIP_DEFLATED, compresslevel=compress_level)


def main() -> int:
    if len(sys.argv) < 4:
        sys.stderr.write("Usage: repack_apk.py <base_apk> <out_unsigned_apk> <arcname=localpath> [...]\n")
        return 2

    base_apk = sys.argv[1]
    out_apk = sys.argv[2]
    replacements = {}
    ordered_replacements = []
    for spec in sys.argv[3:]:
        if spec.startswith("--overlay-manifest="):
            manifest_path = spec.split("=", 1)[1]
            with open(manifest_path, "r", encoding="utf-8") as mf:
                mdata = json.load(mf)
            for item in mdata.get("bundles", []):
                arc = item["arcname"]
                loc = item["local_path"]
                if not os.path.isfile(loc):
                    raise FileNotFoundError(f"Overlay bundle missing: {loc}")
                replacements[arc] = loc
                ordered_replacements.append((arc, loc))
            continue
        arc, loc = spec.split("=", 1)
        if not os.path.isfile(loc):
            raise FileNotFoundError(f"Replacement file missing: {loc}")
        replacements[arc] = loc
        ordered_replacements.append((arc, loc))

    os.makedirs(os.path.dirname(os.path.abspath(out_apk)), exist_ok=True)
    tmp_apk = out_apk + ".tmp"
    if os.path.exists(tmp_apk):
        os.remove(tmp_apk)

    written = set()
    copied_count = 0
    stripped_count = 0

    with open(base_apk, "rb") as src_fp, zipfile.ZipFile(base_apk, "r") as src_zf:
        with zipfile.ZipFile(tmp_apk, "w", allowZip64=False) as dst_zf:
            for info in src_zf.infolist():
                fn = info.filename
                if fn.startswith("META-INF/"):
                    continue
                if fn in STRIPPED_TOXIC_ENTRIES:
                    stripped_count += 1
                    continue
                if fn in replacements:
                    # Use fast compression level 1 for pre-compressed LZMA unity3d/.bytes bundles & Assembly-CSharp.dll
                    lvl = 1 if (fn.endswith(".unity3d") or fn.endswith(".bytes") or fn.endswith("Assembly-CSharp.dll")) else 6
                    write_new_file_entry(dst_zf, fn, replacements[fn], compress_level=lvl)
                    written.add(fn)
                else:
                    copy_raw_entry(src_fp, info, dst_zf)
                    copied_count += 1

            # Append brand-new files (e.g. WemobaLanRuntime.dll)
            for arc, loc in ordered_replacements:
                if arc not in written:
                    write_new_file_entry(dst_zf, arc, loc, compress_level=6)
                    written.add(arc)

    os.replace(tmp_apk, out_apk)
    out_size = os.path.getsize(out_apk)
    print(
        f"[repack_apk] Wrote {out_apk} ({out_size:,} bytes; "
        f"copied={copied_count} untouched entries, patched/added={len(written)} entries, "
        f"stripped={stripped_count} toxic entries)"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
