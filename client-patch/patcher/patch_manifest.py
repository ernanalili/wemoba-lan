#!/usr/bin/env python3
"""
Lossless UTF-16LE binary AndroidManifest.xml (AXML) patcher for WeMOBA (zero external deps).

Patches applied:
  1. targetSdkVersion: 24 -> 28 (avoids Android 15/16/17 low-targetSdk install block while avoiding
     Android 12+/14+ PendingIntent/RECEIVER_EXPORTED crashes).
  2. Adds explicit android:exported to every component with <intent-filter> missing it:
     - Activity with MAIN/LAUNCHER or VIEW scheme -> exported="true"
     - Receiver without explicit exported -> exported="false"
  3. Adds <application> attributes (and strips any overriding android:networkSecurityConfig):
     - android:isGame="true", android:appCategory="game"
     - android:largeHeap="true", android:hardwareAccelerated="true"
     - android:resizeableActivity="true"    (0x010104f6)
     - android:usesCleartextTraffic="true"  (0x010104ec)
     - android:extractNativeLibs="true"     (0x01010506)
  4. Hardens UnityPlayerNativeActivity against split-screen / floating-window / foldable / dark-mode
     Activity recreation disconnects on Android 9-17:
     - android:configChanges |= 0x40005fff (includes density 0x1000 & colorMode 0x4000)
     - android:launchMode = "singleTask" (2)
  5. Appends full-brand fullscreen / notch <meta-data> children to <application>:
     - <meta-data android:name="android.max_aspect" android:value="3.0" /> (float 0x04)
     - <meta-data android:name="android.notch_support" android:value="true" /> (bool 0x12)
     - <meta-data android:name="notch.config" android:value="portrait|landscape" /> (string 0x03)
  6. Properly maintains StringPool (4-byte aligned, UTF-16LE), ResourceMap, string index remapping,
     ascending ResourceID attribute ordering inside every START_ELEMENT, and total RES_XML_TYPE size.
  7. Built-in independent read-back verification (and standalone `--verify` mode).
"""

import struct
import sys
from typing import Dict, List, Optional, Tuple

RES_XML_TYPE = 0x0003
RES_STRING_POOL_TYPE = 0x0001
RES_XML_START_NAMESPACE_TYPE = 0x0100
RES_XML_END_NAMESPACE_TYPE = 0x0101
RES_XML_START_ELEMENT_TYPE = 0x0102
RES_XML_END_ELEMENT_TYPE = 0x0103
RES_XML_CDATA_TYPE = 0x0104
RES_XML_RESOURCE_MAP_TYPE = 0x0180

TYPE_STRING = 0x03
TYPE_FLOAT = 0x04
TYPE_INT_DEC = 0x10
TYPE_INT_HEX = 0x11
TYPE_INT_BOOLEAN = 0x12

NO_INDEX = 0xFFFFFFFF

ANDROID_NS_URI = "http://schemas.android.com/apk/res/android"
TARGET_SDK_NEW = 28

APACHE_HTTP_LEGACY_LIB = "org.apache.http.legacy"
INTERNET_PERM = "android.permission.INTERNET"
FOREGROUND_SERVICE_PERM = "android.permission.FOREGROUND_SERVICE"

UNITY_MAIN_ACTIVITY = "com.tencent.tmgp.gods.UnityPlayerNativeActivity"
RID_ENABLED = 0x0101000E
RID_LAUNCH_MODE = 0x0101001D
RID_CONFIG_CHANGES = 0x0101001F
RID_NETWORK_SECURITY_CONFIG = 0x01010527
LAUNCH_MODE_SINGLE_TASK = 2
UNITY_CONFIG_CHANGES_MASK = 0x40005FFF
CONFIG_DENSITY_BIT = 0x1000

DISABLED_SERVICES = frozenset({
    "com.tencent.android.tpush.service.XGPushService",
    "com.tencent.android.tpush.rpc.XGRemoteService",
})

NEW_ATTR_SPECS: List[Tuple[str, int, int, int]] = [
    ("hardwareAccelerated", 0x010102D3, TYPE_INT_BOOLEAN, 0xFFFFFFFF),
    ("largeHeap", 0x0101035A, TYPE_INT_BOOLEAN, 0xFFFFFFFF),
    ("isGame", 0x010103F4, TYPE_INT_BOOLEAN, 0xFFFFFFFF),
    ("usesCleartextTraffic", 0x010104EC, TYPE_INT_BOOLEAN, 0xFFFFFFFF),
    ("resizeableActivity", 0x010104F6, TYPE_INT_BOOLEAN, 0xFFFFFFFF),
    ("extractNativeLibs", 0x01010506, TYPE_INT_BOOLEAN, 0xFFFFFFFF),
    ("appCategory", 0x01010545, TYPE_INT_DEC, 0),  # CATEGORY_GAME
]

REQUIRED_ACTIVITY_ATTR_RIDS: List[Tuple[str, int]] = [
    ("enabled", RID_ENABLED),
    ("launchMode", RID_LAUNCH_MODE),
    ("configChanges", RID_CONFIG_CHANGES),
]

META_DATA_SPECS: List[Tuple[str, int, object]] = [
    ("android.max_aspect", TYPE_FLOAT, 3.0),
    ("android.notch_support", TYPE_INT_BOOLEAN, True),
    ("notch.config", TYPE_STRING, "portrait|landscape"),
]

EXPORTED_OVERRIDES: Dict[str, bool] = {
    "com.tencent.tmgp.gods.UnityPlayerNativeActivity": True,
    "com.tencent.tauth.AuthActivity": True,
    "com.tencent.android.tpush.XGPushReceiver": False,
    "com.tencent.msdk.dns.HttpDnsCache$ConnectivityChangeReceiver": False,
}


