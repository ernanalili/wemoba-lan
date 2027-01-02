using System;
using System.Collections.Generic;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;
using RPN_Parse;

namespace WemobaLan
{
    /// <summary>
    /// Stage B [Batch H1 + H2 + H3 + H4]: Deterministic hero skill/buff/skin/formula fixes.
    /// STRICT RULES:
    /// - 100% symmetric across all online & offline clients (never reads isPlayer / local UI / Time.deltaTime)
    /// - Pure integer/enum logic (0 float non-determinism in combat math / positions)
    /// - 0 generic MethodSpec calls (Mono 2.0 Gate 1c)
    /// </summary>
    public static partial class WemobaHeroFixes
    {
        // Ring buffer tracking LogicTransforms tagged with GetPositionRoleToward.rotToHit == true
        // so TeleportNode::DoTeleport only overrides facing when rotToHit was explicitly requested.
        private static readonly LogicTransform[] _rotToHitTransforms = new LogicTransform[16];
        private static int _rotToHitWriteIdx = 0;

        // One independent streak per 1913 crystal (2709, 2710).
        private struct CrystalHits
        {
            private int target, frame, hits;

            internal long Hit(int actorId, int now, long armor)
            {
                // Same hero within three seconds: 100/125/150/175/200%.
                hits = target == actorId && now >= frame && now-frame <= 45 ? Math.Min(5, hits+1) : 1;
                target = actorId;
                frame = now;
                long effective = armor * 5000L / 10000L;
                // Keep the native negative armor cap.
                long coe = effective < 0L ? Math.Min(13000L, 10000L-effective*100L) : 1000000L/(100L+effective);
                return 420L * coe / 10000L * (10000L + (hits-1)*2500L) / 10000L;
            }
        }
        private static readonly CrystalHits[] crystalHits = new CrystalHits[2];

        public static void ResetMatchTransientState()
        {
            for (int i = 0; i < _rotToHitTransforms.Length; i++)
            {
                _rotToHitTransforms[i] = null;
            }
            _rotToHitWriteIdx = 0;
            Array.Clear(crystalHits, 0, crystalHits.Length);
            SmiteReports.Clear();
            BindBattleEvents(false);
        }

        // ==================== Batch H2: Whitelisted Skill-Node Fixes ====================

        /// <summary>
        /// Batch H2 [P1]: Consume one-shot EN_ATTR_NORMAL_VARIANT(59) buffed normal attacks right when
        /// their projectile/damage spawns (SNAttack::LogicEnterDamage), preventing cancel-after-damage
        /// multi-shot exploits while NEVER touching regular attack01 orb-walking.
        /// Exact audited whitelist:
        ///   #50 精灵王子 (1503001), #86 核金弹头 (1863001),
        ///   #88 天猿首领 (1880002), #90 吞神童子 (1900105), #102 机械哥布林 (2023000, 2023001).
        /// </summary>
        public static void OnPostSNAttackLogicEnterDamage(SNAttack node)
        {
            if (node == null || node.owner == null || node.owner.skillData == null)
            {
                return;
            }
            // #18 queues #14 in mOnStartOut before LogicEnterDamage. Requests
            // execute after the node loop, so the native exchange never runs.
            if (LanHooks.ShouldUseAuthoritativeNav() && node.owner.skillData.iSkillId / 100 == 19802)
            {
                SkillRequestCtrl ctrl = node.owner.requestCtrl;
                if (ctrl.handle is LocalRequestHandle && !(ctrl.handle is ExchangeRequests))
                {
                    ctrl.handle.DeleteThis();
                    ctrl.handle = new ExchangeRequests().Construct();
                    ctrl.handle.SetRequestCtrl(ctrl);
                }
            }
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            int sid = node.owner.skillData.iSkillId;
            if (sid == 1972002 || sid == 1972003 || (sid >= 1970300 && sid <= 1970302))
            {
                ReleaseBladeAttack(node.owner, sid);
                if (sid != 1972002 && sid != 1972003) return;
            }
            if (sid >= 1850300 && sid <= 1850302)
            {
                // All three skins emit RangeHit on QiaoYao (1000), before LogicEnterDamage
                // on the same tick. Release only this cast. Ending the node here would
                // recycle its ring effect as soon as SNAttack loads it.
                LogicState state = node.owner.actor.behavior.logicMovement.state;
                if (WemobaCastContinuation.Source(state) == node.owner)
                    state.GetSkillLSMethod().SetSkillFinished(node.owner.skillInfo);
                return;
            }
            // Bugfix #5B: Clown (#98) attack02/03 XML has mWaitTimeDamage(2000) < mWaitTimeQianYao(3000);
            // finish QianYao immediately upon projectile spawn so orb-walking / high-AS never stalls.
            if (node.owner.skillData.iCapIndex < 10 && node.mWaitTimeDamage < node.mWaitTimeQianYao)
            {
                try
                {
                    node.LogicEnterQiaoYao();
                }
                catch
                {
                }
            }
            string flowName = node.owner.name;
            if (!string.IsNullOrEmpty(flowName) &&
                (string.Equals(flowName, "h_shuangzizuo_skill022", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(flowName, "H_zhihuinvshen_skilla03_fire", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(flowName, "h_sibada_skilla01_fire", StringComparison.OrdinalIgnoreCase)))
            {
                node.LogicEnterQiaoYao();
                return;
            }
            if (sid == 1503001 ||
                sid == 1863001 ||
                sid == 1880002 ||
                sid == 1900105 ||
                sid == 2023000 || sid == 2023001)
            {
                node.LogicEnterQiaoYao();
            }
        }

        // A per-flow local handler. Keep HurtNode's original response, cancellation
        // and recycling order. Never edit shared SkillPhase data or the summon view.
        private sealed class ExchangeRequests : LocalRequestHandle
        {
            public override void DeleteThis() { Deconstruct(); }

            public override void DealWithRequest(SkillRequest request)
            {
                HurtRequest hurt = request as HurtRequest;
                if (hurt == null || hurt.phase != 0 || hurt.skillId/100 != 19802 ||
                    hurt.attacker.battleActor != hurt.behit.battleActor)
                {
                    base.DealWithRequest(request);
                    return;
                }
                HurtResponse response = HurtResponse.New();
                requestCtrl.AddResponse(request,response);
                BattleActor hero = hurt.attacker.battleActor;
                if (!ExchangeD4.Live(hero)) return;
                hero.OnBeAttack(hero);
                if (!ExchangeD4.Live(hero)) return;
                ActorInfo info = hero.actorInfo;
                MobaSkillData.SkillPhase phase = hurt.carrier.mobaSkill.skillData.skillPhase[0];
                if (info.attrib.GetAttrValue(AttrType.EN_ATTR_IMMUNE_ALL_SKILL) > 0 ||
                    !info.behavior.IsPhaseEffect(hurt.requestCode,hurt.carrier,info,phase.DieCanDo())) return;
                // Phase 0 contains only exchange and the original 198050 buff.
                for (int i = 0; i < phase.effectNum; ++i)
                {
                    MobaSkillData.SkillEffect data = phase.skillEffects[i];
                    if (!LogicMovement.CheckRpn(data,hero,hero,hurt.carrier)) continue;
                    EffectHandler effect;
                    if (data.effectType == SkillEffectType.SET_EXCHANGE_POS)
                    {
                        effect = new ExchangeD4();
                        effect.Construct();
                    }
                    else effect = EffectHandlerFactory.CreateEffectHandlerExt(info,info,data.effectType,data);
                    effect.Initialize(data.effectType,info,info,hurt.carrier,hurt.requestCode);
                    effect.SetPhase(0);
                    effect.LoadSkillEffectParam(data);
                    effect.CalculateEffectParam();
                    effect.SetPostion(hurt.centerPos,0);
                    response.hurtEffect.Add(effect);
                }
                ++hurt.carrier.HitNum;
            }
        }

        private sealed class ExchangeD4 : EffectHandler
        {
            private BattleActor summon;
            private int attackerId, summonId;
            private LogicVector3 destination;

            public override void DeleteThis() { Deconstruct(); }

            internal static bool Live(BattleActor actor)
            {
                return WemobaAiVisionAndDodge.IsActorAliveValid(actor) &&
                    actor.actorInfo.behavior != null && actor.actorInfo.behavior.logicMovement != null &&
                    !actor.actorInfo.behavior.bKillSelf && actor.mRunBehavior != null;
            }

            private static bool Owned(BattleActor candidate, BattleActor hero)
            {
                return Live(candidate) && candidate.GetStatisticsActor() == hero;
            }

            public override void CalculateEffectParam()
            {
                BattleActor hero = attacker.battleActor;
                if (!Live(hero)) return;
                attackerId = hero.ActorId;
                List<BattleActor> members = null;
                hero.Team.GetMembersByType(BattleActorType.BattleActorTypeSyncSummon,ref members);
                for (int i = 0; i < members.Count; ++i)
                {
                    BattleActor candidate = members[i];
                    if (!Owned(candidate,hero) || (summon != null && candidate.ActorId >= summonId)) continue;
                    summon = candidate;
                    summonId = candidate.ActorId;
                    destination = candidate.actorInfo.Transform.position;
                }
            }

            public override void PerformByEffectParam()
            {
                BattleActor hero = attacker.battleActor;
                if (!Live(hero) || hero.ActorId != attackerId || !Owned(summon,hero) ||
                    summon.ActorId != summonId) return;
                LogicVector3 origin = LanHooks.ProjectHeroD4(hero.actorInfo.Transform.position);
                LogicVector3 landing = LanHooks.ProjectHeroD4(destination);
                hero.MoveAgentDisable();
                summon.MoveAgentDisable();
                hero.SetActorPosition(landing);
                summon.SetActorPosition(origin);
                hero.actorInfo.behavior.logicMovement.SetStand();
                summon.actorInfo.behavior.logicMovement.SetStand();
                summon.MoveAgentEnable();
                hero.MoveAgentEnable();
                WemobaLanDeterministicMoveAgent.CommitTeleportD4(hero,landing);
            }
        }

        /// <summary>
        /// Batch H2 [P1 #90 吞神童子 1技能 步生花]:
        /// Restore Lv1..Lv4 dash distance scaling (4.5m -> 5.0m -> 5.5m -> 6.0m, PVE 6.0m) from
        /// SkillDesc.iDist instead of XML-hardcoded mOffset=50000.
        /// </summary>
        public static void OnPreSetDirTransformStart(SetDirTransform node)
        {
            if (node == null || node.owner == null || node.owner.skillData == null)
            {
                return;
            }
            node.mOffset = MoveOffsetD4(node.owner.skillData,node);
        }

        internal static int MoveOffsetD4(MobaSkillData data, SetDirTransform node)
        {
            return !WemobaLanSession.IsOfficialRankedMatch() && data != null && data.iSkillId >= 1900100 && data.iSkillId <= 1900104 &&
                node.mSetTypeParam == 0 && node.mOffset == 50000 && data.iDist > 0 ? data.iDist : node.mOffset;
        }

        // Skin RefPath loads the parent XML directly, bypassing OverrideSkillFlowXml.
        internal static void AlignSkillFlowGeometry(MobaSkill skill)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (skill == null || skill.owner == null || skill.skillData == null) return;
            int id = skill.skillData.iSkillId;
            bool spear = id >= 1620100 && id <= 1620104;
            bool decoy = id >= 1380100 && id <= 1380104;
            bool blade = (id >= 1970100 && id <= 1970104) || (id >= 1970200 && id <= 1970204) ||
                (id >= 1970300 && id <= 1970302);
            if (!blade && !decoy && !spear && (id < 1550100 || id > 1550104)) return;
            string path = skill.owner.GetReplaceSkillPath(id,skill.skillData.display);
            if (string.IsNullOrEmpty(path)) return;
            SkillFlowTemplate flow = SkillFlowMgr.ParseTemplateByLowerName(path);
            if (flow == null) return;
            if (blade)
            {
                AlignBladeFlow(flow, id);
                return;
            }
            for (int i = 0; i < flow.mSkillNodes.Count; ++i)
            {
                if (decoy)
                {
                    // Stock graph goes straight from Start to SetDirTransform and
                    // SkillEffectWithPos. Resolve RefPath skins before zeroing any cast node.
                    SNAttack cast = flow.mSkillNodes[i] as SNAttack;
                    if (cast != null)
                    {
                        cast.mWaitTimeQianYao = 0;
                        cast.mWaitTimeDamage = 0;
                        cast.mWaitTimeFinish = 0;
                    }
                    continue;
                }
                if (spear)
                {
                    // Both RangeHits start at 2000. Sample Target for the spear on that
                    // tick and orient the delayed fan with ActorFace's logic rotation.
                    NormalAttack attack = flow.mSkillNodes[i] as NormalAttack;
                    if (attack != null && attack.iId == 2) attack.mWaitTimeEffect = attack.mWaitTimeDamage;
                    EffectOnActorNode fan = flow.mSkillNodes[i] as EffectOnActorNode;
                    if (fan != null && fan.iId == 12) fan.mEffectDirVar = "Attacker";
                    continue;
                }
                CreateFlyArrow arrow = flow.mSkillNodes[i] as CreateFlyArrow;
                if (arrow != null && arrow.bExtDogface && arrow.mExtDogfaceRadius == 5000)
                    arrow.mExtDogfaceRadius = 8500;
            }
        }

        private static SkillNode BladeNode(SkillFlowTemplate flow, int id)
        {
            for (int i = 0; i < flow.mSkillNodes.Count; ++i)
                if (flow.mSkillNodes[i].iId == id) return flow.mSkillNodes[i];
            throw new InvalidOperationException("Missing blade skill node " + id);
        }

        private static void AlignBladeFlow(SkillFlowTemplate flow, int id)
        {
            if (id >= 1970300)
            {
                // Repeat emits immediately, then at 3100 and 6200. Release the fourth
                // sweep through the attack's damage event, even if the first three missed.
                ((Repeat)BladeNode(flow, 35)).timeLen = 7000;
                ((SNAttack)BladeNode(flow, 27)).mWaitTimeDamage = 9300;
                return;
            }
            if (id >= 1970200)
            {
                RangeHit area = (RangeHit)BladeNode(flow, 7);
                area.mSearchRangeType = 1;
                area.mSearchRangeParam = 50000;
                return;
            }
            SNAttack cast = (SNAttack)BladeNode(flow, 1);
            if (cast.bDynamicQianyaoTouchFinish && cast.mWaitTimeDamage == 600) return;
            cast.mWaitTimeDamage = cast.mWaitTimeEffect = 600;
            cast.mWaitTimeQianYao = cast.mWaitTimeFinish = 7500;
            cast.bDynamicQianyaoTouchFinish = true;
            HeroTimeMove first = (HeroTimeMove)BladeNode(flow, 8);
            HeroTimeMove bounce = (HeroTimeMove)BladeNode(flow, 9);
            HeroTimeMove back = (HeroTimeMove)BladeNode(flow, 27);
            // At 15 Hz allow one startup tick, two per strike, one to return.
            first.movingTimeLen = bounce.movingTimeLen = 800;
            back.movingTimeLen = 600;
            // Skip the solo StopSkill precheck and all three inter-strike delays.
            first.output.outConnections.Clear();
            first.output.outConnections.Add(new SkillNodeConnection { nextNodeTemplate = BladeNode(flow, 13) });
            bounce.output.outConnections.Clear();
            bounce.output.outConnections.Add(new SkillNodeConnection { nextNodeTemplate = BladeNode(flow, 3) });
            bounce.output.outConnections.Add(new SkillNodeConnection { nextNodeTemplate = BladeNode(flow, 5) });
            RangeHit search = (RangeHit)BladeNode(flow, 6);
            search.mSearchRangeParam = 50000;
            search.isNetSync = search.isRandom = false;
            search.isSortByDistance = true;
            // Keep Target excluded and retain the native per-flow list of previous hits.
            search.mNotTargetOutput.outConnections.Clear();
            search.mNotTargetOutput.outConnections.Add(new SkillNodeConnection { nextNodeTemplate = first });
        }

        private static void BladeArrival(HeroTimeMove move)
        {
            SkillFlow flow = move.owner;
            if (!LiveActor(flow.actor) || flow.skillInfo == null || flow.skillInfo.SkillVar3 < 0) return;
            if (move.iId == 27)
            {
                flow.skillInfo.SkillVar3 = -1;
                flow.actor.behavior.mBuffMgr.RemoveBuffByID(197211);
                if (!flow.actor.IsDead()) flow.actor.behavior.mBuffMgr.AddBuffDirectly(197210, flow.actor, 1);
                return;
            }
            if ((move.iId != 8 && move.iId != 9) || flow.skillInfo.SkillVar3 >= 4) return;
            // Sibling domains keep a new RangeHit from overwriting the victim of
            // the HurtNode about to fire. TargetPos stays at the first landing.
            SkillVarDomain next = flow.RequestNewDomain(flow.globalDomain);
            next.SetVar("TargetPos", SkillVar.New().Construct(move.GetVar("TargetPos").GetTransform()));
            int strike = ++flow.skillInfo.SkillVar3;
            // Re-entering #8 means the search found no new enemy. Finish on Target.
            BattleActor first = flow.globalDomain.GetVar("Target").GetActor();
            bool lost = first == null || first.actorInfo == null || first.actorInfo.IsCleanUP || first.actorInfo.IsDead();
            int nextId = strike == 4 || lost ? 27 : (strike > 1 && move.iId == 8 ? 8 : 6);
            flow.ExecuteTemplateNode(BladeNode(flow.template, nextId), next);
        }

        private static void ReleaseBladeAttack(SkillFlow flow, int id)
        {
            // LogicCheck may revisit LogicEnterDamage. SkillVar3 is unused in
            // these graphs and reset by SkillInfoCarrier.Reset on every cast.
            if (flow.skillInfo == null || flow.skillInfo.SkillVar3 != 0 || !LiveActor(flow.actor)) return;
            ActorInfo owner = flow.actor;
            if (id == 1972002 || id == 1972003)
            {
                flow.skillInfo.SkillVar3 = 1;
                long max = owner.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                long hp = owner.attrib.GetAttrBase(AttrType.EN_ATTR_HP);
                owner.attrib.SetAttrBase(AttrType.EN_ATTR_HP, (int)Math.Min(max, hp + max * 8L / 100L));
                for (int cap = 10; cap <= 30; cap += 10)
                {
                    MobaSkill active = owner.behavior.containerArray.FindSkillByCap(cap);
                    if (active != null) active.iRestCoolDownFrames = (int)Math.Max(0L, (long)active.iRestCoolDownFrames - 15L);
                }
                return;
            }
            flow.skillInfo.SkillVar3 = 4;
            owner.behavior.mBuffMgr.AddBuffDirectly(id == 1970302 ? 197209 : 197208, owner, 1);
            flow.ExecuteTemplateNode(BladeNode(flow.template, 36), flow.globalDomain);
        }

        // Patch the resolved template, including skin templates whose RefPath is read
        // directly by ParseTemplate. Only the spell05 cone uses this node layout.
        private static void AlignGeminiCone(MobaSkill skill)
        {
            int id = skill.skillData.iSkillId;
            if (id < 1480200 || id > 1480204) return;
            string path = skill.owner.GetReplaceSkillPath(id, skill.skillData.display);
            if (string.IsNullOrEmpty(path)) return;
            SkillFlowTemplate flow = SkillFlowMgr.ParseTemplateByLowerName(path);
            if (flow == null) return;
            for (int i = 0; i < flow.mSkillNodes.Count; i++)
            {
                NormalAttack attack = flow.mSkillNodes[i] as NormalAttack;
                if (attack == null || attack.iId != 7 || attack.mAnimateName != "spell05") continue;
                // Sample the same point on the damage tick, before movement can resume.
                attack.rotBehit = true;
                attack.mWaitTimeEffect = attack.mWaitTimeDamage;
                List<SkillNodeConnection> links = attack.mOnStartOut.outConnections;
                for (int j = 0; j < links.Count; j++)
                    if (links[j].nextNodeTemplate is ActorFace) return;
                ActorFace face = new ActorFace();
                face.iId = 13;
                face.mActorName = "Attacker";
                face.mLookName = "Target";
                SkillNodeConnection turn = new SkillNodeConnection { nextNodeTemplate = face };
                links.Add(turn);
                attack.mQiaoYaoOut.outConnections.Add(turn);
                return;
            }
        }

        // DirOperation falls back to faceToD4 for a tap without curAim.
        // Only replace that fallback on a newly queued point cast, never a drag or a lock.
        private static void AimGeminiTap(AISystem ai, MobaSkill skill)
        {
            BattleActor owner = ai.m_Owner;
            if (owner.curAim != null || owner.OwnerBattle == null || owner.OwnerBattle.WhiteTeam == null ||
                ai.m_BevTreeInputData == null ||
                !ai.m_AICmdSystem.HasCurFrameCmd(Bev_Command.BEVCMD_SEEKCASTSKILLPOS)) return;
            CmdCastSkillParam cast = ai.GetBevCmdCastSkillParam();
            CmdSeekCastSkillPosParam seek = ai.m_BevTreeInputData.seekCastSkillPosParam;
            if (cast == null || seek == null || cast.mobaSkill != skill || cast.lockTarget != null ||
                cast.findTarget != SkillFindTarget.FindPosition || cast.targetPos != seek.targetPos) return;
            LogicVector3 origin = owner.actorInfo.Position;
            if (cast.targetPos != origin + owner.actorInfo.Transform.faceToD4) return;
            List<BattleActor> camp = owner.OwnerBattle.WhiteTeam.Members;
            if (camp == null) return;
            long best = (long)skill.skillData.iDist * skill.skillData.iDist;
            BattleActor nearest = null;
            for (int i = 0; i < camp.Count; i++)
            {
                BattleActor target = camp[i];
                if (target == null || (target.ActorType != 2 && target.ActorType != 3) ||
                    !WemobaAiVisionAndDodge.IsEnemyFairlyVisible(owner, target) ||
                    !target.CanBeSelect(owner)) continue;
                LogicVector3 delta = target.actorInfo.Position - origin;
                delta.y = 0;
                long sq = delta.magnitudeSq;
                if (sq == 0 || sq > best || (sq == best && nearest != null && target.ActorId >= nearest.ActorId)) continue;
                nearest = target;
                best = sq;
            }
            if (nearest != null) seek.targetPos = cast.targetPos = nearest.actorInfo.Position;
        }

        // Only the phase-one PushMove buffs. Leave phase-two wall stun and
        // the ultimate's independent TargetPosMove intact.
        internal static bool IsWallPush(PullBuffEffect effect)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return false;
            if (effect == null || effect.ownerBuff == null) return false;
            int id = effect.ownerBuff.buffId;
            return id == 189031 || id == 189033 || id == 195023 || id == 195024;
        }

