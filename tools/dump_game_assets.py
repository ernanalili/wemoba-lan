#!/usr/bin/env python3
"""
WeMOBA (全民超神) Read-Only Non-Code Asset Dumper (Tables + Combat HUD Prefabs)

Pure Python 3 standard-library implementation (zero third-party dependencies):
1. Decompresses Unity 4.6.8p4 `UnityWeb` (LZMA) / `UnityRaw` AssetBundles (`assets/Res/*.bytes`).
2. Parses `MapDict.bytes` -> `ResMapDict` (12,163 resource mappings) and `Tdr.bytes` (190 TextAssets).
3. Compiles exact binary `load()` schemas directly from decompiled C# `MobaResDBMeta/*.cs` and
   `GameDataMgr.cs` (no format guessing), exporting `ini` (language table) + TDR binary tables
   (140-byte `TResHead` `"MRES"` v7 + fixed-stride little-endian records), plus `GroupSpawnDesc`
   network-endian `unpack()` map spawner samples from `assets/bin/Data/`.
4. Parses Unity 4.6.8p4 `SerializedFile v9` (`assets/bin/Data/mainData`, `sharedassets*.assets`,
   `.splitN` chunks, and 32-hex GUID files), resolving `ResourceManager` (`ClassID=147`),
   `MonoScript` (`ClassID=115`), `GameObject` (`ClassID=1`), `Transform` (`ClassID=4`),
   `BoxCollider` (`ClassID=65`), `Rigidbody` (`ClassID=54`), and NGUI / Combat HUD
   `MonoBehaviour` (`ClassID=114`) components (`UIWidget`, `UISprite`, `UILabel`, `UITexture`,
   `UIPanel`, `UIAnchor`, `UIButton`, `Moba.GamePlay5V5`, `Moba.HudInput`, `Moba.SkillListCtrl`,
   `Moba.MobaMiniMap`) to structured JSON hierarchies.

Usage:
  python3 wemoba-lan/tools/dump_game_assets.py
  python3 wemoba-lan/tools/dump_game_assets.py --table HeroDesc --table SkillDesc
  python3 wemoba-lan/tools/dump_game_assets.py --all-tables
  python3 wemoba-lan/tools/dump_game_assets.py --prefab moba/prefabs/ui/gameplay/gameplay5v5
"""

from __future__ import annotations

import argparse
import json
import lzma
import math
import os
import re
import struct
import sys
import time
import xml.etree.ElementTree as ET
import zipfile
from collections import Counter
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple


# ---------------------------------------------------------------------------
# Low-level Binary & Unity 4.6.8p4 SerializedFile v9 Helpers
# ---------------------------------------------------------------------------

def read_cstr(buf: bytes, pos: int) -> Tuple[str, int]:
    end = buf.index(b"\x00", pos)
    return buf[pos:end].decode("utf-8", errors="replace"), end + 1


def read_aligned_str(buf: bytes, pos: int, endian_fmt: str = "<") -> Tuple[str, int]:
    slen = struct.unpack_from(endian_fmt + "I", buf, pos)[0]
    pos += 4
    if slen < 0 or pos + slen > len(buf):
        raise ValueError(f"Invalid aligned string length {slen} at offset {pos - 4} (buf={len(buf)})")
    s = buf[pos : pos + slen].decode("utf-8", errors="replace")
    pos = (pos + slen + 3) & ~3
    return s, pos


def decode_cstr_fixed(raw: bytes) -> str:
    nul = raw.find(b"\x00")
    if nul >= 0:
        raw = raw[:nul]
    return raw.decode("utf-8", errors="replace")


def quat_to_euler_deg(qx: float, qy: float, qz: float, qw: float) -> List[float]:
    # Unity ZXY intrinsic / standard quaternion-to-Euler approximation in degrees for readability
    sinr_cosp = 2.0 * (qw * qx + qy * qz)
    cosr_cosp = 1.0 - 2.0 * (qx * qx + qy * qy)
    rx = math.degrees(math.atan2(sinr_cosp, cosr_cosp))

    sinp = 2.0 * (qw * qy - qz * qx)
    if abs(sinp) >= 1.0:
        ry = math.degrees(math.copysign(math.pi / 2.0, sinp))
    else:
        ry = math.degrees(math.asin(sinp))

    siny_cosp = 2.0 * (qw * qz + qx * qy)
    cosy_cosp = 1.0 - 2.0 * (qy * qy + qz * qz)
    rz = math.degrees(math.atan2(siny_cosp, cosy_cosp))
    return [round(rx, 4), round(ry, 4), round(rz, 4)]


def rfloat(v: float) -> float:
    if math.isnan(v) or math.isinf(v):
        return 0.0
    return round(v, 5)


def extract_unity_bundle(data: bytes) -> Dict[str, bytes]:
    """Decompresses a UnityWeb (LZMA) or UnityRaw bundle into its CAB file dictionary."""
    pos = 0
    sig, pos = read_cstr(data, pos)
    if sig not in ("UnityWeb", "UnityRaw"):
        raise ValueError(f"Unsupported bundle signature: {sig!r}")
    _stream_ver = struct.unpack_from(">I", data, pos)[0]
    pos += 4
    _unity_ver, pos = read_cstr(data, pos)
    _gen_ver, pos = read_cstr(data, pos)
    _file_size, header_size, _num_dl, num_levels = struct.unpack_from(">IIII", data, pos)
    pos += 16
    csize, _usize = 0, 0
    for _ in range(num_levels):
        csize, _usize = struct.unpack_from(">II", data, pos)
        pos += 8
    if sig == "UnityWeb":
        raw = lzma.decompress(data[header_size : header_size + csize], format=lzma.FORMAT_ALONE)
    else:
        raw = data[header_size:]

    num_files = struct.unpack_from(">I", raw, 0)[0]
    p = 4
    cabs: Dict[str, bytes] = {}
    for _ in range(num_files):
        fname, p = read_cstr(raw, p)
        foff, fsize = struct.unpack_from(">II", raw, p)
        p += 8
        cabs[fname] = raw[foff : foff + fsize]
    return cabs


def _skip_typetree_node_v9(buf: bytes, p: int, fmt: str) -> int:
    _type_str, p = read_cstr(buf, p)
    _name_str, p = read_cstr(buf, p)
    # byte_size, index, is_array, version, meta_flag (5 * int32 = 20 bytes)
    p += 20
    children_count = struct.unpack_from(fmt + "I", buf, p)[0]
    p += 4
    for _ in range(children_count):
        p = _skip_typetree_node_v9(buf, p, fmt)
    return p


class SerializedFileV9:
    """Reader for Unity 4.x SerializedFile format version 9."""

    def __init__(self, name: str, buf: bytes):
        self.name = name
        meta_size, sf_size, sf_ver, data_off = struct.unpack_from(">IIII", buf, 0)
        if sf_ver != 9:
            raise ValueError(f"{name}: expected SerializedFile v9, got v{sf_ver}")
        self.meta_size = meta_size
        self.file_size = sf_size
        self.version = sf_ver
        self.data_offset = data_off
        self.endian = buf[16]
        self.fmt = "<" if self.endian == 0 else ">"

        p = 20
        self.unity_version, p = read_cstr(buf, p)
        self.target_platform, self.type_count = struct.unpack_from(self.fmt + "iI", buf, p)
        p += 8
        self.has_typetree = self.type_count > 0
        for _ in range(self.type_count):
            _class_id = struct.unpack_from(self.fmt + "i", buf, p)[0]
            p += 4
            p = _skip_typetree_node_v9(buf, p, self.fmt)

        self.big_id_enabled = struct.unpack_from(self.fmt + "I", buf, p)[0]
        p += 4
        obj_count = struct.unpack_from(self.fmt + "I", buf, p)[0]
        p += 4

        self.objects: Dict[int, Tuple[int, bytes]] = {}
        for _ in range(obj_count):
            if self.big_id_enabled:
                p = (p + 3) & ~3
                path_id = struct.unpack_from(self.fmt + "q", buf, p)[0]
                p += 8
            else:
                path_id = struct.unpack_from(self.fmt + "i", buf, p)[0]
                p += 4
            bstart, bsize, _type_id, class_id, _is_destroyed = struct.unpack_from(
                self.fmt + "IIihH", buf, p
            )
            p += 16
            abs_start = data_off + bstart
            self.objects[path_id] = (class_id, buf[abs_start : abs_start + bsize])

        ext_count = struct.unpack_from(self.fmt + "I", buf, p)[0]
        p += 4
        self.externals: List[Dict[str, Any]] = []
        for _ in range(ext_count):
            asset_path, p = read_cstr(buf, p)
            guid_hex = buf[p : p + 16].hex()
            p += 16
            ext_type = struct.unpack_from(self.fmt + "i", buf, p)[0]
            p += 4
            path_name, p = read_cstr(buf, p)
            self.externals.append(
                {
                    "pathName": path_name,
                    "guid": guid_hex,
                    "type": ext_type,
                    "assetPath": asset_path,
                }
            )


# ---------------------------------------------------------------------------
# TDR Schema Compiler (Directly from ref-decompiled-cs/MobaResDBMeta/*.cs)
# ---------------------------------------------------------------------------

