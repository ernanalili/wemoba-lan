// build_xref_db.cs
// Offline static IL XRef indexer for Unity / Mono assemblies (Assembly-CSharp & Assembly-CSharp-firstpass).
//
// Compile:
//   /opt/homebrew/bin/mcs tools/build_xref_db.cs \
//     -r:Mono.Data.Sqlite.dll -r:System.Data.dll \
//     -r:System.IO.Compression.dll -r:System.IO.Compression.FileSystem.dll \
//     -r:/opt/homebrew/Cellar/mono/6.14.1/lib/mono/gac/Mono.Cecil/0.11.1.0__0738eb9f132ed756/Mono.Cecil.dll \
//     -out:/tmp/build_xref_db.exe
//
// Run (from wemoba-lan/):
//   /opt/homebrew/bin/mono /tmp/build_xref_db.exe

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Data.Sqlite;

namespace WeMoba.XRef
{
    internal sealed class ApkMemoryAssemblyResolver : BaseAssemblyResolver
    {
        private readonly Dictionary<string, byte[]> _dllBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, AssemblyDefinition> _loaded = new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);

        public void AddDllBytes(string simpleName, byte[] bytes)
        {
            _dllBytes[simpleName] = bytes;
        }

        public void RegisterLoaded(string simpleName, AssemblyDefinition asm)
        {
            _loaded[simpleName] = asm;
        }

