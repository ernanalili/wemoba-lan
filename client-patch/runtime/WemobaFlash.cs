using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    public static partial class LanHooks
    {
        internal const int FlashId = 9000004;
        internal const int FlashRange = 70000;

        private static readonly int[] FlashCos = { 10000, 9962, 9848, 9659 };
        private static readonly int[] FlashSin = { 0, 872, 1736, 2588 };

        private static LogicVector3 FlashLanding(LogicVector3 src, LogicVector3 dir)
        {
            dir = HorizontalOffsetD4(dir,10000);
            if (dir.x == 0 && dir.z == 0) return src;
            bool routeB = ShouldUseAuthoritativeNav();
            // Longest safe displacement, breaking ties by angle then fixed side.
            // Round the divisor up so truncation never puts a candidate beyond 7 m.
            LogicVector3 best = src;
            int bestDistance = 0;
            for (int i = 0; i < 7 && bestDistance < FlashRange; ++i)
            {
                int angle = (i + 1) / 2;
                int sin = (i & 1) == 0 ? -FlashSin[angle] : FlashSin[angle];
                long x = dir.x * FlashCos[angle] - dir.z * sin;
                long z = dir.z * FlashCos[angle] + dir.x * sin;
                long square = x*x + z*z;
                long length = ISqrt64Hooks(square);
                if (length*length < square) ++length;
                for (int distance = FlashRange; distance >= 5000 && distance > bestDistance; distance -= 1000)
                {
                    LogicVector3 p = src + new LogicVector3((int)(x*distance/length), 0, (int)(z*distance/length));
                    if (!routeB)
                    {
                        Vector3 pos = p.ToFloat();
                        if (!BattleDriver.Instance.CurrentBattle.mMeshMap.GetPositionAround(ref pos, .1f)) continue;
                        p = LogicVector3.FromFloat(pos);
                        long dx = p.x - src.x, dz = p.z - src.z;
                        if (dx*dx + dz*dz > (long)FlashRange*FlashRange || dx*dx + dz*dz < 25000000) continue;
                    }
                    else
                    {
                        int poly;
                        LogicVector3 hit;
                        if (!Nav.ContainsPointD4(p.x,p.z,out poly) || !ClearForHero(p.x,p.z)) continue;
                        if (Nav.ClipBuildingD4(src.x,src.z,ref p.x,ref p.z) ||
                            RaycastOnlineDynamicObstructs(src,p,out hit)) continue;
                    }
                    best = p;
                    bestDistance = distance;
                    break;
                }
            }
            return best;
        }

        internal enum HookFlash { None, Denied, Windup, Released }

        private static bool IsBlockedByCaptainUltPull(BattleActor actor)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return false;
            if (actor == null || actor.actorInfo == null || actor.actorInfo.behavior == null) return false;
            Buff b32 = actor.actorInfo.behavior.GetBuff(160032);
            if (b32 != null && !b32.bFinished && !b32.bIsStoped) return true;
            Buff b35 = actor.actorInfo.behavior.GetBuff(160035);
            return b35 != null && !b35.bFinished && !b35.bIsStoped;
        }

        internal static HookFlash HookWindow(BattleActor actor, out SkillFlow source)
        {
            LogicState state = actor.behavior.logicMovement.state;
            source = WemobaCastContinuation.Source(state);
            if (state == null) return HookFlash.None;
            if (state.stateId == ActorStateId.Spell && actor.actorInfo.iRole == 55) return HookFlash.Denied;
            if (source != null && source.skillData.iSkillId/100 == 15503) return HookFlash.Denied;
            if (source == null && (state.stateId == ActorStateId.Standing || state.stateId == ActorStateId.Running))
            {
                // NormalAttack can finish before the return. Only the live logic
                // node counts, never the lifetime of a render-driven line effect.
                if (actor.actorInfo.iRole != 55) return HookFlash.None;
                System.Collections.Generic.List<SkillFlow> flows = BattleDriver.Instance.skillFlowMgr.playingFlow;
                for (int i = flows.Count-1; i >= 0 && source == null; --i)
                {
                    SkillFlow f = flows[i];
                    if (f.state != SkillFlowState.Running || f.actor != actor.actorInfo || f.skill == null ||
                        f.skillInfo.bIsBuff || WemobaFlashPolicy.Tier(f.skillData.iSkillId) != WemobaFlashPolicy.Hook) continue;
                    for (int j = 0; j < f.runningNode.Count; ++j)
                    {
                        SkillNode n = f.runningNode[j];
                        if (n is ActorStateNode && n.iId == 35 && !n.bIsEnd && n.CurrState == NodeState.Running)
                        { source = f; break; }
                    }
                }
            }
            if (source == null || WemobaFlashPolicy.Tier(source.skillData.iSkillId) != WemobaFlashPolicy.Hook)
                return HookFlash.None;
            MobaSkill flash = actor.behavior.FindSkillById(FlashId);
            if (source.state != SkillFlowState.Running || source.actor != actor.actorInfo || source.skillInfo.bIsBuff ||
                flash == null || flash.skillData.iSkillId != FlashId || !WemobaHeroFixes.CanHookFlash(flash,source))
                return HookFlash.Denied;
            if (!WemobaCastContinuation.BeforeArrow(source)) return HookFlash.Released;
            if (state.stateId == ActorStateId.Attacking)
            {
                MAMI_Logic.SkillLS.OpMethod ls = state.GetSkillLSMethod();
                if (ls != null && ls.IsInQianYao()) return HookFlash.Windup;
            }
            return HookFlash.Denied;
        }

        public static bool FlashGesturePreClick(MobaSkill skill, bool showText, bool preCheck)
        {
            if (skill.skillData.iSkillId == WemobaHeroFixes.StasisId)
                return skill.PreClick(showText, true) && WemobaHeroFixes.CanStasis(skill);
            if (WemobaHeroFixes.SmiteWindow(skill))
            {
                if (!BattleUitls.IsArenaMode() && WemobaHeroFixes.CanSmite(skill)) return true;
                if (showText) skill.PreClick(true, preCheck);
                return false;
            }
            if (skill.skillData.iSkillId == FlashId)
            {
                if (IsBlockedByCaptainUltPull(skill.owner.battleActor)) return false;
                SkillFlow source;
                HookFlash phase = HookWindow(skill.owner.battleActor,out source);
                if (phase != HookFlash.None) return phase != HookFlash.Denied;
            }
            return skill.PreClick(showText, preCheck || (skill.skillData.iSkillId == FlashId &&
                FlashComboWindow(skill.owner.behavior.logicMovement.state)));
        }

        internal static bool FlashComboWindow(LogicState state)
        {
            SkillFlow flow = WemobaCastContinuation.Source(state);
            if (flow == null) return false;
            int tier = WemobaFlashPolicy.Tier(flow.skillData.iSkillId);
            if (state.stateId == ActorStateId.RunAttack)
                return tier == WemobaFlashPolicy.B && !flow.actor.battleActor.mSkillState.bInSkillMove;
            if (tier == WemobaFlashPolicy.C) return true;
            // The second ice skin in the PVP directory actually references the PVE graph.
            if (flow.skillData.iSkillId / 100 == 12202 && flow.name == "skillflow/skilla/bingnv_skilla03_fire_pifu02")
                return false;
            if (!state.GetSkillLSMethod().IsInQianYao()) return false;
            return tier == WemobaFlashPolicy.A1 || tier == WemobaFlashPolicy.A2 ||
                (tier == WemobaFlashPolicy.A3 && WemobaCastContinuation.BeforeArrow(flow));
        }

        private static void ShiftAim(SkillFlow flow, string key, LogicVector3 delta)
        {
            SkillVar aim = flow.globalDomain.GetVar(key);
            // Never write through an actor-backed transform (including the caster itself).
            if (aim != null && aim.type == SkillVarType.Transform)
                aim.GetTransform().position += delta;
        }

        private static void ShiftCastEffects(SkillFlow source, LogicVector3 src, LogicVector3 landing)
        {
            Vector3 origin = src.ToFloat(), delta = landing.ToFloat() - origin;
            for (int i = 0; i < source.runningNode.Count; ++i)
            {
                SNOnePoint point = source.runningNode[i] as SNOnePoint;
                if (point == null || point.bIsEnd || point.CurrState != NodeState.Running ||
                    !string.IsNullOrEmpty(point.graphicObjParent)) continue;
                SNAttack attack = point as SNAttack;
                EffectOnActorNode effect = point as EffectOnActorNode;
                GameObject obj = attack != null ? attack.mEffectObj : effect != null ? effect.effObject : null;
                if (obj == null) continue;
                Transform visual = obj.transform;
                if (point.graphicObjVirtualParent == "Attacker" ||
                    (string.IsNullOrEmpty(point.graphicObjVirtualParent) && (visual.position - origin).sqrMagnitude < .01f))
                    visual.position += delta;
            }
        }

        private static bool ConsumeFlash(AISystem ai, BattleInputArgs_PlaySkill args)
        {
            BattleActor actor = ai.m_Owner;
            if (!WemobaLanLockstepDriver.IsAliveForTargeting(actor) ||
                (ShouldUseAuthoritativeNav() && !WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame)) return true;
            if (!IsHumanControlledOperationActor(actor)) return false;
            if (IsBlockedByCaptainUltPull(actor)) return true;
            LogicState state = actor.behavior.logicMovement.state;
            if (args.dir.x == 0 && args.dir.z == 0) return true;
            SkillFlow flow;
            HookFlash phase = HookWindow(actor,out flow);
            if (phase != HookFlash.None) return phase == HookFlash.Denied || ExecuteCombo(ai,args);
            if (flow != null && WemobaFlashPolicy.Tier(flow.skillData.iSkillId) == WemobaFlashPolicy.C &&
                !WemobaCastContinuation.HasLanded(flow))
            {
                WemobaCastContinuation.Enqueue(actor, flow, args);
                return true;
            }
            if (actor.mSkillState.bInSkillMove) return true;
            if (FlashComboWindow(state)) return ExecuteCombo(ai, args);
            if (state != null && state.stateId == ActorStateId.RunAttack) return true;
            if (flow != null && !flow.skill.IsNormalSkill() && state.GetSkillLSMethod().IsInQianYao())
                return true;

            LogicVector3 src = actor.actorInfo.Transform.position;
            LogicVector3 dir = args.dir;
            args.dst = src + dir.ProductD4(FlashRange - 500);
            if (FlashLanding(src, args.dir) == src) return true;
            WemobaFlashIntent.Commit(actor, args.dir);
            return false;
        }

        internal static bool ExecuteCombo(AISystem ai, BattleInputArgs_PlaySkill args)
        {
            BattleActor actor = ai.m_Owner;
            if (IsBlockedByCaptainUltPull(actor)) return true;
            LogicVector3 src = actor.actorInfo.Transform.position;
            SkillFlow source;
            HookFlash phase = HookWindow(actor,out source);
            if (phase == HookFlash.Denied) return true;
            MobaSkill flash = actor.behavior.FindSkillById(FlashId);
            string failure = string.Empty;
            if (flash == null || flash.skillData.iSkillId != FlashId || flash.iRestCoolDownFrames > 0 ||
                !actor.mAutoCtrl.IsAICanUICmd() || !ai.IsEnableCmd() || !flash.mConsume.IsEnough() ||
                actor.actorInfo.attrib.GetState(ActorStateType.EPSI_CAN_NOT_SPELL_ATTACK) ||
                !actor.mTomatoMgr.CanCastSkillEx(flash.skillData) ||
                (phase == HookFlash.None && !actor.m_BuffCtrlEffect.IsCanCastSkill(ref failure, true)) ||
                !actor.OwnerBattle.GetBattleSkillPtSystem().IsSkillUnlock(actor.actorInfo, flash.skillData.iCapIndex / 10))
                return true;
            LogicVector3 landing = FlashLanding(src, args.dir);
            if (landing == src) return true;

            // Keep the live SkillLS and its facing. Only play the original two effects and flash text,
            // never the NormalAttack node or its shared-CD completion callback.
            SkillFlowMgr mgr = BattleDriver.Instance.skillFlowMgr;
            string path = actor.actorInfo.GetReplaceSkillPath(FlashId, flash.skillData.display);
            string key = path + "#combo";
            SkillTriggerParam param = new SkillTriggerParam { skillData = flash.skillData,
                specifiedPos = landing, findTarget = SkillFindTarget.FindPosition,
                bIsSetAttackState = false, iInstId = flash.GernerateInstId() };
            SkillInfoCarrier info = SkillInfoCarrier.New().Construct();
            info.attacker = actor.actorInfo;
            info.mobaSkill = flash;
            info.iInstId = param.iInstId;
            info.playSpeed = 10000;
            SkillVarDomain domain = SkillVarDomain.New().Construct();
            domain.SetVar("Attacker", SkillVar.New().Construct(actor));
            domain.SetVar("TargetPos", SkillVar.New().Construct(landing));
            int sourceGuid = source == null ? 0 : source.iGuid;
            actor.behavior.TriggerSkillCasting(flash, param);
            // The native abort hook already releases the carrier on stun/silence.
            bool aborted = ShouldAbortSkillAfterCastingTriggerV2(flash, info, false);
            bool valid = !aborted && WemobaAiVisionAndDodge.IsActorAliveValid(actor);
            if (valid)
            {
                SkillFlow afterSource;
                HookFlash afterPhase = HookWindow(actor,out afterSource);
                valid = phase == HookFlash.None ? afterPhase != HookFlash.Denied :
                    afterPhase == phase && object.ReferenceEquals(afterSource,source) &&
                    source.state == SkillFlowState.Running && source.iGuid == sourceGuid &&
                    WemobaHeroFixes.CanHookFlash(flash,source);
                // A non-hook source can also be retired or recycled by the trigger.
                if (source != null && (source.state != SkillFlowState.Running || source.iGuid != sourceGuid))
                    source = null;
            }
            if (!valid)
            {
                if (!aborted) info.DeleteThis();
                domain.DeleteThis();
                return true;
            }
            SkillFlow flow = mgr.GetCacheFlow(key);
            if (flow == null)
            {
                SkillFlowTemplate original = SkillFlowMgr.ParseTemplateByLowerName(path);
                SkillFlowTemplate effects = new SkillFlowTemplate();
                for (int i = 0; i < original.mSkillNodes.Count; ++i)
                {
                    SkillNode node = original.mSkillNodes[i];
                    if (node is EffectOnPostionNode || node is HurtNode)
                        effects.mSkillNodes.Add(node);
                }
                if (effects.mSkillNodes.Count != 3)
                    throw new System.InvalidOperationException("Unexpected Flash effect graph: " + path);
                flow = new SkillFlow(effects) { name = key };
            }
            int guid = mgr.PlayFlow(flow, info, domain);
            flow.state = SkillFlowState.Running;
            for (int i = 0; i < flow.template.mSkillNodes.Count; ++i)
                flow.ExecuteTemplateNode(flow.template.mSkillNodes[i], domain);
            flash.AddFlow(new SkillFlowHandle { flow = flow, iFlowGuid = guid });
            if (source != null)
            {
                int tier = WemobaFlashPolicy.Tier(source.skillData.iSkillId);
                // Panda S1 is A2 because its damage also uses the shifted aim.
                if (tier == WemobaFlashPolicy.A1 || source.skillData.iSkillId / 100 == 14001)
                    ShiftCastEffects(source, src, landing);
                if (tier == WemobaFlashPolicy.A2 || tier == WemobaFlashPolicy.A3 || phase == HookFlash.Windup)
                {
                    ShiftAim(source, "Target", landing - src);
                    if (source.skillData.iSkillId / 100 == 16503) ShiftAim(source, "SearchPos", landing - src);
                }
            }
            actor.SetActorPosition(landing);
            if (ShouldUseAuthoritativeNav())
                WemobaLanDeterministicMoveAgent.CommitTeleportD4(actor, landing);
            CommitCastMovement(actor, args.bManual);
            WemobaInputBuffer.Accept(actor.ActorId, FlashId);
            WemobaCastContinuation.Accepted(actor.ActorId, FlashId);
            flash.DoSkillCD();
            flash.mConsume.DoConsume();
            actor.behavior.OnMobaSkillCasted(flash, info);
            actor.behavior.TriggerSkillCastFinished(flash, param);
            return true;
        }
    }
}