def encode_utf16_str(s: str) -> bytes:
    raw = s.encode("utf-16le")
    char_len = len(raw) // 2
    if char_len >= 0x8000:
        hi = 0x8000 | ((char_len >> 16) & 0x7FFF)
        lo = char_len & 0xFFFF
        prefix = struct.pack("<HH", hi, lo)
    else:
        prefix = struct.pack("<H", char_len)
    return prefix + raw + b"\x00\x00"


def decode_utf16_str(buf: bytes, pos: int) -> str:
    u16 = struct.unpack_from("<H", buf, pos)[0]
    if u16 & 0x8000:
        u16_lo = struct.unpack_from("<H", buf, pos + 2)[0]
        char_len = ((u16 & 0x7FFF) << 16) | u16_lo
        start = pos + 4
    else:
        char_len = u16
        start = pos + 2
    return buf[start : start + char_len * 2].decode("utf-16le")


def parse_axml(data: bytes):
    if len(data) < 8:
        raise ValueError("AXML too short")
    rtype, rhdr, rsize = struct.unpack_from("<HHI", data, 0)
    if rtype != RES_XML_TYPE or rhdr != 8 or rsize != len(data):
        raise ValueError(f"Invalid AXML root header: type=0x{rtype:04x} hdr={rhdr} size={rsize} file={len(data)}")

    strings: List[str] = []
    rmap: List[int] = []
    chunks: List[Tuple[int, int, bytearray]] = []
    sp_flags = 0

    off = rhdr
    while off < len(data):
        if off + 8 > len(data):
            raise ValueError(f"Truncated chunk header at {off}")
        ct, chdr, csz = struct.unpack_from("<HHI", data, off)
        if csz < chdr or off + csz > len(data):
            raise ValueError(f"Invalid chunk size at {off}: type=0x{ct:04x} hdr={chdr} sz={csz}")

        if ct == RES_STRING_POOL_TYPE:
            str_cnt, style_cnt, flags, str_start, style_start = struct.unpack_from("<IIIII", data, off + 8)
            if style_cnt != 0:
                raise ValueError(f"Expected style_cnt=0, got {style_cnt}")
            if flags & 0x100:
                raise ValueError("Expected UTF-16LE StringPool, got UTF-8")
            sp_flags = flags
            offsets = struct.unpack_from(f"<{str_cnt}I", data, off + chdr)
            for s_off in offsets:
                pos = off + str_start + s_off
                if pos + 2 > off + csz:
                    raise ValueError(f"String offset out of bounds: {pos}")
                strings.append(decode_utf16_str(data, pos))
        elif ct == RES_XML_RESOURCE_MAP_TYPE:
            cnt = (csz - chdr) // 4
            rmap = list(struct.unpack_from(f"<{cnt}I", data, off + chdr))
        else:
            chunks.append((ct, chdr, bytearray(data[off : off + csz])))
        off += csz

    return strings, sp_flags, rmap, chunks


def build_string_pool(strings: List[str], flags: int = 0) -> bytes:
    # Clear SORTED_FLAG (0x01) because appending new strings invalidates sorted binary search
    flags = flags & ~0x01
    str_cnt = len(strings)
    offsets: List[int] = []
    str_blob = bytearray()
    for s in strings:
        offsets.append(len(str_blob))
        str_blob.extend(encode_utf16_str(s))

    hdr_sz = 28
    str_start = hdr_sz + str_cnt * 4
    total_unaligned = str_start + len(str_blob)
    pad = (4 - (total_unaligned % 4)) % 4
    total_sz = total_unaligned + pad

    out = bytearray()
    out.extend(struct.pack("<HHI", RES_STRING_POOL_TYPE, hdr_sz, total_sz))
    out.extend(struct.pack("<IIIII", str_cnt, 0, flags, str_start, 0))
    if str_cnt > 0:
        out.extend(struct.pack(f"<{str_cnt}I", *offsets))
    out.extend(str_blob)
    if pad:
        out.extend(b"\x00" * pad)
    return bytes(out)


def build_resource_map(rmap: List[int]) -> bytes:
    hdr_sz = 8
    total_sz = hdr_sz + len(rmap) * 4
    out = bytearray()
    out.extend(struct.pack("<HHI", RES_XML_RESOURCE_MAP_TYPE, hdr_sz, total_sz))
    if rmap:
        out.extend(struct.pack(f"<{len(rmap)}I", *rmap))
    return bytes(out)


def remap_idx(idx: int, old_rmap_len: int, insert_count: int) -> int:
    if idx == NO_INDEX:
        return idx
    if idx >= old_rmap_len:
        return idx + insert_count
    return idx


def remap_chunks(chunks: List[Tuple[int, int, bytearray]], old_rmap_len: int, insert_count: int) -> None:
    if insert_count == 0:
        return
    for ct, chdr, buf in chunks:
        # Remap common ResXMLTree_node header comment index at offset +12 (BUG-P2-03 completeness)
        if len(buf) >= 16:
            comment_idx = struct.unpack_from("<I", buf, 12)[0]
            struct.pack_into("<I", buf, 12, remap_idx(comment_idx, old_rmap_len, insert_count))
        if ct in (RES_XML_START_NAMESPACE_TYPE, RES_XML_END_NAMESPACE_TYPE):
            prefix, uri = struct.unpack_from("<II", buf, 16)
            struct.pack_into("<II", buf, 16, remap_idx(prefix, old_rmap_len, insert_count), remap_idx(uri, old_rmap_len, insert_count))
        elif ct == RES_XML_END_ELEMENT_TYPE:
            ns, name = struct.unpack_from("<II", buf, 16)
            struct.pack_into("<II", buf, 16, remap_idx(ns, old_rmap_len, insert_count), remap_idx(name, old_rmap_len, insert_count))
        elif ct == RES_XML_CDATA_TYPE:
            data_idx = struct.unpack_from("<I", buf, 16)[0]
            dtype, dval = struct.unpack_from("<BI", buf, 23)
            struct.pack_into("<I", buf, 16, remap_idx(data_idx, old_rmap_len, insert_count))
            if dtype == TYPE_STRING:
                struct.pack_into("<I", buf, 24, remap_idx(dval, old_rmap_len, insert_count))
        elif ct == RES_XML_START_ELEMENT_TYPE:
            ns, name, attr_start, attr_size, attr_cnt = struct.unpack_from("<IIHHH", buf, 16)
            struct.pack_into("<II", buf, 16, remap_idx(ns, old_rmap_len, insert_count), remap_idx(name, old_rmap_len, insert_count))
            aoff = chdr + attr_start
            for i in range(attr_cnt):
                p = aoff + i * attr_size
                ans, aname, araw, asz, ares0, atype, aval = struct.unpack_from("<IIIHBBI", buf, p)
                ans = remap_idx(ans, old_rmap_len, insert_count)
                aname = remap_idx(aname, old_rmap_len, insert_count)
                araw = remap_idx(araw, old_rmap_len, insert_count)
                if atype == TYPE_STRING:
                    aval = remap_idx(aval, old_rmap_len, insert_count)
                struct.pack_into("<IIIHBBI", buf, p, ans, aname, araw, asz, ares0, atype, aval)


