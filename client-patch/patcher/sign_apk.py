#!/usr/bin/env python3
"""
Self-contained APK Signature Scheme v1 (JAR) + v2 (APK Sig Block 42) dual signer & verifier.
Requires ONLY Python 3 standard library + /usr/bin/openssl (zero Java / JDK dependency),
producing APKs installable on Android 4.4 through Android 16+.
"""

import base64
import hashlib
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import zipfile

CHUNK_SIZE = 1024 * 1024
APK_SIG_BLOCK_MAGIC = b"APK Sig Block 42"
APK_V2_BLOCK_ID = 0x7109871A
VERITY_PADDING_BLOCK_ID = 0x42726577
SIG_ALG_RSA_PKCS1_V1_5_WITH_SHA256 = 0x0103


def lp_bytes(data: bytes) -> bytes:
    return struct.pack("<I", len(data)) + data


def ensure_signing_keypair(key_pem: str, cert_pem: str) -> None:
    if os.path.isfile(key_pem) and os.path.isfile(cert_pem):
        return
    os.makedirs(os.path.dirname(os.path.abspath(key_pem)), exist_ok=True)
    subprocess.run(
        [
            "openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
            "-keyout", key_pem,
            "-out", cert_pem,
            "-days", "10000",
            "-sha256",
            "-subj", "/C=US/O=Android/CN=Android Debug",
        ],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )


def format_manifest_name_line(prefix: str, value: str) -> bytes:
    """Wrap manifest header lines at <= 72 UTF-8 bytes per JAR Manifest spec."""
    raw = (prefix + value).encode("utf-8")
    if len(raw) <= 70:
        return raw + b"\r\n"
    out = bytearray()
    # First line up to 70 bytes without splitting a multi-byte UTF-8 sequence
    idx = 70
    while idx > 0 and (raw[idx] & 0xC0) == 0x80:
        idx -= 1
    out.extend(raw[:idx])
    out.extend(b"\r\n")
    rem = raw[idx:]
    while rem:
        # Continuation lines start with 1 space, so max 69 payload bytes
        take = min(69, len(rem))
        while take < len(rem) and take > 0 and (rem[take] & 0xC0) == 0x80:
            take -= 1
        out.extend(b" ")
        out.extend(rem[:take])
        out.extend(b"\r\n")
        rem = rem[take:]
    return bytes(out)


def build_v1_meta_inf(unsigned_apk: str, key_pem: str, cert_pem: str, tmp_dir: str):
    mf_header = (
        b"Manifest-Version: 1.0\r\n"
        b"Created-By: 1.0 (Android)\r\n"
        b"\r\n"
    )
    mf_sections = []
    sf_sections = []

    with zipfile.ZipFile(unsigned_apk, "r") as zf:
        for info in zf.infolist():
            fn = info.filename
            if fn.endswith("/") or fn.startswith("META-INF/"):
                continue
            h = hashlib.sha256()
            with zf.open(info, "r") as ef:
                while True:
                    buf = ef.read(262144)
                    if not buf:
                        break
                    h.update(buf)
            b64_dig = base64.b64encode(h.digest()).decode("ascii")
            sec = (
                format_manifest_name_line("Name: ", fn)
                + f"SHA-256-Digest: {b64_dig}\r\n\r\n".encode("ascii")
            )
            mf_sections.append(sec)

            sec_dig = base64.b64encode(hashlib.sha256(sec).digest()).decode("ascii")
            sf_sec = (
                format_manifest_name_line("Name: ", fn)
                + f"SHA-256-Digest: {sec_dig}\r\n\r\n".encode("ascii")
            )
            sf_sections.append(sf_sec)

    manifest_mf = mf_header + b"".join(mf_sections)
    mf_digest_b64 = base64.b64encode(hashlib.sha256(manifest_mf).digest()).decode("ascii")

    sf_header = (
        "Signature-Version: 1.0\r\n"
        "Created-By: 1.0 (Android)\r\n"
        f"SHA-256-Digest-Manifest: {mf_digest_b64}\r\n"
        "X-Android-APK-Signed: 2\r\n"
        "\r\n"
    ).encode("ascii")
    cert_sf = sf_header + b"".join(sf_sections)

    sf_path = os.path.join(tmp_dir, "CERT.SF")
    rsa_path = os.path.join(tmp_dir, "CERT.RSA")
    with open(sf_path, "wb") as f:
        f.write(cert_sf)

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
    with open(rsa_path, "rb") as f:
        cert_rsa = f.read()

    return manifest_mf, cert_sf, cert_rsa


