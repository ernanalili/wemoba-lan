using System;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WemobaPatcher
{
    public static partial class Program
    {
        // Keep the original body reachable exclusively through the offline edge.
        private static void ApplyRouteB(ModuleDefinition mod, TypeDefinition hooks)
        {
            MethodReference gate = ImportHook(mod, hooks, "ShouldUseAuthoritativeNav", 0);
            // The stock click-to-move demo is the only caller of PortalManager.
            PrependBoolInterceptVoid(RequireMethod(RequireType(mod, "AgentController"), "Update", 0), gate);
            // The demo animator also reads native agent velocities independently of Update.
            PrependBoolInterceptVoid(RequireMethod(RequireType(mod, "NavMeshExtension.AgentAnimator"), "OnAnimatorMove", 0), gate);
            string[] entries = {
                "Moba.MeshMap.MeshMapMgr HasObstructBetween 2",
                "Moba.MeshMap.MeshMapMgr IsPostionCanReach 1",
                "Moba.MeshMap.MeshMapMgr IsPostionCanReachEx 1",
                "Moba.MeshMap.MeshMapMgr GetPositionAround 2",
                "Moba.MeshMap.MeshMapMgr ConvertServerPosToClient 2",
                "Moba.Move.MoveAdjust DoMeshAdjust 2",
                "Moba.MeshMap.MeshMapMgr IsActorInCanReach 1",
                "Moba.MeshMap.MeshMapMgr IsPositionInGrass 1",
                "Moba.MeshMap.MapBaseY GetBaseY 0 GetMapBaseY",
                "Moba.MeshMap.MapBaseY CalcBaseY 1 CalcMapBaseY",
                "Moba.Move.ActorMoveAgent Create 1 TryCreateOnlineDeterministicMoveAgent"
            };
            foreach (string entry in entries)
            {
                string[] parts = entry.Split(' ');
                MethodDefinition md = RequireMethod(RequireType(mod, parts[0]), parts[1], int.Parse(parts[2]));
                int count = md.Parameters.Count + (md.HasThis ? 1 : 0);
                MethodReference hook = ImportHook(mod, hooks, parts.Length == 4 ? parts[3] : parts[1], count);
                if (hook.ReturnType.FullName != md.ReturnType.FullName) throw new InvalidOperationException(entry);
                Instruction start = md.Body.Instructions[0];
                ILProcessor il = md.Body.GetILProcessor();
                il.InsertBefore(start, il.Create(OpCodes.Call, gate));
                il.InsertBefore(start, il.Create(OpCodes.Brfalse, start));
                for (int i = 0; i < count; ++i)
                {
                    TypeReference arg = md.HasThis && i == 0 ? (TypeReference)md.DeclaringType :
                        md.Parameters[i - (md.HasThis ? 1 : 0)].ParameterType;
                    if (hook.Parameters[i].ParameterType.FullName != arg.FullName)
                        throw new InvalidOperationException(entry + " argument " + i);
                    il.InsertBefore(start, il.Create(i == 0 ? OpCodes.Ldarg_0 : i == 1 ? OpCodes.Ldarg_1 : OpCodes.Ldarg_2));
                }
                il.InsertBefore(start, il.Create(OpCodes.Call, hook));
                il.InsertBefore(start, il.Create(OpCodes.Ret));
                Console.WriteLine("[Route B] " + md.FullName);
            }

            MethodDefinition set = RequireMethod(RequireType(mod, "Moba.BattlePlayerManager"), "SetControlPlayerId", 1);
            ExpandShortBranches(set.Body);
            VariableDefinition actor = null;
            foreach (VariableDefinition v in set.Body.Variables)
                if (v.VariableType.FullName == "ActorMovement") actor = v;
            Instruction hd = null;
            foreach (Instruction ins in set.Body.Instructions)
                if (ins.OpCode == OpCodes.Ldsfld && ((FieldReference)ins.Operand).Name == "m_isInHDScene") hd = ins;
            if (actor == null || hd == null || hd.Next.OpCode != OpCodes.Brfalse)
                throw new InvalidOperationException("Unexpected SetControlPlayerId HD block");
            Instruction end = (Instruction)hd.Next.Operand;
            if (end.OpCode != OpCodes.Ldstr || (string)end.Operand != "OnSetControlPlayerId")
                throw new InvalidOperationException("Missing control player broadcast");
            hd.OpCode = OpCodes.Ldloc;
            hd.Operand = actor;
            hd.Next.OpCode = OpCodes.Call;
            hd.Next.Operand = ImportHook(mod, hooks, "AttachHdTouchProxy", 1);
            while (hd.Next.Next != end) set.Body.GetILProcessor().Remove(hd.Next.Next);
            Console.WriteLine("[Route B] " + set.FullName);
        }
    }
}