def read_start_element_attrs(buf: bytearray, chdr: int) -> Tuple[int, int, int, List[Tuple[int, int, int, int, int, int, int]]]:
    _, _, attr_start, attr_size, attr_cnt, id_idx, class_idx, style_idx = struct.unpack_from("<IIHHHHHH", buf, 16)
    aoff = chdr + attr_start
    attrs = []
    for i in range(attr_cnt):
        attrs.append(struct.unpack_from("<IIIHBBI", buf, aoff + i * attr_size))
    return id_idx, class_idx, style_idx, attrs


def write_start_element_attrs(
    buf: bytearray,
    chdr: int,
    attrs: List[Tuple[int, int, int, int, int, int, int]],
    rmap: List[int],
    id_idx: int = 0,
    class_idx: int = 0,
    style_idx: int = 0,
) -> bytearray:
    ns, name, attr_start, attr_size, _ = struct.unpack_from("<IIHHH", buf, 16)
    line, comment = struct.unpack_from("<II", buf, 8)

    # Android AssetManager requires ResourceID-backed attributes sorted by ResourceID ascending
    def sort_key(item):
        aname = item[1]
        if 0 <= aname < len(rmap):
            return (0, rmap[aname], aname)
        return (1, aname, 0)

    old_order = list(range(len(attrs)))
    indexed = list(zip(old_order, attrs))
    indexed.sort(key=lambda pair: sort_key(pair[1]))
    sorted_attrs = [pair[1] for pair in indexed]

    def remap_special(one_based: int) -> int:
        if one_based == 0:
            return 0
        target = one_based - 1
        for new_i, (orig_i, _) in enumerate(indexed):
            if orig_i == target:
                return new_i + 1
        return 0

    new_id = remap_special(id_idx)
    new_cls = remap_special(class_idx)
    new_sty = remap_special(style_idx)

    attr_start = 20
    attr_size = 20
    new_size = chdr + attr_start + len(sorted_attrs) * attr_size
    out = bytearray()
    out.extend(struct.pack("<HHI", RES_XML_START_ELEMENT_TYPE, chdr, new_size))
    out.extend(struct.pack("<II", line, comment))
    out.extend(struct.pack("<IIHHHHHH", ns, name, attr_start, attr_size, len(sorted_attrs), new_id, new_cls, new_sty))
    for a in sorted_attrs:
        out.extend(struct.pack("<IIIHBBI", *a))
    return out


def make_meta_data_chunks(
    line_num: int,
    android_ns_idx: int,
    meta_tag_idx: int,
    name_attr_idx: int,
    value_attr_idx: int,
    meta_name_idx: int,
    val_type: int,
    raw_idx: int,
    val_data: int,
    rmap: List[int],
) -> List[Tuple[int, int, bytearray]]:
    attrs = [
        (android_ns_idx, name_attr_idx, meta_name_idx, 8, 0, TYPE_STRING, meta_name_idx),
        (android_ns_idx, value_attr_idx, raw_idx, 8, 0, val_type, val_data),
    ]
    start_buf = bytearray(struct.pack("<HHI", RES_XML_START_ELEMENT_TYPE, 16, 36))
    start_buf.extend(struct.pack("<II", line_num, NO_INDEX))
    start_buf.extend(struct.pack("<IIHHHHHH", NO_INDEX, meta_tag_idx, 20, 20, 0, 0, 0, 0))
    start_buf = write_start_element_attrs(start_buf, 16, attrs, rmap)

    end_buf = bytearray()
    end_buf.extend(struct.pack("<HHI", RES_XML_END_ELEMENT_TYPE, 16, 24))
    end_buf.extend(struct.pack("<II", line_num, NO_INDEX))
    end_buf.extend(struct.pack("<II", NO_INDEX, meta_tag_idx))
    return [
        (RES_XML_START_ELEMENT_TYPE, 16, start_buf),
        (RES_XML_END_ELEMENT_TYPE, 16, end_buf),
    ]


