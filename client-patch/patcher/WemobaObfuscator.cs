using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WemobaPatcher
{
    public static partial class Program
    {
        private static readonly HashSet<string> UnencryptedTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "WemobaSmartAiV2", "WemobaAiVisionAndDodge", "WemobaAiSkillAndSummoner",
            "WemobaAiMacroAndBuild", "WemobaSurrenderAndModeRules", "WemobaLanLockstepDriver",
            "WemobaLanDeterministicMoveAgent", "WemobaAuthNavEngine", "WemobaAuthNavPath",
            "WemobaAuthNavData", "WemobaLanDetRandom"
        };

        private static bool HasAttribute(ICustomAttributeProvider owner, string name)
        {
            foreach (CustomAttribute attr in owner.CustomAttributes)
                if (attr.AttributeType.FullName == name) return true;
            return false;
        }

        private static bool PreserveType(TypeDefinition type)
        {
            if (type.Name.StartsWith("<", StringComparison.Ordinal) || type.IsEnum || type.IsSerializable ||
                type.IsInterface || type.HasGenericParameters ||
                HasAttribute(type, "System.Runtime.CompilerServices.CompilerGeneratedAttribute")) return true;
            for (TypeReference parent = type.BaseType; parent != null; parent = parent.Resolve().BaseType)
            {
                if (parent.FullName == "System.Object" || parent.FullName == "System.ValueType") break;
                if (parent.FullName == "UnityEngine.MonoBehaviour" || parent.FullName == "UnityEngine.ScriptableObject" ||
                    parent.FullName == "System.MulticastDelegate") return true;
            }
            return false;
        }

        private static string NextName(HashSet<string> used, string prefix, ref int index)
        {
            string name;
            do { name = prefix + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture); }
            while (!used.Add(name));
            return name;
        }

        private static void ObfuscateRuntime(string path, string managedDir, string publicAc)
        {
            using (var resolver = CreateUnity20Resolver(managedDir, Path.GetDirectoryName(publicAc)))
            using (var module = ModuleDefinition.ReadModule(path, new ReaderParameters
                { AssemblyResolver = resolver, InMemory = true, ReadSymbols = false }))
            {
                if (module.Assembly.Name.Name != "WemobaLanRuntime") throw new InvalidDataException(path);
                var resources = new HashSet<string>(StringComparer.Ordinal);
                foreach (Resource resource in module.Resources) resources.Add(resource.Name);
                if (!resources.Contains("wm.slot") || !resources.Add("wm.str"))
                    throw new InvalidDataException("Expected fresh runtime with wm.slot");

                var decoder = module.GetType("WemobaLan._s");
                MethodDefinition decode = null;
                var names = new HashSet<string>(StringComparer.Ordinal);
                var literals = new HashSet<string>(StringComparer.Ordinal);
                // Collect before rewriting. This includes callback names passed through
                // locals, reflection on private methods and prewarmer assembly.GetType.
                foreach (var type in module.GetTypes())
                {
                    names.Add(type.Name);
                    foreach (var field in type.Fields) names.Add(field.Name);
                    foreach (var method in type.Methods)
                    {
                        names.Add(method.Name);
                        if (type == decoder && method.Name == "_d") decode = method;
                        if (!method.HasBody) continue;
                        foreach (var ins in method.Body.Instructions)
                            if (ins.OpCode == OpCodes.Ldstr) literals.Add((string)ins.Operand);
                    }
                }
                if (decode == null) throw new InvalidDataException("Missing runtime decoder");
                names.UnionWith(literals);

                var ids = new Dictionary<string, int>(StringComparer.Ordinal);
                var strings = new List<string>();
                int types = 0, methods = 0, fields = 0, sites = 0, ti = 0, mi = 0, fi = 0;
                var renameTypes = new List<TypeDefinition>();
                foreach (var type in module.GetTypes())
                {
                    if (type == decoder) continue;
                    var root = type;
                    while (root.IsNested) root = root.DeclaringType;
                    if (root.Name.StartsWith("<", StringComparison.Ordinal)) continue;
                    if (!UnencryptedTypes.Contains(root.Name))
                    {
                        foreach (var method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            var body = method.Body;
                            var il = body.GetILProcessor();
                            bool changed = false;
                            for (Instruction ins = body.Instructions[0]; ins != null; ins = ins.Next)
                            {
                                if (ins.OpCode != OpCodes.Ldstr) continue;
                                string value = (string)ins.Operand;
                                if (value.Length < 2 || resources.Contains(value) ||
                                    value.Contains("WMWM_SLOT_V1____") || value.Contains("WMWM_DATA_V1____")) continue;
                                if (!changed) body.SimplifyMacros();
                                changed = true;
                                int id;
                                if (!ids.TryGetValue(value, out id))
                                {
                                    id = strings.Count;
                                    ids.Add(value, id);
                                    strings.Add(value);
                                }
                                ins.OpCode = OpCodes.Ldc_I4;
                                ins.Operand = id;
                                il.InsertAfter(ins, Instruction.Create(OpCodes.Call, decode));
                                sites++;
                            }
                            if (changed) body.OptimizeMacros();
                        }
                    }

                    if (PreserveType(type)) continue;
                    if ((type.IsNotPublic || type.IsNestedPrivate || type.IsNestedAssembly) &&
                        !literals.Contains(type.Name) && !literals.Contains(type.FullName.Replace('/', '+')))
                        renameTypes.Add(type);
                    foreach (var method in type.Methods)
                    {
                        if (!(method.IsPrivate || method.IsAssembly) || method.IsConstructor || method.IsVirtual ||
                            method.HasOverrides || method.IsSpecialName || method.IsPInvokeImpl || !method.HasBody ||
                            method.Name.StartsWith("<", StringComparison.Ordinal) || literals.Contains(method.Name)) continue;
                        method.Name = NextName(names, "_m", ref mi);
                        foreach (var parameter in method.Parameters) parameter.Name = "";
                        methods++;
                    }
                    foreach (var field in type.Fields)
                    {
                        if (!(field.IsPrivate || field.IsAssembly) || field.IsSpecialName || literals.Contains(field.Name) ||
                            HasAttribute(field, "UnityEngine.SerializeField")) continue;
                        field.Name = NextName(names, "_f", ref fi);
                        fields++;
                    }
                }
                foreach (var type in renameTypes)
                {
                    type.Name = NextName(names, "_t", ref ti);
                    types++;
                }
                module.Resources.Add(new EmbeddedResource("wm.str", ManifestResourceAttributes.Private, EncodeStrings(strings)));
                module.Write(path, new WriterParameters { WriteSymbols = false });
                Console.WriteLine("[Obfuscate] types={0} methods={1} fields={2} strings={3} sites={4}",
                    types, methods, fields, strings.Count, sites);
            }
        }

        private static byte[] EncodeStrings(List<string> values)
        {
            // Little-endian absolute offsets, including a sentinel for the last string.
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                var offsets = new int[values.Count + 1];
                stream.Position = offsets.Length * 4;
                for (int id = 0; id < values.Count; id++)
                {
                    offsets[id] = checked((int)stream.Position);
                    uint key = unchecked(0x9e3779b9u * (uint)(id + 1));
                    foreach (byte b in Encoding.UTF8.GetBytes(values[id]))
                    {
                        key = unchecked(key * 1664525u + 1013904223u);
                        writer.Write((byte)(b ^ (key >> 24)));
                    }
                }
                offsets[values.Count] = checked((int)stream.Position);
                stream.Position = 0;
                foreach (int offset in offsets) writer.Write(offset);
                return stream.ToArray();
            }
        }

        // The distribution ships Cecil without Rocks. Only branch displacements
        // and inserted integer loads can change size in this transformation.
        private static void SimplifyMacros(this MethodBody body)
        {
            ExpandShortBranches(body);
        }

        private static void OptimizeMacros(this MethodBody body)
        {
            int offset = 0;
            foreach (var ins in body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldc_I4 && (int)ins.Operand >= -128 && (int)ins.Operand <= 127)
                {
                    ins.OpCode = OpCodes.Ldc_I4_S;
                    ins.Operand = (sbyte)(int)ins.Operand;
                }
                ins.Offset = offset;
                offset += ins.GetSize();
            }
            // Distances can only shrink after this pass.
            foreach (var ins in body.Instructions)
            {
                if (ins.OpCode.OperandType != OperandType.InlineBrTarget) continue;
                int delta = ((Instruction)ins.Operand).Offset - ins.Offset - 2;
                if (delta < -128 || delta > 127) continue;
                if (ins.OpCode == OpCodes.Leave) ins.OpCode = OpCodes.Leave_S;
                else if (ins.OpCode.Code >= Code.Br && ins.OpCode.Code <= Code.Blt_Un)
                    ins.OpCode = ShortBranches[ins.OpCode.Code - Code.Br];
            }
        }

        private static readonly OpCode[] ShortBranches = {
            OpCodes.Br_S, OpCodes.Brfalse_S, OpCodes.Brtrue_S, OpCodes.Beq_S, OpCodes.Bge_S,
            OpCodes.Bgt_S, OpCodes.Ble_S, OpCodes.Blt_S, OpCodes.Bne_Un_S, OpCodes.Bge_Un_S,
            OpCodes.Bgt_Un_S, OpCodes.Ble_Un_S, OpCodes.Blt_Un_S
        };
    }
}
