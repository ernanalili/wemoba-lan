using System;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WemobaPatcher
{
    public static partial class Program
    {
        // Abort on chassis drift. Validate the actual argument stack contract
        // as well as the number of matching v55 call sites.
        private static MethodDefinition Site(ModuleDefinition mod, string type, string name, int args)
        {
            MethodDefinition md = RequireMethod(RequireType(mod, type), name, args);
            ExpandShortBranches(md.Body);
            return md;
        }

        private static Instruction CallAt(MethodDefinition md, string type, string name, int count, int index)
        {
            Instruction result = null;
            int hits = 0;
            foreach (Instruction ins in md.Body.Instructions)
            {
                MethodReference mr = ins.Operand as MethodReference;
                if (mr == null || (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) ||
                    mr.Name != name || (type != null && mr.DeclaringType.FullName != type)) continue;
                if (hits++ == index) result = ins;
            }
            if (result == null || hits != count)
                throw new InvalidOperationException(md.FullName + " expected " + count + " " + name + ", found " + hits);
            return result;
        }

        private static void Redirect(MethodDefinition md, Instruction ins, TypeDefinition hooks, string name)
        {
            MethodReference old = (MethodReference)ins.Operand;
            int offset = old.HasThis ? 1 : 0;
            MethodReference hook = ImportHook(md.Module, hooks, name, old.Parameters.Count + offset);
            if (hook.HasThis || hook.ReturnType.FullName != old.ReturnType.FullName) throw new InvalidOperationException(name);
            for (int i = 0; i < hook.Parameters.Count; ++i)
            {
                string arg = i < offset ? old.DeclaringType.FullName : old.Parameters[i - offset].ParameterType.FullName;
                if (hook.Parameters[i].ParameterType.FullName != arg)
                    throw new InvalidOperationException(name + ": expected " + arg);
            }
            ins.OpCode = OpCodes.Call;
            ins.Operand = hook;
        }

        private static void FinishSite(MethodDefinition md)
        {
            VerifyPatchedMethodStackBalance(md);
            Console.WriteLine("[Phase2A] " + md.FullName);
        }

        private static void ForwardVoid(MethodDefinition md, TypeDefinition hooks, string name)
        {
            if (!md.HasThis || md.Parameters.Count != 0 || md.ReturnType.FullName != "System.Void")
                throw new InvalidOperationException(md.FullName);
            md.Body = new MethodBody(md);
            ILProcessor il = md.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, md);
            Redirect(md, md.Body.Instructions[1], hooks, name);
            il.Emit(OpCodes.Ret);
            FinishSite(md);
        }

        private static void Blank(Instruction first, Instruction stop)
        {
            for (Instruction i = first; i != stop; i = i.Next)
            {
                if (i == null) throw new InvalidOperationException("Unexpected IL range");
                i.OpCode = OpCodes.Nop;
                i.Operand = null;
            }
        }

        private static void MoveLocalTick(ModuleDefinition mod, TypeDefinition perf)
        {
            const string type = "Moba.LocalBattleDriver";
            MethodDefinition fixedTick = Site(mod, type, "OnFixedUpdate", 0);
            MethodDefinition tick = Site(mod, type, "OnUpdate", 0);
            Instruction first = CallAt(fixedTick, type, "UpdateLogic", 1, 0).Previous;
            Instruction afterBase = CallAt(tick, "Moba.BattleDriver", "OnUpdate", 1, 0).Next;
            Instruction afterRender = CallAt(tick, "Moba.Battle", "OnUpdate", 1, 0).Next;
            Instruction end = tick.Body.Instructions[tick.Body.Instructions.Count - 1];
            CallAt(fixedTick, "WemobaLan.LanHooks", "OnOfflineBattleFrameTick", 1, 0);
            CallAt(fixedTick, "WemobaLan.LanHooks", "OnLocalDriverTick", 1, 0);
            CallAt(tick, "WemobaLan.LanHooks", "ShouldSkipLocalDriverUpdate", 1, 0);
            if (first.OpCode != OpCodes.Ldarg_0 || end.OpCode != OpCodes.Ret ||
                end.Previous.OpCode != OpCodes.Stfld || ((FieldReference)end.Previous.Operand).Name != "fCurrElaspedTime")
                throw new InvalidOperationException(type);
            // Move both existing post-step callbacks inside the sandbox pause gate.
            ILProcessor il = tick.Body.GetILProcessor();
            for (Instruction i = first; i.OpCode != OpCodes.Ret; i = i.Next)
            {
                if (i.OpCode == OpCodes.Ldarg_0) il.InsertBefore(afterBase, il.Create(OpCodes.Ldarg_0));
                else if (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt)
                    il.InsertBefore(afterBase, il.Create(i.OpCode, (MethodReference)i.Operand));
                else throw new InvalidOperationException(i.ToString());
            }
            Blank(first, fixedTick.Body.Instructions[fixedTick.Body.Instructions.Count - 1]);
            Blank(afterRender, end); // StepLocal accumulates delta once, before rendering.
            ForwardVoid(Site(mod, type, "UpdateLogic", 0), perf, "StepLocal");
            FinishSite(fixedTick);
            FinishSite(tick);
        }

        private static void PatchRendering(ModuleDefinition mod, TypeDefinition render)
        {
            const string chain = "PostProcessChain";
            // LodDistortChange may retire an active SD chain at a tier switch.
            // Never synchronously free a camera/material used by the previous draw.
            MethodDefinition disable = Site(mod, "DistortEffect", "OnDisable", 0);
            MethodDefinition release = Site(mod, "DistortEffect", "RelaseRenderTexture", 0);
            MethodReference destroy = (MethodReference)CallAt(release, "UnityEngine.Object", "Destroy", 2, 0).Operand;
            for (int i = 2; i > 0; --i)
            {
                Instruction immediate = CallAt(disable, "UnityEngine.Object", "DestroyImmediate", i, 0);
                if (destroy.Parameters.Count != 1 || ((MethodReference)immediate.Operand).Parameters.Count != 1)
                    throw new InvalidOperationException(disable.FullName);
                immediate.Operand = destroy;
            }
            FinishSite(disable);
            MethodDefinition md = Site(mod, chain, "OnEnable", 0);
            PrependBoolInterceptVoid(md, ImportHook(mod, render, "EnableLow", 1), Instruction.Create(OpCodes.Ldarg_0));
            FinishSite(md);
            ForwardVoid(Site(mod, chain, "CreateRenderTexture", 0), render, "Configure");
            ForwardVoid(Site(mod, chain, "Update", 0), render, "UpdateChain");
            ForwardVoid(Site(mod, chain, "OnDisable", 0), render, "DisableChain");
            ForwardVoid(Site(mod, "PostProcessChainInternal", "Start", 0), render, "StartFinal");
            md = Site(mod, chain, "OnPreRender", 0);
            PrependBoolInterceptVoid(md, ImportHook(mod, render, "SkipDistort", 1), Instruction.Create(OpCodes.Ldarg_0));
            FinishSite(md);
            md = Site(mod, chain, "PostProcess", 1);
            if (md.Parameters[0].ParameterType.FullName != "UnityEngine.RenderTexture") throw new InvalidOperationException(md.FullName);
            PrependBoolInterceptVoid(md, ImportHook(mod, render, "BlitLow", 2),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            FinishSite(md);
            foreach (string spec in new string[] {
                "LongPress FingerMoveHandler 1 WorldToScreenPoint",
                "Moba.BattleActorPicker PickCharacter 2 ScreenPointToRay",
                "Moba.BattleActorPicker PickPointAtGround 2 ScreenToWorldPoint ScreenPointToRay",
                "Moba.SkillRecogizeHandle OnSkillRecognize 4 ScreenToWorldPoint",
                "Gesture GetTouchToWordlPoint 2 ScreenToWorldPoint ScreenToWorldPoint" })
            {
                string[] a = spec.Split(' ');
                md = Site(mod, a[0], a[1], int.Parse(a[2]));
                for (int i = 3; i < a.Length; ++i)
                {
                    int expected = i + 1 < a.Length && a[i] == a[i + 1] ? 2 : 1;
                    Redirect(md, CallAt(md, "UnityEngine.Camera", a[i], expected, 0), render, a[i]);
                }
                FinishSite(md);
            }
        }

        private static void PatchCooldownLabel(MethodDefinition md, TypeDefinition perf)
        {
            Instruction label = CallAt(md, "UILabel", "set_text", 1, 0);
            Instruction str = CallAt(md, "System.Int32", "ToString", 1, 0);
            if (str.Next != label || str.Previous.OpCode != OpCodes.Ldloca_S ||
                !((str.Previous.Previous.OpCode == OpCodes.Stloc_S && str.Previous.Operand == str.Previous.Previous.Operand) ||
                  (str.Previous.Previous.OpCode == OpCodes.Stloc_0 && ((VariableDefinition)str.Previous.Operand).Index == 0)))
                throw new InvalidOperationException(md.FullName);
            Blank(str.Previous.Previous, label);
            label.OpCode = OpCodes.Call;
            label.Operand = ImportHook(md.Module, perf, "CooldownLabel", 2);
            FinishSite(md);
        }

        private static void ApplyPhase2A(ModuleDefinition mod, ModuleDefinition runtime)
        {
            TypeDefinition perf = RequireType(runtime, "WemobaLan.WemobaBattlePerf");
            PatchRendering(mod, RequireType(runtime, "WemobaLan.WemobaBattleResolution"));
            MoveLocalTick(mod, perf);
            MethodDefinition md = Site(mod, "PlaySkill", "Update", 0);
            Redirect(md, CallAt(md, "UISprite", "set_fillAmount", 4, 1), perf, "Fill");
            PatchCooldownLabel(md, perf);
            PatchCooldownLabel(Site(mod, "PlaySkill", "OnPlayCD", 0), perf);

            md = Site(mod, "PVPBuff", "Update", 0);
            for (int i = 3; i > 0; --i) Redirect(md, CallAt(md, "UISprite", "set_fillAmount", i, 0), perf, "Fill");
            FinishSite(md);
            ForwardVoid(Site(mod, "UnitHeadInfo", "UpdateRangeAndPos", 0), perf, "HeadPosition");
            md = Site(mod, "UIPanel", "LateUpdate", 0);
            Redirect(md, CallAt(md, "UIPanel", "UpdateSelf", 1, 0), perf, "UpdatePanel");
            FinishSite(md);

            md = Site(mod, "HUDText", "Add", 10);
            Instruction create = CallAt(md, "HUDText", "Create", 1, 0);
            Instruction sort = CallAt(md, null, "Sort", 1, 0);
            Instruction set = CallAt(md, "DynamicArtFontLable", "set_text", 1, 0);
            if (sort.Next.OpCode != OpCodes.Ret || sort.Previous.OpCode != OpCodes.Newobj ||
                sort.Previous.Previous.OpCode != OpCodes.Ldftn || create.Previous.OpCode != OpCodes.Ldarg_0)
                throw new InvalidOperationException(md.FullName);
            Blank(set.Next, sort.Next);
            ILProcessor il = md.Body.GetILProcessor();
            il.InsertAfter(set, il.Create(OpCodes.Call, ImportHook(mod, perf, "TrackText", 1)));
            il.InsertAfter(set, il.Create(OpCodes.Ldarg_0));
            FinishSite(md);
            md = Site(mod, "HUDText", "Update", 0);
            PrependBoolInterceptVoid(md, ImportHook(mod, perf, "SkipText", 1), Instruction.Create(OpCodes.Ldarg_0));
            FinishSite(md);

            md = Site(mod, "PingDelay", "FixedUpdate", 0);
            // The containing branch already requires non-SINGLE battle.
            Instruction stat = CallAt(md, "PingDelay", "ShowPackStat", 1, 0);
            if (stat.Previous.OpCode != OpCodes.Ldarg_0) throw new InvalidOperationException(md.FullName);
            Blank(stat.Previous, stat.Next);
            FinishSite(md);

            md = Site(mod, "Moba.EnemyItem", "LateUpdate", 0);
            il = md.Body.GetILProcessor();
            Instruction start = CallAt(md, "Moba.EnemyItem", "UpdateBlood", 1, 0).Previous;
            // RefreshStatus also enables/disables the click target. Keep it at input rate.
            Instruction link = CallAt(md, "Moba.EnemyItem", "RefreshStatus", 1, 0).Previous;
            if (link.OpCode != OpCodes.Ldarg_0 || link != start.Next.Next) throw new InvalidOperationException(md.FullName);
            il.InsertBefore(start, il.Create(OpCodes.Call, ImportHook(mod, perf, "SkipPortrait", 0)));
            il.InsertBefore(start, il.Create(OpCodes.Brtrue, link));
            FinishSite(md);
            md = Site(mod, "AllyHeroInfo", "Update", 0);
            PrependBoolInterceptVoid(md, ImportHook(mod, perf, "SkipPortrait", 0));
            for (int i = 2; i > 0; --i) Redirect(md, CallAt(md, "UISprite", "set_spriteName", i, 0), perf, "PortraitIcon");
            FinishSite(md);

            ForwardVoid(Site(mod, "ResPoolForNc", "Update", 0), perf, "UpdatePools");
            md = Site(mod, "ResPoolForNc", "DeInit", 0);
            il = md.Body.GetILProcessor();
            start = md.Body.Instructions[0];
            il.InsertBefore(start, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(start, il.Create(OpCodes.Call, ImportHook(mod, perf, "ClearPools", 1)));
            FinishSite(md);
            md = Site(mod, "MAMI.MobaGamePlayData", "UpdateBattleTimeSec", 1);
            Instruction fmt = CallAt(md, "System.String", "Format", 1, 0);
            Instruction literal = fmt.Previous.Previous.Previous.Previous.Previous;
            if ((string)literal.Operand != "{0:00}:{1:00}" || fmt.Previous.OpCode != OpCodes.Box ||
                fmt.Previous.Previous.Previous.OpCode != OpCodes.Box) throw new InvalidOperationException(md.FullName);
            Blank(literal, literal.Next);
            Blank(fmt.Previous, fmt);
            Blank(fmt.Previous.Previous.Previous, fmt.Previous.Previous);
            fmt.Operand = ImportHook(mod, perf, "Clock", 2);
            FinishSite(md);
        }
    }
}
