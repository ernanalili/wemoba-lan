using System;
using System.Collections.Generic;
using MAMI;
using MAMI_Logic;
using MOBAProtocol;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    /// <summary>
    /// Pure D4 fixed-point Macro Commander, Forward-TTK Teamfight Evaluator,
    /// Player Signal Coordinator, and Dynamic Counter-Itemization Engine.
    ///
    /// Strict Invariants:
    /// - Pure D4 integer math (zero FP instructions, deterministic lockstep)
    /// - 0 generic MethodSpec calls (Mono 2.0 Gate 1c)
    /// - 0 System.Core / LINQ (Gate 1b)
    /// - 0 heap allocations on hot paths
    /// </summary>
    public static class WemobaAiMacroAndBuild
    {
        // Directive types returned by TryGetMacroDirective
        public const int DIRECTIVE_NONE = 0;
        public const int DIRECTIVE_GATHER_PUSH = 1;
        public const int DIRECTIVE_DEFEND_BASE_RECALL = 2;
        public const int DIRECTIVE_CONTEST_DRAGON = 3;
        public const int DIRECTIVE_FORCE_RETREAT = 4;
        public const int DIRECTIVE_DEFEND_BARON = 5;

        // Feature toggle (enabled by default for SmartAiV3)
        public static bool SmartAiV3Enabled = true;

        // D4 fixed-point distance constants (1.0m = 10000)
        private const int DIST_COMBAT_SCAN_D4 = 140000;        // 14.0m
        private const long DIST_COMBAT_SCAN_SQ = 140000L * 140000L;
        private const int DIST_FOUNTAIN_DANGER_D4 = 110000;    // 11.0m
        private const long DIST_FOUNTAIN_DANGER_SQ = 110000L * 110000L;
        private const int DIST_TOWER_THREAT_D4 = 120000;       // 12.0m (5v5 tower range ~11.5m)
        private const long DIST_TOWER_THREAT_SQ = 120000L * 120000L;
        private const int DIST_BASE_CRISIS_D4 = 280000;        // 28.0m
        private const long DIST_BASE_CRISIS_SQ = 280000L * 280000L;
        private const long DIST_DRAGON_CONTEST_SQ = 150000L * 150000L;

        private const int MACRO_TICK_INTERVAL_MS = 1000;
        private const int SIGNAL_DURATION_MS = 12000;
        private const int ITEM_SWAP_COOLDOWN_MS = 3000;

        // Verified PVPArmDesc.json defense item IDs
        private const uint ARM_ID_KNIGHT_GLORY = 1341u;   // 骑士的荣耀: price=2300, hp=700, armor=100
        private const uint ARM_ID_THORNMAIL = 1321u;      // 反伤甲: price=1800, armor=100
        private const uint ARM_ID_BANSHEE_CROWN = 1342u;  // 女妖头冠: price=1700, hp=800, mr=40
        private const uint ARM_ID_BLESSED_ARMOR = 1343u;  // 祝福铠甲: price=1800, hp=550, mr=40
        private const uint ARM_ID_IRON_AEGIS = 1348u;     // 钢铁烈焰之盾: price=2200, hp=700, mr=40

        private struct TeamMacroState
        {
            public int DirectiveType;
            public LogicVector3 TargetPos;
            public int ExpireMs;
            public int BestPushPathId;
            public int RecallActorId1;
            public int RecallActorId2;
            public int DefensePath, Defender1, Defender2, VisibleBaronId;
            public LogicVector3 DefensePos;
        }

        private struct TeamSignalState
        {
            public int SenderActorId;
            public int SignalId;
            public int DirectiveType;
            public LogicVector3 TargetPos;
            public int ExpireMs;
        }

        // Index 0 = Blue, Index 1 = Red
        private static readonly TeamMacroState[] _teamMacro = new TeamMacroState[2];
        private static readonly TeamSignalState[] _teamSignals = new TeamSignalState[2];
        private static readonly int[] _lastItemSwapMs = new int[32];
        private static readonly int[] _lastGankEvalMsByTeam = new int[2];
        private static int _lastMacroTickMs = -10000;
        private static Battle _lastBattle;
        private static readonly int[][] LaneIds = { new int[] { 7, 6, 1 }, new int[] { 8, 3, 4 } };
        private static readonly List<int>[] _lanes = { new List<int>(3), new List<int>(3) };
        private static readonly Dictionary<int, int> _homeLane = new Dictionary<int, int>(10);
        private static bool _inAutoBuyGuard = false;
        private static readonly List<int> _candidatePathBuf = new List<int>(8);

        public static void ResetMatchState()
        {
            for (int i = 0; i < _teamMacro.Length; i++)
            {
                _teamMacro[i] = default(TeamMacroState);
                _lanes[i].Clear();
            }
            for (int i = 0; i < _teamSignals.Length; i++)
            {
                _teamSignals[i] = default(TeamSignalState);
            }
            for (int i = 0; i < _lastItemSwapMs.Length; i++)
            {
                _lastItemSwapMs[i] = -10000;
            }
            _lastGankEvalMsByTeam[0] = -10000;
            _lastGankEvalMsByTeam[1] = -10000;
            _lastMacroTickMs = -10000;
            _lastBattle = null;
            _homeLane.Clear();
            _inAutoBuyGuard = false;
        }

        private static void EnsureBattleFresh(Battle battle)
        {
            if (battle == null) return;
            if (!object.ReferenceEquals(battle, _lastBattle))
            {
                ResetMatchState();
                _lastBattle = battle;
            }
        }

        private static int TeamToIndex(BattleTeamType teamType)
        {
            if (teamType == BattleTeamType.TeamType_Blue) return 0;
            if (teamType == BattleTeamType.TeamType_Red) return 1;
            return -1;
        }

        private static int TeamIntToIndex(int teamType)
        {
            if (teamType == (int)BattleTeamType.TeamType_Blue) return 0;
            if (teamType == (int)BattleTeamType.TeamType_Red) return 1;
            return -1;
        }

        private static long DistSqXZ(LogicVector3 a, LogicVector3 b)
        {
            long dx = (long)a.x - (long)b.x;
            long dz = (long)a.z - (long)b.z;
            return dx * dx + dz * dz;
        }

        private static long Isqrt64(long n)
        {
            if (n <= 0L) return 0L;
            long x = n;
            long y = (x + 1L) >> 1;
            while (y < x)
            {
                x = y;
                y = (x + n / x) >> 1;
            }
            return x;
        }

        // Pure 64-bit integer point-to-segment squared distance in XZ (scaled down by >>8 before dot product to prevent overflow)
        internal static long DistPointToSegmentSqXZ(LogicVector3 p, LogicVector3 a, LogicVector3 b)
        {
            long abx = (long)b.x - (long)a.x;
            long abz = (long)b.z - (long)a.z;
            long apx = (long)p.x - (long)a.x;
            long apz = (long)p.z - (long)a.z;
            long abxS = abx >> 4;
            long abzS = abz >> 4;
            long apxS = apx >> 4;
            long apzS = apz >> 4;
            long abLenSqS = abxS * abxS + abzS * abzS;
            if (abLenSqS <= 0L)
            {
                return DistSqXZ(p, a);
            }
            long dotS = apxS * abxS + apzS * abzS;
            if (dotS <= 0L)
            {
                return DistSqXZ(p, a);
            }
            if (dotS >= abLenSqS)
            {
                return DistSqXZ(p, b);
            }
            long tD4 = (dotS * 10000L) / abLenSqS;
            long projX = (long)a.x + (abx * tD4) / 10000L;
            long projZ = (long)a.z + (abz * tD4) / 10000L;
            long dx = (long)p.x - projX;
            long dz = (long)p.z - projZ;
            return dx * dx + dz * dz;
        }

        private static LogicVector3 OffsetToward(LogicVector3 fromPos, LogicVector3 towardPos, int distD4)
        {
            long dx = (long)towardPos.x - (long)fromPos.x;
            long dz = (long)towardPos.z - (long)fromPos.z;
            long lenSq = dx * dx + dz * dz;
            if (lenSq <= 10000L) return fromPos;
            long len = Isqrt64(lenSq);
            if (len <= 0L) return fromPos;
            long rx = (long)fromPos.x + (dx * (long)distD4) / len;
            long rz = (long)fromPos.z + (dz * (long)distD4) / len;
            return new LogicVector3((int)rx, fromPos.y, (int)rz);
        }

        private static bool IsAliveActor(BattleActor actor)
        {
            return WemobaAiVisionAndDodge.IsActorAliveValid(actor);
        }

        private static bool IsEnemyFairVisible(BattleActor viewer, BattleActor enemy)
        {
            if (!IsAliveActor(viewer) || !IsAliveActor(enemy)) return false;
            if (viewer.AIActorAIVisual != null)
            {
                return WemobaAiVisionAndDodge.CanTarget(viewer, enemy);
            }
            return true;
        }

        private static BattleTeam GetEnemyTeam(Battle battle, BattleTeamType myTeamType)
        {
            if (battle == null) return null;
            if (myTeamType == BattleTeamType.TeamType_Blue) return battle.RedTeam;
            if (myTeamType == BattleTeamType.TeamType_Red) return battle.BlueTeam;
            return null;
        }

        private static BattleTeam GetOwnTeam(Battle battle, BattleTeamType myTeamType)
        {
            if (battle == null) return null;
            if (myTeamType == BattleTeamType.TeamType_Blue) return battle.BlueTeam;
            if (myTeamType == BattleTeamType.TeamType_Red) return battle.RedTeam;
            return null;
        }

        // =========================================================================
        // 1. Fountain Danger & Forward-TTK Combat Advantage Evaluator (D4 integer)
        // =========================================================================

        public static bool IsNearEnemyFountainDanger(BattleActor owner)
        {
            return EnemyFountainThreat(owner) != null;
        }

        internal static BattleActor EnemyFountainThreat(BattleActor owner)
        {
            if (!IsAliveActor(owner) || owner.OwnerBattle == null || owner.Team == null) return null;
            BattleTeam team = GetEnemyTeam(owner.OwnerBattle, owner.Team.m_TeamType);
            if (team == null || team.Members == null) return null;
            BattleActor result = null;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor e = team.Members[i];
                if (e != null && e.ActorType == 7 && !e.m_isInvalid && e.actorInfo != null &&
                    DistSqXZ(owner.GetPosition(), e.GetPosition()) <= DIST_FOUNTAIN_DANGER_SQ &&
                    (result == null || e.ActorId < result.ActorId)) result = e;
            }
            return result;
        }

        private static long ComputeHeroEffectiveHp(BattleActor hero)
        {
            int hp = hero.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
            if (hp <= 0) return 0L;
            int armor = hero.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ARMOR);
            int mr = hero.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC_DEF);
            if (armor < 0) armor = 0;
            if (mr < 0) mr = 0;

            // Mitigation factor in D4: armor/(armor+100), blended 50/50 physical+magic
            long physMitD4 = ((long)armor * 10000L) / (long)(armor + 100);
            long magMitD4 = ((long)mr * 10000L) / (long)(mr + 100);
            long avgMitD4 = (physMitD4 + magMitD4) >> 1;
            if (avgMitD4 > 7500L) avgMitD4 = 7500L;

            // EHP = hp * 10000 / (10000 - avgMitD4)
            return ((long)hp * 10000L) / (10000L - avgMitD4);
        }

        private static long ComputeHeroBurstOutput(BattleActor hero, int horizonMs)
        {
            int atk = hero.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ATK);
            int ap = hero.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC);
            if (atk < 0) atk = 0;
            if (ap < 0) ap = 0;

            // Count ready combat skills (exclude TP/HP)
            int readySkills = 0;
            if (hero.behavior != null && hero.behavior.mobaSkills != null)
            {
                List<MobaSkill> skills = hero.behavior.mobaSkills;
                for (int i = 0; i < skills.Count; i++)
                {
                    MobaSkill sk = skills[i];
                    if (sk == null || sk.IsTpSkill() || sk.IsHpSkill() || sk.IsNormalSkill()) continue;
                    if (hero.mTomatoMgr != null && hero.mTomatoMgr.CanCastSkillEx(sk.skillData))
                    {
                        readySkills++;
                    }
                }
            }

            // Sustained DPS over horizonMs + burst contribution from ready skills
            long sustainedPerSec = (long)atk + ((long)ap * 45L) / 100L;
            long sustainedTotal = (sustainedPerSec * (long)horizonMs) / 1000L;
            long skillBurst = (long)readySkills * (((long)atk * 65L) / 100L + ((long)ap * 95L) / 100L + 120L);
            return sustainedTotal + skillBurst;
        }

        /// <summary>
        /// Pure D4 fixed-point forward-TTK teamfight advantage evaluator.
        /// Evaluates fair-visible allies vs enemies within 14.0m over horizonMs (default 4000ms),
        /// including EHP, physical/magic sustained+burst output, enemy towers (5/6), and enemy fountain (7).
        /// Returns integer advantage score in [-10000, +10000].
        /// </summary>
        public static int EvaluateCombatAdvantageD4(BattleActor owner, int horizonMs)
        {
            if (!IsAliveActor(owner) || owner.OwnerBattle == null || owner.Team == null)
            {
                return 0;
            }
            if (horizonMs <= 0) horizonMs = 4000;
            if (horizonMs < 500) horizonMs = 500;
            if (horizonMs > 12000) horizonMs = 12000;

            Battle battle = owner.OwnerBattle;
            BattleTeam allyTeam = owner.Team;
            BattleTeam enemyTeam = GetEnemyTeam(battle, allyTeam.m_TeamType);
            if (enemyTeam == null) return 0;

            LogicVector3 myPos = owner.GetPosition();
            long allyEhp = 0L;
            long allyDmg = 0L;
            int allyHeroCnt = 0;

            List<BattleActor> allies = allyTeam.Members;
            if (allies != null)
            {
                for (int i = 0; i < allies.Count; i++)
                {
                    BattleActor a = allies[i];
                    if (!IsAliveActor(a)) continue;
                    if (a.ActorType == 0)
                    {
                        if (a == owner || DistSqXZ(myPos, a.GetPosition()) <= DIST_COMBAT_SCAN_SQ)
                        {
                            allyEhp += ComputeHeroEffectiveHp(a);
                            allyDmg += ComputeHeroBurstOutput(a, horizonMs);
                            allyHeroCnt++;
                        }
                    }
                    else if (a.ActorType == 5 || a.ActorType == 6)
                    {
                        if (DistSqXZ(myPos, a.GetPosition()) <= DIST_TOWER_THREAT_SQ)
                        {
                            allyDmg += (long)horizonMs / 4L;
                        }
                    }
                }
            }

            long enemyEhp = 0L;
            long enemyDmg = 0L;
            int enemyHeroCnt = 0;
            int enemyTowerPenalty = 0;
            bool nearEnemyFountain = false;

            List<BattleActor> enemies = enemyTeam.Members;
            if (enemies != null)
            {
                for (int i = 0; i < enemies.Count; i++)
                {
                    BattleActor e = enemies[i];
                    if (e == null || e.m_isInvalid) continue;
                    if (e.ActorType == 7)
                    {
                        if (DistSqXZ(myPos, e.GetPosition()) <= DIST_FOUNTAIN_DANGER_SQ)
                        {
                            nearEnemyFountain = true;
                        }
                        continue;
                    }
                    if (!IsAliveActor(e)) continue;

                    if (e.ActorType == 0)
                    {
                        if (DistSqXZ(myPos, e.GetPosition()) <= DIST_COMBAT_SCAN_SQ && IsEnemyFairVisible(owner, e))
                        {
                            enemyEhp += ComputeHeroEffectiveHp(e);
                            enemyDmg += ComputeHeroBurstOutput(e, horizonMs);
                            enemyHeroCnt++;
                        }
                    }
                    else if (e.ActorType == 5 || e.ActorType == 6)
                    {
                        if (DistSqXZ(myPos, e.GetPosition()) <= DIST_TOWER_THREAT_SQ)
                        {
                            enemyDmg += ((long)horizonMs * 45L) / 100L;
                            enemyTowerPenalty += 2200;
                        }
                    }
                }
            }

            if (nearEnemyFountain)
            {
                return -10000;
            }
            if (enemyHeroCnt == 0 && enemyTowerPenalty == 0)
            {
                return allyHeroCnt > 0 ? 3500 : 0;
            }
            if (allyEhp <= 0L) return -10000;
            if (enemyEhp <= 0L) return 10000;

            // Kill progress ratio in D4: how much of enemy EHP we delete vs how much of our EHP they delete
            long ourKillPctD4 = (allyDmg * 10000L) / enemyEhp;
            long theirKillPctD4 = (enemyDmg * 10000L) / allyEhp;
            if (ourKillPctD4 > 25000L) ourKillPctD4 = 25000L;
            if (theirKillPctD4 > 25000L) theirKillPctD4 = 25000L;

            long diff = ourKillPctD4 - theirKillPctD4;
            // Add modest numerical advantage weight (+/- 900 per hero)
            diff += (long)(allyHeroCnt - enemyHeroCnt) * 900L;
            diff -= (long)enemyTowerPenalty;

            if (diff > 10000L) diff = 10000L;
            if (diff < -10000L) diff = -10000L;
            return (int)diff;
        }

        // =========================================================================
        // 2. Intercept vanilla BattleAIGankGroupSystem::OnFixedUpdate (D4 integer)
        // =========================================================================

        public static bool InterceptGankGroupFixedUpdate(BattleAIGankGroupSystem sys)
        {
            if (!SmartAiV3Enabled || sys == null)
            {
                return false;
            }
            Battle battle = sys.m_Battle;
            if (battle == null)
            {
                return true;
            }
            if ((BattleUitls.IsPVEMode() && !battle.IsPveMobaMode()) || BattleUitls.IsArenaMode() ||
                battle.IsGuideMode() || battle.IsPVEHDMode())
            {
                return false;
            }
            EnsureBattleFresh(battle);

            // Drive 1Hz macro commander
            TickMacroCommander(battle);

            int nowMs = battle.AccuTime;
            if (nowMs >= _lastGankEvalMsByTeam[0] && (nowMs - _lastGankEvalMsByTeam[0] < MACRO_TICK_INTERVAL_MS))
            {
                return true;
            }
            _lastGankEvalMsByTeam[0] = nowMs;
            _lastGankEvalMsByTeam[1] = nowMs;

            // Symmetrically update both teams' gank/escape flags using pure D4 forward-TTK
            // WITHOUT calling LockTargetByTime(3000) deadlock.
            EvaluateTeamGankDecisions(battle, battle.BlueTeam, battle.RedTeam, nowMs);
            EvaluateTeamGankDecisions(battle, battle.RedTeam, battle.BlueTeam, nowMs);
            return true;
        }

        private static void EvaluateTeamGankDecisions(Battle battle, BattleTeam myTeam, BattleTeam enemyTeam, int nowMs)
        {
            if (myTeam == null || enemyTeam == null || myTeam.Members == null || enemyTeam.Members == null)
            {
                return;
            }
            BattleActor localOwner = LanHooks.ShouldUseAuthoritativeNav() ? null : BattleUitls.GetOwnerControlledActor();
            List<BattleActor> allies = myTeam.Members;
            List<BattleActor> enemies = enemyTeam.Members;
            for (int i = 0; i < allies.Count; i++)
            {
                BattleActor hero = allies[i];
                if (!IsAliveActor(hero) || hero.ActorType != 0 || hero.m_AISystem == null)
                {
                    continue;
                }
                if (LanHooks.ShouldSkipGankGroupMember(localOwner, hero) ||
                    WemobaSmartAiV2.ResolveHeroAiTier(hero) == WemobaSmartAiV2.TIER_VANILLA)
                {
                    continue;
                }

                if (hero.behavior == null || hero.behavior.HasBuff(30000017) || DefendingBaron(TeamToIndex(myTeam.m_TeamType), hero.ActorId)) continue;
                // The escape node owns building retreats. Do not latch a second Gank escape.
                if (WemobaSmartAiV2.IsHeroInEscapeNode(hero) ||
                    WemobaSmartAiV2.OverrideCheckUnderTowerEscape(hero) == 1) continue;

                // Find nearest fair-visible enemy hero within 14.0m
                BattleActor bestTarget = null;
                long bestScore = -1L;
                LogicVector3 myPos = hero.GetPosition();
                for (int j = 0; j < enemies.Count; j++)
                {
                    BattleActor e = enemies[j];
                    if (e == null || e.ActorType != 0 || !IsEnemyFairVisible(hero, e)) continue;
                    long dsq = DistSqXZ(myPos, e.GetPosition());
                    if (dsq > DIST_COMBAT_SCAN_SQ || WemobaSmartAiV2.BlocksAdvance(hero, e.GetPosition())) continue;
                    int eHp = e.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                    int eMaxHp = e.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
                    if (eMaxHp <= 0) eMaxHp = 1;
                    long missingPct = ((long)(eMaxHp - eHp) * 10000L) / (long)eMaxHp;
                    long score = 10000L + missingPct - (dsq / 10000000L);
                    if (score > bestScore || (score == bestScore && bestTarget != null && e.ActorId < bestTarget.ActorId))
                    {
                        bestScore = score;
                        bestTarget = e;
                    }
                }

                if (bestTarget == null)
                {
                    continue;
                }

                int advD4 = EvaluateCombatAdvantageD4(hero, 4000);
                if (advD4 >= 1200)
                {
                    hero.m_AISystem.SetGankParam(true, nowMs, bestTarget);
                }
                else if (advD4 <= -2200 && !battle.IsPveMobaMode())
                {
                    EscapeParam esc = hero.m_AISystem.GetBevCmdEscapeParam();
                    if (esc != null)
                    {
                        esc.bTrigger = true;
                        esc.escapeType = Bev_HeroEscapeType.BEVESCAPE_GANK;
                    }
                }
            }
        }

        // =========================================================================
        // 3. 1Hz Team Macro Commander & Player Signal Coordination
        // =========================================================================

        public static void TickMacroCommander(Battle battle)
        {
            if (battle == null) return;
            WemobaSmartAiV2.EnsureBattleFresh(battle);
            EnsureBattleFresh(battle);

            int nowMs = battle.AccuTime;
            if (nowMs >= _lastMacroTickMs && (nowMs - _lastMacroTickMs < MACRO_TICK_INTERVAL_MS))
            {
                return;
            }
            _lastMacroTickMs = nowMs;

            TickTeamMacro(battle, BattleTeamType.TeamType_Blue, nowMs);
            TickTeamMacro(battle, BattleTeamType.TeamType_Red, nowMs);
            if (ThreeLaneMap(battle))
            {
                ApplyTeamLanes(battle.BlueTeam, nowMs);
                ApplyTeamLanes(battle.RedTeam, nowMs);
            }
        }

        private static void ApplyTeamLanes(BattleTeam team, int now)
        {
            if (team == null || team.Members == null) return;
            int idx = TeamToIndex(team.m_TeamType);
            bool push = _teamMacro[idx].DirectiveType == DIRECTIVE_GATHER_PUSH &&
                _teamMacro[idx].ExpireMs > now && PushAllowed(idx, now) && _lanes[idx].Count > 1;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor a = team.Members[i];
                int home;
                if (a == null || a.ActorType != 0 || !_homeLane.TryGetValue(a.ActorId, out home) ||
                    WemobaSmartAiV2.ResolveHeroAiTier(a) == WemobaSmartAiV2.TIER_VANILLA ||
                    WemobaSmartAiV2.ReturningToTower(a)) continue;
                if (DefendingBaron(idx, a.ActorId))
                {
                    if (!WemobaSmartAiV2.IsHeroInEscapeNode(a))
                        SetLane(a, _teamMacro[idx].VisibleBaronId == 0 ? home : _teamMacro[idx].DefensePath);
                    continue;
                }
                if (push && WemobaSmartAiV2.IsHeroInEscapeNode(a)) continue;
                SetLane(a, push && IsAliveActor(a) ? _teamMacro[idx].BestPushPathId : home);
            }
        }

        internal static BattleActor FindTeamBase(BattleTeam team)
        {
            if (team == null || team.Members == null) return null;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a != null && a.ActorType == 6 && IsAliveActor(a))
                {
                    return a;
                }
            }
            return null;
        }

        internal static bool ThreeLaneMap(Battle battle)
        {
            int id = BattleServerLogicCtrl.iMapID;
            return (id == 1901 || id == 1902 || id == 1913 || id == 1914) && !battle.IsPveMobaMode();
        }

        internal static bool WonTeamFight(int allyAlive, int allyDead, int enemyRoster, int enemyDead)
        {
            int combatAdvantage = enemyDead - allyDead;
            bool wonTeamFight = enemyDead >= 2 || (combatAdvantage >= 2 && allyAlive >= 2);
            return enemyRoster == 1 ? enemyDead == 1 : wonTeamFight;
        }

        // Use the spawn table's lane IDs even with sparse teams or after a temporary push.
        private static List<int> CacheLanes(Battle battle, BattleTeam team)
        {
            int idx = TeamToIndex(team.m_TeamType);
            AIMapPathSystem sys = battle.m_AIMapPathSystem;
            if (idx < 0 || sys == null || sys.m_MobaPathList == null) return null;
            List<int> paths = _lanes[idx];
            if (paths.Count < LaneIds[idx].Length)
            {
                paths.Clear();
                for (int i = 0; i < LaneIds[idx].Length; ++i)
                {
                    int pid = LaneIds[idx][i];
                    List<LogicVector3> points = sys.GetMobaSeekPath(pid);
                    if (points != null && points.Count >= 2) paths.Add(pid);
                }
            }
            if (paths.Count == 0 || team.Members == null) return paths;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor a = team.Members[i];
                if (a == null || a.ActorType != 0 || _homeLane.ContainsKey(a.ActorId)) continue;
                int pid = a.GetMobaPathID();
                List<LogicVector3> original = sys.GetMobaSeekPath(pid);
                if (original != null && original.Count >= 2) _homeLane[a.ActorId] = pid;
                else if (paths.Count == LaneIds[idx].Length)
                    _homeLane[a.ActorId] = paths[(a.ActorId & int.MaxValue) % paths.Count];
            }
            return paths;
        }

        private static void SetLane(BattleActor hero, int pid)
        {
            if (pid < 0 || hero.GetMobaPathID() == pid) return;
            hero.SetMobaPathID(pid);
            // SetMobaPathID only writes an integer. End a cached lane walk once, never a combat/escape node.
            if (hero.m_AISystem == null || hero.m_AISystem.m_BevRootNode == null) return;
            BevActionSeekPath walk = hero.m_AISystem.m_BevRootNode.GetActiveNode() as BevActionSeekPath;
            if (walk != null) walk.OnLeaveFinished();
        }

        private static bool PushAllowed(int idx, int now)
        {
            return _teamSignals[idx].ExpireMs <= now &&
                (_teamMacro[idx].DirectiveType != DIRECTIVE_DEFEND_BASE_RECALL || _teamMacro[idx].ExpireMs <= now);
        }

        internal static void RestoreOrPush(BattleActor actor, bool powerPlay)
        {
            Battle battle = actor.OwnerBattle;
            EnsureBattleFresh(battle);
            BattleTeam team = actor.Team;
            List<int> paths = CacheLanes(battle, team);
            int pid;
            if (paths == null || !_homeLane.TryGetValue(actor.ActorId, out pid)) return;
            int idx = TeamToIndex(team.m_TeamType);
            // ChangePvcSeekPathID is called inside BevActionTp._DoExit, before it clears the active node.
            if (powerPlay && paths.Count > 1 && PushAllowed(idx, battle.AccuTime))
            {
                LogicVector3 pos;
                int push = _teamMacro[idx].DirectiveType == DIRECTIVE_GATHER_PUSH && _teamMacro[idx].ExpireMs > battle.AccuTime
                    ? _teamMacro[idx].BestPushPathId : SelectWeakestPushPath(battle, team, battle.GetOppositeTeam(team), out pos);
                if (paths.Contains(push)) pid = push;
            }
            SetLane(actor, pid);
        }

        private static int CollectValidTeamPaths(Battle battle, BattleTeam myTeam, List<int> outPaths)
        {
            outPaths.Clear();
            if (battle == null || myTeam == null) return 0;
            AIMapPathSystem pathSys = battle.m_AIMapPathSystem;
            if (pathSys == null || pathSys.m_MobaPathList == null) return 0;

            if (ThreeLaneMap(battle))
            {
                List<int> stable = CacheLanes(battle, myTeam);
                if (stable != null) outPaths.AddRange(stable);
                return outPaths.Count;
            }

            if (pathSys.m_PvcSeekPathCache != null)
            {
                List<int> cached = null;
                if (pathSys.m_PvcSeekPathCache.TryGetValue(myTeam.m_TeamType, out cached) && cached != null)
                {
                    for (int i = 0; i < cached.Count; i++)
                    {
                        int pid = cached[i];
                        if (pid >= 0 && pathSys.m_MobaPathList.ContainsKey(pid) && !outPaths.Contains(pid))
                        {
                            outPaths.Add(pid);
                        }
                    }
                }
            }

            if (myTeam.Members != null)
            {
                List<BattleActor> members = myTeam.Members;
                for (int i = 0; i < members.Count; i++)
                {
                    BattleActor m = members[i];
                    if (m != null && m.ActorType == 0)
                    {
                        int pid = m.GetMobaPathID();
                        if (pid >= 0 && pathSys.m_MobaPathList.ContainsKey(pid) && !outPaths.Contains(pid))
                        {
                            outPaths.Add(pid);
                        }
                    }
                }
            }
            return outPaths.Count;
        }

        private static long LaneDistanceSq(LogicVector3 point, List<LogicVector3> path)
        {
            long best = DistSqXZ(point, path[0]);
            for (int k = 1; k < path.Count; ++k)
            {
                long d = DistPointToSegmentSqXZ(point, path[k - 1], path[k]);
                if (d < best) best = d;
            }
            return best;
        }

        // A shielded crystal can be the last waypoint on every lane. Assign
        // each tower to just one polyline, even where the highland lanes merge.
        internal static BattleActor FindReturnTower(BattleActor owner, BattleActor crystal, bool nearEnd,
            out LogicVector3 stage)
        {
            stage = LogicVector3.zero;
            Battle battle = owner.OwnerBattle;
            AIMapPathSystem sys = battle.GetAIMapPathSystem();
            int current = owner.GetMobaPathID();
            CollectValidTeamPaths(battle, owner.Team, _candidatePathBuf);
            if (sys.GetMobaSeekPath(current) != null && !_candidatePathBuf.Contains(current))
                _candidatePathBuf.Add(current);
            int map = BattleServerLogicCtrl.iMapID;
            if ((map == 1 || map == 3) && !battle.IsPveMobaMode())
            {
                // A sparse 1v1 roster need not have populated both lane IDs.
                int first = owner.Team.m_TeamType == BattleTeamType.TeamType_Red ? 3 : 1;
                for (int id = first; id <= first + 1; ++id)
                    if (sys.GetMobaSeekPath(id) != null && !_candidatePathBuf.Contains(id)) _candidatePathBuf.Add(id);
            }

            LogicVector3 here = owner.actorInfo.Position, home = owner.actorInfo.m_SpawnPos;
            BattleActor best = null;
            int bestLane = -1;
            long bestSq = long.MaxValue;
            List<BattleActor> towers = WemobaAiVisionAndDodge.Alive(crystal.Team, 5);
            for (int i = 0; i < towers.Count; ++i)
            {
                BattleActor t = towers[i];
                if (t.ActorType != 5 || !WemobaSmartAiV2.IsBuildingDamageable(owner, t)) continue;
                LogicVector3 pos = t.actorInfo.Position;
                int lane = -1;
                long nearest = long.MaxValue;
                for (int j = 0; j < _candidatePathBuf.Count; ++j)
                {
                    int pid = _candidatePathBuf[j];
                    List<LogicVector3> path = sys.GetMobaSeekPath(pid);
                    if (path == null || path.Count < 2) continue;
                    long d = LaneDistanceSq(pos, path);
                    if (d < nearest || (d == nearest && lane != current && (pid == current || pid < lane)))
                    {
                        nearest = d;
                        lane = pid;
                    }
                }
                // Frontmost on the current lane, otherwise nearest to the hero.
                bool local = lane == current;
                long score = DistSqXZ(pos, local ? home : here);
                if (best != null)
                {
                    if (!local && bestLane == current) continue;
                    if (local == (bestLane == current) &&
                        (score > bestSq || (score == bestSq && t.ActorId >= best.ActorId))) continue;
                }
                best = t;
                bestSq = score;
                bestLane = lane;
            }
            if (best == null) return null;
            LogicVector3 tower = best.actorInfo.Position;
            if (!nearEnd)
            {
                // Also catch a hero that slipped past its own lane's front tower.
                if (bestLane != current || DistSqXZ(here, crystal.actorInfo.Position) >=
                    DistSqXZ(tower, crystal.actorInfo.Position) || DistSqXZ(here, home) <= bestSq) return null;
            }
            if (!battle.IsPveMobaMode() && !WemobaSurrenderAndModeRules.IsAramMap(map)) SetLane(owner, bestLane);
            stage = OffsetToward(tower, home, WemobaSmartAiV2.GetSpecificTowerRangeD4(best, owner) + 18000);
            return best;
        }

        private static int SelectWeakestPushPath(Battle battle, BattleTeam myTeam, BattleTeam enemyTeam, out LogicVector3 pushTargetPos)
        {
            pushTargetPos = default(LogicVector3);
            BattleActor enemyBase = FindTeamBase(enemyTeam);
            bool enemyBaseProtected = (enemyBase != null && enemyBase.mKBNode != null && enemyBase.mKBNode.HasBefore());
            if (enemyBase != null && !enemyBaseProtected)
            {
                pushTargetPos = enemyBase.GetPosition();
            }

            int pathCount = CollectValidTeamPaths(battle, myTeam, _candidatePathBuf);
            if (pathCount <= 0)
            {
                return -1;
            }
            int bestPathId = _candidatePathBuf[0];

            AIMapPathSystem pathSys = battle.m_AIMapPathSystem;
            if (pathSys == null || enemyTeam == null || enemyTeam.Members == null)
            {
                return bestPathId;
            }

            BattleActor myBase = FindTeamBase(myTeam);
            LogicVector3 myHomeRef = (myBase != null) ? myBase.GetPosition() : default(LogicVector3);

            int bestTowerCount = 999;
            BattleActor bestFrontTower = null;
            List<BattleActor> enemies = enemyTeam.Members;
            for (int p = 0; p < pathCount; p++)
            {
                int pid = _candidatePathBuf[p];
                List<LogicVector3> pts = pathSys.GetMobaSeekPath(pid);
                if (pts == null || pts.Count == 0) continue;

                int laneTowers = 0;
                BattleActor frontTower = null;
                long frontDistSq = long.MaxValue;
                LogicVector3 startPt = pts[0];

                for (int i = 0; i < enemies.Count; i++)
                {
                    BattleActor t = enemies[i];
                    if (!IsAliveActor(t) || t.ActorType != 5) continue;
                    LogicVector3 tPos = t.GetPosition();

                    long distance = LaneDistanceSq(tPos, pts);
                    bool onLane = distance <= 220000L * 220000L;
                    if (onLane && BattleServerLogicCtrl.iMapID == 1901 && !battle.IsPveMobaMode())
                    {
                        // Highland lanes overlap the old 22m disk. Assign each tower once, ties by lane order.
                        for (int q = 0; q < pathCount; ++q)
                        {
                            if (p == q) continue;
                            long other = LaneDistanceSq(tPos, pathSys.GetMobaSeekPath(_candidatePathBuf[q]));
                            if (other < distance || (other == distance && q < p)) { onLane = false; break; }
                        }
                    }
                    if (onLane)
                    {
                        laneTowers++;
                        long dStart = DistSqXZ(tPos, startPt);
                        if (dStart < frontDistSq || (dStart == frontDistSq && frontTower != null && t.ActorId < frontTower.ActorId))
                        {
                            frontDistSq = dStart;
                            frontTower = t;
                        }
                    }
                }

                // Never pick a lane claiming 0 towers if enemy base is still tower-shielded (e.g. a jungle/helper path)
                if (laneTowers == 0 && enemyBaseProtected)
                {
                    continue;
                }

                if (laneTowers < bestTowerCount)
                {
                    bestTowerCount = laneTowers;
                    bestPathId = pid;
                    bestFrontTower = frontTower;
                    if (frontTower != null)
                    {
                        // Stop 13.0m on OUR side of the frontmost alive tower (outside 11.5m tower range) so bots never idle under enemy turrets!
                        pushTargetPos = OffsetToward(frontTower.GetPosition(), startPt, 130000);
                    }
                    else if (enemyBase != null && !enemyBaseProtected)
                    {
                        pushTargetPos = OffsetToward(enemyBase.GetPosition(), startPt, 110000);
                    }
                }
            }

            // Hard safety fallback: if enemyBase is STILL protected by towers and no lane matched, target nearest damageable enemy tower!
            if (bestFrontTower == null && enemyBaseProtected)
            {
                BattleActor nearestDamageableTower = null;
                long nearestDistSq = long.MaxValue;
                for (int i = 0; i < enemies.Count; i++)
                {
                    BattleActor t = enemies[i];
                    if (!IsAliveActor(t) || t.ActorType != 5) continue;
                    if (t.mKBNode != null && t.mKBNode.HasBefore()) continue;
                    long d = DistSqXZ(t.GetPosition(), myHomeRef);
                    if (d < nearestDistSq || (d == nearestDistSq && nearestDamageableTower != null && t.ActorId < nearestDamageableTower.ActorId))
                    {
                        nearestDistSq = d;
                        nearestDamageableTower = t;
                    }
                }
                if (nearestDamageableTower != null)
                {
                    pushTargetPos = OffsetToward(nearestDamageableTower.GetPosition(), myHomeRef, 130000);
                }
                else
                {
                    return -1;
                }
            }

            return bestPathId;
        }

        private static BattleActor FindActiveDragon(Battle battle)
        {
            if (battle == null || battle.WhiteTeam == null || battle.WhiteTeam.Members == null)
            {
                return null;
            }
            List<BattleActor> neutrals = battle.WhiteTeam.Members;
            for (int i = 0; i < neutrals.Count; i++)
            {
                BattleActor n = neutrals[i];
                if (IsAliveActor(n) && n.ActorType == 3)
                {
                    return n;
                }
            }
            return null;
        }

        private static bool HasSmiteSkill(BattleActor hero)
        {
            if (hero == null || hero.behavior == null || hero.behavior.mobaSkills == null) return false;
            List<MobaSkill> skills = hero.behavior.mobaSkills;
            for (int i = 0; i < skills.Count; i++)
            {
                MobaSkill sk = skills[i];
                if (sk != null && sk.skillData != null)
                {
                    if (sk.skillData.iRole == 24000007 || sk.skillData.iSkillId == 9000009)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // A hidden siege may alert the base but cannot redirect a lane.
        // Recompute at the normal macro cadence so ApplyTeamLanes restores home paths after the siege.
        private static bool DefendingBaron(int idx, int actorId)
        {
            return idx >= 0 && actorId > 0 &&
                (actorId == _teamMacro[idx].Defender1 || actorId == _teamMacro[idx].Defender2);
        }

        private static void AssignBaronDefense(Battle battle, BattleTeam team, BattleTeam enemy, int idx)
        {
            _teamMacro[idx].DefensePath = _teamMacro[idx].Defender1 = _teamMacro[idx].Defender2 = 0;
            List<BattleActor> monsters = WemobaAiVisionAndDodge.Alive(enemy, 2);
            BattleActor threat = null;
            BattleActor alarm = null;
            long nearest = long.MaxValue;
            for (int i = 0; i < monsters.Count; ++i)
            {
                BattleActor m = monsters[i];
                if (!WemobaSmartAiV2.IsLaneBaron(m) || !IsAliveActor(m)) continue;
                bool visible = WemobaAiVisionAndDodge.IsEnemyFairlyVisibleToTeam(team, m);
                List<BattleActor> buildings = WemobaAiVisionAndDodge.Alive(team, 5);
                for (int j = 0; j < buildings.Count; ++j)
                {
                    BattleActor t = buildings[j];
                    if (!IsAliveActor(t) || (t.ActorType != 5 && t.ActorType != 6)) continue;
                    if (!visible)
                    {
                        // Crisis is a binary alert. Hidden coordinates must not affect lane or responder selection.
                        if (t.ActorType == 6 && DistSqXZ(m.actorInfo.Position, t.actorInfo.Position) <= DIST_BASE_CRISIS_SQ)
                            alarm = t;
                        continue;
                    }
                    if (!WemobaAiVisionAndDodge.CanTarget(t, m)) continue;
                    long d = DistSqXZ(m.actorInfo.Position, t.actorInfo.Position);
                    long reach = t.ActorType == 6 ? DIST_BASE_CRISIS_D4 : WemobaSmartAiV2.GetSpecificTowerRangeD4(t, m);
                    if (d > reach * reach) continue;
                    if (t.ActorType == 6) d -= DIST_BASE_CRISIS_SQ;
                    if (d < nearest || (d == nearest && m.ActorId < threat.ActorId))
                    {
                        threat = m;
                        nearest = d;
                    }
                }
            }
            if (alarm != null && nearest >= 0) threat = null;
            if (threat == null && alarm == null) return;
            _teamMacro[idx].VisibleBaronId = threat == null ? 0 : threat.ActorId;
            _teamMacro[idx].DefensePos = (threat ?? alarm).actorInfo.Position;

            long best = long.MaxValue;
            for (int i = 0; threat != null && i < _lanes[idx].Count; ++i)
            {
                int pid = _lanes[idx][i];
                long d = LaneDistanceSq(threat.actorInfo.Position, battle.m_AIMapPathSystem.GetMobaSeekPath(pid));
                if (d >= best) continue;
                best = d;
                _teamMacro[idx].DefensePath = pid;
            }
            long first = long.MaxValue, second = long.MaxValue;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor a = team.Members[i];
                if (!IsAliveActor(a) || a.ActorType != 0 || a.behavior == null || a.behavior.HasBuff(30000017) ||
                    (WemobaSmartAiV2.ResolveHeroAiTier(a) == WemobaSmartAiV2.TIER_VANILLA &&
                     !WemobaSmartAiV2.IsOfflineEasyBotHero(a))) continue;
                long d = DistSqXZ(a.actorInfo.Position, _teamMacro[idx].DefensePos);
                if (d < first || (d == first && a.ActorId < _teamMacro[idx].Defender1))
                {
                    second = first;
                    _teamMacro[idx].Defender2 = _teamMacro[idx].Defender1;
                    first = d;
                    _teamMacro[idx].Defender1 = a.ActorId;
                }
                else if (d < second || (d == second && a.ActorId < _teamMacro[idx].Defender2))
                {
                    second = d;
                    _teamMacro[idx].Defender2 = a.ActorId;
                }
            }
        }

        private static void TickTeamMacro(Battle battle, BattleTeamType teamType, int nowMs)
        {
            int idx = TeamToIndex(teamType);
            if (idx < 0) return;

            BattleTeam myTeam = GetOwnTeam(battle, teamType);
            BattleTeam enemyTeam = GetEnemyTeam(battle, teamType);
            if (myTeam == null || enemyTeam == null || myTeam.Members == null || enemyTeam.Members == null)
            {
                return;
            }

            bool threeLanes = ThreeLaneMap(battle);
            if (threeLanes)
            {
                CacheLanes(battle, myTeam);
                AssignBaronDefense(battle, myTeam, enemyTeam, idx);
            }

            // Reset expired directive
            if (_teamMacro[idx].ExpireMs <= nowMs)
            {
                _teamMacro[idx].DirectiveType = DIRECTIVE_NONE;
                _teamMacro[idx].RecallActorId1 = 0;
                _teamMacro[idx].RecallActorId2 = 0;
            }

            // Count alive/dead heroes
            int allyAlive = 0, allyDead = 0;
            int enemyAlive = 0;
            int enemyDead = 0;
            List<BattleActor> allies = myTeam.Members;
            List<BattleActor> enemies = enemyTeam.Members;

            for (int i = 0; i < allies.Count; i++)
            {
                BattleActor a = allies[i];
                if (a != null && a.ActorType == 0 && a.actorInfo != null)
                {
                    if (a.actorInfo.IsDead()) allyDead++;
                    else allyAlive++;
                }
            }
            for (int i = 0; i < enemies.Count; i++)
            {
                BattleActor e = enemies[i];
                if (e != null && e.ActorType == 0 && e.actorInfo != null)
                {
                    if (e.actorInfo.IsDead()) enemyDead++;
                    else enemyAlive++;
                }
            }

            // Priority 1: Base / Crystal Crisis -> Assign 1~2 alive AI to recall & defend
            BattleActor myBase = FindTeamBase(myTeam);
            if (myBase != null)
            {
                LogicVector3 basePos = myBase.actorInfo.Position;
                bool enemyThreatNearBase = false;

                for (int i = 0; i < enemies.Count; i++)
                {
                    BattleActor e = enemies[i];
                    if (!IsAliveActor(e)) continue;
                    if (e.ActorType == 0 || e.ActorType == 1 || WemobaSmartAiV2.IsLaneBaron(e))
                    {
                        if (DistSqXZ(basePos, e.actorInfo.Position) <= DIST_BASE_CRISIS_SQ)
                        {
                            enemyThreatNearBase = true;
                            break;
                        }
                    }
                }

                // Only trigger base-defense recall when an enemy hero/minion/baron is ACTUALLY threatening the base!
                // Never permanently loop 2 bots in recall simply because base HP previously dropped below 80%.
                if (enemyThreatNearBase)
                {
                    _teamMacro[idx].DirectiveType = DIRECTIVE_DEFEND_BASE_RECALL;
                    _teamMacro[idx].TargetPos = basePos;
                    _teamMacro[idx].ExpireMs = nowMs + 4000;
                    _teamMacro[idx].RecallActorId1 = 0;
                    _teamMacro[idx].RecallActorId2 = 0;

                    BattleActor localOwner = LanHooks.ShouldUseAuthoritativeNav() ? null : BattleUitls.GetOwnerControlledActor();
                    int assigned = 0;
                    for (int i = 0; i < allies.Count && assigned < 2; i++)
                    {
                        BattleActor a = allies[i];
                        if (!IsAliveActor(a) || a.ActorType != 0) continue;
                        if (LanHooks.ShouldSkipGankGroupMember(localOwner, a) ||
                            (WemobaSmartAiV2.ResolveHeroAiTier(a) == WemobaSmartAiV2.TIER_VANILLA &&
                             !DefendingBaron(idx, a.ActorId)))
                        {
                            continue;
                        }
                        if (!WemobaSmartAiV2.CanRecallForBase(a)) continue;
                        if (assigned == 0) _teamMacro[idx].RecallActorId1 = a.ActorId;
                        else _teamMacro[idx].RecallActorId2 = a.ActorId;
                        assigned++;
                    }
                    return;
                }
            }

            // Only losses, never a larger starting roster, can trigger the push.
            int enemyRoster = enemyAlive + enemyDead;
            bool won = WonTeamFight(allyAlive, allyDead, enemyRoster, enemyDead);
            if (won && (threeLanes || enemyRoster > 1) && (!threeLanes || PushAllowed(idx, nowMs)))
            {
                LogicVector3 pushPos;
                int bestPathId = SelectWeakestPushPath(battle, myTeam, enemyTeam, out pushPos);
                if (bestPathId >= 0)
                {
                    _teamMacro[idx].DirectiveType = DIRECTIVE_GATHER_PUSH;
                    _teamMacro[idx].TargetPos = pushPos;
                    _teamMacro[idx].BestPushPathId = bestPathId;
                    _teamMacro[idx].ExpireMs = nowMs + 5000;
                    if (!threeLanes && _candidatePathBuf.Count > 1 &&
                        !WemobaSurrenderAndModeRules.IsAramMap(BattleServerLogicCtrl.iMapID) && !battle.IsPveMobaMode())
                    {
                        for (int i = 0; i < allies.Count; i++)
                        {
                            BattleActor a = allies[i];
                            if (!IsAliveActor(a) || a.ActorType != 0 || WemobaSmartAiV2.IsHeroInEscapeNode(a) ||
                                WemobaSmartAiV2.ResolveHeroAiTier(a) == WemobaSmartAiV2.TIER_VANILLA ||
                                WemobaSmartAiV2.ReturningToTower(a)) continue;
                            if (a.GetMobaPathID() != bestPathId) a.SetMobaPathID(bestPathId);
                        }
                    }
                    return;
                }
            }
            if (threeLanes && _teamMacro[idx].DirectiveType == DIRECTIVE_GATHER_PUSH)
                _teamMacro[idx] = default(TeamMacroState);

            // Priority 3: Dragon / Baron Contest (mid-late game advantage or enemy spotted on dragon)
            if (nowMs >= 120000)
            {
                BattleActor dragon = FindActiveDragon(battle);
                if (dragon != null)
                {
                    LogicVector3 dragonPos = dragon.GetPosition();
                    bool enemyOnDragon = false;
                    for (int i = 0; i < enemies.Count; i++)
                    {
                        BattleActor e = enemies[i];
                        if (IsAliveActor(e) && e.ActorType == 0)
                        {
                            if (DistSqXZ(dragonPos, e.GetPosition()) <= DIST_DRAGON_CONTEST_SQ &&
                                WemobaAiVisionAndDodge.IsPointVisibleToTeam(myTeam, e.GetPosition()))
                            {
                                enemyOnDragon = true;
                                break;
                            }
                        }
                    }

                    bool teamAdvantage = (allyAlive >= enemyAlive + 1 && allyAlive >= 3);
                    if (enemyOnDragon || teamAdvantage)
                    {
                        int healthyNear = 0;
                        bool hasSmiter = false;
                        for (int i = 0; i < allies.Count; i++)
                        {
                            BattleActor a = allies[i];
                            if (!IsAliveActor(a) || a.ActorType != 0) continue;
                            int hp = a.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                            int maxHp = a.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
                            if (maxHp > 0 && ((long)hp * 100L) >= ((long)maxHp * 55L))
                            {
                                if (DistSqXZ(a.GetPosition(), dragonPos) <= 320000L * 320000L)
                                {
                                    healthyNear++;
                                    if (HasSmiteSkill(a)) hasSmiter = true;
                                }
                            }
                        }

                        if (healthyNear >= 2 || (hasSmiter && healthyNear >= 1))
                        {
                            _teamMacro[idx].DirectiveType = DIRECTIVE_CONTEST_DRAGON;
                            _teamMacro[idx].TargetPos = dragonPos;
                            _teamMacro[idx].ExpireMs = nowMs + 4000;
                        }
                    }
                }
            }
        }

        public static void NotifyTeamSignal(int teamType, int senderActorId, int signalId, int posX_D4, int posZ_D4)
        {
            int idx = TeamIntToIndex(teamType);
            if (idx < 0) return;

            int nowMs = 0;
            if (BattleDriver.Instance != null && BattleDriver.Instance.CurrentBattle != null)
            {
                nowMs = BattleDriver.Instance.CurrentBattle.AccuTime;
            }

            int directive = DIRECTIVE_GATHER_PUSH;
            // Map common MOBA quick-signal IDs:
            // Retreat / Danger -> ForceRetreat; Defend -> DefendBaseRecall; Dragon/Boss -> ContestDragon
            if (signalId == 2 || signalId == 4 || signalId == 102)
            {
                directive = DIRECTIVE_FORCE_RETREAT;
            }
            else if (signalId == 3 || signalId == 103)
            {
                directive = DIRECTIVE_CONTEST_DRAGON;
            }
            else if (signalId == 5 || signalId == 105)
            {
                directive = DIRECTIVE_DEFEND_BASE_RECALL;
            }

            _teamSignals[idx].SenderActorId = senderActorId;
            _teamSignals[idx].SignalId = signalId;
            _teamSignals[idx].DirectiveType = directive;
            _teamSignals[idx].TargetPos = new LogicVector3(posX_D4, 0, posZ_D4);
            _teamSignals[idx].ExpireMs = nowMs + SIGNAL_DURATION_MS;
        }

        public static bool TryGetMacroDirective(BattleActor owner, out int directiveType, out LogicVector3 targetPos)
        {
            directiveType = DIRECTIVE_NONE;
            targetPos = default(LogicVector3);

            if (!IsAliveActor(owner) || owner.OwnerBattle == null || owner.Team == null)
            {
                return false;
            }

            int idx = TeamToIndex(owner.Team.m_TeamType);
            if (idx < 0) return false;

            int nowMs = owner.OwnerBattle.AccuTime;

            // Highest safety override: never chase into enemy fountain
            if (IsNearEnemyFountainDanger(owner))
            {
                directiveType = DIRECTIVE_FORCE_RETREAT;
                BattleActor myBase = FindTeamBase(owner.Team);
                if (myBase != null)
                {
                    targetPos = myBase.GetPosition();
                }
                return true;
            }

            // Player quick-signal takes priority while active (12,000ms)
            if (_teamSignals[idx].DirectiveType != DIRECTIVE_NONE && _teamSignals[idx].ExpireMs > nowMs)
            {
                directiveType = _teamSignals[idx].DirectiveType;
                targetPos = _teamSignals[idx].TargetPos;
                return true;
            }

            bool recall = _teamMacro[idx].DirectiveType == DIRECTIVE_DEFEND_BASE_RECALL &&
                _teamMacro[idx].ExpireMs > nowMs && (owner.ActorId == _teamMacro[idx].RecallActorId1 ||
                owner.ActorId == _teamMacro[idx].RecallActorId2) && WemobaSmartAiV2.CanRecallForBase(owner);
            if (DefendingBaron(idx, owner.ActorId) && !recall)
            {
                targetPos = _teamMacro[idx].DefensePos;
                if (_teamMacro[idx].VisibleBaronId != 0)
                {
                    BattleActor dragon = owner.OwnerBattle.ActorManager.GetActorById(_teamMacro[idx].VisibleBaronId);
                    if (!WemobaSmartAiV2.IsLaneBaron(dragon) || !WemobaAiVisionAndDodge.CanTarget(owner, dragon))
                    {
                        BattleActor crystal = FindTeamBase(owner.Team);
                        if (crystal == null || _teamMacro[idx].DirectiveType != DIRECTIVE_DEFEND_BASE_RECALL) return false;
                        targetPos = crystal.actorInfo.Position;
                    }
                }
                directiveType = DIRECTIVE_DEFEND_BARON;
                return true;
            }

            // Team 1Hz macro directive
            if (_teamMacro[idx].DirectiveType != DIRECTIVE_NONE && _teamMacro[idx].ExpireMs > nowMs)
            {
                if (_teamMacro[idx].DirectiveType == DIRECTIVE_DEFEND_BASE_RECALL)
                {
                    if (recall)
                    {
                        directiveType = DIRECTIVE_DEFEND_BASE_RECALL;
                        targetPos = _teamMacro[idx].TargetPos;
                        return true;
                    }
                    return false;
                }
                directiveType = _teamMacro[idx].DirectiveType;
                targetPos = _teamMacro[idx].TargetPos;
                return true;
            }

            return false;
        }

        // =========================================================================
        // 4. Dynamic Counter-Itemization & Full-Slot Transitional Item Swapping
        // =========================================================================

        private static bool HasItem(List<CSArmDataOne> armList, uint armId)
        {
            if (armList == null) return false;
            for (int i = 0; i < armList.Count; i++)
            {
                if (armList[i].dwArmID == armId) return true;
            }
            return false;
        }

        private static bool TryBuyItemDirect(AIPVPArm aiArm, ActorInfo actorInfo, uint armId)
        {
            if (actorInfo == null || actorInfo.battleActor == null || armId == 0u) return false;
            PVPArmDesc desc = ArmDataBase.GetPVPArmDesc(armId);
            if (desc == null || desc.dwPrice == 0u || (uint)actorInfo.Money < desc.dwPrice)
            {
                return false;
            }

            if (MobaGameType.gameType == GameType.PVP)
            {
                if (NetSyncMessage.Inst != null)
                {
                    NetSyncMessage.Inst.BattleSVRTradeArmRequest(3, (uint)actorInfo.Money, actorInfo.battleActor.ActorId, armId);
                    return true;
                }
                return false;
            }

            if (CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
            {
                int modMoney = 0;
                if (WemobaShopAndGems.BuyArm(CoreEntry.gameContext.battleInfo, armId, actorInfo, (uint)actorInfo.Money, ref modMoney))
                {
                    actorInfo.ConsumeMoney += modMoney;
                    return true;
                }
            }
            return false;
        }

        private static bool TrySellItemDirect(ActorInfo actorInfo, uint armId)
        {
            if (actorInfo == null || actorInfo.battleActor == null || armId == 0u) return false;
            if (MobaGameType.gameType == GameType.PVP)
            {
                if (NetSyncMessage.Inst != null)
                {
                    NetSyncMessage.Inst.BattleSVRTradeArmRequest(4, (uint)actorInfo.Money, actorInfo.battleActor.ActorId, armId);
                    return true;
                }
                return false;
            }

            if (CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
            {
                return LanHooks.SellArmDeterministicInt(CoreEntry.gameContext.battleInfo, actorInfo.battleActor, armId);
            }
            return false;
        }

        public static void OnBotPreAutoBuy(AIPVPArm aiArm)
        {
            // Re-entrancy guard: SellMoney/ConsumeMoney setters synchronously invoke ActorInfo.moneyChanged -> AIPVPArm.MoneyChanged!
            if (_inAutoBuyGuard)
            {
                return;
            }
            if (aiArm == null || aiArm.mActorInfoRef == null || !aiArm.mActorInfoRef.IsAlive)
            {
                return;
            }
            if (aiArm.mRequestBuyItems != null && aiArm.mRequestBuyItems.Count > 0 &&
                !WemobaShopAndGems.HasSmiteSkill(aiArm.mActorInfoRef))
            {
                List<uint> removeKeys = null;
                foreach (KeyValuePair<uint, ArmRecommendRule.QuickBuyItem> kv in aiArm.mRequestBuyItems)
                {
                    if (WemobaShopAndGems.IsJungleKnifeArm(kv.Value != null ? kv.Value.itemId : kv.Key))
                    {
                        if (removeKeys == null) removeKeys = new List<uint>();
                        removeKeys.Add(kv.Key);
                    }
                }
                if (removeKeys != null)
                {
                    for (int i = 0; i < removeKeys.Count; i++)
                        aiArm.mRequestBuyItems.Remove(removeKeys[i]);
                }
            }
            ActorInfo actorInfo = aiArm.mActorInfoRef;
            if (actorInfo == null || actorInfo.battleActor == null || actorInfo.battleActor.IsInvalid)
            {
                return;
            }
            BattleActor owner = actorInfo.battleActor;
            if (WemobaSmartAiV2.ResolveHeroAiTier(owner) == WemobaSmartAiV2.TIER_VANILLA || !aiArm.CanBuyArm(false))
            {
                return;
            }
            if (owner.ActorType != 0 || owner.OwnerBattle == null || owner.Team == null)
            {
                return;
            }
            if (CoreEntry.gameContext == null || CoreEntry.gameContext.battleInfo == null)
            {
                return;
            }

            _inAutoBuyGuard = true;
            try
            {
                BattleInfo battleInfo = CoreEntry.gameContext.battleInfo;
                // BattleInfo keys m_ArmList strictly by behavior.objID (fallback ActorId)
                int objId = (actorInfo.behavior != null) ? actorInfo.behavior.objID : owner.ActorId;
                int nowMs = owner.OwnerBattle.AccuTime;
                int slotIdx = (owner.ActorId & 31);

                // Step A: Full 6-slot transitional item swap (free a slot for major items)
                int remainSlots = battleInfo.GetArmSlotRemainCount(objId);
                if (remainSlots == 0 && actorInfo.Money >= 1300 &&
                    (nowMs < _lastItemSwapMs[slotIdx] || (nowMs - _lastItemSwapMs[slotIdx] >= ITEM_SWAP_COOLDOWN_MS)))
                {
                    List<CSArmDataOne> armList = battleInfo.GetArmList(objId);
                    if (armList != null && armList.Count > 0)
                    {
                        uint cheapestArmId = 0u;
                        uint cheapestPrice = uint.MaxValue;
                        for (int i = 0; i < armList.Count; i++)
                        {
                            uint aid = armList[i].dwArmID;
                            if (aid == 0u) continue;
                            PVPArmDesc desc = ArmDataBase.GetPVPArmDesc(aid);
                            if (desc == null) continue;
                            if (desc.dwPrice > 0u && desc.dwPrice <= 650u && desc.dwPrice < cheapestPrice)
                            {
                                cheapestPrice = desc.dwPrice;
                                cheapestArmId = aid;
                            }
                        }

                        if (cheapestArmId != 0u)
                        {
                            // Stamp cooldown BEFORE selling so any synchronous moneyChanged callback cannot re-enter!
                            _lastItemSwapMs[slotIdx] = nowMs;
                            if (TrySellItemDirect(actorInfo, cheapestArmId))
                            {
                                remainSlots = battleInfo.GetArmSlotRemainCount(objId);
                            }
                        }
                    }
                }

                if (remainSlots <= 0 || actorInfo.Money < 1700)
                {
                    return;
                }

                // Step B: Analyze top-2 enemy carries' physical (EN_ATTR_ATK) vs magic (EN_ATTR_MAGIC) & peak armor
                BattleTeam enemyTeam = GetEnemyTeam(owner.OwnerBattle, owner.Team.m_TeamType);
                if (enemyTeam == null || enemyTeam.Members == null) return;

                int topAtk1 = 0;
                int topAtk2 = 0;
                int topAp1 = 0;
                int topAp2 = 0;
                int peakEnemyArmor = 0;

                List<BattleActor> enemies = enemyTeam.Members;
                for (int i = 0; i < enemies.Count; i++)
                {
                    BattleActor e = enemies[i];
                    if (e == null || e.ActorType != 0 || e.actorInfo == null || e.actorInfo.attrib == null) continue;
                    int eAtk = e.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ATK);
                    int eAp = e.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC);
                    int eArmor = e.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ARMOR);

                    if (eAtk > topAtk1)
                    {
                        topAtk2 = topAtk1;
                        topAtk1 = eAtk;
                    }
                    else if (eAtk > topAtk2)
                    {
                        topAtk2 = eAtk;
                    }

                    if (eAp > topAp1)
                    {
                        topAp2 = topAp1;
                        topAp1 = eAp;
                    }
                    else if (eAp > topAp2)
                    {
                        topAp2 = eAp;
                    }

                    if (eArmor > peakEnemyArmor)
                    {
                        peakEnemyArmor = eArmor;
                    }
                }

                int avgTopAtk = (topAtk1 + topAtk2) >> 1;
                int avgTopAp = (topAp1 + topAp2) >> 1;

                // Only guide defensive counter-items for bruisers/tanks or heroes needing survivability
                int myMaxHp = owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
                int myArmor = owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ARMOR);
                int myMr = owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC_DEF);
                bool needsDefense = (myMaxHp >= 2200 || (peakEnemyArmor >= 120 && myMaxHp >= 1800));
                if (!needsDefense) return;

                List<CSArmDataOne> ownedArms = battleInfo.GetArmList(objId);

                // High AD threat -> counter with verified Armor major item
                if (avgTopAtk >= 210 && avgTopAtk >= avgTopAp + 40 && myArmor < 180)
                {
                    uint targetArmorItem = 0u;
                    if (!HasItem(ownedArms, ARM_ID_KNIGHT_GLORY) && actorInfo.Money >= 2300)
                    {
                        targetArmorItem = ARM_ID_KNIGHT_GLORY;
                    }
                    else if (!HasItem(ownedArms, ARM_ID_THORNMAIL) && actorInfo.Money >= 1800)
                    {
                        targetArmorItem = ARM_ID_THORNMAIL;
                    }

                    if (targetArmorItem != 0u)
                    {
                        TryBuyItemDirect(aiArm, actorInfo, targetArmorItem);
                    }
                    return;
                }

                // High AP threat -> counter with verified Magic Resist major item
                if (avgTopAp >= 250 && avgTopAp >= avgTopAtk + 40 && myMr < 130)
                {
                    uint targetMrItem = 0u;
                    if (!HasItem(ownedArms, ARM_ID_BANSHEE_CROWN) && actorInfo.Money >= 1700)
                    {
                        targetMrItem = ARM_ID_BANSHEE_CROWN;
                    }
                    else if (!HasItem(ownedArms, ARM_ID_BLESSED_ARMOR) && actorInfo.Money >= 1800)
                    {
                        targetMrItem = ARM_ID_BLESSED_ARMOR;
                    }
                    else if (!HasItem(ownedArms, ARM_ID_IRON_AEGIS) && actorInfo.Money >= 2200)
                    {
                        targetMrItem = ARM_ID_IRON_AEGIS;
                    }

                    if (targetMrItem != 0u)
                    {
                        TryBuyItemDirect(aiArm, actorInfo, targetMrItem);
                    }
                }
            }
            finally
            {
                _inAutoBuyGuard = false;
            }
        }
    }
}
