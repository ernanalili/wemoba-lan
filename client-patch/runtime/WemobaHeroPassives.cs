using System;
using System.Collections.Generic;
using System.Reflection;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    public static partial class WemobaHeroFixes
    {
        private sealed class PassiveState
        {
            internal BattleActor Actor;
            internal ActorInfo Info;
            internal int Id, Role, Duration;
            internal long Ready, RapidReady, RapidEnd;
            internal bool Learned;
        }

        private static readonly List<PassiveState> Passives = new List<PassiveState>(10);
        private static readonly List<PassiveState> FreePassives = new List<PassiveState>(10);

        private static int BoundedInt(long value)
        {
            return (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, value));
        }

        private static bool LiveActor(ActorInfo info)
        {
            return info != null && !info.IsCleanUP && info.battleActor != null && !info.battleActor.IsInvalid &&
                !info.IsDead() && !info.attrib.bIsReborn && !info.attrib.bIsDyingSkill;
        }

        private static void ReleasePassive(int index)
        {
            PassiveState state = Passives[index];
            Passives.RemoveAt(index);
            state.Actor = null;
            state.Info = null;
            state.Ready = state.RapidReady = state.RapidEnd = state.Duration = 0;
            state.Learned = false;
            FreePassives.Add(state);
        }

        private static PassiveState StateFor(BattleActor actor)
        {
            for (int i = Passives.Count - 1; i >= 0; --i)
            {
                PassiveState s = Passives[i];
                if (s.Actor != actor && s.Id != actor.ActorId) continue;
                if (s.Actor == actor && s.Info == actor.actorInfo && s.Id == actor.ActorId && s.Role == actor.actorInfo.iRole) return s;
                ReleasePassive(i);
            }
            int last = FreePassives.Count - 1;
            PassiveState state = last < 0 ? new PassiveState() : FreePassives[last];
            if (last >= 0) FreePassives.RemoveAt(last);
            state.Actor = actor;
            state.Info = actor.actorInfo;
            state.Id = actor.ActorId;
            state.Role = actor.actorInfo.iRole;
            Passives.Add(state);
            return state;
        }

        internal static void EndHeroLife(BattleActor actor)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            for (int i = Passives.Count - 1; i >= 0; --i)
                if (Passives[i].Actor == actor) ReleasePassive(i);
            for (int i = MonkeyCasts.Count - 1; i >= 0; --i)
            {
                if (MonkeyCasts[i].Owner != actor) continue;
                ReleaseClone(MonkeyCasts[i]);
                MonkeyCasts.RemoveAt(i);
            }
            // Invalidate only this caster's unfinished blade callbacks, including
            // any queued last hit that could otherwise land after a fast respawn.
            if (actor.actorInfo.iRole != 97 || BattleDriver.Instance == null || BattleDriver.Instance.skillFlowMgr == null) return;
            List<SkillFlow> flows = BattleDriver.Instance.skillFlowMgr.playingFlow;
            for (int i = 0; i < flows.Count; ++i)
            {
                SkillFlow flow = flows[i];
                if (flow.actor != actor.actorInfo || flow.skill == null || flow.state != SkillFlowState.Running) continue;
                int group = flow.skillData.iSkillId / 10;
                if (group == 197010 || group == 197030 || group == 197200) flow.skillInfo.SkillVar3 = -1;
            }
        }

        // Round up once at the 15 Hz boundary. The normal timer keeps running
        // during the umbrella window, from the most recent empowered hit.
        private static void Spend(PassiveState state, long now, int baseD4)
        {
            long cdr = state.Actor.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_CD_REDUCTION);
            long duration = (long)baseD4 * (10000L - Math.Min(10000L, cdr)) / 10000L;
            state.Duration = Math.Max(1, (int)((duration * 15L + 9999L) / 10000L));
            state.Ready = now + state.Duration;
        }

        private static bool RapidStrike(BattleActor actor)
        {
            for (int i = 0; i < Passives.Count; ++i)
            {
                PassiveState s = Passives[i];
                if (s.Actor == actor && s.Info == actor.actorInfo && s.Id == actor.ActorId && s.Role == 27)
                    return actor.OwnerBattle.FrameCount < s.RapidEnd;
            }
            return false;
        }

        private static void TickPassive(BattleHero hero)
        {
            ActorInfo owner = hero.actorInfo;
            if (!LiveActor(owner) || owner.behavior == null || owner.behavior.containerArray == null) return;
            PassiveState state = StateFor(hero);
            if (owner.iRole == 27)
            {
                state.Learned = true;
                return;
            }
            MobaSkill decoy = owner.behavior.containerArray.FindSkillByCap(20);
            state.Learned = decoy != null && decoy.skillData.iSkillId >= 1380100 && decoy.skillData.iSkillId <= 1380104 &&
                (owner.behavior.GetMobaSkillLevel(20) > 0 || decoy.skillData.iSkillId == 1380100);
            int now = hero.OwnerBattle.FrameCount;
            if (!state.Learned || now < state.Ready) return;
            long hp = owner.attrib.GetAttr(AttrType.EN_ATTR_HP);
            if (hp <= 0 || hp * 4L >= owner.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP)) return;

            Spend(state, now, 450000);
            InterruptMonkeySpin(owner);
            AlignSkillFlowGeometry(decoy);
            StartDecoy(owner);
            // Play the native phase directly. PlaySkill would charge mana and reset active CD.
            SkillFlowHandle escape = MobaSkill.JustPlayFlow(owner, owner, decoy.skillData.iSkillId);
            if (!escape.IsValid()) throw new InvalidOperationException("Missing Wukong decoy flow");
            // This hook runs after the manager's tick. Dispatch the already queued
            // phase-zero SEWithPosRequest now, without advancing the flow clock.
            escape.flow.requestCtrl.DoLogicUpdate();
        }

        private static void StartDecoy(ActorInfo owner)
        {
            BeginMonkeyCast(owner);
            if (owner.iRole == 38) MonkeySpeedHook.Install(owner);
            owner.behavior.Addbuff(WemobaDataOverlay.MonkeySpeedBuff, owner, 1, false, 0, 15000, owner);
        }

        private const BindingFlags NodeFields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly FieldInfo ChannelTime = typeof(SNAttack).GetField("mTimePassed", NodeFields);
        private static readonly FieldInfo SpinTime = typeof(Repeat).GetField("timePassed", NodeFields);

        private static void InterruptMonkeySpin(ActorInfo owner)
        {
            MobaSkill ult = owner.behavior.containerArray.FindSkillByCap(30);
            if (ult == null || ult.skillData.iSkillId < 1380300 || ult.skillData.iSkillId > 1380302) return;
            List<SkillFlow> flows = BattleDriver.Instance.skillFlowMgr.playingFlow;
            long elapsed = -1, duration = 0;
            // The main MoveAttack and the separately dispatched cap-120 Repeat
            // own different handles. Use the main cast's logic time when both exist.
            for (int i = 0; i < flows.Count; ++i)
            {
                SkillFlow flow = flows[i];
                if (flow.actor != owner || flow.state != SkillFlowState.Running || flow.skill == null) continue;
                int id = flow.skillData.iSkillId;
                bool main = id >= 1380300 && id <= 1380302;
                if (!main && (id < 1381020 || id > 1381022)) continue;
                for (int j = 0; j < flow.runningNode.Count; ++j)
                {
                    SkillNode node = flow.runningNode[j];
                    if (node.bIsEnd || node.CurrState != NodeState.Running) continue;
                    if (main && node is MoveAttack)
                    {
                        elapsed = (long)ChannelTime.GetValue(node);
                        duration = ((MoveAttack)node).mWaitTimeQianYao;
                    }
                    if (!main && elapsed < 0 && node is Repeat)
                    {
                        elapsed = (long)SpinTime.GetValue(node);
                        duration = ((Repeat)node).timeLen;
                    }
                }
            }
            if (elapsed < 0) return;
            int cd = ult.skillData.iCoolDown <= 0 ? 0 : Math.Max(0, ult.iRestCoolDownFrames);
            for (int i = flows.Count - 1; i >= 0; --i)
            {
                SkillFlow flow = flows[i];
                if (flow.actor != owner || flow.state != SkillFlowState.Running || flow.skill == null) continue;
                int id = flow.skillData.iSkillId;
                if ((id >= 1380300 && id <= 1380302) || (id >= 1381020 && id <= 1381022))
                    flow.Stop();
            }
            owner.behavior.mBuffMgr.RemoveBuffByID(138031);
            owner.behavior.mBuffMgr.RemoveBuffByID(138040 + ult.skillData.iSkillId % 10);
            owner.battleActor.OnFinishQianYao(ult.skillData.iSkillId);
            // Both native durations are D4 integers. Refund the outstanding frames,
            // independent of any change to CDR since the cast.
            long refundD4 = duration > elapsed ? (duration - elapsed) * 10000L / duration : 0L;
            ult.iRestCoolDownFrames = cd - (int)((long)cd * refundD4 / 10000L);
        }

        internal static void OnRadialHit(DoHurtEffect hit)
        {
            if (hit.effectType != SkillEffectType.SET_HURT || hit.carrier == null || hit.carrier.bIsBuff ||
                hit.carrier.mobaSkill == null || hit.carrier.mobaSkill.skillData == null ||
                (hit.dmg <= 0 && hit.absorbHurt <= 0) || !hit.attacker.IsVaild() || !hit.behit.IsVaild()) return;
            int id = hit.carrier.mobaSkill.skillData.iSkillId;
            bool finalSlash = id >= 1970300 && id <= 1970302 && hit.carrier.SkillVar3 == 4;
            if (!finalSlash && !(id >= 1270100 && id <= 1270104) && !(id >= 1270300 && id <= 1270302)) return;
            BattleActor actor = hit.attacker.battleActor, victim = hit.behit.battleActor;
            if (!(actor is BattleHero) || !LiveActor(actor.actorInfo) || !LiveActor(victim.actorInfo) ||
                actor.Team == victim.Team || victim.IsBuilding() || victim.IsInWuDi()) return;
            if (finalSlash)
            {
                if (actor.actorInfo.iRole == 97) StunAndPush(actor, victim, 30000);
                return;
            }
            if (actor.actorInfo.iRole != 27 || hit.skillEffect.bDmgType != (byte)MobaSkillData.DamageType.Magic) return;
            PassiveState state = StateFor(actor);
            long now = actor.OwnerBattle.FrameCount;
            if (now < (now < state.RapidEnd ? state.RapidReady : state.Ready)) return;
            // Spend before invoking damage callbacks. A bounce consumes one charge.
            Spend(state, now, 80000);
            state.RapidReady = now + (3000 * 15 + 9999) / 10000;
            ActorInfo target = victim.actorInfo;
            if (!target.attrib.GetState(ActorStateType.EPSI_NO_REAL_DAMAGE))
                GoblinTrueDamage(hit, actor.actorInfo, target);
            StunAndPush(actor, victim, 20000);
        }

        private static void StunAndPush(BattleActor actor, BattleActor victim, int distance)
        {
            ActorInfo target = victim.actorInfo;
            if (!LiveActor(target) || victim.noMagicHurt > 0 || victim.mBatiParam == 1 ||
                target.attrib.GetState(ActorStateType.EPSI_ENDURE) || target.attrib.GetState(ActorStateType.EPSI_ENDURE_EX)) return;
            target.behavior.Addbuff(154030, actor.actorInfo, 1, false, 0, 7500, actor.actorInfo);
            if (victim.ActorType != (int)BattleActorType.BattleActorTypeMonster &&
                victim.ActorType != (int)BattleActorType.BattleActorTypeBoss)
                LanHooks.RadialKnockback(actor, victim, distance);
        }

        private static readonly int[] StrikeParams = new int[3];

        private static void GoblinTrueDamage(DoHurtEffect source, ActorInfo actor, ActorInfo target)
        {
            // Isolate phase variables and shield accounting from the parent magic hit.
            SkillInfoCarrier carrier = SkillInfoCarrier.New().Construct();
            carrier.attacker = actor;
            carrier.mobaSkill = source.carrier.mobaSkill;
            carrier.iInstId = source.carrier.iInstId;
            carrier.currentPhase = source.phase;
            carrier.reportId = source.carrier.reportId;
            long ap = actor.attrib.GetAttr(AttrType.EN_ATTR_MAGIC);
            long ad = actor.attrib.GetAttr(AttrType.EN_ATTR_ATK);
            carrier.outDmg = Math.Max(0, BoundedInt(25L + (ap * 2500L + ad * 5000L) / 10000L));
            if (carrier.outDmg == 0) { carrier.DeleteThis(); return; }
            DoHurtEffect strike = DoHurtEffect.New();
            strike.Construct();
            strike.Initialize(SkillEffectType.SET_HURT, actor, target, carrier, source.skillRequestCode);
            strike.SetPhase(source.phase);
            strike.absorbHurt = 0;
            strike.skillEffect = new MobaSkillData.SkillEffect {
                effectType = SkillEffectType.SET_HURT, bDmgType = (byte)MobaSkillData.DamageType.Real,
                param = StrikeParams, szFormula = string.Empty
            };
            strike.CalculateEffectParam();
            strike.damageCalculator.output.hitType = DamageCalculator.HitType.Real;
            strike.PerformByEffectParam();
            strike.DeleteThis();
            carrier.DeleteThis();
        }

        private static readonly FieldInfo SpeedDestination = typeof(SpeedEffect).GetField("logicTransTo", NodeFields);
        private static readonly FieldInfo BounceDestination = typeof(ReboundEffect).GetField("logicTransTo", NodeFields);
        private static readonly FieldInfo BounceTarget = typeof(ReboundEffect).GetField("lastHit", NodeFields);
        private static readonly FieldInfo ElectricDestination = typeof(ReboundElectric).GetField("logicTransTo", NodeFields);
        private static readonly FieldInfo ElectricTarget = typeof(ReboundElectric).GetField("next", NodeFields);
        private static readonly FieldInfo TrackActor = typeof(HeroTrackMove).GetField("mTargetActor", NodeFields);
        private static readonly FieldInfo TrackTransform = typeof(HeroTrackMove).GetField("mTargetTrans", NodeFields);
        private static readonly FieldInfo HurtTarget = typeof(HurtNode).GetField("mBehitActor", NodeFields);
        private static readonly FieldInfo EffectTarget = typeof(EffectOnActorNode).GetField("mActor", NodeFields);
        private static readonly FieldInfo DeathTarget = typeof(TargetIsDie).GetField("mActor", NodeFields);
        private static readonly FieldInfo CrystalAggressor = typeof(ActorAIVisual).GetField("brawlCrystalAggressor", NodeFields);
        private static readonly FieldInfo Requests = typeof(SkillRequestCtrl).GetField("mCurrentRequestList", NodeFields);

        private static void RedirectToDecoy(BattleActor owner, BattleActor clone)
        {
            Battle battle = owner.OwnerBattle;
            RedirectTeam(battle.BlueTeam, owner, clone);
            RedirectTeam(battle.RedTeam, owner, clone);
            RedirectTeam(battle.WhiteTeam, owner, clone);
            List<SkillFlow> flows = BattleDriver.Instance.skillFlowMgr.playingFlow;
            for (int i = 0; i < flows.Count; ++i)
            {
                SkillFlow flow = flows[i];
                if (flow.state != SkillFlowState.Running || flow.skillInfo == null || flow.skillInfo.bIsBuff ||
                    flow.actor == null || flow.actor.battleActor == null || flow.actor.battleActor.Team == owner.Team) continue;
                RedirectFlow(flow, owner, clone);
            }
            TransferMarks(owner, clone);
        }

        private static void RedirectTeam(BattleTeam team, BattleActor owner, BattleActor clone)
        {
            if (team == null || team == owner.Team || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor enemy = team.Members[i];
                if (enemy == null || enemy.IsInvalid || enemy.actorInfo == null || enemy.actorInfo.IsDead()) continue;
                if (enemy.curAim == owner) LanHooks.RedirectDecoyAim(enemy, owner, clone);
                if (enemy.LastSelAim == owner) enemy.LastSelAim = clone;
                ActorAIVisual ai = enemy.AIActorAIVisual;
                if (ai != null)
                {
                    if (enemy is BattleBase && CrystalAggressor.GetValue(ai) == owner)
                        CrystalAggressor.SetValue(ai, clone);
                    if (ai.m_LastCmdTarget == owner) ai.m_LastCmdTarget = clone;
                    if (ai.GetTarget() == owner)
                        ai.LockTarget(clone, ai.m_LockTargetType, ai.GetAITargetInputType());
                }
                if (enemy is BattleHero) WemobaSmartAiV2.RedirectFocus(enemy, owner, clone);
            }
        }

        // Reconstruct the actor value in place: some nodes retain the SkillVar
        // itself. Never redirect positional shots, area groups, or historical hit lists.
        private static void RedirectVar(SkillVarDomain domain, string name, BattleActor owner, BattleActor clone)
        {
            SkillVar value = domain.GetVar(name);
            if (value != null && value.type == SkillVarType.Actor && value.GetActor() == owner)
                value.Deconstruct().Construct(clone);
        }

        private static void RedirectDomain(SkillVarDomain domain, BattleActor owner, BattleActor clone)
        {
            RedirectVar(domain, "Target", owner, clone);
            RedirectVar(domain, "SpecifiedTarget", owner, clone);
            RedirectVar(domain, "ReboundVarName", owner, clone);
            RedirectVar(domain, "ReboundElectricVarName", owner, clone);
        }

        private static bool RedirectHandle(SkillNode node, FieldInfo field, BattleActor owner, BattleActor clone)
        {
            BattleActorHandle old = (BattleActorHandle)field.GetValue(node);
            if (!old.IsVaild() || old.battleActor != owner) return false;
            field.SetValue(node, BattleActorHandle.CreateHandle(clone));
            return true;
        }

        private static void RedirectFlow(SkillFlow flow, BattleActor owner, BattleActor clone)
        {
            RedirectDomain(flow.globalDomain, owner, clone);
            for (int i = 0; i < flow.subDomains.Count; ++i)
                RedirectDomain(flow.subDomains[i], owner, clone);
            LogicTransform from = owner.actorInfo.Transform, to = clone.actorInfo.Transform;
            for (int i = 0; i < flow.runningNode.Count; ++i)
            {
                SkillNode node = flow.runningNode[i];
                if (node.bIsEnd || node.CurrState != NodeState.Running) continue;
                if (node is SpeedEffect && SpeedDestination.GetValue(node) == from)
                    SpeedDestination.SetValue(node, to);
                else if (node is ReboundEffect && BounceDestination.GetValue(node) == from)
                {
                    BounceDestination.SetValue(node, to);
                    BounceTarget.SetValue(node, clone.actorInfo);
                }
                else if (node is ReboundElectric)
                {
                    if (ElectricDestination.GetValue(node) == from) ElectricDestination.SetValue(node, to);
                    if (ElectricTarget.GetValue(node) == owner.actorInfo) ElectricTarget.SetValue(node, clone.actorInfo);
                }
                else if (node is HeroTrackMove && TrackActor.GetValue(node) == owner)
                {
                    TrackActor.SetValue(node, clone);
                    TrackTransform.SetValue(node, to);
                }
                else if (node is HurtNode && ((HurtNode)node).behitName == "Target")
                    RedirectHandle(node, HurtTarget, owner, clone);
                else if (node is TargetIsDie && ((TargetIsDie)node).mActorName == "Target")
                    RedirectHandle(node, DeathTarget, owner, clone);
                else if (node is EffectOnActorNode && RedirectHandle(node, EffectTarget, owner, clone))
                    WemobaHeroViews.QueueAttachment((EffectOnActorNode)node, clone);
            }
            // An enqueued HurtRequest already copied the handle out of its domain.
            List<SkillRequest> pending = (List<SkillRequest>)Requests.GetValue(flow.requestCtrl);
            for (int i = 0; i < pending.Count; ++i)
            {
                HurtRequest hurt = pending[i] as HurtRequest;
                if (hurt != null && hurt.state == RequestState.Waiting && hurt.bindingNode is HurtNode &&
                    ((HurtNode)hurt.bindingNode).behitName == "Target" && hurt.behit.IsVaild() && hurt.behit.battleActor == owner)
                    hurt.behit = BattleActorHandle.CreateHandle(clone);
            }
        }

        private static bool Transferable(Buff mark, BattleActor owner)
        {
            if (mark.desc == null || mark.desc.bCategory != 2 || mark.desc.iBuffTime <= 0 ||
                mark.iRestFrames <= 0 || mark.bFinished || mark.IsInterrupt || mark.bIsStoped ||
                mark.giver == null || mark.giver.IsCleanUP || mark.giver.battleActor == null ||
                mark.giver.battleActor.Team == owner.Team || mark.desc.chApplyState != 0) return false;
            // Positive selection of timed damage/trigger marks. Do not replay
            // aura emitters, control states, passive controllers or plain stat changes.
            for (int i = 0; i < mark.desc.astEffects.Length; ++i)
            {
                BuffEffectDescCompress effect = mark.desc.astEffects[i];
                if (effect == null) continue;
                BuffEffectType type = (BuffEffectType)effect.bType;
                if (type == BuffEffectType.BET_LANBO_MARK_EFFECT ||
                    (effect.bTrigger != 0 && (type == BuffEffectType.BET_SKILL_PHASE_EFFECT ||
                    type == BuffEffectType.BET_CASTSKILL || type == BuffEffectType.BET_CAST_SKILL_BY_TRIGGER ||
                    type == BuffEffectType.BET_ADD_BUFF))) return true;
            }
            return false;
        }

        private static readonly FieldInfo PeriodElapsed = typeof(BuffEffectOneShot).GetField("iFrameCounter", NodeFields);
        private static readonly FieldInfo TotalElapsed = typeof(BuffEffectOneShot).GetField("iTotalCounter", NodeFields);
        private static readonly FieldInfo Delay = typeof(BuffEffectOneShot).GetField("OnDelayTrigger", NodeFields);
        private static readonly FieldInfo Expire = typeof(BuffEffectOneShot).GetField("OnBuffEnd", NodeFields);
        private static readonly FieldInfo Interrupt = typeof(BuffEffectOneShot).GetField("OnInterruptTrigger", NodeFields);

        private static void MoveMarkTimers(Buff original, Buff moved)
        {
            moved.iRestFrames = original.iRestFrames;
            for (int j = 0; j < original.lstEffects.Count; ++j)
            {
                BuffEffectOneShot old = original.lstEffects[j] as BuffEffectOneShot;
                if (old == null) continue;
                BuffEffectOneShot next = (BuffEffectOneShot)moved.lstEffects[j];
                PeriodElapsed.SetValue(next, PeriodElapsed.GetValue(old));
                TotalElapsed.SetValue(next, TotalElapsed.GetValue(old));
                if (Delay.GetValue(old) == null) Delay.SetValue(next, null);
                // ReleaseHandler invokes OnBuffEnd even on interruption. Keep
                // the new instance's own delegates and disarm only the old ones.
                Expire.SetValue(old, null);
                Interrupt.SetValue(old, null);
            }
        }

        private static void TransferMarks(BattleActor owner, BattleActor clone)
        {
            List<Buff> buffs = owner.behavior.lstBuff;
            for (int i = buffs.Count - 1; i >= 0; --i)
            {
                Buff mark = buffs[i];
                if (!Transferable(mark, owner) || clone.behavior.HasBuff(mark.buffId)) continue;
                int frames = mark.iRestFrames;
                // Re-register native event handlers on the new owner. Interrupt the
                // original only after admission, without firing its timeout on Wukong.
                clone.behavior.AddBuffImp(mark.buffId, mark.giver, mark.buffLevel, mark.desc, false, 0,
                    mark.mVecPos, 0, 0, BoundedInt((frames * 10000L + 14) / 15), mark.mParam1, mark.mParam2);
                Buff moved = clone.behavior.GetBuff(mark.buffId);
                if (moved == null) continue;
                MoveMarkTimers(mark, moved);
                owner.behavior.mBuffMgr.RemoveOneBuff(mark, false, true);
            }
        }

        private static void SyncPassiveViews(Battle battle, BattleActor me, bool ranked)
        {
            bool hud = false;
            if (!ranked && !WemobaLanSession.MatchEndReported && battle != null && me != null && !me.IsInvalid)
            {
                int now = battle.FrameCount;
                for (int i = 0; i < Passives.Count; ++i)
                {
                    PassiveState s = Passives[i];
                    BattleActor actor = s.Actor;
                    if (!s.Learned || actor.IsInvalid || actor.OwnerBattle != battle || actor.ActorId != s.Id ||
                        actor.actorInfo != s.Info || !LiveActor(s.Info) || s.Info.iRole != s.Role) continue;
                    bool rapid = s.Role == 27 && now < s.RapidEnd;
                    if ((rapid || now >= s.Ready) && (actor.m_HideController == null ||
                        actor.m_HideController.GetHideStateWithOutGrassDelay(me) != HiddinState.Hiddin))
                        WemobaHeroViews.Highlight(actor.actorInfo);
                    if (actor != me) continue;
                    hud = true;
                    WemobaHeroViews.PassiveIcon(s.Role, rapid, BoundedInt(Math.Max(0L, (rapid ? s.RapidEnd : s.Ready) - now)), rapid ? 45 : s.Duration);
                }
            }
            WemobaHeroViews.FinishPassives(hud, ranked);
        }
    }
}
