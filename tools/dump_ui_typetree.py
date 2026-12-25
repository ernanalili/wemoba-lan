#!/usr/bin/env python3
"""
Unity 4.6.7p3 Stripped TypeTree Reconstruction & Full 796 UI Prefab Dumper (`dump_ui_typetree.py`).

Solves `typetree_embedded_in_apk_data: False` in WeMOBA APK:
1. Compiles and runs a tiny Mono.Cecil reflector against the base APK's Managed DLLs
   (`Assembly-CSharp.dll` & `Assembly-CSharp-firstpass.dll`) to reconstruct Unity 4.6
   serialization field layouts (TypeTrees) for EVERY `MonoBehaviour` and `[Serializable]` class.
2. Uses those reconstructed TypeTrees to generically deserialize all 796 `moba/prefabs/ui/*`
   prefabs (GameObjects, Transforms, BoxColliders, and every MonoBehaviour component) into
   structured, human/AI-readable JSON files with an index manifest.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import struct
import subprocess
import sys
import tempfile
import time
import zipfile
from collections import Counter
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
WORKSPACE_ROOT = REPO_ROOT.parent
DEFAULT_APK = WORKSPACE_ROOT / "game-adventure-v55-merged-a16.apk"
DEFAULT_CAS = WORKSPACE_ROOT / ".wemoba-build-cas"

if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

import dump_game_assets as dga


CECIL_REFLECTOR_CS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Mono.Cecil;

public static class TypeTreeReflector
{
    private static readonly Dictionary<string, TypeDefinition> AllTypes = new Dictionary<string, TypeDefinition>();

    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: TypeTreeReflector.exe <managedDir> <outJson>");
            return 2;
        }
        string managedDir = args[0];
        string outJson = args[1];

        DefaultAssemblyResolver resolver = new DefaultAssemblyResolver();
        foreach (string d in resolver.GetSearchDirectories()) resolver.RemoveSearchDirectory(d);
        resolver.AddSearchDirectory(managedDir);

        ReaderParameters rp = new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false, InMemory = true };
        List<AssemblyDefinition> asms = new List<AssemblyDefinition>();
        foreach (string dll in new[] { "Assembly-CSharp.dll", "Assembly-CSharp-firstpass.dll", "UnityEngine.dll" })
        {
            string p = Path.Combine(managedDir, dll);
            if (!File.Exists(p)) continue;
            AssemblyDefinition a = AssemblyDefinition.ReadAssembly(p, rp);
            asms.Add(a);
            foreach (TypeDefinition t in a.MainModule.Types) IndexType(t);
        }

        StringBuilder sb = new StringBuilder(1024 * 1024);
        sb.Append("{\n");
        bool firstType = true;
        foreach (KeyValuePair<string, TypeDefinition> kv in AllTypes)
        {
            TypeDefinition td = kv.Value;
            if (td.IsInterface || td.IsEnum || td.HasGenericParameters) continue;
            if (!IsUnitySerializableRoot(td)) continue;
            List<FieldInfoOut> fields = CollectUnityFields(td);
            if (!firstType) sb.Append(",\n");
            firstType = false;
            sb.Append("  ").Append(JsonStr(kv.Key)).Append(": [");
            for (int i = 0; i < fields.Count; i++)
            {
                if (i > 0) sb.Append(",");
                FieldInfoOut f = fields[i];
                sb.Append("{\"n\":").Append(JsonStr(f.Name))
                  .Append(",\"t\":").Append(JsonStr(f.Kind))
                  .Append(",\"a\":").Append(f.IsArray ? "1" : "0");
                if (f.SubType != null) sb.Append(",\"s\":").Append(JsonStr(f.SubType));
                sb.Append("}");
            }
            sb.Append("]");
        }
        sb.Append("\n}\n");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outJson)));
        File.WriteAllText(outJson, sb.ToString(), new UTF8Encoding(false));
        foreach (AssemblyDefinition a in asms) a.Dispose();
        return 0;
    }

    private sealed class FieldInfoOut
    {
        public string Name;
        public string Kind;
        public bool IsArray;
        public string SubType;
    }

    private static void IndexType(TypeDefinition td)
    {
        string key = td.FullName.Replace('/', '+');
        if (!AllTypes.ContainsKey(key)) AllTypes[key] = td;
        foreach (TypeDefinition nt in td.NestedTypes) IndexType(nt);
    }

    private static bool InheritsFrom(TypeDefinition td, string targetFullName)
    {
        TypeDefinition cur = td;
        int guard = 0;
        while (cur != null && guard++ < 32)
        {
            if (cur.FullName == targetFullName) return true;
            if (cur.BaseType == null) return false;
            string bkey = cur.BaseType.FullName.Replace('/', '+');
            if (!AllTypes.TryGetValue(bkey, out cur))
            {
                if (bkey == targetFullName) return true;
                return false;
            }
        }
        return false;
    }

    private static bool HasAttr(ICustomAttributeProvider p, string attrName)
    {
        if (!p.HasCustomAttributes) return false;
        foreach (CustomAttribute ca in p.CustomAttributes)
        {
            if (ca.AttributeType.Name == attrName || ca.AttributeType.FullName == attrName) return true;
        }
        return false;
    }

    private static bool IsUnitySerializableRoot(TypeDefinition td)
    {
        if (InheritsFrom(td, "UnityEngine.MonoBehaviour") || InheritsFrom(td, "UnityEngine.ScriptableObject"))
            return true;
        if ((td.Attributes & TypeAttributes.Serializable) != 0 && !td.FullName.StartsWith("System."))
            return true;
        return false;
    }

    private static bool IsUnityEngineObject(TypeReference tr)
    {
        if (tr == null) return false;
        string fn = tr.FullName.Replace('/', '+');
        if (fn == "UnityEngine.Object" || fn == "UnityEngine.GameObject" || fn == "UnityEngine.Component" ||
            fn == "UnityEngine.Transform" || fn == "UnityEngine.Texture" || fn == "UnityEngine.Texture2D" ||
            fn == "UnityEngine.Material" || fn == "UnityEngine.Shader" || fn == "UnityEngine.Font" ||
            fn == "UnityEngine.AudioClip" || fn == "UnityEngine.Mesh" || fn == "UnityEngine.AnimationClip" ||
            fn == "UnityEngine.TextAsset" || fn == "UnityEngine.Sprite" || fn == "UnityEngine.Collider" ||
            fn == "UnityEngine.BoxCollider" || fn == "UnityEngine.Camera")
            return true;
        TypeDefinition td;
        if (AllTypes.TryGetValue(fn, out td))
            return InheritsFrom(td, "UnityEngine.Object");
        return false;
    }

    private static List<FieldInfoOut> CollectUnityFields(TypeDefinition td)
    {
        List<TypeDefinition> chain = new List<TypeDefinition>();
        TypeDefinition cur = td;
        int guard = 0;
        while (cur != null && guard++ < 32)
        {
            if (cur.FullName == "UnityEngine.MonoBehaviour" ||
                cur.FullName == "UnityEngine.Behaviour" ||
                cur.FullName == "UnityEngine.Component" ||
                cur.FullName == "UnityEngine.ScriptableObject" ||
                cur.FullName == "UnityEngine.Object" ||
                cur.FullName == "System.Object" ||
                cur.FullName == "System.ValueType")
                break;
            chain.Add(cur);
            if (cur.BaseType == null) break;
            AllTypes.TryGetValue(cur.BaseType.FullName.Replace('/', '+'), out cur);
        }
        chain.Reverse();

        List<FieldInfoOut> result = new List<FieldInfoOut>();
        foreach (TypeDefinition t in chain)
        {
            foreach (FieldDefinition fd in t.Fields)
            {
                if (fd.IsStatic || fd.IsInitOnly || fd.IsLiteral || fd.IsNotSerialized) continue;
                if (HasAttr(fd, "NonSerializedAttribute")) continue;
                bool isPub = fd.IsPublic;
                bool hasSF = HasAttr(fd, "SerializeField");
                if (!isPub && !hasSF) continue;

                FieldInfoOut info = ClassifyField(fd.Name, fd.FieldType);
                if (info != null) result.Add(info);
            }
        }
        return result;
    }

    private static FieldInfoOut ClassifyField(string name, TypeReference ft)
    {
        bool isArray = false;
        TypeReference elem = ft;
        if (ft.IsArray)
        {
            ArrayType at = (ArrayType)ft;
            if (at.Rank != 1) return null;
            isArray = true;
            elem = at.ElementType;
        }
        else if (ft.IsGenericInstance)
        {
            GenericInstanceType git = (GenericInstanceType)ft;
            if (git.ElementType.FullName == "System.Collections.Generic.List`1" && git.GenericArguments.Count == 1)
            {
                isArray = true;
                elem = git.GenericArguments[0];
            }
            else
            {
                return null;
            }
        }

        string fn = elem.FullName.Replace('/', '+');
        string kind = null;
        string sub = null;
        switch (fn)
        {
            case "System.Boolean": kind = "bool"; break;
            case "System.SByte": kind = "i8"; break;
            case "System.Byte": kind = "u8"; break;
            case "System.Int16": kind = "i16"; break;
            case "System.UInt16": kind = "u16"; break;
            case "System.Int32": kind = "i32"; break;
            case "System.UInt32": kind = "u32"; break;
            case "System.Int64": kind = "i64"; break;
            case "System.UInt64": kind = "u64"; break;
            case "System.Single": kind = "f32"; break;
            case "System.Double": kind = "f64"; break;
            case "System.String": kind = "str"; break;
            case "UnityEngine.Vector2": kind = "vec2"; break;
            case "UnityEngine.Vector3": kind = "vec3"; break;
            case "UnityEngine.Vector4": kind = "vec4"; break;
            case "UnityEngine.Quaternion": kind = "quat"; break;
            case "UnityEngine.Color": kind = "color"; break;
            case "UnityEngine.Color32": kind = "color32"; break;
            case "UnityEngine.Rect": kind = "rect"; break;
            case "UnityEngine.Matrix4x4": kind = "mat4"; break;
            case "UnityEngine.LayerMask": kind = "i32"; break;
            case "UnityEngine.Bounds": kind = "bounds"; break;
            case "UnityEngine.AnimationCurve": kind = "animcurve"; break;
            case "UnityEngine.Gradient": kind = "gradient"; break;
            case "UnityEngine.GUIStyle": kind = "guistyle"; break;
            default:
                if (IsUnityEngineObject(elem))
                {
                    kind = "pptr";
                }
                else
                {
                    TypeDefinition etd;
                    if (AllTypes.TryGetValue(fn, out etd))
                    {
                        if (etd.IsEnum)
                        {
                            kind = "i32";
                        }
                        else if ((etd.Attributes & TypeAttributes.Serializable) != 0 && !etd.HasGenericParameters && !etd.IsAbstract)
                        {
                            kind = "struct";
                            sub = fn;
                        }
                    }
                }
                break;
        }
        if (kind == null) return null;
        return new FieldInfoOut { Name = name, Kind = kind, IsArray = isArray, SubType = sub };
    }

    private static string JsonStr(string s)
    {
        StringBuilder b = new StringBuilder(s.Length + 4);
        b.Append('"');
        foreach (char c in s)
        {
            if (c == '"') b.Append("\\\"");
            else if (c == '\\') b.Append("\\\\");
            else b.Append(c);
        }
        b.Append('"');
        return b.ToString();
    }
}
"""