        private static HeroTimeMove FindWallPush(ActorInfo caster, ActorInfo victim)
        {
            BattleDriver driver = BattleDriver.Instance;
            if (caster == null || !caster.IsVaild() || caster.IsDead() ||
                victim == null || !victim.IsVaild() || victim.IsDead() ||
                driver == null || driver.skillFlowMgr == null) return null;
            List<SkillFlow> flows = driver.skillFlowMgr.playingFlow;
            for (int i = 0; i < flows.Count; i++)
            {
                SkillFlow flow = flows[i];
                if (flow == null || flow.state != SkillFlowState.Running || flow.actor != caster ||
                    flow.skillInfo == null || flow.skillInfo.bIsBuff || flow.skillInfo.mobaSkill == null ||
                    flow.skillData == null || !IsWallPushSkillId(flow.skillData.iSkillId) ||
                    flow.UniqueActor.IsActorUnique(victim.battleActor, false)) continue;
                for (int n = 0; n < flow.runningNode.Count; n++)
                {
                    HeroTimeMove dash = flow.runningNode[n] as HeroTimeMove;
                    if (dash != null && !dash.bIsEnd && dash.CurrState == NodeState.Running &&
                        dash.mActor.IsVaild() && dash.mActor.battleActor == caster.battleActor) return dash;
                }
            }
            return null;
        }

        internal static void TickWallPush(PullBuffEffect effect)
        {
            Buff buff = effect.ownerBuff;
            if (buff.bFinished || buff.IsInterrupt || buff.bIsStoped) return;
            HeroTimeMove dash = FindWallPush(buff.giver, effect.owner);
            if (dash != null)
            {
                LogicVector3 pos = buff.giver.Position;
                LogicVector3 delta = dash.posTo - pos;
                int remaining = WemobaSmartAiV2.IntSqrt64(delta.magnitudeSq);
                const int flyState = 3; // HeroTimeMove.HState.Fly in the v19 base APK
                if (remaining == 0)
                {
                    // Resolve the last step even if the caster advanced into EndWait first.
                    effect.owner.battleActor.SetActorPosition(dash.posTo);
                }
                else if ((int)dash.mState == flyState && dash.mMovingTime > 0)
                {
                    LogicVector3 expected = DecimalMath.LerpD4Ext(dash.posFrom, dash.posTo,
                        (int)(dash.timePass * 10000 / dash.mMovingTime));
                    // A teleport off the trajectory must never drag the victim along.
                    if ((pos - expected).magnitudeSq <= 10000L)
                    {
                        int gap = effect.mMinDistance;
                        if (remaining > gap)
                        {
                            pos.x += (int)((long)delta.x * gap / remaining);
                            pos.y += (int)((long)delta.y * gap / remaining);
                            pos.z += (int)((long)delta.z * gap / remaining);
                            effect.owner.battleActor.SetActorPosition(pos);
                            return;
                        }
                        effect.owner.battleActor.SetActorPosition(dash.posTo);
                    }
                }
            }
            // Let Buff drive OnExit exactly once (including MoveAgentEnable).
            effect.OnPullMoveEnd();
            effect.SetFinished();
            buff.SetFinished();
        }

        private static bool IsWallPushSkillId(int sid)
        {
            return (sid >= 1950200 && sid <= 1950204) || (sid >= 1890200 && sid <= 1890204);
        }

        private static bool ProbeWallRayD4(Moba.MeshMap.MeshMapMgr meshMap, LogicVector3 origin, LogicVector3 dirD4, int distD4)
        {
            LogicVector3 end = new LogicVector3(
                origin.x + (int)(((long)dirD4.x * (long)distD4) / 10000L),
                origin.y,
                origin.z + (int)(((long)dirD4.z * (long)distD4) / 10000L));
            if (LanHooks.ShouldUseAuthoritativeNav()) return LanHooks.WallD4(origin, end);
            UnityEngine.Vector3 dst = end.ToFloat();
            return meshMap.GetCanReachPositionEx(origin.ToFloat(), ref dst);
        }

        private static bool ProbeWallFanD4(Moba.MeshMap.MeshMapMgr meshMap, LogicVector3 origin, LogicVector3 dirD4, int forwardDistD4, int sideDistD4)
        {
            if (ProbeWallRayD4(meshMap, origin, dirD4, forwardDistD4))
            {
                return true;
            }
            // +/-25 deg pure integer rotation (cos25 = 9063, sin25 = 4226, scale 10000)
            int rx1 = (int)(((long)dirD4.x * 9063L - (long)dirD4.z * 4226L) / 10000L);
            int rz1 = (int)(((long)dirD4.x * 4226L + (long)dirD4.z * 9063L) / 10000L);
            if (ProbeWallRayD4(meshMap, origin, new LogicVector3(rx1, 0, rz1), sideDistD4))
            {
                return true;
            }
            int rx2 = (int)(((long)dirD4.x * 9063L + (long)dirD4.z * 4226L) / 10000L);
            int rz2 = (int)(((long)dirD4.x * -4226L + (long)dirD4.z * 9063L) / 10000L);
            return ProbeWallRayD4(meshMap, origin, new LogicVector3(rx2, 0, rz2), sideDistD4);
        }

