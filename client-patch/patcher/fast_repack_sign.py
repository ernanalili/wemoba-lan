#!/usr/bin/env python3
"""
Single-pass APK repackager + v1/v2 dual signer with Content-Addressed Caching (CAS).

Eliminates redundant I/O compared to separate repack_apk.py + sign_apk.py:
1. Caches untouched chassis entry v1 SHA-256 digests once per read-only base APK
   (13,590 entries -> ~0.07s instead of decompressing 680 MB every build).
2. Caches raw DEFLATE streams + CRC32 + SHA-256 for large invariant replacements
   such as Assembly-CSharp.dll. Stored assets bypass the DEFLATE cache.
3. Streams untouched entries + pre-compressed replacements + v1 META-INF in ONE pass,
   then inserts APK Signature Scheme v2 ("APK Sig Block 42") IN-PLACE without rewriting
   the 678 MB payload a second time.
4. Runs full cryptographic v1+v2 verification via sign_apk.verify_signed_apk().
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import struct
import subprocess
import sys
import tempfile
import time
import zipfile
import zlib
from pathlib import Path
from typing import Dict, List, Tuple

SCRIPT_DIR = Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

import repack_apk as ra
import sign_apk as sa

STRIPPED_TOXIC_ENTRIES = ra.STRIPPED_TOXIC_ENTRIES


def _atomic_write_bytes(target: Path, data: bytes) -> None:
    target.parent.mkdir(parents=True, exist_ok=True)
    tmp = target.parent / f".{target.name}.{os.getpid()}.tmp"
    tmp.write_bytes(data)
    os.replace(tmp, target)


def _chassis_sig(base_apk: Path) -> str:
    st = base_apk.stat()
    raw = f"{base_apk.resolve()}|{st.st_size}|{st.st_mtime_ns}".encode("utf-8")
    return hashlib.sha256(raw).hexdigest()[:16]


def load_or_build_v1_cache(base_apk: Path, cas_dir: Path) -> Tuple[Dict[str, str], List[str], bool]:
    sig = _chassis_sig(base_apk)
    cache_file = cas_dir / "v1_digests" / f"{sig}.json"
    if cache_file.is_file():
        payload = json.loads(cache_file.read_text(encoding="utf-8"))
        return payload["digests"], payload["order"], True

    digests: Dict[str, str] = {}
    order: List[str] = []
    with zipfile.ZipFile(base_apk, "r") as zf:
        for info in zf.infolist():
            fn = info.filename
            if fn.endswith("/") or fn.startswith("META-INF/"):
                continue
            h = hashlib.sha256()
            with zf.open(info, "r") as ef:
                for chunk in iter(lambda: ef.read(262144), b""):
                    h.update(chunk)
            digests[fn] = base64.b64encode(h.digest()).decode("ascii")
            order.append(fn)

    _atomic_write_bytes(
        cache_file,
        json.dumps({"digests": digests, "order": order}, separators=(",", ":")).encode("utf-8"),
    )
    return digests, order, False


def get_precompressed_entry(arcname: str, local_path: Path, level: int, cas_dir: Path) -> Tuple[Dict[str, object], bytes, bool]:
    raw = local_path.read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    if ra.store_aligned(arcname):
        return {
            "file_size": len(raw), "compress_size": len(raw), "crc": zlib.crc32(raw),
            "sha256_b64": base64.b64encode(bytes.fromhex(sha)).decode("ascii"),
        }, raw, False
    deflate_dir = cas_dir / "deflated"
    meta_file = deflate_dir / f"{sha}_L{level}.json"
    blob_file = deflate_dir / f"{sha}_L{level}.deflate"
    if meta_file.is_file() and blob_file.is_file():
        return json.loads(meta_file.read_text(encoding="utf-8")), blob_file.read_bytes(), True

    comp = zlib.compressobj(level, zlib.DEFLATED, -zlib.MAX_WBITS)
    cbytes = comp.compress(raw) + comp.flush()
    meta = {
        "file_size": len(raw),
        "compress_size": len(cbytes),
        "crc": zlib.crc32(raw) & 0xFFFFFFFF,
        "sha256_b64": base64.b64encode(bytes.fromhex(sha)).decode("ascii"),
    }
    _atomic_write_bytes(blob_file, cbytes)
    _atomic_write_bytes(meta_file, json.dumps(meta, separators=(",", ":")).encode("utf-8"))
    return meta, cbytes, False


def write_precompressed_entry(dst_zf: zipfile.ZipFile, arcname: str, meta: Dict[str, object], cbytes: bytes) -> None:
    out_info = zipfile.ZipInfo(filename=arcname, date_time=(2026, 1, 1, 0, 0, 0))
    out_info.compress_type = zipfile.ZIP_DEFLATED
    out_info.CRC = int(meta["crc"])
    out_info.file_size = int(meta["file_size"])
    out_info.compress_size = int(meta["compress_size"])
    out_info.external_attr = 0o644 << 16
    if ra.store_aligned(arcname):
        out_info.compress_type = zipfile.ZIP_STORED
        ra.align_payload(dst_zf, out_info)

    dst_zf.fp.seek(dst_zf.start_dir)
    out_info.header_offset = dst_zf.fp.tell()
    dst_zf.fp.write(out_info.FileHeader(False))
    dst_zf.fp.write(cbytes)
    dst_zf.start_dir = dst_zf.fp.tell()
    dst_zf.filelist.append(out_info)
    dst_zf.NameToInfo[arcname] = out_info


def build_v1_from_digests(
    entry_order: List[str],
    digests: Dict[str, str],
    key_pem: str,
    cert_pem: str,
    tmp_dir: str,
) -> Tuple[bytes, bytes, bytes]:
    mf_parts = [b"Manifest-Version: 1.0\r\nCreated-By: 1.0 (Android)\r\n\r\n"]
    sf_parts = []
    for fn in entry_order:
        sec = (
            sa.format_manifest_name_line("Name: ", fn)
            + f"SHA-256-Digest: {digests[fn]}\r\n\r\n".encode("ascii")
        )
        mf_parts.append(sec)
        sec_dig = base64.b64encode(hashlib.sha256(sec).digest()).decode("ascii")
        sf_parts.append(
            sa.format_manifest_name_line("Name: ", fn)
            + f"SHA-256-Digest: {sec_dig}\r\n\r\n".encode("ascii")
        )

    manifest_mf = b"".join(mf_parts)
    mf_dig = base64.b64encode(hashlib.sha256(manifest_mf).digest()).decode("ascii")
    cert_sf = (
        "Signature-Version: 1.0\r\n"
        "Created-By: 1.0 (Android)\r\n"
        f"SHA-256-Digest-Manifest: {mf_dig}\r\n"
        "X-Android-APK-Signed: 2\r\n"
        "\r\n"
    ).encode("ascii") + b"".join(sf_parts)

    sf_path = os.path.join(tmp_dir, "CERT.SF")
    rsa_path = os.path.join(tmp_dir, "CERT.RSA")
    Path(sf_path).write_bytes(cert_sf)
    subprocess.run(
        [
            "openssl", "cms", "-sign", "-binary", "-noattr",
            "-md", "sha256", "-outform", "DER",
            "-signer", cert_pem, "-inkey", key_pem,
            "-in", sf_path, "-out", rsa_path,
        ],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    return manifest_mf, cert_sf, Path(rsa_path).read_bytes()


def main() -> int:
    parser = argparse.ArgumentParser(description="Single-pass CAS APK repackager + v1/v2 signer")
    parser.add_argument("--base-apk", required=True)
    parser.add_argument("--out-apk", required=True)
    parser.add_argument("--key-dir", required=True)
    parser.add_argument("--cas-dir", required=True)
    parser.add_argument("--overlay-manifest", action="append", default=[], help="Optional JSON manifest(s) listing bundles[{arcname,local_path}]")
    parser.add_argument("replacements", nargs="+", help="arcname=localpath pairs")
    args = parser.parse_args()

    t0 = time.perf_counter()
    base_apk = Path(args.base_apk)
    out_apk = Path(args.out_apk)
    cas_dir = Path(args.cas_dir)
    key_dir = Path(args.key_dir)

    key_pem = str(key_dir / "wemoba-debug-key.pem")
    cert_pem = str(key_dir / "wemoba-debug-cert.pem")
    sa.ensure_signing_keypair(key_pem, cert_pem)

    ordered_specs: List[Tuple[str, Path]] = []
    seen_arc: Dict[str, int] = {}

    def add_spec(arc: str, loc: str) -> None:
        loc_p = Path(loc)
        if not loc_p.is_file():
            raise FileNotFoundError(f"Replacement file missing: {loc}")
        if arc in seen_arc:
            ordered_specs[seen_arc[arc]] = (arc, loc_p)
        else:
            seen_arc[arc] = len(ordered_specs)
            ordered_specs.append((arc, loc_p))

    for mp in args.overlay_manifest:
        mdata = json.loads(Path(mp).read_text(encoding="utf-8"))
        for item in mdata.get("bundles", []):
            add_spec(item["arcname"], item["local_path"])

    for spec in args.replacements:
        if spec.startswith("--overlay-manifest="):
            mp = spec.split("=", 1)[1]
            mdata = json.loads(Path(mp).read_text(encoding="utf-8"))
            for item in mdata.get("bundles", []):
                add_spec(item["arcname"], item["local_path"])
            continue
        arc, loc = spec.split("=", 1)
        add_spec(arc, loc)

    digests, entry_order, v1_hit = load_or_build_v1_cache(base_apk, cas_dir)
    digests = {k: v for k, v in digests.items() if k not in STRIPPED_TOXIC_ENTRIES}
    entry_order = [fn for fn in entry_order if fn not in STRIPPED_TOXIC_ENTRIES]
    order_set = set(entry_order)

    t_prep = time.perf_counter()
    prepped: Dict[str, Tuple[Dict[str, object], bytes]] = {}
    deflate_hits = 0
    for arc, loc_p in ordered_specs:
        lvl = 1 if arc.endswith("Assembly-CSharp.dll") else 6
        meta, cbytes, hit = get_precompressed_entry(arc, loc_p, lvl, cas_dir)
        deflate_hits += int(hit)
        prepped[arc] = (meta, cbytes)
        digests[arc] = str(meta["sha256_b64"])
        if arc not in order_set:
            entry_order.append(arc)
            order_set.add(arc)
    dt_prep = time.perf_counter() - t_prep

    out_apk.parent.mkdir(parents=True, exist_ok=True)
    stage_apk = out_apk.parent / f".{out_apk.name}.{os.getpid()}.tmp"
    tmp_dir = tempfile.mkdtemp(prefix="wemoba_fastsign_")
    try:
        t_v1 = time.perf_counter()
        manifest_mf, cert_sf, cert_rsa = build_v1_from_digests(entry_order, digests, key_pem, cert_pem, tmp_dir)
        dt_v1 = time.perf_counter() - t_v1

        t_zip = time.perf_counter()
        written = set()
        copied_count = 0
        stripped_count = 0
        with open(base_apk, "rb") as src_fp, zipfile.ZipFile(base_apk, "r") as src_zf:
            with zipfile.ZipFile(stage_apk, "w", allowZip64=False) as dst_zf:
                for info in src_zf.infolist():
                    fn = info.filename
                    if fn.startswith("META-INF/"):
                        continue
                    if fn in STRIPPED_TOXIC_ENTRIES:
                        stripped_count += 1
                        continue
                    if fn in prepped:
                        meta, cbytes = prepped[fn]
                        write_precompressed_entry(dst_zf, fn, meta, cbytes)
                        written.add(fn)
                    else:
                        ra.copy_raw_entry(src_fp, info, dst_zf)
                        copied_count += 1

                for arc, _ in ordered_specs:
                    if arc not in written:
                        meta, cbytes = prepped[arc]
                        write_precompressed_entry(dst_zf, arc, meta, cbytes)
                        written.add(arc)

                for mname, mdata in (
                    ("META-INF/MANIFEST.MF", manifest_mf),
                    ("META-INF/CERT.SF", cert_sf),
                    ("META-INF/CERT.RSA", cert_rsa),
                ):
                    zi = zipfile.ZipInfo(filename=mname, date_time=(2026, 1, 1, 0, 0, 0))
                    zi.compress_type = zipfile.ZIP_DEFLATED
                    zi.external_attr = 0o644 << 16
                    dst_zf.writestr(zi, mdata, compress_type=zipfile.ZIP_DEFLATED, compresslevel=6)
        dt_zip = time.perf_counter() - t_zip

        # Insert APK Sig Block 42 in-place (zero second rewrite of 678 MB payload)
        t_v2 = time.perf_counter()
        with open(stage_apk, "r+b") as fp:
            _, cd_offset, cd_size, eocd_bytes = sa.locate_eocd(fp)
            fp.seek(cd_offset)
            cd_bytes = fp.read(cd_size)

            eocd_for_digest = bytearray(eocd_bytes)
            struct.pack_into("<I", eocd_for_digest, 16, cd_offset)
            top_digest = sa.compute_v2_top_digest(fp, cd_offset, cd_bytes, bytes(eocd_for_digest))
            sig_block = sa.build_apk_sig_block_v2(top_digest, key_pem, cert_pem, tmp_dir)

            new_cd_offset = cd_offset + len(sig_block)
            struct.pack_into("<I", eocd_bytes, 16, new_cd_offset)
            fp.seek(cd_offset)
            fp.write(sig_block)
            fp.write(cd_bytes)
            fp.write(eocd_bytes)
            fp.truncate()
        dt_v2 = time.perf_counter() - t_v2

        os.replace(stage_apk, out_apk)
        t_ver = time.perf_counter()
        sa.verify_signed_apk(str(out_apk), cert_pem, tmp_dir)
        dt_ver = time.perf_counter() - t_ver
        dt_tot = time.perf_counter() - t0
        print(
            f"[fast_repack_sign] Signed & verified v1+v2 APK -> {out_apk} ({out_apk.stat().st_size:,} bytes; "
            f"copied={copied_count}, patched={len(written)}, stripped={stripped_count}, v1_cache={'HIT' if v1_hit else 'MISS'}, "
            f"deflate_cas={deflate_hits}/{len(ordered_specs)}, "
            f"prep={dt_prep:.2f}s v1={dt_v1:.2f}s zip={dt_zip:.2f}s v2={dt_v2:.2f}s verify={dt_ver:.2f}s total={dt_tot:.2f}s)"
        )
        return 0
    finally:
        if stage_apk.exists():
            try:
                stage_apk.unlink()
            except OSError:
                pass
        if os.path.isdir(tmp_dir):
            import shutil
            shutil.rmtree(tmp_dir, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