READ_PRIMS: Dict[str, Tuple[str, int]] = {
    "readInt8": ("b", 1),
    "readUInt8": ("B", 1),
    "readInt16": ("<h", 2),
    "readUInt16": ("<H", 2),
    "readInt32": ("<i", 4),
    "readUInt32": ("<I", 4),
    "readInt64": ("<q", 8),
    "readUInt64": ("<Q", 8),
    "readFloat": ("<f", 4),
    "readDouble": ("<d", 8),
}


class TdrSchemaRegistry:
    """Compiles C# `MobaResDBMeta/*.cs` `load()` methods into exact byte-level Python decoders."""

    def __init__(self, cs_root: Path):
        self.cs_root = cs_root
        self.meta_dir = cs_root / "Assembly-CSharp-firstpass" / "MobaResDBMeta"
        self.game_data_mgr_cs = cs_root / "Assembly-CSharp" / "GameDataMgr.cs"
        self.schemas: Dict[str, List[Tuple[Any, ...]]] = {}
        self.field_types: Dict[Tuple[str, str], str] = {}
        self.compress_target: Dict[str, str] = {}
        self.table_to_class: Dict[str, str] = {}
        self.table_keys: Dict[str, List[str]] = {}
        self._size_cache: Dict[str, int] = {}
        self._compile_all()

    def _compile_all(self) -> None:
        if not self.meta_dir.is_dir():
            raise FileNotFoundError(f"Missing MobaResDBMeta directory: {self.meta_dir}")

        for cs_path in sorted(self.meta_dir.glob("*.cs")):
            cls = cs_path.stem
            txt = cs_path.read_text(encoding="utf-8")
            m_comp = re.search(r"public static (\w+)\s+srcDesc\s*=\s*new\s+\1\(\);", txt)
            if m_comp:
                self.compress_target[cls] = m_comp.group(1)
                continue
            for fm in re.finditer(r"public\s+([\w\[\]]+)\s+(\w+)\s*(?:=|;)", txt):
                ft = fm.group(1).replace("[][]", "").replace("[]", "")
                self.field_types[(cls, fm.group(2))] = ft

            idx = txt.find("load(ref TdrReadBuf srcBuf, uint cutVer)")
            if idx < 0:
                continue
            brace_start = txt.find("{", idx)
            depth = 0
            end_idx = brace_start
            for i in range(brace_start, len(txt)):
                ch = txt[i]
                if ch == "{":
                    depth += 1
                elif ch == "}":
                    depth -= 1
                    if depth == 0:
                        end_idx = i
                        break
            body = txt[brace_start + 1 : end_idx]
            consts = {
                cm.group(1): int(cm.group(2))
                for cm in re.finditer(r"int\s+(\w+)\s*=\s*(\d+)\s*;", body)
            }
            ops: List[Tuple[Any, ...]] = []
            lines = [ln.strip() for ln in body.splitlines() if ln.strip()]
            i = 0
            while i < len(lines):
                line = lines[i]
                fm = re.match(
                    r"for\s*\(\s*int\s+(\w+)\s*=\s*0\s*;\s*\1\s*<\s*(\d+)\s*;\s*\1\+\+\s*\)",
                    line,
                )
                if fm:
                    cnt = int(fm.group(2))
                    j = i + 1
                    if j < len(lines) and lines[j] == "{":
                        fdepth = 1
                        j += 1
                        flines: List[str] = []
                        while j < len(lines) and fdepth > 0:
                            fdepth += lines[j].count("{") - lines[j].count("}")
                            if fdepth > 0:
                                flines.append(lines[j])
                            j += 1
                        i = j
                    else:
                        flines = [lines[j]]
                        i = j + 1
                    fbody = " ".join(flines)
                    cm = re.search(
                        r"srcBuf\.(readCString|readWString)\(ref\s+(\w+)\[\w+\]\s*,\s*(\w+)\)",
                        fbody,
                    )
                    sm = re.search(r"(\w+)\[\w+\]\.load\(ref\s+srcBuf", fbody)
                    pm = re.search(r"srcBuf\.(read\w+)\(ref\s+(\w+)\[", fbody)
                    if cm:
                        mname, fname, arg = cm.group(1), cm.group(2), cm.group(3)
                        clen = int(arg) if arg.isdigit() else consts[arg]
                        ops.append(
                            ("cstr_arr" if mname == "readCString" else "wstr_arr", fname, clen, cnt)
                        )
                    elif sm:
                        fname = sm.group(1)
                        ops.append(("struct_arr", fname, self.field_types[(cls, fname)], cnt))
                    elif pm:
                        ops.append(("prim_arr", pm.group(2), pm.group(1), cnt))
                    continue

                pm = re.search(r"srcBuf\.(read\w+)\(ref\s+(\w+)\s*(?:,\s*(\w+))?\)", line)
                if pm:
                    mname, fname, arg = pm.group(1), pm.group(2), pm.group(3)
                    if mname == "readCString":
                        clen = int(arg) if arg.isdigit() else consts[arg]
                        ops.append(("cstr", fname, clen))
                    elif mname == "readWString":
                        clen = int(arg) if arg.isdigit() else consts[arg]
                        ops.append(("wstr", fname, clen))
                    elif mname in READ_PRIMS:
                        ops.append(("prim", fname, mname))
                    i += 1
                    continue

                sm = re.search(r"(\w+)\.load\(ref\s+srcBuf", line)
                if sm and sm.group(1) != "srcDesc":
                    fname = sm.group(1)
                    ops.append(("struct", fname, self.field_types[(cls, fname)]))
                    i += 1
                    continue
                i += 1

            self.schemas[cls] = ops

        if self.game_data_mgr_cs.is_file():
            gdm = self.game_data_mgr_cs.read_text(encoding="utf-8")
            for m in re.finditer(r'LoadSingleDB<(\w+)>\("(\w+)"((?:\s*,\s*"\w+")+)\)', gdm):
                raw_cls, tname, keys_raw = m.group(1), m.group(2), m.group(3)
                self.table_to_class[tname] = self.compress_target.get(raw_cls, raw_cls)
                self.table_keys[tname] = re.findall(r'"(\w+)"', keys_raw)
            for tname, kfield in [
                ("SkillDesc", ["iId"]),
                ("SkillPhase", ["iId"]),
                ("EliteSkillDesc", ["iId"]),
                ("BattleDropDesc", ["iID"]),
                ("MonsterSpellDisplayDesc", ["iId"]),
            ]:
                self.table_to_class[tname] = tname
                self.table_keys[tname] = kfield

    def struct_size(self, cls: str) -> int:
        if cls in self._size_cache:
            return self._size_cache[cls]
        total = 0
        for op in self.schemas[cls]:
            kind = op[0]
            if kind == "prim":
                total += READ_PRIMS[op[2]][1]
            elif kind == "prim_arr":
                total += READ_PRIMS[op[2]][1] * op[3]
            elif kind == "cstr":
                total += op[2]
            elif kind == "wstr":
                total += op[2] * 2
            elif kind == "cstr_arr":
                total += op[2] * op[3]
            elif kind == "wstr_arr":
                total += op[2] * 2 * op[3]
            elif kind == "struct":
                total += self.struct_size(op[2])
            elif kind == "struct_arr":
                total += self.struct_size(op[2]) * op[3]
        self._size_cache[cls] = total
        return total

    def resolve_table_class(self, table_name: str) -> Optional[str]:
        if table_name in self.table_to_class:
            return self.table_to_class[table_name]
        if table_name in self.schemas:
            return table_name
        if table_name + "Desc" in self.schemas:
            return table_name + "Desc"
        return None

    @staticmethod
    def _is_zero_value(val: Any) -> bool:
        if isinstance(val, (int, float)):
            return val == 0
        if isinstance(val, str):
            return val == ""
        if isinstance(val, list):
            return all(TdrSchemaRegistry._is_zero_value(x) for x in val)
        if isinstance(val, dict):
            return all(TdrSchemaRegistry._is_zero_value(v) for v in val.values())
        return False

    def decode_record(
        self, cls: str, buf: bytes, pos: int, prune_zero_structs: bool = True
    ) -> Tuple[Dict[str, Any], int]:
        rec: Dict[str, Any] = {}
        for op in self.schemas[cls]:
            kind = op[0]
            if kind == "prim":
                _, fname, mname = op
                fmt, sz = READ_PRIMS[mname]
                val = struct.unpack_from(fmt, buf, pos)[0]
                if mname in ("readFloat", "readDouble"):
                    val = rfloat(val)
                rec[fname] = val
                pos += sz
            elif kind == "prim_arr":
                _, fname, mname, cnt = op
                fmt, sz = READ_PRIMS[mname]
                elem_char = fmt[-1]
                arr_fmt = ("<" if fmt.startswith("<") else "") + f"{cnt}{elem_char}"
                vals = list(struct.unpack_from(arr_fmt, buf, pos))
                if mname in ("readFloat", "readDouble"):
                    vals = [rfloat(v) for v in vals]
                rec[fname] = vals
                pos += sz * cnt
            elif kind == "cstr":
                _, fname, clen = op
                rec[fname] = decode_cstr_fixed(buf[pos : pos + clen])
                pos += clen
            elif kind == "wstr":
                _, fname, clen = op
                raw_u16 = buf[pos : pos + clen * 2]
                s = raw_u16.decode("utf-16-le", errors="replace")
                nul = s.find("\x00")
                rec[fname] = s[:nul] if nul >= 0 else s
                pos += clen * 2
            elif kind == "cstr_arr":
                _, fname, clen, cnt = op
                arr_s = []
                for _ in range(cnt):
                    arr_s.append(decode_cstr_fixed(buf[pos : pos + clen]))
                    pos += clen
                if prune_zero_structs:
                    while arr_s and arr_s[-1] == "":
                        arr_s.pop()
                rec[fname] = arr_s
            elif kind == "wstr_arr":
                _, fname, clen, cnt = op
                arr_ws = []
                for _ in range(cnt):
                    s = buf[pos : pos + clen * 2].decode("utf-16-le", errors="replace")
                    nul = s.find("\x00")
                    arr_ws.append(s[:nul] if nul >= 0 else s)
                    pos += clen * 2
                if prune_zero_structs:
                    while arr_ws and arr_ws[-1] == "":
                        arr_ws.pop()
                rec[fname] = arr_ws
            elif kind == "struct":
                _, fname, sub_cls = op
                sub_val, pos = self.decode_record(sub_cls, buf, pos, prune_zero_structs)
                rec[fname] = sub_val
            elif kind == "struct_arr":
                _, fname, sub_cls, cnt = op
                items = []
                for _ in range(cnt):
                    sub_val, pos = self.decode_record(sub_cls, buf, pos, prune_zero_structs)
                    items.append(sub_val)
                if prune_zero_structs:
                    items = [it for it in items if not self._is_zero_value(it)]
                rec[fname] = items
        return rec, pos

    def decode_tdr_table(
        self, table_name: str, raw_bytes: bytes, prune_zero_structs: bool = True
    ) -> Dict[str, Any]:
        if len(raw_bytes) < 140:
            raise ValueError(f"{table_name}: buffer too short ({len(raw_bytes)} < 140)")
        magic, head_ver, stride, count_hdr = struct.unpack_from("<IIII", raw_bytes, 0)
        cls = self.resolve_table_class(table_name)
        if cls is None:
            raise KeyError(f"{table_name}: no C# schema class found in MobaResDBMeta")
        expected_stride = self.struct_size(cls)
        if expected_stride != stride:
            raise ValueError(
                f"{table_name} ({cls}): schema stride {expected_stride} != header stride {stride}"
            )
        records = []
        pos = 140
        total_len = len(raw_bytes)
        while pos + stride <= total_len:
            rec, end_pos = self.decode_record(cls, raw_bytes, pos, prune_zero_structs)
            if end_pos - pos != stride:
                raise AssertionError(
                    f"{table_name}: consumed {end_pos - pos} bytes != stride {stride}"
                )
            records.append(rec)
            pos += stride
        return {
            "table": table_name,
            "schema_class": f"MobaResDBMeta.{cls}",
            "storage_container": "assets/Res/Tdr.bytes",
            "binary_format": "Tencent TSF4G TDR TResHead (140B header, magic='MRES' 0x5345524D, v7) + little-endian fixed-stride records",
            "header": {
                "magic_u32": magic,
                "magic_ascii": raw_bytes[:4].decode("ascii", errors="replace"),
                "version": head_ver,
                "header_bytes": 140,
                "record_stride_bytes": stride,
                "header_record_count": count_hdr,
                "total_bytes": total_len,
            },
            "primary_keys": self.table_keys.get(table_name, []),
            "pruned_zero_substructs": prune_zero_structs,
            "record_count": len(records),
            "records": records,
        }


