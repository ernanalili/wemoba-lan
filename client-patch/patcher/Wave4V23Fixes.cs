using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WemobaPatcher
{
    public static partial class Program
    {
        private static void V23Hits(string site, int count, int expected)
        {
            if (count != expected) throw new InvalidOperationException(site + " hits=" + count + " expected=" + expected);
        }

        private static Instruction V23Site(MethodDefinition md, string signature, bool instance)
        {
            Instruction site = null;
            int count = 0;
            foreach (Instruction ins in md.Body.Instructions)
            {
                MethodReference call = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                    call != null && call.HasThis == instance && call.FullName == signature)
                {
                    site = ins;
                    ++count;
                }
            }
            V23Hits(md.FullName + " -> " + signature, count, 1);
            return site;
        }

        private static MethodReference V23Hook(ModuleDefinition mod, TypeDefinition hooks, string result, string signature)
        {
            return mod.ImportReference(Wave3Target(hooks.Module, "WemobaLan.LanHooks",
                result + " WemobaLan.LanHooks::" + signature, true));
        }

        private static MethodDefinition V23Void(ModuleDefinition mod, List<MethodDefinition> verified,
            string type, string signature, bool isStatic = false)
        {
            MethodDefinition md = Wave3Target(mod, type, "System.Void " + type + "::" + signature, isStatic);
            ExpandShortBranches(md.Body);
            verified.Add(md);
            return md;
        }

        private static void V23Warning(MethodDefinition md, MethodReference hook, bool actor, int expected)
        {
            string fetch = "UnityEngine.GameObject ResPoolForNc::" + (actor ? "MobaTryFetchForActor" : "MobaTryFetch") +
                "(System.String,UnityEngine.Vector3,UnityEngine.Quaternion,System.Single,UnityEngine.GameObject," +
                (actor ? "ActorEffectCtrl,System.Single)" : "UnityEngine.GameObject)");
            string field = "System.String " + md.DeclaringType.FullName + "::mEffectPath";
            List<Instruction> paths = new List<Instruction>();
            Instruction path = null;
            int loads = 0;
            foreach (Instruction ins in md.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldfld && ins.Operand.ToString() == field)
                {
                    path = ins;
                    ++loads;
                }
                MethodReference call = ins.Operand as MethodReference;
                if (ins.OpCode != OpCodes.Call || call == null || call.HasThis || call.FullName != fetch) continue;
                V23Hits(md.FullName + " path for fetch " + paths.Count, loads, 1);
                if (path.Previous.OpCode != OpCodes.Ldarg_0) throw new InvalidOperationException(field);
                paths.Add(path);
                loads = 0;
            }
            V23Hits(md.FullName + " -> " + fetch, paths.Count, expected);
            ILProcessor il = md.Body.GetILProcessor();
            foreach (Instruction load in paths)
            {
                il.InsertBefore(load, il.Create(OpCodes.Dup));
                il.InsertAfter(load, il.Create(OpCodes.Call, hook));
            }
        }

        private static void PatchWave4V23(ModuleDefinition mod, TypeDefinition hooks, List<MethodDefinition> verified)
        {
            MethodDefinition cmd = V23Void(mod, verified, "Moba.AISystem", "CmdSkill(Moba.BattleInput)");
            Instruction check = V23Site(cmd, "System.Boolean Moba.AISystem::CheckStateCanCaset()", true);
            check.OpCode = OpCodes.Ldarg_1;
            check.Operand = null;
            cmd.Body.GetILProcessor().InsertAfter(check, Instruction.Create(OpCodes.Call, V23Hook(mod, hooks,
                "System.Boolean", "CanAcceptCmdSkillState(Moba.AISystem,Moba.BattleInput)")));

            MethodReference warning = V23Hook(mod, hooks, "System.String", "ResolveWarningEffectPath(Moba.Skill.SkillNode,System.String)");
            V23Warning(V23Void(mod, verified, "Moba.Skill.EffectOnPostionNode", "LoadEffect()"), warning, false, 1);
            V23Warning(V23Void(mod, verified, "Moba.Skill.EffectOnActorNode", "OnStart(Moba.Skill.SkillFlow)"), warning, true, 2);
            V23Warning(V23Void(mod, verified, "Moba.Skill.EffectOnActorNode", "TickVisible()"), warning, true, 2);

            const string dog = "GetAllDogfaceByVisualRange(Moba.BattleActor,System.Collections.Generic.List`1<Moba.BattleActor>&)";
            MethodDefinition collect = V23Void(mod, verified, "Moba.ActorAIUtils", dog, true);
            Instruction towers = V23Site(collect, "System.Collections.Generic.List`1<Moba.BattleActor> Moba.BattleTeam::GetMembers<Moba.BattleTower>()", true);
            // The stock method already skips a null tower list.
            towers.OpCode = OpCodes.Pop;
            towers.Operand = null;
            collect.Body.GetILProcessor().InsertAfter(towers, Instruction.Create(OpCodes.Ldnull));
            MethodDefinition hit = V23Void(mod, verified, "Moba.BattleHero", "OnBehit(Moba.BattleActor,System.Int64)");
            Instruction resume = V23Site(hit, "System.Void Moba.ActorAIUtils::" + dog, false).Next;
            ILProcessor il = hit.Body.GetILProcessor();
            il.InsertBefore(resume, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(resume, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(resume, il.Create(OpCodes.Call, V23Hook(mod, hooks, "System.Void",
                "NotifyFriendlyTowersOnHeroBehit(Moba.BattleHero,Moba.BattleActor)")));
            MethodDefinition hurt = V23Void(mod, verified, "Moba.Skill.DoHurtEffect", "PerformByEffectParam()");
            resume = V23Site(hurt, "System.Void Moba.Skill.DoHurtEffect::TriggerActorBehit(System.Int64)", true).Next;
            il = hurt.Body.GetILProcessor();
            il.InsertBefore(resume, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(resume, il.Create(OpCodes.Call, V23Hook(mod, hooks, "System.Void",
                "OnDoHurtAfterTriggerActorBehit(Moba.Skill.DoHurtEffect)")));

            foreach (string type in new string[] { "Moba.BattleTower", "Moba.BattleBase" })
            {
                MethodDefinition init = V23Void(mod, verified, type, "InitOnStart()");
                Instruction after = V23Site(init, "System.Void Moba.BattleActor::InitOnStart()", true).Next;
                il = init.Body.GetILProcessor();
                il.InsertBefore(after, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(after, il.Create(OpCodes.Call, V23Hook(mod, hooks, "System.Void", "SyncBuilding(Moba.BattleActor)")));
            }

            const string buff = "MAMI_Logic.MasterBuffEffectLocal";
            PrependBoolInterceptVoid(V23Void(mod, verified, buff, "CheckOtherHeroBuff(Moba.BattleActor)"),
                V23Hook(mod, hooks, "System.Boolean", "MissingBuffActor(Moba.BattleActor)"), Instruction.Create(OpCodes.Ldarg_1));
            PrependBoolInterceptVoid(V23Void(mod, verified, buff, "OnMasterBuffExit()"),
                V23Hook(mod, hooks, "System.Boolean", "MissingMasterOwner(MAMI_Logic.MasterBuffEffectLocal)"), Instruction.Create(OpCodes.Ldarg_0));
            MethodReference sync = V23Hook(mod, hooks, "System.Boolean", "ShouldUseAuthoritativeNav()");
            PrependBoolInterceptVoid(V23Void(mod, verified, "Moba.BattleDriver", "ControllerFramTick()"), sync);
            MethodDefinition hp = V23Void(mod, verified, "MAMI_Logic.DamageCalculator", "SetAttrHp(System.Int64)");
            Instruction editor = V23Site(hp, "System.Int64 BattleEditorTest::ShowEditorDamage(System.Int64,System.Boolean,System.Boolean,System.Boolean)", false);
            Instruction viewer = V23Site(hp, "Moba.BattleActor Moba.BattleUitls::GetOwnerControlledActor()", false);
            if (viewer.Offset >= editor.Offset || editor.Next.Operand != hp.Parameters[0] ||
                (editor.Next.OpCode != OpCodes.Starg && editor.Next.OpCode != OpCodes.Starg_S))
                throw new InvalidOperationException("Unexpected SetAttrHp editor block");
            il = hp.Body.GetILProcessor();
            il.InsertBefore(viewer, il.Create(OpCodes.Call, sync));
            il.InsertBefore(viewer, il.Create(OpCodes.Brtrue, editor.Next.Next));

            MethodDefinition remote = V23Void(mod, verified, "Moba.Move.RunBehaviorMesh", "RemoteCheckInit()");
            const string ae = "Moba.ActorExecuteProxy/AEType";
            int hits = 0;
            foreach (Instruction ins in new List<Instruction>(remote.Body.Instructions))
            {
                if (ins.OpCode != OpCodes.Ldfld || ins.Operand.ToString() != ae + " Moba.ActorExecuteProxy/CmdExecute::mType") continue;
                remote.Body.GetILProcessor().InsertAfter(ins, Instruction.Create(OpCodes.Call,
                    V23Hook(mod, hooks, ae, "LocalRunType(" + ae + ")")));
                ++hits;
            }
            V23Hits(remote.FullName, hits, 1);

            MethodDefinition recover = Wave3Target(mod, "Moba.BattleHero", "System.Int64 Moba.BattleHero::GetRecoverTime()", false);
            ExpandShortBranches(recover.Body);
            MethodReference adjust = V23Hook(mod, hooks, "System.Int64", "AdjustModeRecoverTime(System.Int64)");
            // Converge the online prefix, observer and native exits at one adjustment.
            V23Site(recover, "System.Int64 WemobaLan.LanHooks::TryGetOnlineHeroRecoverTime(Moba.BattleHero)", false);
            V23Site(recover, "System.Int64 Moba.BattleHero::GetOBRecoverTime()", true);
            V23Site(recover, "System.Int64 Moba.BattleHero::GetPVCRecoverTime()", true);
            il = recover.Body.GetILProcessor();
            Instruction epilogue = il.Create(OpCodes.Call, adjust);
            hits = 0;
            foreach (Instruction ret in recover.Body.Instructions)
            {
                if (ret.OpCode != OpCodes.Ret) continue;
                ret.OpCode = OpCodes.Br;
                ret.Operand = epilogue;
                ++hits;
            }
            V23Hits(recover.FullName + " online/OB/native", hits, 3);
            il.Append(epilogue);
            il.Append(il.Create(OpCodes.Ret));
            V23Site(recover, adjust.FullName, false);
            verified.Add(recover);
            Console.WriteLine("[Wave4V23] Verified command, warning fetches (1+2+2), aggro, buildings, teardown, deterministic guards and respawn.");
        }
    }
}
