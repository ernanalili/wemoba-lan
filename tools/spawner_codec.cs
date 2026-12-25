using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using MobaResDBMeta;
using tsf4g_tdr_csharp;

/// <summary>
/// Lossless bidirectional codec for WeMOBA Big-Endian TDR spawner binaries
/// (`GroupSpawnDesc` & `MobaPveConfig`) backed directly by the game's own
/// `Assembly-CSharp-firstpass.dll` unpack()/pack() implementations.
///
/// Modes:
///   decode <inDir> <outJsonDir>   (batch-decodes *.bin files listed in manifest.txt)
///   encode <inJson> <outBin>      (encodes an editable spawner JSON back to native .bytes)
/// </summary>
public static class SpawnerCodec
{
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length >= 3 && args[0] == "decode-batch")
            {
                return RunDecodeBatch(args[1], args[2]);
            }
            if (args.Length >= 3 && args[0] == "encode")
            {
                return RunEncodeOne(args[1], args[2]);
            }
            if (args.Length >= 3 && args[0] == "verify-batch")
            {
                return RunVerifyBatch(args[1], args[2]);
            }
            Console.Error.WriteLine("Usage: SpawnerCodec.exe decode-batch|verify-batch <manifestTsv> <outDir> | encode <inJson> <outBin>");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[SpawnerCodec] FATAL: " + ex);
            return 1;
        }
    }

    private static int RunDecodeBatch(string manifestTsv, string outDir)
    {
        Directory.CreateDirectory(outDir);
        string[] lines = File.ReadAllLines(manifestTsv, Encoding.UTF8);
        int okGroup = 0, okPve = 0, failed = 0;
        foreach (string line in lines)
        {
            if (string.IsNullOrEmpty(line)) continue;
            string[] parts = line.Split('\t');
            string key = parts[0];
            string binPath = parts[1];
            string hint = parts.Length > 2 ? parts[2] : "auto";
            byte[] raw = File.ReadAllBytes(binPath);

            object decoded;
            string schemaName;
            int usedSize;
            if (!TryDecode(raw, hint, out schemaName, out decoded, out usedSize))
            {
                failed++;
                Console.Error.WriteLine("  [DECODE FAIL] " + key + " (" + raw.Length + " B)");
                continue;
            }
            if (schemaName == "GroupSpawnDesc") okGroup++; else okPve++;

            byte[] trailing = new byte[raw.Length - usedSize];
            if (trailing.Length > 0) Buffer.BlockCopy(raw, usedSize, trailing, 0, trailing.Length);

            var root = new Dictionary<string, object>();
            root["format"] = "wemoba-spawner-editable-v1";
            root["key"] = key;
            root["schema_class"] = schemaName;
            root["orig_bytes"] = raw.Length;
            root["used_bytes"] = usedSize;
            root["trailing_b64"] = trailing.Length > 0 ? Convert.ToBase64String(trailing) : "";
            root["data"] = ToJsonObject(decoded);

            string outFile = Path.Combine(outDir, key.Replace('/', Path.DirectorySeparatorChar) + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(outFile));
            File.WriteAllText(outFile, MiniJson.Serialize(root), new UTF8Encoding(false));
        }
        Console.WriteLine("[SpawnerCodec] Decoded GroupSpawnDesc=" + okGroup + ", MobaPveConfig=" + okPve + ", legacy_unreadable=" + failed);
        return (okGroup + okPve) > 0 ? 0 : 1;
    }

    private static int RunVerifyBatch(string manifestTsv, string tmpDir)
    {
        string[] lines = File.ReadAllLines(manifestTsv, Encoding.UTF8);
        int exact = 0, mismatch = 0, legacyUnreadable = 0;
        long totalBytes = 0;
        foreach (string line in lines)
        {
            if (string.IsNullOrEmpty(line)) continue;
            string[] parts = line.Split('\t');
            string key = parts[0];
            string binPath = parts[1];
            string hint = parts.Length > 2 ? parts[2] : "auto";
            byte[] raw = File.ReadAllBytes(binPath);
            totalBytes += raw.Length;

            object decoded;
            string schemaName;
            int usedSize;
            if (!TryDecode(raw, hint, out schemaName, out decoded, out usedSize))
            {
                legacyUnreadable++;
                continue;
            }
            string json = MiniJson.Serialize(ToJsonObject(decoded));
            object parsed = MiniJson.Deserialize(json);
            byte[] trailing = new byte[raw.Length - usedSize];
            if (trailing.Length > 0) Buffer.BlockCopy(raw, usedSize, trailing, 0, trailing.Length);

            byte[] rebuilt = EncodeObject(schemaName, parsed, trailing);
            if (!BytesEqual(raw, rebuilt))
            {
                mismatch++;
                Console.Error.WriteLine("  [VERIFY MISMATCH] " + key + " (" + schemaName + "): orig=" + raw.Length + " rebuilt=" + rebuilt.Length);
                continue;
            }
            exact++;
        }
        Console.WriteLine("[SpawnerCodec ROUND-TRIP] exact=" + exact + ", mismatch=" + mismatch + ", legacy_unreadable=" + legacyUnreadable + ", totalBytes=" + totalBytes);
        return mismatch == 0 ? 0 : 1;
    }

    private static int RunEncodeOne(string inJson, string outBin)
    {
        var root = (Dictionary<string, object>)MiniJson.Deserialize(File.ReadAllText(inJson, Encoding.UTF8));
        string schemaName = (string)root["schema_class"];
        string trailingB64 = root.ContainsKey("trailing_b64") && root["trailing_b64"] != null ? (string)root["trailing_b64"] : "";
        byte[] trailing = trailingB64.Length > 0 ? Convert.FromBase64String(trailingB64) : new byte[0];
        byte[] outBytes = EncodeObject(schemaName, root["data"], trailing);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outBin)));
        File.WriteAllBytes(outBin, outBytes);
        Console.WriteLine("[SpawnerCodec] Encoded " + schemaName + " -> " + outBin + " (" + outBytes.Length + " bytes)");
        return 0;
    }

    private static bool TryDecode(byte[] raw, string hint, out string schemaName, out object obj, out int usedSize)
    {
        int gUsed = 0;
        byte[] gBuf = raw;
        GroupSpawnDesc gDesc = new GroupSpawnDesc();
        TdrError.ErrorType gErr = gDesc.unpack(ref gBuf, gBuf.Length, ref gUsed, 1u);

        int pUsed = 0;
        byte[] pBuf = raw;
        MobaPveConfig pDesc = new MobaPveConfig();
        TdrError.ErrorType pErr = pDesc.unpack(ref pBuf, pBuf.Length, ref pUsed, 1u);

        bool gOk = (gErr == TdrError.ErrorType.TDR_NO_ERROR && gUsed > 0 && gUsed <= raw.Length);
        bool pOk = (pErr == TdrError.ErrorType.TDR_NO_ERROR && pUsed > 0 && pUsed <= raw.Length);

        if (gOk && pOk)
        {
            if (hint == "GroupSpawnDesc") { schemaName = "GroupSpawnDesc"; obj = gDesc; usedSize = gUsed; return true; }
            if (hint == "MobaPveConfig") { schemaName = "MobaPveConfig"; obj = pDesc; usedSize = pUsed; return true; }
            if (gUsed >= pUsed) { schemaName = "GroupSpawnDesc"; obj = gDesc; usedSize = gUsed; return true; }
            schemaName = "MobaPveConfig"; obj = pDesc; usedSize = pUsed; return true;
        }
        if (gOk) { schemaName = "GroupSpawnDesc"; obj = gDesc; usedSize = gUsed; return true; }
        if (pOk) { schemaName = "MobaPveConfig"; obj = pDesc; usedSize = pUsed; return true; }

        Console.Error.WriteLine("    diag: len=" + raw.Length + " GroupSpawnDesc=" + gErr + "(used=" + gUsed + ") MobaPveConfig=" + pErr + "(used=" + pUsed + ")");
        schemaName = null; obj = null; usedSize = 0;
        return false;
    }

    private static byte[] EncodeObject(string schemaName, object dataObj, byte[] trailing)
    {
        Type t = schemaName == "GroupSpawnDesc" ? typeof(GroupSpawnDesc) : typeof(MobaPveConfig);
        object inst = FromJsonObject(t, dataObj);
        byte[] buf = new byte[Math.Max(2 * 1024 * 1024, 1024 * 1024)];
        int used = 0;
        TdrError.ErrorType err;
        if (schemaName == "GroupSpawnDesc")
            err = ((GroupSpawnDesc)inst).pack(ref buf, buf.Length, ref used, 1u);
        else
            err = ((MobaPveConfig)inst).pack(ref buf, buf.Length, ref used, 1u);
        if (err != TdrError.ErrorType.TDR_NO_ERROR)
            throw new InvalidOperationException(schemaName + ".pack failed: " + err);
        byte[] finalOut = new byte[used + trailing.Length];
        Buffer.BlockCopy(buf, 0, finalOut, 0, used);
        if (trailing.Length > 0) Buffer.BlockCopy(trailing, 0, finalOut, used, trailing.Length);
        return finalOut;
    }

    private static bool BytesEqual(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static object ToJsonObject(object val)
    {
        if (val == null) return null;
        Type t = val.GetType();
        if (t == typeof(byte[]))
        {
            // TDR C-string fixed byte[] -> UTF-8 string (up to NUL) + preserve clean text
            byte[] bs = (byte[])val;
            int nul = Array.IndexOf<byte>(bs, 0);
            int len = nul >= 0 ? nul : bs.Length;
            bool dirtyTail = false;
            if (nul >= 0)
            {
                for (int i = nul + 1; i < bs.Length; i++) if (bs[i] != 0) { dirtyTail = true; break; }
            }
            if (!dirtyTail)
                return Encoding.UTF8.GetString(bs, 0, len);
            var rawWrap = new Dictionary<string, object>();
            rawWrap["__raw_b64__"] = Convert.ToBase64String(bs);
            return rawWrap;
        }
        if (t.IsPrimitive || t == typeof(string)) return val;
        if (t.IsArray)
        {
            Array arr = (Array)val;
            var list = new List<object>(arr.Length);
            for (int i = 0; i < arr.Length; i++) list.Add(ToJsonObject(arr.GetValue(i)));
            return list;
        }
        var dict = new Dictionary<string, object>();
        FieldInfo[] fis = t.GetFields(BindingFlags.Public | BindingFlags.Instance);
        int prevCountVal = -1;
        for (int idx = 0; idx < fis.Length; idx++)
        {
            FieldInfo fi = fis[idx];
            if (fi.IsLiteral || fi.IsStatic) continue;
            object fv = fi.GetValue(val);
            if (fi.FieldType.IsArray && fi.FieldType != typeof(byte[]) && fv != null)
            {
                Array arr = (Array)fv;
                int minTake = prevCountVal >= 0 ? Math.Min(prevCountVal, arr.Length) : 0;
                int lastNonDefault = minTake - 1;
                for (int i = arr.Length - 1; i >= minTake; i--)
                {
                    if (!IsDefaultValue(arr.GetValue(i)))
                    {
                        lastNonDefault = i;
                        break;
                    }
                }
                int take = lastNonDefault + 1;
                var list = new List<object>(take);
                for (int i = 0; i < take; i++) list.Add(ToJsonObject(arr.GetValue(i)));
                dict[fi.Name] = list;
                prevCountVal = -1;
                continue;
            }
            dict[fi.Name] = ToJsonObject(fv);
            string fn = fi.Name;
            if ((fi.FieldType == typeof(int) || fi.FieldType == typeof(uint) || fi.FieldType == typeof(short) || fi.FieldType == typeof(byte)) &&
                (fn.EndsWith("Cnt") || fn.EndsWith("Num") || fn.EndsWith("Count")))
            {
                prevCountVal = Convert.ToInt32(fv, CultureInfo.InvariantCulture);
            }
            else
            {
                prevCountVal = -1;
            }
        }
        return dict;
    }

    private static bool IsDefaultValue(object val)
    {
        if (val == null) return true;
        Type t = val.GetType();
        if (t == typeof(byte[]))
        {
            byte[] bs = (byte[])val;
            for (int i = 0; i < bs.Length; i++) if (bs[i] != 0) return false;
            return true;
        }
        if (t == typeof(string)) return ((string)val).Length == 0;
        if (t == typeof(bool)) return !((bool)val);
        if (t.IsPrimitive) return Convert.ToDouble(val, CultureInfo.InvariantCulture) == 0.0;
        if (t.IsArray)
        {
            Array arr = (Array)val;
            for (int i = 0; i < arr.Length; i++) if (!IsDefaultValue(arr.GetValue(i))) return false;
            return true;
        }
        foreach (FieldInfo fi in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (fi.IsLiteral || fi.IsStatic) continue;
            if (!IsDefaultValue(fi.GetValue(val))) return false;
        }
        return true;
    }

    private static object FromJsonObject(Type t, object jv)
    {
        if (jv == null) return null;
        if (t == typeof(byte[]))
        {
            if (jv is Dictionary<string, object>)
            {
                var d = (Dictionary<string, object>)jv;
                return Convert.FromBase64String((string)d["__raw_b64__"]);
            }
            string s = Convert.ToString(jv, CultureInfo.InvariantCulture);
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            byte[] withNul = new byte[utf8.Length + 1];
            Buffer.BlockCopy(utf8, 0, withNul, 0, utf8.Length);
            return withNul;
        }
        if (t == typeof(string)) return Convert.ToString(jv, CultureInfo.InvariantCulture);
        if (t == typeof(bool)) return Convert.ToBoolean(jv, CultureInfo.InvariantCulture);
        if (t == typeof(sbyte)) return Convert.ToSByte(jv, CultureInfo.InvariantCulture);
        if (t == typeof(byte)) return Convert.ToByte(jv, CultureInfo.InvariantCulture);
        if (t == typeof(short)) return Convert.ToInt16(jv, CultureInfo.InvariantCulture);
        if (t == typeof(ushort)) return Convert.ToUInt16(jv, CultureInfo.InvariantCulture);
        if (t == typeof(int)) return Convert.ToInt32(jv, CultureInfo.InvariantCulture);
        if (t == typeof(uint)) return Convert.ToUInt32(jv, CultureInfo.InvariantCulture);
        if (t == typeof(long)) return Convert.ToInt64(jv, CultureInfo.InvariantCulture);
        if (t == typeof(ulong)) return Convert.ToUInt64(jv, CultureInfo.InvariantCulture);
        if (t == typeof(float)) return Convert.ToSingle(jv, CultureInfo.InvariantCulture);
        if (t == typeof(double)) return Convert.ToDouble(jv, CultureInfo.InvariantCulture);
        if (t.IsArray)
        {
            var list = (List<object>)jv;
            Type et = t.GetElementType();
            Array arr = Array.CreateInstance(et, list.Count);
            for (int i = 0; i < list.Count; i++) arr.SetValue(FromJsonObject(et, list[i]), i);
            return arr;
        }
        object inst = Activator.CreateInstance(t);
        var map = (Dictionary<string, object>)jv;
        foreach (FieldInfo fi in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (fi.IsLiteral || fi.IsStatic) continue;
            if (!map.ContainsKey(fi.Name)) continue;
            object fieldVal = map[fi.Name];
            if (fi.FieldType == typeof(byte[]) && fieldVal is string)
            {
                // Preserve exact fixed-buffer length preallocated by TDR constructor
                byte[] existing = fi.GetValue(inst) as byte[];
                byte[] utf8 = Encoding.UTF8.GetBytes((string)fieldVal);
                int targetLen = existing != null && existing.Length > utf8.Length ? existing.Length : utf8.Length + 1;
                byte[] fixedBuf = new byte[targetLen];
                Buffer.BlockCopy(utf8, 0, fixedBuf, 0, utf8.Length);
                fi.SetValue(inst, fixedBuf);
            }
            else if (fi.FieldType.IsArray && fi.FieldType != typeof(byte[]) && fieldVal is List<object>)
            {
                var list = (List<object>)fieldVal;
                Array existing = fi.GetValue(inst) as Array;
                Type et = fi.FieldType.GetElementType();
                int targetLen = Math.Max(existing != null ? existing.Length : 0, list.Count);
                Array arr = Array.CreateInstance(et, targetLen);
                for (int i = 0; i < list.Count; i++) arr.SetValue(FromJsonObject(et, list[i]), i);
                if (!et.IsValueType && et != typeof(string))
                {
                    for (int i = list.Count; i < targetLen; i++) arr.SetValue(Activator.CreateInstance(et), i);
                }
                fi.SetValue(inst, arr);
            }
            else
            {
                fi.SetValue(inst, FromJsonObject(fi.FieldType, fieldVal));
            }
        }
        return inst;
    }

    // Minimal zero-dependency RFC 8259 JSON parser/serializer
    private static class MiniJson
    {
        public static string Serialize(object obj)
        {
            var sb = new StringBuilder(4096);
            WriteVal(sb, obj, 0);
            return sb.ToString();
        }

        private static void WriteVal(StringBuilder sb, object obj, int indent)
        {
            if (obj == null) { sb.Append("null"); return; }
            if (obj is bool) { sb.Append(((bool)obj) ? "true" : "false"); return; }
            if (obj is string) { WriteStr(sb, (string)obj); return; }
            if (obj is sbyte || obj is byte || obj is short || obj is ushort || obj is int || obj is uint || obj is long || obj is ulong)
            {
                sb.Append(Convert.ToString(obj, CultureInfo.InvariantCulture)); return;
            }
            if (obj is float) { sb.Append(((float)obj).ToString("R", CultureInfo.InvariantCulture)); return; }
            if (obj is double) { sb.Append(((double)obj).ToString("R", CultureInfo.InvariantCulture)); return; }
            if (obj is Dictionary<string, object>)
            {
                var d = (Dictionary<string, object>)obj;
                sb.Append('{');
                bool first = true;
                foreach (var kv in d)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteStr(sb, kv.Key);
                    sb.Append(':');
                    WriteVal(sb, kv.Value, indent + 1);
                }
                sb.Append('}');
                return;
            }
            if (obj is IList)
            {
                var l = (IList)obj;
                sb.Append('[');
                for (int i = 0; i < l.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteVal(sb, l[i], indent + 1);
                }
                sb.Append(']');
                return;
            }
            WriteStr(sb, obj.ToString());
        }

        private static void WriteStr(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        public static object Deserialize(string json)
        {
            int idx = 0;
            return ParseVal(json, ref idx);
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
        }

        private static object ParseVal(string s, ref int i)
        {
            SkipWs(s, ref i);
            char c = s[i];
            if (c == '{') return ParseObj(s, ref i);
            if (c == '[') return ParseArr(s, ref i);
            if (c == '"') return ParseStr(s, ref i);
            if (c == 't') { i += 4; return true; }
            if (c == 'f') { i += 5; return false; }
            if (c == 'n') { i += 4; return null; }
            int start = i;
            while (i < s.Length && "0123456789-+eE.".IndexOf(s[i]) >= 0) i++;
            string num = s.Substring(start, i - start);
            if (num.IndexOf('.') >= 0 || num.IndexOf('e') >= 0 || num.IndexOf('E') >= 0)
                return double.Parse(num, CultureInfo.InvariantCulture);
            long lv;
            if (long.TryParse(num, NumberStyles.Integer, CultureInfo.InvariantCulture, out lv)) return lv;
            return ulong.Parse(num, CultureInfo.InvariantCulture);
        }

        private static Dictionary<string, object> ParseObj(string s, ref int i)
        {
            var d = new Dictionary<string, object>();
            i++; SkipWs(s, ref i);
            if (s[i] == '}') { i++; return d; }
            while (true)
            {
                SkipWs(s, ref i);
                string k = ParseStr(s, ref i);
                SkipWs(s, ref i); i++; // ':'
                d[k] = ParseVal(s, ref i);
                SkipWs(s, ref i);
                if (s[i] == '}') { i++; return d; }
                i++; // ','
            }
        }

        private static List<object> ParseArr(string s, ref int i)
        {
            var l = new List<object>();
            i++; SkipWs(s, ref i);
            if (s[i] == ']') { i++; return l; }
            while (true)
            {
                l.Add(ParseVal(s, ref i));
                SkipWs(s, ref i);
                if (s[i] == ']') { i++; return l; }
                i++; // ','
            }
        }

        private static string ParseStr(string s, ref int i)
        {
            i++; // '"'
            var sb = new StringBuilder();
            while (s[i] != '"')
            {
                char c = s[i++];
                if (c == '\\')
                {
                    char e = s[i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                            i += 4;
                            break;
                    }
                }
                else sb.Append(c);
            }
            i++; // '"'
            return sb.ToString();
        }
    }
}
