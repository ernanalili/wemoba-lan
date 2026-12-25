#!/usr/bin/env python3
"""
WeMOBA Bidirectional Game Data Compiler & Overlay Packager (`data_compiler.py`).

Pure Python 3 standard-library toolchain (zero third-party dependencies):
1. `verify-roundtrip` : Runs a 100% byte-exact SHA-256 Round-Trip Equivalence Gate across
   all decodable TDR tables in `assets/Res/Tdr.bytes` (bin -> JSON -> bin).
2. `dump-tdr`         : Exports lossless editable JSON for all 188 TDR tables + `ini.json`
   (preserving exact 140-byte TResHead metadata and full fixed-length arrays for safe re-encoding).
3. `compile-tdr`      : Compiles edited TDR JSON file(s) back into native `TResHead v7` `.bytes`
   binary tables ready for Runtime Resource Override.
4. `dump-skillflow`   : Extracts all 2,108 UTF-8 XML skill logic flows from `assets/Res/skillflow.bytes`
   into human/AI-editable `.xml` files with a manifest.
5. `build-overlay`    : Compiles a workspace `data-overlay-src/` (edited TDR JSONs + SkillFlow XMLs)
   into a deterministic runtime `data-overlay/` bundle with `overlay-manifest.json` and an aggregate
   `data_hash` (16-hex SHA-256) used by the LAN client/server lockstep handshake to prevent desync.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
WORKSPACE_ROOT = REPO_ROOT.parent
DEFAULT_APK = WORKSPACE_ROOT / "game-adventure-v55-merged-a16.apk"
DEFAULT_CAS = WORKSPACE_ROOT / ".wemoba-build-cas"
DEFAULT_CS_ROOT = WORKSPACE_ROOT / "wemoba-lan" / "ref-decompiled-cs"
if not DEFAULT_CS_ROOT.is_dir():
    DEFAULT_CS_ROOT = REPO_ROOT / "ref-decompiled-cs"

if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

import dump_game_assets as dga


WRITE_PRIMS: Dict[str, Tuple[str, int]] = {
    "readInt8": ("<b", 1),
    "readUInt8": ("<B", 1),
    "readInt16": ("<h", 2),
    "readUInt16": ("<H", 2),
    "readInt32": ("<i", 4),
    "readUInt32": ("<I", 4),
    "readInt64": ("<q", 8),
    "readUInt64": ("<Q", 8),
    "readFloat": ("<f", 4),
    "readDouble": ("<d", 8),
}


class BidirectionalTdrCompiler(dga.TdrSchemaRegistry):
    """Exact lossless TDR decoder + encoder derived directly from MobaResDBMeta/*.cs."""

    def decode_record_exact(self, cls: str, buf: bytes, pos: int) -> Tuple[Dict[str, Any], int]:
        rec: Dict[str, Any] = {}
        for op in self.schemas[cls]:
            kind = op[0]
            if kind == "prim":
                _, fname, mname = op
                fmt, sz = WRITE_PRIMS[mname]
                rec[fname] = struct.unpack_from(fmt, buf, pos)[0]
                pos += sz
            elif kind == "prim_arr":
                _, fname, mname, cnt = op
                fmt, sz = WRITE_PRIMS[mname]
                arr_fmt = "<" + f"{cnt}{fmt[-1]}"
                rec[fname] = list(struct.unpack_from(arr_fmt, buf, pos))
                pos += sz * cnt
            elif kind == "cstr":
                _, fname, clen = op
                raw = buf[pos : pos + clen]
                nul = raw.find(b"\x00")
                rec[fname] = (raw[:nul] if nul >= 0 else raw).decode("utf-8")
                pos += clen
            elif kind == "wstr":
                _, fname, clen = op
                raw = buf[pos : pos + clen * 2]
                s = raw.decode("utf-16-le")
                nul = s.find("\x00")
                rec[fname] = s[:nul] if nul >= 0 else s
                pos += clen * 2
            elif kind == "cstr_arr":
                _, fname, clen, cnt = op
                arr = []
                for _ in range(cnt):
                    raw = buf[pos : pos + clen]
                    nul = raw.find(b"\x00")
                    arr.append((raw[:nul] if nul >= 0 else raw).decode("utf-8"))
                    pos += clen
                rec[fname] = arr
            elif kind == "wstr_arr":
                _, fname, clen, cnt = op
                arr = []
                for _ in range(cnt):
                    raw = buf[pos : pos + clen * 2]
                    s = raw.decode("utf-16-le")
                    nul = s.find("\x00")
                    arr.append(s[:nul] if nul >= 0 else s)
                    pos += clen * 2
                rec[fname] = arr
            elif kind == "struct":
                _, fname, sub_cls = op
                sub_val, pos = self.decode_record_exact(sub_cls, buf, pos)
                rec[fname] = sub_val
            elif kind == "struct_arr":
                _, fname, sub_cls, cnt = op
                items = []
                for _ in range(cnt):
                    sub_val, pos = self.decode_record_exact(sub_cls, buf, pos)
                    items.append(sub_val)
                rec[fname] = items
        return rec, pos

    def encode_record_exact(self, cls: str, rec: Dict[str, Any], out: bytearray) -> None:
        for op in self.schemas[cls]:
            kind = op[0]
            if kind == "prim":
                _, fname, mname = op
                fmt, _ = WRITE_PRIMS[mname]
                out.extend(struct.pack(fmt, rec[fname]))
            elif kind == "prim_arr":
                _, fname, mname, cnt = op
                fmt, _ = WRITE_PRIMS[mname]
                vals = rec[fname]
                if len(vals) != cnt:
                    raise ValueError(f"{cls}.{fname}: expected array length {cnt}, got {len(vals)}")
                out.extend(struct.pack("<" + f"{cnt}{fmt[-1]}", *vals))
            elif kind == "cstr":
                _, fname, clen = op
                b = str(rec[fname]).encode("utf-8")
                if len(b) > clen:
                    raise ValueError(f"{cls}.{fname}: UTF-8 byte length {len(b)} exceeds fixed buffer {clen}")
                out.extend(b + b"\x00" * (clen - len(b)))
            elif kind == "wstr":
                _, fname, clen = op
                b = str(rec[fname]).encode("utf-16-le")
                if len(b) > clen * 2:
                    raise ValueError(f"{cls}.{fname}: UTF-16LE byte length {len(b)} exceeds {clen * 2}")
                out.extend(b + b"\x00" * (clen * 2 - len(b)))
            elif kind == "cstr_arr":
                _, fname, clen, cnt = op
                arr = rec[fname]
                if len(arr) != cnt:
                    raise ValueError(f"{cls}.{fname}: expected cstr_arr length {cnt}, got {len(arr)}")
                for s in arr:
                    b = str(s).encode("utf-8")
                    if len(b) > clen:
                        raise ValueError(f"{cls}.{fname}[]: UTF-8 byte length {len(b)} > {clen}")
                    out.extend(b + b"\x00" * (clen - len(b)))
            elif kind == "wstr_arr":
                _, fname, clen, cnt = op
                arr = rec[fname]
                if len(arr) != cnt:
                    raise ValueError(f"{cls}.{fname}: expected wstr_arr length {cnt}, got {len(arr)}")
                for s in arr:
                    b = str(s).encode("utf-16-le")
                    if len(b) > clen * 2:
                        raise ValueError(f"{cls}.{fname}[]: UTF-16LE byte length {len(b)} > {clen * 2}")
                    out.extend(b + b"\x00" * (clen * 2 - len(b)))
            elif kind == "struct":
                _, fname, sub_cls = op
                self.encode_record_exact(sub_cls, rec[fname], out)
            elif kind == "struct_arr":
                _, fname, sub_cls, cnt = op
                items = rec[fname]
                if len(items) != cnt:
                    raise ValueError(f"{cls}.{fname}: expected struct_arr length {cnt}, got {len(items)}")
                for it in items:
                    self.encode_record_exact(sub_cls, it, out)

    def decode_table_lossless(self, table_name: str, raw: bytes) -> Dict[str, Any]:
        if len(raw) < 140:
            raise ValueError(f"{table_name}: buffer too short ({len(raw)} < 140)")
        magic, head_ver, stride, count_hdr = struct.unpack_from("<IIII", raw, 0)
        cls = self.resolve_table_class(table_name)
        if cls is None:
            raise KeyError(f"{table_name}: no schema class in MobaResDBMeta")
        expected_stride = self.struct_size(cls)
        if expected_stride != stride:
            raise ValueError(f"{table_name} ({cls}): schema stride {expected_stride} != header stride {stride}")
        pos = 140
        records: List[Dict[str, Any]] = []
        while pos + stride <= len(raw):
            rec, end_p = self.decode_record_exact(cls, raw, pos)
            if end_p - pos != stride:
                raise AssertionError(f"{table_name}: record consumed {end_p - pos} != stride {stride}")
            records.append(rec)
            pos += stride
        trailing = raw[pos:]
        return {
            "format": "wemoba-tdr-editable-v1",
            "table": table_name,
            "schema_class": cls,
            "primary_keys": self.table_keys.get(table_name, []),
            "header": {
                "magic_u32": magic,
                "version": head_ver,
                "record_stride": stride,
                "record_count": count_hdr,
                "raw_header_b64": base64.b64encode(raw[:140]).decode("ascii"),
                "trailing_b64": base64.b64encode(trailing).decode("ascii") if trailing else "",
            },
            "orig_sha256": hashlib.sha256(raw).hexdigest(),
            "records": records,
        }

    def encode_table_lossless(self, doc: Dict[str, Any]) -> bytes:
        table_name = doc["table"]
        cls = doc.get("schema_class") or self.resolve_table_class(table_name)
        if not cls or cls not in self.schemas:
            raise KeyError(f"{table_name}: unknown schema class {cls!r}")
        hdr_info = doc["header"]
        raw_hdr = bytearray(base64.b64decode(hdr_info["raw_header_b64"]))
        if len(raw_hdr) != 140:
            raise ValueError(f"{table_name}: invalid raw_header length {len(raw_hdr)}")
        stride = self.struct_size(cls)
        records = doc["records"]
        # Update TResHead.iUnit (offset 8) and iCount (offset 12) in case records were added/removed
        struct.pack_into("<II", raw_hdr, 8, stride, len(records))
        out = bytearray(raw_hdr)
        for idx, rec in enumerate(records):
            before = len(out)
            self.encode_record_exact(cls, rec, out)
            if len(out) - before != stride:
                raise AssertionError(f"{table_name}[{idx}]: encoded {len(out) - before} != stride {stride}")
        trailing_b64 = hdr_info.get("trailing_b64", "")
        if trailing_b64:
            out.extend(base64.b64decode(trailing_b64))
        return bytes(out)


def load_tdr_text_assets(apk_path: Path) -> Dict[str, bytes]:
    with zipfile.ZipFile(apk_path, "r") as zf:
        cabs = dga.extract_unity_bundle(zf.read("assets/Res/Tdr.bytes"))
    sf = dga.SerializedFileV9("Tdr", next(iter(cabs.values())))
    assets: Dict[str, bytes] = {}
    for _, (cid, blob) in sf.objects.items():
        if cid != 49:
            continue
        name, p = dga.read_aligned_str(blob, 0, sf.fmt)
        blen = struct.unpack_from(sf.fmt + "I", blob, p)[0]
        assets[name] = blob[p + 4 : p + 4 + blen]
    return assets


def cmd_verify_roundtrip(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    reg = BidirectionalTdrCompiler(Path(args.cs_root))
    assets = load_tdr_text_assets(Path(args.apk))

    matched = 0
    unmatched_schema: List[str] = []
    mismatches: List[str] = []
    total_records = 0
    total_bytes = 0

    for tname in sorted(assets):
        if tname == "ini":
            continue
        raw = assets[tname]
        if reg.resolve_table_class(tname) is None:
            unmatched_schema.append(tname)
            continue
        doc = reg.decode_table_lossless(tname, raw)
        doc_rt = json.loads(json.dumps(doc, ensure_ascii=False))
        rebuilt = reg.encode_table_lossless(doc_rt)
        total_records += len(doc["records"])
        total_bytes += len(raw)
        if hashlib.sha256(rebuilt).hexdigest() == hashlib.sha256(raw).hexdigest():
            matched += 1
        else:
            mismatches.append(tname)

    dt = time.perf_counter() - t0
    print(f"[ROUND-TRIP GATE] Tested={matched + len(mismatches)}/189 in {dt:.2f}s "
          f"({total_records:,} records, {total_bytes / 1048576:.2f} MB)")
    print(f"  100% SHA-256 byte-exact match : {matched}")
    print(f"  Unmatched (no C# class in DLL): {unmatched_schema}")
    print(f"  Mismatches                    : {mismatches}")
    return 0 if not mismatches else 1


def cmd_dump_tdr(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    reg = BidirectionalTdrCompiler(Path(args.cs_root))
    assets = load_tdr_text_assets(Path(args.apk))
    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)

    targets = sorted(assets) if (args.all or not args.table) else args.table
    manifest = []
    skipped = []
    for tname in targets:
        if tname not in assets:
            raise KeyError(f"Table not found in Tdr.bytes: {tname}")
        raw = assets[tname]
        if tname == "ini":
            ini_path = out_dir / "ini.txt"
            ini_path.write_bytes(raw)
            manifest.append({"table": "ini", "file": "ini.txt", "bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest()})
            continue
        if reg.resolve_table_class(tname) is None:
            skipped.append(tname)
            continue
        doc = reg.decode_table_lossless(tname, raw)
        out_file = out_dir / f"{tname}.json"
        out_file.write_text(json.dumps(doc, ensure_ascii=False, indent=2), encoding="utf-8")
        manifest.append({
            "table": tname,
            "file": out_file.name,
            "schema_class": doc["schema_class"],
            "records": len(doc["records"]),
            "bytes": len(raw),
            "sha256": doc["orig_sha256"],
        })

    (out_dir / "_tdr_editable_manifest.json").write_text(
        json.dumps({"apk": Path(args.apk).name, "exported": len(manifest), "skipped": skipped, "tables": manifest}, ensure_ascii=False, indent=2),
        encoding="utf-8",
    )
    print(f"[dump-tdr] Exported {len(manifest)} editable TDR files -> {out_dir} in {time.perf_counter() - t0:.2f}s (skipped={skipped})")
    return 0


def cmd_compile_tdr(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    reg = BidirectionalTdrCompiler(Path(args.cs_root))
    src = Path(args.source)
    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)

    files = [src] if src.is_file() else sorted(p for p in src.glob("*.json") if not p.name.startswith("_"))
    compiled = 0
    for jf in files:
        doc = json.loads(jf.read_text(encoding="utf-8"))
        if doc.get("format") != "wemoba-tdr-editable-v1":
            continue
        raw = reg.encode_table_lossless(doc)
        out_bin = out_dir / f"{doc['table']}.bytes"
        out_bin.write_bytes(raw)
        changed = hashlib.sha256(raw).hexdigest() != doc.get("orig_sha256", "")
        print(f"  [compile-tdr] {doc['table']}.bytes ({len(raw):,} B, records={len(doc['records'])}, modified={changed})")
        compiled += 1
    print(f"[compile-tdr] Compiled {compiled} table(s) -> {out_dir} in {time.perf_counter() - t0:.2f}s")
    return 0


def cmd_dump_skillflow(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    apk_path = Path(args.apk)
    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)

    with zipfile.ZipFile(apk_path, "r") as zf:
        cabs = dga.extract_unity_bundle(zf.read("assets/Res/skillflow.bytes"))
        # Also resolve logical ResMapDict paths if available
        map_cabs = dga.extract_unity_bundle(zf.read("assets/Res/MapDict.bytes"))

    # Build lower asset-name -> full logical path mapping from MapDict.bytes when possible
    name_to_paths: Dict[str, List[str]] = {}
    map_sf = dga.SerializedFileV9("MapDict", next(iter(map_cabs.values())))
    for _, (cid, blob) in map_sf.objects.items():
        if cid == 49:
            _, p = dga.read_aligned_str(blob, 0, map_sf.fmt)
            blen = struct.unpack_from(map_sf.fmt + "I", blob, p)[0]
            txt = blob[p + 4 : p + 4 + blen].decode("utf-8", errors="replace")
            for line in txt.splitlines():
                parts = line.strip().split()
                if len(parts) >= 2 and parts[1].lower() == "skillflow":
                    full_p = parts[0].strip().lower()
                    leaf = full_p.rsplit("/", 1)[-1]
                    name_to_paths.setdefault(leaf, []).append(full_p)

    sf = dga.SerializedFileV9("skillflow", next(iter(cabs.values())))
    entries = []
    filt = (args.filter or "").lower()
    for _, (cid, blob) in sf.objects.items():
        if cid != 49:
            continue
        name, p = dga.read_aligned_str(blob, 0, sf.fmt)
        blen = struct.unpack_from(sf.fmt + "I", blob, p)[0]
        raw = blob[p + 4 : p + 4 + blen]
        lname = name.lower()
        logical_paths = name_to_paths.get(lname, [f"skillflow/_flat/{lname}"])
        rel_path = logical_paths[0]
        if filt and filt not in rel_path and filt not in lname:
            continue
        target = out_dir / (rel_path + ".xml")
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(raw)
        entries.append({
            "name": name,
            "logical_paths": logical_paths,
            "file": str(target.relative_to(out_dir)),
            "bytes": len(raw),
            "sha256": hashlib.sha256(raw).hexdigest(),
        })

    entries.sort(key=lambda x: x["file"])
    (out_dir / "_skillflow_manifest.json").write_text(
        json.dumps({"apk": apk_path.name, "count": len(entries), "flows": entries}, ensure_ascii=False, indent=2),
        encoding="utf-8",
    )
    print(f"[dump-skillflow] Extracted {len(entries)} XML skillflows -> {out_dir} in {time.perf_counter() - t0:.2f}s")
    return 0


def _iter_resource_manager_text_assets(apk_path: Path, prefixes: Tuple[str, ...]) -> List[Tuple[str, bytes]]:
    """Extracts all ClassID=49 TextAsset entries from mainData ResourceManager matching prefixes."""
    with zipfile.ZipFile(apk_path, "r") as zf:
        md_sf = dga.SerializedFileV9("mainData", zf.read("assets/bin/Data/mainData"))
        ext_names = [e["pathName"].split("/")[-1] for e in md_sf.externals]
        namelist = set(zf.namelist())
        sf_cache: Dict[str, Optional[dga.SerializedFileV9]] = {}

        def get_sf(short_name: str) -> Optional[dga.SerializedFileV9]:
            if short_name not in sf_cache:
                fn = f"assets/bin/Data/{short_name}"
                sf_cache[short_name] = dga.SerializedFileV9(short_name, zf.read(fn)) if fn in namelist else None
            return sf_cache[short_name]

        results: List[Tuple[str, bytes]] = []
        for _, (cid, raw) in md_sf.objects.items():
            if cid != 147:
                continue
            cnt = struct.unpack_from(md_sf.fmt + "I", raw, 0)[0]
            p = 4
            for _ in range(cnt):
                rpath, p = dga.read_aligned_str(raw, p, md_sf.fmt)
                fid, pid = struct.unpack_from(md_sf.fmt + "ii", raw, p)
                p += 8
                if not any(rpath.startswith(px) for px in prefixes):
                    continue
                backing = ext_names[fid - 1] if 1 <= fid <= len(ext_names) else "mainData"
                sf = get_sf(backing)
                if sf is None or pid not in sf.objects:
                    continue
                ocid, blob = sf.objects[pid]
                if ocid != 49:
                    continue
                _, pos = dga.read_aligned_str(blob, 0, sf.fmt)
                blen = struct.unpack_from(sf.fmt + "I", blob, pos)[0]
                results.append((rpath, blob[pos + 4 : pos + 4 + blen]))
            break
    results.sort(key=lambda x: x[0])
    return results


def _ensure_spawner_codec(apk_path: Path, cas_dir: Path) -> Tuple[Path, Path]:
    """Compiles & caches SpawnerCodec.exe linked against base APK's Assembly-CSharp-firstpass.dll."""
    cs_src = SCRIPT_DIR / "spawner_codec.cs"
    st = apk_path.stat()
    key = hashlib.sha256(
        f"spawner_codec_v2|{st.st_size}|{st.st_mtime_ns}|{hashlib.sha256(cs_src.read_bytes()).hexdigest()[:16]}".encode()
    ).hexdigest()[:16]
    cache_dir = cas_dir / "spawner_codec" / key
    exe_path = cache_dir / "SpawnerCodec.exe"
    managed_dir = cache_dir / "Managed"
    if exe_path.is_file() and (managed_dir / "Assembly-CSharp-firstpass.dll").is_file():
        return exe_path, managed_dir

    tmp_dir = cas_dir / "spawner_codec" / f".tmp_{key}_{os.getpid()}"
    shutil.rmtree(tmp_dir, ignore_errors=True)
    tmp_managed = tmp_dir / "Managed"
    tmp_managed.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(apk_path, "r") as zf:
        for info in zf.infolist():
            if info.filename.startswith("assets/bin/Data/Managed/") and info.filename.endswith(".dll"):
                bname = Path(info.filename).name
                if bname != "mscorlib.dll":
                    (tmp_managed / bname).write_bytes(zf.read(info))
    subprocess.run(
        [
            "/opt/homebrew/bin/mcs",
            "-optimize+",
            f"-r:{tmp_managed / 'Assembly-CSharp-firstpass.dll'}",
            f"-r:{tmp_managed / 'UnityEngine.dll'}",
            f"-out:{tmp_dir / 'SpawnerCodec.exe'}",
            str(cs_src),
        ],
        check=True,
    )
    cache_dir.parent.mkdir(parents=True, exist_ok=True)
    if not cache_dir.exists():
        try:
            os.replace(tmp_dir, cache_dir)
        except OSError:
            shutil.rmtree(tmp_dir, ignore_errors=True)
    else:
        shutil.rmtree(tmp_dir, ignore_errors=True)
    return exe_path, managed_dir


def cmd_dump_bevtree(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    apk_path = Path(args.apk)
    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)
    items = _iter_resource_manager_text_assets(apk_path, ("bevtree/",))
    manifest = []
    for rpath, raw in items:
        bev_id = rpath.split("/", 1)[1]
        dest = out_dir / f"{bev_id}.xml"
        dest.write_bytes(raw)
        bev_name = ""
        try:
            root = ET.fromstring(raw.decode("utf-8", errors="replace"))
            bn = root.find("bevname")
            if bn is not None:
                bev_name = bn.attrib.get("val", "")
        except Exception:
            pass
        manifest.append({
            "bev_id": bev_id,
            "name": bev_name,
            "resource_path": rpath,
            "file": dest.name,
            "bytes": len(raw),
            "sha256": hashlib.sha256(raw).hexdigest(),
        })
    (out_dir / "_bevtree_manifest.json").write_text(
        json.dumps({"apk": apk_path.name, "count": len(manifest), "trees": manifest}, ensure_ascii=False, indent=2),
        encoding="utf-8",
    )
    print(f"[dump-bevtree] Extracted {len(manifest)} AI behavior tree XMLs -> {out_dir} in {time.perf_counter() - t0:.2f}s")
    return 0


def _collect_spawner_entries(apk_path: Path) -> List[Tuple[str, str, bytes]]:
    """Returns list of (logical_key, schema_hint, raw_bytes) for all PVP & PVE spawners."""
    items = _iter_resource_manager_text_assets(apk_path, ("moba/map/", "moba/spawner/"))
    out: List[Tuple[str, str, bytes]] = []
    for rpath, raw in items:
        if rpath.startswith("moba/map/"):
            leaf = rpath.rsplit("/", 1)[-1]
            if leaf.startswith("spawner"):
                out.append((rpath, "GroupSpawnDesc", raw))
        elif rpath.startswith("moba/spawner/"):
            out.append((rpath, "auto", raw))
    return out


def cmd_dump_spawners(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    apk_path = Path(args.apk)
    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)
    exe_path, managed_dir = _ensure_spawner_codec(apk_path, Path(args.cas_dir))
    entries = _collect_spawner_entries(apk_path)

    with tempfile.TemporaryDirectory(prefix="wemoba_spawner_") as td:
        td_p = Path(td)
        tsv_lines = []
        for idx, (key, hint, raw) in enumerate(entries):
            bp = td_p / f"{idx}.bin"
            bp.write_bytes(raw)
            tsv_lines.append(f"{key}\t{bp}\t{hint}")
        tsv_p = td_p / "manifest.tsv"
        tsv_p.write_text("\n".join(tsv_lines) + "\n", encoding="utf-8")
        env = {**os.environ, "MONO_PATH": str(managed_dir)}
        mode = "verify-batch" if args.verify_only else "decode-batch"
        subprocess.run(["/opt/homebrew/bin/mono", str(exe_path), mode, str(tsv_p), str(out_dir)], env=env, check=True)

    if not args.verify_only:
        manifest = [{"key": k, "file": f"{k}.json", "bytes": len(r), "sha256": hashlib.sha256(r).hexdigest()} for k, _, r in entries]
        (out_dir / "_spawners_manifest.json").write_text(
            json.dumps({"apk": apk_path.name, "count": len(manifest), "spawners": manifest}, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
    print(f"[spawners:{'verify' if args.verify_only else 'dump'}] Processed {len(entries)} spawners in {time.perf_counter() - t0:.2f}s")
    return 0


def cmd_dump_maps_and_configs(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    apk_path = Path(args.apk)
    maps_dir = Path(args.maps_out)
    cfg_dir = Path(args.configs_out)
    maps_dir.mkdir(parents=True, exist_ok=True)
    cfg_dir.mkdir(parents=True, exist_ok=True)

    # 1. Extract all map grid binaries + plain text map grids (scenemaptext / scenemapytext)
    map_items = _iter_resource_manager_text_assets(apk_path, ("moba/map/",))
    map_manifest = []
    for rpath, raw in map_items:
        leaf = rpath.rsplit("/", 1)[-1]
        if leaf.startswith("spawner"):
            continue
        rel = rpath[len("moba/map/"):]
        if leaf in ("scenemaptext", "scenemapytext"):
            dest = maps_dir / (rel + ".txt")
            dest.parent.mkdir(parents=True, exist_ok=True)
            dest.write_bytes(raw)
            map_manifest.append({"resource_path": rpath, "file": str(dest.relative_to(maps_dir)), "kind": "text", "bytes": len(raw)})
        else:
            dest = maps_dir / (rel + ".bytes")
            dest.parent.mkdir(parents=True, exist_ok=True)
            dest.write_bytes(raw)
            meta: Dict[str, Any] = {"resource_path": rpath, "file": str(dest.relative_to(maps_dir)), "kind": "binary", "bytes": len(raw)}
            if leaf.startswith("mapbytes") and len(raw) >= 32:
                ver, scale, w, h, x0, z0, x1, z1 = struct.unpack_from("<iiiiiiii", raw, 0)
                meta["grid_header"] = {"version": ver, "scale": scale, "width": w, "height": h, "bounds": [x0, z0, x1, z1]}
            map_manifest.append(meta)
    (maps_dir / "_maps_manifest.json").write_text(
        json.dumps({"apk": apk_path.name, "count": len(map_manifest), "maps": map_manifest}, ensure_ascii=False, indent=2),
        encoding="utf-8",
    )

    # 2. Extract loose APK assets/*.ini, *.xml, *.json, *.cfg, *.txt configs
    cfg_manifest = []
    with zipfile.ZipFile(apk_path, "r") as zf:
        for info in sorted(zf.infolist(), key=lambda x: x.filename):
            fn = info.filename
            if not fn.startswith("assets/") or fn.startswith("assets/Res/") or fn.startswith("assets/bin/"):
                continue
            if any(fn.lower().endswith(ext) for ext in (".ini", ".xml", ".json", ".cfg", ".txt")):
                raw = zf.read(info)
                rel = fn[len("assets/"):]
                dest = cfg_dir / rel
                dest.parent.mkdir(parents=True, exist_ok=True)
                dest.write_bytes(raw)
                cfg_manifest.append({"apk_path": fn, "file": rel, "bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest()})
    (cfg_dir / "_apk_configs_manifest.json").write_text(
        json.dumps({"apk": apk_path.name, "count": len(cfg_manifest), "configs": cfg_manifest}, ensure_ascii=False, indent=2),
        encoding="utf-8",
    )
    print(f"[dump-maps] Exported {len(map_manifest)} map grid files -> {maps_dir} & {len(cfg_manifest)} APK configs -> {cfg_dir} in {time.perf_counter() - t0:.2f}s")
    return 0


_HEX32_RE = re.compile(r"^[0-9a-f]{32}$")
_NAMED_OBJECT_CIDS = frozenset({
    21, 27, 28, 43, 48, 49, 74, 83, 84, 89, 90, 91, 115, 128, 134, 142, 150, 156, 184, 200, 213, 221,
})


def _parse_gameobject_name(blob: bytes, fmt: str) -> str:
    if len(blob) < 8:
        return ""
    comp_cnt = struct.unpack_from(fmt + "I", blob, 0)[0]
    pos = 4 + comp_cnt * 12 + 4  # m_Component[] + m_Layer
    if pos + 4 > len(blob):
        return ""
    name, _ = dga.read_aligned_str(blob, pos, fmt)
    return name


def _extract_first_named_object(sf: dga.SerializedFileV9) -> Optional[Dict[str, Any]]:
    for pid, (cid, blob) in sf.objects.items():
        name = ""
        if cid == 1:
            name = _parse_gameobject_name(blob, sf.fmt)
        elif cid in _NAMED_OBJECT_CIDS and len(blob) >= 4:
            slen = struct.unpack_from(sf.fmt + "I", blob, 0)[0]
            if 0 < slen <= 256 and 4 + slen <= len(blob):
                cand, _ = dga.read_aligned_str(blob, 0, sf.fmt)
                if cand and all(32 <= ord(ch) < 127 or ord(ch) > 127 for ch in cand):
                    name = cand
        if name:
            return {"path_id": pid, "class_id": cid, "m_Name": name}
    return None


def cmd_dump_mapdict(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    apk_path = Path(args.apk)
    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)

    with zipfile.ZipFile(apk_path, "r") as zf:
        cabs = dga.extract_unity_bundle(zf.read("assets/Res/MapDict.bytes"))
        map_sf = dga.SerializedFileV9("MapDict", next(iter(cabs.values())))
        res_map_xml_bytes: Optional[bytes] = None
        for _, (cid, blob) in map_sf.objects.items():
            if cid != 49:
                continue
            name, p = dga.read_aligned_str(blob, 0, map_sf.fmt)
            if name == "ResMapDict":
                blen = struct.unpack_from(map_sf.fmt + "I", blob, p)[0]
                res_map_xml_bytes = blob[p + 4 : p + 4 + blen]
                break
        if res_map_xml_bytes is None:
            raise RuntimeError("TextAsset 'ResMapDict' not found in assets/Res/MapDict.bytes")

        xml_out = out_dir / "ResMapDict.xml"
        xml_out.write_bytes(res_map_xml_bytes)

        root = ET.fromstring(res_map_xml_bytes.decode("utf-8", errors="replace"))
        mapdict_entries: List[Dict[str, str]] = []
        tdr_counts: Dict[str, int] = {}
        for elem in root.findall("MapDictXml"):
            entry = {
                "key": (elem.findtext("m_strKey") or "").strip(),
                "res": (elem.findtext("m_strRes") or "").strip(),
                "tdr": (elem.findtext("m_strTDR") or "").strip(),
                "lod": (elem.findtext("m_strLOD") or "").strip(),
                "para_num": (elem.findtext("m_ParaNum") or "").strip(),
                "clip_group": (elem.findtext("m_clipGroup") or "").strip(),
            }
            mapdict_entries.append(entry)
            tdr_counts[entry["tdr"]] = tdr_counts.get(entry["tdr"], 0) + 1

        bindata_files: List[Dict[str, Any]] = []
        prefix = "assets/bin/Data/"
        for info in sorted(zf.infolist(), key=lambda x: x.filename):
            fn = info.filename
            if not fn.startswith(prefix):
                continue
            leaf = fn[len(prefix):]
            if "/" in leaf or not _HEX32_RE.match(leaf):
                continue
            raw = zf.read(info)
            rec: Dict[str, Any] = {
                "file": leaf,
                "apk_path": fn,
                "bytes": len(raw),
                "class_counts": {},
                "first_named_object": None,
            }
            try:
                sf = dga.SerializedFileV9(leaf, raw)
                cc: Dict[str, int] = {}
                for _, (cid, _) in sf.objects.items():
                    k = str(cid)
                    cc[k] = cc.get(k, 0) + 1
                rec["class_counts"] = cc
                rec["object_count"] = len(sf.objects)
                rec["first_named_object"] = _extract_first_named_object(sf)
            except Exception as ex:
                rec["parse_error"] = str(ex)
            bindata_files.append(rec)

    index_doc = {
        "apk": apk_path.name,
        "resmapdict_xml": "ResMapDict.xml",
        "resmapdict_sha256": hashlib.sha256(res_map_xml_bytes).hexdigest(),
        "mapdict_entry_count": len(mapdict_entries),
        "mapdict_bundle_counts": dict(sorted(tdr_counts.items())),
        "bindata_hex32_count": len(bindata_files),
        "bindata_hex32_files": bindata_files,
        "mapdict_entries": mapdict_entries,
    }
    (out_dir / "bindata_index.json").write_text(
        json.dumps(index_doc, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    print(
        f"[dump-mapdict] Exported ResMapDict.xml ({len(mapdict_entries):,} entries) & "
        f"bindata_index.json ({len(bindata_files)} 32-hex files) -> {out_dir} in {time.perf_counter() - t0:.2f}s"
    )
    return 0


def cmd_dump_char_logical(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    apk_path = Path(args.apk)
    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)

    with zipfile.ZipFile(apk_path, "r") as zf:
        cabs = dga.extract_unity_bundle(zf.read("assets/Res/char_logical.bytes"))
    cab_name, cab_bytes = next(iter(cabs.items()))
    sf = dga.SerializedFileV9("char_logical", cab_bytes)

    go_by_pid: Dict[int, str] = {}
    game_objects: List[Dict[str, Any]] = []
    dummy_sockets: List[str] = []
    animation_clips: List[Dict[str, Any]] = []

    for pid, (cid, blob) in sf.objects.items():
        if cid == 1:
            name = _parse_gameobject_name(blob, sf.fmt)
            go_by_pid[pid] = name
            game_objects.append({"path_id": pid, "name": name})
            if name.lower().startswith("dummy"):
                dummy_sockets.append(name)
        elif cid == 74:
            name, _ = dga.read_aligned_str(blob, 0, sf.fmt)
            animation_clips.append({"path_id": pid, "name": name})

    capsule_colliders: List[Dict[str, Any]] = []
    for pid, (cid, blob) in sf.objects.items():
        if cid != 136 or len(blob) < 44:
            continue
        go_fid, go_pid, mat_fid, mat_pid = struct.unpack_from(sf.fmt + "iiii", blob, 0)
        is_trigger, enabled = struct.unpack_from("BB", blob, 16)
        radius, height, direction, cx, cy, cz = struct.unpack_from(sf.fmt + "ffifff", blob, 20)
        capsule_colliders.append({
            "path_id": pid,
            "game_object_file_id": go_fid,
            "game_object_path_id": go_pid,
            "game_object_name": go_by_pid.get(go_pid, ""),
            "is_trigger": bool(is_trigger),
            "enabled": bool(enabled),
            "radius": round(radius, 6),
            "height": round(height, 6),
            "direction": direction,
            "center": [round(cx, 6), round(cy, 6), round(cz, 6)],
        })

    game_objects.sort(key=lambda x: (x["name"], x["path_id"]))
    dummy_sockets = sorted(set(dummy_sockets))
    animation_clips.sort(key=lambda x: (x["name"], x["path_id"]))
    capsule_colliders.sort(key=lambda x: (x["game_object_name"], x["path_id"]))

    doc = {
        "apk": apk_path.name,
        "cab": cab_name,
        "object_count": len(sf.objects),
        "game_object_count": len(game_objects),
        "dummy_socket_count": len(dummy_sockets),
        "capsule_collider_count": len(capsule_colliders),
        "animation_clip_count": len(animation_clips),
        "dummy_sockets": dummy_sockets,
        "capsule_colliders": capsule_colliders,
        "animation_clips": animation_clips,
        "game_objects": game_objects,
    }
    out_file = out_dir / "char_logical.json"
    out_file.write_text(json.dumps(doc, ensure_ascii=False, indent=2), encoding="utf-8")
    print(
        f"[dump-char-logical] Exported {len(game_objects)} GameObjects ({len(dummy_sockets)} Dummy_*), "
        f"{len(capsule_colliders)} CapsuleColliders, {len(animation_clips)} AnimationClips -> {out_file} "
        f"in {time.perf_counter() - t0:.2f}s"
    )
    return 0


def cmd_build_overlay(args: argparse.Namespace) -> int:
    """
    Compiles edited files under `<src>/tdr/`, `<src>/skillflow/`, `<src>/bevtree/`, and `<src>/spawner/`
    into a runtime overlay directory with deterministic `overlay-manifest.json` + aggregate `data_hash`.
    """
    t0 = time.perf_counter()
    src_dir = Path(args.source)
    out_dir = Path(args.out)
    out_tdr = out_dir / "tdr"
    out_sf = out_dir / "skillflow"
    out_bev = out_dir / "bevtree"
    out_sp = out_dir / "spawner"
    out_tdr.mkdir(parents=True, exist_ok=True)
    out_sf.mkdir(parents=True, exist_ok=True)
    out_bev.mkdir(parents=True, exist_ok=True)
    out_sp.mkdir(parents=True, exist_ok=True)

    reg: Optional[BidirectionalTdrCompiler] = None
    spawner_codec: Optional[Tuple[Path, Path]] = None
    manifest_entries: List[Dict[str, Any]] = []

    src_tdr = src_dir / "tdr"
    if src_tdr.is_dir():
        for p in sorted(src_tdr.iterdir()):
            if p.name.startswith("_") or not p.is_file():
                continue
            if p.suffix == ".json":
                if reg is None:
                    reg = BidirectionalTdrCompiler(Path(args.cs_root))
                doc = json.loads(p.read_text(encoding="utf-8"))
                raw = reg.encode_table_lossless(doc)
                tname = doc["table"]
                dest = out_tdr / f"{tname}.bytes"
                dest.write_bytes(raw)
                manifest_entries.append({
                    "kind": "tdr",
                    "key": tname,
                    "path": f"tdr/{tname}.bytes",
                    "bytes": len(raw),
                    "sha256": hashlib.sha256(raw).hexdigest(),
                })
            elif p.name == "ini.txt" or p.suffix == ".bytes":
                raw = p.read_bytes()
                key = "ini" if p.name == "ini.txt" else p.stem
                dest = out_tdr / f"{key}.bytes"
                dest.write_bytes(raw)
                manifest_entries.append({
                    "kind": "tdr",
                    "key": key,
                    "path": f"tdr/{key}.bytes",
                    "bytes": len(raw),
                    "sha256": hashlib.sha256(raw).hexdigest(),
                })

    src_sf = src_dir / "skillflow"
    if src_sf.is_dir():
        for p in sorted(src_sf.rglob("*.xml")):
            if p.name.startswith("_"):
                continue
            raw = p.read_bytes()
            ET.fromstring(raw.decode("utf-8"))
            rel = p.relative_to(src_sf).as_posix()
            logical_key = ("skillflow/" + rel[:-4]).lower()
            dest = out_sf / rel
            dest.parent.mkdir(parents=True, exist_ok=True)
            dest.write_bytes(raw)
            manifest_entries.append({
                "kind": "skillflow",
                "key": logical_key,
                "path": f"skillflow/{rel}",
                "bytes": len(raw),
                "sha256": hashlib.sha256(raw).hexdigest(),
            })

    src_bev = src_dir / "bevtree"
    if src_bev.is_dir():
        for p in sorted(src_bev.glob("*.xml")):
            if p.name.startswith("_"):
                continue
            raw = p.read_bytes()
            ET.fromstring(raw.decode("utf-8"))
            bev_id = p.stem
            dest = out_bev / f"{bev_id}.xml"
            dest.write_bytes(raw)
            manifest_entries.append({
                "kind": "bevtree",
                "key": bev_id,
                "path": f"bevtree/{bev_id}.xml",
                "bytes": len(raw),
                "sha256": hashlib.sha256(raw).hexdigest(),
            })

    src_sp = src_dir / "spawner"
    if src_sp.is_dir():
        for p in sorted(src_sp.rglob("*")):
            if not p.is_file() or p.name.startswith("_"):
                continue
            if p.suffix == ".json":
                doc = json.loads(p.read_text(encoding="utf-8"))
                if doc.get("format") != "wemoba-spawner-editable-v1":
                    continue
                if spawner_codec is None:
                    spawner_codec = _ensure_spawner_codec(Path(args.apk), Path(args.cas_dir))
                key = str(doc["key"]).lower()
                dest = out_sp / (key + ".bytes")
                dest.parent.mkdir(parents=True, exist_ok=True)
                env = {**os.environ, "MONO_PATH": str(spawner_codec[1])}
                subprocess.run(
                    ["/opt/homebrew/bin/mono", str(spawner_codec[0]), "encode", str(p), str(dest)],
                    env=env,
                    check=True,
                    stdout=subprocess.DEVNULL,
                )
                raw = dest.read_bytes()
                manifest_entries.append({
                    "kind": "spawner",
                    "key": key,
                    "path": f"spawner/{key}.bytes",
                    "bytes": len(raw),
                    "sha256": hashlib.sha256(raw).hexdigest(),
                })
            elif p.suffix == ".bytes":
                rel = p.relative_to(src_sp).as_posix()
                key = rel[:-6].lower()
                raw = p.read_bytes()
                dest = out_sp / rel
                dest.parent.mkdir(parents=True, exist_ok=True)
                dest.write_bytes(raw)
                manifest_entries.append({
                    "kind": "spawner",
                    "key": key,
                    "path": f"spawner/{rel}",
                    "bytes": len(raw),
                    "sha256": hashlib.sha256(raw).hexdigest(),
                })

    src_mapdict = src_dir / "mapdict" / "ResMapDict.xml"
    if src_mapdict.is_file():
        raw = src_mapdict.read_bytes()
        ET.fromstring(raw.decode("utf-8"))
        out_md = out_dir / "mapdict"
        out_md.mkdir(parents=True, exist_ok=True)
        (out_md / "ResMapDict.xml").write_bytes(raw)
        manifest_entries.append({
            "kind": "mapdict",
            "key": "resmapdict",
            "path": "mapdict/ResMapDict.xml",
            "bytes": len(raw),
            "sha256": hashlib.sha256(raw).hexdigest(),
        })

    manifest_entries.sort(key=lambda e: (e["kind"], e["key"]))
    agg = hashlib.sha256()
    for e in manifest_entries:
        agg.update(f"{e['kind']}|{e['key']}|{e['sha256']}\n".encode("utf-8"))
    data_hash = agg.hexdigest()[:16] if manifest_entries else ""

    manifest_doc = {
        "schema": "wemoba-data-overlay-v1",
        "data_hash": data_hash,
        "count": len(manifest_entries),
        "entries": manifest_entries,
    }
    (out_dir / "overlay-manifest.json").write_text(
        json.dumps(manifest_doc, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    print(f"[build-overlay] Built {len(manifest_entries)} overlay entries -> {out_dir} "
          f"(data_hash={data_hash or '<empty>'}) in {time.perf_counter() - t0:.2f}s")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description="WeMOBA Bidirectional Data Compiler & Overlay Packager")
    ap.add_argument("--apk", default=str(DEFAULT_APK))
    ap.add_argument("--cs-root", default=str(DEFAULT_CS_ROOT))
    ap.add_argument("--cas-dir", default=str(DEFAULT_CAS))
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_ver = sub.add_parser("verify-roundtrip", help="Verify 100% SHA-256 byte-exact round-trip on all TDR tables")
    p_ver.set_defaults(func=cmd_verify_roundtrip)

    p_dt = sub.add_parser("dump-tdr", help="Export lossless editable TDR JSONs")
    p_dt.add_argument("--all", action="store_true", help="Export all 188 decodable TDR tables + ini")
    p_dt.add_argument("--table", action="append", default=[], help="Specific table name(s)")
    p_dt.add_argument("--out", default=str(REPO_ROOT / "ref-assets-dump" / "tdr-editable"))
    p_dt.set_defaults(func=cmd_dump_tdr)

    p_ct = sub.add_parser("compile-tdr", help="Compile edited TDR JSON back to native .bytes")
    p_ct.add_argument("source", help="JSON file or directory of editable TDR JSONs")
    p_ct.add_argument("--out", required=True, help="Output directory for compiled .bytes files")
    p_ct.set_defaults(func=cmd_compile_tdr)

    p_sf = sub.add_parser("dump-skillflow", help="Extract all 2,108 UTF-8 XML skillflows")
    p_sf.add_argument("--filter", default="", help="Optional substring filter on path/name")
    p_sf.add_argument("--out", default=str(REPO_ROOT / "ref-assets-dump" / "skillflow"))
    p_sf.set_defaults(func=cmd_dump_skillflow)

    p_bt = sub.add_parser("dump-bevtree", help="Extract all 47 AI behavior tree XMLs")
    p_bt.add_argument("--out", default=str(REPO_ROOT / "ref-assets-dump" / "bevtree"))
    p_bt.set_defaults(func=cmd_dump_bevtree)

    p_sp = sub.add_parser("dump-spawners", help="Decode all 388 PVP/PVE spawner binaries to editable JSON")
    p_sp.add_argument("--out", default=str(REPO_ROOT / "ref-assets-dump" / "spawners"))
    p_sp.add_argument("--verify-only", action="store_true", help="Run 100% byte-exact round-trip gate without writing JSON")
    p_sp.set_defaults(func=cmd_dump_spawners)

    p_mp = sub.add_parser("dump-maps", help="Export map walkability/height grids & loose APK configs")
    p_mp.add_argument("--maps-out", default=str(REPO_ROOT / "ref-assets-dump" / "maps"))
    p_mp.add_argument("--configs-out", default=str(REPO_ROOT / "ref-assets-dump" / "apk-configs"))
    p_mp.set_defaults(func=cmd_dump_maps_and_configs)

    p_md = sub.add_parser("dump-mapdict", help="Extract ResMapDict.xml and index assets/bin/Data/<32-hex> files")
    p_md.add_argument("--out", default=str(REPO_ROOT / "ref-assets-dump" / "mapdict"))
    p_md.set_defaults(func=cmd_dump_mapdict)

    p_cl = sub.add_parser("dump-char-logical", help="Extract GameObjects, CapsuleColliders, and AnimationClips from char_logical.bytes")
    p_cl.add_argument("--out", default=str(REPO_ROOT / "ref-assets-dump" / "char-logical"))
    p_cl.set_defaults(func=cmd_dump_char_logical)

    p_ov = sub.add_parser("build-overlay", help="Compile edited TDR/SkillFlow/BevTree/Spawner/MapDict into runtime overlay bundle")
    p_ov.add_argument("--source", required=True, help="Input directory containing tdr/, skillflow/, bevtree/, spawner/")
    p_ov.add_argument("--out", required=True, help="Output runtime overlay directory")
    p_ov.set_defaults(func=cmd_build_overlay)

    args = ap.parse_args()
    return args.func(args)


if __name__ == "__main__":
    sys.exit(main())