def find_cecil() -> Path:
    default = Path("/opt/homebrew/Cellar/mono/6.14.1/lib/mono/gac/Mono.Cecil/0.11.1.0__0738eb9f132ed756/Mono.Cecil.dll")
    if default.is_file():
        return default
    for p in Path("/opt/homebrew/Cellar/mono").rglob("Mono.Cecil.dll"):
        return p
    raise FileNotFoundError("Mono.Cecil.dll not found under /opt/homebrew/Cellar/mono")


def ensure_typetrees(apk_path: Path, cas_dir: Path) -> Dict[str, List[Dict[str, Any]]]:
    st = apk_path.stat()
    key = hashlib.sha256(f"tt_v1|{st.st_size}|{st.st_mtime_ns}|{hashlib.sha256(CECIL_REFLECTOR_CS.encode()).hexdigest()[:12]}".encode()).hexdigest()[:16]
    cache_json = cas_dir / "typetrees" / f"{key}.json"
    if cache_json.is_file():
        return json.loads(cache_json.read_text(encoding="utf-8"))

    cecil = find_cecil()
    with tempfile.TemporaryDirectory(prefix="wemoba_tt_") as td:
        td_p = Path(td)
        managed_dir = td_p / "Managed"
        with zipfile.ZipFile(apk_path, "r") as zf:
            for info in zf.infolist():
                if info.filename.startswith("assets/bin/Data/Managed/") and info.filename.endswith(".dll"):
                    out = managed_dir / Path(info.filename).name
                    out.parent.mkdir(parents=True, exist_ok=True)
                    out.write_bytes(zf.read(info))

        cs_path = td_p / "TypeTreeReflector.cs"
        exe_path = td_p / "TypeTreeReflector.exe"
        tmp_json = td_p / "typetrees.json"
        cs_path.write_text(CECIL_REFLECTOR_CS, encoding="utf-8")
        subprocess.run(["/opt/homebrew/bin/mcs", f"-r:{cecil}", f"-out:{exe_path}", str(cs_path)], check=True)
        env = {**os.environ, "MONO_PATH": str(cecil.parent)}
        subprocess.run(["/opt/homebrew/bin/mono", str(exe_path), str(managed_dir), str(tmp_json)], env=env, check=True)

        cache_json.parent.mkdir(parents=True, exist_ok=True)
        stage = cache_json.parent / f".{cache_json.name}.{os.getpid()}.tmp"
        stage.write_bytes(tmp_json.read_bytes())
        os.replace(stage, cache_json)
        return json.loads(cache_json.read_text(encoding="utf-8"))