def locate_eocd(fp) -> tuple:
    fp.seek(0, os.SEEK_END)
    file_size = fp.tell()
    search_len = min(65557, file_size)
    fp.seek(file_size - search_len)
    tail = fp.read(search_len)
    idx = tail.rfind(b"PK\x05\x06")
    if idx < 0:
        raise RuntimeError("ZIP EOCD record not found")
    eocd_bytes = bytearray(tail[idx:])
    _, _, _, _, cd_entries, cd_size, cd_offset, comment_len = struct.unpack(
        "<4sHHHHIIH", eocd_bytes[:22]
    )
    if 22 + comment_len != len(eocd_bytes):
        raise RuntimeError("Unexpected trailing bytes after EOCD comment")
    return file_size, cd_offset, cd_size, eocd_bytes


def compute_v2_top_digest(fp, entries_end: int, cd_bytes: bytes, eocd_for_digest: bytes) -> bytes:
    chunk_digests = []

    fp.seek(0)
    rem = entries_end
    while rem > 0:
        n = min(CHUNK_SIZE, rem)
        buf = fp.read(n)
        if len(buf) != n:
            raise RuntimeError("Short read while hashing APK entries")
        h = hashlib.sha256()
        h.update(b"\xa5")
        h.update(struct.pack("<I", n))
        h.update(buf)
        chunk_digests.append(h.digest())
        rem -= n

    for pos in range(0, len(cd_bytes), CHUNK_SIZE):
        part = cd_bytes[pos : pos + CHUNK_SIZE]
        h = hashlib.sha256()
        h.update(b"\xa5")
        h.update(struct.pack("<I", len(part)))
        h.update(part)
        chunk_digests.append(h.digest())

    h = hashlib.sha256()
    h.update(b"\xa5")
    h.update(struct.pack("<I", len(eocd_for_digest)))
    h.update(eocd_for_digest)
    chunk_digests.append(h.digest())

    top = hashlib.sha256()
    top.update(b"\x5a")
    top.update(struct.pack("<I", len(chunk_digests)))
    for d in chunk_digests:
        top.update(d)
    return top.digest()


def build_apk_sig_block_v2(top_digest: bytes, key_pem: str, cert_pem: str, tmp_dir: str) -> bytes:
    cert_der = subprocess.check_output(
        ["openssl", "x509", "-in", cert_pem, "-outform", "DER"]
    )
    pubkey_der = subprocess.check_output(
        ["openssl", "x509", "-in", cert_pem, "-pubkey", "-noout"]
    )
    pub_pem_path = os.path.join(tmp_dir, "pub.pem")
    with open(pub_pem_path, "wb") as f:
        f.write(pubkey_der)
    spki_der = subprocess.check_output(
        ["openssl", "pkey", "-pubin", "-in", pub_pem_path, "-outform", "DER"]
    )

    digest_entry = struct.pack("<I", SIG_ALG_RSA_PKCS1_V1_5_WITH_SHA256) + lp_bytes(top_digest)
    digests_seq = lp_bytes(digest_entry)
    certs_seq = lp_bytes(cert_der)
    additional_attrs_seq = b""

    signed_data = lp_bytes(digests_seq) + lp_bytes(certs_seq) + lp_bytes(additional_attrs_seq)

    sd_path = os.path.join(tmp_dir, "signed_data.bin")
    sig_path = os.path.join(tmp_dir, "sig.bin")
    with open(sd_path, "wb") as f:
        f.write(signed_data)

    subprocess.run(
        ["openssl", "dgst", "-sha256", "-sign", key_pem, "-out", sig_path, sd_path],
        check=True,
    )
    with open(sig_path, "rb") as f:
        sig_bytes = f.read()

    # Self-verify RSA signature immediately
    subprocess.run(
        ["openssl", "dgst", "-sha256", "-verify", pub_pem_path, "-signature", sig_path, sd_path],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )

    sig_entry = struct.pack("<I", SIG_ALG_RSA_PKCS1_V1_5_WITH_SHA256) + lp_bytes(sig_bytes)
    signatures_seq = lp_bytes(sig_entry)

    signer = lp_bytes(signed_data) + lp_bytes(signatures_seq) + lp_bytes(spki_der)
    v2_block_value = lp_bytes(lp_bytes(signer))

    pair_v2 = struct.pack("<QI", 4 + len(v2_block_value), APK_V2_BLOCK_ID) + v2_block_value

    # Pad total APK Signing Block size to 4096-byte multiple using standard VERITY_PADDING_BLOCK_ID (0x42726577)
    base_total = 8 + len(pair_v2) + 8 + 16
    rem = base_total % 4096
    pairs = bytearray(pair_v2)
    if rem != 0:
        need = (4096 - rem)
        if need < 12:
            need += 4096
        pad_val_len = need - 12
        pairs.extend(struct.pack("<QI", 4 + pad_val_len, VERITY_PADDING_BLOCK_ID))
        pairs.extend(b"\x00" * pad_val_len)

    size_of_block = len(pairs) + 8 + 16
    block = (
        struct.pack("<Q", size_of_block)
        + bytes(pairs)
        + struct.pack("<Q", size_of_block)
        + APK_SIG_BLOCK_MAGIC
    )
    assert len(block) % 4096 == 0, f"APK Sig Block not 4096-aligned: {len(block)}"
    return block


