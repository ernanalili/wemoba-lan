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

            PatchRespawnInput(mod, hooks.Module, verified);
        }

        private static void PatchRespawnInput(ModuleDefinition mod, ModuleDefinition runtimeMod, List<MethodDefinition> verified)
        {
            // 1. DieFrameCtrl::FixedUpdate(): RoundToInt -> CeilToInt so 00:00 never shows ~0.5s early while controls are still locked.
            MethodDefinition dieFixed = Wave3Target(mod, "DieFrameCtrl", "System.Void DieFrameCtrl::FixedUpdate()", false);
            int roundHits = 0;
            foreach (Instruction ins in dieFixed.Body.Instructions)
            {
                MethodReference mr = ins.Operand as MethodReference;
                if (ins.OpCode != OpCodes.Call || mr == null ||
                    mr.FullName != "System.Int32 UnityEngine.Mathf::RoundToInt(System.Single)") continue;
                TypeDefinition mathfDef = mr.DeclaringType.Resolve();
                MethodDefinition ceilDef = null;
                if (mathfDef != null)
                {
                    foreach (MethodDefinition m in mathfDef.Methods)
                    {
                        if (m.Name == "CeilToInt" && m.IsStatic && m.Parameters.Count == 1 &&
                            m.Parameters[0].ParameterType.FullName == "System.Single" &&
                            m.ReturnType.FullName == "System.Int32")
                        {
                            ceilDef = m;
                            break;
                        }
                    }
                }
                if (ceilDef == null) throw new InvalidOperationException("Missing UnityEngine.Mathf::CeilToInt(float)");
                ins.Operand = mod.ImportReference(ceilDef);
                roundHits++;
            }
            if (roundHits != 1) throw new InvalidOperationException("Expected 1 RoundToInt in DieFrameCtrl::FixedUpdate, got " + roundHits);
            verified.Add(dieFixed);

            // 2. EasyJoystick: recapture a held/pre-placed thumb cleanly once DieFrame re-enables gestures after respawn.
            TypeDefinition fixType = RequireType(runtimeMod, "WemobaLan.WemobaRespawnInputFix");
            MethodReference onHide = ImportHook(mod, fixType, "OnHideEasyJoy", 1);
            MethodReference onDown = ImportHook(mod, fixType, "OnFingerDown", 2);
            MethodReference onUp = ImportHook(mod, fixType, "OnFingerUp", 1);
            MethodReference shouldRecap = ImportHook(mod, fixType, "ShouldRecapture", 2);

            MethodDefinition hideMd = Wave3Target(mod, "EasyJoystick", "System.Void EasyJoystick::HideEasyJoy()", false);
            ExpandShortBranches(hideMd.Body);
            ILProcessor ilHide = hideMd.Body.GetILProcessor();
            Instruction hideFirst = hideMd.Body.Instructions[0];
            ilHide.InsertBefore(hideFirst, ilHide.Create(OpCodes.Ldarg_0));
            ilHide.InsertBefore(hideFirst, ilHide.Create(OpCodes.Call, onHide));
            verified.Add(hideMd);

            MethodDefinition downMd = Wave3Target(mod, "EasyJoystick", "System.Void EasyJoystick::OnFingerDown(FingerEvent)", false);
            ExpandShortBranches(downMd.Body);
            ILProcessor ilDown = downMd.Body.GetILProcessor();
            Instruction downFirst = downMd.Body.Instructions[0];
            ilDown.InsertBefore(downFirst, ilDown.Create(OpCodes.Ldarg_0));
            ilDown.InsertBefore(downFirst, ilDown.Create(OpCodes.Ldarg_1));
            ilDown.InsertBefore(downFirst, ilDown.Create(OpCodes.Call, onDown));
            verified.Add(downMd);

            MethodDefinition upMd = Wave3Target(mod, "EasyJoystick", "System.Void EasyJoystick::OnFingerUp(FingerEvent)", false);
            ExpandShortBranches(upMd.Body);
            ILProcessor ilUp = upMd.Body.GetILProcessor();
            Instruction upFirst = upMd.Body.Instructions[0];
            ilUp.InsertBefore(upFirst, ilUp.Create(OpCodes.Ldarg_1));
            ilUp.InsertBefore(upFirst, ilUp.Create(OpCodes.Call, onUp));
            verified.Add(upMd);

            foreach (string moveName in new[] { "OnFingerMove", "OnFingerStation" })
            {
                MethodDefinition mvMd = Wave3Target(mod, "EasyJoystick", "System.Void EasyJoystick::" + moveName + "(FingerEvent)", false);
                ExpandShortBranches(mvMd.Body);
                ILProcessor ilMv = mvMd.Body.GetILProcessor();
                Instruction mvFirst = mvMd.Body.Instructions[0];
                ilMv.InsertBefore(mvFirst, ilMv.Create(OpCodes.Ldarg_0));
                ilMv.InsertBefore(mvFirst, ilMv.Create(OpCodes.Ldarg_1));
                ilMv.InsertBefore(mvFirst, ilMv.Create(OpCodes.Call, shouldRecap));
                ilMv.InsertBefore(mvFirst, ilMv.Create(OpCodes.Brfalse, mvFirst));
                ilMv.InsertBefore(mvFirst, ilMv.Create(OpCodes.Ldarg_0));
                ilMv.InsertBefore(mvFirst, ilMv.Create(OpCodes.Ldarg_1));
                ilMv.InsertBefore(mvFirst, ilMv.Create(OpCodes.Call, downMd));
                ilMv.InsertBefore(mvFirst, ilMv.Create(OpCodes.Ret));
                verified.Add(mvMd);
            }
        }
    }
}