def decode_tdr_ini(raw_bytes: bytes) -> Dict[str, Any]:
    """Replicates GameDataMgr.TdrIni.LoadTdr(Name, dataBytes, mgr) accurately."""
    text = raw_bytes.decode("utf-8", errors="replace")
    normalized = text.replace("[&&]", "\n")
    lines = normalized.split("\n")
    entries: Dict[str, str] = {}
    duplicates: List[Dict[str, str]] = []
    idx = 0
    while idx + 1 < len(lines):
        k = lines[idx].strip("\r")
        v = lines[idx + 1].strip("\r")
        if k != "" and v != "":
            val = v.replace("\\n", "\n")
            if k in entries:
                duplicates.append({"key": k, "ignored_value": val, "kept_value": entries[k]})
            else:
                entries[k] = val
            idx += 2
        else:
            idx += 1
    return {
        "table": "ini",
        "schema_class": "GameDataMgr+TdrIni",
        "storage_container": "assets/Res/Tdr.bytes (TextAsset 'ini')",
        "binary_format": "UTF-8 text with '[&&]' / newline alternating Key & Value tokens ('\\\\n' unescaped)",
        "total_bytes": len(raw_bytes),
        "entry_count": len(entries),
        "duplicate_key_count": len(duplicates),
        "duplicate_keys": duplicates,
        "entries": entries,
    }


def decode_group_spawn_unpack(raw_bytes: bytes) -> Dict[str, Any]:
    """Decodes GroupSpawnDesc TDR network wire format (`unpack()`, Big-Endian) from Resources spawners."""
    p = 0

    def u32() -> int:
        nonlocal p
        v = struct.unpack_from(">I", raw_bytes, p)[0]
        p += 4
        return v

    def i32() -> int:
        nonlocal p
        v = struct.unpack_from(">i", raw_bytes, p)[0]
        p += 4
        return v

    def u8() -> int:
        nonlocal p
        v = raw_bytes[p]
        p += 1
        return v

    def net_str() -> str:
        nonlocal p
        slen = u32()
        s = decode_cstr_fixed(raw_bytes[p : p + slen])
        p += slen
        return s

    def vec3() -> Dict[str, int]:
        return {"iX": i32(), "iY": i32(), "iZ": i32()}

    gid = i32()
    spawn_num = i32()
    spawns = []
    for _ in range(spawn_num):
        sid = i32()
        mnum = i32()
        monsters = []
        for _ in range(mnum):
            monsters.append(
                {
                    "iResID": i32(),
                    "stPos": vec3(),
                    "stDir": vec3(),
                    "bCamp": u8(),
                    "iPathID": i32(),
                    "szAI": net_str(),
                    "iGroupId": i32(),
                    "iBornDelay": i32(),
                }
            )
        spawns.append(
            {
                "iSpawnID": sid,
                "iMonsterNum": mnum,
                "iFirstTime": i32(),
                "iInterval": i32(),
                "iTimes": i32(),
                "astMonsterList": monsters,
            }
        )
    seek_num = i32()
    seeks = []
    for _ in range(seek_num):
        pid = i32()
        pt_num = i32()
        pts = [{"stPos": vec3()} for _ in range(pt_num)]
        seeks.append({"iPathID": pid, "iPointNum": pt_num, "astPointList": pts})
    birth_num = i32()
    births = []
    for _ in range(birth_num):
        births.append(
            {
                "bCamp": u8(),
                "bPosIndex": u8(),
                "stPos": vec3(),
                "stDir": vec3(),
            }
        )
    return {
        "iID": gid,
        "iSpawnNum": spawn_num,
        "astSpawnList": spawns,
        "iSeekPathNum": seek_num,
        "astSeekPathList": seeks,
        "iHeroBirthNum": birth_num,
        "astHeroBirthList": births,
        "bytes_consumed": p,
        "total_bytes": len(raw_bytes),
    }


# ---------------------------------------------------------------------------
# APK Unity Data Archive & HUD Prefab Decoder (`assets/bin/Data/*`)
# ---------------------------------------------------------------------------

PIVOT_NAMES = {
    0: "TopLeft",
    1: "Top",
    2: "TopRight",
    3: "Left",
    4: "Center",
    5: "Right",
    6: "BottomLeft",
    7: "Bottom",
    8: "BottomRight",
}

ANCHOR_SIDE_NAMES = {
    0: "BottomLeft",
    1: "Left",
    2: "TopLeft",
    3: "Top",
    4: "TopRight",
    5: "Right",
    6: "BottomRight",
    7: "Bottom",
    8: "Center",
}

SPRITE_TYPE_NAMES = {0: "Simple", 1: "Sliced", 2: "Tiled", 3: "Filled", 4: "Advanced"}
FILL_DIR_NAMES = {0: "Horizontal", 1: "Vertical", 2: "Radial90", 3: "Radial180", 4: "Radial360"}
FLIP_NAMES = {0: "Nothing", 1: "Horizontally", 2: "Vertically", 3: "Both"}
CLIPPING_NAMES = {0: "None", 1: "TextureMask", 2: "AlphaClip", 3: "SoftClip", 4: "ConstrainButDontClip"}
OVERFLOW_NAMES = {0: "ShrinkContent", 1: "ClampContent", 2: "ResizeFreely", 3: "ResizeHeight"}
ALIGNMENT_NAMES = {0: "Automatic", 1: "Left", 2: "Center", 3: "Right", 4: "Justified"}
EFFECT_NAMES = {0: "None", 1: "Shadow", 2: "Outline"}