def verify_signed_apk(signed_apk: str, cert_pem: str, tmp_dir: str) -> None:
    # 1. Verify v2 block offset, Merkle digest & RSA signature
    pub_pem_path = os.path.join(tmp_dir, "verify_pub.pem")
    pubkey_pem = subprocess.check_output(["openssl", "x509", "-in", cert_pem, "-pubkey", "-noout"])
    with open(pub_pem_path, "wb") as f:
        f.write(pubkey_pem)

    with open(signed_apk, "rb") as fp:
        _, cd_offset, cd_size, eocd_bytes = locate_eocd(fp)
        fp.seek(cd_offset - 24)
        size2, magic = struct.unpack("<Q16s", fp.read(24))
        if magic != APK_SIG_BLOCK_MAGIC:
            raise RuntimeError("APK Sig Block 42 magic missing before Central Directory")
        sig_block_offset = cd_offset - (size2 + 8)
        fp.seek(sig_block_offset)
        size1 = struct.unpack("<Q", fp.read(8))[0]
        if size1 != size2:
            raise RuntimeError(f"APK Sig Block size mismatch: {size1} != {size2}")

        pair_len, pair_id = struct.unpack("<QI", fp.read(12))
        if pair_id != APK_V2_BLOCK_ID:
            raise RuntimeError(f"Unexpected first pair ID: 0x{pair_id:08x}")
        v2_val = fp.read(pair_len - 4)

        def read_lp(buf, off=0):
            ln = struct.unpack_from("<I", buf, off)[0]
            return buf[off + 4 : off + 4 + ln], off + 4 + ln

        signers, _ = read_lp(v2_val, 0)
        signer, _ = read_lp(signers, 0)
        signed_data, p = read_lp(signer, 0)
        signatures, _ = read_lp(signer, p)
        digests, _ = read_lp(signed_data, 0)
        dig0, _ = read_lp(digests, 0)
        stored_digest, _ = read_lp(dig0, 4)

        sig0, _ = read_lp(signatures, 0)
        stored_sig, _ = read_lp(sig0, 4)

        fp.seek(cd_offset)
        cd_bytes = fp.read(cd_size)
        eocd_check = bytearray(eocd_bytes)
        struct.pack_into("<I", eocd_check, 16, sig_block_offset)
        recomputed_digest = compute_v2_top_digest(fp, sig_block_offset, cd_bytes, bytes(eocd_check))
        if recomputed_digest != stored_digest:
            raise RuntimeError("APK v2 Merkle SHA-256 digest verification FAILED")

    sd_path = os.path.join(tmp_dir, "v_sd.bin")
    sig_path = os.path.join(tmp_dir, "v_sig.bin")
    with open(sd_path, "wb") as f:
        f.write(signed_data)
    with open(sig_path, "wb") as f:
        f.write(stored_sig)
    subprocess.run(
        ["openssl", "dgst", "-sha256", "-verify", pub_pem_path, "-signature", sig_path, sd_path],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )

    # 2. Verify v1 PKCS#7 CMS signature on META-INF/CERT.SF
    with zipfile.ZipFile(signed_apk, "r") as zf:
        sf_bytes = zf.read("META-INF/CERT.SF")
        rsa_bytes = zf.read("META-INF/CERT.RSA")
    v1_sf = os.path.join(tmp_dir, "v1.sf")
    v1_rsa = os.path.join(tmp_dir, "v1.rsa")
    with open(v1_sf, "wb") as f:
        f.write(sf_bytes)
    with open(v1_rsa, "wb") as f:
        f.write(rsa_bytes)
    subprocess.run(
        [
            "openssl", "cms", "-verify", "-binary", "-inform", "DER",
            "-in", v1_rsa, "-content", v1_sf, "-CAfile", cert_pem, "-out", os.devnull,
        ],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )


