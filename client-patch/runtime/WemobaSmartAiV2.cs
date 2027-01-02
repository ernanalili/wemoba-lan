using System;
using System.Collections.Generic;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    /// <summary>
    /// Stage B [Smart Hard AI v2]:
    /// Pure D4 fixed-point integer tactical AI brain for hero actors (ActorType == 0 ONLY).
    /// - 0 float/double instructions (100% lockstep deterministic across ARMv7/ARM64)
    /// - 0 generic MethodSpec calls (Mono 2.0 Gate 1c)
    /// - 0 System.Random / Time.time / local-perspective leaks online
    /// - 4-tier difficulty &amp; asymmetric (1v5/2v5) handicap governor
    /// </summary>
    public static class WemobaSmartAiV2
    {
        public const int TIER_VANILLA = 0;
        public const int TIER_ALLY_BALANCED = 1;
        public const int TIER_COMPETITIVE_SYMMETRIC = 2;
        public const int TIER_ENEMY_OPPRESSIVE = 3;
        public const int TIER_NIGHTMARE_FAIR = 4;

        // BevActionTp casts only beyond 20m (XZ magnitudeD4). Walk the last 26m,
        // keeping the decision clear of the native magnitude rounding boundary.
        private const long WalkHomeSq = 260000L * 260000L;
        // First square bucket whose integer XZ magnitude exceeds 20m.
        private const long FirstTpCastSq = (200001L * 200001L + 9999L) / 10000L * 10000L;
        private static readonly BevNodePrecondition TpPermission = new BevNodePrecondition();

        // D4 positions use 10,000 units per metre. Ignore elevation like ActorAIUtils.
        // Widen before subtraction. Two squared Int32.MaxValue components fit in Int64.
        private static long HorizontalSq(long dx, long dz)
        {
            if (dx > int.MaxValue || dx < -int.MaxValue ||
                dz > int.MaxValue || dz < -int.MaxValue) return long.MaxValue;
            return dx * dx + dz * dz;
        }

        private static long DistanceSq(LogicVector3 from, LogicVector3 to)
        {
            return HorizontalSq((long)from.x - to.x, (long)from.z - to.z);
        }

        private static long DistanceSq(BattleActor from, BattleActor to)
        {
            return DistanceSq(from.actorInfo.Position, to.actorInfo.Position);
        }

        private static long RangeSq(long radius)
        {
            if (radius < 0) return -1;
            if (radius > int.MaxValue) return long.MaxValue;
            return radius * radius;
        }

        // Newton iteration from a power-of-two upper bound. Clamp only the scalar result.
        internal static int IntSqrt64(long value)
        {
            if (value <= 0) return 0;
            if (value >= (long)int.MaxValue * int.MaxValue) return int.MaxValue;
            long root = 1;
            for (long bits = value; bits != 0; bits >>= 2) root <<= 1;
            while (true)
            {
                long next = (root + value / root) >> 1;
                if (next >= root) return (int)root;
                root = next;
            }
        }

        private static bool NormalizeXZ(ref LogicVector3 v)
        {
            v.y = 0;
            int length = IntSqrt64(HorizontalSq(v.x, v.z));
            if (length == 0) return false;
            v.x = (int)((long)v.x * 10000 / length);
            v.z = (int)((long)v.z * 10000 / length);
            return true;
        }

        private struct HeroTacticalSlot
        {
            public int ActorId;
            public int LastVisionEvalMs;
            public int InvulnerableTargetId;
            public bool ResumeAfterStasis, LostTarget, SteppedBack;
            public int LastPokeScanMs;
            public int LastTargetSwitchMs;
            public int LastTargetActorId;
            public int LastTargetScore;
            public int LastHpSampleMs;
            public int LastHpSampleVal;
            public int RecentBurstLossPctD4;
            public bool InRetreatHysteresis;
            public bool EmergencyRetreat;
            public int TowerAggroStartMs;
            public int DeathCount;
            public int RetreatTowerActorId;
            public int NoReengageUntilMs;
            public bool InTowerRetreat;
            public bool TowerOnlyEscape;
            public bool HeldSeekPath;
            public int ReturnTowerId, NextTowerScanMs;
            public int ReturnStartMs, ReturnPhase, ReturnCooldownUntilMs;
            public long ReturnBestSq;
            public LogicVector3 TowerStage;
            public int HoldAaUntilMs;
            public int LastKiteMs;
            public int RunSinceMs;
            public LogicVector3 RunOrigin;
            public int DetourUntilMs;
            public int DetourIndex;
            public bool WalkingHome;
            public int HomeStartMs, HomeLastMoveMs, HomeRetryMs, HomeCooldownUntilMs, HomeEmptyPaths;
            public LogicVector3 HomeLastPos;
            public int EscapeTrackStartMs;
            public int EscapeLastPosX;
            public int EscapeLastPosZ;
            public int EscapeLastMoveMs;
            public int EscapeReissueMs;
            public int FountainHealStartMs;
            public int FountainStallStartMs;
            public int FountainLane;
            public int FountainBestDistance;
            public int FountainWaypoint;
            public bool AtSpawn;
        }

        private static readonly HeroTacticalSlot[] _slots = new HeroTacticalSlot[32];
        private static Battle _lastBattle;
        private static readonly List<LogicVector3> _kitePathBuf = new List<LogicVector3>(2);
        private static readonly SkillTriggerParam _skillCheckParam = new SkillTriggerParam();

        public static void ResetMatchState()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                _slots[i] = default(HeroTacticalSlot);
            }
            _kitePathBuf.Clear();
            _skillCheckParam.Clean();
            _lastBattle = null;
            WemobaAiVisionAndDodge.ResetMatchState();
            WemobaAiSkillAndSummoner.ResetMatchState();
            WemobaAiMacroAndBuild.ResetMatchState();
        }

        internal static void EnsureBattleFresh(Battle battle)
        {
            if (battle == null) return;
            if (!object.ReferenceEquals(battle, _lastBattle))
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    _slots[i] = default(HeroTacticalSlot);
                }
                _kitePathBuf.Clear();
                _skillCheckParam.Clean();
                _lastBattle = battle;
                WemobaAiVisionAndDodge.ResetMatchState();
                WemobaAiSkillAndSummoner.ResetMatchState();
                WemobaAiMacroAndBuild.ResetMatchState();
            }
        }

        internal static void RedirectFocus(BattleActor enemy, BattleActor owner, BattleActor clone)
        {
            for (int i = 0; i < _slots.Length; ++i)
                if (_slots[i].ActorId == enemy.ActorId && _slots[i].LastTargetActorId == owner.ActorId)
                    _slots[i].LastTargetActorId = clone.ActorId;
        }

        private static int GetSlotIndex(BattleActor actor)
        {
            int id = actor.ActorId;
            int idx = id & 31;
            // Distinct heroes can share the low five bits. Never lose a held lane flag.
            for (int n = 0; n < _slots.Length && _slots[idx].ActorId != 0 && _slots[idx].ActorId != id; ++n)
                idx = (idx + 1) & 31;
            int deaths = actor.actorInfo.RoleData == null ? 0 : (int)actor.actorInfo.RoleData.DeathNum;
            if (_slots[idx].ActorId != id || _slots[idx].DeathCount != deaths || actor.actorInfo.IsDead())
            {
                if (_slots[idx].ActorId == id) HoldLane(actor, ref _slots[idx], false);
                _slots[idx] = default(HeroTacticalSlot);
                _slots[idx].ActorId = id;
                _slots[idx].DeathCount = deaths;
            }
            return idx;
        }

        /// <summary>
        /// Module 5: Hero-only isolation (ActorType == 0) + 4-tier classification.
        /// Towers (5), Bases (6), Springs (7), Minions (1), Neutral Creeps/Bosses (2/3)
        /// ALWAYS return TIER_VANILLA (0) and pass straight through untouched.
        /// </summary>
        public static int ResolveHeroAiTier(BattleActor actor)
        {
            if (actor == null || actor.ActorType != 0 || actor.actorInfo == null ||
                actor.actorInfo.attrib == null || actor.OwnerBattle == null || actor.Team == null)
            {
                return TIER_VANILLA;
            }

            // Online lockstep: 100% symmetric across both teams, NEVER reads local player perspective
            if (LanHooks.ShouldUseAuthoritativeNav())
            {
                if (!WemobaLanSession.ShouldActorUseAutoAI(actor))
                {
                    return TIER_VANILLA;
                }
                return TIER_COMPETITIVE_SYMMETRIC;
            }

            // Offline modes: only act on AI-controlled heroes; never interfere with PVE(non-PveMoba)/Arena/Guide/PVEHD
            if ((BattleUitls.IsPVEMode() && !actor.OwnerBattle.IsPveMobaMode()) || BattleUitls.IsArenaMode() ||
                actor.OwnerBattle.IsGuideMode() || actor.OwnerBattle.IsPVEHDMode())
            {
                return TIER_VANILLA;
            }
            if (BattleUitls.IsPlayer(actor) && !actor.OwnerBattle.IsAutoBattle() && !actor.GetPVPMobaHostAI())
            {
                return TIER_VANILLA;
            }
            if (WemobaSingleplayerCampaign.IsOfflineAllyHandicapAfk(actor.ActorId))
            {
                return TIER_VANILLA;
            }

            BevAI_LVL lvl = AIBattleSetting.GetBevAI_LVL();
            if (lvl == BevAI_LVL.BevAI_MODE_LVL1)
            {
                return TIER_VANILLA;
            }
            if (lvl == BevAI_LVL.BevAI_MODE_LVL3)
            {
                return TIER_NIGHTMARE_FAIR;
            }

            // Offline Hard (LVL2): differentiate enemy oppressive AI vs ally balanced AI
            BattleActor controlled = BattleUitls.GetOwnerControlledActor();
            if (controlled != null && controlled.Team != null && controlled.Team == actor.Team)
            {
                return TIER_ALLY_BALANCED;
            }
            return TIER_ENEMY_OPPRESSIVE;
        }

        private static int CountTeamHeroRoster(BattleTeam team)
        {
            if (team == null || team.Members == null) return 0;
            return team.GetMembersNumByType(BattleActorType.BattleActorTypeHero);
        }

        private static int CountDeadHeroes(BattleTeam team)
        {
            if (team == null || team.Members == null) return 0;
            int dead = 0;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor m = members[i];
                if (m != null && m.ActorType == 0 && m.actorInfo != null && m.actorInfo.IsDead())
                {
                    dead++;
                }
            }
            return dead;
        }

        private static int CountAliveHeroes(BattleTeam team)
        {
            if (team == null || team.Members == null) return 0;
            int alive = 0;
            List<BattleActor> members = WemobaAiVisionAndDodge.Alive(team, 0);
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor m = members[i];
                if (m != null && m.ActorType == 0 && m.actorInfo != null && !m.actorInfo.IsDead())
                {
                    alive++;
                }
            }
            return alive;
        }

        /// <summary>
        /// Asymmetric Handicap Governor (1v5 / 2v5 / 3v5联动):
        /// Returns positive hero count advantage of actor.Team over opponent team (0 if symmetric or outnumbered).
        /// </summary>
        private static int GetAsymmetricAdvantage(BattleActor actor)
        {
            if (LanHooks.ShouldUseAuthoritativeNav()) return 0;
            Battle battle = actor.OwnerBattle;
            BattleTeam opp = battle.GetOppositeTeam(actor.Team);
            int myRoster = CountTeamHeroRoster(actor.Team);
            int oppRoster = CountTeamHeroRoster(opp);
            int diff = myRoster - oppRoster;
            return (diff > 0) ? diff : 0;
        }

        private static int GetMaxConcurrentAggressorsCap(int tier, int adv)
        {
            if (tier != TIER_ENEMY_OPPRESSIVE) return 5;
            if (adv >= 4) return 2; // 1v5: max 2 diving/focusing hero at once
            if (adv >= 2) return 3; // 2v5 / 3v5: max 3 focusing hero at once
            return 5;
        }

        private static int GetHpPctD4(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.attrib == null) return 10000;
            int hp = actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
            int maxHp = actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
            if (maxHp <= 0) return 10000;
            if (hp <= 0) return 0;
            return (int)((long)hp * 10000L / (long)maxHp);
        }

        private static int GetMpPctD4(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.attrib == null) return 10000;
            int maxMp = actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_MP);
            if (maxMp <= 0) return 10000; // Manaless hero always 100%
            int mp = actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MP);
            if (mp <= 0) return 0;
            return (int)((long)mp * 10000L / (long)maxMp);
        }

        private static int EstArmorMitigatedAA(BattleActor attacker, BattleActor target)
        {
            int atk = attacker.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ATK);
            int pierce = attacker.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ARMOR_PIERCE);
            int armor = target.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ARMOR);
            int effArmor = armor - pierce;
            if (effArmor < 0) effArmor = 0;
            long dmg = (long)atk * 100L / (100L + (long)effArmor);
            if (dmg < 1L) dmg = 1L;
            return (int)dmg;
        }

        private static int GetVisionReevalIntervalMs(int tier, int adv)
        {
            if (tier == TIER_ENEMY_OPPRESSIVE && adv >= 4) return 330;
            return 260;
        }

        private static int GetTargetSwitchCooldownMs(int tier, int adv)
        {
            if (tier == TIER_ENEMY_OPPRESSIVE)
            {
                if (adv >= 4) return 750;
                if (adv >= 2) return 650;
                return 550;
            }
            return 650;
        }

        private static int GetTargetSwitchHysteresis(int tier, int adv)
        {
            if (tier == TIER_ENEMY_OPPRESSIVE)
            {
                if (adv >= 4) return 1400;
                if (adv >= 2) return 1200;
                return 1000;
            }
            return 1200;
        }

        private static int GetExecuteHpPctD4(int tier, int adv)
        {
            if (tier == TIER_ENEMY_OPPRESSIVE)
            {
                if (adv >= 4) return 2000;
                if (adv >= 2) return 2200;
                return 2400;
            }
            return 2200;
        }

        private static int GetImmediateExecuteHpPctD4(int tier, int adv)
        {
            if (tier == TIER_ENEMY_OPPRESSIVE && adv >= 4) return 1600;
            return 1800;
        }

        // ==================== Module 1: Utility Target Scoring & Anti-Jitter Vision ====================

        internal static bool ForcedTarget(BattleActor owner)
        {
            return !owner.mTomatoMgr.CanAISwitchTarget() || owner.mTomatoMgr.HasTomato(Moba.Tomato.TomatoDef.Taunt);
        }

        internal static bool IsLaneBaron(BattleActor actor)
        {
            if (actor == null || actor.ActorType != 2 || actor.Team == null || actor.actorInfo == null || (actor.Team.m_TeamType != BattleTeamType.TeamType_Red &&
                actor.Team.m_TeamType != BattleTeamType.TeamType_Blue)) return false;
            int id = actor.actorInfo.iRole;
            // SpawnFriendMonster creates type 2 even though the resource table says DOGFACE.
            return id == 2498 || id == 2499 || id == 2537 || id == 2538 || id == 2577 || id == 2578 ||
                id == 2599 || id == 2600 || id == 2661 || id == 2662 || id == 2734 || id == 2735;
        }

        // Called after the monster visual's own lock checks, before it retains a building.
        internal static bool KeepMonsterTarget(ActorAIVisual visual, BattleActor target)
        {
            BattleActor owner = visual.m_Owner;
            if (IsLaneBaron(owner) && !ForcedTarget(owner) &&
                (target == null || !WemobaAiVisionAndDodge.CanTarget(owner, target) || target.ActorType == 1 ||
                 (target.ActorType >= 4 && target.ActorType <= 6)))
            {
                // LastTargetValid requires attack range. Keep a legal minion while closing the gap.
                if (target != null && target.ActorType == 1 && WemobaAiVisionAndDodge.CanTarget(owner, target) &&
                    DistanceSq(owner, target) <= RangeSq(visual.m_VisualRange)) return true;
                List<BattleActor> enemies = owner.OwnerBattle.GetOppositeTeam(owner.Team).Members;
                BattleActor nearest = null;
                long best = RangeSq(visual.m_VisualRange);
                for (int i = 0; i < enemies.Count; i++)
                {
                    BattleActor m = enemies[i];
                    if (m == null || m.ActorType != 1 || !WemobaAiVisionAndDodge.CanTarget(owner, m)) continue;
                    long d = DistanceSq(owner, m);
                    if (d > best || (d == best && nearest != null && m.ActorId >= nearest.ActorId)) continue;
                    nearest = m;
                    best = d;
                }
                if (nearest != null)
                {
                    visual.m_Target = nearest;
                    return true;
                }
            }
            if (IsLaneBaron(owner))
                return WemobaAiVisionAndDodge.CanTarget(owner, target) && visual.IsTargetInNormalAttackRange(target);
            return visual.LastTargetValid(target);
        }

        public static bool InterceptHeroUpdateVision(ActorAIHeroVisual visual)
        {
            if (visual == null || visual.m_Owner == null) return false;
            BattleActor owner = visual.m_Owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA && !IsOfflineEasyBotHero(owner)) return false;

            Battle battle = owner.OwnerBattle;
            EnsureBattleFresh(battle);

            // Preserve the native command lock timeout without IsTargetValid's scene-object check.
            if (tier != TIER_VANILLA && visual.m_LastCmdTarget != null)
            {
                BattleActor cmd = visual.m_LastCmdTarget;
                if (!WemobaAiVisionAndDodge.IsActorAliveValid(cmd) || (visual.m_bTrigLockCmdTarget &&
                    (battle.AccuTime - visual.m_TrigLockCmdTargeStartTime > visual.m_TrigLockCmdTargetWaitTime ||
                     !visual.IsTargetInVisual(cmd))))
                {
                    visual.m_LastCmdTarget = null;
                    visual.m_bTrigLockCmdTarget = false;
                }
                else if (visual.m_bTrigLockCmdTarget && WemobaAiVisionAndDodge.CanTarget(owner, cmd) &&
                    visual.IsTargetInVisualMax(cmd)) owner.OnAILockTargetCmdTarget(cmd);
            }
            if (owner.m_AISystem != null && owner.m_AISystem.GetAIAutoHostMode() == Bev_AIAutoHostMode.BEV_SEMI_AUTO)
            {
                return false;
            }
            if (owner.actorInfo.IsDead())
            {
                GetSlotIndex(owner);
                visual.m_Target = null;
                visual.OnCheckTargetChange();
                return true;
            }

            int nowMs = battle.AccuTime;
            int slotIdx = GetSlotIndex(owner);
            UpdateBurstHpTracker(ref _slots[slotIdx], owner, nowMs);

            // Remember the loss before lock validation or the staggered scan drops the target.
            if (!ForcedTarget(owner)) CheckInvulnerableTarget(visual, ref _slots[slotIdx]);

            // Leave ordinary easy-bot decisions to the stock visual.
            BattleTeam enemies = battle.GetOppositeTeam(owner.Team);
            if (enemies == null || (tier == TIER_VANILLA && WemobaAiVisionAndDodge.Alive(enemies, 2).Count == 0))
                return false;

            // Validate existing lock state
            if (visual.m_LockTargetType == AILockTargetType.LOCK_NORMAL)
            {
                if (!WemobaAiVisionAndDodge.CanTarget(owner, visual.m_Target) || !visual.IsTargetInVisual(visual.m_Target))
                {
                    visual.UnLockTarget();
                }
            }
            else if (visual.m_LockTargetType == AILockTargetType.LOCK_DURALTIME)
            {
                if (!WemobaAiVisionAndDodge.CanTarget(owner, visual.m_Target) || (nowMs - visual.m_LockStartTime > visual.m_LockDual))
                {
                    visual.UnLockTarget();
                }
            }
            else if (visual.m_LockTargetType == AILockTargetType.LOCK_OUTVISUAL)
            {
                if (!WemobaAiVisionAndDodge.CanTarget(owner, visual.m_Target) || !visual.IsTargetInVisualMax(visual.m_Target))
                {
                    visual.UnLockTarget();
                }
            }

            // A timed last-hit lock must not outlive the arrival of a siege monster.
            if (!ForcedTarget(owner) && (visual.m_LockTargetType == AILockTargetType.LOCK_NONE ||
                (visual.m_LockTargetType == AILockTargetType.LOCK_DURALTIME && visual.m_Target != null &&
                 visual.m_Target.ActorType == 1)))
            {
                List<BattleActor> monsters = WemobaAiVisionAndDodge.Alive(enemies, 2);
                BattleActor focus = null;
                long best = RangeSq(visual.m_VisualRange);
                for (int i = 0; i < monsters.Count; ++i)
                {
                    BattleActor candidate = monsters[i];
                    if (!IsLaneBaron(candidate) || !WemobaAiVisionAndDodge.CanTarget(owner, candidate)) continue;
                    long d = DistanceSq(owner, candidate);
                    if (d > best || (d == best && focus != null && candidate.ActorId >= focus.ActorId)) continue;
                    focus = candidate;
                    best = d;
                }
                if (focus != null)
                {
                    if (visual.IsLockTarget()) visual.UnLockTarget();
                    owner.m_AISystem.SetLastHitParam(false, null);
                    if (visual.m_Target != focus)
                    {
                        _slots[slotIdx].LastTargetActorId = focus.ActorId;
                        _slots[slotIdx].LastTargetSwitchMs = nowMs;
                    }
                    visual.m_Target = focus;
                    visual.OnCheckTargetChange();
                    return true;
                }
            }

            if (tier == TIER_VANILLA) return false;
            if (visual.m_LockTargetType != AILockTargetType.LOCK_NONE || ForcedTarget(owner))
            {
                visual.OnCheckTargetChange();
                return true;
            }

            // Use the actual simulation counter (no 66 ms rounding drift).
            int elapsed = nowMs - _slots[slotIdx].LastVisionEvalMs;
            // LocalBattleDriver may advance multiple frames at once. Bound skipped phases.
            if ((battle.FrameCount & 3) != (owner.ActorId & 3) && elapsed < 460)
            {
                // LastTargetValid includes normal attack range. Keep a valid chase outside it.
                if (visual.m_Target != null && (!WemobaAiVisionAndDodge.CanTarget(owner, visual.m_Target) ||
                    !visual.IsTargetInVisual(visual.m_Target))) visual.m_Target = null;
                visual.OnCheckTargetChange();
                return true;
            }
            int adv = GetAsymmetricAdvantage(owner);
            bool curValid = visual.m_Target != null && visual.m_Target.actorInfo != null &&
                WemobaAiVisionAndDodge.CanTarget(owner, visual.m_Target) && visual.IsTargetInNormalAttackRange(visual.m_Target);
            if (curValid && elapsed < GetVisionReevalIntervalMs(tier, adv))
            {
                visual.OnCheckTargetChange();
                return true;
            }
            _slots[slotIdx].LastVisionEvalMs = nowMs;

            BattleTeam oppTeam = battle.GetOppositeTeam(owner.Team);
            if (oppTeam == null || oppTeam.Members == null)
            {
                visual.m_Target = null;
                visual.OnCheckTargetChange();
                return true;
            }

            int visualRange = visual.m_VisualRange;
            int atkRange = visual.GetNormalAttackRange(null);
            if (atkRange < 20000) atkRange = 20000;
            int myHpPct = GetHpPctD4(owner);
            int oppDeadHeroes = CountDeadHeroes(oppTeam);
            int execPct = GetExecuteHpPctD4(tier, adv);
            int immExecPct = GetImmediateExecuteHpPctD4(tier, adv);
            int focusCap = GetMaxConcurrentAggressorsCap(tier, adv);

            BattleActor bestImmExecHero = null;
            int bestImmExecScore = int.MinValue;

            BattleActor bestLastHitMinion = null;
            int bestLastHitHp = int.MaxValue;

            BattleActor bestHero = null;
            int bestHeroScore = int.MinValue;

            BattleActor exposedBase = null;
            BattleActor pushBuilding = null;
            long bestBuildingDistSq = long.MaxValue;

            BattleActor bestMinion = null;
            int bestMinionScore = int.MinValue;

            List<BattleActor> oppMembers = oppTeam.Members;
            for (int i = 0; i < oppMembers.Count; i++)
            {
                BattleActor cand = oppMembers[i];
                if (cand == null || !WemobaAiVisionAndDodge.CanTarget(owner, cand)) continue;
                long distSq = DistanceSq(owner, cand);
                if (distSq > RangeSq(visualRange)) continue;

                int cType = (int)cand.ActorType;
                if (cType == 0)
                {
                    int cHp = cand.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                    int cHpPct = GetHpPctD4(cand);
                    int aaDmg = EstArmorMitigatedAA(owner, cand);
                    int score = ScoreEnemyHero(owner, cand, distSq, atkRange, cHp, cHpPct, aaDmg, execPct, focusCap);

                    if (cHpPct <= immExecPct && distSq <= RangeSq((long)atkRange + 32000) && !IsTargetGuardedByEnemyTowerUnsafe(owner, cand, myHpPct))
                    {
                        if (score > bestImmExecScore)
                        {
                            bestImmExecScore = score;
                            bestImmExecHero = cand;
                        }
                    }
                    if (score > bestHeroScore)
                    {
                        bestHeroScore = score;
                        bestHero = cand;
                    }
                }
                else if (cType == 1)
                {
                    int mHp = cand.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                    int aaDmg = EstArmorMitigatedAA(owner, cand);
                    if (distSq <= RangeSq((long)atkRange + 18000) && mHp > 0 && mHp <= aaDmg)
                    {
                        if (mHp < bestLastHitHp)
                        {
                            bestLastHitHp = mHp;
                            bestLastHitMinion = cand;
                        }
                    }
                    int mScore = 5000 - (IntSqrt64(distSq) / 40) - (mHp / 4);
                    if (mScore > bestMinionScore)
                    {
                        bestMinionScore = mScore;
                        bestMinion = cand;
                    }
                }
                else if (cType == 6)
                {
                    // Base Crystal: NEVER target while shielded by unbroken lane towers (mKBNode.HasBefore / !CanBeDoHurt)
                    if (!IsBuildingDamageable(owner, cand))
                    {
                        continue;
                    }
                    if (HasFriendlyMinionsUnderTower(owner, cand, GetSpecificTowerRangeD4(cand, owner)))
                    {
                        exposedBase = cand;
                    }
                    else if (oppDeadHeroes >= 2 && myHpPct >= 5000 && distSq < bestBuildingDistSq)
                    {
                        bestBuildingDistSq = distSq;
                        pushBuilding = cand;
                    }
                }
                else if (cType == 5 || cType == 4)
                {
                    // Tower / Barracks: NEVER target shielded rear towers, and require friendly minions under tower
                    if (!IsBuildingDamageable(owner, cand))
                    {
                        continue;
                    }
                    if (HasFriendlyMinionsUnderTower(owner, cand, GetSpecificTowerRangeD4(cand, owner)) && distSq < bestBuildingDistSq)
                    {
                        bestBuildingDistSq = distSq;
                        pushBuilding = cand;
                    }
                }
            }

            // Decision hierarchy:
            // 1) Immediate execute hero <= 18% HP
            // 2) Guaranteed 1-hit last-hit minion
            // 3) Exposed Base Crystal when oppDead >= 2 or minions tanking
            // 4) High-value enemy hero with 650ms / +1200 hysteresis protection
            // 5) Minion-tanked Tower/Building
            // 6) Lane Minion
            // 7) Opportunistic Neutral Jungle / Dragon Boss when lane is clear & healthy
            BattleActor chosen = null;
            int chosenScore = 0;

            if (bestImmExecHero != null)
            {
                chosen = bestImmExecHero;
                chosenScore = bestImmExecScore;
            }
            else if (bestLastHitMinion != null)
            {
                chosen = bestLastHitMinion;
                chosenScore = 15000;
            }
            else if (exposedBase != null && (oppDeadHeroes >= 2 || bestHero == null))
            {
                chosen = exposedBase;
                chosenScore = 14000;
            }
            else if (bestHero != null && bestHeroScore >= 7200)
            {
                // Apply anti-jitter hysteresis if switching between two valid enemy heroes
                BattleActor prevTarget = visual.m_Target;
                if (curValid && prevTarget != null && prevTarget != bestHero && prevTarget.ActorType == 0)
                {
                    long prevSq = DistanceSq(owner, prevTarget);
                    if (prevSq <= RangeSq(visualRange))
                    {
                        int pHp = prevTarget.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                        int pHpPct = GetHpPctD4(prevTarget);
                        int pAa = EstArmorMitigatedAA(owner, prevTarget);
                        int prevScore = ScoreEnemyHero(owner, prevTarget, prevSq, atkRange, pHp, pHpPct, pAa, execPct, focusCap);
                        int cdMs = GetTargetSwitchCooldownMs(tier, adv);
                        int hyst = GetTargetSwitchHysteresis(tier, adv);
                        if ((nowMs - _slots[slotIdx].LastTargetSwitchMs < cdMs) || (bestHeroScore < prevScore + hyst))
                        {
                            bestHero = prevTarget;
                            bestHeroScore = prevScore;
                        }
                    }
                }
                chosen = bestHero;
                chosenScore = bestHeroScore;
            }
            else if (pushBuilding != null)
            {
                chosen = pushBuilding;
                chosenScore = 9000;
            }
            else if (bestMinion != null)
            {
                chosen = bestMinion;
                chosenScore = bestMinionScore;
            }
            else if (myHpPct >= 5500)
            {
                chosen = FindOpportunisticNeutralTarget(owner, visual, oppTeam, visualRange);
                chosenScore = 4000;
            }

            if (chosen != visual.m_Target)
            {
                _slots[slotIdx].LastTargetSwitchMs = nowMs;
                _slots[slotIdx].LastTargetActorId = (chosen != null) ? chosen.ActorId : 0;
                _slots[slotIdx].LastTargetScore = chosenScore;
            }
            visual.m_Target = chosen;
            visual.OnCheckTargetChange();
            return true;
        }

        private static int ScoreEnemyHero(
            BattleActor owner, BattleActor cand, long distSq, int atkRange,
            int cHp, int cHpPct, int aaDmg, int execPct, int focusCap)
        {
            int score = 10000;

            // 1. Execute weight W_exec
            if (cHpPct <= execPct || cHp <= (aaDmg * 2))
            {
                int bonus = (execPct > cHpPct) ? ((execPct - cHpPct) * 2) : 0;
                score += 6500 + bonus;
            }
            else
            {
                score += (10000 - cHpPct) / 2;
            }

            // 2. Carry weight W_carry & Tank penalty P_tank
            int cAtk = cand.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ATK);
            int cAp = cand.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC);
            int cArmor = cand.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ARMOR);
            int cMr = cand.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC_DEF);
            int cMaxHp = cand.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);

            int denom = cArmor + cMr + 120;
            if (denom < 1) denom = 1;
            int carryWeight = (int)(((long)(cAtk + cAp) * 120L) / (long)denom);
            if (carryWeight > 2400) carryWeight = 2400;
            score += carryWeight;

            if ((cArmor + cMr) >= 260 && cMaxHp >= 4500 && cHpPct > execPct)
            {
                score -= 1400;
            }

            // 3. Team focus synergy W_focus with asymmetric focusCap
            int allyFocusing = CountAlliesTargeting(owner, cand, 90000);
            if (allyFocusing < focusCap)
            {
                int add = allyFocusing * 1300;
                if (add > 5200) add = 5200;
                score += add;
            }
            else
            {
                score -= 1800;
            }

            // 4. Attack reachability W_range
            if (distSq <= RangeSq((long)atkRange + 4000))
            {
                score += 1600;
            }
            else
            {
                score -= (IntSqrt64(distSq) - atkRange) / 35;
            }

            // 5. Anti-tower-dive bait penalty P_tower
            if (cHpPct > 1800 && IsTargetUnderEnemyTowerWithoutMyMinions(owner, cand))
            {
                score -= 5200;
            }

            return score;
        }

        private static int CountAlliesTargeting(BattleActor owner, BattleActor target, int radiusD4)
        {
            if (owner.Team == null || owner.Team.Members == null) return 0;
            int cnt = 0;
            List<BattleActor> allies = WemobaAiVisionAndDodge.Alive(owner.Team, 0);
            for (int i = 0; i < allies.Count; i++)
            {
                BattleActor a = allies[i];
                if (a == null || a == owner || a.ActorType != 0 || a.actorInfo == null || a.actorInfo.IsDead()) continue;
                if (a.AIActorAIVisual != null && a.AIActorAIVisual.GetTarget() == target)
                {
                    if (DistanceSq(a, target) <= RangeSq(radiusD4))
                    {
                        cnt++;
                    }
                }
            }
            return cnt;
        }

        internal static bool IsBuildingDamageable(BattleActor owner, BattleActor bldg)
        {
            if (!WemobaAiVisionAndDodge.IsActorAliveValid(bldg))
            {
                return false;
            }
            if (bldg.mKBNode != null && bldg.mKBNode.HasBefore())
            {
                return false;
            }
            return bldg.CanBeDoHurt(owner);
        }

        private static bool HasFriendlyMinionsUnderTower(BattleActor owner, BattleActor tower, int towerRange)
        {
            if (owner.Team == null || owner.Team.Members == null) return false;
            int totalMinions = 0, healthyMinions = 0;
            long radiusSq = RangeSq((long)towerRange + 5000);
            List<BattleActor> allies = WemobaAiVisionAndDodge.Alive(owner.Team, 1);
            for (int i = 0; i < allies.Count; i++)
            {
                BattleActor m = allies[i];
                if (m == null || m.ActorType != 1 || m.actorInfo == null || m.actorInfo.IsDead() ||
                    DistanceSq(m, tower) > radiusSq) continue;
                totalMinions++;
                if (m.actorInfo.attrib != null)
                {
                    int hp = m.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                    int maxHp = m.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
                    if (maxHp > 0 && (long)hp * 100 > (long)maxHp * 35) healthyMinions++;
                }
                if (totalMinions >= 2) break;
            }
            return totalMinions >= 2 || (totalMinions == 1 && healthyMinions >= 1);
        }

        internal static int GetSpecificTowerRangeD4(BattleActor tower, BattleActor victim)
        {
            int range = 0;
            if (tower != null && tower.AIActorAIVisual != null)
            {
                range = tower.AIActorAIVisual.GetNormalAttackRange(victim);
            }
            if (range < 115000) range = 115000;
            return range;
        }

        public static bool IsHeroInEscapeNode(BattleActor owner)
        {
            if (owner == null || owner.m_AISystem == null || owner.m_AISystem.m_BevRootNode == null)
            {
                return false;
            }
            BevNode active = owner.m_AISystem.m_BevRootNode.GetActiveNode();
            return (active is BevActionEscape) || (active is BevActionTp) || (active is BevActionRescueBase);
        }

        private static bool IsInsideJungleLeashSafeZone(BattleActor owner, BattleActor neutral)
        {
            if (owner == null || neutral == null || owner.actorInfo == null || neutral.actorInfo == null)
            {
                return true;
            }
            LogicVector3 spawnPos = neutral.actorInfo.Position;
            int traceRadius = 0;
            if (neutral.m_AISystem != null)
            {
                traceRadius = neutral.m_AISystem.GetTraceRadius();
                if (neutral.m_AISystem.m_BevTreeInputData != null &&
                    neutral.m_AISystem.m_BevTreeInputData.backSpwanParam != null)
                {
                    LogicVector3 sp = neutral.m_AISystem.m_BevTreeInputData.backSpwanParam.spwanPos;
                    if (sp.x != 0 || sp.z != 0)
                    {
                        spawnPos = sp;
                    }
                }
            }
            if (traceRadius <= 0)
            {
                traceRadius = (neutral.ActorType == 3) ? 80000 : 60000;
            }
            int safeRad = traceRadius - 14000;
            if (safeRad < 32000) safeRad = 32000;

            LogicVector3 myPos = owner.actorInfo.Position;
            long dx = (long)myPos.x - (long)spawnPos.x;
            long dz = (long)myPos.z - (long)spawnPos.z;
            if (HorizontalSq(dx, dz) > (long)safeRad * (long)safeRad)
            {
                return false;
            }
            if (LanHooks.HasWallObstructBetween(owner, neutral))
            {
                return false;
            }
            return true;
        }

        private static bool IsTargetUnderEnemyTowerWithoutMyMinions(BattleActor owner, BattleActor target)
        {
            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (oppTeam == null || oppTeam.Members == null) return false;
            List<BattleActor> members = WemobaAiVisionAndDodge.Alive(oppTeam, 5);
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor t = members[i];
                if (t == null || (t.ActorType != 5 && t.ActorType != 6)) continue;
                if (t.actorInfo == null || t.actorInfo.IsDead()) continue;
                int tRange = GetSpecificTowerRangeD4(t, owner);
                if (DistanceSq(target, t) <= RangeSq((long)tRange + 8000))
                {
                    if (!HasFriendlyMinionsUnderTower(owner, t, tRange))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsTargetGuardedByEnemyTowerUnsafe(BattleActor owner, BattleActor target, int ownerHpPct)
        {
            if (ownerHpPct >= 6500) return false;
            return IsTargetUnderEnemyTowerWithoutMyMinions(owner, target);
        }

        private static BattleActor FindOpportunisticNeutralTarget(BattleActor owner, ActorAIHeroVisual visual, BattleTeam oppTeam, int visualRange)
        {
            BattleTeam white = owner.OwnerBattle.mWhiteTeam;
            if (white == null || white.Members == null) return null;
            int oppDead = CountDeadHeroes(oppTeam);
            int myAlive = CountAliveHeroes(owner.Team);
            BattleActor best = null;
            long bestDistSq = long.MaxValue;
            List<BattleActor> neutrals = white.Members;
            for (int i = 0; i < neutrals.Count; i++)
            {
                BattleActor n = neutrals[i];
                if (n == null || n.actorInfo == null || n.actorInfo.IsDead()) continue;
                int nt = (int)n.ActorType;
                if (nt != 2 && nt != 3) continue;
                // Skip neutrals currently resetting & full-healing (BackSpawn buff 999020) when outside camp leash
                if (n.actorInfo.behavior != null && n.actorInfo.behavior.HasBuff(999020) && !IsInsideJungleLeashSafeZone(owner, n))
                {
                    continue;
                }
                if (nt == 3)
                {
                    // Only contest Dragon/Baron Boss if already engaged or oppDead >= 1 & allies alive >= 2
                    int nHpPct = GetHpPctD4(n);
                    if (nHpPct >= 9800 && (oppDead < 1 || myAlive < 2)) continue;
                }
                long distSq = DistanceSq(owner, n);
                if (distSq > RangeSq(visualRange) || distSq >= bestDistSq) continue;
                // Avoid aggroing jungle monsters across thick pit walls when passing by in lane
                if (distSq > RangeSq(50000) && LanHooks.HasWallObstructBetween(owner, n)) continue;
                if (WemobaAiVisionAndDodge.CanTarget(owner, n))
                {
                    bestDistSq = distSq;
                    best = n;
                }
            }
            return best;
        }

        // ==================== Module 2: Tower Aggro Escape, Burst Hysteresis & Safe Recall ====================

        private static void UpdateBurstHpTracker(ref HeroTacticalSlot slot, BattleActor owner, int nowMs)
        {
            int hp = owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
            int maxHp = owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
            if (maxHp <= 0) return;

            if (slot.LastHpSampleMs == 0 || (nowMs - slot.LastHpSampleMs >= 400))
            {
                if (slot.LastHpSampleVal > hp && (nowMs - slot.LastHpSampleMs <= 1200))
                {
                    int delta = slot.LastHpSampleVal - hp;
                    slot.RecentBurstLossPctD4 = (int)((long)delta * 10000L / (long)maxHp);
                }
                else
                {
                    slot.RecentBurstLossPctD4 = 0;
                }
                slot.LastHpSampleMs = nowMs;
                slot.LastHpSampleVal = hp;
            }
        }

        private static BattleActor RetreatBuilding(BattleActor owner, ref HeroTacticalSlot slot)
        {
            if (slot.RetreatTowerActorId == 0 || owner.OwnerBattle.ActorManager == null) return null;
            BattleActor t = owner.OwnerBattle.ActorManager.GetActorById(slot.RetreatTowerActorId);
            if (t == null || t.m_isInvalid || t.Team == owner.Team || t.actorInfo == null) return null;
            if (t.ActorType == 7) return t;
            return (t.ActorType == 5 || t.ActorType == 6) && !t.actorInfo.IsDead() ? t : null;
        }

        private static bool UpdateRetreat(BattleActor owner, ref HeroTacticalSlot slot)
        {
            BattleActor t = RetreatBuilding(owner, ref slot);
            if (t == null)
            {
                slot.RetreatTowerActorId = slot.NoReengageUntilMs = 0;
                slot.InTowerRetreat = false;
                return false;
            }
            int now = owner.OwnerBattle.AccuTime;
            int range = t.ActorType == 7 ? 110000 : GetSpecificTowerRangeD4(t, owner) + 8000;
            long distance = DistanceSq(owner, t);
            if (slot.InTowerRetreat)
            {
                if (distance < RangeSq(range + (t.ActorType == 7 ? 20000 : 12000))) return true;
                slot.InTowerRetreat = false;
                slot.NoReengageUntilMs = now + 1100;
                slot.TowerAggroStartMs = 0;
            }
            // After cooldown keep waiting at an uncovered tower until the wave arrives.
            if (now >= slot.NoReengageUntilMs && (distance > RangeSq(range + 60000) ||
                (t.ActorType != 7 && HasFriendlyMinionsUnderTower(owner, t, range - 8000))))
            {
                slot.RetreatTowerActorId = slot.NoReengageUntilMs = 0;
            }
            return false;
        }

        // Reject crossing the protected disk even if both endpoints are outside it.
        internal static bool BlocksAdvance(BattleActor owner, LogicVector3 dest)
        {
            if (ForcedTarget(owner)) return false;
            int idx = GetSlotIndex(owner);
            if (_slots[idx].InTowerRetreat) return true;
            BattleActor t = RetreatBuilding(owner, ref _slots[idx]);
            if (t == null) return false;
            int range = t.ActorType == 7 ? 110000 : GetSpecificTowerRangeD4(t, owner) + 8000;
            return WemobaAiMacroAndBuild.DistPointToSegmentSqXZ(t.actorInfo.Position,
                owner.actorInfo.Position, dest) <= RangeSq(range);
        }

        private static void HoldLane(BattleActor owner, ref HeroTacticalSlot slot, bool hold)
        {
            AISystem ai = owner.m_AISystem;
            if (ai == null) return;
            const Bev_AIAutoControlType lane = Bev_AIAutoControlType.BEV_AUTO_SEEKPATH;
            if (hold && ai.GetAutoFlag(lane))
            {
                ai.SetAutoFlag(lane, false);
                slot.HeldSeekPath = true;
            }
            else if (!hold && slot.HeldSeekPath)
            {
                ai.SetAutoFlag(lane, true);
                slot.HeldSeekPath = false;
            }
        }

        private static void StopRun(BattleActor owner)
        {
            if (owner.behavior != null && owner.behavior.logicMovement != null &&
                owner.behavior.logicMovement.state != null &&
                owner.behavior.logicMovement.state.stateId == ActorStateId.Running && !owner.IsCmdMoving() &&
                !WemobaHeroFixes.IsActorInProtectedSkillCast(owner)) owner.behavior.logicMovement.SetStand();
        }

        private static void GuardLane(BattleActor owner, ref HeroTacticalSlot slot)
        {
            if (owner.m_AISystem == null || (slot.RetreatTowerActorId == 0 && !slot.HeldSeekPath)) return;
            bool retreat = UpdateRetreat(owner, ref slot);
            bool hold = retreat;
            if (!retreat && slot.RetreatTowerActorId != 0)
            {
                AIMapPathSystem sys = owner.OwnerBattle.GetAIMapPathSystem();
                List<LogicVector3> path = sys == null ? null : sys.GetMobaSeekPath(owner.GetMobaPathID());
                if (path != null && path.Count >= 2)
                {
                    int nearest = 0;
                    long best = long.MaxValue;
                    for (int i = 0; i < path.Count; ++i)
                    {
                        long d = DistanceSq(owner.actorInfo.Position, path[i]);
                        if (d <= best) { best = d; nearest = i; }
                    }
                    hold = BlocksAdvance(owner, path[Math.Min(nearest + 1, path.Count - 1)]);
                }
            }
            HoldLane(owner, ref slot, hold);
            BevNode active = owner.m_AISystem.m_BevRootNode == null ? null : owner.m_AISystem.m_BevRootNode.GetActiveNode();
            if (hold && (active is BevActionSeekPath || active is BevActionPvp5v5SeekPath)) StopRun(owner);
            if (active is BevActionSeekTarget && owner.AIActorAIVisual != null)
            {
                BattleActor target = owner.AIActorAIVisual.GetTarget();
                if (retreat || (target != null && BlocksAdvance(owner, target.GetPosition()))) StopRun(owner);
            }
        }

        public static int OverrideCheckUnderTowerEscape(BattleActor actor)
        {
            if (ResolveHeroAiTier(actor) == TIER_VANILLA && !IsOfflineEasyBotHero(actor)) return -1;
            if (ForcedTarget(actor)) return 0;
            Battle battle = actor.OwnerBattle;
            EnsureBattleFresh(battle);
            int idx = GetSlotIndex(actor);
            if (actor.actorInfo.IsDead()) return 0;
            if (_slots[idx].RetreatTowerActorId != 0 && UpdateRetreat(actor, ref _slots[idx])) return 1;
            BattleTeam oppTeam = battle.GetOppositeTeam(actor.Team);
            if (oppTeam == null || oppTeam.Members == null) return 0;

            BattleActor danger = WemobaAiMacroAndBuild.EnemyFountainThreat(actor);
            int nowMs = battle.AccuTime;
            bool aggro = false;
            if (danger == null)
            {
                List<BattleActor> towers = WemobaAiVisionAndDodge.Alive(oppTeam, 5);
                long nearest = long.MaxValue;
                for (int i = 0; i < towers.Count; i++)
                {
                    BattleActor t = towers[i];
                    if (t == null || (t.ActorType != 5 && t.ActorType != 6) ||
                        t.actorInfo == null || t.actorInfo.IsDead()) continue;
                    int range = GetSpecificTowerRangeD4(t, actor);
                    long distance = DistanceSq(actor, t);
                    if (distance > RangeSq((long)range + 8000)) continue;
                    bool targeting = t.AIActorAIVisual != null && t.AIActorAIVisual.GetTarget() == actor;
                    bool covered = HasFriendlyMinionsUnderTower(actor, t, range);
                    // A wave cannot tank away the crystal's protection. Allow
                    // only the same short, healthy hero execution window.
                    if (targeting || (t.ActorType == 6 && !IsBuildingDamageable(actor, t)))
                    {
                        aggro = true;
                        if (_slots[idx].TowerAggroStartMs == 0) _slots[idx].TowerAggroStartMs = nowMs;
                        BattleActor target = actor.AIActorAIVisual == null ? null : actor.AIActorAIVisual.GetTarget();
                        if (covered && !_slots[idx].LostTarget && GetHpPctD4(actor) >= 6500 && nowMs - _slots[idx].TowerAggroStartMs <= 900 &&
                            target != null && target.ActorType == 0 && WemobaAiVisionAndDodge.CanTarget(actor, target) && GetHpPctD4(target) <= 1600) continue;
                    }
                    else if (covered) continue;
                    if (danger == null || distance < nearest || (distance == nearest && t.ActorId < danger.ActorId))
                    {
                        nearest = distance;
                        danger = t;
                    }
                }
            }
            if (!aggro) _slots[idx].TowerAggroStartMs = 0;
            if (danger == null) return 0;
            _slots[idx].InTowerRetreat = true;
            _slots[idx].RetreatTowerActorId = danger.ActorId;
            _slots[idx].NoReengageUntilMs = 0;
            return 1;
        }

        public static int OverrideHeroCondEscape(BevNodeInputParam input)
        {
            if (input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA && !IsOfflineEasyBotHero(owner)) return -1;
            if (ForcedTarget(owner)) return 0;

            if (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanMove()) return 0;

            EnsureBattleFresh(owner.OwnerBattle);
            int nowMs = owner.OwnerBattle.AccuTime;
            int slotIdx = GetSlotIndex(owner);
            if (owner.m_AISystem != null && owner.m_AISystem.m_BevRootNode != null &&
                owner.m_AISystem.m_BevRootNode.GetActiveNode() is BevActionTp) return 0;
            // Some trees evaluate Escape before TP. Do not depend on bTrigger
            // surviving Escape._DoExit or on a nearby enemy hero.
            if (NeedsFountain(owner, tier) && RecallEnabled(owner))
            {
                long homeSq = DistanceSq(owner.actorInfo.Position, owner.actorInfo.m_SpawnPos);
                if (homeSq <= RangeSq(10000) || ReadyToRecall(owner, homeSq)) return 0;
                if (nowMs >= _slots[slotIdx].HomeCooldownUntilMs)
                {
                    _slots[slotIdx].TowerOnlyEscape = false;
                    input.escapeParam.escapeType = Bev_HeroEscapeType.BEVESCAPE_LINE;
                    return 1;
                }
            }
            // A safe route out of the base already owns movement. A fresh
            // reversed lane here would point back at the protected crystal.
            if (_slots[slotIdx].ReturnTowerId != 0 && !input.escapeParam.bTrigger &&
                owner.behavior.logicMovement.state != null &&
                owner.behavior.logicMovement.state.stateId == ActorStateId.Running) return 0;
            if (tier == TIER_VANILLA && !_slots[slotIdx].InTowerRetreat) return -1;
            UpdateBurstHpTracker(ref _slots[slotIdx], owner, nowMs);

            bool building = OverrideCheckUnderTowerEscape(owner) == 1;
            _slots[slotIdx].TowerOnlyEscape = false;

            int atkRange = (owner.AIActorAIVisual != null) ? owner.AIActorAIVisual.GetNormalAttackRange(null) : 25000;
            bool isRanged = (atkRange >= 43000);
            int adv = GetAsymmetricAdvantage(owner);
            int myHpPct = GetHpPctD4(owner);

            int nearEnemies = CountNearbyHeroes(owner, owner.OwnerBattle.GetOppositeTeam(owner.Team), 85000);
            int nearAllies = CountNearbyHeroes(owner, owner.Team, 85000);
            int macroDirType;
            LogicVector3 macroDirPos;
            if (!building && WemobaAiMacroAndBuild.TryGetMacroDirective(owner, out macroDirType, out macroDirPos) && macroDirType == 4)
            {
                input.escapeParam.escapeType = Bev_HeroEscapeType.BEVESCAPE_LINE;
                _slots[slotIdx].InRetreatHysteresis = true;
                return 1;
            }
            int combatAdvantage = nearEnemies > 0 ? WemobaAiMacroAndBuild.EvaluateCombatAdvantageD4(owner, 4000) : 0;
            if (nearAllies <= 1 && nearEnemies >= 2 && combatAdvantage <= -2800 && myHpPct <= 5500)
            {
                input.escapeParam.escapeType = Bev_HeroEscapeType.BEVESCAPE_LINE;
                _slots[slotIdx].EmergencyRetreat = true;
                _slots[slotIdx].InRetreatHysteresis = true;
                return 1;
            }
            bool ttkDisadv = combatAdvantage <= -3800;
            bool outnumberedOrBurst = (nearEnemies > nearAllies) || (_slots[slotIdx].RecentBurstLossPctD4 >= 1800) || ttkDisadv;

            int enterThreshold;
            if (tier == TIER_ENEMY_OPPRESSIVE && adv >= 4)
            {
                enterThreshold = isRanged ? 3500 : 2800;
            }
            else
            {
                enterThreshold = isRanged ? 3200 : 2500;
            }
            if (outnumberedOrBurst)
            {
                enterThreshold += nearEnemies > nearAllies && nearEnemies >= 2 ? 1000 : 600;
            }
            int exitThreshold = enterThreshold + 1000; // +10% Schmitt Trigger hysteresis band

            if (_slots[slotIdx].InRetreatHysteresis)
            {
                bool recovered = nearEnemies <= nearAllies && combatAdvantage > -1800;
                if (_slots[slotIdx].EmergencyRetreat && !recovered) exitThreshold = 6500;
                if (myHpPct >= exitThreshold || nearEnemies == 0)
                {
                    _slots[slotIdx].EmergencyRetreat = false;
                    _slots[slotIdx].InRetreatHysteresis = false;
                }
                else
                {
                    input.escapeParam.escapeType = Bev_HeroEscapeType.BEVESCAPE_LINE;
                    return 1;
                }
            }
            else if (nearEnemies > 0 && myHpPct <= enterThreshold)
            {
                _slots[slotIdx].InRetreatHysteresis = true;
                input.escapeParam.escapeType = Bev_HeroEscapeType.BEVESCAPE_LINE;
                return 1;
            }

            if (building)
            {
                _slots[slotIdx].TowerOnlyEscape = !input.escapeParam.bTrigger;
                input.escapeParam.escapeType = Bev_HeroEscapeType.BEVESCAPE_LINE;
                return 1;
            }
            if (input.escapeParam != null && input.escapeParam.bTrigger)
            {
                return 1;
            }
            return 0;
        }

        internal static bool IsOfflineEasyBotHero(BattleActor actor)
        {
            if (actor == null || actor.ActorType != 0 || actor.OwnerBattle == null || actor.Team == null ||
                actor.actorInfo == null || actor.actorInfo.attrib == null) return false;
            if (LanHooks.ShouldUseAuthoritativeNav()) return false;
            if ((BattleUitls.IsPVEMode() && !actor.OwnerBattle.IsPveMobaMode()) || BattleUitls.IsArenaMode() ||
                actor.OwnerBattle.IsGuideMode() || actor.OwnerBattle.IsPVEHDMode())
            {
                return false;
            }
            if (BattleUitls.IsPlayer(actor) && !actor.OwnerBattle.IsAutoBattle() && !actor.GetPVPMobaHostAI())
            {
                return false;
            }
            if (WemobaSingleplayerCampaign.IsOfflineAllyHandicapAfk(actor.ActorId))
            {
                return false;
            }
            return AIBattleSetting.GetBevAI_LVL() == BevAI_LVL.BevAI_MODE_LVL1;
        }

        private static bool IsTpSkillCastableStrict(BattleActor owner)
        {
            if (owner.actorInfo.behavior == null || owner.actorInfo.behavior.logicMovement == null ||
                owner.mAutoCtrl.IsBreakMoving() || WemobaHeroFixes.IsActorInProtectedSkillCast(owner)) return false;
            LogicState state = owner.actorInfo.behavior.logicMovement.state;
            if (state == null || state.stateId == ActorStateId.Spell || !state.CanSwitchState(ActorStateId.Standing)) return false;
            if (owner.actorInfo.attrib.GetState(ActorStateType.EPSI_CAN_NOT_SPELL_ATTACK))
            {
                return false;
            }
            string failOut = string.Empty;
            if (!owner.BuffCtrl.IsCanCastSkill(ref failOut))
            {
                return false;
            }
            MobaSkill tpSkill = owner.actorInfo.behavior.FindMobaSkillById(ActorAIUtils.GetTpSkillID());
            if (tpSkill == null || tpSkill.skillData == null || tpSkill.skillData.display == null ||
                tpSkill.skillData.iSkillId < 1 || (state is AttackLS && tpSkill.IsPlaying()) ||
                tpSkill.iRestCoolDownFrames > 0)
            {
                return false;
            }
            if (owner.mCommCD != null && owner.mCommCD.IsInCDByCapIndex(tpSkill.skillData.iCapIndex))
            {
                return false;
            }
            return tpSkill.CanCast();
        }

        // Match BevActionTp's quadtree cells, bypassing GetRangeActors' scene-object filter.
        private static List<BattleActor> _recallNearby = new List<BattleActor>(32);

        private static bool RecallEnemyNear(BattleActor owner)
        {
            _recallNearby.Clear();
            owner.OwnerBattle.GetMapQuadTreeMgr().GetRangeActorList(ref _recallNearby,
                owner.actorInfo.Position, owner.AIActorAIVisual.GetVisualRange());
            bool near = false;
            for (int i = 0; i < _recallNearby.Count; ++i)
            {
                BattleActor e = _recallNearby[i];
                if (e == null || (e.ActorType != 0 && e.ActorType != 1) ||
                    e.m_isInvalid || e.actorInfo == null || e.actorInfo.attrib == null || e.actorInfo.RoleData == null ||
                    e.Team == null || owner.Team == null || e.Team.m_TeamType == owner.Team.m_TeamType) continue;
                near = true;
                break;
            }
            _recallNearby.Clear();
            return near;
        }

        private static bool NeedsFountain(BattleActor owner, int tier)
        {
            int hp = GetHpPctD4(owner);
            int gate = tier == TIER_ENEMY_OPPRESSIVE && GetAsymmetricAdvantage(owner) >= 4 ? 3600 : 3400;
            return hp <= gate || (hp <= 4500 && GetMpPctD4(owner) <= 1200);
        }

        private static bool RecallEnabled(BattleActor owner)
        {
            return !owner.OwnerBattle.IsPveMobaMode() && !BattleUitls.IsRANDOMPVP() &&
                !WemobaSurrenderAndModeRules.IsAramMap(BattleServerLogicCtrl.iMapID) &&
                owner.m_AISystem != null && owner.AIActorAIVisual != null && owner.mAutoCtrl != null &&
                owner.m_AISystem.GetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_TP) &&
                TpPermission.CheckBevTomatoOrConfig(owner, Bev_AIAutoControlType.BEV_AUTO_TP);
        }

        private static bool ReadyToRecall(BattleActor owner, long homeSq)
        {
            // After a failed walk, allow TP down to the native XZ cast limit.
            if (homeSq <= WalkHomeSq && (homeSq < FirstTpCastSq ||
                owner.OwnerBattle.AccuTime >= _slots[GetSlotIndex(owner)].HomeCooldownUntilMs)) return false;
            return owner.BuffCtrl != null && owner.BuffCtrl.IsCanMove() &&
                !owner.m_AISystem.IsInBattle() && !IsInDangerForRecall(owner) &&
                !RecallEnemyNear(owner) && IsTpSkillCastableStrict(owner);
        }

        internal static bool CanRecallForBase(BattleActor owner)
        {
            long homeSq = DistanceSq(owner.actorInfo.Position, owner.actorInfo.m_SpawnPos);
            return homeSq > RangeSq(280000) && RecallEnabled(owner) && !ForcedTarget(owner) &&
                ReadyToRecall(owner, homeSq);
        }

        public static int OverrideHeroCondTp(BevNodeInputParam input)
        {
            if (BattleUitls.IsRANDOMPVP() || WemobaSurrenderAndModeRules.IsAramMap(BattleServerLogicCtrl.iMapID)) return 0;
            if (input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            if (owner.OwnerBattle != null && owner.OwnerBattle.IsPveMobaMode()) return 0;
            int tier = ResolveHeroAiTier(owner);
            bool easyBotSafeTp = (tier == TIER_VANILLA) && IsOfflineEasyBotHero(owner);
            if (tier == TIER_VANILLA && !easyBotSafeTp) return -1;
            if (ForcedTarget(owner)) return 0;

            if (!RecallEnabled(owner) || owner.BuffCtrl == null || !owner.BuffCtrl.IsCanMove()) return 0;

            // BevActionTp uses the personal spawn, not the scene HeroPoint1.
            long fountainSq = DistanceSq(owner.actorInfo.Position, owner.actorInfo.m_SpawnPos);
            if (fountainSq <= RangeSq(10000)) return 0;

            // Preserve an active recall channel (ActorStateId.Spell inside BevActionTp) against
            // passive HP regen crossing tpHpGate mid-5s-channel, unless immediate danger appears.
            bool isChannelingTp =
                (owner.m_AISystem != null &&
                 owner.m_AISystem.m_BevRootNode != null &&
                 (owner.m_AISystem.m_BevRootNode.GetActiveNode() is BevActionTp) &&
                 owner.actorInfo != null &&
                 owner.actorInfo.behavior != null &&
                 owner.actorInfo.behavior.logicMovement != null &&
                 owner.actorInfo.behavior.logicMovement.state != null &&
                 owner.actorInfo.behavior.logicMovement.state.stateId == ActorStateId.Spell &&
                 owner.actorInfo.behavior.logicMovement.state.GetSkillLSMethod() != null &&
                 owner.actorInfo.behavior.logicMovement.state.GetSkillLSMethod().IsSkillFlowValid());
            if (isChannelingTp)
            {
                if (IsInDangerForRecall(owner))
                {
                    if (input.escapeParam != null)
                    {
                        input.escapeParam.bTrigger = true;
                        input.escapeParam.escapeType = Bev_HeroEscapeType.BEVESCAPE_LINE;
                    }
                    return 0;
                }
                return 1;
            }

            int macroTpDir;
            LogicVector3 macroTpPos;
            // Never trigger base-defense Recall when already within 28m of own fountain/base (walk out and defend instead!)
            bool baseRecallUrgent = fountainSq > RangeSq(280000) &&
                WemobaAiMacroAndBuild.TryGetMacroDirective(owner, out macroTpDir, out macroTpPos) && (macroTpDir == 2);
            if (!baseRecallUrgent && !NeedsFountain(owner, tier)) return 0;
            EnsureBattleFresh(owner.OwnerBattle);
            if (ReadyToRecall(owner, fountainSq)) return 1;
            if (owner.OwnerBattle.AccuTime < _slots[GetSlotIndex(owner)].HomeCooldownUntilMs) return 0;

            input.escapeParam.bTrigger = true;
            input.escapeParam.escapeType = Bev_HeroEscapeType.BEVESCAPE_LINE;
            return 0;
        }

        private static bool IsInDangerForRecall(BattleActor owner)
        {
            if (owner == null || owner.actorInfo == null || owner.OwnerBattle == null) return false;
            if (WemobaAiMacroAndBuild.IsNearEnemyFountainDanger(owner)) return true;
            if (WemobaAiVisionAndDodge.CountPerceivedEnemiesNear(owner, owner.actorInfo.Position, 75000, 2000) > 0)
            {
                return true;
            }
            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (oppTeam == null || oppTeam.Members == null) return false;
            List<BattleActor> members = oppTeam.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor e = members[i];
                if (e == null || e.actorInfo == null || e.actorInfo.IsDead()) continue;
                int et = (int)e.ActorType;
                if (et == 0) continue; // handled fairly by CountPerceivedEnemiesNear above
                long distSq = DistanceSq(owner, e);
                if (et == 1 && distSq <= RangeSq(55000)) return true;
                if (et == 5 || et == 6)
                {
                    int tr = GetSpecificTowerRangeD4(e, owner);
                    if (distSq <= RangeSq((long)tr + 16000)) return true;
                }
            }
            return false;
        }

        private static int CountNearbyHeroes(BattleActor center, BattleTeam team, int radiusD4)
        {
            if (center == null || center.actorInfo == null || team == null || team.Members == null) return 0;
            if (center.Team != null && team != center.Team)
            {
                return WemobaAiVisionAndDodge.CountPerceivedEnemiesNear(center, center.actorInfo.Position, radiusD4, 1500);
            }
            int cnt = 0;
            List<BattleActor> members = WemobaAiVisionAndDodge.Alive(team, 0);
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor m = members[i];
                if (m != null && m.ActorType == 0 && m.actorInfo != null && !m.actorInfo.IsDead())
                {
                    if (DistanceSq(center, m) <= RangeSq(radiusD4))
                    {
                        cnt++;
                    }
                }
            }
            return cnt;
        }

        // ==================== Module 3: Armor-Mitigated Last-Hit, Power-Play Push & Optimal Skill Level-Up ====================

        // Shared scratch, like _kitePathBuf. MoveByPath consumes the list synchronously.
        internal static readonly List<LogicVector3> EscapePath = new List<LogicVector3>(32);
        private static readonly List<LogicVector3> TowerReturnPath = new List<LogicVector3>(1);
        private static readonly int[] escapeX = new int[1152], escapeZ = new int[1152];

        private struct TowerZone
        {
            public LogicVector3 Center;
            public int Radius;
            public int Id;
        }

        private static readonly List<TowerZone> escapeZones = new List<TowerZone>(12);

        // ClipsVertex compares cross^2 / length^2 with radius^2 without overflowing Int64.
        // A hero already inside may only move monotonically outward.
        private static int BlockingTower(LogicVector3 a, LogicVector3 b)
        {
            int hit = -1;
            long nearest = long.MaxValue;
            for (int i = 0; i < escapeZones.Count; i++)
            {
                TowerZone zone = escapeZones[i];
                LogicVector3 c = zone.Center;
                long d = DistanceSq(a, c);
                long radiusSq = RangeSq(zone.Radius);
                if (d < radiusSq)
                {
                    if (((long)a.x-c.x)*(b.x-a.x) + ((long)a.z-c.z)*(b.z-a.z) >= 0) continue;
                }
                else if (DistanceSq(b, c) >= radiusSq &&
                    !WemobaAuthNavEngine.ClipsVertex(a.x,a.z,b.x,b.z,c.x,c.z,zone.Radius)) continue;
                if (hit < 0 || d < nearest || (d == nearest && zone.Id < escapeZones[hit].Id))
                {
                    hit = i;
                    nearest = d;
                }
            }
            return hit;
        }

        private static bool EscapeLeg(LogicVector3 a, LogicVector3 b, ref long length, out int hit)
        {
            hit = BlockingTower(a, b);
            if (hit >= 0) return false;
            int count;
            bool partial;
            if (!LanHooks.Nav.FindPathD4(a.x, a.z, b.x, b.z, escapeX, escapeZ, escapeX.Length,
                out count, out partial) || partial || count == 0) return false;
            for (int i = 1; i < count; i++)
            {
                LogicVector3 next = new LogicVector3(escapeX[i], a.y, escapeZ[i]);
                hit = BlockingTower(a, next);
                if (hit >= 0 || LanHooks.WallD4(a, next)) return false;
                length += IntSqrt64(DistanceSq(a, next));
                a = next;
            }
            return DistanceSq(a, b) == 0;
        }

        private static LogicVector3 TowerOffset(TowerZone zone, LogicVector3 direction)
        {
            NormalizeXZ(ref direction);
            // RunByPath may advance to the next waypoint within 3m of this one.
            long radius = zone.Radius + 32000L;
            LogicVector3 p = zone.Center;
            p.x += (int)(direction.x * radius / 10000);
            p.z += (int)(direction.z * radius / 10000);
            return LanHooks.ProjectHeroD4(p);
        }

        private static bool EscapeAroundTower(LogicVector3 a, LogicVector3 b, TowerZone zone, int preferred)
        {
            LogicVector3 axis = b - a;
            if (!NormalizeXZ(ref axis)) return false;
            long best = long.MaxValue;
            LogicVector3 first = a, last = a;
            long remaining = DistanceSq(a, b);
            LogicVector3 shift = new LogicVector3((int)((long)axis.x * zone.Radius / 10000), 0,
                (int)((long)axis.z * zone.Radius / 10000));
            for (int i = 0; i < 2; i++)
            {
                int side = i == 0 ? preferred : -preferred;
                LogicVector3 mid = TowerOffset(zone, new LogicVector3(-axis.z * side, 0, axis.x * side));
                // Try a single apex, then two shoulders for near-diameter crossings.
                for (int wide = 0; wide <= 1; wide++)
                {
                    LogicVector3 p = wide == 0 ? mid : LanHooks.ProjectHeroD4(mid - shift);
                    LogicVector3 q = wide == 0 ? mid : LanHooks.ProjectHeroD4(mid + shift);
                    long length = 0;
                    int hit;
                    if (!EscapeLeg(a, p, ref length, out hit) ||
                        (wide != 0 && !EscapeLeg(p, q, ref length, out hit))) continue;
                    if (!EscapeLeg(q, b, ref length, out hit))
                    {
                        // A second tower may block the final leg. Keep a safe
                        // prefix that makes progress and replan at its endpoint.
                        if (best == long.MaxValue && DistanceSq(q, b) < remaining && DistanceSq(a, q) > RangeSq(10000))
                        {
                            first = p;
                            last = q;
                            remaining = DistanceSq(q, b);
                        }
                        continue;
                    }
                    if (length >= best) continue;
                    first = p;
                    last = q;
                    best = length;
                }
            }
            if (best == long.MaxValue && remaining == DistanceSq(a, b)) return false;
            EscapePath.Add(first);
            if (DistanceSq(first, last) != 0) EscapePath.Add(last);
            return best != long.MaxValue;
        }

        private static bool SafeStage(LogicVector3 point)
        {
            for (int i = 0; i < escapeZones.Count; ++i)
                if (DistanceSq(point, escapeZones[i].Center) < RangeSq(escapeZones[i].Radius + 6000)) return false;
            return true;
        }

        internal static List<LogicVector3> SafeEscapePath(BattleActor owner, List<LogicVector3> path)
        {
            BattleTeam enemy = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            // Springs are not in the live-tower cache and can lack HP.
            escapeZones.Clear();
            for (int i = 0; i < enemy.Members.Count; i++)
            {
                BattleActor t = enemy.Members[i];
                if (t == null || t.m_isInvalid || t.actorInfo == null) continue;
                if (t.ActorType != 7 && ((t.ActorType != 5 && t.ActorType != 6) ||
                    !WemobaAiVisionAndDodge.IsActorAliveValid(t))) continue;
                escapeZones.Add(new TowerZone { Center = t.actorInfo.Position, Id = t.ActorId,
                    Radius = t.ActorType == 7 ? 110000 : GetSpecificTowerRangeD4(t, owner) + 8000 });
            }
            if (escapeZones.Count == 0) return path;

            EscapePath.Clear();
            int preferred = (owner.ActorId & 1) == 0 ? 1 : -1;
            LogicVector3 a = owner.actorInfo.Position;
            int hit;
            for (int i = 0; i < escapeZones.Count; i++)
            {
                TowerZone zone = escapeZones[i];
                if (DistanceSq(a, zone.Center) >= RangeSq(zone.Radius)) continue;
                LogicVector3 outward = a - zone.Center;
                if (!NormalizeXZ(ref outward)) outward = owner.actorInfo.m_SpawnPos - a;
                LogicVector3 exit = a;
                long best = long.MaxValue;
                for (int j = 0; j < 5; j++)
                {
                    int side = (j & 1) == 0 ? -preferred : preferred;
                    LogicVector3 dir = j < 3 ? outward : LogicVector3.zero;
                    if (j != 0) dir += new LogicVector3(-outward.z * side, 0, outward.x * side);
                    // A lateral exit from between overlapping zones must be
                    // tangent at the hero, not aimed back across the center.
                    TowerZone origin = zone;
                    if (j >= 3) origin.Center = a;
                    LogicVector3 p = TowerOffset(origin, dir);
                    long length = 0;
                    if (DistanceSq(p, zone.Center) < RangeSq(zone.Radius) ||
                        !EscapeLeg(a, p, ref length, out hit) || length >= best) continue;
                    exit = p;
                    best = length;
                }
                if (best == long.MaxValue)
                {
                    if (EscapePath.Count == 0) StopRun(owner);
                    return EscapePath;
                }
                EscapePath.Add(exit);
                a = exit;
            }

            // Discard lane nodes inside live tower circles and rejoin beyond them.
            for (int i = 0; i < path.Count; i++)
            {
                LogicVector3 b = path[i];
                if (DistanceSq(b, owner.actorInfo.Position) == 0) continue;
                b = LanHooks.ProjectHeroD4(b);
                if (path == TowerReturnPath)
                {
                    // Projection at a wall can move the requested stage back
                    // inside a tower. Step home until the projected point is safe.
                    LogicVector3 home = owner.actorInfo.m_SpawnPos - b;
                    NormalizeXZ(ref home);
                    for (int step = 1; step <= 8 && !SafeStage(b); ++step)
                        b = LanHooks.ProjectHeroD4(path[i] + home * (3 * step));
                    if (!SafeStage(b)) break;
                    path[i] = b;
                }
                long length = 0;
                if (!EscapeLeg(a, b, ref length, out hit))
                {
                    if (hit < 0) break;
                    TowerZone zone = escapeZones[hit];
                    if (DistanceSq(b, zone.Center) < RangeSq(zone.Radius)) continue;
                    if (!EscapeAroundTower(a, b, zone, preferred)) break;
                }
                EscapePath.Add(b);
                a = b;
            }
            if (EscapePath.Count == 0) StopRun(owner);
            return EscapePath;
        }

        private static void FinishWalkHome(BevActionEscape node, BattleActor owner, ref HeroTacticalSlot slot, bool failed)
        {
            StopRun(owner);
            slot.WalkingHome = false;
            slot.HomeEmptyPaths = 0;
            if (failed) slot.HomeCooldownUntilMs = owner.OwnerBattle.AccuTime + 2000;
            node.m_RunningStatus = BevRunningStatus.k_BRS_Finish;
        }

        // This is a hero task. Re-entering Escape replaces the stock reversed
        // lane, but must not renew the time budget or erase a failed route.
        private static void TickWalkHome(BevActionEscape node, BevNodeInputParam input, ref HeroTacticalSlot slot,
            bool needHeal, long homeSq)
        {
            BattleActor owner = input.owner;
            int now = owner.OwnerBattle.AccuTime;
            LogicVector3 here = owner.actorInfo.Position;
            bool start = !slot.WalkingHome;
            if (start)
            {
                slot.WalkingHome = true;
                slot.TowerOnlyEscape = false;
                slot.HomeStartMs = slot.HomeLastMoveMs = slot.HomeRetryMs = now;
                slot.HomeLastPos = here;
                slot.HomeEmptyPaths = 0;
            }
            if (homeSq <= RangeSq(10000) || (needHeal && ReadyToRecall(owner, homeSq)) ||
                (!needHeal && GetHpPctD4(owner) >= 4500))
            {
                FinishWalkHome(node, owner, ref slot, false);
                return;
            }
            if (DistanceSq(here, slot.HomeLastPos) >= RangeSq(4000))
            {
                slot.HomeLastPos = here;
                slot.HomeLastMoveMs = now;
            }
            int stalled = now - slot.HomeLastMoveMs;
            if (now - slot.HomeStartMs >= 20000 || stalled >= 2200)
            {
                FinishWalkHome(node, owner, ref slot, true);
                return;
            }

            // The reversed lane or a safe prefix can finish before this hook.
            // Keep the allied tower/minion stop check closed during backoff.
            bool finished = node.m_RunningStatus == BevRunningStatus.k_BRS_Finish;
            if (!finished && node.m_RunningStatus != BevRunningStatus.k_BRS_Executing) return;
            node.m_LastCheckLineTime = now;
            node.m_RunningStatus = BevRunningStatus.k_BRS_Executing;
            if (owner.BuffCtrl == null || !owner.BuffCtrl.IsCanMove() || owner.mAutoCtrl.IsBreakMoving()) return;
            if (!start && now == node.m_StartTime) StopRun(owner);
            if (now < slot.HomeRetryMs) return;
            LogicMovement movement = owner.behavior.logicMovement;
            if (!start && !finished && stalled < 600 && movement.state != null &&
                movement.state.stateId == ActorStateId.Running) return;

            // One direct request and at most one immediate short step. A
            // synchronous Finish here means MoveEscapePath found no safe leg.
            slot.HomeRetryMs = now + 450;
            for (int attempt = 0; attempt < 2; ++attempt)
            {
                LogicVector3 dest = owner.actorInfo.m_SpawnPos;
                bool flank = slot.HomeEmptyPaths != 0 || stalled >= 1400;
                if (flank)
                {
                    LogicVector3 dir = dest - here;
                    NormalizeXZ(ref dir);
                    int side = (owner.ActorId & 1) == 0 ? 1 : -1;
                    if (slot.HomeEmptyPaths == 2) side = -side;
                    int step = Math.Min(3, IntSqrt64(homeSq) / 10000);
                    dest = here + dir * step + new LogicVector3(dir.z * side, 0, -dir.x * side) * Math.Min(step, 2);
                }
                _kitePathBuf.Clear();
                _kitePathBuf.Add(dest);
                LanHooks.MoveEscapePath(movement, _kitePathBuf, node.OnLeaveFinished, input);
                if (node.m_RunningStatus != BevRunningStatus.k_BRS_Finish)
                {
                    slot.HomeEmptyPaths = 0;
                    return;
                }
                if (++slot.HomeEmptyPaths >= 3)
                {
                    FinishWalkHome(node, owner, ref slot, true);
                    return;
                }
                node.m_RunningStatus = BevRunningStatus.k_BRS_Executing;
                if (flank) return;
            }
        }

        public static void TickEscapeStallRecovery(BevActionEscape node, BevNodeInputParam input)
        {
            if (node == null || input == null || input.owner == null) return;
            BattleActor owner = input.owner;
            if (ForcedTarget(owner))
            {
                node.m_RunningStatus = BevRunningStatus.k_BRS_Finish;
                return;
            }
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA && !IsOfflineEasyBotHero(owner)) return;
            if (owner.OwnerBattle == null || owner.actorInfo == null || owner.actorInfo.IsDead()) return;

            EnsureBattleFresh(owner.OwnerBattle);
            int nowMs = owner.OwnerBattle.AccuTime;
            int slotIdx = GetSlotIndex(owner);
            LogicVector3 myPos = owner.actorInfo.Position;

            LogicVector3 ownSpawn = owner.actorInfo.m_SpawnPos;
            long fDistSq = DistanceSq(myPos, ownSpawn);
            bool needHeal = NeedsFountain(owner, tier);
            if (node.m_HeroEscapeType == Bev_HeroEscapeType.BEVESCAPE_LINE &&
                (needHeal || _slots[slotIdx].WalkingHome) && nowMs >= _slots[slotIdx].HomeCooldownUntilMs &&
                RecallEnabled(owner))
            {
                TickWalkHome(node, input, ref _slots[slotIdx], needHeal, fDistSq);
                return;
            }
            if (node.m_RunningStatus != BevRunningStatus.k_BRS_Executing) return;
            if (_slots[slotIdx].EscapeTrackStartMs != node.m_StartTime)
            {
                _slots[slotIdx].EscapeTrackStartMs = node.m_StartTime;
                _slots[slotIdx].EscapeLastPosX = myPos.x;
                _slots[slotIdx].EscapeLastPosZ = myPos.z;
                _slots[slotIdx].EscapeLastMoveMs = nowMs;
                _slots[slotIdx].EscapeReissueMs = 0;
            }

            if (_slots[slotIdx].TowerOnlyEscape && OverrideCheckUnderTowerEscape(owner) != 1)
            {
                _slots[slotIdx].TowerOnlyEscape = false;
                if (!_slots[slotIdx].InRetreatHysteresis && !input.escapeParam.bTrigger)
                {
                    StopRun(owner);
                    node.m_RunningStatus = BevRunningStatus.k_BRS_Finish;
                    return;
                }
            }

            if (fDistSq <= RangeSq(115000) &&
                CountNearbyHeroes(owner, owner.OwnerBattle.GetOppositeTeam(owner.Team), 100000) == 0)
            {
                node.m_RunningStatus = BevRunningStatus.k_BRS_Finish;
                return;
            }

            long movedDx = (long)myPos.x - (long)_slots[slotIdx].EscapeLastPosX;
            long movedDz = (long)myPos.z - (long)_slots[slotIdx].EscapeLastPosZ;
            if (HorizontalSq(movedDx, movedDz) >= 16000000L) // >= 0.4m moved
            {
                _slots[slotIdx].EscapeLastPosX = myPos.x;
                _slots[slotIdx].EscapeLastPosZ = myPos.z;
                _slots[slotIdx].EscapeLastMoveMs = nowMs;
            }

            if (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanMove())
            {
                _slots[slotIdx].EscapeLastMoveMs = nowMs;
                return;
            }

            bool notRunning = (owner.behavior == null ||
                               owner.behavior.logicMovement == null ||
                               owner.behavior.logicMovement.state == null ||
                               owner.behavior.logicMovement.state.stateId != ActorStateId.Running);
            int stallMs = nowMs - _slots[slotIdx].EscapeLastMoveMs;

            if (stallMs >= 2200)
            {
                node.m_RunningStatus = BevRunningStatus.k_BRS_Finish;
                return;
            }

            if (((notRunning && nowMs - node.m_StartTime >= 250) || stallMs >= 800) &&
                nowMs - _slots[slotIdx].EscapeReissueMs >= 450 &&
                owner.behavior != null && owner.behavior.logicMovement != null)
            {
                // Compute deterministic pure-D4 retreat vector: away from nearest enemy tower blended with home fountain
                LogicVector3 awayTower = LogicVector3.zero;
                BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
                if (oppTeam != null && oppTeam.Members != null)
                {
                    BattleActor nearestTower = null;
                    long bestTowerSq = RangeSq(150000);
                    List<BattleActor> enemies = WemobaAiVisionAndDodge.Alive(oppTeam, 5);
                    for (int i = 0; i < enemies.Count; i++)
                    {
                        BattleActor t = enemies[i];
                        if (t == null || (t.ActorType != 5 && t.ActorType != 6) || t.actorInfo == null || t.actorInfo.IsDead()) continue;
                        long towerSq = DistanceSq(owner, t);
                        if (towerSq < bestTowerSq)
                        {
                            bestTowerSq = towerSq;
                            nearestTower = t;
                        }
                    }
                    if (nearestTower != null)
                    {
                        awayTower = myPos - nearestTower.actorInfo.Position;
                    }
                }

                LogicVector3 toHome = ownSpawn - myPos;
                bool hasTower = NormalizeXZ(ref awayTower);
                bool hasHome = NormalizeXZ(ref toHome);
                LogicVector3 dir;
                if (hasTower && hasHome)
                {
                    dir = (awayTower * 6 + toHome * 4) / 10;
                }
                else if (hasTower)
                {
                    dir = awayTower;
                }
                else
                {
                    dir = toHome;
                }
                if (NormalizeXZ(ref dir))
                {
                    // Reissuing the same fountain waypoint can starve the tower escape path.
                    if (stallMs >= 1400)
                    {
                        int side = (owner.ActorId & 1) == 0 ? 1 : -1;
                        dir = new LogicVector3(dir.x / 2 + side * dir.z, 0, dir.z / 2 - side * dir.x);
                        NormalizeXZ(ref dir);
                    }
                    LogicVector3 dest = myPos + (dir * 95000 / 10000);
                    dest.y = myPos.y;
                    _kitePathBuf.Clear();
                    _kitePathBuf.Add(myPos);
                    _kitePathBuf.Add(dest);
                    LanHooks.MoveEscapePath(owner.behavior.logicMovement, _kitePathBuf, node.OnLeaveFinished, input);
                    _slots[slotIdx].EscapeReissueMs = nowMs;
                }
            }
        }

        internal static bool ReturningToTower(BattleActor owner)
        {
            return _slots[GetSlotIndex(owner)].ReturnTowerId != 0;
        }

        private static bool TickTowerReturn(BattleActor owner, ref HeroTacticalSlot slot, int now)
        {
            AISystem ai = owner.m_AISystem;
            ActorAIVisual visual = owner.AIActorAIVisual;
            if (ai == null || ai.m_BevRootNode == null || ai.m_BevTreeInputData == null || visual == null ||
                ai.GetAIAutoHostMode() == Bev_AIAutoHostMode.BEV_SEMI_AUTO || owner.IsCmdMoving() ||
                !owner.BuffCtrl.IsCanMove() || SoftControlled(owner) || WemobaHeroFixes.IsActorInProtectedSkillCast(owner))
                return false;
            BevNode active = ai.m_BevRootNode.GetActiveNode();
            if (active != null && !(active is BevActionSeekPath || active is BevActionPvp5v5SeekPath ||
                active is BevActionStand || active is BevActionSeekTarget || active is BevActionPveSeekPath)) return false;
            LogicState state = owner.behavior.logicMovement.state;
            if (state == null || state.stateId == ActorStateId.Spell || state.stateId == ActorStateId.RunAttack) return false;

            BattleActor target = visual.GetTarget();
            if (WemobaAiVisionAndDodge.CanTarget(owner, target) && DistanceSq(owner, target) <= RangeSq(visual.GetVisualRange()) &&
                (target.ActorType < 4 || target.ActorType > 7 || IsBuildingDamageable(owner, target))) return false;

            BattleActor crystal = WemobaAiMacroAndBuild.FindTeamBase(owner.OwnerBattle.GetOppositeTeam(owner.Team));
            if (crystal == null || IsBuildingDamageable(owner, crystal)) return false;
            LogicVector3 here = owner.actorInfo.Position;
            if (now < slot.ReturnCooldownUntilMs) return false;
            BattleActor tower = slot.ReturnTowerId == 0 ? null : owner.OwnerBattle.ActorManager.GetActorById(slot.ReturnTowerId);
            bool start = tower == null || !IsBuildingDamageable(owner, tower);
            if (start)
            {
                AIMapPathSystem sys = owner.OwnerBattle.GetAIMapPathSystem();
                if (sys == null || sys.m_MobaPathList == null) return false;
                int pid = active is BevActionPvp5v5SeekPath ?
                    (owner.Team.m_TeamType == BattleTeamType.TeamType_Red ? 8 : 7) : owner.GetMobaPathID();
                List<LogicVector3> path = sys.GetMobaSeekPath(pid);
                bool nearEnd = DistanceSq(owner, crystal) <= RangeSq(180000) ||
                    (path != null && path.Count >= 2 && DistanceSq(here, path[path.Count - 1]) <= RangeSq(140000));
                if (!nearEnd && now < slot.NextTowerScanMs) return false;
                slot.NextTowerScanMs = now + 600;
                tower = WemobaAiMacroAndBuild.FindReturnTower(owner, crystal, nearEnd, out slot.TowerStage);
                if (tower == null) return false;

                HoldLane(owner, ref slot, false);
                slot.ReturnTowerId = tower.ActorId;
                slot.RetreatTowerActorId = slot.NoReengageUntilMs = slot.TowerAggroStartMs = 0;
                slot.InTowerRetreat = slot.TowerOnlyEscape = false;
                slot.ReturnStartMs = now;
                slot.ReturnPhase = slot.DetourUntilMs = 0;
            }
            if (target != null) visual.UnLockTarget();
            long stageSq = DistanceSq(here, slot.TowerStage);
            if (stageSq <= RangeSq(10000))
            {
                StopRun(owner);
                if (!HasFriendlyMinionsUnderTower(owner, tower, GetSpecificTowerRangeD4(tower, owner)))
                    slot.RetreatTowerActorId = tower.ActorId;
                return false;
            }

            // Even phases approach the stage. Each odd phase spends one
            // flank, followed by another approach before judging that flank.
            HoldLane(owner, ref slot, true);
            if (!start)
            {
                bool lateral = (slot.ReturnPhase & 1) != 0;
                if (!lateral && stageSq <= RangeSq(IntSqrt64(slot.ReturnBestSq) - 15000))
                {
                    slot.ReturnBestSq = stageSq;
                    slot.RunSinceMs = now;
                    slot.ReturnPhase = 0;
                }
                bool stalled = now - slot.RunSinceMs >= (state.stateId == ActorStateId.Running ? 1200 : 200);
                if (now - slot.ReturnStartMs >= 12000 || (stalled && slot.ReturnPhase == 4))
                {
                    StopRun(owner);
                    HoldLane(owner, ref slot, false);
                    slot.ReturnTowerId = slot.RunSinceMs = 0;
                    slot.ReturnCooldownUntilMs = now + 2000;
                    return false;
                }
                if (!stalled) return true;
                ++slot.ReturnPhase;
                if ((slot.ReturnPhase & 1) != 0)
                {
                    LogicVector3 dir = slot.TowerStage - here;
                    NormalizeXZ(ref dir);
                    int side = (owner.ActorId & 1) == 0 ? 1 : -1;
                    if (slot.ReturnPhase == 3) side = -side;
                    _kitePathBuf.Clear();
                    _kitePathBuf.Add(here + new LogicVector3(dir.z * side, 0, -dir.x * side) * 3);
                    LanHooks.MoveEscapePath(owner.behavior.logicMovement, _kitePathBuf,
                        owner.behavior.logicMovement.SetStand, ai.m_BevTreeInputData);
                    slot.RunSinceMs = now;
                    return true;
                }
            }
            slot.RunSinceMs = now;
            TowerReturnPath.Clear();
            TowerReturnPath.Add(slot.TowerStage);
            LanHooks.MoveEscapePath(owner.behavior.logicMovement, TowerReturnPath,
                owner.behavior.logicMovement.SetStand, ai.m_BevTreeInputData);
            slot.TowerStage = TowerReturnPath[0];
            if (start) slot.ReturnBestSq = DistanceSq(here, slot.TowerStage);
            return true;
        }

        // RunToPositon.FrameTick is empty. A stopped agent can stay in RunLS
        // across successive 200ms SeekTarget entries. Measure net XZ progress
        // across those entries, including short alternating movement requests.
        private static bool RecoverBlockedRun(BattleActor owner, int now, ref HeroTacticalSlot slot)
        {
            if (owner.behavior == null || owner.behavior.logicMovement == null ||
                owner.behavior.logicMovement.state == null ||
                owner.behavior.logicMovement.state.stateId != ActorStateId.Running ||
                owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanMove() ||
                owner.m_AISystem == null || owner.m_AISystem.m_BevRootNode == null ||
                owner.IsCmdMoving() || IsHeroInEscapeNode(owner) ||
                WemobaHeroFixes.IsActorInProtectedSkillCast(owner))
            {
                slot.RunSinceMs = slot.DetourUntilMs = 0;
                return false;
            }
            if (now < slot.DetourUntilMs) return true;
            LogicVector3 here = owner.actorInfo.Position;
            if (slot.RunSinceMs == 0 || DistanceSq(here, slot.RunOrigin) >= RangeSq(6500))
            {
                slot.RunOrigin = here;
                slot.RunSinceMs = now;
                return false;
            }
            if (now - slot.RunSinceMs < 1200) return false;

            // Stop the stale request. Try alternate flanks then back away.
            // Use the normal path driver so collisions and wall constraints still apply.
            BevNode active = owner.m_AISystem.m_BevRootNode.GetActiveNode();
            BevActionSeekPath lane = active as BevActionSeekPath;
            LogicVector3 dir = owner.actorInfo.Transform.faceToD4;
            if (!NormalizeXZ(ref dir)) dir = new LogicVector3(0, 0, 10000);
            int side = ((owner.ActorId & 1) == 0) ? 1 : -1;
            int attempt = slot.DetourIndex;
            slot.DetourIndex = (attempt + 1) % 3;
            if (attempt == 1) side = -side;
            LogicVector3 step = attempt == 2 ? new LogicVector3(-dir.x, 0, -dir.z)
                : new LogicVector3(dir.z * side, 0, -dir.x * side);
            if (BlocksAdvance(owner, here + step * 2)) return false;
            owner.behavior.logicMovement.SetStand();
            _kitePathBuf.Clear();
            _kitePathBuf.Add(here);
            _kitePathBuf.Add(here + step * 2);
            if (lane != null)
                owner.behavior.logicMovement.MoveByPath(_kitePathBuf, lane.OnLeaveFinished);
            else if (active is BevActionPvp5v5SeekPath)
                owner.behavior.logicMovement.MoveByPath(_kitePathBuf, ((BevActionPvp5v5SeekPath)active).OnLeaveFinished);
            else
                owner.behavior.logicMovement.MoveByPath(_kitePathBuf, null);
            slot.RunSinceMs = 0;
            slot.DetourUntilMs = now + 450;
            slot.LastKiteMs = now;
            return true;
        }

        public static int OverrideHeroCondSeekTarget(BevHeroCondSeekTarget cond, BevNodeInputParam input)
        {
            if (cond == null || input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            if (ForcedTarget(owner)) return -1;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA && !IsOfflineEasyBotHero(owner)) return -1;
            EnsureBattleFresh(owner.OwnerBattle);
            if (_slots[GetSlotIndex(owner)].InTowerRetreat || owner.OwnerBattle.AccuTime < _slots[GetSlotIndex(owner)].DetourUntilMs) return 0;
            if (tier == TIER_VANILLA) return -1;

            if (owner.AIActorAIVisual == null || !WemobaAiVisionAndDodge.CanTarget(owner, owner.AIActorAIVisual.GetTarget())) return -1;
            BattleActor target = owner.AIActorAIVisual.GetTarget();
            if (target != null && BlocksAdvance(owner, target.GetPosition())) return 0;
            if (target == null || (target.ActorType != 2 && target.ActorType != 3) ||
                target.Team.m_TeamType != BattleTeamType.TeamType_White)
            {
                return -1;
            }

            if (!cond.CheckBevTomatoOrConfig(owner, Bev_AIAutoControlType.BEV_AUTO_SEEKTARGET)) return 0;
            if (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanMove()) return 0;

            // Force ranged/lane AI to walk INSIDE the neutral camp leash radius and around pit walls before stopping to attack!
            if (!IsInsideJungleLeashSafeZone(owner, target))
            {
                return 1;
            }
            return -1;
        }

        private static bool SoftControlled(BattleActor owner)
        {
            return owner.mTomatoMgr.HasTomato(Moba.Tomato.TomatoDef.Charm) ||
                owner.mTomatoMgr.HasTomato(Moba.Tomato.TomatoDef.Fear) ||
                owner.mTomatoMgr.HasTomato(Moba.Tomato.TomatoDef.Escape);
        }

        private static void CheckInvulnerableTarget(ActorAIVisual visual, ref HeroTacticalSlot slot)
        {
            BattleActor target = visual.GetTarget();
            if (target == null || target.ActorType != 0 || !target.IsInWuDi()) return;
            slot.InvulnerableTargetId = target.ActorId;
            slot.LostTarget = true;
            slot.SteppedBack = false;
            visual.UnLockTarget();
        }

        // Foundation runs even while a running attack/seek/debuff node has disabled vision.
        private static void RecoverVision(BattleActor owner, ref HeroTacticalSlot slot, int now)
        {
            AISystem ai = owner.m_AISystem;
            ActorAIVisual visual = owner.AIActorAIVisual;
            if (visual == null || ai == null || ai.m_BevRootNode == null || ai.m_BevTreeInputData == null ||
                ai.GetAIAutoHostMode() == Bev_AIAutoHostMode.BEV_SEMI_AUTO) return;
            CheckInvulnerableTarget(visual, ref slot);
            bool refresh = slot.ResumeAfterStasis || slot.LostTarget;
            if (slot.InvulnerableTargetId != 0)
            {
                BattleActor old = owner.OwnerBattle.ActorManager.GetActorById(slot.InvulnerableTargetId);
                if (!WemobaAiVisionAndDodge.IsActorAliveValid(old) || !old.IsInWuDi())
                {
                    slot.InvulnerableTargetId = 0;
                    slot.LostTarget = refresh = true;
                }
            }
            bool idle = !WemobaAiVisionAndDodge.CanTarget(owner, visual.GetTarget());
            bool tower = (refresh || idle || slot.InvulnerableTargetId != 0) && OverrideCheckUnderTowerEscape(owner) == 1;
            if (!refresh && !tower && slot.InvulnerableTargetId == 0) return;
            LogicState state = owner.behavior.logicMovement.state;
            if (state == null || !owner.BuffCtrl.IsCanMove() || SoftControlled(owner) || owner.IsCmdMoving() ||
                state.stateId == ActorStateId.Spell || state.stateId == ActorStateId.RunAttack ||
                WemobaHeroFixes.IsActorInProtectedSkillCast(owner)) return;

            BevNode active = ai.m_BevRootNode.GetActiveNode();
            if (IsHeroInEscapeNode(owner) && !slot.ResumeAfterStasis) return;
            if (refresh || tower)
            {
                ai.m_BevRootNode.Transition(ai.m_BevTreeInputData);
                if (active is BevActionNormalSkill || active is BevActionSkill)
                    ai.SetCastSkillState(Bev_SkillCastState.BEVSKILL_CAST_ALL_FINISHED);
                if (state.stateId == ActorStateId.Attacking && state.GetSkillLSMethod() != null &&
                    !state.GetSkillLSMethod().IsSkillFlowValid())
                    owner.behavior.logicMovement.SetStand();
                ai.SetGankFinished();
                ai.SetGrindBloodParamParam(false, null);
                ai.SetLastHitParam(false, null);
                ai.EnableVisual(true);
                if (idle) visual.UnLockTarget();
                slot.HoldAaUntilMs = slot.DetourUntilMs = slot.RunSinceMs = 0;
                slot.LastVisionEvalMs = slot.LastTargetSwitchMs = now - 2000;
                visual.UpdateVision();
                slot.ResumeAfterStasis = slot.LostTarget = false;
            }
            // One short step home while there is no alternative. Stand only stops on entry.
            if (!tower && slot.InvulnerableTargetId != 0 && !slot.SteppedBack &&
                !refresh && active is BevActionStand && !WemobaAiVisionAndDodge.CanTarget(owner, visual.GetTarget()))
            {
                LogicVector3 pos = owner.actorInfo.Position;
                LogicVector3 home = owner.actorInfo.m_SpawnPos - pos;
                if (!NormalizeXZ(ref home)) return;
                LogicVector3 dest = pos + home * 2;
                if (BlocksAdvance(owner, dest)) return;
                _kitePathBuf.Clear();
                _kitePathBuf.Add(pos);
                _kitePathBuf.Add(dest);
                owner.behavior.logicMovement.MoveByPath(_kitePathBuf, null);
                slot.SteppedBack = true;
            }
        }

        public static bool InterceptHeroFoundationUpdate(ActorAIHeroFoundtion found)
        {
            if (found == null || found.m_Owner == null) return false;
            BattleActor owner = found.m_Owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA && !IsOfflineEasyBotHero(owner)) return false;

            EnsureBattleFresh(owner.OwnerBattle);
            int nowMs = owner.OwnerBattle.AccuTime;
            int slotIdx = GetSlotIndex(owner);
            if (ForcedTarget(owner))
            {
                HoldLane(owner, ref _slots[slotIdx], false);
                _slots[slotIdx].ReturnTowerId = 0;
                _slots[slotIdx].DetourUntilMs = _slots[slotIdx].RunSinceMs = 0;
                return true;
            }
            // Recall does not increment DeathNum. Drop field retreat/escape
            // state on arrival, before GuardLane can suppress the lane again.
            bool atSpawn = !owner.actorInfo.IsDead() &&
                DistanceSq(owner.actorInfo.Position, owner.actorInfo.m_SpawnPos) <= RangeSq(10000);
            if (atSpawn && !_slots[slotIdx].AtSpawn)
            {
                HoldLane(owner, ref _slots[slotIdx], false);
                _slots[slotIdx] = new HeroTacticalSlot { ActorId = owner.ActorId, DeathCount = _slots[slotIdx].DeathCount };
            }
            _slots[slotIdx].AtSpawn = atSpawn;
            if (!owner.actorInfo.IsDead() && owner.IsInWuDi() && owner.behavior != null && owner.behavior.HasBuff(30000017))
            {
                _slots[slotIdx].ResumeAfterStasis = true;
                return true;
            }
            // Foundation runs before the tree. Never replace a live escape
            // callback or interrupt TP while its skill flow is channeling.
            if (owner.m_AISystem != null && owner.m_AISystem.m_BevRootNode != null)
            {
                BevNode activeNode = owner.m_AISystem.m_BevRootNode.GetActiveNode();
                if (_slots[slotIdx].WalkingHome && (activeNode is BevActionTp ||
                    (!(activeNode is BevActionEscape) && GetHpPctD4(owner) >= 4500 && !NeedsFountain(owner, tier))))
                    _slots[slotIdx].WalkingHome = false;
                if (activeNode is BevActionTp || activeNode is BevActionEscape)
                {
                    if (_slots[slotIdx].ReturnTowerId != 0)
                    {
                        _slots[slotIdx].ReturnTowerId = 0;
                        HoldLane(owner, ref _slots[slotIdx], false);
                    }
                    return true;
                }
            }
            if (!owner.actorInfo.IsDead() && owner.BuffCtrl != null && owner.behavior != null &&
                owner.behavior.logicMovement != null)
            {
                if (!atSpawn && !(NeedsFountain(owner, tier) && RecallEnabled(owner)) &&
                    TickTowerReturn(owner, ref _slots[slotIdx], nowMs)) return true;
                if (_slots[slotIdx].ReturnTowerId != 0)
                {
                    HoldLane(owner, ref _slots[slotIdx], false);
                    _slots[slotIdx].ReturnTowerId = _slots[slotIdx].RunSinceMs = 0;
                }
                RecoverVision(owner, ref _slots[slotIdx], nowMs);
            }
            if ((tier != TIER_VANILLA || _slots[slotIdx].HeldSeekPath || _slots[slotIdx].InTowerRetreat) && !owner.actorInfo.IsDead())
                GuardLane(owner, ref _slots[slotIdx]);
            if (owner.actorInfo.IsDead() || owner.BuffCtrl == null ||
                owner.BuffCtrl.IsInDebuff() || SoftControlled(owner))
            {
                _slots[slotIdx].RunSinceMs = _slots[slotIdx].DetourUntilMs = 0;
                return tier != TIER_VANILLA;
            }
            if (_slots[slotIdx].TowerOnlyEscape && (owner.m_AISystem == null ||
                owner.m_AISystem.m_BevRootNode == null ||
                !(owner.m_AISystem.m_BevRootNode.GetActiveNode() is BevActionEscape)))
                _slots[slotIdx].TowerOnlyEscape = false;
            if (_slots[slotIdx].InTowerRetreat || _slots[slotIdx].TowerOnlyEscape ||
                _slots[slotIdx].ResumeAfterStasis || _slots[slotIdx].LostTarget) return true;
            // A sideways detour can keep resetting a displacement-based stall timer.
            // Give the lane walk exclusive recovery while leaving a safe fountain.
            if (TickFountainDeparture(owner, ref _slots[slotIdx], nowMs)) return true;
            if (RecoverBlockedRun(owner, nowMs, ref _slots[slotIdx])) return true;
            if (owner.AIActorAIVisual != null && owner.AIActorAIVisual.GetTarget() == null &&
                owner.m_AISystem != null && owner.m_AISystem.m_BevRootNode != null &&
                owner.BuffCtrl.IsCanMove() && !owner.IsCmdMoving() && nowMs - _slots[slotIdx].LastKiteMs >= 600)
            {
                BevNode active = owner.m_AISystem.m_BevRootNode.GetActiveNode();
                BevActionSeekPath walk = active as BevActionSeekPath;
                int directive;
                LogicVector3 dest;
                if ((walk != null || active is BevActionStand || active is BevActionPvp5v5SeekPath) &&
                    WemobaAiMacroAndBuild.TryGetMacroDirective(owner, out directive, out dest) &&
                    directive == WemobaAiMacroAndBuild.DIRECTIVE_DEFEND_BARON &&
                    DistanceSq(owner.actorInfo.Position, dest) > RangeSq(40000) && !BlocksAdvance(owner, dest))
                {
                    _kitePathBuf.Clear();
                    _kitePathBuf.Add(owner.actorInfo.Position);
                    _kitePathBuf.Add(dest);
                    if (walk != null) owner.behavior.logicMovement.MoveByPath(_kitePathBuf, walk.OnLeaveFinished);
                    else if (active is BevActionPvp5v5SeekPath)
                        owner.behavior.logicMovement.MoveByPath(_kitePathBuf, ((BevActionPvp5v5SeekPath)active).OnLeaveFinished);
                    else owner.behavior.logicMovement.MoveByPath(_kitePathBuf, null);
                    _slots[slotIdx].LastKiteMs = nowMs;
                    return true;
                }
            }
            if (tier == TIER_VANILLA) return false;

            bool isEscaping = IsHeroInEscapeNode(owner);

            // SmartAiV3: 15Hz fair team belief update + projectile/AOE sidestep dodge + summoner spell brain
            WemobaAiVisionAndDodge.TickTeamBeliefs(owner.OwnerBattle);
            int estDmg = 0;
            bool imminentLethal = WemobaAiVisionAndDodge.IsImminentLethalHit(owner, 150, out estDmg);
            BattleActor curVisTarget = (owner.AIActorAIVisual != null) ? owner.AIActorAIVisual.GetTarget() : null;
            if (WemobaAiSkillAndSummoner.TickSummonerSpellBrain(owner, curVisTarget, tier, imminentLethal, estDmg))
            {
                return true;
            }
            LogicVector3 dodgeDest;
            bool isLethalThreat;
            // NEVER overwrite BevActionEscape's MoveByPath(..., OnLeaveFinished) with a null-callback dodge!
            if (!isEscaping && owner.BuffCtrl.IsCanMove() && owner.behavior != null && owner.behavior.logicMovement != null &&
                WemobaAiVisionAndDodge.TryComputeSkillshotDodge(owner, tier, out dodgeDest, out isLethalThreat) &&
                !BlocksAdvance(owner, dodgeDest))
            {
                _kitePathBuf.Clear();
                _kitePathBuf.Add(owner.actorInfo.Position);
                _kitePathBuf.Add(dodgeDest);
                owner.behavior.logicMovement.MoveByPath(_kitePathBuf, null);
                _slots[slotIdx].LastKiteMs = nowMs;
                return true;
            }

            // 1. Armor-mitigated last-hit + 340ms hold-AA freeze window for impending last-hits
            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (!IsLaneBaron(curVisTarget) && ((owner.OwnerBattle.FrameCount + owner.ActorId) & 1) == 0 &&
                oppTeam != null && oppTeam.Members != null && owner.AIActorAIVisual != null)
            {
                int lastHitRadius = owner.GetAIBattleConfig().Get_AILastHitRadius();
                int atkRange = owner.AIActorAIVisual.GetNormalAttackRange(null);
                if (lastHitRadius < atkRange + 15000) lastHitRadius = atkRange + 15000;

                BattleActor killableMinion = null;
                int lowestHp = int.MaxValue;
                bool hasSoonKillableMinion = false;

                List<BattleActor> members = WemobaAiVisionAndDodge.Alive(oppTeam, 1);
                for (int i = 0; i < members.Count; i++)
                {
                    BattleActor m = members[i];
                    if (m == null || m.ActorType != 1 || !WemobaAiVisionAndDodge.CanTarget(owner, m)) continue;
                    if (DistanceSq(owner, m) > RangeSq(lastHitRadius)) continue;

                    int mHp = m.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                    int realAa = EstArmorMitigatedAA(owner, m);
                    if (mHp > 0 && mHp <= realAa)
                    {
                        if (mHp < lowestHp)
                        {
                            lowestHp = mHp;
                            killableMinion = m;
                        }
                    }
                    else if (mHp > realAa && (long)mHp * 100L <= (long)realAa * 175L)
                    {
                        hasSoonKillableMinion = true;
                    }
                }

                if (killableMinion != null)
                {
                    _slots[slotIdx].HoldAaUntilMs = 0;
                    owner.m_AISystem.SetLastHitParam(true, killableMinion);
                    return true;
                }
                else if (hasSoonKillableMinion && CountNearbyHeroes(owner, oppTeam, 75000) == 0)
                {
                    _slots[slotIdx].HoldAaUntilMs = nowMs + 340;
                }
                else
                {
                    _slots[slotIdx].HoldAaUntilMs = 0;
                }
            }

            if (IsLaneBaron(curVisTarget) && WemobaAiVisionAndDodge.CanTarget(owner, curVisTarget))
            {
                owner.m_AISystem.SetGrindBloodParamParam(true, curVisTarget);
                return true;
            }

            // 2. GrindBlood trigger WITHOUT locking nearest front-line tank for 2000ms!
            // BUG-AI-01 FIX: also allow non-hero waveclear/jungle/dragon target into grindBloodParam so OverrideHeroCondSkill is reachable
            if (owner.m_AISystem != null && !owner.m_AISystem.GetBevLGrindBloodParam().bTrigger && owner.AIActorAIVisual != null)
            {
                BattleActor curTarget = curVisTarget;
                BattleActor pokeTarget = curTarget;
                if (curTarget == null || curTarget.ActorType != 0 || !WemobaAiVisionAndDodge.CanTarget(owner, curTarget))
                {
                    // Offset the enemy roster scan and idle macro work from last hits.
                    // Bound deferral if a batched driver skips the assigned parity.
                    int elapsed = nowMs - _slots[slotIdx].LastPokeScanMs;
                    if (((owner.OwnerBattle.FrameCount + slotIdx) & 1) == 0 && elapsed < 200) return true;
                    _slots[slotIdx].LastPokeScanMs = nowMs;
                    // Stock GetVisualNearestHero uses local player preferences and scene-object validity.
                    pokeTarget = null;
                    long nearest = RangeSq(owner.AIActorAIVisual.GetVisualRange());
                    List<BattleActor> heroes = WemobaAiVisionAndDodge.Alive(owner.OwnerBattle.GetOppositeTeam(owner.Team), 0);
                    for (int i = 0; i < heroes.Count; ++i)
                    {
                        BattleActor hero = heroes[i];
                        if (!WemobaAiVisionAndDodge.CanTarget(owner, hero) || hero.GetPassiveAI()) continue;
                        long d = DistanceSq(owner, hero);
                        if (d > nearest || (d == nearest && pokeTarget != null && hero.ActorId >= pokeTarget.ActorId)) continue;
                        nearest = d;
                        pokeTarget = hero;
                    }
                }
                if (pokeTarget == null && curTarget != null &&
                    (curTarget.ActorType == 1 || curTarget.ActorType == 2 || curTarget.ActorType == 3) &&
                    WemobaAiVisionAndDodge.CanTarget(owner, curTarget))
                {
                    pokeTarget = curTarget;
                }
                if (pokeTarget != null)
                {
                    int mpPct = GetMpPctD4(owner);
                    int mpMin = owner.GetAIBattleConfig().Get_AIGrindBloodMpMin();
                    if (mpPct >= mpMin || DistanceSq(owner, pokeTarget) <= RangeSq(found.GetGrindBloodMaxDistance()))
                    {
                        owner.m_AISystem.SetGrindBloodParamParam(true, pokeTarget);
                    }
                }
                else if (!isEscaping && owner.BuffCtrl.IsCanMove() && owner.behavior != null && owner.behavior.logicMovement != null &&
                         (nowMs < _slots[slotIdx].LastKiteMs || (nowMs - _slots[slotIdx].LastKiteMs >= 600)))
                {
                    // Idle out-of-combat: consume team macro DIRECTIVE_CONTEST_DRAGON(3) directly;
                    // for DIRECTIVE_GATHER_PUSH(1) let lane SeekPath walk along the lane (SetMobaPathID already swapped)
                    // and only step toward macroPos when already within 18m AND not marching past an unbroken enemy tower!
                    int macroDir;
                    LogicVector3 macroPos;
                    if (WemobaAiMacroAndBuild.TryGetMacroDirective(owner, out macroDir, out macroPos) &&
                        !BlocksAdvance(owner, macroPos))
                    {
                        if (macroDir == WemobaAiMacroAndBuild.DIRECTIVE_CONTEST_DRAGON)
                        {
                            if (DistanceSq(owner.actorInfo.Position, macroPos) > RangeSq(40000))
                            {
                                _kitePathBuf.Clear();
                                _kitePathBuf.Add(owner.actorInfo.Position);
                                _kitePathBuf.Add(macroPos);
                                owner.behavior.logicMovement.MoveByPath(_kitePathBuf, null);
                                _slots[slotIdx].LastKiteMs = nowMs;
                            }
                        }
                        else if (macroDir == WemobaAiMacroAndBuild.DIRECTIVE_GATHER_PUSH)
                        {
                            long macroSq = DistanceSq(owner.actorInfo.Position, macroPos);
                            if (macroSq > RangeSq(40000) && macroSq <= RangeSq(160000) && OverrideCheckUnderTowerEscape(owner) != 1)
                            {
                                _kitePathBuf.Clear();
                                _kitePathBuf.Add(owner.actorInfo.Position);
                                _kitePathBuf.Add(macroPos);
                                owner.behavior.logicMovement.MoveByPath(_kitePathBuf, null);
                                _slots[slotIdx].LastKiteMs = nowMs;
                            }
                        }
                    }
                }
            }
            return true;
        }

        private static List<LogicVector3> EnsureValidHeroSeekPath(BattleActor owner)
        {
            if (owner == null || owner.OwnerBattle == null || owner.Team == null) return null;
            AIMapPathSystem pathSys = owner.OwnerBattle.GetAIMapPathSystem();
            if (pathSys == null) return null;

            int curPid = owner.GetMobaPathID();
            List<LogicVector3> curPath = pathSys.GetMobaSeekPath(curPid);
            if (curPath != null && curPath.Count >= 2)
            {
                return curPath;
            }

            // Heal invalid/missing MobaPathID deterministically from team cache or canonical map paths
            List<int> cached = null;
            if (pathSys.m_PvcSeekPathCache != null &&
                pathSys.m_PvcSeekPathCache.TryGetValue(owner.Team.m_TeamType, out cached) &&
                cached != null && cached.Count > 0)
            {
                int pick = cached[Math.Abs(owner.ActorId) % cached.Count];
                List<LogicVector3> p = pathSys.GetMobaSeekPath(pick);
                if (p != null && p.Count >= 2)
                {
                    owner.SetMobaPathID(pick);
                    return p;
                }
            }

            bool red = owner.Team.m_TeamType == BattleTeamType.TeamType_Red;
            int map = BattleServerLogicCtrl.iMapID;
            int[] fallbackIds = (map == 1 || map == 3)
                ? (red ? new int[] { 3, 4 } : new int[] { 1, 2 })
                : (red ? new int[] { 8, 3, 4 } : new int[] { 7, 6, 1 });
            int startOff = Math.Abs(owner.ActorId) % fallbackIds.Length;
            for (int i = 0; i < fallbackIds.Length; i++)
            {
                int pid = fallbackIds[(startOff + i) % fallbackIds.Length];
                List<LogicVector3> p = pathSys.GetMobaSeekPath(pid);
                if (p != null && p.Count >= 2)
                {
                    owner.SetMobaPathID(pid);
                    return p;
                }
            }
            return null;
        }

        private static bool TickFountainDeparture(BattleActor owner, ref HeroTacticalSlot slot, int now)
        {
            LogicVector3 here = owner.actorInfo.Position;
            AISystem ai = owner.m_AISystem;
            long homeSq = DistanceSq(here, owner.actorInfo.m_SpawnPos);
            if (homeSq > RangeSq(125000) || owner.OwnerBattle.IsPveMobaMode() ||
                ai.m_BevRootNode == null || owner.IsCmdMoving() || !owner.BuffCtrl.IsCanMove() ||
                (owner.behavior.logicMovement.state != null && owner.behavior.logicMovement.state.stateId == ActorStateId.Spell) ||
                WemobaHeroFixes.IsActorInProtectedSkillCast(owner) ||
                CountNearbyHeroes(owner, owner.OwnerBattle.GetOppositeTeam(owner.Team), 140000) > 0 ||
                (WemobaAiVisionAndDodge.CanTarget(owner, owner.AIActorAIVisual.GetTarget()) && owner.AIActorAIVisual.IsTargetInVisual(owner.AIActorAIVisual.GetTarget())))
            {
                slot.FountainHealStartMs = slot.FountainStallStartMs = slot.FountainLane = 0;
                return false;
            }

            // Hold only at the actual arrival point, for at most the stock TP wait.
            // MP can represent a non-regenerating resource and must never pin a bot.
            if (GetHpPctD4(owner) < 9000)
            {
                if (homeSq > RangeSq(10000) || WemobaSurrenderAndModeRules.IsAramMap(BattleServerLogicCtrl.iMapID))
                {
                    slot.FountainHealStartMs = slot.FountainStallStartMs = slot.FountainLane = 0;
                    return false;
                }
                if (slot.FountainHealStartMs == 0) slot.FountainHealStartMs = now;
                if (now - slot.FountainHealStartMs < 5000)
                {
                    HoldLane(owner, ref slot, true);
                    StopRun(owner);
                    return true;
                }
            }
            else slot.FountainHealStartMs = 0;

            slot.RunSinceMs = slot.DetourUntilMs = 0;
            if (now < 8000) return true; // opening gate
            HoldLane(owner, ref slot, false);
            BevNode active = ai.m_BevRootNode.GetActiveNode();
            BevActionSeekPath lane = active as BevActionSeekPath;
            BevActionPvp5v5SeekPath middle = active as BevActionPvp5v5SeekPath;
            if (lane == null && middle == null)
            {
                // The terminal is null for a tick between two path callbacks.
                // Retain the last reached waypoint across that handoff.
                if (slot.FountainStallStartMs == 0) slot.FountainStallStartMs = now;
                if (now - slot.FountainStallStartMs < 1200) return true;

                // Foundation runs BEFORE Evaluate/Tick. Exit stale nodes normally (including
                // TP's lane restoration) and let SeekPath enter with its own finish callback.
                ai.m_BevRootNode.Transition(ai.m_BevTreeInputData);
                ai.SetBevCmdEscapeFinished();
                ai.SetBevCmdRescueBaseFinished();
                slot.InRetreatHysteresis = false;
                slot.EmergencyRetreat = false;
                ai.EnableVisual(true);
                owner.AIActorAIVisual.UnLockTarget();
                ai.SetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_SEEKPATH, true);
                ai.SetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_SEEKTARGET, true);
                ai.SetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_NORMALSKILL, true);
                EnsureValidHeroSeekPath(owner);
                slot.FountainStallStartMs = now;
                return true;
            }

            int mid = owner.Team.m_TeamType == BattleTeamType.TeamType_Red ? 8 : 7;
            List<LogicVector3> path = middle == null ? EnsureValidHeroSeekPath(owner) :
                owner.OwnerBattle.GetAIMapPathSystem().GetMobaSeekPath(mid);
            if (path == null || path.Count < 2) return false;
            int pid = middle == null ? owner.GetMobaPathID() : mid;
            // On three-lane maps 7/8 already have a short approach before the
            // crystal. Side lanes start directly at the turn out of the fountain.
            int first = (pid == 7 || pid == 8) ? 1 : 0;
            LogicVector3 corner = path[first];
            int map = BattleServerLogicCtrl.iMapID;
            if (map == 1 || map == 3)
            {
                // Map1's first points are BEYOND the crystal. Pass on the lane side.
                BattleActor homeBase = WemobaAiMacroAndBuild.FindTeamBase(owner.Team);
                if (homeBase == null) return false;
                LogicVector3 crystal = homeBase.actorInfo.Position;
                corner.x = crystal.x;
                corner.z = crystal.z + (corner.z < crystal.z ? -60000 : 60000);
                first = -1;
            }

            // RunByPath advances intermediate nodes at 3m. Never reissue
            // a completed short leg as the final (0.5m) target on every retry.
            if (slot.FountainLane == pid && slot.FountainWaypoint > first && slot.FountainWaypoint < path.Count)
            {
                first = slot.FountainWaypoint;
                corner = path[first];
            }
            while (first + 1 < path.Count && DistanceSq(here, corner) < RangeSq(30000))
                corner = path[++first];

            int distance = IntSqrt64(DistanceSq(here, corner));
            if (slot.FountainLane == pid && slot.FountainWaypoint == first)
            {
                // Only a new best approach counts. Pacing back over the same metre cannot defer a retry.
                if (distance <= slot.FountainBestDistance - 6500)
                {
                    slot.FountainBestDistance = distance;
                    slot.FountainStallStartMs = now;
                }
                if (now - slot.FountainStallStartMs < 1200) return true;
                StopRun(owner);
            }
            slot.FountainLane = pid;
            slot.FountainWaypoint = first;
            slot.FountainBestDistance = distance;
            slot.FountainStallStartMs = now;

            // Both PathMgr implementations skip the nearest point, ignoring points
            // closer than 4.5m. Put a midpoint before the turn so it survives that
            // skip. At short range send the turn alone (the final point is never skipped).
            _kitePathBuf.Clear();
            if (distance >= 100000)
            {
                _kitePathBuf.Add(here + (corner - here) / 2);
                _kitePathBuf.Add(corner);
                for (int i = first + 1; i < path.Count; ++i) _kitePathBuf.Add(path[i]);
            }
            else _kitePathBuf.Add(corner);
            if (middle != null)
                owner.behavior.logicMovement.MoveByPath(_kitePathBuf, middle.OnLeaveFinished);
            else
                owner.behavior.logicMovement.MoveByPath(_kitePathBuf, lane.OnLeaveFinished);
            return true;
        }

        public static bool InterceptChangePvcSeekPathID(AIMapPathSystem pathSys, BattleActor actor)
        {
            if (pathSys == null || actor == null) return false;
            int tier = ResolveHeroAiTier(actor);
            if (tier == TIER_VANILLA) return false;

            BattleTeam team = actor.Team;
            Battle battle = actor.OwnerBattle;
            EnsureBattleFresh(battle);
            BattleTeam oppTeam = battle.GetOppositeTeam(team);
            int oppDead = CountDeadHeroes(oppTeam);
            int myAlive = CountAliveHeroes(team);
            int enemyRoster = CountTeamHeroRoster(oppTeam);
            bool powerPlay = WemobaAiMacroAndBuild.WonTeamFight(myAlive, CountDeadHeroes(team), enemyRoster, oppDead);
            if (WemobaAiMacroAndBuild.ThreeLaneMap(battle))
            {
                WemobaAiMacroAndBuild.RestoreOrPush(actor, powerPlay);
                return true;
            }
            List<int> paths = null;
            if (pathSys.m_PvcSeekPathCache == null || !pathSys.m_PvcSeekPathCache.TryGetValue(team.m_TeamType, out paths))
            {
                return false;
            }
            if (paths == null) return false;

            // Populate cache using non-generic team.Members (zero MethodSpec)
            if (paths.Count <= 0 && team.Members != null)
            {
                List<BattleActor> members = team.Members;
                for (int i = 0; i < members.Count; i++)
                {
                    BattleActor m = members[i];
                    if (m != null && m.ActorType == 0)
                    {
                        int pid = m.GetMobaPathID();
                        if (pid >= 0 && !paths.Contains(pid))
                        {
                            paths.Add(pid);
                        }
                    }
                }
            }
            // Unlock 3v3/1v1 dual-lane (map1) AI lane switching when m_MobaPathList has 1,2,3,4 and not 5,6
            if (pathSys.m_MobaPathList != null &&
                pathSys.m_MobaPathList.ContainsKey(1) && pathSys.m_MobaPathList.ContainsKey(2) &&
                pathSys.m_MobaPathList.ContainsKey(3) && pathSys.m_MobaPathList.ContainsKey(4) &&
                !pathSys.m_MobaPathList.ContainsKey(5) && !pathSys.m_MobaPathList.ContainsKey(6))
            {
                if (team.m_TeamType == BattleTeamType.TeamType_Blue)
                {
                    if (!paths.Contains(1)) paths.Add(1);
                    if (!paths.Contains(2)) paths.Add(2);
                }
                else if (team.m_TeamType == BattleTeamType.TeamType_Red)
                {
                    if (!paths.Contains(3)) paths.Add(3);
                    if (!paths.Contains(4)) paths.Add(4);
                }
            }
            if (paths.Count <= 1) return true;

            if (powerPlay && enemyRoster > 1 && tier != TIER_ALLY_BALANCED)
            {
                int bestPushPath = FindWeakestEnemyTowerLane(pathSys, oppTeam, paths);
                if (bestPushPath >= 0)
                {
                    if (actor.GetMobaPathID() != bestPushPath) actor.SetMobaPathID(bestPushPath);
                    return true;
                }
            }

            // Regular laning: fill any unmanned lane first, else deterministic hash pick (0 System.Random!)
            if (team.Members != null)
            {
                List<BattleActor> members = team.Members;
                for (int j = 0; j < paths.Count; j++)
                {
                    int candidatePath = paths[j];
                    bool occupied = false;
                    for (int k = 0; k < members.Count; k++)
                    {
                        BattleActor m = members[k];
                        if (m != null && m != actor && m.ActorType == 0 && m.GetMobaPathID() == candidatePath)
                        {
                            occupied = true;
                            break;
                        }
                    }
                    if (!occupied)
                    {
                        if (actor.GetMobaPathID() != candidatePath) actor.SetMobaPathID(candidatePath);
                        return true;
                    }
                }
            }

            uint h = WemobaLanDetRandom.Mix32((uint)battle.AccuTime ^ ((uint)actor.ActorId * 0x9E3779B9u));
            int pickIdx = (int)(h % (uint)paths.Count);
            if (actor.GetMobaPathID() != paths[pickIdx]) actor.SetMobaPathID(paths[pickIdx]);
            return true;
        }

        private static int FindWeakestEnemyTowerLane(AIMapPathSystem pathSys, BattleTeam oppTeam, List<int> candidatePaths)
        {
            if (oppTeam == null || oppTeam.Members == null || candidatePaths.Count == 0) return -1;
            int bestPath = candidatePaths[0];
            int minTowers = int.MaxValue;
            List<BattleActor> oppMembers = oppTeam.Members;

            for (int p = 0; p < candidatePaths.Count; p++)
            {
                int pid = candidatePaths[p];
                List<LogicVector3> pts = pathSys.GetMobaSeekPath(pid);
                if (pts == null || pts.Count == 0) continue;

                int towerCount = 0;
                for (int m = 0; m < oppMembers.Count; m++)
                {
                    BattleActor t = oppMembers[m];
                    if (t == null || t.ActorType != 5 || t.actorInfo == null || t.actorInfo.IsDead()) continue;
                    // Check if tower is near this lane's path nodes (within 12m)
                    for (int n = 0; n < pts.Count; n++)
                    {
                        if (DistanceSq(t.actorInfo.Position, pts[n]) <= RangeSq(120000))
                        {
                            towerCount++;
                            break;
                        }
                    }
                }
                if (towerCount < minTowers)
                {
                    minTowers = towerCount;
                    bestPath = pid;
                }
            }
            return bestPath;
        }

        public static int OverrideGetLowLevelSkillID(ActorInfo actorInfo)
        {
            if (actorInfo == null || actorInfo.battleActor == null || actorInfo.RoleData == null) return -1;
            int tier = ResolveHeroAiTier(actorInfo.battleActor);
            if (tier == TIER_VANILLA) return -1;

            List<HeroSpellInfo> spells = actorInfo.RoleData.Spells;
            if (spells == null || spells.Count <= 1) return -1;
            int heroLv = actorInfo.RoleData.Level;

            // Priority 1: Always level Ultimate (IsXP) immediately at Lv 4 / 8 / 12
            for (int i = 1; i < spells.Count; i++)
            {
                HeroSpellInfo sp = spells[i];
                if (sp != null && sp.IsXP() && ActorDataBase.QuerySpellCanUpLevel(sp.Level, heroLv, true))
                {
                    return sp.ID;
                }
            }

            // Priority 2: Unlock any level-0 basic skill first so full combo comes online by Lv 2
            for (int i = 1; i < spells.Count; i++)
            {
                HeroSpellInfo sp = spells[i];
                if (sp != null && !sp.IsXP() && sp.Level == 0 && ActorDataBase.QuerySpellCanUpLevel(sp.Level, heroLv, false))
                {
                    return sp.ID;
                }
            }

            // Priority 3: Max primary skill (slot 1), then secondary (slot 2) — fixes vanilla missing `num2 = sp.Level` bug
            for (int i = 1; i < spells.Count; i++)
            {
                HeroSpellInfo sp = spells[i];
                if (sp != null && !sp.IsXP() && ActorDataBase.QuerySpellCanUpLevel(sp.Level, heroLv, false))
                {
                    return sp.ID;
                }
            }
            return -1;
        }

        // ==================== Module 4: Unlock 70% MP Gate, Gank Fix, Smart Combo/Lead & Ranged Kiting ====================

        public static int OverrideCommonCondMp(BevCommonCondMp cond, BevNodeInputParam input)
        {
            if (cond == null || input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA) return -1;

            // Only relax the XML 1000.xml GrindBlood 70% MP gate (m_Type == 1, m_Operation > 0, m_MpVal == 7000)
            if (cond.m_Type == 1 && cond.m_Operation > 0 && cond.m_MpVal >= 6500)
            {
                int maxMp = owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_MP);
                if (maxMp <= 0) return 1; // Manaless hero always passes!
                int mpPct = GetMpPctD4(owner);
                int adv = GetAsymmetricAdvantage(owner);
                int gate = (tier == TIER_ALLY_BALANCED) ? 2500 : ((tier == TIER_ENEMY_OPPRESSIVE && adv >= 4) ? 2200 : 2000);
                return (mpPct > gate) ? 1 : 0;
            }
            return -1;
        }

        public static int OverrideHeroCondGank(BevHeroCondGank cond, BevNodeInputParam input)
        {
            if (cond == null || input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA) return -1;

            if (!cond.CheckBevTomatoOrConfig(owner, Bev_AIAutoControlType.BEV_AUTO_GANK)) return 0;
            if (input.gankParam == null || !input.gankParam.bTrigger) return 0;

            // Never let Gank preempt Escape while taking enemy tower aggro / danger
            if (OverrideCheckUnderTowerEscape(owner) == 1 || IsHeroInEscapeNode(owner) ||
                (input.gankParam.target != null && BlocksAdvance(owner, input.gankParam.target.GetPosition())))
            {
                owner.m_AISystem.SetGankFinished();
                return 0;
            }

            int gankDura = owner.GetAIBattleConfig().Get_AIGankDura();
            if (owner.OwnerBattle.AccuTime - input.gankParam.startTime > gankDura)
            {
                owner.m_AISystem.SetGankFinished();
                return 0;
            }
            BattleActor target = owner.AIActorAIVisual.GetTarget();
            if (target != input.gankParam.target)
            {
                owner.m_AISystem.SetGankFinished();
                return 0;
            }
            // Fix vanilla copy-paste bug: validate gankParam.target instead of grindBloodParam.target!
            if (!WemobaAiVisionAndDodge.CanTarget(owner, input.gankParam.target))
            {
                owner.m_AISystem.SetGankFinished();
                return 0;
            }
            return 1;
        }

        public static int OverrideHeroCondSkill(BevHeroCondSkill cond, BevNodeInputParam input)
        {
            if (cond == null || input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            if (ForcedTarget(owner)) return -1;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA && (!IsOfflineEasyBotHero(owner) || owner.AIActorAIVisual == null ||
                !IsLaneBaron(owner.AIActorAIVisual.GetTarget()))) return -1;
            if (_slots[GetSlotIndex(owner)].InTowerRetreat) return 0;

            if (!cond.CheckBevTomatoOrConfig(owner, Bev_AIAutoControlType.BEV_AUTO_CASTSKILL)) return 0;
            string failOut = string.Empty;
            if (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanCastSkill(ref failOut)) return 0;
            if (owner.behavior == null || owner.behavior.mobaSkills == null) return 0;
            List<MobaSkill> skills = owner.behavior.mobaSkills;
            for (int i = 0; i < skills.Count; i++)
            {
                if (skills[i] != null && skills[i].IsPlaying()) return 0;
            }

            if (owner.AIActorAIVisual == null || !WemobaAiVisionAndDodge.CanTarget(owner, owner.AIActorAIVisual.GetTarget()))
            {
                // Global ally-save check (e.g. #91 Wild Force ult 守护天降 saving a low-HP teammate)
                if (TryCastGlobalAllySupportSkill(owner))
                {
                    return 1;
                }
                // No visible target: attempt suspicious bush probe with non-ult Area/Dir skill
                if (TryCastBushProbeSkill(owner, skills))
                {
                    return 1;
                }
                return 0;
            }

            BattleActor target = owner.AIActorAIVisual.GetTarget();
            if (target == null)
            {
                if (TryCastGlobalAllySupportSkill(owner))
                {
                    return 1;
                }
                if (TryCastBushProbeSkill(owner, skills))
                {
                    return 1;
                }
                return 0;
            }
            if (target.IsBuilding()) return 0;

            int adv = GetAsymmetricAdvantage(owner);
            bool targetIsHero = (target.ActorType == 0);
            int mpPct = GetMpPctD4(owner);

            // Non-hero waveclear / jungle / boss skill unlock (never waste Ult on non-heroes)
            if (!targetIsHero && !IsLaneBaron(target))
            {
                int cType = (int)target.ActorType;
                // Do not cast skills at neutral camps from outside leash range or across pit walls
                if ((cType == 2 || cType == 3) && target.Team.m_TeamType == BattleTeamType.TeamType_White &&
                    !IsInsideJungleLeashSafeZone(owner, target))
                {
                    return 0;
                }
                int wcGate = (tier == TIER_ALLY_BALANCED) ? 10001
                    : ((tier == TIER_ENEMY_OPPRESSIVE && adv >= 4) ? 4800
                    : ((tier == TIER_ENEMY_OPPRESSIVE && adv < 2) ? 4000 : 4200));
                if (mpPct < wcGate) return 0;

                BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
                if (CountNearbyHeroes(owner, oppTeam, 85000) > 0) return 0;

                if (cType == 1)
                {
                    int clusteredMinions = CountMinionsNear(target, oppTeam, 45000);
                    if (clusteredMinions < 3) return 0;
                }

                MobaSkill waveSkill = PickBestSkillSmart(owner, target, false, true);
                if (waveSkill == null) return 0;
                AssignSkillCommandWithPrediction(owner, target, waveSkill, null);
                return 1;
            }

            if (IsLaneBaron(target))
            {
                MobaSkill siegeSkill = PickBestSkillSmart(owner, target, false, true);
                if (siegeSkill == null) return 0;
                AssignSkillCommandWithPrediction(owner, target, siegeSkill, null);
                return 1;
            }

            // Hero combat: check friendly heal/shield first if self or nearby ally <= 58% HP
            BattleActor lowAlly = FindLowHpAllyForSupport(owner, 5800, 75000);
            if (lowAlly != null)
            {
                MobaSkill supportSkill = PickFriendlySupportSkill(owner, lowAlly);
                if (supportSkill != null)
                {
                    AssignSkillCommandWithPrediction(owner, lowAlly, supportSkill, lowAlly);
                    return 1;
                }
            }

            // Global ally-save check (e.g. #91 Wild Force ult 守护天降 saving a low-HP teammate)
            if (TryCastGlobalAllySupportSkill(owner))
            {
                return 1;
            }

            // SmartAiV3: Global snipe ult check (e.g. #28/#37/#50/#64/#66)
            MobaSkill snipeSkill;
            BattleActor snipeTarget;
            LogicVector3 snipeAim;
            if (WemobaAiSkillAndSummoner.TryPickGlobalSnipeTarget(owner, out snipeSkill, out snipeTarget, out snipeAim))
            {
                owner.m_AISystem.SetInputParamSkill(snipeSkill);
                CmdCastSkillParam sCmd = owner.m_AISystem.GetBevCmdCastSkillParam();
                sCmd.seqID = owner.GenSeqID();
                sCmd.lockTarget = snipeTarget;
                sCmd.targetPos = snipeAim;
                return 1;
            }

            // Smart combo order: save Ult on healthy solo >62% HP or 1-hit <12% HP; unleash Ult on teamfight or 18%..62% burst window
            BattleTeam oppT = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            int nearEnemies = CountNearbyHeroes(owner, oppT, 85000);
            int tHpPct = GetHpPctD4(target);
            long targetSq = DistanceSq(owner, target);
            int atkRange = owner.AIActorAIVisual.GetNormalAttackRange(target);

            bool overkillUlt = (nearEnemies <= 1 && tHpPct < 1200 && targetSq <= RangeSq((long)atkRange + 5000));
            bool preferUltFirst = (!overkillUlt) && (nearEnemies >= 2 || (tHpPct >= 1800 && tHpPct <= 6200) || WemobaAiSkillAndSummoner.IsTargetChanneling(target));

            MobaSkill chosenSkill = PickBestSkillSmart(owner, target, preferUltFirst, overkillUlt);
            if (chosenSkill == null) return 0;

            AssignSkillCommandWithPrediction(owner, target, chosenSkill, null);
            return 1;
        }

        private static bool TryCastGlobalAllySupportSkill(BattleActor owner)
        {
            if (owner == null || owner.Team == null || owner.Team.Members == null ||
                owner.OwnerBattle == null || owner.behavior == null || owner.behavior.mobaSkills == null ||
                owner.mTomatoMgr == null)
            {
                return false;
            }

            // First find if owner has a ready global TargetType.Friend skill (e.g. #91 Wild Force ult 守护天降)
            MobaSkill globalAllySkill = null;
            List<MobaSkill> skills = owner.behavior.mobaSkills;
            for (int i = 0; i < skills.Count; i++)
            {
                MobaSkill sk = skills[i];
                if (sk == null || sk.skillData == null) continue;
                if (sk.skillData.targetType != MobaSkillData.TargetType.Friend) continue;
                if (sk.skillData.iDist < 250000) continue;
                if (!owner.mTomatoMgr.CanCastSkillEx(sk.skillData) || ActorAIUtils.IsTpSkill(sk) || !ActorAIUtils.IsSkill(sk)) continue;
                if (sk.skillData.iIsAIControl == 1 || sk.IsRunAttack()) continue;
                if (!sk.CanCast() || sk.iRestCoolDownFrames > 0 || !sk.IsSkillConsumeReady()) continue;
                globalAllySkill = sk;
                break;
            }
            if (globalAllySkill == null) return false;

            // Pick lowest-HP teammate (NEVER self, NEVER enemy!) <= 45% HP who has an enemy hero within 8.5m
            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            BattleActor rescueAlly = null;
            int lowestPct = 4501;
            List<BattleActor> allies = WemobaAiVisionAndDodge.Alive(owner.Team, 0);
            for (int i = 0; i < allies.Count; i++)
            {
                BattleActor a = allies[i];
                if (a == null || a == owner || a.ActorType != 0 || a.actorInfo == null || a.actorInfo.IsDead()) continue;
                int pct = GetHpPctD4(a);
                if (pct >= lowestPct) continue;
                if (CountNearbyHeroes(a, oppTeam, 85000) <= 0) continue;

                _skillCheckParam.Clean();
                _skillCheckParam.specifiedTarget = a.actorInfo;
                _skillCheckParam.findTarget = SkillFindTarget.FindBattleActor;
                if (globalAllySkill.IsSkillAvaliable_(_skillCheckParam) == MobaSkill.SkillAvaliableState.OK)
                {
                    lowestPct = pct;
                    rescueAlly = a;
                }
            }
            if (rescueAlly == null) return false;

            AssignSkillCommandWithPrediction(owner, rescueAlly, globalAllySkill, rescueAlly);
            return true;
        }

        private static bool TryCastBushProbeSkill(BattleActor owner, List<MobaSkill> skills)
        {
            if (owner == null || skills == null || owner.mTomatoMgr == null || owner.m_AISystem == null)
            {
                return false;
            }
            for (int i = 0; i < skills.Count; i++)
            {
                MobaSkill sk = skills[i];
                if (sk == null || sk.skillData == null) continue;
                if (!owner.mTomatoMgr.CanCastSkillEx(sk.skillData) || ActorAIUtils.IsTpSkill(sk) || !ActorAIUtils.IsSkill(sk)) continue;
                if (ActorAIUtils.IsUniqueSkill(sk) || sk.skillData.iIsAIControl == 1 || sk.IsRunAttack()) continue;
                if (!sk.CanCast() || sk.iRestCoolDownFrames > 0 || !sk.IsSkillConsumeReady()) continue;
                MobaSkillData.TargetType tt = sk.skillData.targetType;
                if (tt != MobaSkillData.TargetType.Area && tt != MobaSkillData.TargetType.Dir) continue;
                int effRad;
                int bSpd;
                int flags = WemobaAiSkillAndSummoner.GetSkillSemanticFlags(sk, out effRad, out bSpd);
                if ((flags & WemobaAiSkillAndSummoner.FLAG_SUMMONER) != 0) continue;

                int probeRange = sk.skillData.iDist > 0 ? sk.skillData.iDist : effRad;
                if (probeRange <= 0) continue;

                LogicVector3 probePos;
                if (WemobaAiVisionAndDodge.TryGetSuspiciousBushProbe(owner, probeRange, out probePos))
                {
                    _skillCheckParam.Clean();
                    _skillCheckParam.specifiedPos = probePos;
                    _skillCheckParam.findTarget = SkillFindTarget.FindPosition;
                    if (sk.IsSkillAvaliable_(_skillCheckParam) != MobaSkill.SkillAvaliableState.OK)
                    {
                        continue;
                    }
                    owner.m_AISystem.SetInputParamSkill(sk);
                    CmdCastSkillParam cmd = owner.m_AISystem.GetBevCmdCastSkillParam();
                    cmd.seqID = owner.GenSeqID();
                    cmd.targetPos = probePos;
                    return true;
                }
            }
            return false;
        }

        private static MobaSkill PickFriendlySupportSkill(BattleActor owner, BattleActor ally)
        {
            if (owner == null || ally == null || owner.Team != ally.Team) return null;
            List<MobaSkill> skills = owner.behavior.mobaSkills;
            for (int i = 0; i < skills.Count; i++)
            {
                MobaSkill sk = skills[i];
                if (sk == null || sk.skillData == null) continue;
                if (!owner.mTomatoMgr.CanCastSkillEx(sk.skillData) || ActorAIUtils.IsTpSkill(sk) || !ActorAIUtils.IsSkill(sk)) continue;
                if (sk.skillData.iIsAIControl == 1 || sk.IsRunAttack()) continue;
                if (!sk.CanCast() || sk.iRestCoolDownFrames > 0 || !sk.IsSkillConsumeReady()) continue;
                // Do not waste global ally-teleport ults (e.g. #91 守护天降) on self
                if (sk.skillData.targetType == MobaSkillData.TargetType.Friend && sk.skillData.iDist >= 250000 && ally == owner) continue;
                int effRad;
                int bSpd;
                int flags = WemobaAiSkillAndSummoner.GetSkillSemanticFlags(sk, out effRad, out bSpd);
                // BUG-AI-02 FIX: strictly exclude summoner spells & self-AOE enemy damage skills; ONLY allow real ally support skills!
                if ((flags & WemobaAiSkillAndSummoner.FLAG_SUMMONER) != 0) continue;
                if ((flags & WemobaAiSkillAndSummoner.FLAG_ALLY_SUPPORT) == 0) continue;

                _skillCheckParam.Clean();
                _skillCheckParam.specifiedTarget = ally.actorInfo;
                _skillCheckParam.findTarget = SkillFindTarget.FindBattleActor;
                if (sk.IsSkillAvaliable_(_skillCheckParam) == MobaSkill.SkillAvaliableState.OK)
                {
                    return sk;
                }
            }
            return null;
        }

        private static MobaSkill PickBestSkillSmart(BattleActor owner, BattleActor target, bool preferUltFirst, bool forbidUlt)
        {
            List<MobaSkill> skills = owner.behavior.mobaSkills;
            int count = skills.Count;
            int start = preferUltFirst ? (count - 1) : 0;
            int end = preferUltFirst ? -1 : count;
            int step = preferUltFirst ? -1 : 1;
            long targetSq = DistanceSq(owner, target);
            int dist = IntSqrt64(targetSq);
            bool targetChanneling = (target.ActorType == 0) && WemobaAiSkillAndSummoner.IsTargetChanneling(target);

            MobaSkill fallbackSkill = null;
            for (int i = start; i != end; i += step)
            {
                MobaSkill sk = skills[i];
                if (sk == null || sk.skillData == null) continue;
                if (!owner.mTomatoMgr.CanCastSkillEx(sk.skillData) || ActorAIUtils.IsTpSkill(sk) || !ActorAIUtils.IsSkill(sk)) continue;
                if (sk.IsRunAttack()) continue;
                if (sk.skillData.iIsAIControl == 1 && !WemobaAiSkillAndSummoner.TryShouldCastStage2Skill(owner, sk, target, dist)) continue;
                if (sk.skillData.targetType == MobaSkillData.TargetType.Friend) continue;
                int semRad;
                int semSpd;
                int semFlags = WemobaAiSkillAndSummoner.GetSkillSemanticFlags(sk, out semRad, out semSpd);
                if ((semFlags & WemobaAiSkillAndSummoner.FLAG_ALLY_SUPPORT) != 0) continue;
                if (WemobaAiSkillAndSummoner.IsSkillMaskedOut(owner, sk, target, dist)) continue;

                bool isUlt = ActorAIUtils.IsUniqueSkill(sk);
                if (forbidUlt && isUlt) continue;

                // For waveclear (forbidUlt && target not hero), skip long CD (>12s) utility skills
                if (target.ActorType != 0 && !IsLaneBaron(target) && sk.skillData.iCoolDown > 120000) continue;

                if (sk.skillData.enemyInRange > 0 && targetSq > RangeSq(sk.skillData.enemyInRange)) continue;

                _skillCheckParam.Clean();
                _skillCheckParam.specifiedTarget = target.actorInfo;
                _skillCheckParam.findTarget = SkillFindTarget.FindBattleActor;
                if (sk.IsSkillAvaliable_(_skillCheckParam) == MobaSkill.SkillAvaliableState.OK)
                {
                    if (targetChanneling)
                    {
                        int effRad;
                        int bSpd;
                        int flags = WemobaAiSkillAndSummoner.GetSkillSemanticFlags(sk, out effRad, out bSpd);
                        if ((flags & WemobaAiSkillAndSummoner.FLAG_HARD_CC) != 0)
                        {
                            return sk;
                        }
                        if (fallbackSkill == null) fallbackSkill = sk;
                        continue;
                    }
                    return sk;
                }
            }
            return fallbackSkill;
        }

        private static void AssignSkillCommandWithPrediction(BattleActor owner, BattleActor target, MobaSkill skill, BattleActor friendLockTarget)
        {
            owner.m_AISystem.SetInputParamSkill(skill);
            CmdCastSkillParam cmd = owner.m_AISystem.GetBevCmdCastSkillParam();
            cmd.seqID = owner.GenSeqID();

            if (friendLockTarget != null)
            {
                cmd.lockTarget = friendLockTarget;
                cmd.targetPos = friendLockTarget.actorInfo.Position;
                return;
            }

            MobaSkillData.TargetType tt = skill.skillData.targetType;
            if (tt == MobaSkillData.TargetType.EnemyHeroIcon)
            {
                cmd.lockTarget = target;
                cmd.targetPos = target.actorInfo.Position;
                return;
            }

            if ((tt == MobaSkillData.TargetType.Area || tt == MobaSkillData.TargetType.Dir) &&
                target.actorInfo != null)
            {
                cmd.targetPos = WemobaAiSkillAndSummoner.ComputeKinematicLeadPos(owner, target, skill);
            }
        }

        private static BattleActor FindLowHpAllyForSupport(BattleActor owner, int hpGateD4, int rangeD4)
        {
            if (owner.Team == null || owner.Team.Members == null) return null;
            BattleActor lowest = null;
            int lowestPct = hpGateD4 + 1;
            List<BattleActor> members = WemobaAiVisionAndDodge.Alive(owner.Team, 0);
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || a.ActorType != 0 || a.actorInfo == null || a.actorInfo.IsDead()) continue;
                int pct = GetHpPctD4(a);
                if (pct < lowestPct && DistanceSq(owner, a) <= RangeSq(rangeD4))
                {
                    lowestPct = pct;
                    lowest = a;
                }
            }
            return lowest;
        }

        private static int CountMinionsNear(BattleActor center, BattleTeam team, int radiusD4)
        {
            if (team == null || team.Members == null) return 0;
            int cnt = 0;
            List<BattleActor> members = WemobaAiVisionAndDodge.Alive(team, 1);
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor m = members[i];
                if (m != null && m.ActorType == 1 && m.actorInfo != null && !m.actorInfo.IsDead())
                {
                    if (DistanceSq(center, m) <= RangeSq(radiusD4)) cnt++;
                }
            }
            return cnt;
        }

        public static int OverrideHeroCondNormalSkill(BevNodeInputParam input)
        {
            if (input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            if (ForcedTarget(owner)) return -1;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA) return -1;
            if (_slots[GetSlotIndex(owner)].InTowerRetreat) return 0;

            EnsureBattleFresh(owner.OwnerBattle);
            int nowMs = owner.OwnerBattle.AccuTime;
            int slotIdx = GetSlotIndex(owner);

            // Respect active cast-skill command
            if (owner.m_AISystem.GetAICmdSystem().HasDelayFrameCmd(Bev_Command.BEVCMD_CASTSKILL) &&
                input.cmdCastSkillParam != null &&
                input.cmdCastSkillParam.mobaSkill != null &&
                !input.cmdCastSkillParam.mobaSkill.IsNormalSkill())
            {
                return 0;
            }

            string failOut = string.Empty;
            if (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanCastNormalSkill(ref failOut)) return 0;
            if (owner.AIActorAIVisual == null || !WemobaAiVisionAndDodge.CanTarget(owner, owner.AIActorAIVisual.GetTarget())) return 0;

            BattleActor target = owner.AIActorAIVisual.GetTarget();
            if (target == null) return 0;

            // Do not fire normal attacks at neutral monsters from outside leash range or across pit walls;
            // fall through to BevHeroCondSeekTarget so hero walks inside the camp first!
            if ((target.ActorType == 2 || target.ActorType == 3) && target.Team.m_TeamType == BattleTeamType.TeamType_White &&
                !IsInsideJungleLeashSafeZone(owner, target))
            {
                return 0;
            }

            // Hold-AA freeze for impending last-hit minion
            if (target.ActorType == 1 && nowMs < _slots[slotIdx].HoldAaUntilMs)
            {
                int mHp = target.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                int realAa = EstArmorMitigatedAA(owner, target);
                if (mHp > realAa)
                {
                    return 0;
                }
            }

            MobaSkill normalSkill = owner.AIActorAISkillSelect.SelectNormalSkill(target, -1);
            if (normalSkill != null)
            {
                owner.m_AISystem.SetInputParamSkill(normalSkill);
                owner.m_AISystem.GetBevCmdCastSkillParam().seqID = owner.GenSeqID();
                return 1;
            }

            // Ranged Orb-Walking Kiting during AA cooldown gap (never interrupts AA windup or skills)
            TryRangedMicroKite(owner, target, tier, nowMs, ref _slots[slotIdx]);
            return 0;
        }

        private static void TryRangedMicroKite(BattleActor owner, BattleActor target, int tier, int nowMs, ref HeroTacticalSlot slot)
        {
            if (target == null || target.ActorType != 0) return;
            if (IsHeroInEscapeNode(owner)) return;
            if (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanMove()) return;
            if (owner.behavior == null || owner.behavior.logicMovement == null) return;

            int atkRange = owner.AIActorAIVisual.GetNormalAttackRange(target);
            if (atkRange < 43000) return; // Only ranged carries/mages (range >= 4.3m)

            int adv = GetAsymmetricAdvantage(owner);
            int kiteCd = (tier == TIER_ALLY_BALANCED) ? 400
                : ((tier == TIER_ENEMY_OPPRESSIVE && adv >= 4) ? 380
                : ((tier == TIER_ENEMY_OPPRESSIVE && adv < 2) ? 300 : 330));
            if (nowMs - slot.LastKiteMs < kiteCd) return;

            int dangerDist = (atkRange * 62) / 100;
            if (dangerDist > 33000) dangerDist = 33000;
            if (DistanceSq(owner, target) > RangeSq(dangerDist)) return;

            // Synthesize 70% away-from-threat + 30% toward-own-fountain pure D4 step vector
            LogicVector3 myPos = owner.actorInfo.Position;
            LogicVector3 away = myPos - target.actorInfo.Position;
            if (!NormalizeXZ(ref away)) return;

            LogicVector3 toHome = owner.actorInfo.m_SpawnPos - myPos;
            LogicVector3 dir;
            if (NormalizeXZ(ref toHome))
            {
                dir = (away * 7 + toHome * 3) / 10;
            }
            else
            {
                dir = away;
            }
            if (!NormalizeXZ(ref dir)) return;

            int stepD4 = (tier == TIER_ALLY_BALANCED || (tier == TIER_ENEMY_OPPRESSIVE && adv >= 4)) ? 20000 : 22000;
            LogicVector3 dest = myPos + (dir * stepD4 / 10000);
            dest.y = myPos.y;
            if (BlocksAdvance(owner, dest)) return;

            _kitePathBuf.Clear();
            _kitePathBuf.Add(myPos);
            _kitePathBuf.Add(dest);
            owner.behavior.logicMovement.MoveByPath(_kitePathBuf, null);
            slot.LastKiteMs = nowMs;
        }
    }
}