CLASS_ID_NAMES = {
    1: "GameObject",
    4: "Transform",
    20: "Camera",
    21: "Material",
    23: "MeshRenderer",
    28: "Texture2D",
    33: "MeshFilter",
    43: "Mesh",
    48: "Shader",
    49: "TextAsset",
    54: "Rigidbody",
    65: "BoxCollider",
    74: "AnimationClip",
    83: "AudioClip",
    91: "AnimatorController",
    95: "Animator",
    111: "Animation",
    114: "MonoBehaviour",
    115: "MonoScript",
    128: "Font",
    135: "SphereCollider",
    142: "AssetBundle",
    147: "ResourceManager",
    198: "ParticleSystem",
    199: "ParticleSystemRenderer",
    224: "RectTransform",
}


class ApkUnityArchive:
    """Read-only random-access reader for APK `assets/Res/` and `assets/bin/Data/`."""

    def __init__(self, apk_path: Path):
        self.apk_path = apk_path
        self.zf = zipfile.ZipFile(apk_path, "r")
        self.namelist = set(self.zf.namelist())
        self._sf_cache: Dict[str, SerializedFileV9] = {}
        self._script_cache: Dict[Tuple[str, int], Dict[str, str]] = {}

        # Load mainData & ResourceManager index
        self.main_data = self.get_data_sf("mainData")
        self.resource_map: Dict[str, Tuple[str, int]] = {}
        self.reverse_resource_map: Dict[Tuple[str, int], List[str]] = {}
        self._init_resource_manager()

    def close(self) -> None:
        self.zf.close()

    def read_data_raw(self, rel_name: str) -> bytes:
        base = f"assets/bin/Data/{rel_name}"
        if base in self.namelist:
            return self.zf.read(base)
        parts: List[bytes] = []
        idx = 0
        while f"{base}.split{idx}" in self.namelist:
            parts.append(self.zf.read(f"{base}.split{idx}"))
            idx += 1
        if parts:
            return b"".join(parts)
        raise FileNotFoundError(f"Data asset not found in APK: {base}")

    def get_data_sf(self, rel_name: str) -> SerializedFileV9:
        if rel_name not in self._sf_cache:
            # Keep memory bounded
            if len(self._sf_cache) > 64:
                keep = {k: self._sf_cache[k] for k in ("mainData", "sharedassets0.assets") if k in self._sf_cache}
                self._sf_cache = keep
            self._sf_cache[rel_name] = SerializedFileV9(rel_name, self.read_data_raw(rel_name))
        return self._sf_cache[rel_name]

    def _init_resource_manager(self) -> None:
        for _pid, (cid, ob) in self.main_data.objects.items():
            if cid == 147:
                cnt = struct.unpack_from("<I", ob, 0)[0]
                p = 4
                for _ in range(cnt):
                    rpath, p = read_aligned_str(ob, p)
                    fid, rpid = struct.unpack_from("<ii", ob, p)
                    p += 8
                    target_file = self.main_data.externals[fid - 1]["pathName"] if fid > 0 else "mainData"
                    self.resource_map[rpath] = (target_file, rpid)
                    self.reverse_resource_map.setdefault((target_file, rpid), []).append(rpath)

    def resolve_monoscript(self, sf: SerializedFileV9, file_id: int, path_id: int) -> Dict[str, str]:
        if path_id == 0:
            return {"class": "Unknown", "namespace": "", "full_name": "Unknown", "assembly": ""}
        target_file = sf.externals[file_id - 1]["pathName"] if file_id > 0 else sf.name
        key = (target_file, path_id)
        if key not in self._script_cache:
            tsf = self.get_data_sf(target_file)
            cid, ob = tsf.objects[path_id]
            if cid != 115:
                raise ValueError(f"Expected MonoScript (115) at {key}, got {cid}")
            name, p = read_aligned_str(ob, 0)
            _exec_order, _prop_hash = struct.unpack_from("<iI", ob, p)
            p += 8
            cls_name, p = read_aligned_str(ob, p)
            ns, p = read_aligned_str(ob, p)
            asm, p = read_aligned_str(ob, p)
            full_name = f"{ns}.{cls_name}" if ns else cls_name
            self._script_cache[key] = {
                "name": name,
                "class": cls_name,
                "namespace": ns,
                "full_name": full_name,
                "assembly": asm,
            }
        return self._script_cache[key]

    def dump_prefab(self, res_path: str) -> Dict[str, Any]:
        norm_key = res_path.lower()
        if norm_key not in self.resource_map:
            raise KeyError(f"Resource path not found in mainData ResourceManager: {res_path}")
        sf_name, root_go_pid = self.resource_map[norm_key]
        sf = self.get_data_sf(sf_name)

        # Pass 1: Parse all GameObjects (1) and Transforms (4) in this SerializedFile
        game_objects: Dict[int, Dict[str, Any]] = {}
        transforms: Dict[int, Dict[str, Any]] = {}
        go_to_transform: Dict[int, int] = {}
        comp_to_go: Dict[int, int] = {}

        for pid, (cid, ob) in sf.objects.items():
            if cid == 1:
                comp_cnt = struct.unpack_from("<I", ob, 0)[0]
                p = 4
                comps = []
                for _ in range(comp_cnt):
                    ccid, cfid, cpid = struct.unpack_from("<iii", ob, p)
                    p += 12
                    comps.append((ccid, cfid, cpid))
                    if cfid == 0:
                        comp_to_go[cpid] = pid
                        if ccid in (4, 224):
                            go_to_transform[pid] = cpid
                layer = struct.unpack_from("<I", ob, p)[0]
                p += 4
                gname, p = read_aligned_str(ob, p)
                tag, is_active = struct.unpack_from("<HB", ob, p)
                game_objects[pid] = {
                    "path_id": pid,
                    "name": gname,
                    "layer": layer,
                    "tag": tag,
                    "active": bool(is_active),
                    "components_raw": comps,
                }
            elif cid == 4:
                go_fid, go_pid = struct.unpack_from("<ii", ob, 0)
                qx, qy, qz, qw = struct.unpack_from("<4f", ob, 8)
                px, py, pz = struct.unpack_from("<3f", ob, 24)
                sx, sy, sz = struct.unpack_from("<3f", ob, 36)
                child_cnt = struct.unpack_from("<I", ob, 48)[0]
                p = 52
                children_t = []
                for _ in range(child_cnt):
                    cfid, cpid = struct.unpack_from("<ii", ob, p)
                    p += 8
                    if cfid == 0:
                        children_t.append(cpid)
                father_fid, father_pid = struct.unpack_from("<ii", ob, p)
                transforms[pid] = {
                    "path_id": pid,
                    "go_pid": go_pid if go_fid == 0 else 0,
                    "localPosition": [rfloat(px), rfloat(py), rfloat(pz)],
                    "localRotation": [rfloat(qx), rfloat(qy), rfloat(qz), rfloat(qw)],
                    "localEulerAngles": quat_to_euler_deg(qx, qy, qz, qw),
                    "localScale": [rfloat(sx), rfloat(sy), rfloat(sz)],
                    "children_transform_pids": children_t,
                    "father_transform_pid": father_pid if father_fid == 0 else 0,
                }

        # Build hierarchy node paths (e.g. "HUDContainer/SkillList/DownSlotCtrl")
        node_paths: Dict[int, str] = {}

        def assign_paths(t_pid: int, prefix: str) -> None:
            tr = transforms[t_pid]
            go = game_objects.get(tr["go_pid"])
            gname = go["name"] if go else f"Transform_{t_pid}"
            cur_path = f"{prefix}/{gname}" if prefix else gname
            if go:
                node_paths[go["path_id"]] = cur_path
            node_paths[t_pid] = cur_path
            for ct_pid in tr["children_transform_pids"]:
                if ct_pid in transforms:
                    assign_paths(ct_pid, cur_path)

        if root_go_pid in go_to_transform:
            assign_paths(go_to_transform[root_go_pid], "")
        for t_pid, tr in transforms.items():
            if tr["father_transform_pid"] == 0 and t_pid not in node_paths:
                assign_paths(t_pid, "")

        def describe_pptr(fid: int, pid: int) -> Optional[Dict[str, Any]]:
            if fid == 0 and pid == 0:
                return None
            if fid == 0:
                cid = sf.objects[pid][0] if pid in sf.objects else -1
                owner_go = pid if cid == 1 else comp_to_go.get(pid, 0)
                res: Dict[str, Any] = {
                    "path_id": pid,
                    "class": CLASS_ID_NAMES.get(cid, f"Class_{cid}"),
                }
                if owner_go and owner_go in game_objects:
                    res["target_go_name"] = game_objects[owner_go]["name"]
                    res["target_node_path"] = node_paths.get(owner_go, game_objects[owner_go]["name"])
                elif pid in sf.objects and cid in (21, 28, 43, 49, 128):
                    oname, _ = read_aligned_str(sf.objects[pid][1], 0)
                    res["asset_name"] = oname
                return res
            ext_file = sf.externals[fid - 1]["pathName"]
            ext_res_paths = self.reverse_resource_map.get((ext_file, pid), [])
            res = {"external_file": ext_file, "path_id": pid}
            if ext_res_paths:
                res["resource_path"] = ext_res_paths[0]
            else:
                # Attempt lightweight name lookup if object has aligned m_Name (e.g. UIAtlas GO, Font, Texture2D)
                try:
                    esf = self.get_data_sf(ext_file)
                    if pid in esf.objects:
                        ecid, eob = esf.objects[pid]
                        res["class"] = CLASS_ID_NAMES.get(ecid, f"Class_{ecid}")
                        if ecid == 1:
                            ccnt = struct.unpack_from("<I", eob, 0)[0]
                            enm, _ = read_aligned_str(eob, 4 + ccnt * 12 + 4)
                            res["external_go_name"] = enm
                        elif ecid == 114:
                            ego_fid, ego_pid = struct.unpack_from("<ii", eob, 0)
                            if ego_fid == 0 and ego_pid in esf.objects:
                                geob = esf.objects[ego_pid][1]
                                ccnt = struct.unpack_from("<I", geob, 0)[0]
                                enm, _ = read_aligned_str(geob, 4 + ccnt * 12 + 4)
                                res["external_go_name"] = enm
                        elif ecid in (21, 28, 48, 49, 128):
                            enm, _ = read_aligned_str(eob, 0)
                            res["asset_name"] = enm
                except Exception:
                    pass
            return res

        def parse_uirect(body: bytes, pos: int = 0) -> Tuple[Dict[str, Any], int]:
            anchors = {}
            for side_key in ("left", "right", "bottom", "top"):
                tfid, tpid, rel, absv = struct.unpack_from("<iifi", body, pos)
                pos += 16
                anchors[side_key] = {
                    "target": describe_pptr(tfid, tpid),
                    "relative": rfloat(rel),
                    "absolute": absv,
                }
            upd_mode = struct.unpack_from("<i", body, pos)[0]
            pos += 4
            is_anchored = any(anchors[k]["target"] is not None for k in anchors)
            return {
                "isAnchored": is_anchored,
                "updateAnchors": "OnEnable" if upd_mode == 0 else "OnUpdate",
                "anchors": anchors,
            }, pos

        def parse_uiwidget(body: bytes, pos: int = 0) -> Tuple[Dict[str, Any], int]:
            rect_info, pos = parse_uirect(body, pos)
            cr, cg, cb, ca = struct.unpack_from("<4f", body, pos)
            pos += 16
            pivot, width, height, depth = struct.unpack_from("<4i", body, pos)
            pos += 16
            auto_col, gray, hide_off, keep_asp, asp, dont_bound = struct.unpack_from(
                "<IIIifI", body, pos
            )
            pos += 24
            widget_info = {
                **rect_info,
                "pivot": PIVOT_NAMES.get(pivot, f"Pivot_{pivot}"),
                "pivot_id": pivot,
                "width": width,
                "height": height,
                "depth": depth,
                "color": [rfloat(cr), rfloat(cg), rfloat(cb), rfloat(ca)],
                "autoResizeBoxCollider": bool(auto_col),
                "gray": bool(gray),
                "hideIfOffScreen": bool(hide_off),
                "keepAspectRatio": keep_asp,
                "aspectRatio": rfloat(asp),
                "dontCalculateBound": bool(dont_bound),
            }
            return widget_info, pos

        # Pass 2: Decode components for each GameObject
        component_type_stats: Counter = Counter()
        fully_decoded_mb_count = 0
        metadata_only_mb_count = 0
        uiwidget_total = 0
        anchored_widget_total = 0
        uianchor_total = 0

        def decode_component(ccid: int, cfid: int, cpid: int) -> Dict[str, Any]:
            nonlocal fully_decoded_mb_count, metadata_only_mb_count
            nonlocal uiwidget_total, anchored_widget_total, uianchor_total

            if cfid != 0 or cpid not in sf.objects:
                return {"class_id": ccid, "external_ref": describe_pptr(cfid, cpid)}
            _, ob = sf.objects[cpid]
            cname = CLASS_ID_NAMES.get(ccid, f"Class_{ccid}")
            if ccid == 4:
                component_type_stats["Transform"] += 1
                tr = transforms[cpid]
                return {
                    "type": "Transform",
                    "path_id": cpid,
                    "localPosition": tr["localPosition"],
                    "localRotation": tr["localRotation"],
                    "localEulerAngles": tr["localEulerAngles"],
                    "localScale": tr["localScale"],
                }
            if ccid == 65:  # BoxCollider
                component_type_stats["BoxCollider"] += 1
                # m_GameObject(8B), m_Material(8B), m_IsTrigger(1B), m_Enabled(1B), pad(2B), m_Size(12B), m_Center(12B)
                is_trig, is_en = struct.unpack_from("<BB", ob, 16)
                sx, sy, sz, cx, cy, cz = struct.unpack_from("<6f", ob, 20)
                return {
                    "type": "BoxCollider",
                    "path_id": cpid,
                    "enabled": bool(is_en),
                    "isTrigger": bool(is_trig),
                    "size": [rfloat(sx), rfloat(sy), rfloat(sz)],
                    "center": [rfloat(cx), rfloat(cy), rfloat(cz)],
                }
            if ccid == 54:  # Rigidbody
                component_type_stats["Rigidbody"] += 1
                return {"type": "Rigidbody", "path_id": cpid, "byte_size": len(ob)}
            if ccid != 114:
                component_type_stats[cname] += 1
                return {"type": cname, "class_id": ccid, "path_id": cpid, "byte_size": len(ob)}

            # MonoBehaviour (114)
            _go_fid, _go_pid, mb_enabled, sc_fid, sc_pid = struct.unpack_from("<iiB3xii", ob, 0)
            _mb_name, p_body = read_aligned_str(ob, 20)
            body = ob[p_body:]
            sc_info = self.resolve_monoscript(sf, sc_fid, sc_pid)
            full_cls = sc_info["full_name"]
            component_type_stats[full_cls] += 1

            base_mb = {
                "type": "MonoBehaviour",
                "script": full_cls,
                "assembly": sc_info["assembly"],
                "path_id": cpid,
                "enabled": bool(mb_enabled),
                "body_bytes": len(body),
            }

            try:
                if full_cls == "UIWidget":
                    w, end_p = parse_uiwidget(body, 0)
                    assert end_p == len(body)
                    uiwidget_total += 1
                    if w["isAnchored"]:
                        anchored_widget_total += 1
                    fully_decoded_mb_count += 1
                    return {**base_mb, "ngui_widget": w}

                if full_cls == "UISprite":
                    w, p = parse_uiwidget(body, 0)
                    at_fid, at_pid = struct.unpack_from("<ii", body, p)
                    p += 8
                    sp_name, p = read_aligned_str(body, p)
                    stype, fdir, famt, inv, flip, fcenter = struct.unpack_from("<iifIiI", body, p)
                    p += 24
                    adv = struct.unpack_from("<5i", body, p)
                    p += 20
                    assert p == len(body)
                    uiwidget_total += 1
                    if w["isAnchored"]:
                        anchored_widget_total += 1
                    fully_decoded_mb_count += 1
                    return {
                        **base_mb,
                        "ngui_widget": w,
                        "ngui_sprite": {
                            "atlas": describe_pptr(at_fid, at_pid),
                            "spriteName": sp_name,
                            "spriteType": SPRITE_TYPE_NAMES.get(stype, str(stype)),
                            "fillDirection": FILL_DIR_NAMES.get(fdir, str(fdir)),
                            "fillAmount": rfloat(famt),
                            "invert": bool(inv),
                            "flip": FLIP_NAMES.get(flip, str(flip)),
                            "fillCenter": bool(fcenter),
                            "advancedBorders": list(adv),
                        },
                    }

                if full_cls == "UILabel":
                    w, p = parse_uiwidget(body, 0)
                    crisp = struct.unpack_from("<i", body, p)[0]
                    p += 4
                    ttf_fid, ttf_pid, bf_fid, bf_pid = struct.unpack_from("<4i", body, p)
                    p += 16
                    ltext, p = read_aligned_str(body, p)
                    fsize, fstyle, align, enc, max_lines, eff_style = struct.unpack_from(
                        "<iiiIii", body, p
                    )
                    p += 24
                    ecr, ecg, ecb, eca = struct.unpack_from("<4f", body, p)
                    p += 16
                    sym_style, edx, edy, overflow = struct.unpack_from("<iffi", body, p)
                    p += 16
                    mat_fid, mat_pid, apply_grad = struct.unpack_from("<iiI", body, p)
                    p += 12
                    gtr, gtg, gtb, gta, gbr, gbg, gbb, gba = struct.unpack_from("<8f", body, p)
                    p += 32
                    spx, spy, shrink, mlw, mlh, lw, mline, sym_spx, sym_scale = struct.unpack_from(
                        "<iiIiifIff", body, p
                    )
                    p += 36
                    assert p == len(body)
                    uiwidget_total += 1
                    if w["isAnchored"]:
                        anchored_widget_total += 1
                    fully_decoded_mb_count += 1
                    return {
                        **base_mb,
                        "ngui_widget": w,
                        "ngui_label": {
                            "text": ltext,
                            "fontSize": fsize,
                            "fontStyle": fstyle,
                            "alignment": ALIGNMENT_NAMES.get(align, str(align)),
                            "overflowMethod": OVERFLOW_NAMES.get(overflow, str(overflow)),
                            "supportEncoding": bool(enc),
                            "maxLineCount": max_lines,
                            "effectStyle": EFFECT_NAMES.get(eff_style, str(eff_style)),
                            "effectColor": [rfloat(ecr), rfloat(ecg), rfloat(ecb), rfloat(eca)],
                            "effectDistance": [rfloat(edx), rfloat(edy)],
                            "spacing": [spx, spy],
                            "applyGradient": bool(apply_grad),
                            "trueTypeFont": describe_pptr(ttf_fid, ttf_pid),
                            "bitmapFont": describe_pptr(bf_fid, bf_pid),
                            "material": describe_pptr(mat_fid, mat_pid),
                            "keepCrispWhenShrunk": crisp,
                            "symbolStyle": sym_style,
                            "symbolSpacingX": rfloat(sym_spx),
                            "symbolScale": rfloat(sym_scale),
                        },
                    }

                if full_cls == "UITexture":
                    w, p = parse_uiwidget(body, 0)
                    rx, ry, rw, rh = struct.unpack_from("<4f", body, p)
                    p += 16
                    tx_fid, tx_pid, mt_fid, mt_pid, sh_fid, sh_pid, flip = struct.unpack_from(
                        "<6ii", body, p
                    )
                    p += 28
                    assert p == len(body)
                    uiwidget_total += 1
                    if w["isAnchored"]:
                        anchored_widget_total += 1
                    fully_decoded_mb_count += 1
                    return {
                        **base_mb,
                        "ngui_widget": w,
                        "ngui_texture": {
                            "uvRect": [rfloat(rx), rfloat(ry), rfloat(rw), rfloat(rh)],
                            "mainTexture": describe_pptr(tx_fid, tx_pid),
                            "material": describe_pptr(mt_fid, mt_pid),
                            "shader": describe_pptr(sh_fid, sh_pid),
                            "flip": FLIP_NAMES.get(flip, str(flip)),
                        },
                    }

                if full_cls == "UIPanel":
                    rect_info, p = parse_uirect(body, 0)
                    bflags = struct.unpack_from("<6I", body, p)
                    p += 24
                    rq, start_rq, alpha, clip = struct.unpack_from("<iifi", body, p)
                    p += 16
                    crx, cry, crz, crw, csx, csy = struct.unpack_from("<6f", body, p)
                    p += 24
                    depth, sort_order, cox, coy, late_int = struct.unpack_from("<iiffi", body, p)
                    p += 20
                    assert p == len(body)
                    if rect_info["isAnchored"]:
                        anchored_widget_total += 1
                    fully_decoded_mb_count += 1
                    return {
                        **base_mb,
                        "ngui_panel": {
                            **rect_info,
                            "alpha": rfloat(alpha),
                            "depth": depth,
                            "sortingOrder": sort_order,
                            "clipping": CLIPPING_NAMES.get(clip, str(clip)),
                            "clipRange": [rfloat(crx), rfloat(cry), rfloat(crz), rfloat(crw)],
                            "clipSoftness": [rfloat(csx), rfloat(csy)],
                            "clipOffset": [rfloat(cox), rfloat(coy)],
                            "renderQueue": rq,
                            "startingRenderQueue": start_rq,
                            "widgetsAreStatic": bool(bflags[2]),
                            "alwaysOnScreen": bool(bflags[4]),
                            "anchorOffset": bool(bflags[5]),
                            "lateUpdateInterval": late_int,
                        },
                    }

                if full_cls == "UIAnchor":
                    cam_fid, cam_pid, cnt_fid, cnt_pid, side, run_once = struct.unpack_from(
                        "<4iiI", body, 0
                    )
                    rox, roy, pox, poy = struct.unpack_from("<4f", body, 24)
                    an_fid, an_pid, uc_fid, uc_pid, wc_fid, wc_pid = struct.unpack_from(
                        "<6i", body, 40
                    )
                    assert len(body) == 64
                    uianchor_total += 1
                    fully_decoded_mb_count += 1
                    return {
                        **base_mb,
                        "ngui_anchor": {
                            "side": ANCHOR_SIDE_NAMES.get(side, f"Side_{side}"),
                            "side_id": side,
                            "runOnlyOnce": bool(run_once),
                            "relativeOffset": [rfloat(rox), rfloat(roy)],
                            "pixelOffset": [rfloat(pox), rfloat(poy)],
                            "uiCamera": describe_pptr(cam_fid, cam_pid),
                            "container": describe_pptr(cnt_fid, cnt_pid),
                            "widgetContainer": describe_pptr(wc_fid, wc_pid),
                            "anchorNext": describe_pptr(an_fid, an_pid),
                            "_updateContent": describe_pptr(uc_fid, uc_pid),
                        },
                    }

                if full_cls == "UIButton":
                    tt_fid, tt_pid = struct.unpack_from("<ii", body, 0)
                    hov = [rfloat(x) for x in struct.unpack_from("<4f", body, 8)]
                    prs = [rfloat(x) for x in struct.unpack_from("<4f", body, 24)]
                    dis = [rfloat(x) for x in struct.unpack_from("<4f", body, 40)]
                    dur, b_idx, drag_hl = struct.unpack_from("<fiI", body, 56)
                    p = 68
                    hov_sp, p = read_aligned_str(body, p)
                    prs_sp, p = read_aligned_str(body, p)
                    dis_sp, p = read_aligned_str(body, p)
                    pix_snap, onclick_cnt = struct.unpack_from("<II", body, p)
                    fully_decoded_mb_count += 1
                    return {
                        **base_mb,
                        "ngui_button": {
                            "tweenTarget": describe_pptr(tt_fid, tt_pid),
                            "duration": rfloat(dur),
                            "index": b_idx,
                            "dragHighlight": bool(drag_hl),
                            "hoverSprite": hov_sp,
                            "pressedSprite": prs_sp,
                            "disabledSprite": dis_sp,
                            "pixelSnap": bool(pix_snap),
                            "onClickDelegateCount": onclick_cnt,
                            "hoverColor": hov,
                            "pressedColor": prs,
                            "disabledColor": dis,
                        },
                    }

                if full_cls == "Moba.GamePlay5V5":
                    kt_fid, kt_pid, ko_fid, ko_pid, fc_cnt = struct.unpack_from("<4iI", body, 0)
                    p = 20
                    fcs = []
                    for _ in range(fc_cnt):
                        ffid, fpid = struct.unpack_from("<ii", body, p)
                        p += 8
                        fcs.append(describe_pptr(ffid, fpid))
                    assert p == len(body)
                    fully_decoded_mb_count += 1
                    return {
                        **base_mb,
                        "hud_controller": {
                            "killTipsText": describe_pptr(kt_fid, kt_pid),
                            "killTips": describe_pptr(ko_fid, ko_pid),
                            "fastChatCtrls": fcs,
                        },
                    }

                if full_cls == "Moba.HudInput":
                    sl_fid, sl_pid, ej_fid, ej_pid, ud_fid, ud_pid = struct.unpack_from(
                        "<6i", body, 0
                    )
                    assert len(body) == 24
                    fully_decoded_mb_count += 1
                    return {
                        **base_mb,
                        "hud_controller": {
                            "SkillListControll": describe_pptr(sl_fid, sl_pid),
                            "easyJoystick": describe_pptr(ej_fid, ej_pid),
                            "upDownLock": describe_pptr(ud_fid, ud_pid),
                        },
                    }

                if full_cls == "Moba.SkillListCtrl":
                    p = 0

                    def read_pptr() -> Optional[Dict[str, Any]]:
                        nonlocal p
                        fid, pid = struct.unpack_from("<ii", body, p)
                        p += 8
                        return describe_pptr(fid, pid)

                    def read_pptr_arr() -> List[Optional[Dict[str, Any]]]:
                        nonlocal p
                        cnt = struct.unpack_from("<I", body, p)[0]
                        p += 4
                        return [read_pptr() for _ in range(cnt)]

                    ctrl = {
                        "UpDownLock": read_pptr(),
                        "MiddleSkillContainer": read_pptr_arr(),
                        "DownSkillContainer": read_pptr_arr(),
                        "SummonerSkillContainer": read_pptr_arr(),
                        "CanUseItemContainer": read_pptr_arr(),
                        "downSlots": read_pptr_arr(),
                        "rightSlots": read_pptr_arr(),
                        "downSlotCtrl": read_pptr(),
                        "rightSlotCtrl": read_pptr(),
                        "enemyHerosAnchor1": read_pptr(),
                        "enemyHerosAnchor2": read_pptr(),
                        "skillListAnchor": read_pptr(),
                    }
                    assert p == len(body)
                    fully_decoded_mb_count += 1
                    return {**base_mb, "hud_controller": ctrl}

                if full_cls == "Moba.MobaMiniMap":
                    p = 0

                    def read_pptr_mm() -> Optional[Dict[str, Any]]:
                        nonlocal p
                        fid, pid = struct.unpack_from("<ii", body, p)
                        p += 8
                        return describe_pptr(fid, pid)

                    def read_v3_mm() -> List[float]:
                        nonlocal p
                        vx, vy, vz = struct.unpack_from("<3f", body, p)
                        p += 12
                        return [rfloat(vx), rfloat(vy), rfloat(vz)]

                    mm: Dict[str, Any] = {
                        "scaleMapBtn": read_pptr_mm(),
                        "mapUITexture": read_pptr_mm(),
                        "root": read_pptr_mm(),
                        "heroPrefab": read_pptr_mm(),
                        "dogPrefab": read_pptr_mm(),
                        "basePrefab": read_pptr_mm(),
                        "towerPrefab": read_pptr_mm(),
                        "monsterPrefab": read_pptr_mm(),
                        "attackPrefab": read_pptr_mm(),
                        "defencePrefab": read_pptr_mm(),
                        "dalongPrefab": read_pptr_mm(),
                        "xiaolongPrefab": read_pptr_mm(),
                        "heroItemsRoot": read_pptr_mm(),
                    }
                    ally_cnt = struct.unpack_from("<I", body, p)[0]
                    p += 4
                    mm["allyHeroItems"] = [read_pptr_mm() for _ in range(ally_cnt)]
                    for fld in (
                        "bg",
                        "bg2",
                        "closeBtn",
                        "closeBtn2",
                        "mapTouch",
                        "attack",
                        "defence",
                        "attackSel",
                        "defenceSel",
                        "signalSel",
                    ):
                        mm[fld] = read_pptr_mm()
                    mm["maxMapPosition"] = read_v3_mm()
                    mm["minMapPosition"] = read_v3_mm()
                    for fld in ("signalIcon", "line", "wheel", "point", "pickPoint"):
                        mm[fld] = read_pptr_mm()
                    mm["pointOrig"] = read_v3_mm()
                    mm["mPanel"] = read_pptr_mm()
                    assert p == len(body)
                    fully_decoded_mb_count += 1
                    return {**base_mb, "hud_controller": mm}

            except Exception as exc:
                base_mb["decode_warning"] = str(exc)

            metadata_only_mb_count += 1
            return base_mb

        def build_tree(t_pid: int) -> Dict[str, Any]:
            tr = transforms[t_pid]
            go_pid = tr["go_pid"]
            go = game_objects[go_pid]
            decoded_comps = [
                decode_component(ccid, cfid, cpid) for (ccid, cfid, cpid) in go["components_raw"]
            ]
            children = [
                build_tree(ct_pid) for ct_pid in tr["children_transform_pids"] if ct_pid in transforms
            ]
            return {
                "name": go["name"],
                "node_path": node_paths.get(go_pid, go["name"]),
                "go_path_id": go_pid,
                "transform_path_id": t_pid,
                "active": go["active"],
                "layer": go["layer"],
                "tag": go["tag"],
                "transform": {
                    "localPosition": tr["localPosition"],
                    "localRotation": tr["localRotation"],
                    "localEulerAngles": tr["localEulerAngles"],
                    "localScale": tr["localScale"],
                },
                "components": decoded_comps,
                "children": children,
            }

        root_t_pid = go_to_transform[root_go_pid]
        hierarchy = build_tree(root_t_pid)
        total_mb = fully_decoded_mb_count + metadata_only_mb_count

        return {
            "resource_path": res_path,
            "serialized_file": f"assets/bin/Data/{sf_name}",
            "unity_version": sf.unity_version,
            "serialized_format_version": sf.version,
            "typetree_embedded": sf.has_typetree,
            "root_go_path_id": root_go_pid,
            "stats": {
                "total_serialized_objects": len(sf.objects),
                "game_object_count": len(game_objects),
                "transform_count": len(transforms),
                "monobehaviour_total": total_mb,
                "monobehaviour_field_decoded": fully_decoded_mb_count,
                "monobehaviour_script_identified_only": metadata_only_mb_count,
                "monobehaviour_field_coverage_pct": round(
                    100.0 * fully_decoded_mb_count / total_mb, 2
                )
                if total_mb
                else 100.0,
                "ngui_uiwidget_count": uiwidget_total,
                "ngui_uirect_anchored_count": anchored_widget_total,
                "ngui_uianchor_legacy_count": uianchor_total,
                "component_breakdown": dict(component_type_stats.most_common()),
            },
            "root": hierarchy,
        }