def make_uses_library_chunks(
    line_num: int,
    android_ns_idx: int,
    uses_lib_tag_idx: int,
    name_attr_idx: int,
    required_attr_idx: int,
    lib_name_idx: int,
    required: bool,
    rmap: List[int],
) -> List[Tuple[int, int, bytearray]]:
    attrs = [
        (android_ns_idx, name_attr_idx, lib_name_idx, 8, 0, TYPE_STRING, lib_name_idx),
        (android_ns_idx, required_attr_idx, NO_INDEX, 8, 0, TYPE_INT_BOOLEAN, 0xFFFFFFFF if required else 0),
    ]
    start_buf = bytearray(struct.pack("<HHI", RES_XML_START_ELEMENT_TYPE, 16, 36))
    start_buf.extend(struct.pack("<II", line_num, NO_INDEX))
    start_buf.extend(struct.pack("<IIHHHHHH", NO_INDEX, uses_lib_tag_idx, 20, 20, 0, 0, 0, 0))
    start_buf = write_start_element_attrs(start_buf, 16, attrs, rmap)

    end_buf = bytearray()
    end_buf.extend(struct.pack("<HHI", RES_XML_END_ELEMENT_TYPE, 16, 24))
    end_buf.extend(struct.pack("<II", line_num, NO_INDEX))
    end_buf.extend(struct.pack("<II", NO_INDEX, uses_lib_tag_idx))
    return [
        (RES_XML_START_ELEMENT_TYPE, 16, start_buf),
        (RES_XML_END_ELEMENT_TYPE, 16, end_buf),
    ]


def make_uses_permission_chunks(
    line_num: int,
    android_ns_idx: int,
    uses_perm_tag_idx: int,
    name_attr_idx: int,
    perm_name_idx: int,
    rmap: List[int],
) -> List[Tuple[int, int, bytearray]]:
    attrs = [
        (android_ns_idx, name_attr_idx, perm_name_idx, 8, 0, TYPE_STRING, perm_name_idx),
    ]
    start_buf = bytearray(struct.pack("<HHI", RES_XML_START_ELEMENT_TYPE, 16, 36))
    start_buf.extend(struct.pack("<II", line_num, NO_INDEX))
    start_buf.extend(struct.pack("<IIHHHHHH", NO_INDEX, uses_perm_tag_idx, 20, 20, 0, 0, 0, 0))
    start_buf = write_start_element_attrs(start_buf, 16, attrs, rmap)

    end_buf = bytearray()
    end_buf.extend(struct.pack("<HHI", RES_XML_END_ELEMENT_TYPE, 16, 24))
    end_buf.extend(struct.pack("<II", line_num, NO_INDEX))
    end_buf.extend(struct.pack("<II", NO_INDEX, uses_perm_tag_idx))
    return [
        (RES_XML_START_ELEMENT_TYPE, 16, start_buf),
        (RES_XML_END_ELEMENT_TYPE, 16, end_buf),
    ]


