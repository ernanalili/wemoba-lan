using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WemobaPatcher
{
    public static partial class Program
    {
        private static MethodDefinition Wave3Target(ModuleDefinition mod, string type, string signature, bool isStatic)
        {
            MethodDefinition found = null;
            foreach (MethodDefinition md in RequireType(mod, type).Methods)
            {
                if (md.FullName != signature || md.IsStatic != isStatic || !md.HasBody) continue;
                if (found != null) throw new InvalidOperationException("Duplicate " + signature);
                found = md;
            }
            if (found == null) throw new InvalidOperationException("Missing " + signature);
            return found;
        }

        private static void PatchAram(ModuleDefinition mod, TypeDefinition hooks, List<MethodDefinition> verified)
        {
            foreach (string name in new[] { "IsRANDOMPVP", "IsLocalBrawl", "IsUNLIMITED" })
            {
                MethodDefinition md = Wave3Target(mod, "Moba.BattleUitls", "System.Boolean Moba.BattleUitls::" + name + "()", true);
                ILProcessor il = md.Body.GetILProcessor();
                Instruction first = md.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Call, ImportHook(mod, hooks,
                    name == "IsUNLIMITED" ? "IsFireMap" : "IsBrawlMap", 0)));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                verified.Add(md);
            }

            MethodDefinition roll = Wave3Target(mod, "PVPHeroSelectCtrl",
                "System.Void PVPHeroSelectCtrl::SendDLDRollHero(UnityEngine.GameObject)", false);
            PrependBoolInterceptVoid(roll, ImportHook(mod, hooks, "InterceptDldRollHero", 1), Instruction.Create(OpCodes.Ldarg_0));
            verified.Add(roll);

            MethodDefinition cast = Wave3Target(mod, "Moba.SkillManager",
                "System.Boolean Moba.SkillManager::OnCastSkill(System.Int32)", false);
            ILProcessor cil = cast.Body.GetILProcessor();
            Instruction start = cast.Body.Instructions[0];
            cil.InsertBefore(start, cil.Create(OpCodes.Ldarg_0));
            cil.InsertBefore(start, cil.Create(OpCodes.Ldarg_1));
            cil.InsertBefore(start, cil.Create(OpCodes.Call, ImportHook(mod, hooks, "RejectBrawlRecall", 2)));
            cil.InsertBefore(start, cil.Create(OpCodes.Brfalse, start));
            cil.InsertBefore(start, cil.Create(OpCodes.Ldc_I4_0));
            cil.InsertBefore(start, cil.Create(OpCodes.Ret));
            verified.Add(cast);

            // Both HP ratio capture and HP restoration must take the same branch.
            MethodDefinition arm = Wave3Target(mod, "Moba.BattleInfo",
                "System.Void Moba.BattleInfo::ApplyArmAttrib(MAMI_Logic.ActorInfo,System.UInt32,System.Int32)", false);
            ExpandShortBranches(arm.Body);
            var ins = arm.Body.Instructions;
            foreach (OpCode branch in new[] { OpCodes.Beq, OpCodes.Bne_Un })
            {
                int hits = 0;
                for (int i = 0; i + 5 < ins.Count; i++)
                {
                    if (ins[i].OpCode != OpCodes.Ldsfld || ins[i].Operand.ToString() != "System.Int32 BattleServerLogicCtrl::iMapID" ||
                        ins[i+1].OpCode != OpCodes.Ldc_I4 || (int)ins[i+1].Operand != 1913 ||
                        ins[i+2].OpCode != OpCodes.Bne_Un || ins[i+3].OpCode != OpCodes.Ldsfld ||
                        ins[i+3].Operand.ToString() != "MobaResDBMeta.MATCH_TYPE BattleServerLogicCtrl::matchType" ||
                        ins[i+4].OpCode != OpCodes.Ldc_I4_S || (sbyte)ins[i+4].Operand != 9 || ins[i+5].OpCode != branch) continue;
                    ins[i].OpCode = OpCodes.Call;
                    ins[i].Operand = ImportHook(mod, hooks, "UseFireEquipmentHealth", 0);
                    for (int j = 1; j <= 4; j++)
                    {
                        ins[i+j].OpCode = OpCodes.Nop;
                        ins[i+j].Operand = null;
                    }
                    ins[i+5].OpCode = branch == OpCodes.Beq ? OpCodes.Brtrue : OpCodes.Brfalse;
                    hits++;
                }
                if (hits != 1) throw new InvalidOperationException("ApplyArmAttrib HP " + branch + " hits=" + hits);
            }
            verified.Add(arm);
        }
    }
}