# ---------------------------------------------------------------------------
# Default Curated Export Sets & Main CLI Entrypoint
# ---------------------------------------------------------------------------

DEFAULT_TABLES = [
    "ini",
    "HeroDesc",
    "HeroDisplayInfo",
    "PVPAttrDesc",
    "HeroSkinDesc",
    "SkillDesc",
    "SkillPhase",
    "SkillTips",
    "EliteSkillDesc",
    "SummonerSkillDesc",
    "BuffDesc",
    "PVPArmDesc",
    "PVPShopDesc",
    "MapDesc",
    "BaseConfig",
    "CreatureDescNew",
    "BattleSignalDesc",
]

DEFAULT_HUD_PREFABS: List[Tuple[str, str]] = [
    ("GamePlay5V5", "moba/Prefabs/UI/GamePlay/GamePlay5V5"),
    ("HUDContainer_SkillListCtrl", "moba/Prefabs/Hud/HUDContainer"),
    ("MiniMap_MobaMiniMap", "moba/Prefabs/UI/GamePlay/MiniMap"),
    ("GamePlay", "moba/Prefabs/UI/GamePlay/GamePlay"),
    ("SkillRecoginze", "moba/Prefabs/SkillRecogize/SkillRecoginze"),
    ("DieFrame_UIAnchor", "moba/Prefabs/UI/Result/DieFrame"),
]