def verify_manifest_bytes(data: bytes, label: str = "output") -> None:
    strings, _, rmap, chunks = parse_axml(data)
    str_count = len(strings)
    rmap_len = len(rmap)

    def chk_str(idx: int, ctx: str) -> str:
        if idx == NO_INDEX:
            return ""
        if not (0 <= idx < str_count):
            raise AssertionError(f"[{label}] Invalid string index {idx} (max {str_count}) at {ctx}")
        return strings[idx]

    target_sdk: Optional[int] = None
    app_attrs: Dict[str, Tuple[int, int, str]] = {}
    app_rids = set()
    app_attr_ids: Dict[str, int] = {}
    unity_act_attrs: Optional[Dict[str, Tuple[int, int, str]]] = None
    meta_entries: Dict[str, Tuple[int, int, str]] = {}
    uses_libs: Dict[str, Optional[int]] = {}
    uses_perms = set()
    components_missing_exported: List[str] = []
    disabled_service_attrs: Dict[str, Dict[str, Tuple[int, int, str]]] = {}

    stack: List[Dict[str, object]] = []

    for ci, (ct, chdr, buf) in enumerate(chunks):
        if ct in (RES_XML_START_NAMESPACE_TYPE, RES_XML_END_NAMESPACE_TYPE):
            prefix, uri = struct.unpack_from("<II", buf, 16)
            chk_str(prefix, f"ns.prefix@{ci}")
            chk_str(uri, f"ns.uri@{ci}")
        elif ct == RES_XML_START_ELEMENT_TYPE:
            ns, name = struct.unpack_from("<II", buf, 16)
            chk_str(ns, f"elem.ns@{ci}")
            ename = chk_str(name, f"elem.name@{ci}")
            _, _, _, attrs = read_start_element_attrs(buf, chdr)

            prev_rid = -1
            saw_non_rid = False
            parsed_attrs: Dict[str, Tuple[int, int, str]] = {}
            elem_rids = set()
            for ans, aname, araw, asz, ares0, atype, aval in attrs:
                if asz != 8 or ares0 != 0:
                    raise AssertionError(f"[{label}] Bad TypedValue header ({asz},{ares0}) on <{ename}>")
                chk_str(ans, f"{ename}.attr.ns@{ci}")
                attr_name = chk_str(aname, f"{ename}.attr.name@{ci}")
                raw_s = chk_str(araw, f"{ename}.attr.raw@{ci}")
                str_s = raw_s
                if atype == TYPE_STRING:
                    val_s = chk_str(aval, f"{ename}.{attr_name}.val@{ci}")
                    if val_s:
                        str_s = val_s
                if 0 <= aname < rmap_len:
                    if saw_non_rid:
                        raise AssertionError(f"[{label}] ResourceID attr '{attr_name}' follows non-ResourceID attr in <{ename}>")
                    rid = rmap[aname]
                    if ename == "application":
                        app_attr_ids[attr_name] = rid
                    if rid <= prev_rid:
                        raise AssertionError(
                            f"[{label}] ResourceID order violation in <{ename}>: 0x{rid:08x} < 0x{prev_rid:08x}"
                        )
                    prev_rid = rid
                    elem_rids.add(rid)
                else:
                    saw_non_rid = True
                parsed_attrs[attr_name] = (atype, aval, str_s)

            node_info = {
                "tag": ename,
                "attrs": parsed_attrs,
                "has_intent_filter": False,
            }
            if ename == "intent-filter" and stack:
                stack[-1]["has_intent_filter"] = True
            stack.append(node_info)

            if ename == "uses-sdk" and "targetSdkVersion" in parsed_attrs:
                target_sdk = parsed_attrs["targetSdkVersion"][1]
            elif ename == "application":
                app_attrs = parsed_attrs
                app_rids = elem_rids
            elif ename == "activity" and parsed_attrs.get("name", (0, 0, ""))[2] == UNITY_MAIN_ACTIVITY:
                unity_act_attrs = parsed_attrs
            elif ename == "service" and parsed_attrs.get("name", (0, 0, ""))[2] in DISABLED_SERVICES:
                disabled_service_attrs[parsed_attrs["name"][2]] = parsed_attrs
            elif ename == "meta-data" and len(stack) >= 2 and stack[-2]["tag"] == "application":
                mname = parsed_attrs.get("name", (0, 0, ""))[2]
                mval = parsed_attrs.get("value", (0, 0, ""))
                meta_entries[mname] = mval
            elif ename == "uses-library" and len(stack) >= 2 and stack[-2]["tag"] == "application":
                lname = parsed_attrs.get("name", (0, 0, ""))[2]
                lreq = parsed_attrs.get("required", (0, 0xFFFFFFFF, ""))[1] if "required" in parsed_attrs else None
                uses_libs[lname] = lreq
            elif ename == "uses-permission" and len(stack) >= 2 and stack[-2]["tag"] == "manifest":
                pname = parsed_attrs.get("name", (0, 0, ""))[2]
                if pname:
                    uses_perms.add(pname)
        elif ct == RES_XML_END_ELEMENT_TYPE:
            ns, name = struct.unpack_from("<II", buf, 16)
            chk_str(ns, f"end.ns@{ci}")
            ename = chk_str(name, f"end.name@{ci}")
            if not stack or stack[-1]["tag"] != ename:
                raise AssertionError(f"[{label}] Mismatched end element </{ename}>")
            node = stack.pop()
            if ename in ("activity", "activity-alias", "service", "receiver") and node["has_intent_filter"]:
                pattrs = node["attrs"]
                if "exported" not in pattrs:
                    cname = pattrs.get("name", (0, 0, "<unknown>"))[2]
                    components_missing_exported.append(f"{ename}:{cname}")

    if stack:
        raise AssertionError(f"[{label}] Unclosed elements: {[n['tag'] for n in stack]}")

    if target_sdk != TARGET_SDK_NEW:
        raise AssertionError(f"[{label}] targetSdkVersion={target_sdk}, expected {TARGET_SDK_NEW}")

    if "networkSecurityConfig" in app_attrs or RID_NETWORK_SECURITY_CONFIG in app_rids:
        raise AssertionError(f"[{label}] <application> must not retain android:networkSecurityConfig")

    for attr_name, rid, expected_type, expected_value in NEW_ATTR_SPECS:
        if app_attr_ids.get(attr_name) != rid:
            raise AssertionError(f"[{label}] <application> missing {attr_name}")
        atype, aval, _ = app_attrs[attr_name]
        if (atype, aval) != (expected_type, expected_value):
            raise AssertionError(f"[{label}] <application> {attr_name} unexpected ({atype}, 0x{aval:x})")

    if unity_act_attrs is None:
        raise AssertionError(f"[{label}] Missing <activity android:name=\"{UNITY_MAIN_ACTIVITY}\">")
    if "configChanges" not in unity_act_attrs:
        raise AssertionError(f"[{label}] {UNITY_MAIN_ACTIVITY} missing android:configChanges")
    unity_cfg = unity_act_attrs["configChanges"][1]
    if (unity_cfg & CONFIG_DENSITY_BIT) == 0 or (unity_cfg & UNITY_CONFIG_CHANGES_MASK) != UNITY_CONFIG_CHANGES_MASK:
        raise AssertionError(
            f"[{label}] {UNITY_MAIN_ACTIVITY} configChanges=0x{unity_cfg:08x} missing required bits 0x{UNITY_CONFIG_CHANGES_MASK:08x}"
        )
    if "launchMode" not in unity_act_attrs or unity_act_attrs["launchMode"][1] != LAUNCH_MODE_SINGLE_TASK:
        raise AssertionError(
            f"[{label}] {UNITY_MAIN_ACTIVITY} launchMode={unity_act_attrs.get('launchMode')}, expected {LAUNCH_MODE_SINGLE_TASK} (singleTask)"
        )

    expected_float_bits = struct.unpack("<I", struct.pack("<f", 3.0))[0]
    if "android.max_aspect" not in meta_entries:
        raise AssertionError(f"[{label}] Missing meta-data android.max_aspect")
    if meta_entries["android.max_aspect"][0] != TYPE_FLOAT or meta_entries["android.max_aspect"][1] != expected_float_bits:
        raise AssertionError(f"[{label}] Bad android.max_aspect: {meta_entries['android.max_aspect']}")

    if "android.notch_support" not in meta_entries:
        raise AssertionError(f"[{label}] Missing meta-data android.notch_support")
    if meta_entries["android.notch_support"][0] != TYPE_INT_BOOLEAN or meta_entries["android.notch_support"][1] != 0xFFFFFFFF:
        raise AssertionError(f"[{label}] Bad android.notch_support: {meta_entries['android.notch_support']}")

    if "notch.config" not in meta_entries:
        raise AssertionError(f"[{label}] Missing meta-data notch.config")
    nc_type, nc_val, nc_raw = meta_entries["notch.config"]
    if nc_type != TYPE_STRING or strings[nc_val] != "portrait|landscape" or nc_raw != "portrait|landscape":
        raise AssertionError(f"[{label}] Bad notch.config: {meta_entries['notch.config']}")

    if APACHE_HTTP_LEGACY_LIB not in uses_libs or uses_libs[APACHE_HTTP_LEGACY_LIB] != 0:
        raise AssertionError(
            f"[{label}] Missing or invalid <uses-library android:name=\"{APACHE_HTTP_LEGACY_LIB}\" android:required=\"false\" />: {uses_libs}"
        )

    if INTERNET_PERM not in uses_perms:
        raise AssertionError(f"[{label}] Missing <uses-permission android:name=\"{INTERNET_PERM}\" />")

    if FOREGROUND_SERVICE_PERM not in uses_perms:
        raise AssertionError(f"[{label}] Missing <uses-permission android:name=\"{FOREGROUND_SERVICE_PERM}\" />")

    if components_missing_exported:
        raise AssertionError(f"[{label}] Components with <intent-filter> missing android:exported: {components_missing_exported}")

    for svc_name, sattrs in disabled_service_attrs.items():
        if "exported" not in sattrs or sattrs["exported"][1] != 0:
            raise AssertionError(f"[{label}] Service {svc_name} must have android:exported=\"false\"")
        if "enabled" not in sattrs or sattrs["enabled"][1] != 0:
            raise AssertionError(f"[{label}] Service {svc_name} must have android:enabled=\"false\"")

    print(
        f"[patch_manifest] VERIFIED {label}: {len(data):,} bytes, "
        f"strings={str_count}, rmap={rmap_len}, targetSdk={target_sdk}, "
        f"isGame/largeHeap/hardwareAccelerated=true, appCategory=game, "
        f"resizeable/cleartext/extractNativeLibs=true, no-networkSecurityConfig=OK, "
        f"unityActivity(configChanges=0x{unity_cfg:08x}, launchMode=singleTask), "
        f"internet/fg-service-perm=OK, apache-http-legacy=OK, "
        f"meta-data(3/3 OK), exported-missing=0, ResourceID-order=OK"
    )


