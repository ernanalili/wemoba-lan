using System.Collections.Generic;
using MAMI_Logic;
using MAMI_Logic.SkillLS;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    internal static class WemobaCastContinuation
    {
        private struct Pending
        {
            internal int ActorId, SourceSkillId, SourceInstId, SourceFlowGuid, NextSkillId, ExpireFrame;
            internal bool Manual;
            internal LogicVector3 Position, Direction;
        }

        // One slot per caster. Only the ordered list is iterated, in command arrival order.
        private static readonly List<Pending> Queue = new List<Pending>(10);
        private static readonly Dictionary<int, int> Damage = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> Windup = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> Landed = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> Allocated = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> Dispatched = new Dictionary<int, int>();
        private static bool draining;

        internal static void Reset()
        {
            Queue.Clear();
            Damage.Clear();
            Windup.Clear();
            Landed.Clear();
            Allocated.Clear();
            Dispatched.Clear();
        }

        internal static void Clear(int id)
        {
            for (int i = Queue.Count - 1; i >= 0; --i)
                if (Queue[i].ActorId == id) Queue.RemoveAt(i);
        }

        internal static void Interrupted(int guid)
        {
            if (LanHooks.ShouldUseAuthoritativeNav() && !WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame) return;
            for (int i = Queue.Count - 1; i >= 0; --i)
                if (Queue[i].SourceFlowGuid == guid) Queue.RemoveAt(i);
        }

        internal static void Accepted(int id, int skill)
        {
            for (int i = Queue.Count - 1; i >= 0; --i)
                if (Queue[i].ActorId == id && Queue[i].NextSkillId == skill) Queue.RemoveAt(i);
        }

        internal static SkillFlow Source(LogicState state)
        {
            if (state == null || (state.stateId != ActorStateId.Attacking && state.stateId != ActorStateId.RunAttack))
                return null;
            OpMethod op = state.GetSkillLSMethod();
            if (op == null || !op.IsSkillFlowValid()) return null;
            SkillInfoCarrier info = op.GetSkillInfoCarrier();
            if (info == null || info.mobaSkill == null) return null;
            List<SkillFlowHandle> flows = info.mobaSkill.playingFlows;
            for (int i = flows.Count - 1; i >= 0; --i)
                if (flows[i].IsValid() && flows[i].flow.skillInfo == info) return flows[i].flow;
            return null;
        }

        private static bool Matches(Dictionary<int, int> table, int actor, int guid)
        {
            int value;
            return table.TryGetValue(actor, out value) && value == guid;
        }

        internal static void AttackStage(SkillFlow flow, bool damage)
        {
            if (flow.skill == null || flow.skillInfo.bIsBuff || flow.actor.battleActor.ActorType != 0) return;
            if (damage) Damage[flow.actor.battleActor.ActorId] = flow.iGuid;
            else Windup[flow.actor.battleActor.ActorId] = flow.iGuid;
        }

        internal static void Arrow(SkillFlow flow)
        {
            if (flow.skill != null && WemobaFlashPolicy.Tier(flow.skillData.iSkillId) == WemobaFlashPolicy.A3)
                Allocated[flow.actor.battleActor.ActorId] = flow.iGuid;
        }

        internal static bool BeforeArrow(SkillFlow flow)
        {
            return !Matches(Allocated, flow.actor.battleActor.ActorId, flow.iGuid);
        }

        internal static void EndMove(HeroTimeMove node)
        {
            SkillFlow flow = node.owner;
            if (flow.skill == null || WemobaFlashPolicy.Tier(flow.skillData.iSkillId) != WemobaFlashPolicy.C) return;
            WemobaFlashIntent.EndMove(node);
            if (node.mState == HeroTimeMove.HState.AtEnd)
                Landed[flow.actor.battleActor.ActorId] = flow.iGuid;
            else Clear(flow.actor.battleActor.ActorId);
        }

        internal static bool HasLanded(SkillFlow flow)
        {
            return Matches(Landed, flow.actor.battleActor.ActorId, flow.iGuid);
        }

        private static bool Available(BattleActor actor)
        {
            return WemobaLanLockstepDriver.IsAliveForTargeting(actor) && actor.m_AISystem.IsEnableCmd() &&
                actor.mAutoCtrl.IsAICanUICmd() && !actor.m_BuffCtrlEffect.IsInDebuff() &&
                !actor.m_BuffCtrlEffect.IsInStory() && !actor.mTomatoMgr.HasTomato(Moba.Tomato.TomatoDef.Silence) &&
                !actor.actorInfo.attrib.GetState(ActorStateType.EPSI_CAN_NOT_SPELL_ATTACK);
        }

        internal static bool Direct(AISystem ai, BattleInputArgs_PlaySkill args)
        {
            int id = args.skillID;
            int group = id / 100;
            bool displacement = group == 17601 || group == 16002 || group == 16012;
            if (id != 7000001 && (id % 100 > 4 || (!displacement && group != 15402 && group != 16311 &&
                group != 19001 && group != 19802 && group != 18602 && group != 18804))) return false;
            BattleActor actor = ai.m_Owner;
            LogicState state = actor.behavior.logicMovement.state;
            SkillFlow flow = Source(state);
            int source = flow == null ? 0 : flow.skillData.iSkillId / 100;
            if (group == 18804) return source != 18801;
            if (group == 18602 && (source == 18601 || source == 18603)) return false;
            if (flow == null || state.stateId != ActorStateId.Attacking ||
                !state.GetSkillLSMethod().IsInQianYao() || flow.skill.IsNormalSkill()) return false;
            // Only defer a different skill that CmdPre would reject for windup.
            // Enqueue and Drain both require the exact currently equipped variant.
            if (displacement && (source == group || state.GetSkillLSMethod().CanTurnDir())) return false;
            if (!draining && (!LanHooks.ShouldUseAuthoritativeNav() || WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame))
                Enqueue(actor, flow, args);
            return true;
        }

        internal static void Enqueue(BattleActor actor, SkillFlow flow, BattleInputArgs_PlaySkill args)
        {
            if (!Available(actor)) return;
            MobaSkill next = actor.behavior.FindSkillById(args.skillID);
            if (next == null || next.skillData.iSkillId != args.skillID || next.iRestCoolDownFrames > 0 ||
                !next.mConsume.IsEnough()) return;
            Clear(actor.ActorId);
            Queue.Add(new Pending { ActorId = actor.ActorId, SourceSkillId = flow.skillData.iSkillId,
                SourceInstId = flow.skillInfo.iInstId, SourceFlowGuid = flow.iGuid, NextSkillId = args.skillID,
                ExpireFrame = actor.OwnerBattle.FrameCount + 15, Manual = args.bManual,
                Position = args.dst, Direction = args.dir });
            WemobaInputBuffer.Accept(actor.ActorId, args.skillID);
        }

        internal static void Drain()
        {
            if (draining || Queue.Count == 0 ||
                (LanHooks.ShouldUseAuthoritativeNav() && !WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame)) return;
            Battle battle = BattleDriver.Instance.CurrentBattle;
            int frame = battle.FrameCount;
            draining = true;
            try
            {
                for (int i = 0; i < Queue.Count;)
                {
                    Pending p = Queue[i];
                    BattleActor actor = battle.ActorManager.GetActorById(p.ActorId);
                    if (frame > p.ExpireFrame || !Available(actor))
                    {
                        Queue.RemoveAt(i);
                        continue;
                    }
                    LogicState state = actor.behavior.logicMovement.state;
                    SkillFlow flow = Source(state);
                    bool flash = p.NextSkillId == LanHooks.FlashId;
                    bool ready = flash ? Matches(Landed, p.ActorId, p.SourceFlowGuid) :
                        Matches(Damage, p.ActorId, p.SourceFlowGuid) && Matches(Windup, p.ActorId, p.SourceFlowGuid);
                    if (flow == null ? (!ready || state == null || state.stateId != ActorStateId.Standing) :
                        (flow.iGuid != p.SourceFlowGuid || flow.skillInfo.iInstId != p.SourceInstId ||
                         flow.skillData.iSkillId != p.SourceSkillId))
                    {
                        Queue.RemoveAt(i);
                        continue;
                    }
                    if (!ready || actor.mSkillState.bInSkillMove || Matches(Dispatched, p.ActorId, frame))
                    {
                        ++i;
                        continue;
                    }
                    Queue.RemoveAt(i);
                    MobaSkill next = actor.behavior.FindSkillById(p.NextSkillId);
                    if (next == null || next.skillData.iSkillId != p.NextSkillId) continue;
                    Dispatched[p.ActorId] = frame;
                    BattleInputArgs_PlaySkill args = new BattleInputArgs_PlaySkill();
                    args.Init(p.NextSkillId, p.Manual, p.Position, p.Direction);
                    if (flash) LanHooks.ExecuteCombo(actor.m_AISystem, args);
                    else
                    {
                        // Reuse native CmdPre targeting, CC, costs and CD. Never submit a second network input.
                        BattleInput input = new BattleInput();
                        input.Init(4, frame, 0, args);
                        actor.m_AISystem.AddCmd(input);
                    }
                }
            }
            finally { draining = false; }
        }
    }

    public static partial class LanHooks
    {
        public static void OnInterruptedFlow(SkillFlow flow) { WemobaCastContinuation.Interrupted(flow.iGuid); }
        public static void OnAfterSkillLogicUpdate() { WemobaCastContinuation.Drain(); }
        public static void OnAfterWindup(SNAttack node) { WemobaCastContinuation.AttackStage(node.owner, false); }
        public static void OnArrowAllocation(SkillFlow flow) { WemobaCastContinuation.Arrow(flow); }
        public static void OnAfterHeroMove(HeroTimeMove node) { WemobaCastContinuation.EndMove(node); }
    }
}