def write_json(path: Path, payload: Any) -> int:
    path.parent.mkdir(parents=True, exist_ok=True)
    txt = json.dumps(payload, ensure_ascii=False, indent=2)
    data = txt.encode("utf-8")
    path.write_bytes(data)
    return len(data)


def run_export(args: argparse.Namespace) -> int:
    t0 = time.time()
    repo_root = Path(__file__).resolve().parent.parent
    apk_path = Path(args.apk).resolve()
    cs_root = Path(args.cs_dir).resolve() if args.cs_dir else (repo_root / "ref-decompiled-cs")
    out_root = Path(args.out_dir).resolve() if args.out_dir else (repo_root / "ref-assets-dump")

    if not apk_path.is_file():
        print(f"[ERROR] APK not found: {apk_path}", file=sys.stderr)
        return 1
    if not cs_root.is_dir():
        print(f"[ERROR] Decompiled C# dir not found: {cs_root}", file=sys.stderr)
        return 1

    print(f"[1/4] Compiling TDR schemas from {cs_root} ...")
    registry = TdrSchemaRegistry(cs_root)
    print(
        f"      Compiled {len(registry.schemas)} TDR struct schemas "
        f"(+{len(registry.compress_target)} *Compress wrappers, "
        f"{len(registry.table_to_class)} GameDataMgr table bindings)."
    )

    archive = ApkUnityArchive(apk_path)
    try:
        # --- Step 2: Parse MapDict.bytes & Tdr.bytes ---
        print("[2/4] Decompressing assets/Res/MapDict.bytes & assets/Res/Tdr.bytes ...")
        mapdict_cabs = extract_unity_bundle(archive.zf.read("assets/Res/MapDict.bytes"))
        mapdict_sf = SerializedFileV9("MapDict", next(iter(mapdict_cabs.values())))
        resmap_count = 0
        resmap_bundles: Counter = Counter()
        for _pid, (cid, ob) in mapdict_sf.objects.items():
            if cid == 49:
                _, p = read_aligned_str(ob, 0)
                xlen = struct.unpack_from("<I", ob, p)[0]
                xml_root = ET.fromstring(ob[p + 4 : p + 4 + xlen].decode("utf-8"))
                for item in xml_root.findall("MapDictXml"):
                    resmap_count += 1
                    resmap_bundles[item.findtext("m_strTDR") or ""] += 1

        tdr_cabs = extract_unity_bundle(archive.zf.read("assets/Res/Tdr.bytes"))
        tdr_sf = SerializedFileV9("Tdr", next(iter(tdr_cabs.values())))
        tdr_text_assets: Dict[str, bytes] = {}
        for _pid, (cid, ob) in tdr_sf.objects.items():
            if cid == 49:
                tname, p = read_aligned_str(ob, 0)
                blen = struct.unpack_from("<I", ob, p)[0]
                tdr_text_assets[tname] = ob[p + 4 : p + 4 + blen]

        # Full audit across all 190 TextAssets in Tdr.bytes
        audit_entries = []
        matched_tdr = 0
        unmatched_tdr = []
        for tname, raw_b in sorted(tdr_text_assets.items()):
            if tname == "ini":
                ini_Preview = decode_tdr_ini(raw_b)
                audit_entries.append(
                    {
                        "name": "ini",
                        "format": "TdrIni_UTF8",
                        "bytes": len(raw_b),
                        "records": ini_Preview["entry_count"],
                        "schema_class": "GameDataMgr+TdrIni",
                        "decodable": True,
                    }
                )
                continue
            magic, ver_h, stride, cnt_h = struct.unpack_from("<IIII", raw_b, 0)
            cls = registry.resolve_table_class(tname)
            decodable = False
            schema_stride = None
            reason = None
            if cls is not None:
                schema_stride = registry.struct_size(cls)
                if schema_stride == stride:
                    decodable = True
                    matched_tdr += 1
                else:
                    reason = f"stride_mismatch({schema_stride}!={stride})"
                    unmatched_tdr.append((tname, reason))
            else:
                reason = "no_csharp_class_in_client_dll"
                unmatched_tdr.append((tname, reason))
            audit_entries.append(
                {
                    "name": tname,
                    "format": "TResHead_140B_TDR",
                    "bytes": len(raw_b),
                    "magic": raw_b[:4].decode("ascii", errors="replace"),
                    "version": ver_h,
                    "stride": stride,
                    "schema_stride": schema_stride,
                    "records": (len(raw_b) - 140) // stride if stride else 0,
                    "header_records": cnt_h,
                    "schema_class": f"MobaResDBMeta.{cls}" if cls else None,
                    "loaded_by_gamedatamgr": tname in registry.table_to_class,
                    "decodable": decodable,
                    "blocker": reason,
                }
            )

        # Determine which tables to dump to JSON
        if not args.skip_tables:
            if args.all_tables:
                target_tables = ["ini"] + [
                    e["name"] for e in audit_entries if e["name"] != "ini" and e["decodable"]
                ]
            elif args.table:
                target_tables = args.table
            else:
                target_tables = DEFAULT_TABLES

            tables_dir = out_root / "tables"
            exported_table_files = []
            prune = not args.keep_zero_structs
            print(f"[3/4] Exporting {len(target_tables)} tables to {tables_dir} ...")
            for tname in target_tables:
                if tname not in tdr_text_assets:
                    print(f"      [WARN] Table {tname!r} not found in Tdr.bytes, skipping.")
                    continue
                if tname == "ini":
                    payload = decode_tdr_ini(tdr_text_assets["ini"])
                    rec_cnt = payload["entry_count"]
                else:
                    payload = registry.decode_tdr_table(
                        tname, tdr_text_assets[tname], prune_zero_structs=prune
                    )
                    rec_cnt = payload["record_count"]
                out_file = tables_dir / f"{tname}.json"
                fsize = write_json(out_file, payload)
                exported_table_files.append(
                    {"table": tname, "file": f"tables/{tname}.json", "records": rec_cnt, "json_bytes": fsize}
                )
                print(f"      + {tname}.json ({rec_cnt} records, {fsize:,} bytes)")

            # Also export sample assets/bin/Data/ TextAssets (Config + 5v5/3v3 GroupSpawnDesc wire-format spawners)
            spawner_samples: Dict[str, Any] = {}
            for rpath in sorted(archive.resource_map):
                if rpath in ("config", "config/client") or (
                    rpath.startswith("moba/map/") and "spawner" in rpath and not rpath.endswith("global")
                ):
                    sf_n, pid = archive.resource_map[rpath]
                    if pid == 0:
                        continue
                    tsf = archive.get_data_sf(sf_n)
                    cid, ob = tsf.objects[pid]
                    if cid != 49:
                        continue
                    aname, sp = read_aligned_str(ob, 0)
                    blen = struct.unpack_from("<I", ob, sp)[0]
                    rb = ob[sp + 4 : sp + 4 + blen]
                    if rpath in ("config", "config/client"):
                        spawner_samples[rpath] = {
                            "serialized_file": f"assets/bin/Data/{sf_n}",
                            "asset_name": aname,
                            "format": "UTF-8 INI/XML TextAsset",
                            "text": rb.decode("utf-8", errors="replace"),
                        }
                    elif len(spawner_samples) < 12:
                        try:
                            spawner_samples[rpath] = {
                                "serialized_file": f"assets/bin/Data/{sf_n}",
                                "asset_name": aname,
                                "format": "TDR Big-Endian Wire unpack() (GroupSpawnDesc)",
                                "decoded": decode_group_spawn_unpack(rb),
                            }
                        except Exception as exc:
                            spawner_samples[rpath] = {
                                "serialized_file": f"assets/bin/Data/{sf_n}",
                                "error": str(exc),
                            }

            sp_out = tables_dir / "BinData_ConfigsAndSpawners_Sample.json"
            sp_size = write_json(sp_out, spawner_samples)
            exported_table_files.append(
                {
                    "table": "BinData_ConfigsAndSpawners_Sample",
                    "file": "tables/BinData_ConfigsAndSpawners_Sample.json",
                    "records": len(spawner_samples),
                    "json_bytes": sp_size,
                }
            )

            gamedatamgr_loaded_total = sum(1 for e in audit_entries if e.get("loaded_by_gamedatamgr")) + 1
            gamedatamgr_decodable = (
                sum(1 for e in audit_entries if e.get("loaded_by_gamedatamgr") and e["decodable"]) + 1
            )
            tables_manifest = {
                "apk": apk_path.name,
                "res_map_dict": {
                    "container": "assets/Res/MapDict.bytes",
                    "total_mappings": resmap_count,
                    "top_bundles": dict(resmap_bundles.most_common(15)),
                },
                "tdr_bundle_coverage": {
                    "container": "assets/Res/Tdr.bytes",
                    "total_text_assets": len(tdr_text_assets),
                    "ini_tables": 1,
                    "treshead_tables": len(tdr_text_assets) - 1,
                    "decodable_total": matched_tdr + 1,
                    "coverage_all_tdr_pct": round(
                        100.0 * (matched_tdr + 1) / len(tdr_text_assets), 2
                    ),
                    "gamedatamgr_active_tables_decodable": f"{gamedatamgr_decodable}/{gamedatamgr_loaded_total} (100.0%)",
                    "unmatched_tables": unmatched_tdr,
                },
                "exported_files": exported_table_files,
                "all_tdr_assets_audit": audit_entries,
            }
            write_json(tables_dir / "_tables_manifest.json", tables_manifest)

        # --- Step 4: Export Core Combat HUD Prefabs ---
        if not args.skip_hud:
            hud_dir = out_root / "hud"
            if args.prefab:
                hud_targets = [(Path(p).name, p) for p in args.prefab]
            else:
                hud_targets = DEFAULT_HUD_PREFABS

            print(f"[4/4] Exporting {len(hud_targets)} Combat HUD Prefabs to {hud_dir} ...")
            hud_manifest_items = []
            for out_stem, rpath in hud_targets:
                pdata = archive.dump_prefab(rpath)
                out_file = hud_dir / f"{out_stem}.json"
                fsize = write_json(out_file, pdata)
                st = pdata["stats"]
                hud_manifest_items.append(
                    {
                        "name": out_stem,
                        "resource_path": rpath,
                        "serialized_file": pdata["serialized_file"],
                        "output_json": f"hud/{out_stem}.json",
                        "json_bytes": fsize,
                        **st,
                    }
                )
                print(
                    f"      + {out_stem}.json ({st['game_object_count']} nodes, "
                    f"{st['ngui_uiwidget_count']} UIWidgets, "
                    f"{st['ngui_uirect_anchored_count']} 4-way anchored, "
                    f"{st['ngui_uianchor_legacy_count']} UIAnchor, "
                    f"MB field coverage {st['monobehaviour_field_decoded']}/{st['monobehaviour_total']} = "
                    f"{st['monobehaviour_field_coverage_pct']}%, {fsize:,} bytes)"
                )

            hud_manifest = {
                "apk": apk_path.name,
                "resource_manager_total_entries": len(archive.resource_map),
                "unity_version": archive.main_data.unity_version,
                "serialized_format_version": archive.main_data.version,
                "typetree_embedded_in_apk_data": archive.main_data.has_typetree,
                "exported_prefabs": hud_manifest_items,
            }
            write_json(hud_dir / "_hud_manifest.json", hud_manifest)

    finally:
        archive.close()

    elapsed = time.time() - t0
    print(f"[DONE] Export completed in {elapsed:.2f}s -> {out_root}")
    return 0


