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

        private struct HeroTacticalSlot
        {
            public int ActorId;
            public int LastVisionEvalMs;
            public int LastTargetSwitchMs;
            public int LastTargetActorId;
            public int LastTargetScore;
            public int LastHpSampleMs;
            public int LastHpSampleVal;
            public int RecentBurstLossPctD4;
            public bool InRetreatHysteresis;
            public int TowerAggroStartMs;
            public int HoldAaUntilMs;
            public int LastKiteMs;
        }

        private static readonly HeroTacticalSlot[] _slots = new HeroTacticalSlot[32];
        private static int _lastBattleStamp = 0;
        private static readonly List<LogicVector3> _kitePathBuf = new List<LogicVector3>(2);
        private static readonly SkillTriggerParam _skillCheckParam = new SkillTriggerParam();

        public static void ResetMatchState()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                _slots[i] = default(HeroTacticalSlot);
            }
            _lastBattleStamp = 0;
        }

        private static void EnsureBattleFresh(Battle battle)
        {
            if (battle == null) return;
            int stamp = battle.GetHashCode();
            if (stamp != _lastBattleStamp)
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    _slots[i] = default(HeroTacticalSlot);
                }
                _lastBattleStamp = stamp;
            }
        }

        private static int GetSlotIndex(BattleActor actor)
        {
            int id = actor.ActorId;
            int idx = (id & 31);
            if (_slots[idx].ActorId != id)
            {
                _slots[idx] = default(HeroTacticalSlot);
                _slots[idx].ActorId = id;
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
            if (WemobaLanSession.IsOnlineGame)
            {
                if (!WemobaLanSession.ShouldActorUseAutoAI(actor))
                {
                    return TIER_VANILLA;
                }
                return TIER_COMPETITIVE_SYMMETRIC;
            }

            // Offline modes: only act on AI-controlled heroes
            if (BattleUitls.IsPlayer(actor) && !actor.OwnerBattle.IsAutoBattle() && !actor.GetPVPMobaHostAI())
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
                return TIER_COMPETITIVE_SYMMETRIC;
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
            int cnt = 0;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor m = members[i];
                if (m != null && m.ActorType == 0) cnt++;
            }
            return cnt;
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
            List<BattleActor> members = team.Members;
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
            if (WemobaLanSession.IsOnlineGame) return 0;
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

        public static bool InterceptHeroUpdateVision(ActorAIHeroVisual visual)
        {
            if (visual == null || visual.m_Owner == null) return false;
            BattleActor owner = visual.m_Owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA) return false;

            Battle battle = owner.OwnerBattle;
            EnsureBattleFresh(battle);

            visual.OnCheckCmdTarget();
            if (owner.m_AISystem != null && owner.m_AISystem.GetAIAutoHostMode() == Bev_AIAutoHostMode.BEV_SEMI_AUTO)
            {
                return false;
            }
            if (owner.actorInfo.IsDead())
            {
                visual.m_Target = null;
                visual.OnCheckTargetChange();
                return true;
            }

            int nowMs = battle.AccuTime;
            int slotIdx = GetSlotIndex(owner);
            UpdateBurstHpTracker(ref _slots[slotIdx], owner, nowMs);

            // Validate existing lock state
            if (visual.m_LockTargetType == AILockTargetType.LOCK_NORMAL)
            {
                if (!visual.IsTargetValid(visual.m_Target) || !visual.IsTargetInVisual(visual.m_Target))
                {
                    visual.UnLockTarget();
                }
            }
            else if (visual.m_LockTargetType == AILockTargetType.LOCK_DURALTIME)
            {
                if (!visual.IsTargetValid(visual.m_Target) || (nowMs - visual.m_LockStartTime > visual.m_LockDual))
                {
                    visual.UnLockTarget();
                }
            }
            else if (visual.m_LockTargetType == AILockTargetType.LOCK_OUTVISUAL)
            {
                if (!visual.IsTargetValid(visual.m_Target) || !visual.IsTargetInVisualMax(visual.m_Target))
                {
                    visual.UnLockTarget();
                }
            }

            if (visual.m_LockTargetType != AILockTargetType.LOCK_NONE)
            {
                visual.OnCheckTargetChange();
                return true;
            }

            int adv = GetAsymmetricAdvantage(owner);
            int reevalMs = GetVisionReevalIntervalMs(tier, adv);
            bool curValid = visual.LastTargetValid(visual.m_Target);
            if (curValid && (nowMs - _slots[slotIdx].LastVisionEvalMs < reevalMs))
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
            int bestBuildingDist = int.MaxValue;

            BattleActor bestMinion = null;
            int bestMinionScore = int.MinValue;

            List<BattleActor> oppMembers = oppTeam.Members;
            for (int i = 0; i < oppMembers.Count; i++)
            {
                BattleActor cand = oppMembers[i];
                if (cand == null || !visual.IsTargetValid(cand)) continue;
                int dist = ActorAIUtils.GetTargetDistance(owner, cand);
                if (dist > visualRange) continue;

                int cType = (int)cand.ActorType;
                if (cType == 0)
                {
                    int cHp = cand.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                    int cHpPct = GetHpPctD4(cand);
                    int aaDmg = EstArmorMitigatedAA(owner, cand);
                    int score = ScoreEnemyHero(owner, cand, dist, atkRange, cHp, cHpPct, aaDmg, execPct, focusCap);

                    if (cHpPct <= immExecPct && dist <= atkRange + 32000 && !IsTargetGuardedByEnemyTowerUnsafe(owner, cand, myHpPct))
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
                    if (dist <= atkRange + 18000 && mHp > 0 && mHp <= aaDmg)
                    {
                        if (mHp < bestLastHitHp)
                        {
                            bestLastHitHp = mHp;
                            bestLastHitMinion = cand;
                        }
                    }
                    int mScore = 5000 - (dist / 40) - (mHp / 4);
                    if (mScore > bestMinionScore)
                    {
                        bestMinionScore = mScore;
                        bestMinion = cand;
                    }
                }
                else if (cType == 6)
                {
                    // Base Crystal
                    if (oppDeadHeroes >= 2 || HasFriendlyMinionsUnderTower(owner, cand, 90000))
                    {
                        exposedBase = cand;
                    }
                    else if (dist < bestBuildingDist)
                    {
                        bestBuildingDist = dist;
                        pushBuilding = cand;
                    }
                }
                else if (cType == 5 || cType == 4)
                {
                    // Tower / Barracks
                    if (HasFriendlyMinionsUnderTower(owner, cand, 85000) && dist < bestBuildingDist)
                    {
                        bestBuildingDist = dist;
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
                    int prevDist = ActorAIUtils.GetTargetDistance(owner, prevTarget);
                    if (prevDist <= visualRange)
                    {
                        int pHp = prevTarget.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                        int pHpPct = GetHpPctD4(prevTarget);
                        int pAa = EstArmorMitigatedAA(owner, prevTarget);
                        int prevScore = ScoreEnemyHero(owner, prevTarget, prevDist, atkRange, pHp, pHpPct, pAa, execPct, focusCap);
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
            BattleActor owner, BattleActor cand, int dist, int atkRange,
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
            int cAp = cand.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_SKILL_EFFECT);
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
            if (dist <= atkRange + 4000)
            {
                score += 1600;
            }
            else
            {
                score -= (dist - atkRange) / 35;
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
            List<BattleActor> allies = owner.Team.Members;
            for (int i = 0; i < allies.Count; i++)
            {
                BattleActor a = allies[i];
                if (a == null || a == owner || a.ActorType != 0 || a.actorInfo == null || a.actorInfo.IsDead()) continue;
                if (a.AIActorAIVisual != null && a.AIActorAIVisual.GetTarget() == target)
                {
                    if (ActorAIUtils.GetTargetDistance(a, target) <= radiusD4)
                    {
                        cnt++;
                    }
                }
            }
            return cnt;
        }

        private static bool HasFriendlyMinionsUnderTower(BattleActor owner, BattleActor tower, int rangeD4)
        {
            if (owner.Team == null || owner.Team.Members == null) return false;
            int cnt = 0;
            List<BattleActor> allies = owner.Team.Members;
            for (int i = 0; i < allies.Count; i++)
            {
                BattleActor m = allies[i];
                if (m != null && m.ActorType == 1 && m.actorInfo != null && !m.actorInfo.IsDead())
                {
                    if (ActorAIUtils.GetTargetDistance(m, tower) <= rangeD4)
                    {
                        cnt++;
                    }
                }
            }
            return cnt > 0;
        }

        private static bool IsTargetUnderEnemyTowerWithoutMyMinions(BattleActor owner, BattleActor target)
        {
            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (oppTeam == null || oppTeam.Members == null) return false;
            List<BattleActor> members = oppTeam.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor t = members[i];
                if (t == null || (t.ActorType != 5 && t.ActorType != 6)) continue;
                if (t.actorInfo == null || t.actorInfo.IsDead()) continue;
                int tRange = ActorAIUtils.GetTowerAttackRange(t);
                if (tRange < 70000) tRange = 75000;
                if (ActorAIUtils.GetTargetDistance(target, t) <= tRange + 8000)
                {
                    if (!HasFriendlyMinionsUnderTower(owner, t, tRange + 5000))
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
            int bestDist = int.MaxValue;
            List<BattleActor> neutrals = white.Members;
            for (int i = 0; i < neutrals.Count; i++)
            {
                BattleActor n = neutrals[i];
                if (n == null || n.actorInfo == null || n.actorInfo.IsDead()) continue;
                int nt = (int)n.ActorType;
                if (nt != 2 && nt != 3) continue;
                if (nt == 3)
                {
                    // Only contest Dragon/Baron Boss if already engaged or oppDead >= 1 & allies alive >= 2
                    int nHpPct = GetHpPctD4(n);
                    if (nHpPct >= 9800 && (oppDead < 1 || myAlive < 2)) continue;
                }
                int dist = ActorAIUtils.GetTargetDistance(owner, n);
                if (dist <= visualRange && dist < bestDist && visual.IsTargetValid(n))
                {
                    bestDist = dist;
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

        public static int OverrideCheckUnderTowerEscape(BattleActor actor)
        {
            int tier = ResolveHeroAiTier(actor);
            if (tier == TIER_VANILLA) return -1;

            Battle battle = actor.OwnerBattle;
            EnsureBattleFresh(battle);
            BattleTeam oppTeam = battle.GetOppositeTeam(actor.Team);
            if (oppTeam == null || oppTeam.Members == null) return 0;

            int nowMs = battle.AccuTime;
            int slotIdx = GetSlotIndex(actor);
            int myHpPct = GetHpPctD4(actor);

            BattleActor threateningTower = null;
            int towerRange = 75000;
            List<BattleActor> oppMembers = oppTeam.Members;
            for (int i = 0; i < oppMembers.Count; i++)
            {
                BattleActor t = oppMembers[i];
                if (t == null || (t.ActorType != 5 && t.ActorType != 6)) continue;
                if (t.actorInfo == null || t.actorInfo.IsDead()) continue;
                int tr = ActorAIUtils.GetTowerAttackRange(t);
                if (tr < 70000) tr = 75000;
                if (ActorAIUtils.GetTargetDistance(actor, t) <= tr + 8000)
                {
                    threateningTower = t;
                    towerRange = tr;
                    break;
                }
            }

            if (threateningTower == null)
            {
                _slots[slotIdx].TowerAggroStartMs = 0;
                return 0;
            }

            // 1. Direct tower aggro check: is the tower actively targeting ME?
            bool towerTargetingMe = (threateningTower.AIActorAIVisual != null &&
                                     threateningTower.AIActorAIVisual.GetTarget() == actor);
            if (towerTargetingMe)
            {
                if (_slots[slotIdx].TowerAggroStartMs == 0)
                {
                    _slots[slotIdx].TowerAggroStartMs = nowMs;
                }
                int aggroDur = nowMs - _slots[slotIdx].TowerAggroStartMs;
                // Allow brief finish-off dive ONLY if healthy (>=65%), chasing <=16% HP target, and <=900ms aggro
                BattleActor curTarget = (actor.AIActorAIVisual != null) ? actor.AIActorAIVisual.GetTarget() : null;
                bool allowShortDive = (myHpPct >= 6500 && aggroDur <= 900 &&
                    curTarget != null && curTarget.ActorType == 0 && GetHpPctD4(curTarget) <= 1600);
                if (!allowShortDive)
                {
                    return 1;
                }
            }
            else
            {
                _slots[slotIdx].TowerAggroStartMs = 0;
            }

            // 2. Pre-retreat before last friendly minion dies under tower (<= 1 minion with <= 35% HP)
            int healthyMinions = 0;
            int totalMinions = 0;
            if (actor.Team != null && actor.Team.Members != null)
            {
                List<BattleActor> allies = actor.Team.Members;
                for (int i = 0; i < allies.Count; i++)
                {
                    BattleActor m = allies[i];
                    if (m != null && m.ActorType == 1 && m.actorInfo != null && !m.actorInfo.IsDead())
                    {
                        if (ActorAIUtils.GetTargetDistance(m, threateningTower) <= towerRange + 5000)
                        {
                            totalMinions++;
                            if (GetHpPctD4(m) > 3500)
                            {
                                healthyMinions++;
                            }
                        }
                    }
                }
            }

            if (totalMinions == 0 || (totalMinions == 1 && healthyMinions == 0))
            {
                return 1;
            }
            return 0;
        }

        public static int OverrideHeroCondEscape(BevNodeInputParam input)
        {
            if (input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA) return -1;

            if (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanMove()) return 0;

            EnsureBattleFresh(owner.OwnerBattle);
            int nowMs = owner.OwnerBattle.AccuTime;
            int slotIdx = GetSlotIndex(owner);
            UpdateBurstHpTracker(ref _slots[slotIdx], owner, nowMs);

            if (OverrideCheckUnderTowerEscape(owner) == 1)
            {
                input.escapeParam.escapeType = Bev_HeroEscapeType.BEVESCAPE_LINE;
                _slots[slotIdx].InRetreatHysteresis = true;
                return 1;
            }

            int atkRange = (owner.AIActorAIVisual != null) ? owner.AIActorAIVisual.GetNormalAttackRange(null) : 25000;
            bool isRanged = (atkRange >= 43000);
            int adv = GetAsymmetricAdvantage(owner);
            int myHpPct = GetHpPctD4(owner);

            int nearEnemies = CountNearbyHeroes(owner, owner.OwnerBattle.GetOppositeTeam(owner.Team), 85000);
            int nearAllies = CountNearbyHeroes(owner, owner.Team, 85000);
            bool outnumberedOrBurst = (nearEnemies > nearAllies) || (_slots[slotIdx].RecentBurstLossPctD4 >= 1800);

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
                enterThreshold += 600;
            }
            int exitThreshold = enterThreshold + 1000; // +10% Schmitt Trigger hysteresis band

            if (_slots[slotIdx].InRetreatHysteresis)
            {
                if (myHpPct >= exitThreshold || nearEnemies == 0)
                {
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

            if (input.escapeParam != null && input.escapeParam.bTrigger)
            {
                return 1;
            }
            return 0;
        }

        public static int OverrideHeroCondTp(BevNodeInputParam input)
        {
            if (input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA) return -1;

            if (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanMove()) return 0;

            int adv = GetAsymmetricAdvantage(owner);
            int tpHpGate = (tier == TIER_ENEMY_OPPRESSIVE && adv >= 4) ? 3600 : 3400;
            int myHpPct = GetHpPctD4(owner);
            int myMpPct = GetMpPctD4(owner);
            bool hasManaBar = (owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_MP) > 0);

            // Already near fountain & healed enough -> stop camping fountain
            LogicVector3 spawnPos = ActorAIUtils.GetActorSpawnPos(owner);
            int distToFountain = ActorAIUtils.GetTargetDistance(owner, spawnPos);
            if (distToFountain <= 60000)
            {
                if (myHpPct >= 9200 && (!hasManaBar || myMpPct >= 8000))
                {
                    return 0;
                }
            }

            bool needRecall = (myHpPct <= tpHpGate) || (hasManaBar && myHpPct <= 4500 && myMpPct <= 1200);
            if (!needRecall)
            {
                return 0;
            }

            // Safe Recall Gate: NEVER channel recall under enemy tower or with nearby enemies; escape first!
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

        private static bool IsInDangerForRecall(BattleActor owner)
        {
            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (oppTeam == null || oppTeam.Members == null) return false;
            List<BattleActor> members = oppTeam.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor e = members[i];
                if (e == null || e.actorInfo == null || e.actorInfo.IsDead()) continue;
                int dist = ActorAIUtils.GetTargetDistance(owner, e);
                int et = (int)e.ActorType;
                if (et == 0 && dist <= 75000) return true;
                if (et == 1 && dist <= 55000) return true;
                if (et == 5 || et == 6)
                {
                    int tr = ActorAIUtils.GetTowerAttackRange(e);
                    if (tr < 70000) tr = 75000;
                    if (dist <= tr + 16000) return true;
                }
            }
            return false;
        }

        private static int CountNearbyHeroes(BattleActor center, BattleTeam team, int radiusD4)
        {
            if (team == null || team.Members == null) return 0;
            int cnt = 0;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor m = members[i];
                if (m != null && m.ActorType == 0 && m.actorInfo != null && !m.actorInfo.IsDead())
                {
                    if (ActorAIUtils.GetTargetDistance(center, m) <= radiusD4)
                    {
                        cnt++;
                    }
                }
            }
            return cnt;
        }

        // ==================== Module 3: Armor-Mitigated Last-Hit, Power-Play Push & Optimal Skill Level-Up ====================

        public static bool InterceptHeroFoundationUpdate(ActorAIHeroFoundtion found)
        {
            if (found == null || found.m_Owner == null) return false;
            BattleActor owner = found.m_Owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA) return false;

            if (owner.actorInfo.IsDead() || owner.BuffCtrl == null ||
                owner.BuffCtrl.IsInDebuff() || owner.BuffCtrl.IsInSoftCtrl())
            {
                return true;
            }

            EnsureBattleFresh(owner.OwnerBattle);
            int nowMs = owner.OwnerBattle.AccuTime;
            int slotIdx = GetSlotIndex(owner);

            // 1. Armor-mitigated last-hit + 340ms hold-AA freeze window for impending last-hits
            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (oppTeam != null && oppTeam.Members != null && owner.AIActorAIVisual != null)
            {
                int lastHitRadius = owner.GetAIBattleConfig().Get_AILastHitRadius();
                int atkRange = owner.AIActorAIVisual.GetNormalAttackRange(null);
                if (lastHitRadius < atkRange + 15000) lastHitRadius = atkRange + 15000;

                BattleActor killableMinion = null;
                int lowestHp = int.MaxValue;
                bool hasSoonKillableMinion = false;

                List<BattleActor> members = oppTeam.Members;
                for (int i = 0; i < members.Count; i++)
                {
                    BattleActor m = members[i];
                    if (m == null || m.ActorType != 1 || !owner.AIActorAIVisual.IsTargetValid(m)) continue;
                    int dist = ActorAIUtils.GetTargetDistance(owner, m);
                    if (dist > lastHitRadius) continue;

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

            // 2. GrindBlood trigger WITHOUT locking nearest front-line tank for 2000ms!
            if (owner.m_AISystem != null && !owner.m_AISystem.GetBevLGrindBloodParam().bTrigger && owner.AIActorAIVisual != null)
            {
                BattleActor curTarget = owner.AIActorAIVisual.GetTarget();
                BattleActor pokeTarget = (curTarget != null && curTarget.ActorType == 0 && owner.AIActorAIVisual.IsTargetValid(curTarget))
                    ? curTarget
                    : owner.AIActorAIVisual.GetVisualNearestHero();
                if (pokeTarget != null)
                {
                    int mpPct = GetMpPctD4(owner);
                    int mpMin = owner.GetAIBattleConfig().Get_AIGrindBloodMpMin();
                    int dist = ActorAIUtils.GetTargetDistance(owner, pokeTarget);
                    if (mpPct >= mpMin || dist <= found.GetGrindBloodMaxDistance())
                    {
                        owner.m_AISystem.SetGrindBloodParamParam(true, pokeTarget);
                    }
                }
            }
            return true;
        }

        public static bool InterceptChangePvcSeekPathID(AIMapPathSystem pathSys, BattleActor actor)
        {
            if (pathSys == null || actor == null) return false;
            int tier = ResolveHeroAiTier(actor);
            if (tier == TIER_VANILLA) return false;

            BattleTeam team = actor.Team;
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
            if (paths.Count <= 1) return true;

            Battle battle = actor.OwnerBattle;
            BattleTeam oppTeam = battle.GetOppositeTeam(team);
            int oppDead = CountDeadHeroes(oppTeam);
            int myAlive = CountAliveHeroes(team);
            int oppAlive = CountAliveHeroes(oppTeam);
            int adv = GetAsymmetricAdvantage(actor);

            // Power-Play Push: group up on enemy's weakest lane (fewest remaining towers) to push & end!
            bool powerPlay = false;
            if (tier != TIER_ALLY_BALANCED)
            {
                if (tier == TIER_ENEMY_OPPRESSIVE && adv >= 4)
                {
                    powerPlay = (oppDead >= 1);
                }
                else
                {
                    powerPlay = (oppDead >= 2) || (battle.AccuTime >= 210000 && (myAlive - oppAlive >= 2));
                }
            }

            if (powerPlay)
            {
                int bestPushPath = FindWeakestEnemyTowerLane(pathSys, oppTeam, paths);
                if (bestPushPath >= 0)
                {
                    actor.SetMobaPathID(bestPushPath);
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
                        actor.SetMobaPathID(candidatePath);
                        return true;
                    }
                }
            }

            uint h = WemobaLanDetRandom.Mix32((uint)battle.AccuTime ^ ((uint)actor.ActorId * 0x9E3779B9u));
            int pickIdx = (int)(h % (uint)paths.Count);
            actor.SetMobaPathID(paths[pickIdx]);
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
                        if (ActorAIUtils.GetTargetDistance(t, pts[n]) <= 120000)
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
            if (!owner.AIActorAIVisual.IsTargetValid(input.gankParam.target))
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
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA) return -1;

            if (!cond.CheckBevTomatoOrConfig(owner, Bev_AIAutoControlType.BEV_AUTO_CASTSKILL)) return 0;
            string failOut = string.Empty;
            if (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsCanCastSkill(ref failOut)) return 0;
            if (owner.AIActorAIVisual == null || !owner.AIActorAIVisual.IsTargetValid()) return 0;

            BattleActor target = owner.AIActorAIVisual.GetTarget();
            if (target == null || target.IsBuilding()) return 0;

            if (owner.behavior == null || owner.behavior.mobaSkills == null) return 0;
            List<MobaSkill> skills = owner.behavior.mobaSkills;
            for (int i = 0; i < skills.Count; i++)
            {
                if (skills[i] != null && skills[i].IsPlaying()) return 0;
            }

            int adv = GetAsymmetricAdvantage(owner);
            bool targetIsHero = (target.ActorType == 0);
            int mpPct = GetMpPctD4(owner);

            // Non-hero waveclear / jungle / boss skill unlock (never waste Ult on non-heroes)
            if (!targetIsHero)
            {
                int wcGate = (tier == TIER_ALLY_BALANCED) ? 10001
                    : ((tier == TIER_ENEMY_OPPRESSIVE && adv >= 4) ? 4800
                    : ((tier == TIER_ENEMY_OPPRESSIVE && adv < 2) ? 4000 : 4200));
                if (mpPct < wcGate) return 0;

                BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
                if (CountNearbyHeroes(owner, oppTeam, 85000) > 0) return 0;

                int cType = (int)target.ActorType;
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

            // Smart combo order: save Ult on healthy solo >62% HP or 1-hit <12% HP; unleash Ult on teamfight or 18%..62% burst window
            BattleTeam oppT = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            int nearEnemies = CountNearbyHeroes(owner, oppT, 85000);
            int tHpPct = GetHpPctD4(target);
            int tDist = ActorAIUtils.GetTargetDistance(owner, target);
            int atkRange = owner.AIActorAIVisual.GetNormalAttackRange(target);

            bool overkillUlt = (nearEnemies <= 1 && tHpPct < 1200 && tDist <= atkRange + 5000);
            bool preferUltFirst = (!overkillUlt) && (nearEnemies >= 2 || (tHpPct >= 1800 && tHpPct <= 6200));

            MobaSkill chosenSkill = PickBestSkillSmart(owner, target, preferUltFirst, overkillUlt);
            if (chosenSkill == null) return 0;

            AssignSkillCommandWithPrediction(owner, target, chosenSkill, null);
            return 1;
        }

        private static MobaSkill PickFriendlySupportSkill(BattleActor owner, BattleActor ally)
        {
            List<MobaSkill> skills = owner.behavior.mobaSkills;
            for (int i = 0; i < skills.Count; i++)
            {
                MobaSkill sk = skills[i];
                if (sk == null || sk.skillData == null) continue;
                if (!owner.mTomatoMgr.CanCastSkillEx(sk.skillData) || ActorAIUtils.IsTpSkill(sk) || !ActorAIUtils.IsSkill(sk)) continue;
                if (sk.skillData.iIsAIControl == 1 || sk.IsRunAttack()) continue;
                if (sk.skillData.targetType != MobaSkillData.TargetType.Friend &&
                    sk.skillData.targetType != MobaSkillData.TargetType.Nothing) continue;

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

            for (int i = start; i != end; i += step)
            {
                MobaSkill sk = skills[i];
                if (sk == null || sk.skillData == null) continue;
                if (!owner.mTomatoMgr.CanCastSkillEx(sk.skillData) || ActorAIUtils.IsTpSkill(sk) || !ActorAIUtils.IsSkill(sk)) continue;
                if (sk.skillData.iIsAIControl == 1 || sk.IsRunAttack()) continue;
                if (sk.skillData.targetType == MobaSkillData.TargetType.Friend ||
                    sk.skillData.targetType == MobaSkillData.TargetType.EnemyHeroIcon) continue;

                bool isUlt = ActorAIUtils.IsUniqueSkill(sk);
                if (forbidUlt && isUlt) continue;

                // For waveclear (forbidUlt && target not hero), skip long CD (>12s) utility skills
                if (target.ActorType != 0 && sk.skillData.iCoolDown > 120000) continue;

                if (sk.skillData.enemyInRange > 0)
                {
                    int dist = ActorAIUtils.GetTargetDistance(owner, target);
                    if (dist > sk.skillData.enemyInRange) continue;
                }

                _skillCheckParam.Clean();
                _skillCheckParam.specifiedTarget = target.actorInfo;
                _skillCheckParam.findTarget = SkillFindTarget.FindBattleActor;
                if (sk.IsSkillAvaliable_(_skillCheckParam) == MobaSkill.SkillAvaliableState.OK)
                {
                    return sk;
                }
            }
            return null;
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

            // Linear lead prediction for moving targets on Area(0) / Dir(1) skillshots (pure D4 integer math)
            MobaSkillData.TargetType tt = skill.skillData.targetType;
            if ((tt == MobaSkillData.TargetType.Area || tt == MobaSkillData.TargetType.Dir) &&
                target.actorInfo != null && target.behavior != null && target.behavior.logicMovement != null)
            {
                LogicVector3 tPos = target.actorInfo.Position;
                LogicState lState = target.behavior.logicMovement.state;
                if (lState != null && (int)lState.stateId == 3)
                {
                    int dist = ActorAIUtils.GetTargetDistance(owner, target);
                    int leadD4 = 6000 + (dist / 10); // 0.6m..1.6m based on distance
                    if (leadD4 > 16000) leadD4 = 16000;
                    LogicVector3 face = target.actorInfo.Transform.faceToD4;
                    if (face.magnitudeD4 > 0)
                    {
                        face.NormalizeD4();
                        tPos = tPos + (face * leadD4 / 10000);
                    }
                }
                cmd.targetPos = tPos;
            }
        }

        private static BattleActor FindLowHpAllyForSupport(BattleActor owner, int hpGateD4, int rangeD4)
        {
            if (owner.Team == null || owner.Team.Members == null) return null;
            BattleActor lowest = null;
            int lowestPct = hpGateD4 + 1;
            List<BattleActor> members = owner.Team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || a.ActorType != 0 || a.actorInfo == null || a.actorInfo.IsDead()) continue;
                int pct = GetHpPctD4(a);
                if (pct < lowestPct && ActorAIUtils.GetTargetDistance(owner, a) <= rangeD4)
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
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor m = members[i];
                if (m != null && m.ActorType == 1 && m.actorInfo != null && !m.actorInfo.IsDead())
                {
                    if (ActorAIUtils.GetTargetDistance(center, m) <= radiusD4) cnt++;
                }
            }
            return cnt;
        }

        public static int OverrideHeroCondNormalSkill(BevNodeInputParam input)
        {
            if (input == null || input.owner == null) return -1;
            BattleActor owner = input.owner;
            int tier = ResolveHeroAiTier(owner);
            if (tier == TIER_VANILLA) return -1;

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
            if (owner.AIActorAIVisual == null || !owner.AIActorAIVisual.IsTargetValid()) return 0;

            BattleActor target = owner.AIActorAIVisual.GetTarget();
            if (target == null) return 0;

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
            int dist = ActorAIUtils.GetTargetDistance(owner, target);
            if (dist > dangerDist) return;

            // Synthesize 70% away-from-threat + 30% toward-own-fountain pure D4 step vector
            LogicVector3 myPos = owner.actorInfo.Position;
            LogicVector3 away = myPos - target.actorInfo.Position;
            away.y = 0;
            if (away.magnitudeD4 <= 0) return;
            away.NormalizeD4();

            LogicVector3 toHome = ActorAIUtils.GetActorSpawnPos(owner) - myPos;
            toHome.y = 0;
            LogicVector3 dir;
            if (toHome.magnitudeD4 > 0)
            {
                toHome.NormalizeD4();
                dir = (away * 7 + toHome * 3) / 10;
            }
            else
            {
                dir = away;
            }
            dir.y = 0;
            if (dir.magnitudeD4 <= 0) return;
            dir.NormalizeD4();

            int stepD4 = (tier == TIER_ALLY_BALANCED || (tier == TIER_ENEMY_OPPRESSIVE && adv >= 4)) ? 20000 : 22000;
            LogicVector3 dest = myPos + (dir * stepD4 / 10000);
            dest.y = myPos.y;

            _kitePathBuf.Clear();
            _kitePathBuf.Add(myPos);
            _kitePathBuf.Add(dest);
            owner.behavior.logicMovement.MoveByPath(_kitePathBuf, null);
            slot.LastKiteMs = nowMs;
        }
    }
}