def patch_manifest(in_bytes: bytes) -> bytes:
    strings, sp_flags, rmap, chunks = parse_axml(in_bytes)
    old_rmap_len = len(rmap)

    # 1. Insert any missing ResourceID-backed android: attribute names right at index old_rmap_len
    existing_rmap_set = set(rmap)
    to_insert: List[Tuple[str, int]] = []
    for attr_name, rid, _, _ in NEW_ATTR_SPECS:
        if rid not in existing_rmap_set:
            to_insert.append((attr_name, rid))
            existing_rmap_set.add(rid)
    for attr_name, rid in REQUIRED_ACTIVITY_ATTR_RIDS:
        if rid not in existing_rmap_set:
            to_insert.append((attr_name, rid))
            existing_rmap_set.add(rid)

    if to_insert:
        insert_names = [p[0] for p in to_insert]
        insert_rids = [p[1] for p in to_insert]
        strings = strings[:old_rmap_len] + insert_names + strings[old_rmap_len:]
        rmap = rmap + insert_rids
        remap_chunks(chunks, old_rmap_len, len(to_insert))

    # Build quick lookup maps after remapping
    rid_to_attr_idx: Dict[int, int] = {rid: idx for idx, rid in enumerate(rmap)}
    str_to_idx: Dict[str, int] = {}
    for i, s in enumerate(strings):
        if s not in str_to_idx:
            str_to_idx[s] = i

    def ensure_string(s: str) -> int:
        if s in str_to_idx:
            return str_to_idx[s]
        idx = len(strings)
        strings.append(s)
        str_to_idx[s] = idx
        return idx

    android_ns_idx = ensure_string(ANDROID_NS_URI)
    meta_tag_idx = ensure_string("meta-data")
    uses_lib_tag_idx = ensure_string("uses-library")
    uses_perm_tag_idx = ensure_string("uses-permission")
    apache_lib_name_idx = ensure_string(APACHE_HTTP_LEGACY_LIB)
    fg_perm_name_idx = ensure_string(FOREGROUND_SERVICE_PERM)
    name_attr_idx = rid_to_attr_idx[0x01010003]
    value_attr_idx = rid_to_attr_idx[0x01010024]
    enabled_attr_idx = rid_to_attr_idx[RID_ENABLED]
    exported_attr_idx = rid_to_attr_idx[0x01010010]
    launch_mode_attr_idx = rid_to_attr_idx[RID_LAUNCH_MODE]
    config_changes_attr_idx = rid_to_attr_idx[RID_CONFIG_CHANGES]
    target_sdk_attr_idx = rid_to_attr_idx[0x01010270]
    required_attr_idx = rid_to_attr_idx[0x0101028E]

    # Ensure meta-data strings exist
    meta_prepared: List[Tuple[int, int, int, int]] = []
    for mname, mtype, mval in META_DATA_SPECS:
        mname_idx = ensure_string(mname)
        if mtype == TYPE_FLOAT:
            raw_idx = NO_INDEX
            data_val = struct.unpack("<I", struct.pack("<f", float(mval)))[0]
        elif mtype == TYPE_INT_BOOLEAN:
            raw_idx = NO_INDEX
            data_val = 0xFFFFFFFF if mval else 0
        elif mtype == TYPE_STRING:
            s_idx = ensure_string(str(mval))
            raw_idx = s_idx
            data_val = s_idx
        else:
            raise ValueError(f"Unsupported meta-data type {mtype}")
        meta_prepared.append((mname_idx, mtype, raw_idx, data_val))

    # 2. Walk chunks:
    #    - update targetSdkVersion -> 28
    #    - strip networkSecurityConfig and add resizeableActivity, usesCleartextTraffic, extractNativeLibs to <application>
    #    - harden UnityPlayerNativeActivity configChanges |= 0x40005fff & launchMode = singleTask (2)
    #    - mark components with <intent-filter> missing exported
    #    - locate </application> to insert 3 <meta-data> children
    stack: List[Dict[str, object]] = []
    app_start_chunk_idx: Optional[int] = None
    app_start_line = 0
    app_end_chunk_idx: Optional[int] = None
    app_end_line = 0
    patched_unity_activity = False
    existing_app_meta_names = set()
    existing_uses_libs = set()
    existing_uses_perms = set()

    for ci, (ct, chdr, buf) in enumerate(chunks):
        if ct == RES_XML_START_ELEMENT_TYPE:
            _, name_idx = struct.unpack_from("<II", buf, 16)
            ename = strings[name_idx]
            line_num = struct.unpack_from("<I", buf, 8)[0]
            id_idx, cls_idx, sty_idx, attrs = read_start_element_attrs(buf, chdr)

            node = {
                "tag": ename,
                "chunk_idx": ci,
                "has_intent_filter": False,
                "comp_name": "",
                "has_exported": False,
            }
            if ename == "intent-filter" and stack:
                stack[-1]["has_intent_filter"] = True

            for ans, aname, araw, asz, ares0, atype, aval in attrs:
                if aname == name_attr_idx:
                    if atype == TYPE_STRING and aval != NO_INDEX and aval < len(strings):
                        node["comp_name"] = strings[aval]
                    elif araw != NO_INDEX and araw < len(strings):
                        node["comp_name"] = strings[araw]
                if aname == exported_attr_idx:
                    node["has_exported"] = True

            if ename == "uses-sdk":
                new_attrs = []
                updated = False
                for a in attrs:
                    if a[1] == target_sdk_attr_idx:
                        new_attrs.append((android_ns_idx, target_sdk_attr_idx, NO_INDEX, 8, 0, TYPE_INT_DEC, TARGET_SDK_NEW))
                        updated = True
                    else:
                        new_attrs.append(a)
                if not updated:
                    new_attrs.append((android_ns_idx, target_sdk_attr_idx, NO_INDEX, 8, 0, TYPE_INT_DEC, TARGET_SDK_NEW))
                chunks[ci] = (ct, chdr, write_start_element_attrs(buf, chdr, new_attrs, rmap, id_idx, cls_idx, sty_idx))

            elif ename == "application":
                app_start_chunk_idx = ci
                app_start_line = line_num
                new_attrs = [
                    a
                    for a in attrs
                    if not (
                        (0 <= a[1] < len(rmap) and rmap[a[1]] == RID_NETWORK_SECURITY_CONFIG)
                        or (0 <= a[1] < len(strings) and strings[a[1]] == "networkSecurityConfig")
                    )
                ]
                present_rids = {rmap[a[1]] for a in new_attrs if 0 <= a[1] < len(rmap)}
                for attr_name, rid, atype, aval in NEW_ATTR_SPECS:
                    aidx = rid_to_attr_idx[rid]
                    if rid in present_rids:
                        new_attrs = [
                            (android_ns_idx, aidx, NO_INDEX, 8, 0, atype, aval) if a[1] == aidx else a
                            for a in new_attrs
                        ]
                    else:
                        new_attrs.append((android_ns_idx, aidx, NO_INDEX, 8, 0, atype, aval))
                chunks[ci] = (ct, chdr, write_start_element_attrs(buf, chdr, new_attrs, rmap, id_idx, cls_idx, sty_idx))

            elif ename == "activity" and node["comp_name"] == UNITY_MAIN_ACTIVITY:
                patched_unity_activity = True
                new_act_attrs = []
                saw_launch_mode = False
                saw_config_changes = False
                for a in attrs:
                    if a[1] == launch_mode_attr_idx:
                        new_act_attrs.append(
                            (android_ns_idx, launch_mode_attr_idx, NO_INDEX, 8, 0, TYPE_INT_DEC, LAUNCH_MODE_SINGLE_TASK)
                        )
                        saw_launch_mode = True
                    elif a[1] == config_changes_attr_idx:
                        merged_cfg = (a[6] | UNITY_CONFIG_CHANGES_MASK) & 0xFFFFFFFF
                        new_act_attrs.append(
                            (android_ns_idx, config_changes_attr_idx, NO_INDEX, 8, 0, TYPE_INT_HEX, merged_cfg)
                        )
                        saw_config_changes = True
                    else:
                        new_act_attrs.append(a)
                if not saw_launch_mode:
                    new_act_attrs.append(
                        (android_ns_idx, launch_mode_attr_idx, NO_INDEX, 8, 0, TYPE_INT_DEC, LAUNCH_MODE_SINGLE_TASK)
                    )
                if not saw_config_changes:
                    new_act_attrs.append(
                        (android_ns_idx, config_changes_attr_idx, NO_INDEX, 8, 0, TYPE_INT_HEX, UNITY_CONFIG_CHANGES_MASK)
                    )
                chunks[ci] = (ct, chdr, write_start_element_attrs(buf, chdr, new_act_attrs, rmap, id_idx, cls_idx, sty_idx))

            elif ename == "service" and node["comp_name"] in DISABLED_SERVICES:
                new_svc_attrs = []
                saw_exported = False
                saw_enabled = False
                for a in attrs:
                    if a[1] == exported_attr_idx:
                        new_svc_attrs.append(
                            (android_ns_idx, exported_attr_idx, NO_INDEX, 8, 0, TYPE_INT_BOOLEAN, 0)
                        )
                        saw_exported = True
                    elif a[1] == enabled_attr_idx:
                        new_svc_attrs.append(
                            (android_ns_idx, enabled_attr_idx, NO_INDEX, 8, 0, TYPE_INT_BOOLEAN, 0)
                        )
                        saw_enabled = True
                    else:
                        new_svc_attrs.append(a)
                if not saw_exported:
                    new_svc_attrs.append(
                        (android_ns_idx, exported_attr_idx, NO_INDEX, 8, 0, TYPE_INT_BOOLEAN, 0)
                    )
                if not saw_enabled:
                    new_svc_attrs.append(
                        (android_ns_idx, enabled_attr_idx, NO_INDEX, 8, 0, TYPE_INT_BOOLEAN, 0)
                    )
                node["has_exported"] = True
                chunks[ci] = (ct, chdr, write_start_element_attrs(buf, chdr, new_svc_attrs, rmap, id_idx, cls_idx, sty_idx))

            elif ename == "meta-data" and len(stack) >= 1 and stack[-1]["tag"] == "application":
                if node["comp_name"]:
                    existing_app_meta_names.add(node["comp_name"])

            elif ename == "uses-library" and len(stack) >= 1 and stack[-1]["tag"] == "application":
                if node["comp_name"]:
                    existing_uses_libs.add(node["comp_name"])

            elif ename == "uses-permission" and len(stack) >= 1 and stack[-1]["tag"] == "manifest":
                if node["comp_name"]:
                    existing_uses_perms.add(node["comp_name"])

            stack.append(node)

        elif ct == RES_XML_END_ELEMENT_TYPE:
            _, name_idx = struct.unpack_from("<II", buf, 16)
            ename = strings[name_idx]
            node = stack.pop()
            if ename == "application":
                app_end_chunk_idx = ci
                app_end_line = struct.unpack_from("<I", buf, 8)[0]
            elif ename in ("activity", "activity-alias", "service", "receiver"):
                if node["has_intent_filter"] and not node["has_exported"]:
                    comp_name = str(node["comp_name"])
                    if comp_name not in EXPORTED_OVERRIDES:
                        raise RuntimeError(
                            f"Component <{ename} android:name=\"{comp_name}\"> has <intent-filter> without exported and no explicit policy!"
                        )
                    exp_val = 0xFFFFFFFF if EXPORTED_OVERRIDES[comp_name] else 0
                    start_ci = int(node["chunk_idx"])
                    sct, schdr, sbuf = chunks[start_ci]
                    id_idx, cls_idx, sty_idx, attrs = read_start_element_attrs(sbuf, schdr)
                    attrs.append((android_ns_idx, exported_attr_idx, NO_INDEX, 8, 0, TYPE_INT_BOOLEAN, exp_val))
                    chunks[start_ci] = (sct, schdr, write_start_element_attrs(sbuf, schdr, attrs, rmap, id_idx, cls_idx, sty_idx))

    if app_start_chunk_idx is None or app_end_chunk_idx is None:
        raise RuntimeError("<application>...</application> not found in AndroidManifest.xml")
    if not patched_unity_activity:
        raise RuntimeError(f"<activity android:name=\"{UNITY_MAIN_ACTIVITY}\"> not found in AndroidManifest.xml")

    # 3. Insert missing <uses-library org.apache.http.legacy> and <meta-data> children before </application>
    inject_chunks: List[Tuple[int, int, bytearray]] = []
    if APACHE_HTTP_LEGACY_LIB not in existing_uses_libs:
        inject_chunks.extend(
            make_uses_library_chunks(
                line_num=app_end_line,
                android_ns_idx=android_ns_idx,
                uses_lib_tag_idx=uses_lib_tag_idx,
                name_attr_idx=name_attr_idx,
                required_attr_idx=required_attr_idx,
                lib_name_idx=apache_lib_name_idx,
                required=False,
                rmap=rmap,
            )
        )
    for (mname, _, _), (mname_idx, mtype, raw_idx, data_val) in zip(META_DATA_SPECS, meta_prepared):
        if mname in existing_app_meta_names:
            continue
        inject_chunks.extend(
            make_meta_data_chunks(
                line_num=app_end_line,
                android_ns_idx=android_ns_idx,
                meta_tag_idx=meta_tag_idx,
                name_attr_idx=name_attr_idx,
                value_attr_idx=value_attr_idx,
                meta_name_idx=mname_idx,
                val_type=mtype,
                raw_idx=raw_idx,
                val_data=data_val,
                rmap=rmap,
            )
        )

    if inject_chunks:
        chunks = chunks[:app_end_chunk_idx] + inject_chunks + chunks[app_end_chunk_idx:]

    # 3b. Insert FOREGROUND_SERVICE <uses-permission> right before <application> (required on targetSdk >= 28)
    if FOREGROUND_SERVICE_PERM not in existing_uses_perms:
        perm_chunks = make_uses_permission_chunks(
            line_num=app_start_line,
            android_ns_idx=android_ns_idx,
            uses_perm_tag_idx=uses_perm_tag_idx,
            name_attr_idx=name_attr_idx,
            perm_name_idx=fg_perm_name_idx,
            rmap=rmap,
        )
        chunks = chunks[:app_start_chunk_idx] + perm_chunks + chunks[app_start_chunk_idx:]

    # 4. Reassemble full RES_XML_TYPE buffer
    sp_bytes = build_string_pool(strings, sp_flags)
    rmap_bytes = build_resource_map(rmap)
    body = bytearray()
    body.extend(sp_bytes)
    body.extend(rmap_bytes)
    for _, _, buf in chunks:
        body.extend(buf)

    total_sz = 8 + len(body)
    return struct.pack("<HHI", RES_XML_TYPE, 8, total_sz) + bytes(body)


def main() -> int:
    if len(sys.argv) == 3 and sys.argv[1] == "--verify":
        path = sys.argv[2]
        with open(path, "rb") as f:
            data = f.read()
        verify_manifest_bytes(data, label=path)
        return 0

    if len(sys.argv) != 3:
        sys.stderr.write("Usage:\n")
        sys.stderr.write("  patch_manifest.py <input_manifest_bin> <output_manifest_bin>\n")
        sys.stderr.write("  patch_manifest.py --verify <manifest_bin>\n")
        return 2

    in_path, out_path = sys.argv[1], sys.argv[2]
    with open(in_path, "rb") as f:
        in_data = f.read()

    out_data = patch_manifest(in_data)
    verify_manifest_bytes(out_data, label=out_path)

    with open(out_path, "wb") as f:
        f.write(out_data)
    return 0


if __name__ == "__main__":
    sys.exit(main())