def main() -> int:
    if len(sys.argv) < 3:
        sys.stderr.write("Usage: sign_apk.py <in_unsigned_apk> <out_signed_apk> [key_dir]\n")
        return 2

    unsigned_apk = sys.argv[1]
    signed_apk = sys.argv[2]
    key_dir = sys.argv[3] if len(sys.argv) >= 4 else os.path.dirname(os.path.abspath(signed_apk))

    key_pem = os.path.join(key_dir, "wemoba-debug-key.pem")
    cert_pem = os.path.join(key_dir, "wemoba-debug-cert.pem")
    ensure_signing_keypair(key_pem, cert_pem)

    tmp_dir = tempfile.mkdtemp(prefix="wemoba_apksign_")
    try:
        manifest_mf, cert_sf, cert_rsa = build_v1_meta_inf(unsigned_apk, key_pem, cert_pem, tmp_dir)

        v1_tmp_apk = os.path.join(tmp_dir, "v1.apk")
        shutil.copyfile(unsigned_apk, v1_tmp_apk)
        with zipfile.ZipFile(v1_tmp_apk, "a") as zf:
            for name, payload in (
                ("META-INF/MANIFEST.MF", manifest_mf),
                ("META-INF/CERT.SF", cert_sf),
                ("META-INF/CERT.RSA", cert_rsa),
            ):
                zi = zipfile.ZipInfo(filename=name, date_time=(2026, 1, 1, 0, 0, 0))
                zi.compress_type = zipfile.ZIP_DEFLATED
                zi.external_attr = 0o644 << 16
                zf.writestr(zi, payload, compress_type=zipfile.ZIP_DEFLATED, compresslevel=6)

        with open(v1_tmp_apk, "rb") as fp:
            _, cd_offset, cd_size, eocd_bytes = locate_eocd(fp)
            fp.seek(cd_offset)
            cd_bytes = fp.read(cd_size)

            eocd_for_digest = bytearray(eocd_bytes)
            struct.pack_into("<I", eocd_for_digest, 16, cd_offset)
            top_digest = compute_v2_top_digest(fp, cd_offset, cd_bytes, bytes(eocd_for_digest))
            sig_block = build_apk_sig_block_v2(top_digest, key_pem, cert_pem, tmp_dir)

            new_cd_offset = cd_offset + len(sig_block)
            final_eocd = bytearray(eocd_bytes)
            struct.pack_into("<I", final_eocd, 16, new_cd_offset)

            out_tmp = signed_apk + ".tmp"
            with open(out_tmp, "wb") as out_fp:
                fp.seek(0)
                rem = cd_offset
                while rem > 0:
                    n = min(4 * 1024 * 1024, rem)
                    chunk = fp.read(n)
                    out_fp.write(chunk)
                    rem -= len(chunk)
                out_fp.write(sig_block)
                out_fp.write(cd_bytes)
                out_fp.write(final_eocd)

        os.replace(out_tmp, signed_apk)
        verify_signed_apk(signed_apk, cert_pem, tmp_dir)
        print(
            f"[sign_apk] Signed & cryptographically verified v1+v2 APK -> {signed_apk} "
            f"({os.path.getsize(signed_apk):,} bytes)"
        )
        return 0
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