        public AssemblyDefinition LoadOrGet(string simpleName)
        {
            AssemblyDefinition existing;
            if (_loaded.TryGetValue(simpleName, out existing))
                return existing;

            byte[] raw;
            if (!_dllBytes.TryGetValue(simpleName, out raw))
                return null;

            var ms = new MemoryStream(raw, false);
            var rp = new ReaderParameters
            {
                AssemblyResolver = this,
                ReadSymbols = false,
                ReadingMode = ReadingMode.Deferred
            };
            var asm = AssemblyDefinition.ReadAssembly(ms, rp);
            _loaded[simpleName] = asm;
            return asm;
        }

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            if (name == null)
                throw new ArgumentNullException("name");
            var asm = LoadOrGet(name.Name);
            if (asm != null)
                return asm;
            return base.Resolve(name, parameters);
        }
    }

    internal sealed class BatchInserter : IDisposable
    {
        private readonly SqliteConnection _conn;
        private readonly SqliteTransaction _tx;
        private readonly string _table;
        private readonly string[] _cols;
        private readonly int _batchRows;
        private readonly int _colCount;
        private readonly SqliteCommand _batchCmd;
        private readonly SqliteParameter[] _batchParams;
        private readonly object[] _buffer;
        private int _bufferedRows;
        public long TotalInserted { get; private set; }

        public BatchInserter(SqliteConnection conn, SqliteTransaction tx, string table, string[] cols, int batchRows)
        {
            _conn = conn;
            _tx = tx;
            _table = table;
            _cols = cols;
            _colCount = cols.Length;
            _batchRows = batchRows;
            _buffer = new object[_batchRows * _colCount];

            _batchCmd = BuildCommand(_batchRows, out _batchParams);
        }

        private SqliteCommand BuildCommand(int rows, out SqliteParameter[] parameters)
        {
            var sb = new StringBuilder();
            sb.Append("INSERT INTO ").Append(_table).Append(" (");
            for (int c = 0; c < _colCount; c++)
            {
                if (c > 0) sb.Append(',');
                sb.Append(_cols[c]);
            }
            sb.Append(") VALUES ");

            parameters = new SqliteParameter[rows * _colCount];
            var cmd = _conn.CreateCommand();
            cmd.Transaction = _tx;

            int pIdx = 0;
            for (int r = 0; r < rows; r++)
            {
                if (r > 0) sb.Append(',');
                sb.Append('(');
                for (int c = 0; c < _colCount; c++)
                {
                    if (c > 0) sb.Append(',');
                    string pName = "@p" + pIdx.ToString(CultureInfo.InvariantCulture);
                    sb.Append(pName);
                    var p = cmd.CreateParameter();
                    p.ParameterName = pName;
                    cmd.Parameters.Add(p);
                    parameters[pIdx] = p;
                    pIdx++;
                }
                sb.Append(')');
            }
            sb.Append(';');
            cmd.CommandText = sb.ToString();
            cmd.Prepare();
            return cmd;
        }

        public void AddRow(params object[] values)
        {
            int baseIdx = _bufferedRows * _colCount;
            for (int c = 0; c < _colCount; c++)
            {
                _buffer[baseIdx + c] = values[c] ?? DBNull.Value;
            }
            _bufferedRows++;
            if (_bufferedRows == _batchRows)
            {
                FlushFullBatch();
            }
        }

        private void FlushFullBatch()
        {
            int total = _batchRows * _colCount;
            for (int i = 0; i < total; i++)
            {
                _batchParams[i].Value = _buffer[i];
            }
            _batchCmd.ExecuteNonQuery();
            TotalInserted += _batchRows;
            _bufferedRows = 0;
        }

        public void Flush()
        {
            if (_bufferedRows == 0)
                return;
            if (_bufferedRows == _batchRows)
            {
                FlushFullBatch();
                return;
            }

            SqliteParameter[] remParams;
            using (var remCmd = BuildCommand(_bufferedRows, out remParams))
            {
                int total = _bufferedRows * _colCount;
                for (int i = 0; i < total; i++)
                {
                    remParams[i].Value = _buffer[i];
                }
                remCmd.ExecuteNonQuery();
            }
            TotalInserted += _bufferedRows;
            _bufferedRows = 0;
        }

        public void Dispose()
        {
            Flush();
            _batchCmd.Dispose();
        }
    }

    internal static class Program
    {
        private static int Main(string[] args)
        {
            var swTotal = Stopwatch.StartNew();

            string apkPath = null;
            string csDir = null;
            string outDbPath = null;
            var extraDllPaths = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--apk" && i + 1 < args.Length) apkPath = args[++i];
                else if (a == "--cs-dir" && i + 1 < args.Length) csDir = args[++i];
                else if (a == "--out" && i + 1 < args.Length) outDbPath = args[++i];
                else if (a == "--dll" && i + 1 < args.Length) extraDllPaths.Add(args[++i]);
                else if (a == "-h" || a == "--help")
                {
                    PrintUsage();
                    return 0;
                }
            }

            string cwd = Directory.GetCurrentDirectory();
            if (string.IsNullOrEmpty(apkPath))
            {
                string cand1 = Path.GetFullPath(Path.Combine(cwd, "../game-adventure-v55-merged-a16.apk"));
                string cand2 = "/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk";
                apkPath = File.Exists(cand1) ? cand1 : cand2;
            }
            if (string.IsNullOrEmpty(csDir))
            {
                string cand1 = Path.GetFullPath(Path.Combine(cwd, "ref-decompiled-cs"));
                string cand2 = "/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-decompiled-cs";
                csDir = Directory.Exists(cand1) ? cand1 : cand2;
            }
            if (string.IsNullOrEmpty(outDbPath))
            {
                string candDir = Directory.Exists(Path.Combine(cwd, "tools")) ? cwd : "/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan";
                outDbPath = Path.Combine(candDir, "ref-xref.sqlite");
            }

            Console.WriteLine("[XRef] APK source   : " + apkPath);
            Console.WriteLine("[XRef] CS source dir: " + csDir);
            Console.WriteLine("[XRef] Output SQLite: " + outDbPath);

            // 1. Index existing decompiled .cs relative paths for exact file resolution
            var swStep = Stopwatch.StartNew();
            var csPathExact = new HashSet<string>(StringComparer.Ordinal);
            var csPathIgnoreCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(csDir))
            {
                foreach (string fullFile in Directory.GetFiles(csDir, "*.cs", SearchOption.AllDirectories))
                {
                    string relInside = fullFile.Substring(csDir.TrimEnd('/', '\\').Length + 1).Replace('\\', '/');
                    string canonical = "ref-decompiled-cs/" + relInside;
                    csPathExact.Add(canonical);
                    if (!csPathIgnoreCase.ContainsKey(canonical))
                        csPathIgnoreCase[canonical] = canonical;
                }
            }
            Console.WriteLine(string.Format("[XRef] Scanned {0} .cs files in {1:F2}s", csPathExact.Count, swStep.Elapsed.TotalSeconds));

            // 2. Load managed DLLs from APK (or explicit --dll paths)
            swStep.Restart();
            var resolver = new ApkMemoryAssemblyResolver();
            var targetAssemblyNames = new List<string>();

            if (extraDllPaths.Count > 0)
            {
                foreach (string dllPath in extraDllPaths)
                {
                    string name = Path.GetFileNameWithoutExtension(dllPath);
                    resolver.AddDllBytes(name, File.ReadAllBytes(dllPath));
                    targetAssemblyNames.Add(name);
                }
            }
            else
            {
                if (!File.Exists(apkPath))
                {
                    Console.Error.WriteLine("[XRef] ERROR: APK not found: " + apkPath);
                    return 1;
                }
                using (var zip = ZipFile.OpenRead(apkPath))
                {
                    foreach (var entry in zip.Entries)
                    {
                        if (!entry.FullName.StartsWith("assets/bin/Data/Managed/", StringComparison.OrdinalIgnoreCase) ||
                            !entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string simpleName = Path.GetFileNameWithoutExtension(entry.Name);
                        byte[] buf = new byte[entry.Length];
                        using (var es = entry.Open())
                        {
                            int offset = 0;
                            while (offset < buf.Length)
                            {
                                int read = es.Read(buf, offset, buf.Length - offset);
                                if (read <= 0) break;
                                offset += read;
                            }
                        }
                        resolver.AddDllBytes(simpleName, buf);
                    }
                }
                targetAssemblyNames.Add("Assembly-CSharp-firstpass");
                targetAssemblyNames.Add("Assembly-CSharp");
            }

            var targetAssemblies = new List<AssemblyDefinition>();
            foreach (string asmName in targetAssemblyNames)
            {
                var asm = resolver.LoadOrGet(asmName);
                if (asm == null)
                {
                    Console.Error.WriteLine("[XRef] ERROR: Target assembly missing: " + asmName);
                    return 1;
                }
                targetAssemblies.Add(asm);
            }
            Console.WriteLine(string.Format("[XRef] Loaded assemblies into Cecil in {0:F2}s", swStep.Elapsed.TotalSeconds));

            // 3. Pass 1: Collect all TypeDefinitions, MethodDefinitions, FieldDefinitions and assign IDs
            swStep.Restart();
            var allTypes = new List<TypeRecord>();
            var typeDefToId = new Dictionary<TypeDefinition, int>();
            var methodDefToId = new Dictionary<MethodDefinition, int>();
            var methodSigToId = new Dictionary<string, int>(StringComparer.Ordinal);
            var fieldDefToId = new Dictionary<FieldDefinition, int>();
            var fieldSigToId = new Dictionary<string, int>(StringComparer.Ordinal);

            int nextTypeId = 1;
            int nextMethodId = 1;
            int nextFieldId = 1;

            foreach (var asm in targetAssemblies)
            {
                string asmSimple = asm.Name.Name;
                foreach (var module in asm.Modules)
                {
                    foreach (var td in EnumerateAllTypes(module))
                    {
                        int typeId = nextTypeId++;
                        typeDefToId[td] = typeId;

                        TypeDefinition rootType = GetRootType(td);
                        string rootShort = StripArity(rootType.Name);
                        string shortName = BuildShortTypeName(td);
                        string csPath = ResolveCsPath(asmSimple, rootType, csPathExact, csPathIgnoreCase);
                        string kind = GetTypeKind(td);
                        string baseType = td.BaseType != null ? td.BaseType.FullName : "";
                        string ifaces = "";
                        if (td.HasInterfaces)
                        {
                            var sbIf = new StringBuilder();
                            for (int i = 0; i < td.Interfaces.Count; i++)
                            {
                                if (i > 0) sbIf.Append(',');
                                sbIf.Append(td.Interfaces[i].InterfaceType.FullName);
                            }
                            ifaces = sbIf.ToString();
                        }

                        var rec = new TypeRecord
                        {
                            Id = typeId,
                            Def = td,
                            AssemblyName = asmSimple,
                            Namespace = td.Namespace ?? "",
                            ShortName = shortName,
                            RootShortName = rootShort,
                            FullName = td.FullName,
                            Kind = kind,
                            BaseType = baseType,
                            Interfaces = ifaces,
                            CsPath = csPath
                        };
                        allTypes.Add(rec);

                        if (td.HasFields)
                        {
                            for (int i = 0; i < td.Fields.Count; i++)
                            {
                                var fd = td.Fields[i];
                                int fid = nextFieldId++;
                                fieldDefToId[fd] = fid;
                                if (!fieldSigToId.ContainsKey(fd.FullName))
                                    fieldSigToId[fd.FullName] = fid;
                            }
                        }

                        if (td.HasMethods)
                        {
                            for (int i = 0; i < td.Methods.Count; i++)
                            {
                                var md = td.Methods[i];
                                int mid = nextMethodId++;
                                methodDefToId[md] = mid;
                                if (!methodSigToId.ContainsKey(md.FullName))
                                    methodSigToId[md.FullName] = mid;
                            }
                        }
                    }
                }
            }

            Console.WriteLine(string.Format(
                "[XRef] Pass 1 indexed {0} types, {1} methods, {2} fields in {3:F2}s",
                allTypes.Count, nextMethodId - 1, nextFieldId - 1, swStep.Elapsed.TotalSeconds));

            // 4. Initialize SQLite database & bulk insert in single transaction
            swStep.Restart();
            if (File.Exists(outDbPath))
                File.Delete(outDbPath);

            long totalTypes = 0;
            long totalMethods = 0;
            long totalFields = 0;
            long totalCalls = 0;
            long totalFieldRefs = 0;
            long totalStringRefs = 0;

            string connStr = "Data Source=" + outDbPath + ";Version=3;Pooling=False;";
            using (var conn = new SqliteConnection(connStr))
            {
                conn.Open();
                ExecSql(conn, @"
                    PRAGMA page_size = 4096;
                    PRAGMA synchronous = OFF;
                    PRAGMA journal_mode = MEMORY;
                    PRAGMA temp_store = MEMORY;
                    PRAGMA cache_size = -250000;
                    PRAGMA locking_mode = EXCLUSIVE;

                    CREATE TABLE meta (
                        key TEXT PRIMARY KEY,
                        value TEXT NOT NULL
                    );

                    CREATE TABLE types (
                        id INTEGER PRIMARY KEY,
                        assembly TEXT NOT NULL,
                        namespace TEXT NOT NULL,
                        name TEXT NOT NULL,
                        root_name TEXT NOT NULL,
                        full_name TEXT NOT NULL,
                        kind TEXT NOT NULL,
                        base_type TEXT NOT NULL,
                        interfaces TEXT NOT NULL,
                        cs_path TEXT NOT NULL
                    );

                    CREATE TABLE methods (
                        id INTEGER PRIMARY KEY,
                        type_id INTEGER NOT NULL,
                        type_full_name TEXT NOT NULL,
                        type_short_name TEXT NOT NULL,
                        root_type_short TEXT NOT NULL,
                        name TEXT NOT NULL,
                        enclosing_method TEXT NOT NULL,
                        signature TEXT NOT NULL,
                        return_type TEXT NOT NULL,
                        attrs TEXT NOT NULL,
                        il_size INTEGER NOT NULL,
                        cs_path TEXT NOT NULL
                    );

                    CREATE TABLE fields (
                        id INTEGER PRIMARY KEY,
                        type_id INTEGER NOT NULL,
                        type_full_name TEXT NOT NULL,
                        type_short_name TEXT NOT NULL,
                        root_type_short TEXT NOT NULL,
                        name TEXT NOT NULL,
                        field_type TEXT NOT NULL,
                        attrs TEXT NOT NULL,
                        const_value TEXT,
                        cs_path TEXT NOT NULL
                    );

                    CREATE TABLE call_refs (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        caller_method_id INTEGER NOT NULL,
                        il_offset INTEGER NOT NULL,
                        opcode TEXT NOT NULL,
                        callee_method_id INTEGER,
                        callee_type TEXT NOT NULL,
                        callee_type_short TEXT NOT NULL,
                        callee_name TEXT NOT NULL,
                        callee_sig TEXT NOT NULL
                    );

                    CREATE TABLE field_refs (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        caller_method_id INTEGER NOT NULL,
                        il_offset INTEGER NOT NULL,
                        opcode TEXT NOT NULL,
                        access_kind TEXT NOT NULL,
                        target_field_id INTEGER,
                        field_type_owner TEXT NOT NULL,
                        field_type_short TEXT NOT NULL,
                        field_name TEXT NOT NULL,
                        field_sig TEXT NOT NULL
                    );

                    CREATE TABLE string_refs (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        caller_method_id INTEGER,
                        owner_field_id INTEGER,
                        il_offset INTEGER NOT NULL,
                        ref_kind TEXT NOT NULL,
                        value TEXT NOT NULL,
                        sink_hint TEXT NOT NULL
                    );
                ");

                var methodRefResolveCache = new Dictionary<string, int>(StringComparer.Ordinal);
                var fieldRefResolveCache = new Dictionary<string, int>(StringComparer.Ordinal);

                using (var tx = conn.BeginTransaction())
                {
                    using (var insTypes = new BatchInserter(conn, tx, "types",
                        new[] { "id", "assembly", "namespace", "name", "root_name", "full_name", "kind", "base_type", "interfaces", "cs_path" }, 80))
                    using (var insMethods = new BatchInserter(conn, tx, "methods",
                        new[] { "id", "type_id", "type_full_name", "type_short_name", "root_type_short", "name", "enclosing_method", "signature", "return_type", "attrs", "il_size", "cs_path" }, 60))
                    using (var insFields = new BatchInserter(conn, tx, "fields",
                        new[] { "id", "type_id", "type_full_name", "type_short_name", "root_type_short", "name", "field_type", "attrs", "const_value", "cs_path" }, 80))
                    using (var insCalls = new BatchInserter(conn, tx, "call_refs",
                        new[] { "caller_method_id", "il_offset", "opcode", "callee_method_id", "callee_type", "callee_type_short", "callee_name", "callee_sig" }, 100))
                    using (var insFieldRefs = new BatchInserter(conn, tx, "field_refs",
                        new[] { "caller_method_id", "il_offset", "opcode", "access_kind", "target_field_id", "field_type_owner", "field_type_short", "field_name", "field_sig" }, 90))
                    using (var insStrings = new BatchInserter(conn, tx, "string_refs",
                        new[] { "caller_method_id", "owner_field_id", "il_offset", "ref_kind", "value", "sink_hint" }, 120))
                    {
                        for (int tIdx = 0; tIdx < allTypes.Count; tIdx++)
                        {
                            var tr = allTypes[tIdx];
                            var td = tr.Def;

                            insTypes.AddRow(
                                tr.Id,
                                tr.AssemblyName,
                                tr.Namespace,
                                tr.ShortName,
                                tr.RootShortName,
                                tr.FullName,
                                tr.Kind,
                                tr.BaseType,
                                tr.Interfaces,
                                tr.CsPath);

                            // Type-level custom attribute string arguments
                            if (td.HasCustomAttributes)
                            {
                                CollectCustomAttributeStrings(td.CustomAttributes, null, null, "type_attr:" + tr.FullName, insStrings);
                            }

                            // Fields
                            if (td.HasFields)
                            {
                                for (int f = 0; f < td.Fields.Count; f++)
                                {
                                    var fd = td.Fields[f];
                                    int fid = fieldDefToId[fd];
                                    string constStr = null;
                                    if (fd.HasConstant && fd.Constant != null)
                                    {
                                        constStr = Convert.ToString(fd.Constant, CultureInfo.InvariantCulture);
                                        if (fd.Constant is string)
                                        {
                                            insStrings.AddRow(
                                                null,
                                                fid,
                                                -1,
                                                "const_field",
                                                (string)fd.Constant,
                                                tr.ShortName + "::" + fd.Name);
                                        }
                                    }

                                    insFields.AddRow(
                                        fid,
                                        tr.Id,
                                        tr.FullName,
                                        tr.ShortName,
                                        tr.RootShortName,
                                        fd.Name,
                                        fd.FieldType.FullName,
                                        FormatFieldAttrs(fd),
                                        (object)constStr ?? DBNull.Value,
                                        tr.CsPath);

                                    if (fd.HasCustomAttributes)
                                    {
                                        CollectCustomAttributeStrings(fd.CustomAttributes, null, fid, "field_attr", insStrings);
                                    }
                                }
                            }

                            // Methods & IL bodies
                            if (td.HasMethods)
                            {
                                string typeEnclosingMethod = ExtractCompilerEnclosingMethod(td.Name);

                                for (int m = 0; m < td.Methods.Count; m++)
                                {
                                    var md = td.Methods[m];
                                    int mid = methodDefToId[md];
                                    int ilSize = md.HasBody ? md.Body.CodeSize : 0;
                                    string enclosing = !string.IsNullOrEmpty(typeEnclosingMethod)
                                        ? typeEnclosingMethod
                                        : ExtractCompilerEnclosingMethod(md.Name);

                                    insMethods.AddRow(
                                        mid,
                                        tr.Id,
                                        tr.FullName,
                                        tr.ShortName,
                                        tr.RootShortName,
                                        md.Name,
                                        enclosing,
                                        md.FullName,
                                        md.ReturnType.FullName,
                                        FormatMethodAttrs(md),
                                        ilSize,
                                        tr.CsPath);

                                    if (md.HasCustomAttributes)
                                    {
                                        CollectCustomAttributeStrings(md.CustomAttributes, mid, null, "method_attr", insStrings);
                                    }

                                    if (!md.HasBody)
                                        continue;

                                    var instrs = md.Body.Instructions;
                                    int icount = instrs.Count;
                                    for (int k = 0; k < icount; k++)
                                    {
                                        var ins = instrs[k];
                                        var code = ins.OpCode.Code;
                                        object operand = ins.Operand;

                                        if (code == Code.Ldstr)
                                        {
                                            string strVal = operand as string;
                                            if (strVal != null)
                                            {
                                                string sink = BuildStringSinkHint(instrs, k);
                                                insStrings.AddRow(mid, null, ins.Offset, "ldstr", strVal, sink);
                                            }
                                            continue;
                                        }

                                        var mr = operand as MethodReference;
                                        if (mr != null && (code == Code.Call || code == Code.Callvirt || code == Code.Newobj ||
                                                           code == Code.Ldftn || code == Code.Ldvirtftn || code == Code.Jmp))
                                        {
                                            MethodReference elemMr = mr.GetElementMethod();
                                            TypeReference declTr = mr.DeclaringType != null ? mr.DeclaringType.GetElementType() : elemMr.DeclaringType;
                                            string calleeTypeFull = declTr != null ? declTr.FullName : "";
                                            string calleeTypeShort = declTr != null ? BuildShortTypeRefName(declTr) : "";
                                            int resolvedCalleeId = ResolveMethodId(mr, elemMr, declTr, methodDefToId, methodSigToId, methodRefResolveCache);

                                            insCalls.AddRow(
                                                mid,
                                                ins.Offset,
                                                OpCodeShortName(code),
                                                resolvedCalleeId > 0 ? (object)resolvedCalleeId : DBNull.Value,
                                                calleeTypeFull,
                                                calleeTypeShort,
                                                elemMr.Name,
                                                mr.FullName);
                                            continue;
                                        }

                                        var fr = operand as FieldReference;
                                        if (fr != null && (code == Code.Ldfld || code == Code.Ldsfld ||
                                                           code == Code.Stfld || code == Code.Stsfld ||
                                                           code == Code.Ldflda || code == Code.Ldsflda ||
                                                           code == Code.Ldtoken))
                                        {
                                            TypeReference declTr = fr.DeclaringType != null ? fr.DeclaringType.GetElementType() : null;
                                            string ownerFull = declTr != null ? declTr.FullName : "";
                                            string ownerShort = declTr != null ? BuildShortTypeRefName(declTr) : "";
                                            int resolvedFieldId = ResolveFieldId(fr, declTr, fieldDefToId, fieldSigToId, fieldRefResolveCache);

                                            insFieldRefs.AddRow(
                                                mid,
                                                ins.Offset,
                                                OpCodeShortName(code),
                                                FieldAccessKind(code),
                                                resolvedFieldId > 0 ? (object)resolvedFieldId : DBNull.Value,
                                                ownerFull,
                                                ownerShort,
                                                fr.Name,
                                                fr.FullName);
                                        }
                                    }
                                }
                            }
                        }

                        insTypes.Flush();
                        insMethods.Flush();
                        insFields.Flush();
                        insCalls.Flush();
                        insFieldRefs.Flush();
                        insStrings.Flush();

                        totalTypes = insTypes.TotalInserted;
                        totalMethods = insMethods.TotalInserted;
                        totalFields = insFields.TotalInserted;
                        totalCalls = insCalls.TotalInserted;
                        totalFieldRefs = insFieldRefs.TotalInserted;
                        totalStringRefs = insStrings.TotalInserted;
                    }

                    tx.Commit();
                }

                Console.WriteLine(string.Format(
                    "[XRef] Pass 2 inserted rows in {0:F2}s (calls={1}, field_refs={2}, string_refs={3})",
                    swStep.Elapsed.TotalSeconds, totalCalls, totalFieldRefs, totalStringRefs));

                // 5. Build B-Tree indexes post-bulk-load for sub-millisecond lookups
                swStep.Restart();
                ExecSql(conn, @"
                    CREATE INDEX idx_types_name ON types(name);
                    CREATE INDEX idx_types_root_name ON types(root_name);
                    CREATE INDEX idx_types_full_name ON types(full_name);
                    CREATE INDEX idx_types_base_type ON types(base_type);

                    CREATE INDEX idx_methods_type_id ON methods(type_id);
                    CREATE INDEX idx_methods_name ON methods(name);
                    CREATE INDEX idx_methods_short_type_name ON methods(type_short_name, name);
                    CREATE INDEX idx_methods_root_type_name ON methods(root_type_short, name);
                    CREATE INDEX idx_methods_full_type_name ON methods(type_full_name, name);

                    CREATE INDEX idx_fields_type_id ON fields(type_id);
                    CREATE INDEX idx_fields_name ON fields(name);
                    CREATE INDEX idx_fields_short_type_name ON fields(type_short_name, name);
                    CREATE INDEX idx_fields_root_type_name ON fields(root_type_short, name);
                    CREATE INDEX idx_fields_full_type_name ON fields(type_full_name, name);

                    CREATE INDEX idx_calls_caller ON call_refs(caller_method_id);
                    CREATE INDEX idx_calls_callee_id ON call_refs(callee_method_id);
                    CREATE INDEX idx_calls_callee_short_name ON call_refs(callee_type_short, callee_name);
                    CREATE INDEX idx_calls_callee_full_name ON call_refs(callee_type, callee_name);
                    CREATE INDEX idx_calls_callee_name ON call_refs(callee_name);

                    CREATE INDEX idx_frefs_caller ON field_refs(caller_method_id);
                    CREATE INDEX idx_frefs_target_id ON field_refs(target_field_id);
                    CREATE INDEX idx_frefs_short_name ON field_refs(field_type_short, field_name);
                    CREATE INDEX idx_frefs_full_name ON field_refs(field_type_owner, field_name);
                    CREATE INDEX idx_frefs_name ON field_refs(field_name);

                    CREATE INDEX idx_srefs_value ON string_refs(value);
                    CREATE INDEX idx_srefs_caller ON string_refs(caller_method_id);
                ");
                Console.WriteLine(string.Format("[XRef] Built B-tree indexes in {0:F2}s", swStep.Elapsed.TotalSeconds));

                // 6. Store build metadata
                swTotal.Stop();
                using (var txMeta = conn.BeginTransaction())
                {
                    InsertMeta(conn, txMeta, "built_at_utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                    InsertMeta(conn, txMeta, "apk_source", apkPath);
                    InsertMeta(conn, txMeta, "cs_dir", csDir);
                    InsertMeta(conn, txMeta, "build_seconds", swTotal.Elapsed.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture));
                    InsertMeta(conn, txMeta, "types_count", totalTypes.ToString(CultureInfo.InvariantCulture));
                    InsertMeta(conn, txMeta, "methods_count", totalMethods.ToString(CultureInfo.InvariantCulture));
                    InsertMeta(conn, txMeta, "fields_count", totalFields.ToString(CultureInfo.InvariantCulture));
                    InsertMeta(conn, txMeta, "call_refs_count", totalCalls.ToString(CultureInfo.InvariantCulture));
                    InsertMeta(conn, txMeta, "field_refs_count", totalFieldRefs.ToString(CultureInfo.InvariantCulture));
                    InsertMeta(conn, txMeta, "string_refs_count", totalStringRefs.ToString(CultureInfo.InvariantCulture));
                    txMeta.Commit();
                }

                ExecSql(conn, "ANALYZE;");
            }

            long fileBytes = new FileInfo(outDbPath).Length;
            Console.WriteLine("============================================================");
            Console.WriteLine(string.Format("[XRef] DONE in {0:F2}s | DB size: {1:F2} MB ({2:N0} bytes)",
                swTotal.Elapsed.TotalSeconds, fileBytes / (1024.0 * 1024.0), fileBytes));
            Console.WriteLine(string.Format("[XRef] Counts: types={0:N0}, methods={1:N0}, fields={2:N0}, call_refs={3:N0}, field_refs={4:N0}, string_refs={5:N0}",
                totalTypes, totalMethods, totalFields, totalCalls, totalFieldRefs, totalStringRefs));
            Console.WriteLine("============================================================");
            return 0;
        }

        private sealed class TypeRecord
        {
            public int Id;
            public TypeDefinition Def;
            public string AssemblyName;
            public string Namespace;
            public string ShortName;
            public string RootShortName;
            public string FullName;
            public string Kind;
            public string BaseType;
            public string Interfaces;
            public string CsPath;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage: mono build_xref_db.exe [--apk <apk_path>] [--dll <dll_path> ...] [--cs-dir <ref-decompiled-cs>] [--out <ref-xref.sqlite>]");
        }

        private static void ExecSql(SqliteConnection conn, string sql)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
        }

        private static void InsertMeta(SqliteConnection conn, SqliteTransaction tx, string key, string val)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES (@k, @v);";
                var pk = cmd.CreateParameter(); pk.ParameterName = "@k"; pk.Value = key;
                var pv = cmd.CreateParameter(); pv.ParameterName = "@v"; pv.Value = val;
                cmd.Parameters.Add(pk);
                cmd.Parameters.Add(pv);
                cmd.ExecuteNonQuery();
            }
        }

        private static IEnumerable<TypeDefinition> EnumerateAllTypes(ModuleDefinition module)
        {
            var stack = new Stack<TypeDefinition>();
            for (int i = module.Types.Count - 1; i >= 0; i--)
                stack.Push(module.Types[i]);

            while (stack.Count > 0)
            {
                var t = stack.Pop();
                yield return t;
                if (t.HasNestedTypes)
                {
                    for (int i = t.NestedTypes.Count - 1; i >= 0; i--)
                        stack.Push(t.NestedTypes[i]);
                }
            }
        }

        private static TypeDefinition GetRootType(TypeDefinition td)
        {
            var cur = td;
            while (cur.DeclaringType != null)
                cur = cur.DeclaringType;
            return cur;
        }

        private static string StripArity(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "";
            int idx = name.IndexOf('`');
            return idx > 0 ? name.Substring(0, idx) : name;
        }

        private static string BuildShortTypeName(TypeDefinition td)
        {
            if (td.DeclaringType == null)
                return StripArity(td.Name);
            var parts = new List<string>(4);
            var cur = td;
            while (cur != null)
            {
                parts.Add(StripArity(cur.Name));
                cur = cur.DeclaringType;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private static string BuildShortTypeRefName(TypeReference tr)
        {
            if (tr.DeclaringType == null)
                return StripArity(tr.Name);
            var parts = new List<string>(4);
            var cur = tr;
            while (cur != null)
            {
                parts.Add(StripArity(cur.Name));
                cur = cur.DeclaringType;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private static string ResolveCsPath(
            string asmSimple,
            TypeDefinition rootType,
            HashSet<string> exactSet,
            Dictionary<string, string> icaseMap)
        {
            string rawName = rootType.Name;
            if (string.IsNullOrEmpty(rawName) || rawName[0] == '<')
                return "";

            string ns = rootType.Namespace ?? "";
            string prefix = string.IsNullOrEmpty(ns)
                ? ("ref-decompiled-cs/" + asmSimple + "/")
                : ("ref-decompiled-cs/" + asmSimple + "/" + ns + "/");

            string stripped = StripArity(rawName);
            string cand1 = prefix + stripped + ".cs";
            if (exactSet.Contains(cand1))
                return cand1;

            string hit;
            if (icaseMap.TryGetValue(cand1, out hit))
                return hit;

            if (rawName.IndexOf('`') > 0)
            {
                string cand2 = prefix + rawName.Replace("`", "") + ".cs";
                if (exactSet.Contains(cand2)) return cand2;
                if (icaseMap.TryGetValue(cand2, out hit)) return hit;

                string cand3 = prefix + rawName.Replace('`', '_') + ".cs";
                if (exactSet.Contains(cand3)) return cand3;
                if (icaseMap.TryGetValue(cand3, out hit)) return hit;
            }

            return "";
        }

        private static string GetTypeKind(TypeDefinition td)
        {
            if (td.IsInterface) return "interface";
            if (td.IsEnum) return "enum";
            if (td.IsValueType) return "struct";
            if (td.BaseType != null)
            {
                string bt = td.BaseType.FullName;
                if (bt == "System.MulticastDelegate" || bt == "System.Delegate")
                    return "delegate";
            }
            return "class";
        }

        private static string ExtractCompilerEnclosingMethod(string memberOrTypeName)
        {
            if (string.IsNullOrEmpty(memberOrTypeName) || memberOrTypeName[0] != '<')
                return "";
            int close = memberOrTypeName.IndexOf('>');
            if (close <= 1)
                return "";
            return memberOrTypeName.Substring(1, close - 1);
        }

        private static string FormatMethodAttrs(MethodDefinition md)
        {
            var sb = new StringBuilder();
            if (md.IsPublic) sb.Append("public");
            else if (md.IsFamily) sb.Append("protected");
            else if (md.IsAssembly) sb.Append("internal");
            else if (md.IsPrivate) sb.Append("private");
            else sb.Append("nonpublic");

            if (md.IsStatic) sb.Append(" static");
            if (md.IsAbstract) sb.Append(" abstract");
            else if (md.IsVirtual) sb.Append(" virtual");
            return sb.ToString();
        }

        private static string FormatFieldAttrs(FieldDefinition fd)
        {
            var sb = new StringBuilder();
            if (fd.IsPublic) sb.Append("public");
            else if (fd.IsFamily) sb.Append("protected");
            else if (fd.IsAssembly) sb.Append("internal");
            else if (fd.IsPrivate) sb.Append("private");
            else sb.Append("nonpublic");

            if (fd.IsLiteral) sb.Append(" const");
            else
            {
                if (fd.IsStatic) sb.Append(" static");
                if (fd.IsInitOnly) sb.Append(" readonly");
            }
            return sb.ToString();
        }

        private static string OpCodeShortName(Code code)
        {
            switch (code)
            {
                case Code.Call: return "call";
                case Code.Callvirt: return "callvirt";
                case Code.Newobj: return "newobj";
                case Code.Ldftn: return "ldftn";
                case Code.Ldvirtftn: return "ldvirtftn";
                case Code.Jmp: return "jmp";
                case Code.Ldfld: return "ldfld";
                case Code.Ldsfld: return "ldsfld";
                case Code.Stfld: return "stfld";
                case Code.Stsfld: return "stsfld";
                case Code.Ldflda: return "ldflda";
                case Code.Ldsflda: return "ldsflda";
                case Code.Ldtoken: return "ldtoken";
                default: return code.ToString().ToLowerInvariant();
            }
        }

        private static string FieldAccessKind(Code code)
        {
            switch (code)
            {
                case Code.Ldfld:
                case Code.Ldsfld:
                    return "read";
                case Code.Stfld:
                case Code.Stsfld:
                    return "write";
                case Code.Ldflda:
                case Code.Ldsflda:
                    return "addr";
                default:
                    return "token";
            }
        }

        private static bool IsInternalScope(TypeReference declTr)
        {
            if (declTr == null || declTr.Scope == null)
                return false;
            string s = declTr.Scope.Name;
            return s == "Assembly-CSharp" || s == "Assembly-CSharp.dll" ||
                   s == "Assembly-CSharp-firstpass" || s == "Assembly-CSharp-firstpass.dll";
        }

        private static int ResolveMethodId(
            MethodReference mr,
            MethodReference elemMr,
            TypeReference declTr,
            Dictionary<MethodDefinition, int> defMap,
            Dictionary<string, int> sigMap,
            Dictionary<string, int> cache)
        {
            int id;
            var mdDirect = elemMr as MethodDefinition;
            if (mdDirect != null && defMap.TryGetValue(mdDirect, out id))
                return id;

            string key = elemMr.FullName;
            if (sigMap.TryGetValue(key, out id))
                return id;

            if (cache.TryGetValue(key, out id))
                return id;

            id = 0;
            if (IsInternalScope(declTr))
            {
                try
                {
                    var resolved = elemMr.Resolve();
                    if (resolved != null)
                        defMap.TryGetValue(resolved, out id);
                }
                catch
                {
                    id = 0;
                }
            }
            cache[key] = id;
            return id;
        }

        private static int ResolveFieldId(
            FieldReference fr,
            TypeReference declTr,
            Dictionary<FieldDefinition, int> defMap,
            Dictionary<string, int> sigMap,
            Dictionary<string, int> cache)
        {
            int id;
            var fdDirect = fr as FieldDefinition;
            if (fdDirect != null && defMap.TryGetValue(fdDirect, out id))
                return id;

            string key = fr.FullName;
            if (sigMap.TryGetValue(key, out id))
                return id;

            if (cache.TryGetValue(key, out id))
                return id;

            id = 0;
            if (IsInternalScope(declTr))
            {
                try
                {
                    var resolved = fr.Resolve();
                    if (resolved != null)
                        defMap.TryGetValue(resolved, out id);
                }
                catch
                {
                    id = 0;
                }
            }
            cache[key] = id;
            return id;
        }

        private static string BuildStringSinkHint(Mono.Collections.Generic.Collection<Instruction> instrs, int ldstrIndex)
        {
            int limit = Math.Min(instrs.Count, ldstrIndex + 10);
            string delegateTarget = null;
            for (int i = ldstrIndex + 1; i < limit; i++)
            {
                var next = instrs[i];
                var code = next.OpCode.Code;

                if (code == Code.Ldftn || code == Code.Ldvirtftn)
                {
                    var fn = next.Operand as MethodReference;
                    if (fn != null)
                    {
                        string dt = fn.DeclaringType != null ? StripArity(fn.DeclaringType.Name) : "";
                        delegateTarget = dt + "::" + fn.Name;
                    }
                    continue;
                }

                if (code == Code.Call || code == Code.Callvirt || code == Code.Newobj)
                {
                    var mr = next.Operand as MethodReference;
                    if (mr != null)
                    {
                        string dt = mr.DeclaringType != null ? StripArity(mr.DeclaringType.Name) : "";
                        if (code == Code.Newobj && (dt == "Callback" || dt.StartsWith("Callback") || dt.EndsWith("Delegate") || dt.StartsWith("Action") || dt.StartsWith("UnityAction")))
                            continue;

                        string callLabel = dt + "::" + mr.Name;
                        if (delegateTarget != null)
                            return callLabel + " (cb=" + delegateTarget + ")";
                        return callLabel;
                    }
                }

                if (code == Code.Stfld || code == Code.Stsfld)
                {
                    var fr = next.Operand as FieldReference;
                    if (fr != null)
                    {
                        string dt = fr.DeclaringType != null ? StripArity(fr.DeclaringType.Name) : "";
                        return "store->" + dt + "::" + fr.Name;
                    }
                }

                if (code == Code.Ret || code == Code.Br || code == Code.Leave || code == Code.Leave_S)
                    break;
            }
            return delegateTarget != null ? ("cb=" + delegateTarget) : "";
        }

        private static void CollectCustomAttributeStrings(
            Mono.Collections.Generic.Collection<CustomAttribute> attrs,
            int? methodId,
            int? fieldId,
            string kind,
            BatchInserter insStrings)
        {
            for (int i = 0; i < attrs.Count; i++)
            {
                var ca = attrs[i];
                string attrName = ca.AttributeType != null ? StripArity(ca.AttributeType.Name) : "Attr";
                try
                {
                    if (ca.HasConstructorArguments)
                    {
                        for (int a = 0; a < ca.ConstructorArguments.Count; a++)
                        {
                            var val = ca.ConstructorArguments[a].Value as string;
                            if (!string.IsNullOrEmpty(val))
                            {
                                insStrings.AddRow((object)methodId ?? DBNull.Value, (object)fieldId ?? DBNull.Value, -1, kind, val, "[" + attrName + "]");
                            }
                        }
                    }
                    if (ca.HasProperties)
                    {
                        for (int p = 0; p < ca.Properties.Count; p++)
                        {
                            var val = ca.Properties[p].Argument.Value as string;
                            if (!string.IsNullOrEmpty(val))
                            {
                                insStrings.AddRow((object)methodId ?? DBNull.Value, (object)fieldId ?? DBNull.Value, -1, kind, val, "[" + attrName + "." + ca.Properties[p].Name + "]");
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore malformed or external custom attribute blobs
                }
            }
        }
    }
}