class Unity4TypeTreeReader:
    """Generic Unity 4.6.7p3 binary MonoBehaviour deserializer using Cecil-reconstructed TypeTrees."""

    def __init__(self, typetrees: Dict[str, List[Dict[str, Any]]]):
        self.typetrees = typetrees

    def _align4(self, p: int) -> int:
        return (p + 3) & ~3

    def _read_value(self, kind: str, sub: Optional[str], buf: bytes, p: int, depth: int, pptr_cb) -> Tuple[Any, int]:
        if depth > 12:
            raise ValueError("recursion depth exceeded")
        n = len(buf)
        if kind == "bool":
            if p + 1 > n: raise ValueError("EOF bool")
            return bool(buf[p]), p + 1
        if kind == "i8":
            return struct.unpack_from("<b", buf, p)[0], p + 1
        if kind == "u8":
            return buf[p], p + 1
        if kind == "i16":
            return struct.unpack_from("<h", buf, p)[0], p + 2
        if kind == "u16":
            return struct.unpack_from("<H", buf, p)[0], p + 2
        if kind == "i32":
            return struct.unpack_from("<i", buf, p)[0], p + 4
        if kind == "u32":
            return struct.unpack_from("<I", buf, p)[0], p + 4
        if kind == "i64":
            return struct.unpack_from("<q", buf, p)[0], p + 8
        if kind == "u64":
            return struct.unpack_from("<Q", buf, p)[0], p + 8
        if kind == "f32":
            return dga.rfloat(struct.unpack_from("<f", buf, p)[0]), p + 4
        if kind == "f64":
            return dga.rfloat(struct.unpack_from("<d", buf, p)[0]), p + 8
        if kind == "str":
            s, p = dga.read_aligned_str(buf, p, "<")
            return s, p
        if kind == "vec2":
            x, y = struct.unpack_from("<2f", buf, p)
            return [dga.rfloat(x), dga.rfloat(y)], p + 8
        if kind == "vec3":
            x, y, z = struct.unpack_from("<3f", buf, p)
            return [dga.rfloat(x), dga.rfloat(y), dga.rfloat(z)], p + 12
        if kind in ("vec4", "quat", "color", "rect"):
            a, b, c, d = struct.unpack_from("<4f", buf, p)
            return [dga.rfloat(a), dga.rfloat(b), dga.rfloat(c), dga.rfloat(d)], p + 16
        if kind == "color32":
            return list(struct.unpack_from("<4B", buf, p)), p + 4
        if kind == "bounds":
            vals = [dga.rfloat(v) for v in struct.unpack_from("<6f", buf, p)]
            return {"center": vals[:3], "extents": vals[3:]}, p + 24
        if kind == "mat4":
            vals = [dga.rfloat(v) for v in struct.unpack_from("<16f", buf, p)]
            return vals, p + 64
        if kind == "pptr":
            fid, pid = struct.unpack_from("<ii", buf, p)
            return pptr_cb(fid, pid), p + 8
        if kind == "animcurve":
            # Unity 4.x AnimationCurve: Array<Keyframe(time,val,inSlope,outSlope: 16B)>, preWrap(4), postWrap(4)
            cnt = struct.unpack_from("<I", buf, p)[0]
            p += 4
            if cnt > 2048 or p + cnt * 16 + 8 > n:
                raise ValueError(f"invalid animcurve count {cnt}")
            keys = []
            for _ in range(cnt):
                t, v, ins, outs = struct.unpack_from("<4f", buf, p)
                p += 16
                keys.append([dga.rfloat(t), dga.rfloat(v), dga.rfloat(ins), dga.rfloat(outs)])
            pre, post = struct.unpack_from("<ii", buf, p)
            return {"keys": keys, "preWrap": pre, "postWrap": post}, p + 8
        if kind == "gradient":
            # Unity 4.x Gradient: 8x Color32 (32B) + 8x u16 colorTime (16B) + 8x u16 alphaTime (16B) + u8 numColor + u8 numAlpha + 2B pad = 68B
            if p + 68 > n:
                raise ValueError("EOF gradient")
            return {"_gradient_bytes": 68}, p + 68
        if kind == "struct":
            if not sub or sub not in self.typetrees:
                raise ValueError(f"missing struct schema {sub}")
            return self.read_struct(sub, buf, p, depth + 1, pptr_cb)
        raise ValueError(f"unsupported field kind {kind}")

    def read_struct(self, type_name: str, buf: bytes, p: int, depth: int, pptr_cb) -> Tuple[Dict[str, Any], int]:
        out: Dict[str, Any] = {}
        fields = self.typetrees.get(type_name)
        if fields is None:
            raise KeyError(type_name)
        for f in fields:
            fname = f["n"]
            kind = f["t"]
            is_arr = bool(f["a"])
            sub = f.get("s")
            if is_arr:
                cnt = struct.unpack_from("<I", buf, p)[0]
                p += 4
                if cnt > 65536:
                    raise ValueError(f"implausible array count {cnt} for {type_name}.{fname}")
                arr = []
                for _ in range(cnt):
                    v, p = self._read_value(kind, sub, buf, p, depth + 1, pptr_cb)
                    arr.append(v)
                if kind in ("bool", "i8", "u8", "i16", "u16"):
                    p = self._align4(p)
                out[fname] = arr
            else:
                v, p = self._read_value(kind, sub, buf, p, depth + 1, pptr_cb)
                if kind in ("bool", "i8", "u8", "i16", "u16"):
                    p = self._align4(p)
                out[fname] = v
        return out, p

    def read_monobehaviour(self, class_name: str, blob: bytes, pptr_cb) -> Tuple[Optional[Dict[str, Any]], int, int]:
        """Returns (fields_dict_or_None, consumed_bytes, total_payload_bytes)."""
        # MonoBehaviour base header in Unity 4.6 v9:
        # m_GameObject(8) + m_Enabled(1 + 3 pad = 4) + m_Script(8) + m_Name(aligned str)
        name, p = dga.read_aligned_str(blob, 20, "<")
        payload_total = len(blob) - p
        if class_name not in self.typetrees:
            return None, 0, payload_total
        try:
            fields, end_p = self.read_struct(class_name, blob, p, 0, pptr_cb)
            consumed = end_p - p
            if end_p == len(blob):
                if name:
                    fields = {"_m_Name": name, **fields}
                return fields, consumed, payload_total
            # Exact end match failed: return partial only if 0 remaining after 4B align
            if self._align4(end_p) == len(blob):
                if name:
                    fields = {"_m_Name": name, **fields}
                return fields, payload_total, payload_total
            return None, consumed, payload_total
        except Exception:
            return None, 0, payload_total