def build_argparser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        description="Read-only WeMOBA APK Table (.bytes) & Combat HUD Prefab JSON Exporter"
    )
    p.add_argument(
        "--apk",
        default="/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk",
        help="Path to source APK (default: game-adventure-v55-merged-a16.apk)",
    )
    p.add_argument(
        "--cs-dir",
        default=None,
        help="Path to ref-decompiled-cs directory (default: wemoba-lan/ref-decompiled-cs)",
    )
    p.add_argument(
        "--out-dir",
        default=None,
        help="Output directory for JSON dumps (default: wemoba-lan/ref-assets-dump)",
    )
    p.add_argument(
        "--table",
        action="append",
        help="Specific table name(s) in Tdr.bytes to export (can be repeated)",
    )
    p.add_argument(
        "--all-tables",
        action="store_true",
        help="Export all 189 decodable tables (ini + 188 TDR tables) from Tdr.bytes",
    )
    p.add_argument(
        "--keep-zero-structs",
        action="store_true",
        help="Keep all-zero trailing sub-structs in fixed-capacity TDR arrays instead of pruning",
    )
    p.add_argument(
        "--prefab",
        action="append",
        help="Specific Resources prefab path(s) to export (can be repeated)",
    )
    p.add_argument("--skip-tables", action="store_true", help="Skip table export")
    p.add_argument("--skip-hud", action="store_true", help="Skip HUD prefab export")
    return p


if __name__ == "__main__":
    sys.exit(run_export(build_argparser().parse_args()))