        /// <summary>
        /// Batch H2 [P1 #90 吞神童子 1技能 步生花] + Bug #07 [P0 #95 霜狼酋长 & #89 虎妞 2技能推墙保晕]:
        /// 1. For #90 (1900100..1900104): move stealth/buff HurtNode to mStartFlyOut so mid-dash CC doesn't waste CD.
        /// 2. For #95/#89 (1950200..1950204, 1890200..1890204): extend mWaitEndTime to >=1000 (~1.5 logic frames)
        ///    so bInSkillMove protects Frame N+1 BatchHurtNode.DoRecv() from being cancelled by held joystick move.
        /// </summary>
        public static void OnPreHeroTimeMoveStart(HeroTimeMove node)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (node == null || node.owner == null || node.owner.skillData == null)
            {
                return;
            }
            int sid = node.owner.skillData.iSkillId;
            if (sid >= 1670300 && sid <= 1670302 && node.posToVar == "TargetPos")
            {
                // SetDirTransform #62 copies Target including BeatUp height. This is
                // its own transform, shared by the jump (#59) and wall request (#61).
                LogicTransform target = node.GetVar(node.posToVar).GetTransform();
                LogicVector3 point = target.position;
                if (LanHooks.ShouldUseAuthoritativeNav()) point.y = LanHooks.Ground;
                else
                {
                    int map = BattleUitls.CurrentBattle.CreationParams.stageParams.stageID;
                    if (map <= 0) map = BattleServerLogicCtrl.iMapID;
                    string name = LanHooks.GroundMapName(map);
                    if (name == null) return;
                    point.y = WemobaAuthNavData.GroundYD4(name);
                }
                target.position = point;
                return;
            }
            if (IsWallPushSkillId(sid))
            {
                if (node.mWaitEndTime < 1000)
                {
                    node.mWaitEndTime = 1000;
                }
                return;
            }
            if (sid < 1900100 || sid > 1900104)
            {
                return;
            }
            if (node.output == null || node.mStartFlyOut == null ||
                node.output.outConnections == null || node.mStartFlyOut.outConnections == null)
            {
                return;
            }
            List<SkillNodeConnection> src = node.output.outConnections;
            List<SkillNodeConnection> dst = node.mStartFlyOut.outConnections;
            for (int i = src.Count - 1; i >= 0; i--)
            {
                SkillNodeConnection conn = src[i];
                if (conn != null && conn.nextNodeTemplate != null && conn.nextNodeTemplate is HurtNode)
                {
                    bool alreadyInDst = false;
                    for (int j = 0; j < dst.Count; j++)
                    {
                        if (dst[j] != null && dst[j].nextNodeTemplate == conn.nextNodeTemplate)
                        {
                            alreadyInDst = true;
                            break;
                        }
                    }
                    if (!alreadyInDst)
                    {
                        dst.Add(conn);
                    }
                    src.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// Deterministic predicate (100% symmetric offline &amp; online):
        /// Returns true when the actor is locked inside a non-turnable non-normal skill QianYao
        /// (ActorStateId.Attacking) OR an active HeroTimeMove dash (mSkillState.bInSkillMove).
        /// Excludes normal attacks (preserves walk-canceling AA), post-QianYao backswing
        /// (preserves backswing cancel), turnable skills, and Spell channeling states.
        /// </summary>
        /// <summary>
        /// W7 + Bug #07 [P0 #95 霜狼酋长 (1950200..1950204) &amp; #89 虎妞 (1890200..1890204) 2技能推墙]:
        /// 1. Synchronously execute one final-position RangeHit sweep at posTo unconditionally BEFORE wall check
        ///    (fixes Repeat.timeLen(2000) &lt; mMovingTime(2400) AND populates UniqueActor for target wall probe).
        /// 2. Pure-integer 3-ray fan probe (0 deg 2.5m + +/-25 deg 2.2m) from posTo PLUS +1.5m forward wall probe
        ///    from every caught enemy's live position in UniqueActor, eliminating diagonal/corner/ice-wall misses.
        /// 3. Enforce mWaitEndTime &gt;= 1000 so Frame N+1 BatchHurtNode.DoRecv() stun is never dropped by held joystick.
        /// 100% deterministic offline &amp; online (pure integer rotation, 0 generic MethodSpec).
        /// </summary>
        public static void OnPreHeroTimeMoveFlyLogicFinished(HeroTimeMove node)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (node == null || node.owner == null || node.owner.skillData == null)
            {
                return;
            }
            int sid = node.owner.skillData.iSkillId;
            if (sid >= 1970100 && sid <= 1970104)
            {
                BladeArrival(node);
                return;
            }
            if (!IsWallPushSkillId(sid))
            {
                return;
            }

            // 1. Always execute one final-position RangeHit sweep first so Repeat.timeLen < mMovingTime never drops targets
            bool triggeredSweep = false;
            List<SkillNode> running = node.owner.runningNode;
            if (running != null)
            {
                int count = running.Count;
                for (int i = 0; i < count; i++)
                {
                    Repeat rep = running[i] as Repeat;
                    if (rep != null && rep.CurrState == NodeState.Running && rep.output != null)
                    {
                        rep.output.Go(rep);
                        rep.SetFinished(); // Short wall hits must not keep sweeping during EndWait.
                        triggeredSweep = true;
                        break;
                    }
                }
            }

            if (!triggeredSweep && node.mStartFlyOut != null && node.mStartFlyOut.outConnections != null)
            {
                List<SkillNodeConnection> startConns = node.mStartFlyOut.outConnections;
                for (int i = 0; i < startConns.Count; i++)
                {
                    Repeat repTpl = (startConns[i] != null) ? (startConns[i].nextNodeTemplate as Repeat) : null;
                    if (repTpl != null && repTpl.output != null && repTpl.output.outConnections != null)
                    {
                        List<SkillNodeConnection> repConns = repTpl.output.outConnections;
                        for (int j = 0; j < repConns.Count; j++)
                        {
                            if (repConns[j] != null && repConns[j].nextNodeTemplate != null)
                            {
                                SkillVarDomain domain = node.owner.RequestNewDomain(node.GetDomain());
                                domain.SetVar(node.mEndPostionVar, SkillVar.New().Construct(node.posTo));
                                node.owner.ExecuteTemplateNode(repConns[j].nextNodeTemplate, domain);
                            }
                        }
                        break;
                    }
                }
            }

            // 2. Pure-integer 3-ray fan probe from posTo + per-pushed-target +1.5m forward wall probe
            if (!node.bReachObstruct && node.isJudgeObstruct &&
                BattleDriver.Instance != null && BattleDriver.Instance.CurrentBattle != null &&
                BattleDriver.Instance.CurrentBattle.mMeshMap != null)
            {
                Moba.MeshMap.MeshMapMgr meshMap = BattleDriver.Instance.CurrentBattle.mMeshMap;
                LogicVector3 dir = node.posTo - node.posFrom;
                dir.y = 0;
                if (dir.magnitudeSq <= 10000L && node.mActor.IsVaild() &&
                    node.mActor.battleActor.actorInfo != null &&
                    node.mActor.battleActor.actorInfo.Transform != null)
                {
                    dir = node.mActor.battleActor.actorInfo.Transform.faceToD4;
                    dir.y = 0;
                }
                if (dir.magnitudeSq > 10000L)
                {
                    dir = LanHooks.HorizontalOffsetD4(dir,10000);
                    if (ProbeWallFanD4(meshMap, node.posTo, dir, 25000, 22000))
                    {
                        node.bReachObstruct = true;
                    }
                    else if (node.owner.UniqueActor != null && ActorContainerImp.GetInst() != null)
                    {
                        List<UniqueActorUtils.UANode> caught = node.owner.UniqueActor.GetNodeList();
                        if (caught != null)
                        {
                            BattleActor caster = node.mActor.IsVaild() ? node.mActor.battleActor : null;
                            for (int i = 0; i < caught.Count; i++)
                            {
                                BattleActor victim = ActorContainerImp.GetInst().FindActor(caught[i].ActorId);
                                if (victim == null || victim.IsInvalid || victim.actorInfo == null ||
                                    victim.actorInfo.IsDead() || victim.actorInfo.Transform == null)
                                {
                                    continue;
                                }
                                if (caster != null && caster.Team != null && victim.Team != null &&
                                    caster.Team.m_TeamType == victim.Team.m_TeamType)
                                {
                                    continue;
                                }
                                LogicVector3 vPos = victim.actorInfo.Transform.position;
                                if (ProbeWallFanD4(meshMap, vPos, dir, 15000, 12000))
                                {
                                    node.bReachObstruct = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            // 3. Protect Frame N+1 BatchHurtNode.DoRecv() from joystick move cancellation
            if (node.bReachObstruct && node.mWaitEndTime < 1000)
            {
                node.mWaitEndTime = 1000;
            }
        }

        /// <summary>
        /// W3 [P0 龙女大招/风暴/沙神/潘神/科技/回城]:
        /// BevHeroCondStand.ExternalCondition omitted ActorStateId.Spell, allowing StandLS -> SetStand()
        /// to kill MySpellLS mid-channel during an active ActorStateNode(bCanNotMove=true) window and eat full CD.
        /// </summary>
        public static bool ShouldBlockBevHeroCondStand(BevNodeInputParam input)
        {
            if (input == null || input.owner == null)
            {
                return false;
            }
            BattleActor owner = input.owner;
            if (owner.actorInfo != null &&
                owner.actorInfo.behavior != null &&
                owner.actorInfo.behavior.logicMovement != null &&
                owner.actorInfo.behavior.logicMovement.state != null &&
                owner.actorInfo.behavior.logicMovement.state.stateId == ActorStateId.Spell)
            {
                return owner.actorInfo.behavior.logicMovement.state.GetSkillLSMethod().IsSkillFlowValid();
            }
            return false;
        }

        /// <summary>
        /// W3 [P0]: Protect SNSpell channels ONLY during their official initial ActorStateNode(bCanNotMove=true)
        /// lock window (e.g. 0.3s Longnv, 0.8s Fengbao, 0.25s Panshen/BackCastle) so stale/micro joystick input
        /// cannot kick BevActionSkill out. Once IsCanMove() becomes true, intentional joystick cancels normally.
        /// </summary>
        public static bool HasMovePosCmdBreakingBevActionSkill(AICmdSystem cmdSys, Bev_Command cmd, BevNodeInputParam input)
        {
            if (cmdSys == null) return false;
            if (!cmdSys.HasCurFrameCmd(cmd)) return false;
            if (cmd == Bev_Command.BEVCMD_MOVEPOS && input != null && input.owner != null)
            {
                BattleActor owner = input.owner;
                // MOVEPOS must not end these casts before the damage outlet
                // starts the dash / publishes the mark, or during forced travel.
                MobaSkill cast = input.cmdCastSkillParam.mobaSkill;
                if (cast != null)
                {
                    int group = cast.skillData.iSkillId / 100;
                    if ((group == 17601 || group == 16002 || group == 16012) &&
                        IsActorInProtectedSkillCast(owner)) return false;
                }
                if (owner.actorInfo != null &&
                    owner.actorInfo.behavior != null &&
                    owner.actorInfo.behavior.logicMovement != null &&
                    owner.actorInfo.behavior.logicMovement.state != null &&
                    owner.actorInfo.behavior.logicMovement.state.stateId == ActorStateId.Spell &&
                    owner.m_BuffCtrlEffect != null &&
                    !owner.m_BuffCtrlEffect.IsCanMove())
                {
                    return false;
                }
            }
            return true;
        }

        public static bool IsActorInProtectedSkillCast(BattleActor actor)
        {
            if (actor == null || actor.m_isInvalid)
            {
                return false;
            }
            if (actor.mSkillState != null && actor.mSkillState.bInSkillMove)
            {
                return true;
            }
            if (actor.actorInfo != null &&
                actor.actorInfo.behavior != null &&
                actor.actorInfo.behavior.logicMovement != null &&
                actor.actorInfo.behavior.logicMovement.state != null &&
                actor.actorInfo.behavior.logicMovement.state.stateId == ActorStateId.Attacking)
            {
                MAMI_Logic.SkillLS.OpMethod skillLSMethod = actor.actorInfo.behavior.logicMovement.state.GetSkillLSMethod();
                if (skillLSMethod != null &&
                    !skillLSMethod.CanTurnDir() &&
                    skillLSMethod.IsSkillFlowValid() &&
                    skillLSMethod.IsInQianYao() &&
                    !skillLSMethod.IsPlayNomalSkill())
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Pre-hook on Moba.BevActionMoving::MovePath(BevNodeInputParam):
        /// Defers MoveByPath -> SwitchToRun -> MySkillLS.OnExit -> BreakSkill while in protected skill cast
        /// (#90 步生花, #54 闪避射击, #86 核动力冲刺, #23/#29/#38/#40/#52 &amp; all HeroTimeMove skills),
        /// and marks m_TargetPos dirty with an unreachable sentinel so held-joystick movement resumes
        /// on the exact first frame after QianYao / HeroTimeMove finishes.
        /// </summary>
        public static bool ShouldDeferBevActionMovingMovePath(BevActionMoving moving, BevNodeInputParam input)
        {
            if (moving == null || input == null || input.owner == null)
            {
                return false;
            }
            if (!IsActorInProtectedSkillCast(input.owner))
            {
                return false;
            }
            moving.m_RunningStatus = BevRunningStatus.k_BRS_Executing;
            moving.m_TargetPos = new LogicVector3(int.MinValue, 0, int.MinValue);
            return true;
        }

        /// <summary>
        /// Pre-hook on Moba.BevActionMoving::ChangeDir(BevNodeInputParam):
        /// Prevents a held left joystick from twisting facing direction mid-dash / mid-QianYao.
        /// </summary>
        public static bool ShouldSkipBevActionMovingChangeDir(BevNodeInputParam input)
        {
            if (input == null || input.owner == null)
            {
                return false;
            }
            return IsActorInProtectedSkillCast(input.owner);
        }

        /// <summary>
        /// Apply Flash and Gemini targeting only to this input's queued command.
        /// Movement arbitration runs after successful skill execution.
        /// </summary>
        public static void OnPostAISystemCmdSkillClearMovePos(AISystem ai, BattleInput input)
        {
            if (ai == null || input == null || input.cmdId != 4 || ai.m_AICmdSystem == null || ai.m_Owner == null)
            {
                return;
            }
            BattleInputArgs_PlaySkill args = input.args as BattleInputArgs_PlaySkill;
            if (args == null)
            {
                return;
            }
            if (!LanHooks.QueuedCommand(ai.GetBevCmdCastSkillParam())) return;
            MobaSkill skill = null;
            if (ai.m_Owner.actorInfo != null && ai.m_Owner.actorInfo.behavior != null)
            {
                skill = ai.m_Owner.actorInfo.behavior.FindSkillById(args.skillID);
            }
            if (skill != null && !skill.IsNormalSkill())
            {
                if (args.skillID == LanHooks.FlashId && LanHooks.IsHumanControlledOperationActor(ai.m_Owner))
                {
                    CmdCastSkillParam cast = ai.GetBevCmdCastSkillParam();
                    if (cast != null && cast.mobaSkill == skill)
                    {
                        LogicVector3 frozen = args.dir;
                        cast.targetPos = ai.m_Owner.actorInfo.Transform.position + frozen.ProductD4(LanHooks.FlashRange - 500);
                        if (ai.m_AICmdSystem.HasCurFrameCmd(Bev_Command.BEVCMD_SEEKCASTSKILLPOS))
                            ai.m_BevTreeInputData.seekCastSkillPosParam.targetPos = cast.targetPos;
                    }
                }
                if (!args.bManual && args.skillID >= 1480200 && args.skillID <= 1480204)
                    AimGeminiTap(ai, skill);
            }
        }

        /// <summary>
        /// Batch H2 [P1/P2 #54/#33/#69/#90/#97]:
        /// Implement ignored GetPositionRoleToward.rotToHit == true using pure D4 integer math,
        /// and tag the resulting LogicTransform so TeleportNode::DoTeleport honors it.
        /// </summary>
        public static void OnPostGetPositionRoleToward(GetPositionRoleToward node, LogicTransform targetTrans, LogicTransform outTrans)
        {
            if (node == null || !node.rotToHit || targetTrans == null || outTrans == null)
            {
                return;
            }
            LogicVector3 toTarget = targetTrans.position - outTrans.position;
            toTarget.y = 0;
            if (toTarget.x != 0 || toTarget.z != 0)
                outTrans.faceToD4 = LanHooks.HorizontalOffsetD4(toTarget,10000);
            else
                outTrans.faceToD4 = LanHooks.HorizontalOffsetD4(outTrans.faceToD4,-10000);
            _rotToHitTransforms[_rotToHitWriteIdx] = outTrans;
            _rotToHitWriteIdx = (_rotToHitWriteIdx + 1) & 15;
        }

        /// <summary>
        /// Batch H2 [P1/P2 #54/#33/#69/#90/#97]:
        /// In TeleportNode::DoTeleport, if setRot is enabled and mTrans came from a rotToHit=true
        /// GetPositionRoleToward node, turn the caster toward target instead of along displacement vector.
        /// </summary>
        public static LogicVector3 ResolveTeleportTurnDir(LogicVector3 defaultDirD, TeleportNode node)
        {
            if (node == null || !node.setRot || node.mTargetNameIsActor || node.mTrans == null)
            {
                return defaultDirD;
            }
            LogicTransform trans = node.mTrans;
            for (int i = 0; i < _rotToHitTransforms.Length; i++)
            {
                if (_rotToHitTransforms[i] == trans)
                {
                    if (trans.faceToD4.x != 0 || trans.faceToD4.z != 0)
                    {
                        return trans.faceToD4;
                    }
                    break;
                }
            }
            return defaultDirD;
        }

        /// <summary>
        /// Batch H2 [P2 #33/#90 + global NaN guard]:
        /// Prevent Transparent::OnStart division by zero (timeLen <= 0 -> -Infinity / NaN alpha),
        /// and align #33 / #90 ult pre-teleport invisibility duration from 0 to 1000 (0.10s).
        /// </summary>
        public static void OnPreTransparentStart(Transparent node)
        {
            if (WemobaLanSession.IsOfficialRankedMatch() || node == null || node.timeLen > 0)
            {
                return;
            }
            int sid = (node.owner != null && node.owner.skillData != null) ? node.owner.skillData.iSkillId : 0;
            if ((sid >= 1330300 && sid <= 1330302) || (sid >= 1900300 && sid <= 1900302))
            {
                node.timeLen = 1000;
            }
            else
            {
                node.timeLen = 1;
            }
        }

        // ==================== Batch H3 + v25: Deterministic Resistance, Pierce & Attr Fixes ====================

        private static long GetConstantCoeValue(int id)
        {
            if (MAMI.CoreEntry.dataMgr != null && MAMI.CoreEntry.dataMgr.gameTables != null)
            {
                object obj;
                if (MAMI.CoreEntry.dataMgr.gameTables.TryGetValue(typeof(ConstantCoeDesc).GetHashCode(), out obj))
                {
                    GameData<DataKey1, ConstantCoeDesc> tbl = obj as GameData<DataKey1, ConstantCoeDesc>;
                    if (tbl != null)
                    {
                        ConstantCoeDesc row = tbl.Find(DataKey1.Key(id));
                        if (row != null)
                        {
                            return (long)row.iValue;
                        }
                    }
                }
            }
            return 10000L;
        }

        private static long ComputeEffectiveResistance(DamageCalculator dc, long res, long pierceRate, long flatPierce)
        {
            // Target resistance already reduced <= 0 by true resistance-shred debuffs:
            // penetration (% or flat) only ignores positive resistance and must neither shrink
            // existing negative resistance (which reduced damage when buying % pierce!) nor
            // push positive resistance below 0 into damage amplification.
            if (WemobaLanSession.IsOfficialRankedMatch()) return dc.Product(res, 10000L - pierceRate) - flatPierce;
            if (res <= 0L)
            {
                return res;
            }
            long clampedRate = dc.Clamp(pierceRate, 0L, 10000L);
            if (flatPierce < 0L)
            {
                flatPierce = 0L;
            }
            long eff = dc.Product(res, 10000L - clampedRate) - flatPierce;
            return eff < 0L ? 0L : eff;
        }

        private static bool HasBackdoorProtectionBuff(BattleActor actor)
        {
            if (actor == null || actor.IsBiology() || actor.actorInfo == null || actor.actorInfo.behavior == null)
            {
                return false;
            }
            Buff b20 = actor.actorInfo.behavior.GetBuff(20020020);
            if (b20 != null && !b20.bFinished) return true;
            Buff b21 = actor.actorInfo.behavior.GetBuff(20020021);
            return b21 != null && !b21.bFinished;
        }

        public static long ComputeArmorCoe(DamageCalculator dc)
        {
            if (dc == null || dc.input.attacker == null || dc.input.behit == null ||
                dc.input.attacker.attrib == null || dc.input.behit.attrib == null)
            {
                return 0L;
            }
            long pierceRate = dc.input.attacker.attrib.GetAttr(AttrType.EN_ATTR_ARMOR_PIERCE_RATE);
            long flatPierce = dc.input.attacker.attrib.GetAttr(AttrType.EN_ATTR_ARMOR_PIERCE);
            long armor = dc.input.behit.attrib.GetAttr(AttrType.EN_ATTR_ARMOR);
            // Neutralize legacy backdoor +300 armor buff when 66% final damage reduction is active.
            if (!WemobaLanSession.IsOfficialRankedMatch() && HasBackdoorProtectionBuff(dc.input.behit.battleActor))
            {
                armor -= 300L;
                if (armor < 0L) armor = 0L;
            }
            long effArmor = ComputeEffectiveResistance(dc, armor, pierceRate, flatPierce);

            if (dc is PveDamageCalculator)
            {
                long a2 = GetConstantCoeValue(1);
                long a3 = GetConstantCoeValue(2);
                int atkLv = (dc.input.attacker.RoleData != null && dc.input.attacker.RoleData.Level > 0)
                    ? (int)dc.input.attacker.RoleData.Level : 1;
                int defLv = (dc.input.behit.RoleData != null && dc.input.behit.RoleData.Level > 0)
                    ? (int)dc.input.behit.RoleData.Level : 1;
                RoleLevelCoeDesc atkCoe = ActorDataBase.GetRoleLevelCoeDesc(atkLv);
                RoleLevelCoeDesc defCoe = ActorDataBase.GetRoleLevelCoeDesc(defLv);
                long attenAtk = (atkCoe != null && atkCoe.iArmorAttenuation > 0) ? (long)atkCoe.iArmorAttenuation : 100L;
                long attenDef = (defCoe != null && defCoe.iArmorAttenuation > 0) ? (long)defCoe.iArmorAttenuation : 100L;

                long pveCoe;
                if (effArmor < 0L)
                {
                    pveCoe = 10000L - dc.Divid(dc.Product(a3, effArmor), attenDef);
                }
                else
                {
                    long denom = attenAtk + dc.Product(a2, effArmor);
                    pveCoe = denom > 0L ? dc.Divid(attenAtk, denom) : 10000L;
                }
                return dc.Clamp(pveCoe, 0L, 13000L);
            }

            long coe;
            if (effArmor < 0L)
            {
                coe = 10000L - dc.Divid(dc.Product(10000L, effArmor), 100L);
            }
            else
            {
                coe = dc.Divid(100L, 100L + dc.Product(10000L, effArmor));
            }
            return dc.Clamp(coe, 0L, 13000L);
        }

        public static long ComputeMagicArmorCoe(DamageCalculator dc)
        {
            if (dc == null || dc.input.attacker == null || dc.input.behit == null ||
                dc.input.attacker.attrib == null || dc.input.behit.attrib == null)
            {
                return 0L;
            }
            long mdPierceRate = dc.input.attacker.attrib.GetAttr(AttrType.EN_ATTR_MD_PIERCE_RATE);
            long mdPierce = dc.input.attacker.attrib.GetAttr(AttrType.EN_ATTR_MD_PIERCE);
            long md = dc.input.behit.attrib.GetAttr(AttrType.EN_ATTR_MAGIC_DEF);
            // Neutralize legacy backdoor +1200 MR buff when 66% final damage reduction is active.
            if (!WemobaLanSession.IsOfficialRankedMatch() && HasBackdoorProtectionBuff(dc.input.behit.battleActor))
            {
                md -= 1200L;
                if (md < 0L) md = 0L;
            }
            long effMd = ComputeEffectiveResistance(dc, md, mdPierceRate, mdPierce);

            // PVE / Challenge uses RoleLevelCoeDesc.iMagicDefAttenuation and ConstantCoeDesc(3)/(4)
            // (also fixes vanilla PveDamageCalculator.MagicArmorCoe reading EN_ATTR_ARMOR instead of EN_ATTR_MAGIC_DEF).
            if (dc is PveDamageCalculator)
            {
                long a2 = GetConstantCoeValue(3);
                long a3 = GetConstantCoeValue(4);
                int atkLv = (dc.input.attacker.RoleData != null && dc.input.attacker.RoleData.Level > 0)
                    ? (int)dc.input.attacker.RoleData.Level : 1;
                int defLv = (dc.input.behit.RoleData != null && dc.input.behit.RoleData.Level > 0)
                    ? (int)dc.input.behit.RoleData.Level : 1;
                RoleLevelCoeDesc atkCoe = ActorDataBase.GetRoleLevelCoeDesc(atkLv);
                RoleLevelCoeDesc defCoe = ActorDataBase.GetRoleLevelCoeDesc(defLv);
                long attenAtk = (atkCoe != null && atkCoe.iMagicDefAttenuation > 0) ? (long)atkCoe.iMagicDefAttenuation : 100L;
                long attenDef = (defCoe != null && defCoe.iMagicDefAttenuation > 0) ? (long)defCoe.iMagicDefAttenuation : 100L;

                long pveCoe;
                if (effMd < 0L)
                {
                    pveCoe = 10000L - dc.Divid(dc.Product(a3, effMd), attenDef);
                }
                else
                {
                    long denom = attenAtk + dc.Product(a2, effMd);
                    pveCoe = denom > 0L ? dc.Divid(attenAtk, denom) : 10000L;
                }
                return dc.Clamp(pveCoe, 0L, 13000L);
            }

            long coe;
            if (effMd < 0L)
            {
                coe = 10000L - dc.Divid(dc.Product(10000L, effMd), 100L);
            }
            else
            {
                coe = dc.Divid(100L, 100L + dc.Product(10000L, effMd));
            }
            return dc.Clamp(coe, 0L, 13000L);
        }

        private static long CalcDeterministicMagicArmorCoe(DamageCalculator dc)
        {
            return ComputeMagicArmorCoe(dc);
        }

        /// <summary>
        /// v25: DamageCalculator::BaseHitValue() originally multiplied by EN_ATTR_ATK_GET_DMG_RATE /
        /// EN_ATTR_AP_GET_DMG_RATE and then DamageCalculator::CalcHitValue() multiplied by the exact
        /// same attribute a second time (turning -10% into -19% and +10% into +21%). Returning 0 here
        /// removes the duplicate first multiplication while keeping single application in CalcHitValue().
        /// </summary>
        public static int FilterBaseHitGetDmgRate(ActorAttribute attrib, AttrType attrType)
        {
            return WemobaLanSession.IsOfficialRankedMatch() ? attrib.GetAttr(attrType) : 0;
        }

        /// <summary>
        /// v25: Attr.CAttr::AttrLimit capped EN_ATTR_MD_PIERCE_RATE at [0, 10000] but omitted
        /// EN_ATTR_ARMOR_PIERCE_RATE. Clamp armor pierce rate to [0, 10000] symmetrically.
        /// </summary>
        public static void OnPostCAttrInit(Attr.CAttr attr)
        {
            if (!WemobaLanSession.IsOfficialRankedMatch() && attr != null && attr.mKey == AttrType.EN_ATTR_ARMOR_PIERCE_RATE)
            {
                attr.mLimitMin = 0;
                attr.mLimitMax = 10000;
            }
        }

        private static bool IsMagicImmune(DamageCalculator dc)
        {
            if (dc == null || dc.input.behit == null || dc.input.behit.attrib == null)
            {
                return false;
            }
            return dc.input.behit.attrib.GetAttrValue(AttrType.EN_ATTR_IMMUNE_ALL_SKILL) > 0 ||
                   dc.input.behit.attrib.GetAttrValue(AttrType.EN_ATTR_IMMUNE_MAGIC_SKILL) > 0;
        }

        private static bool IsPhysicalImmune(DamageCalculator dc)
        {
            if (dc == null || dc.input.behit == null || dc.input.behit.attrib == null)
            {
                return false;
            }
            return dc.input.behit.attrib.GetAttrValue(AttrType.EN_ATTR_IMMUNE_ALL_SKILL) > 0 ||
                   dc.input.behit.attrib.GetAttrValue(AttrType.EN_ATTR_IMMUNE_PHYSICAL_SKILL) > 0;
        }

        private static bool IsNeutralMonsterOrBoss(BattleActor actor)
        {
            if (actor == null) return false;
            // Never cap PVE Campaign / Challenge enemies (they are Red team stage mobs/bosses, not PVP neutral creeps)
            if (MobaGameType.gameType == GameType.PVE || BattleUitls.IsPVEMode() || GodxModesLocal.ChallengeActive())
            {
                return false;
            }
            int t = (int)actor.ActorType;
            if (t != 2 && t != 3) return false;
            // In PVP/PVC, only cap neutral jungle creeps & Dragon/Baron (TeamType_White)
            return actor.Team == null || actor.Team.m_TeamType == BattleTeamType.TeamType_White;
        }

        /// <summary>
        /// W6 Plan B [Building Magic Resistance]:
        /// DamageCalculator::CalcHitValue originally added BaseConfig(44) (+30% AP) AFTER armor/MR as pure
        /// true damage on EVERY iCapIndex < 10 SET_HURT against buildings (double-firing on Lucifer R E2 x3
        /// and firing 5x on Tech God R turrets). Restrict it strictly to primary Phy auto-attacks and mitigate
        /// via pure-Int64 deterministic MagicArmorCoe (respecting base 300 MR + backdoor +1200 MR).
        /// </summary>
        public static long ScaleBuildingApBonusDmg(DamageCalculator dc, long rawBonus)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return rawBonus;
            if (dc == null || rawBonus <= 0L)
            {
                return 0L;
            }
            if (dc.input.dmgType != MobaSkillData.DamageType.Phy)
            {
                return 0L;
            }
            if (IsMagicImmune(dc))
            {
                return 0L;
            }
            return rawBonus * CalcDeterministicMagicArmorCoe(dc) / 10000L;
        }

        private static long TowerRateD4(int map, int role)
        {
            // Both 1v1 and 3v3 use map1. Exclude other modes sharing a spawner.
            if (map == 1 && (role == 2468 || role == 2470)) return 12500L;
            if (map == 1901 && (role == 2500 || role == 2501 || role == 2480 || role == 2482)) return 10000L;
            if (map == 1902 && role >= 2504 && role <= 2509) return role <= 2505 ? 12000L : 11000L;
            if (map == 1913 && role >= 2701 && role <= 2706)
                return role <= 2702 ? 17500L : role <= 2704 ? 16500L : 16000L;
            return 0L;
        }

        private static long BackdoorRateD4(int map, int frame)
        {
            if (frame < 7200) return map == 1901 ? 11500L : 12500L;
            if (frame < 10800) return map == 1901 ? 11000L : 11500L;
            return 10000L;
        }

        private static int BuildingHitFrame(BattleActor attacker)
        {
            return LanHooks.ShouldUseAuthoritativeNav()
                ? WemobaLanLockstepDriver.ExecutedAuthoritativeFrames : attacker.OwnerBattle.FrameCount;
        }

        /// <summary>
        /// Batch H3 [P1 #33/#35/#44] + W6 Plan B [Building Magic Resistance #57/7160022]
        /// + P0 Backdoor Protection (66% final damage reduction across all damage types & summons).
        /// Deterministic pure-Int64 formula damage override for audited skills & building damage balance.
        /// Returns true if handled (result written to finalDmg), false to fall through to vanilla CalcHitValue.
        /// </summary>
        public static bool TryCalcDeterministicFormulaHurt(DoHurtEffect effect, out long finalDmg)
        {
            finalDmg = 0L;
            if (WemobaLanSession.IsOfficialRankedMatch()) return false;
            if (effect == null || effect.damageCalculator == null)
            {
                return false;
            }
            BattleActor target = effect.behit.IsVaild() ? effect.behit.battleActor : null;
            bool backdoorProtected = HasBackdoorProtectionBuff(target);
            bool handled = TryCalcDeterministicFormulaHurtInner(effect, out finalDmg);
            if (!backdoorProtected)
            {
                return handled;
            }
            if (!handled)
            {
                DamageCalculator dc = effect.damageCalculator;
                long val = dc.CalcHitValue();
                if (!string.IsNullOrEmpty(effect.skillEffect.szFormula))
                {
                    BattleActor attacker = effect.attacker.IsVaild() ? effect.attacker.battleActor : null;
                    MobaHitVars hitVars = new MobaHitVars();
                    hitVars.varHelper.SetVar("dmg", (int)val);
                    RPN rpn = BattleDriver.Instance.rpnCache.GetRpn(effect.skillEffect.szFormula);
                    MobaVarHelper.ApplyRPNBaseVar(rpn, attacker, target, effect.carrier, hitVars);
                    if (rpn != null)
                    {
                        val = rpn.Evaluate();
                    }
                    dc.DoPVCDamageMultiplier(ref val);
                }
                finalDmg = val;
            }
            if (finalDmg > 0L)
            {
                finalDmg = finalDmg * 3400L / 10000L; // 66% damage reduction without enemy minions
            }
            return true;
        }

        private static readonly Callback<int, SkillHandlerArg> RebornRelease = OnRebornRelease;

        private static readonly Callback<Moba.ResPool.ResPoolNodeMgr, ResCollector> HeroResources = CollectHeroResources;
        private static bool rebornViews;

        private static void CollectHeroResources(Moba.ResPool.ResPoolNodeMgr mgr, ResCollector collector)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            bool monkey = false, reborn = false;
            for (int i = 0; i < collector.resList.Count; ++i)
            {
                string path = collector.resList[i].strResPath;
                if (path.IndexOf("douzhanshen", StringComparison.OrdinalIgnoreCase) >= 0) monkey = true;
                if (path.IndexOf("niutourenzhishen", StringComparison.OrdinalIgnoreCase) >= 0) reborn = true;
            }
            if (monkey) collector.AddResource(WemobaDataOverlay.SprintFlow, ResCollector.ResType.SkillFlow);
            if (reborn) collector.AddResource(WemobaHeroViews.GoldPrefab, ResCollector.ResType.Effect);
        }

        internal static void BindBattleEvents(bool enable)
        {
            ClearHeroEvents();
            rebornViews = enable;
            BindFirst("OnCollectRole", HeroResources, enable);
            BindFirst("OnHeroMode_PressUp", RebornRelease, enable);
        }

        // The native Action<T1,T2> is in System.Core. Use the event's own delegate type.
        private static readonly System.Reflection.FieldInfo ActorHandlers =
            typeof(MobaDelegateHandler<ActorInfo, ActorEventArgs>).GetField("m_Handlers");
        private static readonly Delegate Dying = ActorCallback(OnDying);
        private static readonly Delegate CloneHit = ActorCallback(OnCloneHit);
        private static readonly Delegate FatalHit = ActorCallback(OnCloneFatalHit);
        private static readonly List<ActorBehavior> RebornOwners = new List<ActorBehavior>();
        private static readonly List<int> RebornCasting = new List<int>();

        private static Delegate ActorCallback(Callback<ActorInfo, ActorEventArgs> handler)
        {
            return Delegate.CreateDelegate(ActorHandlers.FieldType.GetGenericArguments()[0], null, handler.Method);
        }

        private static void SetActorCallback(object evt, Delegate callback, bool enable)
        {
            System.Collections.IList handlers = (System.Collections.IList)ActorHandlers.GetValue(evt);
            handlers.Remove(callback);
            if (enable) handlers.Add(callback);
        }

        internal static void RegisterReborn(BattleHero hero)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            EndHeroLife(hero);
            RebornCasting.Remove(hero.ActorId);
            if (hero.actorInfo.iRole == 38 || hero.actorInfo.iRole == 27) StateFor(hero);
            // Keep the optional offline sandbox multiplier outermost so it can still detach.
            if (hero.actorInfo.iRole == 38 || hero.actorInfo.iRole == 27 || hero.actorInfo.iRole == 97)
                MonkeySpeedHook.Install(hero.actorInfo);
            if (hero.actorInfo.iRole != 46) return;
            ActorBehavior behavior = hero.actorInfo.behavior;
            if (!RebornOwners.Contains(behavior)) RebornOwners.Add(behavior);
            SetActorCallback(behavior.OnDying, Dying, true);
        }

        private static void OnDying(ActorInfo self, ActorEventArgs args)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            BattleActor actor = self.battleActor;
            if (actor is BattleClonerActor)
            {
                OnCloneDying(self);
                return;
            }
            if (!(actor is BattleHero) || self.iRole != 46 || self.IsCleanUP || self.IsDead() ||
                self.attrib.bIsReborn || self.attrib.bIsDyingSkill || args.bIsDyingSkill ||
                actor.hasRebornBuff > 0 || RebornCasting.Contains(actor.ActorId)) return;
            ActorBehavior behavior = self.behavior;
            for (int id = 146040; id <= 146042; ++id)
                if (behavior.HasBuff(id)) return;
            int level = behavior.GetMobaSkillLevel(30);
            if (level != 1 && level != 2) return;
            MobaSkill ult = behavior.containerArray.FindMobaSkillById(1460300 + level);
            if (ult == null || ult.skillData.iSkillId != 1460300 + level ||
                ult.iRestCoolDownFrames > 0 || !ult.mConsume.IsEnough()) return;

            // DealWithDie calls SetDead immediately after this event. A queued Addbuff is too late.
            // SyncDisableDuration -> ArmRebornMark runs inside OnEnter, before SetDead reads the mark.
            behavior.mBuffMgr.AddBuffDirectly(146040 + level, self, level);
            if (actor.hasRebornBuff <= 0) throw new InvalidOperationException("Rebirth mark failed to arm");
            ult.DoSkillCD();
            ult.mConsume.DoConsume();
        }

        private static bool ActiveMonkeyBuff(ActorInfo owner, int first, int last)
        {
            if (owner == null || owner.IsCleanUP || owner.behavior == null || owner.behavior.mBuffMgr == null) return false;
            List<Buff> buffs = owner.behavior.lstBuff;
            if (buffs == null) return false;
            for (int i = 0; i < buffs.Count; ++i)
            {
                Buff buff = buffs[i];
                if (buff != null && buff.buffId >= first && buff.buffId <= last && !buff.IsFinished()) return true;
            }
            return false;
        }

        internal static bool IsMonkeySpinEnhanced(ActorInfo owner)
        {
            return !WemobaLanSession.IsOfficialRankedMatch() && ActiveMonkeyBuff(owner, 138050, 138054);
        }

        private sealed class MonkeySpeedHook : Attr.Hook.AttrHooker
        {
            private readonly ActorInfo owner;
            private readonly Attr.Hook.AttrHooker inner;

            private MonkeySpeedHook(ActorInfo actor, Attr.Hook.AttrHooker previous) : base(null)
            {
                owner = actor;
                inner = previous;
            }

            internal static void Install(ActorInfo actor)
            {
                Attr.CAttrMgr mgr = actor.attrib.AttrMgr;
                // AttrHooker.Create returns these two native roots. Never wrap an existing
                // chain again, even when the sandbox temporarily wraps our hook.
                if (mgr.mHook is Attr.Hook.AttrHookImp || mgr.mHook is Attr.Hook.AttrHookNet)
                    mgr.mHook = new MonkeySpeedHook(actor, mgr.mHook);
            }

            public override int GetAttr(AttrType type)
            {
                int speed = inner.GetAttr(type);
                const int id = WemobaDataOverlay.MonkeySpeedBuff;
                if (type != AttrType.EN_ATTR_MOVE_SPEED || WemobaLanSession.IsOfficialRankedMatch() ||
                    owner.battleActor == null) return speed;
                if (owner.iRole == 97 && ActiveMonkeyBuff(owner, 197210, 197210))
                    return BoundedInt((long)speed * 130L / 100L);
                if (owner.iRole == 27 && RapidStrike(owner.battleActor))
                    return BoundedInt((long)speed * 120L / 100L);
                if (owner.iRole != 38 || !ActiveMonkeyBuff(owner, id, id)) return speed;
                return Math.Min(522, BoundedInt((long)speed * 15000L / 10000L));
            }

            public override void AddNode(Attr.Hook.HookNode node) { inner.AddNode(node); }
            public override void DelNode(Attr.Hook.HookNode node) { inner.DelNode(node); }
            public override void OnDeInit() { inner.OnDeInit(); }
        }

        private struct MonkeyCast
        {
            internal BattleActor Owner;
            internal int OwnerId, Serial, CloneSerial, CloneId;
            internal ActorBehavior Clone;
            internal bool EnemyHit;
        }
        private static readonly List<MonkeyCast> MonkeyCasts = new List<MonkeyCast>(10);

        private static void ReleaseClone(MonkeyCast cast)
        {
            if (cast.Clone == null) return;
            SetActorCallback(cast.Clone.OnDying, Dying, false);
            SetActorCallback(cast.Clone.OnBehit, CloneHit, false);
            SetActorCallback(cast.Clone.OnFatalHit, FatalHit, false);
        }

        private static void ClearHeroEvents()
        {
            for (int i = 0; i < RebornOwners.Count; ++i)
                SetActorCallback(RebornOwners[i].OnDying, Dying, false);
            rebornViews = false;
            RebornOwners.Clear();
            RebornCasting.Clear();
            RestoreMonkeyRing();
            for (int i = 0; i < MonkeyCasts.Count; ++i) ReleaseClone(MonkeyCasts[i]);
            MonkeyCasts.Clear();
            while (Passives.Count != 0) ReleasePassive(Passives.Count - 1);
            CurrentEffects.Clear();
            CurrentPlayers.Clear();
            CurrentRenderers.Clear();
            RestoreFieldViews();
            EffectViews.Clear();
            PlayerViews.Clear();
            WemobaHeroViews.Clear();
        }

        private static void BeginMonkeyCast(ActorInfo self)
        {
            if (!(self.battleActor is BattleHero)) return;
            for (int i = 0; i < MonkeyCasts.Count; ++i)
            {
                MonkeyCast cast = MonkeyCasts[i];
                if (cast.Owner != self.battleActor || cast.OwnerId != self.battleActor.ActorId) continue;
                ++cast.Serial;
                MonkeyCasts[i] = cast;
                return;
            }
            MonkeyCast first = new MonkeyCast();
            first.Owner = self.battleActor;
            first.OwnerId = first.Owner.ActorId;
            first.Serial = 1;
            MonkeyCasts.Add(first);
        }

        // Phase 0 creates and registers 710x before the matching 13801x enters.
        internal static void TrackMonkeyClone(Buff hide)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            BattleActor owner = hide.owner.battleActor;
            for (int i = 0; i < MonkeyCasts.Count; ++i)
            {
                MonkeyCast cast = MonkeyCasts[i];
                if (cast.Owner != owner || cast.OwnerId != owner.ActorId || cast.Serial == cast.CloneSerial) continue;
                List<BattleActor> members = owner.Team.Members;
                BattleClonerActor newest = null;
                for (int j = 0; j < members.Count; ++j)
                {
                    BattleClonerActor clone = members[j] as BattleClonerActor;
                    if (clone != null && clone.actorInfo != null && !clone.actorInfo.IsCleanUP && clone.GetCaller() == owner &&
                        clone.actorInfo.iRole == 7100 + hide.buffId - 138015 && !clone.IsInvalid && !clone.actorInfo.IsDead() &&
                        !(clone.behavior == cast.Clone && clone.ActorId == cast.CloneId) &&
                        (newest == null || clone.ActorId > newest.ActorId)) newest = clone;
                }
                if (newest == null) return;
                ReleaseClone(cast);
                cast.Clone = newest.behavior;
                cast.CloneId = newest.ActorId;
                cast.CloneSerial = cast.Serial;
                cast.EnemyHit = false;
                MonkeyCasts[i] = cast;
                SetActorCallback(cast.Clone.OnBehit, CloneHit, true);
                SetActorCallback(cast.Clone.OnFatalHit, FatalHit, true);
                SetActorCallback(cast.Clone.OnDying, Dying, true);
                RedirectToDecoy(owner, newest);
                return;
            }
        }

        private static int CloneIndex(ActorInfo clone)
        {
            for (int i = 0; i < MonkeyCasts.Count; ++i)
            {
                MonkeyCast cast = MonkeyCasts[i];
                if (cast.Clone == clone.behavior && cast.CloneId == clone.battleActor.ActorId &&
                    cast.Owner.ActorId == cast.OwnerId && cast.Serial == cast.CloneSerial && clone.battleActor.GetCaller() == cast.Owner) return i;
            }
            return -1;
        }

        private static void OnCloneHit(ActorInfo clone, ActorEventArgs args)
        {
            if (args.iHitValue > 0 && clone.attrib.GetAttrValue(AttrType.EN_ATTR_HP) <= 0)
                RecordCloneAttacker(clone, args.relatedActor2);
        }

        private static void OnCloneFatalHit(ActorInfo clone, ActorEventArgs args)
        {
            if (args.mobaSkill != null) RecordCloneAttacker(clone, args.mobaSkill.owner);
        }

        private static void RecordCloneAttacker(ActorInfo clone, ActorInfo attacker)
        {
            if (attacker == null || WemobaLanSession.IsOfficialRankedMatch()) return;
            int i = CloneIndex(clone);
            if (i < 0) return;
            MonkeyCast cast = MonkeyCasts[i];
            cast.EnemyHit = attacker.battleActor.Team != cast.Owner.Team;
            MonkeyCasts[i] = cast;
        }

        private static void OnCloneDying(ActorInfo clone)
        {
            int i = CloneIndex(clone);
            if (i < 0) return;
            MonkeyCast cast = MonkeyCasts[i];
            ReleaseClone(cast);
            cast.Clone = null;
            MonkeyCasts[i] = cast;
            // Expiry and replacement both set bKillSelf, including expiry at zero HP.
            ActorInfo owner = cast.Owner.actorInfo;
            if (cast.EnemyHit && !clone.behavior.bKillSelf && clone.attrib.GetAttrValue(AttrType.EN_ATTR_HP) <= 0 &&
                owner != null && !owner.IsCleanUP && !owner.IsDead()) EndMonkeyStealth(owner);
        }

        private static void EndMonkeyStealth(ActorInfo owner)
        {
            for (int level = 0; level <= 4; ++level)
            {
                owner.behavior.mBuffMgr.RemoveBuffByID(138015 + level);
                owner.behavior.mBuffMgr.RemoveBuffByID(138070 + level);
            }
        }

        // Same signature check as Messenger.AddListener, without a generic MethodSpec.
        private static void BindFirst(string key, Delegate handler, bool enable)
        {
            Delegate handlers;
            if (Messenger.eventTable.TryGetValue(key, out handlers))
            {
                Messenger.eventTable[key] = Delegate.Remove(handlers, handler);
                Messenger.OnListenerRemoved(key);
            }
            if (!enable) return;
            Messenger.OnListenerAdding(key, handler);
            Messenger.eventTable[key] = Delegate.Combine(handler, Messenger.eventTable[key]);
        }

        // FriendHeroIconContainer only lists teammates. The four portraits are 95 units
        // from the centre with a 55-unit hit radius. The inner disc belongs to self.
        private static void OnRebornRelease(int id, SkillHandlerArg arg)
        {
            if (id < 1460300 || id > 1460302 || arg.extraArg == 1 || WemobaLanSession.IsOfficialRankedMatch()) return;
            Delegate[] handlers = Messenger.eventTable["OnHeroMode_PressUp"].GetInvocationList();
            for (int i = 0; i < handlers.Length; ++i)
            {
                HeroHeadIconMgr mgr = handlers[i].Target as HeroHeadIconMgr;
                if (mgr == null || !mgr.CheckSkill(id)) continue;
                if (mgr.mContainer.GetSelectHero() != null || mgr.GetTouchPos(arg).sqrMagnitude >= 40f * 40f) return;
                BattleActor self = BattleUitls.GetOwnerControlledActor();
                if (self == null || self.roleID != 46 || self.actorInfo.IsDead()) return;
                BattleInput input = V.M.CreateSkillInput(id, arg.isManual, LogicVector3.Zero(), LogicVector3.Zero());
                input.mExtFriendActor = self;
                BattleDriver.Instance.CurrentInputCollection.Append(input);
                BattleDriver.Instance.ControllerFramTick();
                return;
            }
        }

        internal static int PlumStrikeBase(int level)
        {
            // 185010 is the PvE template, 185011..14 are ranks 1..4.
            return 100 + 10 * (Math.Max(1, level) - 1);
        }

        private static bool TryCalcDeterministicFormulaHurtInner(DoHurtEffect effect, out long finalDmg)
        {
            finalDmg = 0L;
            if (effect == null || effect.damageCalculator == null ||
                effect.carrier == null || effect.carrier.mobaSkill == null ||
                effect.carrier.mobaSkill.skillData == null)
            {
                return false;
            }

            int sid = effect.carrier.mobaSkill.skillData.iSkillId;
            DamageCalculator dc = effect.damageCalculator;
            BattleActor attacker = effect.attacker.IsVaild() ? effect.attacker.battleActor : null;
            BattleActor target = effect.behit.IsVaild() ? effect.behit.battleActor : null;

            // BETT_QianYao_OVER swaps in 1850002..6 only after attack two.
            // Feed the original physical hit before armor and CriCoe, with one crit roll.
            if ((sid == 1850000 || sid == 1850001) && effect.phase == 0 && !effect.carrier.bIsBuff &&
                attacker != null && dc.input.dmgType == MobaSkillData.DamageType.Phy)
            {
                List<Buff> buffs = attacker.behavior.lstBuff;
                for (int i = 0; i < buffs.Count; ++i)
                {
                    Buff buff = buffs[i];
                    if (buff.buffId < 185010 || buff.buffId > 185014 || buff.bFinished || buff.IsInterrupt || buff.bIsStoped) continue;
                    dc.input.iDmgAddition = BoundedInt((long)dc.input.iDmgAddition + PlumStrikeBase(buff.buffId - 185010));
                    dc.input.AttackPercent_D4 = BoundedInt((long)dc.input.AttackPercent_D4 + 1000L);
                    break;
                }
                return false;
            }

            // P2 #41 凯文 大招 神圣斩杀 (1410301/1410302): Garen-style true damage execute (slightly lowered).
            // Lv1: 150 + 18% missing HP; Lv2: 260 + 25% missing HP (bypasses armor/MR).
            if ((sid == 1410301 || sid == 1410302) && target != null &&
                target.actorInfo != null && target.actorInfo.attrib != null)
            {
                long maxHp41 = target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                long curHp41 = target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_HP);
                long missing41 = (maxHp41 > curHp41) ? (maxHp41 - curHp41) : 0L;
                long base41 = (sid == 1410302) ? 260L : 150L;
                long pct41 = (sid == 1410302) ? 2500L : 1800L;
                long trueDmg41 = base41 + missing41 * pct41 / 10000L;
                dc.DoPVCDamageMultiplier(ref trueDmg41);
                finalDmg = trueDmg41;
                return true;
            }

            // P3 #97 叶晓晓 被动强化普攻 (1972002/1972003): add flat base damage (60 + 8*lv) for early jungle clear.
            if ((sid == 1972002 || sid == 1972003) && attacker != null && target != null &&
                attacker.actorInfo != null && attacker.actorInfo.attrib != null)
            {
                long baseHit97 = dc.CalcHitValue();
                if (baseHit97 < 0L) baseHit97 = 0L;
                int lv97 = (attacker.actorInfo.RoleData != null && attacker.actorInfo.RoleData.Level > 0)
                    ? (int)attacker.actorInfo.RoleData.Level : 1;
                long bonus97 = IsPhysicalImmune(dc) ? 0L : ((60L + lv97 * 8L) * dc.ArmorCoe() / 10000L);
                long total97 = baseHit97 + bonus97;
                dc.DoPVCDamageMultiplier(ref total97);
                finalDmg = total97;
                return true;
            }

            // P1 #98 小丑傀儡师 傀儡普攻 (1980002..1980006):
            // Original formula 'hit.dmg+att.Sp1*tar.EN_ATTR_HP/100' bypassed armor AND hit monsters/buildings!
            if (sid >= 1980002 && sid <= 1980006 && attacker != null && target != null &&
                attacker.actorInfo != null && attacker.actorInfo.attrib != null &&
                target.actorInfo != null && target.actorInfo.attrib != null)
            {
                long basePuppet = dc.CalcHitValue();
                if (basePuppet < 0L) basePuppet = 0L;
                if (IsNeutralMonsterOrBoss(target) || !target.IsBiology())
                {
                    dc.DoPVCDamageMultiplier(ref basePuppet);
                    finalDmg = basePuppet;
                    return true;
                }
                long pctRaw = 0L;
                if (!string.IsNullOrEmpty(effect.skillEffect.szFormula))
                {
                    MobaHitVars pVars = new MobaHitVars();
                    pVars.varHelper.SetVar("dmg", (int)basePuppet);
                    RPN pRpn = BattleDriver.Instance.rpnCache.GetRpn(effect.skillEffect.szFormula);
                    MobaVarHelper.ApplyRPNBaseVar(pRpn, attacker, target, effect.carrier, pVars);
                    long pVal = (pRpn != null) ? pRpn.Evaluate() : basePuppet;
                    if (pVal > basePuppet) pctRaw = pVal - basePuppet;
                }
                long pctDmg = IsPhysicalImmune(dc) ? 0L : (pctRaw * dc.ArmorCoe() / 10000L);
                long totalPuppet = basePuppet + pctDmg;
                dc.DoPVCDamageMultiplier(ref totalPuppet);
                finalDmg = totalPuppet;
                return true;
            }

            // P0 #96 戚歌 大招 奥义勾元术 (1960310..1960312):
            // Original formula hardcoded *100/(tar.EN_ATTR_ARMOR+100) (zero armor pierce!) with low base (25% AD + 75/125).
            if (sid >= 1960310 && sid <= 1960312 && attacker != null && target != null &&
                attacker.actorInfo != null && attacker.actorInfo.attrib != null)
            {
                if (IsPhysicalImmune(dc))
                {
                    finalDmg = 0L;
                    return true;
                }
                long atk = attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_ATK);
                long baseAdd = (sid == 1960312) ? 175L : 105L;
                long rawBase = atk * 35L / 100L + baseAdd;
                int qigeVar = (target.varHelper != null) ? target.varHelper.GetVar("qigevar1") : 0;
                long rampPct = 100L + (long)qigeVar * 4L / 1000L; // +20% per 0.5s in field
                if (rampPct < 100L) rampPct = 100L;
                long raw = rawBase * rampPct / 100L;
                long dmg = raw * dc.ArmorCoe() / 10000L;
                dc.DoPVCDamageMultiplier(ref dmg);
                finalDmg = dmg;
                return true;
            }

            long towerRate = 0L;
            int map = 0;
            if (sid == 6740000 || sid == 6170001 || sid == 6170002)
            {
                if (attacker == null || target == null || attacker.Team == null || target.Team == null ||
                    attacker.Team.m_TeamType == target.Team.m_TeamType) return false;

                map = LanHooks.ShouldUseAuthoritativeNav()
                    ? WemobaLanSession.CurrentMatchInit.MapId : BattleServerLogicCtrl.iMapID;
                int role = attacker.actorInfo.iRole;
                if (sid == 6740000)
                {
                    if (attacker.ActorType != 5 || target.ActorType != 0) return false;
                    towerRate = TowerRateD4(map, role);
                    if (towerRate == 0L) return false;
                }
                else
                {
                    if (map != 1913 || attacker.ActorType != 6 || (role != 2709 && role != 2710)) return false;
                    int slot = role-2709;
                    if (target.ActorType != 0)
                    {
                        crystalHits[slot] = new CrystalHits();
                        return false;
                    }

                    // Keep the original hit roll and zero-damage states. Shields
                    // and damage callbacks still run downstream in DoHurtEffect.
                    long original = dc.CalcHitValue();
                    if (original <= 0L || dc.input.isMiss || dc.input.isDodge || IsPhysicalImmune(dc))
                    {
                        crystalHits[slot] = new CrystalHits();
                        return true;
                    }
                    finalDmg = crystalHits[slot].Hit(target.ActorId, BuildingHitFrame(attacker),
                        target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_ARMOR));
                    dc.DoPVCDamageMultiplier(ref finalDmg);
                    return true;
                }
            }

            // W6 Plan B — Tech God (#57) Ult Turret auto-attack (6770101/6770102, empty szFormula) vs buildings:
            // BaseConfig(44) true dmg is already excluded (dmgType==Magic); apply Plan B 50% building multiplier.
            if ((sid == 6770101 || sid == 6770102) && target != null && !target.IsBiology())
            {
                long turretDmg = dc.CalcHitValue();
                if (turretDmg < 0L) turretDmg = 0L;
                finalDmg = turretDmg * 5000L / 10000L;
                return true;
            }

            if (string.IsNullOrEmpty(effect.skillEffect.szFormula))
            {
                return false;
            }

            // Equipment audit (v24-hf8) + W6 Plan B — Magic-damage item hidden skills:
            // 7160003 (魔能之剑), 7160004 (巫毒法杖), 7160008 (反伤甲), 7160011 (死神的折磨/烈阳圣冠灼烧)
            // hardcoded *100/(tar.EN_ATTR_MAGIC_DEF+100) bypassing magic pierce & magic immunity;
            // 7160020 (追猎者巨刃灼烧) & 7160022 (追猎者法刃咒刃) omitted MR entirely (dealt pure true damage to heroes!).
            bool isItemMagicFormula =
                sid == 7160003 || sid == 7160004 || sid == 7160008 ||
                sid == 7160011 || sid == 7160020 || sid == 7160022;
            if (isItemMagicFormula && attacker != null && target != null &&
                attacker.actorInfo != null && attacker.actorInfo.attrib != null &&
                target.actorInfo != null && target.actorInfo.attrib != null)
            {
                if (IsMagicImmune(dc))
                {
                    finalDmg = 0L;
                    return true;
                }
                long rawMagic = 0L;
                if (sid == 7160003) // 魔能之剑: 30% AP
                {
                    rawMagic = (long)attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAGIC) * 30L / 100L;
                }
                else if (sid == 7160004) // 巫毒法杖: 50 + 50% AP
                {
                    rawMagic = 50L + (long)attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAGIC) / 2L;
                }
                else if (sid == 7160011) // 死神的折磨 / 烈阳圣冠灼烧: 目标当前生命 3%
                {
                    rawMagic = (long)target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_HP) * 3L / 100L;
                }
                else if (sid == 7160008) // 反伤甲: 攻击者普攻伤害(含暴击)*20% + 自身护甲*30%
                {
                    long tarAtk = target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_ATK);
                    long criFlag = (target.dmgcri != 0) ? 1L : 0L;
                    long criDamRate = target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_CRI_DAM_RATE);
                    long reflectAtk = (tarAtk * 20L / 100L) * (10000L + criFlag * criDamRate + 10000L * criFlag) / 10000L;
                    long attArmor = attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_ARMOR);
                    rawMagic = reflectAtk + attArmor * 3L / 10L;
                }
                else if (sid == 7160020) // 追猎者巨刃灼烧: 25 + 英雄等级
                {
                    long lv = (attacker.actorInfo.RoleData != null && attacker.actorInfo.RoleData.Level > 0)
                        ? (long)attacker.actorInfo.RoleData.Level : 1L;
                    rawMagic = 25L + lv;
                }
                else // 7160022 追猎者法刃咒刃: 100% ATK + 30% AP (applies to heroes, monsters AND buildings)
                {
                    long atk = attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_ATK);
                    long ap = attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAGIC);
                    rawMagic = atk + ap * 3L / 10L;
                }
                if (rawMagic < 0L) rawMagic = 0L;
                long mDmg = rawMagic * CalcDeterministicMagicArmorCoe(dc) / 10000L;
                dc.DoPVCDamageMultiplier(ref mDmg);
                finalDmg = mDmg;
                return true;
            }

            bool isHero33Q = (sid >= 1330100 && sid <= 1330104);
            bool isHero33Poison = (sid == 1331001 || sid == 1331002);
            bool isHero35Passive = (sid == 1350000 || sid == 1350001) &&
                effect.skillEffect.szFormula.StartsWith("hit.dmg+");
            bool isHero44Passive = (sid == 1441000 || sid == 1441001);
            // Bug #32 (Problem A): Physical formula skills/items that hardcoded *100/(tar.EN_ATTR_ARMOR+100),
            // completely bypassing DamageCalculator.ArmorCoe() (causing 破甲战斧 35% ignore armor + 25 flat pierce
            // to have zero effect on 众神之力/雷霆闪电戟/恶鬼双刃斧/吕布/霜狼/巨石击/光刃斩).
            bool isPierceBypassPhyFormula =
                sid == 7160005 || sid == 7160009 || sid == 7160024 ||
                sid == 1671001 || sid == 1951001 ||
                (sid >= 1880200 && sid <= 1880204) ||
                sid == 1690601 || sid == 1690602;

            if (towerRate == 0L && !isHero33Q && !isHero33Poison && !isHero35Passive && !isHero44Passive && !isPierceBypassPhyFormula)
            {
                return false;
            }

            if (attacker == null || target == null || attacker.actorInfo == null || target.actorInfo == null)
            {
                return false;
            }

            if (isPierceBypassPhyFormula)
            {
                if (IsPhysicalImmune(dc))
                {
                    finalDmg = 0L;
                    return true;
                }
                long raw = 0L;
                if (sid == 7160005) // 众神之力: att.EN_ATTR_ATK
                {
                    raw = attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_ATK);
                }
                else if (sid == 7160009) // 雷霆闪电戟: tar.EN_ATTR_HP * 8 / 100
                {
                    raw = (long)target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_HP) * 8L / 100L;
                }
                else if (sid == 7160024) // 恶鬼双刃斧: att.EN_ATTR_ATK / 2
                {
                    raw = attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_ATK) / 2L;
                }
                else if (sid == 1671001 || sid == 1951001) // 方天画戟 / 困兽印记: tar.EN_ATTR_HP / 10
                {
                    raw = target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_HP) / 10L;
                }
                else if (sid >= 1880200 && sid <= 1880204) // 巨石击: baseAdd + att.EN_ATTR_HP * 8 / 100
                {
                    int lv = sid - 1880200;
                    long baseAdd = (lv == 0) ? 0L : (long)(50 + lv * 50); // Lv0..4: 0, 100, 150, 200, 250
                    raw = baseAdd + (long)attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_HP) * 8L / 100L;
                }
                else // 1690601 / 1690602 光刃斩
                {
                    long atk = attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_ATK);
                    long tarHp = target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_HP);
                    long tarMaxHp = target.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                    bool lv2 = (sid == 1690602);
                    if (tarMaxHp <= 0L || tarHp < tarMaxHp / 2L)
                    {
                        raw = (lv2 ? 420L : 240L) + atk * 135L / 100L;
                    }
                    else
                    {
                        long basePart = (lv2 ? 140L : 80L) + atk * 45L / 100L;
                        raw = basePart * (tarMaxHp + (tarMaxHp - tarHp) * 4L) / tarMaxHp;
                    }
                }
                if (raw < 0L) raw = 0L;
                long dmg = raw * dc.ArmorCoe() / 10000L;
                dc.DoPVCDamageMultiplier(ref dmg);
                finalDmg = dmg;
                return true;
            }

            // 1. #33 暗影舞者 1技能 窒息之刃 (1330100..1330104):
            //    Replace hardcoded 100/(armor+100) (zero pierce, div-by-zero at armor<=-100) with ArmorCoe().
            if (isHero33Q)
            {
                if (IsPhysicalImmune(dc))
                {
                    finalDmg = 0L;
                    return true;
                }
                long atk = attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_ATK);
                int hitnum = (effect.carrier.varHelper != null) ? effect.carrier.varHelper.GetVar("hitnum") : 0;
                long raw;
                if (sid == 1330100)
                {
                    long skillEff = attacker.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_SKILL_EFFECT);
                    long decay = 11L - (long)hitnum;
                    if (decay < 1L) decay = 1L;
                    raw = (atk * 87L / 100L + skillEff * 87L / 100L) * decay / 10L;
                }
                else
                {
                    long baseAdd = (long)((sid - 1330100) * 60 + 60); // Lv1..4: 120, 180, 240, 300
                    long decay = 10L - (long)hitnum;
                    if (decay < 1L) decay = 1L;
                    raw = (atk * 61L / 100L + baseAdd) * decay / 10L;
                }
                if (raw < 0L) raw = 0L;
                long dmg = raw * dc.ArmorCoe() / 10000L;
                dc.DoPVCDamageMultiplier(ref dmg);
                finalDmg = dmg;
                return true;
            }

            // Run standard base hit + RPN formula for towers, #33 Poison, #35 Tear, #44 Flame
            long baseHit = dc.CalcHitValue();
            MobaHitVars hitVars = new MobaHitVars();
            hitVars.varHelper.SetVar("dmg", (int)baseHit);
            RPN rpn = BattleDriver.Instance.rpnCache.GetRpn(effect.skillEffect.szFormula);
            MobaVarHelper.ApplyRPNBaseVar(rpn, attacker, target, effect.carrier, hitVars);
            long formulaVal = (rpn != null) ? rpn.Evaluate() : baseHit;

            // The stock 6740000 RPN above already includes att.Sp1.
            if (towerRate != 0L)
            {
                dc.DoPVCDamageMultiplier(ref formulaVal);
                finalDmg = formulaVal * towerRate / 10000L;
                Buff protection = attacker.actorInfo.behavior.GetBuff(20020020);
                if (protection != null && !protection.bFinished)
                    finalDmg = finalDmg * BackdoorRateD4(map, BuildingHitFrame(attacker)) / 10000L;
                return true;
            }

            // 2. #33 暗影舞者 被动 涂毒 (1331001, 1331002): physical damage must apply ArmorCoe & physical immunity.
            if (isHero33Poison)
            {
                if (IsPhysicalImmune(dc) || formulaVal <= 0L)
                {
                    finalDmg = 0L;
                    return true;
                }
                long dmg = formulaVal * dc.ArmorCoe() / 10000L;
                dc.DoPVCDamageMultiplier(ref dmg);
                finalDmg = dmg;
                return true;
            }

            // 3. #35 狂暴泰坦 普攻 撕裂附伤 (1350000, 1350001): extra bonus above baseHit must apply ArmorCoe + boss cap.
            if (isHero35Passive)
            {
                long extra = formulaVal - baseHit;
                long mitigatedExtra = 0L;
                if (extra > 0L && !IsPhysicalImmune(dc))
                {
                    if (IsNeutralMonsterOrBoss(target) && extra > 300L)
                    {
                        extra = 300L;
                    }
                    mitigatedExtra = extra * dc.ArmorCoe() / 10000L;
                }
                long dmg = baseHit + mitigatedExtra;
                if (dmg < 0L) dmg = 0L;
                dc.DoPVCDamageMultiplier(ref dmg);
                finalDmg = dmg;
                return true;
            }

            // 4. #44 邪火神 灼热火焰 (1441000, 1441001):
            //    Magic %HP formulas must respect Magic Immunity, pure-Int64 MagicArmorCoe (with magic pierce), and Boss cap.
            if (IsMagicImmune(dc) || formulaVal <= 0L)
            {
                finalDmg = 0L;
                return true;
            }
            long capped = formulaVal;
            if (IsNeutralMonsterOrBoss(target))
            {
                if (capped > 150L) capped = 150L;
            }
            long magicDmg = capped * CalcDeterministicMagicArmorCoe(dc) / 10000L;
            dc.DoPVCDamageMultiplier(ref magicDmg);
            finalDmg = magicDmg;
            return true;
        }

        public static void OnPostAddNewBuffOneShot(AddNewBuffOneShotLocal effect, ActorInfo target)
        {
            if (WemobaLanSession.IsOfficialRankedMatch() || effect == null || !LiveActor(target) ||
                effect.ownerBuff == null || effect.ownerBuff.buffId != 190200 || effect.ownerBuff.owner != target ||
                effect.effectDesc.iIntParam1 != 190201 || effect.ownerBuff.IsFinished() ||
                !target.behavior.lstBuff.Contains(effect.ownerBuff)) return;
            // Native casting trigger just applied the stun. Consume this seal before any follow-up cast.
            ActorInfo giver = effect.ownerBuff.giver;
            target.behavior.RemoveBuff(effect.ownerBuff, false, true);
            target.behavior.mBuffMgr.AddBuffDirectly(190202, giver, 1);
        }

        /// <summary>
        /// Audit #5 [P0-7]: Sample whether caster was ALREADY stunned/silenced before TriggerSkillCasting,
        /// so passive / delayed child sub-skills (e.g. #41 shield burst 1411001..1411004, #27 passive bomb)
        /// triggered while already under crowd-control are never falsely aborted.
        /// </summary>
        public static bool IsSkillCasterDisabledBeforeTrigger(MobaSkill skill)
        {
            if (skill == null || skill.owner == null || skill.owner.attrib == null)
            {
                return false;
            }
            ActorAttribute attr = skill.owner.attrib;
            return attr.GetState_Client((ActorStateType)5) || attr.GetState_Client((ActorStateType)4);
        }

        /// <summary>
        /// Legacy 2-arg overload kept for backwards binary/compile compatibility.
        /// </summary>
        public static bool ShouldAbortSkillAfterCastingTrigger(MobaSkill skill, SkillInfoCarrier carrier)
        {
            return ShouldAbortSkillAfterCastingTriggerV2(skill, carrier, false);
        }

        /// <summary>
        /// Batch H1 [P0 #90 吞神童子] + Audit #5 [P0-7]:
        /// Right after ActorBehavior::TriggerSkillCasting(...) inside MobaSkill::PlaySkill,
        /// abort ONLY when the caster was NOT disabled before TriggerSkillCasting and just became
        /// stunned (VERTIGO=5) or silenced (DISABLE_ALL_SKILL=4) reactively on cast start.
        /// </summary>
        private static void CancelGarenSpin(ActorInfo owner)
        {
            if (owner == null || owner.behavior == null) return;
            for (int bid = 141040; bid <= 141044; bid++)
            {
                Buff b = owner.behavior.GetBuff(bid);
                if (b != null && !b.bFinished) b.bFinished = true;
            }
            if (owner.behavior.containerArray == null) return;
            SkillContainer common = owner.behavior.containerArray.GetCommon();
            if (common == null || common.skillGroups == null) return;
            List<SkillGroup> groups = common.skillGroups;
            for (int i = 0; i < groups.Count; i++)
            {
                SkillGroup g = groups[i];
                if (g == null || g.currSkill == null || g.currSkill.skillData == null) continue;
                int gsid = g.currSkill.skillData.iSkillId;
                if (gsid >= 1410200 && gsid <= 1410204 && g.currSkill.IsPlaying())
                {
                    g.currSkill.StopSkill();
                }
            }
        }

        public static bool ShouldAbortSkillAfterCastingTriggerV2(MobaSkill skill, SkillInfoCarrier carrier, bool wasDisabledBefore)
        {
            if (wasDisabledBefore)
            {
                return false;
            }
            if (skill == null || skill.owner == null || skill.owner.attrib == null)
            {
                return false;
            }
            if (skill.skillData != null && skill.skillData.StatusChange != 0)
            {
                // Cleanse / unstoppable self-status-change skills are allowed through
                return false;
            }
            ActorAttribute attr = skill.owner.attrib;
            bool stunned = attr.GetState_Client((ActorStateType)5);
            bool disabledSkill = attr.GetState_Client((ActorStateType)4);
            if (!stunned && !disabledSkill)
            {
                return false;
            }
            if (carrier != null)
            {
                carrier.DeleteThis();
            }
            if (skill.owner.battleActor != null && skill.skillData != null)
            {
                skill.owner.battleActor.OnFinishQianYao(skill.skillData.iSkillId);
            }
            return true;
        }

        // Verified missing SkinBuffReplaceDesc XMLs in base APK's assets/Res/skillflow.bytes (7 distinct paths / 21 rows).
        // All other 928 SkinBuffReplaceDesc XMLs exist in skillflow.bytes and MUST NOT be probe-blacklisted during
        // ResPoolNodeMgr::CollectBuff (before skillflow.bytes TextAssets are loaded into ResourceMgr.m_cachedObjectDic)!
        private static bool IsKnownMissingSkinBuffXml(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string norm = path.Trim().Replace('\\', '/').ToLowerInvariant();
            return norm == "skillflow/hero/fengbao/h_fengbao_skilla03_buff01_pifu02" ||
                   norm == "skillflow/hero/fengbao/h_fengbao_skilla03_buff01_pifu03" ||
                   norm == "skillflow/buff/h_damolangren_skilla02_buff_pifu02" ||
                   norm == "skillflow/hero/sibada/h_sibada_skilla03_buff01_pifu01" ||
                   norm == "skillflow/hero/sibada/h_sibada_skilla03_buff01_pifu02" ||
                   norm == "skillflow/hero/lianjinhuanghou/h_lianjinhuanghou_skilla01_mfbuff_pifu02" ||
                   norm == "skillflow/hero/lianjinhuanghou/h_lianjinhuanghou_skilla01_mfbuff_pifu03";
        }

        /// <summary>
        /// Batch H1 + v9.2 Skin Buff Effect Restoration:
        /// - Immediately fall back to base BuffDesc.szAction for the 7 verified missing APK skin buff XMLs
        ///   (#39 风暴天使 10392/10393, #54 沙漠狼人 10542, #62 斯巴达 10621/10622, #74 炼金皇后 10742/10743).
        /// - NEVER call SkillFlowMgr.ParseTemplate() during ResPoolNodeMgr::CollectBuff (before skillflow.bytes is loaded
        ///   into ResourceMgr.m_cachedObjectDic) and NEVER permanently cache false — otherwise all 928 valid skin buff VFX
        ///   (e.g. Lucifer Ult H_luxifa_skilla03_buff_pifu01..04) get blacklisted and stripped!
        /// </summary>
        public static string ResolveValidSkinBuffActionPath(string replacedPath, string defaultPath)
        {
            if (string.IsNullOrEmpty(replacedPath) || replacedPath == defaultPath)
            {
                return replacedPath;
            }
            if (IsKnownMissingSkinBuffXml(replacedPath))
            {
                return defaultPath;
            }
            // Only probe SkillFlowMgr at active in-battle runtime after ResCollector has loaded skillflow.bytes.
            BattleDriver drv = BattleDriver.Instance;
            if (drv == null || drv.CurrentBattle == null || drv.CurrentBattle.AccuTime <= 0)
            {
                return replacedPath;
            }
            try
            {
                if (SkillFlowMgr.ParseTemplate(replacedPath) != null)
                {
                    return replacedPath;
                }
            }
            catch
            {
            }
            return defaultPath;
        }

        /// <summary>
        /// Batch H1 + H4: Deterministic in-memory MobaSkillData hotfixes applied once per skill
        /// at the end of MobaSkillData::LoadPhaseFinishCheck().
        /// </summary>
        public static void ApplySkillDataHotfixes(MobaSkillData data)
        {
            if (data == null || data.skillPhase == null)
            {
                return;
            }
            int sid = data.iSkillId;

            if (sid == 1720104)
            {
                MobaSkillData.SkillEffect hit = data.skillPhase[0].skillEffects[0];
                const string broken = "/(tar.EN_ATTR_MAGIC_DEF+100>600)";
                if (!string.IsNullOrEmpty(hit.szFormula) && hit.szFormula.IndexOf(broken, StringComparison.Ordinal) >= 0)
                {
                    WemobaBalanceTables.EditSkill(data);
                    hit = data.skillPhase[0].skillEffects[0];
                    hit.szFormula = hit.szFormula.Replace(broken, "/(tar.EN_ATTR_MAGIC_DEF+100)>600)");
                    data.skillPhase[0].skillEffects[0] = hit;
                }
                return;
            }

            if (sid == StasisId)
            {
                WemobaBalanceTables.EditSkill(data);
                data.directCast = true;
                return;
            }
            // 传染 starts its projectile flow before a cancellable wind-up finishes.
            if (sid >= 1940200 && sid <= 1940204)
            {
                WemobaBalanceTables.EditSkill(data);
                data.mCoolDownType = CoolDownType.CDT_PUSH;
                return;
            }

            // These table edits are staged for both load orders. SkillsReady/SyncMode
            // swaps the untouched native rows into official ranked matches.
            if (sid == 1900105 || (sid >= 1900300 && sid <= 1900302))
            {
                WemobaBalanceTables.EditSkill(data);
                bool basic = sid == 1900105;
                int index = basic ? 1 : 0; // The empowered attack applies 190001 first.
                MobaSkillData.SkillEffect hit = data.skillPhase[0].skillEffects[index];
                if (hit.effectType != SkillEffectType.SET_HURT)
                    throw new InvalidOperationException("Unexpected flower damage phase for " + sid);
                data.damageType = basic ? MobaSkillData.DamageType.Magic : MobaSkillData.DamageType.Phy;
                hit.bDmgType = (byte)data.damageType;
                hit.iPhyCoe = basic ? 17000 : 8000;
                hit.iMagicCoe = hit.skillEffectCoe = 0;
                if (!basic)
                {
                    hit.param[1] = sid == 1900302 ? 350 : 200;
                    data.iCoolDown = 150000;
                    data.fCoolDown = 15f;
                }
                data.skillPhase[0].skillEffects[index] = hit;
                return;
            }
            if (sid == 1902000 || sid == 1902001)
            {
                WemobaBalanceTables.EditSkill(data);
                data.description = FlowerTip;
                return;
            }
            // 1. #40 功夫之神 (阿宝) 大招 天罡地裂 (1400300..1400302):
            // 2nd & 3rd palms had 72%+84% AD (PVE 99%+115.5% AD) mis-entered in iMagicCoe instead of iPhyCoe!
            if (sid >= 1400300 && sid <= 1400302)
            {
                WemobaBalanceTables.EditSkill(data);
                data.damageType = MobaSkillData.DamageType.Phy;
                for (int p = 0; p < data.skillPhase.Count; p++)
                {
                    List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                    if (effs == null) continue;
                    for (int e = 0; e < effs.Count; e++)
                    {
                        MobaSkillData.SkillEffect ef = effs[e];
                        if (ef.effectType == SkillEffectType.SET_HURT && ef.bDmgType == 0 && ef.iPhyCoe == 0 && ef.iMagicCoe > 0)
                        {
                            ef.iPhyCoe = ef.iMagicCoe;
                            ef.iMagicCoe = 0;
                            effs[e] = ef;
                        }
                    }
                }
                return;
            }
            if (sid >= 1400100 && sid <= 1400104)
            {
                WemobaBalanceTables.EditSkill(data);
                data.damageType = MobaSkillData.DamageType.Phy;
                return;
            }

            // 2. #98 小丑傀儡师 大招 傀儡冲撞 (1980300..1980302):
            // Pure AP mage ult had SET_HURT.bDmgType=0 (Physical) instead of 1 (Magic).
            if (sid >= 1980300 && sid <= 1980302)
            {
                WemobaBalanceTables.EditSkill(data);
                data.damageType = MobaSkillData.DamageType.Magic;
                SetAllHurtDamageType(data, 1);
                return;
            }

            // 2b. #98 小丑傀儡师 傀儡回收/消失子技能 (1980500):
            // Uses H_Default_Skilla (no SNAttack/OnFinishQianYao) with iCapIndex=300 & CDT_NORMAL(0),
            // which locked CommCD for 45 frames (~2-3s), blocking normal attack (0) and Skill 1 (10)!
            // Setting CDT_PUSH ensures PlaySkill immediately invokes DoSkillConsume() -> mCommCD.ClearCD().
            if (sid == 1980500)
            {
                WemobaBalanceTables.EditSkill(data);
                data.mCoolDownType = CoolDownType.CDT_PUSH;
                return;
            }

            // P1 #98 小丑傀儡师 傀儡普攻 (1980002..1980006): lower AD scaling & 70% attack speed.
            if (sid >= 1980002 && sid <= 1980006)
            {
                WemobaBalanceTables.EditSkill(data);
                // Role 7300 has the same native 100% AD as 7302.
                int[] newPhy = new int[] { 7000, 4000, 7000, 10000, 13000 };
                data.iCoolDown = 10714;
                data.fCoolDown = 10714 / 10000f;
                if (data.skillPhase.Count > 0 && data.skillPhase[0].skillEffects != null && data.skillPhase[0].skillEffects.Count > 0)
                {
                    MobaSkillData.SkillEffect ef = data.skillPhase[0].skillEffects[0];
                    ef.iPhyCoe = newPhy[sid - 1980002];
                    data.skillPhase[0].skillEffects[0] = ef;
                }
                return;
            }

            // #56: retain native range, effects and PvE cooldown (1560300).
            if (sid == 1560301 || sid == 1560302)
            {
                WemobaBalanceTables.EditSkill(data);
                data.iCoolDown = 550000;
                data.fCoolDown = 55.0f;
                return;
            }

            // P2 #66 光速小子 S1: boost AD scaling 106% -> 148%.
            if (sid >= 1660100 && sid <= 1660104)
            {
                WemobaBalanceTables.EditSkill(data);
                if (data.skillPhase.Count > 0 && data.skillPhase[0].skillEffects != null && data.skillPhase[0].skillEffects.Count > 0)
                {
                    MobaSkillData.SkillEffect ef = data.skillPhase[0].skillEffects[0];
                    if ((int)ef.effectType == 15)
                    {
                        ef.iPhyCoe = 14800;
                        data.skillPhase[0].skillEffects[0] = ef;
                    }
                }
                return;
            }

            // P2 #57 科技之神 S2 range 6.0m -> 9.0m (150%), R cooldown 80s -> Lv1 50s / Lv2 40s.
            if (sid >= 1570200 && sid <= 1570204)
            {
                WemobaBalanceTables.EditSkill(data);
                data.iDist = 90000;
                data.fDist = 9.0f;
                return;
            }
            if (sid == 1570301 || sid == 1570302)
            {
                WemobaBalanceTables.EditSkill(data);
                int cd = (sid == 1570302) ? 400000 : 500000;
                data.iCoolDown = cd;
                data.fCoolDown = cd / 10000f;
                return;
            }

            // EditSkill snapshots the original before publication, including ranked-first loads.
            if (sid >= 1671100 && sid <= 1671104)
            {
                // ActorPosMark and CrossingRangeD4 both use iDist. The 30m/s dash
                // already sweeps for 4000 D4 (12m). Keep its 4m collision box.
                WemobaBalanceTables.EditSkill(data);
                data.iDist = 120000;
                data.fDist = 12;
                return;
            }
            if (sid >= 1850300 && sid <= 1850302)
            {
                // RangeHit #6 inherits phase zero. Replace the 180-degree sector
                // with the full 6m disk and use the same radius for the indicator.
                WemobaBalanceTables.EditSkill(data);
                MobaSkillData.SkillPhase sweep = data.skillPhase[0];
                sweep.rangeType = MobaSkillData.RangeType.Circle;
                sweep.rangeParam[0] = 0;
                data.skillPhase[0] = sweep;
                data.iDist = sweep.iRange;
                data.fDist = sweep.fRange;
                return;
            }

            // P2 #67 吕布 S2 cooldown 12s -> 10s (shield bases doubled in WemobaDataOverlay).
            if (sid >= 1670200 && sid <= 1670204)
            {
                WemobaBalanceTables.EditSkill(data);
                data.iCoolDown = 100000;
                data.fCoolDown = 10.0f;
                return;
            }

            // Stage both modes before SkillsReady publishes the selected rows.
            {
                if ((sid >= 1270100 && sid <= 1270104) || (sid >= 1270200 && sid <= 1270204))
                {
                    WemobaBalanceTables.EditSkill(data);
                    data.iDist = 110000;
                    data.fDist = 11f;
                    if (sid <= 1270104)
                    {
                        data.iCoolDown = 50000;
                        data.fCoolDown = 5f;
                    }
                    return;
                }
                if (sid >= 1270300 && sid <= 1270302)
                {
                    WemobaBalanceTables.EditSkill(data);
                    List<MobaSkillData.SkillEffect> effects = data.skillPhase[0].skillEffects;
                    MobaSkillData.SkillEffect umbrella = effects[0];
                    if (umbrella.effectType != SkillEffectType.SET_HURT)
                        throw new InvalidOperationException("Unexpected umbrella phase for " + sid);
                    data.damageType = MobaSkillData.DamageType.Magic;
                    umbrella.bDmgType = (byte)data.damageType;
                    umbrella.param[1] = sid == 1270302 ? 240 : 180;
                    umbrella.skillEffectCoe = 0;
                    umbrella.iMagicCoe = 1200;
                    umbrella.iPhyCoe = 2400;
                    effects[0] = umbrella;
                    return;
                }
                // HeroTimeMove uses Target, SpeedEffect follows its transform. Both
                // GetIndicatorAttackDist and CrossingRangeD4 read the live iDist.
                if (sid >= 1380200 && sid <= 1380204)
                {
                    WemobaBalanceTables.EditSkill(data);
                    data.iDist = 104500;
                    data.fDist = 10.45f;
                    AlignHeaderDamageTypeFromFirstHurt(data);
                    return;
                }
                if (sid >= 1380100 && sid <= 1380104)
                {
                    WemobaBalanceTables.EditSkill(data);
                    MobaSkillData.SkillEffect clone = data.skillPhase[0].skillEffects[0];
                    if ((int)clone.effectType != 25 || clone.param[0] != 7100 + sid - 1380100)
                        throw new InvalidOperationException("Unexpected clone phase for " + sid);
                    clone.param[1] = 25000;
                    clone.param[4] = 5000;
                    return;
                }
            }

            // Stage the blade rows even if the tables are first loaded in ranked.
            {
                bool passive = sid == 1972002 || sid == 1972003;
                bool dash = sid >= 1970100 && sid <= 1970104;
                bool pull = sid >= 1970200 && sid <= 1970204;
                if (passive || dash || pull || (sid >= 1970301 && sid <= 1970302))
                {
                    WemobaBalanceTables.EditSkill(data);
                    MobaSkillData.SkillEffect hit = data.skillPhase[0].skillEffects[0];
                    if (hit.effectType != SkillEffectType.SET_HURT) throw new InvalidOperationException("Unexpected damage phase for " + sid);
                    if (pull)
                    {
                        data.iDist = data.enemyInRange = 50000;
                        data.fDist = 5f;
                        for (int p = 0; p < data.skillPhase.Count; ++p)
                        {
                            MobaSkillData.SkillPhase phase = data.skillPhase[p];
                            phase.iRange = 50000;
                            phase.fRange = 5f;
                            data.skillPhase[p] = phase;
                        }
                    }
                    if (dash)
                    {
                        MobaSkillData.SkillPhase phase = data.skillPhase[0];
                        phase.iHitTargetMax = Math.Max(4, phase.iHitTargetMax);
                        data.skillPhase[0] = phase;
                    }
                    if (passive)
                    {
                        data.iDist = 70000;
                        data.fDist = 7.0f;
                        hit.iPhyCoe = 12000;
                    }
                    else if (sid % 10 != 0)
                    {
                        int rankIndex = sid % 10 - 1;
                        hit.param[1] = dash ? 80 + 40 * rankIndex : pull ? 60 + 35 * rankIndex : 105 + 70 * rankIndex;
                        hit.iPhyCoe = dash ? 4800 : pull ? 3500 : 4200;
                    }
                    data.skillPhase[0].skillEffects[0] = hit;
                    if (!dash && !passive) AlignHeaderDamageTypeFromFirstHurt(data);
                    return;
                }
            }

            // #96: filter only the PvP pull phase, before AddBuff and the OnEnter stun.
            // PvE 1960200 uses the same source phase 196200, but has its own decoded effects.
            if (sid >= 1960201 && sid <= 1960204)
            {
                WemobaBalanceTables.EditSkill(data);
                List<MobaSkillData.SkillEffect> effects = data.skillPhase[1].skillEffects;
                MobaSkillData.SkillEffect pull = effects[0];
                if (pull.param[0] != 196202) throw new InvalidOperationException("Unexpected pull phase for " + sid);
                pull.szCondition = "if(tar.objtype==2){0;}else{if(tar.objtype==8){0;}else{if(tar.objtype==11){0;}else{1;}}}";
                if (!new RPN().Parse(pull.szCondition)) throw new InvalidOperationException("Invalid pull filter");
                effects[0] = pull;
                return;
            }

            // #46: active ally/self revive mark (5.0s window).
            if (sid >= 1460300 && sid <= 1460302)
            {
                WemobaBalanceTables.EditSkill(data);
                data.skillType = MobaSkillData.SkillType.Normal;
                // The instant HurtNode has no wind-up completion to start CDT_NORMAL.
                data.mCoolDownType = CoolDownType.CDT_PUSH;
                data.tartgetSubType = MobaSkillData.TargetSubType.Hero;
                data.targetType = MobaSkillData.TargetType.Friend; // STT_BY_FRIEND (4), like 1840101
                data.display = "skillflow/skilla/h_default_skilla"; // HurtNode uses Target
                data.description = "轻点标记自身，拖至头像标记友方英雄。5秒内死亡时原地复活并减速周围敌人。自身死亡时若大招未处于冷却且蓝量充足，自动消耗法力并进入冷却复活自身。";
                data.iDist = 75000;
                data.fDist = 7.5f;
                MobaSkillData.SkillPhase mark = data.skillPhase[0];
                mark.effectObjectType = MobaSkillData.EffectObjectType.Friend; // SAT_FRIEND (2)
                mark.iRange = data.iDist;
                mark.fRange = data.fDist;
                // RebornEffect already casts 1461002 on BeginReborn. Drop the second cast from 14605x.
                if (mark.effectNum != 2 || mark.skillEffects[0].param[0] != 146040 + sid - 1460300 ||
                    mark.skillEffects[1].param[0] != 146050 + sid - 1460300)
                    throw new InvalidOperationException("Unexpected rebirth phase for " + sid);
                mark.skillEffects.RemoveAt(1);
                mark.effectNum = 1;
                data.skillPhase[0] = mark;
                return;
            }

            // P2 #23 玉面剑魔: S1 74%->92% AD, S2 clone 25%->45% atk / 600%->300% dmg taken, R 55%->72% AD.
            if (sid >= 1230100 && sid <= 1230104)
            {
                WemobaBalanceTables.EditSkill(data);
                for (int p = 0; p < data.skillPhase.Count; p++)
                {
                    List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                    if (effs == null) continue;
                    for (int e = 0; e < effs.Count; e++)
                    {
                        MobaSkillData.SkillEffect ef = effs[e];
                        if ((int)ef.effectType == 15 && ef.iPhyCoe == 7400)
                        {
                            ef.iPhyCoe = 9200;
                            effs[e] = ef;
                        }
                    }
                }
                return;
            }
            if (sid >= 1230200 && sid <= 1230204)
            {
                WemobaBalanceTables.EditSkill(data);
                if (data.skillPhase.Count > 0 && data.skillPhase[0].skillEffects != null && data.skillPhase[0].skillEffects.Count > 0)
                {
                    MobaSkillData.SkillEffect ef = data.skillPhase[0].skillEffects[0];
                    if ((int)ef.effectType == 25 && ef.param != null && ef.param.Length >= 5)
                    {
                        ef.param[3] = 4500;
                        ef.param[4] = 30000;
                        data.skillPhase[0].skillEffects[0] = ef;
                    }
                }
                return;
            }
            if (sid >= 1230300 && sid <= 1230302)
            {
                WemobaBalanceTables.EditSkill(data);
                for (int p = 0; p < data.skillPhase.Count; p++)
                {
                    List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                    if (effs == null) continue;
                    for (int e = 0; e < effs.Count; e++)
                    {
                        MobaSkillData.SkillEffect ef = effs[e];
                        if ((int)ef.effectType == 15 && ef.iPhyCoe == 5500)
                        {
                            ef.iPhyCoe = 7200;
                            effs[e] = ef;
                        }
                    }
                }
                return;
            }

            // The old passive no longer grants a variant attack. Disable both
            // its direct and splash phases even if a variant was already queued.
            if (sid == 1273000 || sid == 1273001)
            {
                WemobaBalanceTables.EditSkill(data);
                for (int i = 0; i < data.skillPhase.Count; ++i)
                {
                    MobaSkillData.SkillPhase phase = data.skillPhase[i];
                    phase.effectNum = 0;
                    data.skillPhase[i] = phase;
                }
                return;
            }

            // 4. #48 双子座星皇 光耀 (1480200..204) & 黑雾 (1481200..204):
            // PVE Lv0 光耀 (1480200) had iMagicCoe=9000/iPhyCoe=0 whereas PVP Lv1..4 & 黑雾 use iPhyCoe.
            if (sid >= 1480200 && sid <= 1480204)
            {
                WemobaBalanceTables.EditSkill(data);
                data.damageType = MobaSkillData.DamageType.Phy;
                if (sid == 1480200)
                {
                    for (int p = 0; p < data.skillPhase.Count; p++)
                    {
                        List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                        if (effs == null) continue;
                        for (int e = 0; e < effs.Count; e++)
                        {
                            MobaSkillData.SkillEffect ef = effs[e];
                            if (ef.effectType == SkillEffectType.SET_HURT && ef.bDmgType == 0 && ef.iPhyCoe == 0 && ef.iMagicCoe > 0)
                            {
                                ef.iPhyCoe = ef.iMagicCoe;
                                ef.iMagicCoe = 0;
                                effs[e] = ef;
                            }
                        }
                    }
                }
                return;
            }
            if (sid >= 1481200 && sid <= 1481204)
            {
                WemobaBalanceTables.EditSkill(data);
                data.damageType = MobaSkillData.DamageType.Phy;
                return;
            }

            // 5. #28 精灵女神 2技能 (1280100..104), #90 吞神童子 印生花 (1900200..204),
            //    #91 野性之力 烈风旋杀 (1910200..204),
            //    #62 斯巴达之王 勇士之矛 (1620100..104) & 无畏冲锋 (1620200..204),
            //    #41 圣战神 旋风斩 (1411010..14):
            // Align physical header label & disable unintended random 200%+ physical skill crits (iCriCoe: 0 -> 1).
            if ((sid >= 1280100 && sid <= 1280104) ||
                (sid >= 1900200 && sid <= 1900204) ||
                (sid >= 1910200 && sid <= 1910204) ||
                (sid >= 1620100 && sid <= 1620104) ||
                (sid >= 1620200 && sid <= 1620204) ||
                (sid >= 1411010 && sid <= 1411014))
            {
                WemobaBalanceTables.EditSkill(data);
                data.damageType = MobaSkillData.DamageType.Phy;
                DisableUnintendedPhysicalSkillCrit(data);
                if (sid >= 1900200 && sid <= 1900204)
                {
                    data.iCoolDown = sid == 1900200 ? 100000 : 120000;
                    data.fCoolDown = sid == 1900200 ? 10f : 12f;
                }
                if (sid >= 1620100 && sid <= 1620104)
                {
                    // The cast circle reads iDist, the fan and both hits read iRange.
                    data.iDist = data.skillPhase[0].iRange;
                    data.fDist = data.skillPhase[0].fRange;
                }
                return;
            }

            // P2 #41 凯文 R (1410300..1410302): Garen-style true damage execute header.
            if (sid >= 1410300 && sid <= 1410302)
            {
                WemobaBalanceTables.EditSkill(data);
                data.damageType = MobaSkillData.DamageType.Real;
                SetAllHurtDamageType(data, (byte)MobaSkillData.DamageType.Real);
                return;
            }

            // 6. #41 圣战神 (凯文) 圣盾打击伤害子技能 (1411001..1411004):
            // All 4 levels were stuck at base damage 10 + 50% AD; restore smooth Lv1..Lv4 base scaling (40/80/120/160).
            if (sid >= 1411001 && sid <= 1411004)
            {
                WemobaBalanceTables.EditSkill(data);
                data.damageType = MobaSkillData.DamageType.Phy;
                int lv = sid - 1411000; // 1..4
                int targetBaseDmg = lv * 40;
                for (int p = 0; p < data.skillPhase.Count; p++)
                {
                    List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                    if (effs == null) continue;
                    for (int e = 0; e < effs.Count; e++)
                    {
                        MobaSkillData.SkillEffect ef = effs[e];
                        if (ef.effectType == SkillEffectType.SET_HURT && ef.param != null && ef.param.Length > 1 && ef.param[1] == 10)
                        {
                            ef.param[1] = targetBaseDmg;
                            effs[e] = ef;
                        }
                    }
                }
                return;
            }

            // 7. #76 精武掌门 音波拳 Lv4 (1760204): iUseMode=3 -> 1 (PVP) matching Lv1..Lv3.
            if (sid == 1760204 && data.iUseMode == 3u)
            {
                WemobaBalanceTables.EditSkill(data);
                data.iUseMode = 1u;
                return;
            }

            // 8. Batch H4 Death-Recap Header DamageType Alignment (zero combat math change):
            // Aligns header DamageType with actual SET_HURT.bDmgType for all Batch 1..4 mismatched skills.
            if (sid == 1450000 || sid == 1450001 ||
                (sid >= 1460200 && sid <= 1460204) ||
                (sid >= 1520300 && sid <= 1520302) ||
                (sid >= 1540200 && sid <= 1540204) ||
                (sid >= 1581010 && sid <= 1581014) ||
                (sid >= 1590200 && sid <= 1590204) ||
                (sid >= 1601020 && sid <= 1601022) ||
                (sid >= 1630300 && sid <= 1630302) ||
                (sid >= 1631100 && sid <= 1631104) ||
                (sid >= 1680100 && sid <= 1680104) ||
                // Remaining Batch 1 / Batch 3 / Batch 4 header mismatches:
                (sid >= 1301000 && sid <= 1301004) ||
                sid == 1331001 || sid == 1331002 ||
                sid == 1340300 || (sid >= 1340500 && sid <= 1340504) ||
                (sid >= 1350100 && sid <= 1350104) || (sid >= 1350200 && sid <= 1350204) ||
                (sid >= 1381020 && sid <= 1381022) || (sid >= 1381100 && sid <= 1381104) ||
                sid == 1711010 || sid == 1711011 ||
                sid == 1750000 || sid == 1750001 ||
                sid == 1800000 || sid == 1800001 || sid == 1802002 || sid == 1802003 ||
                sid == 1910300 || (sid >= 1911300 && sid <= 1911302) ||
                (sid >= 1950300 && sid <= 1950302) ||
                sid == 1970300)
            {
                WemobaBalanceTables.EditSkill(data);
                AlignHeaderDamageTypeFromFirstHurt(data);
            }
        }

        private static void SetAllHurtDamageType(MobaSkillData data, byte newDmgType)
        {
            for (int p = 0; p < data.skillPhase.Count; p++)
            {
                List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                if (effs == null) continue;
                for (int e = 0; e < effs.Count; e++)
                {
                    MobaSkillData.SkillEffect ef = effs[e];
                    if (ef.effectType == SkillEffectType.SET_HURT)
                    {
                        ef.bDmgType = newDmgType;
                        effs[e] = ef;
                    }
                }
            }
        }

        private static void DisableUnintendedPhysicalSkillCrit(MobaSkillData data)
        {
            for (int p = 0; p < data.skillPhase.Count; p++)
            {
                List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                if (effs == null) continue;
                for (int e = 0; e < effs.Count; e++)
                {
                    MobaSkillData.SkillEffect ef = effs[e];
                    if (ef.effectType == SkillEffectType.SET_HURT && ef.bDmgType == 0 && ef.iCriCoe == 0)
                    {
                        ef.iCriCoe = 1;
                        effs[e] = ef;
                    }
                }
            }
        }

        private static void AlignHeaderDamageTypeFromFirstHurt(MobaSkillData data)
        {
            for (int p = 0; p < data.skillPhase.Count; p++)
            {
                List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                if (effs == null) continue;
                for (int e = 0; e < effs.Count; e++)
                {
                    MobaSkillData.SkillEffect ef = effs[e];
                    if (ef.effectType == SkillEffectType.SET_HURT)
                    {
                        if (ef.bDmgType == 0)
                        {
                            data.damageType = MobaSkillData.DamageType.Phy;
                        }
                        else if (ef.bDmgType == 1)
                        {
                            data.damageType = MobaSkillData.DamageType.Magic;
                        }
                        else if (ef.bDmgType == 2)
                        {
                            data.damageType = MobaSkillData.DamageType.Real;
                        }
                        return;
                    }
                }
            }
        }

        internal const string FlowerTip = "每4次普通攻击给目标添加1层印记，持续8秒，最多叠加4层。";

        private static System.Reflection.FieldInfo _doomHandlers;
        private static Delegate _doomBreak;
        private static System.Reflection.FieldInfo _clonerMaxTick;
        private static System.Reflection.FieldInfo _clonerNowTick;

        // MySpellLS raises this before stopping the flow. Keep PUSH and its
        // single MP charge: unlike #44, all three waves start from onStart.
        private static void OnDoomBreak(ActorInfo sender, ActorEventArgs args)
        {
            MobaSkill skill = args.mobaSkill;
            int id = skill.skillData.iSkillId;
            if (id < 1750300 || id > 1750302 || skill.playingFlows.Count == 0) return;
            SkillFlowHandle cast = skill.playingFlows[skill.playingFlows.Count - 1];
            if (!cast.IsValid() || !cast.flow.IsPlaying() || cast.flow.actor != sender) return;
            // Delay 24 (5000) -> delay 51 (3000) -> first RangeHit 12.
            // Neither delay is running once the strike is released, even on a miss.
            List<SkillNode> nodes = cast.flow.runningNode;
            for (int i = 0; i < nodes.Count; ++i)
            {
                SkillNode node = nodes[i];
                if (node is DelayNode && (node.iId == 24 || node.iId == 51) &&
                    node.CurrState == NodeState.Running && !node.bIsEnd)
                {
                    skill.ClearCoolDown();
                    return;
                }
            }
        }

        // Bugfix #5A: Set mCommCD BEFORE ParseAndPlaySkillFlowByLowerName so QianYao==0 skills
        // (e.g. Clown #98 Skill2) clear mCommCD synchronously inside OnStart instead of getting locked for 3.0s.
        // Skip Clown #98 puppet despawn sub-skill (1980500, iCapIndex=300, H_Default_Skilla) so it never locks AA/Skill1.
        public static void OnBeforeParseAndPlaySkillFlow(MobaSkill skill)
        {
            if (skill == null || skill.owner == null || skill.owner.battleActor == null ||
                skill.owner.battleActor.mCommCD == null || skill.skillData == null)
            {
                return;
            }
            // The base patch relocated the only PlaySkill SetCD call to this hook.
            if (WemobaLanSession.IsOfficialRankedMatch())
            {
                skill.owner.battleActor.mCommCD.SetCD(skill.skillData.iCapIndex);
                return;
            }
            if (skill.skillData.iSkillId == 9000006 && skill.owner.behavior != null &&
                skill.owner.behavior.logicMovement != null)
            {
                // #69: Cleanse (9000006) only clears Category=2 buffs; Captain S1 knockup (SET_BEAT_UP)
                // enters BeatBackLS directly without a buff, so exit it explicitly on cast (non-ranked only).
                skill.owner.behavior.logicMovement.ExitBeatUp();
            }
            if (skill.skillData.iSkillId == 1980500)
            {
                return;
            }
            int id = skill.skillData.iSkillId;
            // 140034 is pure BET_ENDURE_EFFECT(1). Override only this instance's
            // duration, keeping it independent of the longer Cleanse buff.
            if (id >= 1850200 && id <= 1850204)
                skill.owner.behavior.Addbuff(140034, skill.owner, 1, false, 0, 5000, skill.owner);
            // P2 #41 凯文 R (1410300..1410302): cancel S2 spin immediately on cast (modern Garen feel).
            if (id >= 1410300 && id <= 1410302)
            {
                CancelGarenSpin(skill.owner);
            }
            // Give Shadow Raid its own BET_WUDI_EFFECT so return can end it independently.
            if (id >= 1970100 && id <= 1970104 && skill.owner.behavior != null)
            {
                MonkeySpeedHook.Install(skill.owner);
                skill.owner.behavior.mBuffMgr.AddBuffDirectly(197211, skill.owner, 1);
            }
            if (id >= 1970300 && id <= 1970302 && skill.owner.behavior != null)
            {
                skill.owner.behavior.AddBuffWithPos(123031, skill.owner, 1, UnityEngine.Vector3.zero, false, 0, 15000, skill.owner, null);
            }
            if (id >= 1380100 && id <= 1380104)
            {
                StartDecoy(skill.owner);
                // No attack node is present to release the manual cast lock.
                skill.owner.battleActor.OnFinishQianYao(id);
                return;
            }
            if (id >= 1270300 && id <= 1270302 && skill.owner.iRole == 27)
            {
                MonkeySpeedHook.Install(skill.owner);
                PassiveState state = StateFor(skill.owner.battleActor);
                state.RapidReady = skill.owner.battleActor.OwnerBattle.FrameCount;
                state.RapidEnd = state.RapidReady + 45L;
            }
            if (id == 1380000 || id == 1380001 || (id >= 1381000 && id <= 1381004))
                EndMonkeyStealth(skill.owner);
            // P3 #39 风暴天使: keep active clones alive (>= 6.0s left) when casting S2 heal or R pull.
            if (((id >= 1390200 && id <= 1390204) || (id >= 1390300 && id <= 1390302)) &&
                skill.owner.battleActor.Team != null && skill.owner.battleActor.Team.Members != null)
            {
                if (_clonerMaxTick == null)
                {
                    const System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                    _clonerMaxTick = typeof(BattleClonerActor).GetField("mMaxTick", bf);
                    _clonerNowTick = typeof(BattleClonerActor).GetField("mNowTick", bf);
                }
                if (_clonerMaxTick != null && _clonerNowTick != null)
                {
                    BattleActor ownerActor = skill.owner.battleActor;
                    List<BattleActor> members = ownerActor.Team.Members;
                    for (int i = 0; i < members.Count; i++)
                    {
                        BattleClonerActor cloner = members[i] as BattleClonerActor;
                        if (cloner == null || cloner.IsInvalid || !cloner.bParamInit || cloner.GetCaller() != ownerActor) continue;
                        int nowTick = (int)_clonerNowTick.GetValue(cloner);
                        int maxTick = (int)_clonerMaxTick.GetValue(cloner);
                        int minMaxTick = nowTick + 90; // >= 6.0s @ 15Hz
                        if (maxTick < minMaxTick) _clonerMaxTick.SetValue(cloner, minMaxTick);
                    }
                }
            }
            if (id >= 1750300 && id <= 1750302)
            {
                // Action<T1,T2> lives in the game's System.Core. Bind the
                // existing list's delegate type without importing that assembly.
                object evt = skill.owner.behavior.OnSkillBreak;
                if (_doomHandlers == null)
                {
                    _doomHandlers = evt.GetType().GetField("m_Handlers");
                    _doomBreak = Delegate.CreateDelegate(_doomHandlers.FieldType.GetGenericArguments()[0],
                        null, typeof(WemobaHeroFixes).GetMethod("OnDoomBreak",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
                }
                System.Collections.IList handlers = (System.Collections.IList)_doomHandlers.GetValue(evt);
                if (!handlers.Contains(_doomBreak)) handlers.Add(_doomBreak);
            }
            AlignGeminiCone(skill);
            skill.owner.battleActor.mCommCD.SetCD(skill.skillData.iCapIndex);
        }

        // Presentation only. A magic field can have zero HP throughout its lifetime.
        private static readonly List<MtlEffEntry> HiddenEffects = new List<MtlEffEntry>();
        private static readonly List<MtlEffEntry> CurrentEffects = new List<MtlEffEntry>();
        private struct HiddenRenderer
        {
            internal int Id;
            internal UnityEngine.Renderer Renderer;
            internal EffectPlayer Player;
            internal HideController View;
        }
        private static readonly List<HiddenRenderer> HiddenRenderers = new List<HiddenRenderer>();
        private static readonly Dictionary<EffectPlayer, HideController> PlayerViews = new Dictionary<EffectPlayer, HideController>();
        private static readonly Dictionary<MtlEffEntry, HideController> EffectViews = new Dictionary<MtlEffEntry, HideController>();
        private static readonly List<EffectPlayer> HiddenPlayers = new List<EffectPlayer>();
        private static readonly List<EffectPlayer> CurrentPlayers = new List<EffectPlayer>();
        private static readonly List<UnityEngine.Renderer> CurrentRenderers = new List<UnityEngine.Renderer>();

        private static float FieldAlpha(HideController view)
        {
            if (view.state == HiddinState.HalfHiddin) return .5f;
            return view.state == HiddinState.Displayed ? 1f : 0f;
        }

        private static void HideRenderer(UnityEngine.Renderer r, EffectPlayer player, HideController view)
        {
            if (r == null || r.gameObject.layer == 5 || r.gameObject.layer == 8) return;
            if (!CurrentRenderers.Contains(r)) CurrentRenderers.Add(r);
            if (!r.enabled) return;
            int id = r.GetInstanceID();
            for (int i = HiddenRenderers.Count - 1; i >= 0; --i)
                if (HiddenRenderers[i].Id == id) HiddenRenderers.RemoveAt(i);
            HiddenRenderers.Add(new HiddenRenderer { Id = id, Renderer = r, Player = player, View = view });
            r.enabled = false;
        }

        internal static void HideLateFieldPlayer(EffectPlayer player)
        {
            HideController view;
            if (player == null || player.renders == null || !PlayerViews.TryGetValue(player, out view)) return;
            for (int i = 0; i < player.renders.Length; ++i)
                HideRenderer(player.renders[i], player, view);
        }

        // Native SetEffectAlpha also toggles the entire renders array. Keep
        // material alpha independent from the enabled state of pooled children.
        private static void FieldPlayerAlpha(EffectPlayer player, float alpha)
        {
            UnityEngine.Renderer[] renders = player.renders;
            player.renders = null;
            try { player.SetEffectAlpha(alpha); }
            finally { player.renders = renders; }
        }

        private static void RestoreRenderer(int index)
        {
            HiddenRenderer entry = HiddenRenderers[index];
            UnityEngine.Renderer r = entry.Renderer;
            if (r != null && r.GetInstanceID() == entry.Id) r.enabled = true;
            HiddenRenderers.RemoveAt(index);
        }

        internal static void ReleaseFieldPlayer(EffectPlayer player)
        {
            if (HiddenPlayers.Count == 0 || !HiddenPlayers.Remove(player)) return;
            HideController view = PlayerViews[player];
            PlayerViews.Remove(player);
            if (player != null) FieldPlayerAlpha(player, FieldAlpha(view));
            for (int i = HiddenRenderers.Count - 1; i >= 0; --i)
                if (object.ReferenceEquals(HiddenRenderers[i].Player, player) &&
                    HiddenRenderers[i].View == view) RestoreRenderer(i);
        }

        private static void RestoreFieldViews()
        {
            // Native SetHide skips the alpha write when CloseHideEffect is active.
            // Release only forced zeroes, preserving native half-visible transitions.
            for (int i = HiddenEffects.Count - 1; i >= 0; --i)
            {
                MtlEffEntry effects = HiddenEffects[i];
                if (effects != null && CurrentEffects.Contains(effects)) continue;
                if (effects != null && effects.EffectPlayerAlpha == 0f) effects.EffectPlayerAlpha = FieldAlpha(EffectViews[effects]);
                EffectViews.Remove(effects);
                HiddenEffects.RemoveAt(i);
            }
            CurrentEffects.Clear();
            for (int i = HiddenPlayers.Count - 1; i >= 0; --i)
                if (!CurrentPlayers.Contains(HiddenPlayers[i])) ReleaseFieldPlayer(HiddenPlayers[i]);
            for (int i = HiddenRenderers.Count - 1; i >= 0; --i)
            {
                HiddenRenderer entry = HiddenRenderers[i];
                if (entry.Renderer != null && CurrentRenderers.Contains(entry.Renderer)) continue;
                RestoreRenderer(i);
            }
            CurrentPlayers.Clear();
            CurrentRenderers.Clear();
        }

        private static void HideField(MagicFieldActor field, BattleActor me)
        {
            HideController view = field.m_HideController;
            if (field.bMFIsFinished || view == null || field.Team == null || field.Team.m_TeamType == me.Team.m_TeamType ||
                view.GetHideStateWithOutGrassDelay(me) != HiddinState.Hiddin) return;
            ActorInfo info = field.actorInfo;
            if (view.state != HiddinState.Hiddin && info.behavior != null && info.behavior.actorMovement != null &&
                info.behavior.actorMovement.ActorEff != null)
            {
                view.state = HiddinState.Hiddin;
                view.FreshView();
            }
            MtlEffEntry effects = info.mtlEff;
            if (effects != null)
            {
                CurrentEffects.Add(effects);
                if (!HiddenEffects.Contains(effects)) HiddenEffects.Add(effects);
                EffectViews[effects] = view;
                effects.EffectPlayerAlpha = 0f;
                List<EffectPlayer> players = effects.effectPlayerList;
                for (int i = 0; players != null && i < players.Count; ++i)
                {
                    EffectPlayer player = players[i];
                    if (player == null) continue;
                    CurrentPlayers.Add(player);
                    if (!HiddenPlayers.Contains(player)) HiddenPlayers.Add(player);
                    PlayerViews[player] = view;
                    HideLateFieldPlayer(player);
                    FieldPlayerAlpha(player, 0f);
                }
            }
            if (info.sceneObj == null || !info.sceneObj.activeInHierarchy) return;
            HideFieldTree(info.sceneObj.transform, view);
        }

        // Pooled effects can be reparented between frames. Walk live nodes
        // without allocating a new Component[] or retaining detached children.
        private static void HideFieldTree(UnityEngine.Transform root, HideController view)
        {
            if (!root.gameObject.activeSelf) return;
            UnityEngine.Renderer renderer = root.GetComponent(typeof(UnityEngine.Renderer)) as UnityEngine.Renderer;
            if (renderer != null) HideRenderer(renderer, null, view);
            for (int i = 0; i < root.childCount; ++i) HideFieldTree(root.GetChild(i), view);
        }

        private static UnityEngine.Transform monkeyRing;
        private static UnityEngine.Vector3 normalRingScale, enhancedRingScale;

        private static void RestoreMonkeyRing()
        {
            // A different skill may already have rewritten the shared ring this frame.
            if (monkeyRing != null && monkeyRing.localScale == enhancedRingScale)
                monkeyRing.localScale = normalRingScale;
            monkeyRing = null;
        }

        private static bool HoldingMonkeySpin(SkillFingerGestureBaseUI[] inputs)
        {
            for (int i = 0; i < inputs.Length; ++i)
            {
                SkillFingerGestureBaseUI input = inputs[i];
                if (input != null && input.enabled && input.enable && input.GestureIndex >= 0 &&
                    input.SkillID >= 1380300 && input.SkillID <= 1380302 && input.gameObject.activeInHierarchy)
                    return true;
            }
            return false;
        }

        private static void SyncMonkeyRing(BattleActor me, bool ranked)
        {
            UnityEngine.GameObject ring = BattleIndicator.skillRadiusLightRing;
            if (ranked || me == null || me.IsInvalid || me.actorInfo == null || me.actorInfo.iRole != 38 ||
                me.actorInfo.IsCleanUP || me.actorInfo.IsDead() || ring == null || !ring.activeInHierarchy ||
                me.actorInfo.sceneObjTransform == null || ring.transform.parent != me.actorInfo.sceneObjTransform ||
                !(HoldingMonkeySpin(WemobaSkillCancelFix.GetCachedDragRecs()) ||
                  HoldingMonkeySpin(WemobaSkillCancelFix.GetCachedAids())))
            {
                RestoreMonkeyRing();
                return;
            }
            UnityEngine.Transform tr = ring.transform;
            if (monkeyRing != tr) RestoreMonkeyRing();
            IndicatorHelper helper = (IndicatorHelper)ring.GetComponent(typeof(IndicatorHelper));
            float radius = DecimalMath.IntD4ToFloatD3(50000);
            float enlarged = DecimalMath.IntD4ToFloatD3(57500);
            if (helper != null)
            {
                float scale = tr.parent.lossyScale.x;
                if (helper.length <= 0f || scale <= 0f) return;
                radius = radius / helper.length / scale;
                enlarged = enlarged / helper.length / scale;
            }
            // Normal attacks and other previews can take ownership during a multi-touch hold.
            if (!UnityEngine.Mathf.Approximately(tr.localScale.x, radius) &&
                (monkeyRing == null || tr.localScale != enhancedRingScale))
            {
                RestoreMonkeyRing();
                return;
            }
            monkeyRing = tr;
            normalRingScale = new UnityEngine.Vector3(radius, 1f, radius);
            enhancedRingScale = new UnityEngine.Vector3(enlarged, 1f, enlarged);
            tr.localScale = IsMonkeySpinEnhanced(me.actorInfo) ? enhancedRingScale : normalRingScale;
        }

        internal static void SyncHeroViews()
        {
            Battle battle = BattleUitls.CurrentBattle;
            BattleActor me = BattleUitls.GetOwnerControlledActor();
            bool ranked = WemobaLanSession.IsOfficialRankedMatch();
            SyncMonkeyRing(me, ranked);
            SyncPassiveViews(battle, me, ranked);
            bool marks = rebornViews && !ranked;
            bool flowers = !ranked && !WemobaLanSession.MatchEndReported;
            bool fields = flowers && WemobaLanSession.IsOnlineGame;
            if ((marks || flowers) && battle != null && battle.ActorManager != null && battle.ActorManager.Actors != null &&
                me != null && !me.IsInvalid && me.Team != null && me.m_HideController != null)
            {
                foreach (BattleActor actor in battle.ActorManager.Actors.Values)
                {
                    if (fields && actor is MagicFieldActor && !actor.IsInvalid && !actor.actorInfo.IsCleanUP)
                        HideField((MagicFieldActor)actor, me);
                    if (marks && actor is BattleHero && actor.hasRebornBuff > 0 && !actor.IsInvalid &&
                        !actor.actorInfo.IsCleanUP && !RebornCasting.Contains(actor.ActorId))
                        WemobaHeroViews.SyncMark(actor, me, false);
                    if (flowers && !actor.IsInvalid && actor.actorInfo != null && !actor.actorInfo.IsCleanUP)
                        WemobaHeroViews.SyncMark(actor, me, true);
                }
            }
            RestoreFieldViews();
            WemobaHeroViews.EndFrame();
        }

        // RefPath skin templates parse the parent XML directly. Retarget the resolved
        // nodes, keeping the caster as the source of the slow and of the hidden skills.
        private static void BindRebornTarget(ActorInfo giver, int id)
        {
            MobaSkillData data = ActorDataBase.GetSkill(id);
            SkillFlowTemplate template = SkillFlowMgr.ParseTemplateByLowerName(giver.GetReplaceSkillPath(id, data.display));
            for (int i = 0; i < template.mSkillNodes.Count; ++i)
            {
                SkillNode node = template.mSkillNodes[i];
                if (node is RangeHit) ((RangeHit)node).hitPoint = "Target";
                else if (node is Transparent) ((Transparent)node).player = "Target";
                else if (node is HideModel) ((HideModel)node).targetName = "Target";
                else if (node is PlayAnimation) ((PlayAnimation)node).mName = "Target";
                else if (node is EffectOnActorNode) ((EffectOnActorNode)node).graphicObjVirtualParent = "Target";
                else if (node is SoundNode) ((SoundNode)node).BindObject = "Target";
            }
        }

        internal static void ArmRebornMark(Buff mark)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            // OnEnter has registered Begin/Stand. Skip only the passive's per-frame owner
            // skill check. Buff.OnExit still releases both handlers and clears hasRebornBuff.
            RebornEffect effect = (RebornEffect)mark.lstEffects[0];
            effect.SetFinished();
            BattleActor target = mark.owner.battleActor;
            if (!(target is BattleHero) || mark.owner.IsDead() || target.Team != mark.giver.battleActor.Team)
            {
                mark.SetFinished();
                return;
            }
            for (int id = 146040; id <= 146042; ++id)
                if (id != mark.buffId) mark.owner.behavior.mBuffMgr.RemoveBuffByID(id);
            if (mark.owner != mark.giver)
            {
                BindRebornTarget(mark.giver, effect.effectDesc.iIntParam2);
                BindRebornTarget(mark.giver, effect.effectDesc.iIntParam4);
                BindRebornTarget(mark.giver, effect.effectDesc.iIntParam5);
            }
            target.hasRebornBuff = effect.effectDesc.iIntParam1;
        }

        internal static void UpdateRebornMark(ActorBehavior behavior, bool stoodUp)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            int actorId = behavior.actorInfo.battleActor.ActorId;
            if (stoodUp) RebornCasting.Remove(actorId);
            else if (!RebornCasting.Contains(actorId)) RebornCasting.Add(actorId);
            for (int id = 146040; id <= 146042; ++id)
            {
                Buff mark = behavior.GetBuff(id);
                if (mark == null) continue;
                // A lethal hit on frame 75 must keep the Stand callback alive through RebornLS.
                if (!stoodUp)
                {
                    mark.iRestFrames = int.MaxValue;
                    continue;
                }
                // Stand already restored HP/MP. Only the caster owns the model reveal flow.
                int reveal = mark.lstEffects[0].effectDesc.iIntParam5;
                if (behavior.containerArray.FindMobaSkillById(reveal) == null)
                    MobaSkill.JustPlayFlow(mark.giver, mark.owner, reveal, null, 0, 0uL, false);
                behavior.RemoveBuff(mark);
            }
        }

        // P0 #23 玉面剑魔 分身 (7000, BevTree 1010.xml): BattleClonerActor.Init only called EnableAI(true),
        // never EnableAutoAI(true). Enable auto-combat deterministically and mirror caller target when idle.
        public static void TickCloneMaintenance(Battle battle)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (battle == null) return;
            for (int i = Passives.Count - 1; i >= 0; --i)
            {
                PassiveState s = Passives[i];
                if (s.Actor.OwnerBattle != battle || s.Actor.ActorId != s.Id || s.Actor.actorInfo != s.Info ||
                    !LiveActor(s.Info) || s.Info.iRole != s.Role) ReleasePassive(i);
            }
            for (int i = MonkeyCasts.Count - 1; i >= 0; --i)
            {
                MonkeyCast cast = MonkeyCasts[i];
                if (cast.Owner.OwnerBattle == battle && cast.Owner.ActorId == cast.OwnerId &&
                    LiveActor(cast.Owner.actorInfo) && cast.Owner.actorInfo.iRole == 38) continue;
                ReleaseClone(cast);
                MonkeyCasts.RemoveAt(i);
            }
            TickCloneMaintenanceForTeam(battle.BlueTeam);
            TickCloneMaintenanceForTeam(battle.RedTeam);
        }

        private static void TickCloneMaintenanceForTeam(BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleHero hero = members[i] as BattleHero;
                if (hero != null && !hero.IsInvalid && hero.actorInfo != null &&
                    (hero.actorInfo.iRole == 38 || hero.actorInfo.iRole == 27))
                    TickPassive(hero);
                BattleClonerActor cloner = members[i] as BattleClonerActor;
                if (cloner == null || cloner.IsInvalid || cloner.actorInfo == null ||
                    cloner.actorInfo.iRole != 7000 || cloner.actorInfo.IsDead())
                {
                    continue;
                }
                cloner.EnableAutoAI(true);
                if (cloner.m_AISystem == null || cloner.m_AISystem.GetActorAIVisual() == null) continue;
                if (cloner.m_AISystem.GetActorAIVisual().GetTarget() != null) continue;
                BattleActor caller = cloner.GetCaller();
                if (caller != null && !caller.IsInvalid && caller.m_AISystem != null &&
                    caller.m_AISystem.GetActorAIVisual() != null)
                {
                    BattleActor target = caller.m_AISystem.GetActorAIVisual().GetTarget();
                    if (target != null && !target.IsInvalid && target.actorInfo != null &&
                        !target.actorInfo.IsDead() && target.Team != cloner.Team)
                    {
                        cloner.m_AISystem.GetActorAIVisual().LockTargetByTime(target, 1500);
                    }
                }
            }
        }

        // Bugfix #6A: Allow summoner skills (Ignite/Exhaust/Smite/Golden) and #41 Kevin ult during SelfCantCastNode (Garen Spin).
        public static bool ShouldAllowSelfCantCastSkill(MobaSkillData data)
        {
            if (data == null)
            {
                return false;
            }
            if (data.iSkillId >= 1410300 && data.iSkillId <= 1410302)
            {
                return true;
            }
            return CapIndexCheck.IsSummonerSkill(data.iCapIndex);
        }

        internal const int SmiteId = 9000009;

        // BattleInfo.SetDamageSpaceTime samples the local real-time clock. Report on render only.
        private static readonly List<BattleActor> SmiteReports = new List<BattleActor>(4);

        internal static void FlushSmiteReports()
        {
            if (SmiteReports.Count == 0) return;
            for (int i = 0; i < SmiteReports.Count; ++i)
            {
                BattleActor actor = SmiteReports[i];
                if (actor.OwnerBattle != null && actor.OwnerBattle == BattleUitls.CurrentBattle && BattleUitls.isPlayer(actor))
                    MAMI.CoreEntry.gameContext.battleInfo.SetDamageSpaceTime();
            }
            SmiteReports.Clear();
        }

        internal const int StasisId = 9000011;
        private static readonly System.Reflection.FieldInfo StateNode = typeof(ChangeActorStateBuff).GetField(
            "mNode", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

        // Buff.OnEnter has registered Vertigo, but BevActionSkill has not polled
        // IsBreakSkill yet. Keep the same input restrictions and native exit owner.
        internal static void PreserveStasisCast(Buff buff)
        {
            for (int i = 0; i < buff.lstEffects.Count; ++i)
            {
                ChangeActorStateBuff control = buff.lstEffects[i] as ChangeActorStateBuff;
                if (control == null || control.effectDesc.bType != (byte)BuffEffectType.BET_DIZZY) continue;
                Moba.Tomato.BaseNode old = (Moba.Tomato.BaseNode)StateNode.GetValue(control);
                if (old is Moba.Tomato.PullNode) continue;
                Moba.Tomato.PullNode guard = Moba.Tomato.PullNode.Create();
                guard.mType = old.mType;
                guard.SetBreakSkill(false);
                Moba.Tomato.TomatoContainer controls = buff.owner.battleActor.mTomatoMgr;
                controls.DelNode(old);
                StateNode.SetValue(control, guard);
                controls.AddNode(guard);
            }
        }

        internal static bool CanStasis(MobaSkill skill)
        {
            LogicState state = skill.owner.behavior.logicMovement.state;
            if (state == null || (!SmiteWindow(state.stateId) && state.stateId != ActorStateId.SkillStart)) return false;
            // ActorStateNode can block both attack and spell input during a channel.
            // These counters belong to the caster's own animation, not enemy CC.
            bool casting = state.stateId == ActorStateId.Spell || state.stateId == ActorStateId.SkillStart ||
                state.stateId == ActorStateId.RunAttack || state.stateId == ActorStateId.Attacking;
            return CanIndependentCast(skill, casting);
        }

        internal static bool SmiteWindow(MobaSkill skill)
        {
            if (skill.skillData.iSkillId != SmiteId) return false;
            LogicState state = skill.owner.behavior.logicMovement.state;
            return state != null && SmiteWindow(state.stateId);
        }

        private static bool SmiteWindow(ActorStateId state)
        {
            return state == ActorStateId.Standing || state == ActorStateId.Running ||
                state == ActorStateId.Attacking || state == ActorStateId.RunAttack || state == ActorStateId.Spell;
        }

        // Mirror PreClick / IsCanCastSkill except for IsNotCastingSkill. Recheck on the input frame.
        internal static bool CanSmite(MobaSkill skill)
        {
            return CanIndependentCast(skill, false);
        }

        // #35 uses two boolean self locks. Never clear them, even temporarily:
        // other skills and basic attacks must still see both locks.
        internal static bool CanHookFlash(MobaSkill flash, SkillFlow hook)
        {
            BattleActor actor = flash.owner.battleActor;
            string failure = string.Empty;
            if (BattleUitls.IsArenaMode() || actor.mSkillState.bInSkillMove || !actor.m_AISystem.IsEnableCmd() ||
                !CanIndependentCast(flash,true) || !actor.mTomatoMgr.CanCastSkill(ref failure) ||
                !actor.BuffCtrl.IsNotCastingSkill(true)) return false;
            if (actor.BuffCtrl.mSelfCtrl.CanNormalAttack() && actor.BuffCtrl.mSelfCtrl.CanCastSkill()) return true;
            if (actor.BuffCtrl.mSelfCtrl.CanNormalAttack() || actor.BuffCtrl.mSelfCtrl.CanCastSkill()) return false;
            // BeatBackBuffEffect.EnterCD is the only non-graph writer of
            // this pair. Its private CD state cannot be attributed to #35.
            List<Buff> buffs = actor.behavior.lstBuff;
            for (int i = 0; i < buffs.Count; ++i)
            {
                Buff buff = buffs[i];
                if (buff.bFinished || buff.bIsStoped || buff.IsInterrupt) continue;
                for (int j = 0; j < buff.lstEffects.Count; ++j)
                    if (buff.lstEffects[j] is BeatBackBuffEffect) return false;
            }
            bool own = false;
            List<SkillFlow> flows = BattleDriver.Instance.skillFlowMgr.playingFlow;
            for (int i = 0; i < flows.Count; ++i)
            {
                SkillFlow flow = flows[i];
                if (flow.state != SkillFlowState.Running) continue;
                for (int j = 0; j < flow.runningNode.Count; ++j)
                {
                    ActorStateNode block = flow.runningNode[j] as ActorStateNode;
                    if (block == null || block.bIsEnd || block.CurrState != NodeState.Running ||
                        !block.mActor.IsVaild() || block.mActor.battleActor != actor ||
                        (!block.bCanNotNormalAttack && !block.bCanNotSkill)) continue;
                    if (flow != hook || block.iId != 35 || !block.bCanNotNormalAttack || !block.bCanNotSkill ||
                        !block.bDefaultBlock || block.VarName != "IsCanMove" || block.mRefVar == null) return false;
                    own = true;
                }
            }
            return own;
        }

        private static bool CanIndependentCast(MobaSkill skill, bool allowSelfBlock)
        {
            BattleActor owner = skill.owner.battleActor;
            BattleActorBuffCtrlEffect ctrl = owner.BuffCtrl;
            string failure = string.Empty;
            return WemobaAiVisionAndDodge.IsActorAliveValid(owner) &&
                owner.mAutoCtrl != null && owner.mAutoCtrl.IsAICanUICmd() &&
                !IsSkillCasterDisabledBeforeTrigger(skill) && !skill.IsPassive() && !skill.IsPlaying() &&
                skill.iRestCoolDownFrames <= 0 && skill.mConsume.IsEnough() &&
                owner.OwnerBattle.GetBattleSkillPtSystem().IsSkillUnlock(owner.actorInfo, skill.skillData.iCapIndex / 10) &&
                !ctrl.IsInStory() && !ctrl.IsInDebuff() &&
                (allowSelfBlock || (ctrl.mSelfCtrl.CanNormalAttack() && ctrl.mSelfCtrl.CanCastSkill())) &&
                !owner.actorInfo.attrib.GetState(ActorStateType.EPSI_CAN_NOT_SPELL_ATTACK) &&
                !owner.mTomatoMgr.HasTomato(Moba.Tomato.TomatoDef.Silence) &&
                owner.mTomatoMgr.CanCastSkillEx(skill.skillData) &&
                (allowSelfBlock || owner.mTomatoMgr.CanCastSkill(ref failure));
        }

        private static long SmiteDistanceSq(LogicVector3 a, LogicVector3 b)
        {
            long x = (long)a.x - b.x, z = (long)a.z - b.z;
            return x * x + z * z;
        }

        private static bool SmiteTarget(MobaSkill skill, BattleActor target)
        {
            BattleActor owner = skill.owner.battleActor;
            // IsDogface includes bosses (type 3), unlike the generic picker which groups them with heroes.
            if (target == null || !target.IsDogface() ||
                !WemobaAiVisionAndDodge.CanTarget(owner, target)) return false;
            long range = skill.GetAttackDistance(target);
            return SmiteDistanceSq(skill.owner.Transform.position, target.actorInfo.Transform.position) <= range * range;
        }

        private static void CastSmite(MobaSkill skill, BattleInputArgs_PlaySkill args)
        {
            BattleActor owner = skill.owner.battleActor;
            Battle battle = owner.OwnerBattle;
            BattleActor best = null;
            if (!args.bManual && SmiteTarget(skill, owner.curAim)) best = owner.curAim;
            if (best == null)
            {
                LogicVector3 point = args.bManual ? args.dst : skill.owner.Transform.position;
                long nearest = long.MaxValue;
                BattleTeam enemy = battle.GetOppositeTeam(owner.Team);
                for (int side = 0; side < 2; ++side)
                {
                    BattleTeam team = side == 0 ? enemy : battle.WhiteTeam;
                    if (team == null) continue;
                    List<BattleActor> actors = team.Members;
                    for (int i = 0; i < actors.Count; ++i)
                    {
                        BattleActor target = actors[i];
                        if (!SmiteTarget(skill, target)) continue;
                        long distance = SmiteDistanceSq(point, target.actorInfo.Transform.position);
                        if (best == null || distance < nearest || (distance == nearest && target.ActorId < best.ActorId))
                        {
                            best = target;
                            nearest = distance;
                        }
                    }
                }
            }
            if (best != null) PlaySmite(skill, best);
        }

        // Use a separate flow like combo Flash. Keep the original connected node templates
        // (including Hurt #8 -> hit effect #5) and never enter SkillStart or AttackLS.
        internal static bool PlaySmite(MobaSkill skill, BattleActor target)
        {
            if (!SmiteWindow(skill) || !CanSmite(skill) || !SmiteTarget(skill, target)) return false;
            BattleActor owner = skill.owner.battleActor;
            return PlayIndependentSummoner(skill, owner, target);
        }

        private static bool PlayIndependentSummoner(MobaSkill skill, BattleActor owner, BattleActor target)
        {
            int id = skill.skillData.iSkillId;
            SkillFlowMgr mgr = BattleDriver.Instance.skillFlowMgr;
            string path = skill.owner.GetReplaceSkillPath(id, skill.skillData.display);
            string key = path + (id == StasisId ? "#stasis" : "#smite");
            SkillFlow flow = mgr.GetCacheFlow(key);
            if (flow == null)
            {
                StartNode start = (StartNode)SkillFlowMgr.ParseTemplateByLowerName(path).GetStartNode();
                NormalAttack attack = (NormalAttack)start.output.outConnections[0].nextNodeTemplate;
                SkillFlowTemplate effects = new SkillFlowTemplate();
                NodeOutPoint output = id == StasisId ? attack.mDamageOut : attack.mQiaoYaoOut;
                for (int i = 0; i < output.outConnections.Count; ++i)
                    effects.mSkillNodes.Add(output.outConnections[i].nextNodeTemplate);
                if (id == StasisId)
                {
                    if (attack.iId != 2 || effects.mSkillNodes.Count != 1 ||
                        !(effects.mSkillNodes[0] is HurtNode) || effects.mSkillNodes[0].iId != 5)
                        throw new InvalidOperationException("Unexpected stasis graph: " + path);
                }
                else if (start.output.outConnections.Count != 1 || attack.iId != 6 || attack.mDamageOut.outConnections.Count != 0 ||
                    effects.mSkillNodes.Count != 3 || effects.mSkillNodes[0].iId != 4 || effects.mSkillNodes[1].iId != 7 ||
                    effects.mSkillNodes[2].iId != 8 || ((HurtNode)effects.mSkillNodes[2]).OutOnStart.outConnections.Count != 1 ||
                    ((HurtNode)effects.mSkillNodes[2]).OutOnStart.outConnections[0].nextNodeTemplate.iId != 5)
                    throw new InvalidOperationException("Unexpected Smite graph: " + path);
                flow = new SkillFlow(effects) { name = key };
            }
            SkillTriggerParam param = new SkillTriggerParam {
                skillData = skill.skillData, iInstId = skill.GernerateInstId(),
                specifiedTarget = target.actorInfo, specifiedPos = target.actorInfo.Transform.position,
                findTarget = SkillFindTarget.FindBattleActor, bIsSetAttackState = false
            };
            owner.behavior.TriggerSkillCasting(skill, param);
            if (IsSkillCasterDisabledBeforeTrigger(skill) || (id == StasisId ? !CanStasis(skill) : !SmiteTarget(skill, target))) return false;
            SkillInfoCarrier info = SkillInfoCarrier.New().Construct();
            info.attacker = skill.owner;
            info.mobaSkill = skill;
            info.iInstId = param.iInstId;
            info.playSpeed = 10000;
            SkillVarDomain domain = SkillVarDomain.New().Construct();
            domain.SetVar("Attacker", SkillVar.New().Construct(owner));
            domain.SetVar("Target", SkillVar.New().Construct(target));
            int guid = mgr.PlayFlow(flow, info, domain);
            flow.state = SkillFlowState.Running;
            skill.AddFlow(new SkillFlowHandle { flow = flow, iFlowGuid = guid });
            // NormalFinishedQianYao also clears the actor's shared CD. Pay only this summoner's own costs.
            skill.DoSkillCD();
            skill.mConsume.DoConsume();
            owner.behavior.TriggerFinishQianYao(skill);
            for (int i = 0; i < flow.template.mSkillNodes.Count; ++i)
                flow.ExecuteTemplateNode(flow.template.mSkillNodes[i], domain);
            owner.behavior.OnMobaSkillCasted(skill, info);
            owner.behavior.TriggerSkillCastFinished(skill, param);
            BattleEventTriggerMgr events = owner.OwnerBattle.GetBattleEventTriggerMgr();
            if (events != null) events.TrigBattleActorEvent(PveSpawnEventType.PVE_SPAWN_CASTSKILL, owner, id);
            owner.m_AISystem.SetEnterBattle(true);
            if (id == SmiteId) SmiteReports.Add(owner);
            WemobaInputBuffer.Accept(owner.ActorId, id);
            return true;
        }

        // Bugfix #6B: Allow targeted summoner skills (Ignite/Exhaust/Smite) during RunAttack without interrupting spin
        public static bool TryConsumeRunAttackSummonerCmd(AISystem ai, BattleInput input)
        {
            if (ai == null || input == null || input.cmdId != 4)
            {
                return false;
            }
            BattleActor owner = ai.m_Owner;
            BattleInputArgs_PlaySkill playArgs = input.args as BattleInputArgs_PlaySkill;
            if (playArgs == null) return false;
            if (playArgs.skillID == SmiteId || playArgs.skillID == StasisId)
            {
                if ((LanHooks.ShouldUseAuthoritativeNav() && !WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame) ||
                    !ai.IsEnableCmd() || !WemobaAiVisionAndDodge.IsActorAliveValid(owner) ||
                    owner.behavior == null || owner.behavior.logicMovement == null) return true;
                if (playArgs.skillID == StasisId)
                {
                    MobaSkill stasis = owner.behavior.FindMobaSkillById(StasisId);
                    if (stasis != null && stasis.skillData.iSkillId == StasisId && CanStasis(stasis))
                        PlayIndependentSummoner(stasis, owner, owner);
                    return true;
                }
                MobaSkill smite = owner.behavior.FindMobaSkillById(SmiteId);
                if (smite != null && smite.skillData != null && SmiteWindow(smite)) CastSmite(smite, playArgs);
                return true;
            }
            if (owner == null || owner.actorInfo == null || owner.actorInfo.attrib == null || owner.IsInvalid ||
                owner.actorInfo.attrib.bIsDead || owner.behavior == null ||
                owner.behavior.logicMovement == null || owner.behavior.logicMovement.state == null) return false;
            ActorStateId state = owner.behavior.logicMovement.state.stateId;
            if (state != ActorStateId.RunAttack) return false;
            MobaSkill mobaSkill = owner.actorInfo.behavior.FindMobaSkillById(playArgs.skillID);
            if (mobaSkill == null || mobaSkill.skillData == null ||
                !CapIndexCheck.IsSummonerSkill(mobaSkill.skillData.iCapIndex) ||
                mobaSkill.IsDirectCast() || mobaSkill.IsHpSkill())
            {
                return false;
            }
            if (owner.mAutoCtrl == null || !owner.mAutoCtrl.IsAICanUICmd() || !ai.IsEnableCmd())
            {
                return false;
            }
            if (owner.actorInfo.attrib.GetState(ActorStateType.EPSI_CAN_NOT_SPELL_ATTACK) || !mobaSkill.CanCast())
            {
                return true;
            }
            if (ai.m_InputOpMgr == null)
            {
                return false;
            }
            PlayerOperation op = ai.m_InputOpMgr.GetOperation(mobaSkill, owner);
            if (op == null)
            {
                return false;
            }
            op.singleClick = !playArgs.bManual;
            op.targetPosition = playArgs.dst;
            if (!op.SkillCastPreconditon())
            {
                return true;
            }
            op.SetCurAim();
            BattleActor targetActor = owner.curAim;
            if (targetActor == null || targetActor.IsInvalid || targetActor.actorInfo == null || targetActor.actorInfo.IsDead())
            {
                targetActor = op.AutoSelectAim();
            }
            if (targetActor == null || targetActor.IsInvalid || targetActor.actorInfo == null || targetActor.actorInfo.IsDead())
            {
                return true;
            }
            if (targetActor.actorInfo.Transform != null && owner.actorInfo.Transform != null)
            {
                LogicVector3 d = targetActor.actorInfo.Transform.position - owner.actorInfo.Transform.position;
                long distSq = (long)d.x * (long)d.x + (long)d.z * (long)d.z;
                long maxDist = (long)mobaSkill.skillData.iDist + (long)targetActor.radius + 5000L;
                if (distSq > maxDist * maxDist)
                {
                    return true;
                }
            }
            SkillTriggerParam stp = new SkillTriggerParam();
            stp.specifiedTarget = targetActor.actorInfo;
            stp.findTarget = SkillFindTarget.FindBattleActor;
            stp.specifiedPos = op.GetTargetPos();
            stp.bIsSetAttackState = false;
            mobaSkill.CastSkill(stp);
            return true;
        }

        // Bugfix #7: Clown (#98) Puppet (7300..7304, BattleSyncSummon) deterministic 20m leash & caller-death despawn.
        // Vanilla CheckSummonDistLocal.FindSummoner() gated on sceneObj.activeInHierarchy (broken in fog-of-war & causes
        // online lockstep desync across teams) and routed despawn through hidden skill 1980500 (blocked by CC/casting/dead).
        // Pure D4 integer math (0 floats), symmetric offline & online.
        private const long CLOWN_PUPPET_MAX_DIST_D4 = 200000L;
        private const long CLOWN_PUPPET_MAX_DIST_SQ = CLOWN_PUPPET_MAX_DIST_D4 * CLOWN_PUPPET_MAX_DIST_D4;

        private static void KillSyncSummonCleanly(BattleSyncSummon summon, BattleActor caller)
        {
            if (summon == null) return;
            if (caller != null && caller.mSummonCtrl != null && summon.actorInfo != null)
            {
                caller.mSummonCtrl.RemoveSummonByResId(summon.actorInfo.iRole);
            }
            if (summon.actorInfo != null && summon.actorInfo.attrib != null)
            {
                summon.actorInfo.attrib.SetAttrBase(AttrType.EN_ATTR_HP, 0);
            }
            if (summon.behavior != null)
            {
                summon.behavior.bKillSelf = true;
                summon.behavior.mDieReason = 4;
            }
        }

        public static void EnforceSyncSummonLeash(BattleSyncSummon summon)
        {
            if (summon == null || summon.IsInvalid || summon.actorInfo == null)
            {
                return;
            }
            if (summon.actorInfo.iRole / 100 != 73)
            {
                return;
            }
            if (summon.actorInfo.IsDead() || (summon.behavior != null && summon.behavior.bKillSelf))
            {
                return;
            }

            BattleActor caller = summon.GetCaller();
            if (caller == null || caller == summon)
            {
                caller = summon.GetStatisticsActor();
            }
            if (caller == null || caller == summon || caller.IsInvalid || caller.actorInfo == null || caller.actorInfo.IsDead())
            {
                KillSyncSummonCleanly(summon, caller);
                return;
            }

            if (summon.actorInfo.Transform == null || caller.actorInfo.Transform == null)
            {
                return;
            }
            LogicVector3 sPos = summon.actorInfo.Transform.position;
            LogicVector3 cPos = caller.actorInfo.Transform.position;
            long dx = (long)sPos.x - (long)cPos.x;
            long dz = (long)sPos.z - (long)cPos.z;
            if (dx * dx + dz * dz > CLOWN_PUPPET_MAX_DIST_SQ)
            {
                KillSyncSummonCleanly(summon, caller);
            }
        }

        public static void EnforceCheckSummonDistFrameTick(CheckSummonDistLocal check)
        {
            if (check == null || check.owner == null || check.owner.battleActor == null || check.owner.battleActor.Team == null)
            {
                return;
            }
            BattleActor ownerActor = check.owner.battleActor;
            List<BattleActor> members = ownerActor.Team.Members;
            if (members == null)
            {
                return;
            }
            bool ownerDead = check.owner.IsDead();
            LogicVector3 ownerPos = (check.owner.Transform != null) ? check.owner.Transform.position : LogicVector3.zero;
            long maxDistSq = check.mDistanceSq > 0L ? check.mDistanceSq : CLOWN_PUPPET_MAX_DIST_SQ;

            for (int i = 0; i < members.Count; i++)
            {
                BattleSyncSummon sym = members[i] as BattleSyncSummon;
                if (sym == null || sym.IsInvalid || sym.actorInfo == null || sym.behavior == null) continue;
                if (sym.GetStatisticsActor() != ownerActor) continue;
                if (sym.behavior.bKillSelf || sym.actorInfo.IsDead()) continue;

                bool shouldRemove = ownerDead;
                if (!shouldRemove && sym.actorInfo.Transform != null && check.owner.Transform != null)
                {
                    LogicVector3 sPos = sym.actorInfo.Transform.position;
                    long dx = (long)sPos.x - (long)ownerPos.x;
                    long dz = (long)sPos.z - (long)ownerPos.z;
                    if (dx * dx + dz * dz > maxDistSq)
                    {
                        shouldRemove = true;
                    }
                }
                if (shouldRemove)
                {
                    KillSyncSummonCleanly(sym, ownerActor);
                }
            }
        }

        public static void EnforceCheckSummonDistOnExit(CheckSummonDistLocal check)
        {
            if (check == null || check.owner == null || check.owner.battleActor == null || check.owner.battleActor.Team == null)
            {
                return;
            }
            BattleActor ownerActor = check.owner.battleActor;
            List<BattleActor> members = ownerActor.Team.Members;
            if (members != null)
            {
                for (int i = 0; i < members.Count; i++)
                {
                    BattleSyncSummon sym = members[i] as BattleSyncSummon;
                    if (sym == null || sym.IsInvalid || sym.actorInfo == null || sym.behavior == null) continue;
                    if (sym.GetStatisticsActor() != ownerActor) continue;
                    if (sym.behavior.bKillSelf || sym.actorInfo.IsDead()) continue;
                    KillSyncSummonCleanly(sym, ownerActor);
                }
            }
        }
    }
}