def main() -> int:
    ap = argparse.ArgumentParser(description="Dump all 796 UI prefabs using Mono.Cecil Stripped TypeTree Reconstruction")
    ap.add_argument("--apk", default=str(DEFAULT_APK))
    ap.add_argument("--cas-dir", default=str(DEFAULT_CAS))
    ap.add_argument("--prefix", default="moba/prefabs/ui/", help="ResourceManager prefix filter")
    ap.add_argument("--out", default=str(REPO_ROOT / "ref-assets-dump" / "ui-all"))
    ap.add_argument("--limit", type=int, default=0, help="Optional max prefabs to dump (0 = all)")
    args = ap.parse_args()

    t0 = time.perf_counter()
    apk_path = Path(args.apk)
    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)

    typetrees = ensure_typetrees(apk_path, Path(args.cas_dir))
    tt_reader = Unity4TypeTreeReader(typetrees)
    t_tt = time.perf_counter() - t0
    print(f"[TypeTree] Reconstructed {len(typetrees)} Unity 4.6 class schemas in {t_tt:.2f}s")

    zf = zipfile.ZipFile(apk_path, "r")
    sf_cache: Dict[str, dga.SerializedFileV9] = {}
    namelist_set = set(zf.namelist())
    split_map: Dict[str, List[Tuple[int, str]]] = {}
    for fn in namelist_set:
        if fn.startswith("assets/bin/Data/") and ".split" in fn:
            base, idx = fn.split("/")[-1].rsplit(".split", 1)
            split_map.setdefault(base, []).append((int(idx), fn))

    def get_sf(short_name: str) -> Optional[dga.SerializedFileV9]:
        if short_name in sf_cache:
            return sf_cache[short_name]
        full = f"assets/bin/Data/{short_name}"
        if full in namelist_set:
            sf = dga.SerializedFileV9(short_name, zf.read(full))
            sf_cache[short_name] = sf
            return sf
        if short_name in split_map:
            parts = sorted(split_map[short_name])
            raw = b"".join(zf.read(p) for _, p in parts)
            sf = dga.SerializedFileV9(short_name, raw)
            sf_cache[short_name] = sf
            return sf
        return None

    # Build global MonoScript index from mainData + sharedassets
    md_sf = get_sf("mainData")
    assert md_sf is not None
    ms_index: Dict[Tuple[str, int], str] = {}
    for candidate in ["mainData", "sharedassets0.assets", "sharedassets1.assets", "sharedassets2.assets"]:
        csf = get_sf(candidate)
        if not csf:
            continue
        for pid, (cid, blob) in csf.objects.items():
            if cid == 115:
                try:
                    _, p = dga.read_aligned_str(blob, 0, csf.fmt)
                    p += 8
                    cname, p = dga.read_aligned_str(blob, p, csf.fmt)
                    ns, p = dga.read_aligned_str(blob, p, csf.fmt)
                    ms_index[(candidate, pid)] = f"{ns}.{cname}" if ns else cname
                except Exception:
                    pass

    # Extract ResourceManager entries matching prefix
    ext_names = [e["pathName"].split("/")[-1] for e in md_sf.externals]
    ui_targets: List[Tuple[str, str, int]] = []
    reverse_rm: Dict[Tuple[str, int], str] = {}
    for _, (cid, raw) in md_sf.objects.items():
        if cid == 147:
            cnt = struct.unpack_from(md_sf.fmt + "I", raw, 0)[0]
            p = 4
            for _ in range(cnt):
                rpath, p = dga.read_aligned_str(raw, p, md_sf.fmt)
                f_id, obj_pid = struct.unpack_from(md_sf.fmt + "ii", raw, p)
                p += 8
                backing = ext_names[f_id - 1] if 1 <= f_id <= len(ext_names) else "mainData"
                reverse_rm.setdefault((backing, obj_pid), rpath)
                if rpath.startswith(args.prefix.lower()):
                    ui_targets.append((rpath, backing, obj_pid))
            break

    if args.limit > 0:
        ui_targets = ui_targets[: args.limit]

    stats = Counter()
    class_ok = Counter()
    class_fail = Counter()
    manifest_items = []

    for rpath, backing, root_go_pid in ui_targets:
        sf = get_sf(backing)
        if sf is None:
            continue

        game_objects: Dict[int, Dict[str, Any]] = {}
        transforms: Dict[int, Dict[str, Any]] = {}
        go_to_tr: Dict[int, int] = {}
        comp_to_go: Dict[int, int] = {}

        for pid, (cid, ob) in sf.objects.items():
            if cid == 1:
                ccnt = struct.unpack_from("<I", ob, 0)[0]
                p = 4
                comps = []
                for _ in range(ccnt):
                    ccid, cfid, cpid = struct.unpack_from("<iii", ob, p)
                    p += 12
                    comps.append((ccid, cfid, cpid))
                    if cfid == 0:
                        comp_to_go[cpid] = pid
                        if ccid in (4, 224):
                            go_to_tr[pid] = cpid
                layer = struct.unpack_from("<I", ob, p)[0]
                p += 4
                gname, p = dga.read_aligned_str(ob, p)
                tag, is_active = struct.unpack_from("<HB", ob, p)
                game_objects[pid] = {"name": gname, "layer": layer, "tag": tag, "active": bool(is_active), "comps": comps}
            elif cid == 4:
                go_fid, go_pid = struct.unpack_from("<ii", ob, 0)
                qx, qy, qz, qw = struct.unpack_from("<4f", ob, 8)
                px, py, pz = struct.unpack_from("<3f", ob, 24)
                sx, sy, sz = struct.unpack_from("<3f", ob, 36)
                ch_cnt = struct.unpack_from("<I", ob, 48)[0]
                p = 52
                children = []
                for _ in range(ch_cnt):
                    cfid, cpid = struct.unpack_from("<ii", ob, p)
                    p += 8
                    if cfid == 0:
                        children.append(cpid)
                f_fid, f_pid = struct.unpack_from("<ii", ob, p)
                transforms[pid] = {
                    "go_pid": go_pid if go_fid == 0 else 0,
                    "pos": [dga.rfloat(px), dga.rfloat(py), dga.rfloat(pz)],
                    "rot": dga.quat_to_euler_deg(qx, qy, qz, qw),
                    "scale": [dga.rfloat(sx), dga.rfloat(sy), dga.rfloat(sz)],
                    "children": children,
                    "father": f_pid if f_fid == 0 else 0,
                }

        node_paths: Dict[int, str] = {}
        def assign(t_pid: int, prefix: str) -> None:
            tr = transforms[t_pid]
            go = game_objects.get(tr["go_pid"])
            nm = go["name"] if go else f"T_{t_pid}"
            cp = f"{prefix}/{nm}" if prefix else nm
            if go:
                node_paths[tr["go_pid"]] = cp
            node_paths[t_pid] = cp
            for ch in tr["children"]:
                if ch in transforms:
                    assign(ch, cp)

        if root_go_pid in go_to_tr:
            assign(go_to_tr[root_go_pid], "")
        for t_pid, tr in transforms.items():
            if tr["father"] == 0 and t_pid not in node_paths:
                assign(t_pid, "")

        def pptr_desc(fid: int, pid: int) -> Any:
            if fid == 0 and pid == 0:
                return None
            if fid == 0:
                owner = pid if pid in game_objects else comp_to_go.get(pid, 0)
                if owner and owner in node_paths:
                    return {"ref": node_paths[owner], "pid": pid}
                return {"pid": pid}
            ef = sf.externals[fid - 1]["pathName"].split("/")[-1] if 1 <= fid <= len(sf.externals) else f"ext{fid}"
            rp = reverse_rm.get((ef, pid))
            return {"res": rp} if rp else {"ext": ef, "pid": pid}

        def build_node(t_pid: int) -> Dict[str, Any]:
            tr = transforms[t_pid]
            gpid = tr["go_pid"]
            go = game_objects.get(gpid, {"name": f"T_{t_pid}", "active": True, "layer": 0, "comps": []})
            mb_list = []
            for ccid, cfid, cpid in go["comps"]:
                if cfid != 0 or cpid not in sf.objects:
                    continue
                if ccid == 114:
                    _, blob = sf.objects[cpid]
                    if len(blob) < 20:
                        continue
                    s_fid, s_pid = struct.unpack_from("<ii", blob, 12)
                    target_sf = backing if s_fid == 0 else (sf.externals[s_fid - 1]["pathName"].split("/")[-1] if 1 <= s_fid <= len(sf.externals) else "")
                    cls_name = ms_index.get((target_sf, s_pid), f"UnknownScript_{s_pid}")
                    stats["mb_total"] += 1
                    parsed, consumed, total_b = tt_reader.read_monobehaviour(cls_name, blob, pptr_desc)
                    if parsed is not None:
                        stats["mb_exact_ok"] += 1
                        class_ok[cls_name] += 1
                        mb_list.append({"script": cls_name, "enabled": bool(blob[8]), "fields": parsed})
                    else:
                        stats["mb_fallback"] += 1
                        class_fail[cls_name] += 1
                        mb_list.append({"script": cls_name, "enabled": bool(blob[8]), "raw_bytes": total_b})
            node: Dict[str, Any] = {
                "name": go["name"],
                "path": node_paths.get(gpid, go["name"]),
                "active": go["active"],
                "pos": tr["pos"],
                "scale": tr["scale"],
            }
            if tr["rot"] != [0.0, 0.0, 0.0]:
                node["rot"] = tr["rot"]
            if mb_list:
                node["components"] = mb_list
            if tr["children"]:
                node["children"] = [build_node(c) for c in tr["children"] if c in transforms]
            return node

        root_tree = build_node(go_to_tr[root_go_pid]) if root_go_pid in go_to_tr else None
        rel_json = rpath[len(args.prefix.lower()):].lstrip("/") + ".json"
        dest = out_dir / rel_json
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_text(
            json.dumps({"resource_path": rpath, "backing_file": backing, "root": root_tree}, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
        manifest_items.append({"resource_path": rpath, "file": rel_json, "backing_file": backing, "game_objects": len(game_objects)})
        stats["prefabs"] += 1

    dt = time.perf_counter() - t0
    ok_pct = (stats["mb_exact_ok"] / max(1, stats["mb_total"])) * 100.0
    summary = {
        "apk": apk_path.name,
        "prefix": args.prefix,
        "prefabs_exported": stats["prefabs"],
        "monobehaviours_total": stats["mb_total"],
        "monobehaviours_exact_typetree_ok": stats["mb_exact_ok"],
        "monobehaviours_exact_pct": round(ok_pct, 2),
        "top_parsed_classes": class_ok.most_common(20),
        "top_unparsed_classes": class_fail.most_common(15),
        "prefabs": manifest_items,
    }
    (out_dir / "_ui_typetree_manifest.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"[dump_ui_typetree] Exported {stats['prefabs']} UI prefabs -> {out_dir} in {dt:.2f}s")
    print(f"  MonoBehaviour exact TypeTree deserialization: {stats['mb_exact_ok']}/{stats['mb_total']} ({ok_pct:.2f}%)")
    if class_fail:
        print(f"  Top remaining partial/unparsed classes: {class_fail.most_common(8)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
