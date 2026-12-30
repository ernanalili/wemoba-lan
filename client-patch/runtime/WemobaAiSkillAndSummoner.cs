using System;
using System.Collections.Generic;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    /// <summary>
    /// AI Skill Semantic Classifier, ActionMask, Kinematic Lead Prediction,
    /// Special Hero Mechanics (#55 Hook/Rot, Global Snipe, Stage2), and
    /// 10-Summoner-Spell Role Assignment &amp; Frame-Level Tactical Brain.
    ///
    /// Constraints:
    /// - 100% zero float/double/Vector3/Mathf/Time.time/Random (Gate 2b)
    /// - 100% zero generic MethodSpec / System.Core / LINQ (Gate 1b, 1c)
    /// - Zero -warnaserror warnings, zero OnGUI, zero hot-path heap allocations
    /// </summary>
    public static class WemobaAiSkillAndSummoner
    {
        // ==================== Skill Semantic Bitmask Flags ====================
        public const int FLAG_NONE = 0;
        public const int FLAG_SUMMONER = 1 << 0;
        public const int FLAG_HARD_CC = 1 << 1;
        public const int FLAG_CLEANSE = 1 << 2;
        public const int FLAG_CHANNEL = 1 << 3;
        public const int FLAG_SELF_AOE_ENEMY = 1 << 4;
        public const int FLAG_ALLY_SUPPORT = 1 << 5;
        public const int FLAG_DASH = 1 << 6;
        public const int FLAG_STAGE2 = 1 << 7;
        public const int FLAG_GLOBAL_SNIPE = 1 << 8;

        // ==================== Summoner Spell Virtual Role IDs ====================
        public const int SUMMONER_HEAL = 24000000;      // 治疗
        public const int SUMMONER_SPRINT = 24000001;    // 疾跑
        public const int SUMMONER_EXHAUST = 24000002;   // 虚弱
        public const int SUMMONER_FLASH = 24000003;     // 闪现
        public const int SUMMONER_BARRIER = 24000004;   // 屏障
        public const int SUMMONER_CLEANSE = 24000005;   // 净化
        public const int SUMMONER_IGNITE = 24000006;    // 点燃
        public const int SUMMONER_SMITE = 24000007;     // 惩戒
        public const int SUMMONER_CLARITY = 24000008;   // 回蓝
        public const int SUMMONER_STASIS = 24000009;    // 金身

        // ==================== Special Hero / Skill Constants ====================
        private const int HERO_SHARK_KING = 55;
        private const int SKILL_SHARK_HOOK = 155010;
        private const int SKILL_SHARK_ROT = 155020;
        private const int DEFAULT_BULLET_SPEED_D4 = 140000;

        // ==================== Fixed-Size Caches (Zero Hot-Path Alloc) ====================
        private const int SKILL_CACHE_MASK = 255; // 256 slots
        private struct SkillSemanticCacheEntry
        {
            public int SkillId;
            public int Flags;
            public int EffectiveRadiusD4;
            public int BulletSpeedD4;
        }

        private struct HeroBrainSlot
        {
            public int ActorId;
            public int LastSummonerEvalMs;
            public int LastSummonerCastMs;
            public int LastStage2CastMs;
            public int LastSharkRotToggleMs;
            public bool SharkRotActive;
            public bool SummonersEnsured;
        }

        private static readonly SkillSemanticCacheEntry[] _skillCache = new SkillSemanticCacheEntry[SKILL_CACHE_MASK + 1];
        private static readonly HeroBrainSlot[] _heroSlots = new HeroBrainSlot[32];
        private static readonly SkillTriggerParam _sharedTriggerParam = new SkillTriggerParam();
        private static int _lastBattleStamp = 0;

        public static void ResetMatchState()
        {
            for (int i = 0; i < _skillCache.Length; i++)
            {
                _skillCache[i] = default(SkillSemanticCacheEntry);
            }
            for (int i = 0; i < _heroSlots.Length; i++)
            {
                _heroSlots[i] = default(HeroBrainSlot);
            }
            _sharedTriggerParam.Clean();
            _lastBattleStamp = 0;
        }

        private static void EnsureBattleFresh(Battle battle)
        {
            if (battle == null) return;
            int stamp = battle.GetHashCode();
            if (stamp != _lastBattleStamp)
            {
                for (int i = 0; i < _heroSlots.Length; i++)
                {
                    _heroSlots[i] = default(HeroBrainSlot);
                }
                _sharedTriggerParam.Clean();
                _lastBattleStamp = stamp;
            }
        }

        private static int GetHeroSlotIndex(BattleActor actor)
        {
            int id = actor.ActorId;
            int start = id & 31;
            int emptyIdx = -1;
            for (int i = 0; i < 32; i++)
            {
                int idx = (start + i) & 31;
                if (_heroSlots[idx].ActorId == id)
                {
                    return idx;
                }
                if (emptyIdx < 0 && _heroSlots[idx].ActorId == 0)
                {
                    emptyIdx = idx;
                }
            }
            int useIdx = emptyIdx >= 0 ? emptyIdx : start;
            _heroSlots[useIdx] = default(HeroBrainSlot);
            _heroSlots[useIdx].ActorId = id;
            return useIdx;
        }

        // ==================== Pure Integer D4 Math Helpers ====================
        private static int Isqrt(long n)
        {
            if (n <= 0L) return 0;
            long x = n;
            long y = (x + 1L) >> 1;
            while (y < x)
            {
                x = y;
                y = (x + n / x) >> 1;
            }
            return x > int.MaxValue ? int.MaxValue : (int)x;
        }

        private static int DistXZ_D4(LogicVector3 a, LogicVector3 b)
        {
            long dx = (long)a.x - (long)b.x;
            long dz = (long)a.z - (long)b.z;
            return Isqrt(dx * dx + dz * dz);
        }

        private static LogicVector3 NormalizeXZ_D4(int dx, int dz)
        {
            long lenSq = (long)dx * (long)dx + (long)dz * (long)dz;
            if (lenSq <= 0L)
            {
                return new LogicVector3(10000, 0, 0);
            }
            int len = Isqrt(lenSq);
            if (len <= 0)
            {
                return new LogicVector3(10000, 0, 0);
            }
            int nx = (int)((long)dx * 10000L / (long)len);
            int nz = (int)((long)dz * 10000L / (long)len);
            return new LogicVector3(nx, 0, nz);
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
            int mp = actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MP);
            int maxMp = actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_MP);
            if (maxMp <= 0) return 10000;
            if (mp <= 0) return 0;
            return (int)((long)mp * 10000L / (long)maxMp);
        }

        private static int GetHeroLevel(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.RoleData == null) return 1;
            int lv = actor.actorInfo.RoleData.Level;
            return lv < 1 ? 1 : lv;
        }

        private static bool IsActorAlive(BattleActor actor)
        {
            return actor != null && actor.actorInfo != null && !actor.actorInfo.IsDead();
        }

        // ==================== 1. Table-Driven Skill Semantic Classifier ====================
        public static int GetSkillSemanticFlags(MobaSkill skill, out int effectiveRadiusD4, out int bulletSpeedD4)
        {
            effectiveRadiusD4 = 0;
            bulletSpeedD4 = DEFAULT_BULLET_SPEED_D4;
            if (skill == null || skill.skillData == null)
            {
                return FLAG_NONE;
            }

            MobaSkillData data = skill.skillData;
            int skillId = data.iSkillId;
            int slot = skillId & SKILL_CACHE_MASK;
            if (_skillCache[slot].SkillId == skillId && skillId != 0)
            {
                effectiveRadiusD4 = _skillCache[slot].EffectiveRadiusD4;
                bulletSpeedD4 = _skillCache[slot].BulletSpeedD4;
                return _skillCache[slot].Flags;
            }

            int flags = FLAG_NONE;
            int radius = data.iDist;
            int speed = DEFAULT_BULLET_SPEED_D4;

            // Summoner spell: iCapIndex in [58000, 61000)
            if (data.iCapIndex >= 58000 && data.iCapIndex < 61000)
            {
                flags |= FLAG_SUMMONER;
            }

            // Cleanse skill
            if (data.iIsCleanSkill == 1)
            {
                flags |= FLAG_CLEANSE;
            }

            // Dash / displacement skill
            if (data.iMoveType > 0)
            {
                flags |= FLAG_DASH;
            }

            // Stage2 / AI-controlled toggle or recast skill
            if (data.iIsAIControl == 1)
            {
                flags |= FLAG_STAGE2;
            }

            // Channeling / sing skill detection (interruptFlag > 0 or known channeling actType)
            if (data.interruptFlag > 0 && data.iSignCheck > 0)
            {
                flags |= FLAG_CHANNEL;
            }

            // Inspect skill phases for Hard CC, Self-AOE Enemy, Ally Support, and effective radius
            bool hasEnemyDamage = false;
            bool hasAllyHealOrBuff = false;
            int maxPhaseRadius = 0;

            List<MobaSkillData.SkillPhase> phases = data.skillPhase;
            if (phases != null)
            {
                for (int i = 0; i < phases.Count; i++)
                {
                    MobaSkillData.SkillPhase ph = phases[i];
                    if (ph.iRange > maxPhaseRadius)
                    {
                        maxPhaseRadius = ph.iRange;
                    }
                    if (ph.rangeParam != null && ph.rangeParam.Length > 0 && ph.rangeParam[0] > maxPhaseRadius)
                    {
                        maxPhaseRadius = ph.rangeParam[0];
                    }

                    bool targetsEnemy = (ph.effectObjectType == MobaSkillData.EffectObjectType.Enimy ||
                                         ph.effectObjectType == MobaSkillData.EffectObjectType.All_Biology);
                    bool targetsFriend = (ph.effectObjectType == MobaSkillData.EffectObjectType.Friend);

                    List<MobaSkillData.SkillEffect> effects = ph.skillEffects;
                    if (effects != null)
                    {
                        for (int j = 0; j < effects.Count; j++)
                        {
                            MobaSkillData.SkillEffect eff = effects[j];
                            SkillEffectType et = eff.effectType;

                            if (et == SkillEffectType.SET_BEAT_BACK ||
                                et == SkillEffectType.SET_DISABLE ||
                                et == SkillEffectType.SET_BEAT_UP ||
                                et == SkillEffectType.SET_BEAT_BACK_STRA ||
                                et == SkillEffectType.SET_BEAT_BACK_FIX_DIR ||
                                et == SkillEffectType.SET_PULL ||
                                et == SkillEffectType.SET_IMPRISON ||
                                et == SkillEffectType.SET_WINDER_TIE ||
                                et == SkillEffectType.SET_ADD_PULL_BUFF)
                            {
                                flags |= FLAG_HARD_CC;
                                if (targetsEnemy) hasEnemyDamage = true;
                            }
                            else if (et == SkillEffectType.SET_HURT ||
                                     et == SkillEffectType.SET_SEXDMG ||
                                     et == SkillEffectType.SET_KILL_LESS_HP)
                            {
                                if (targetsEnemy) hasEnemyDamage = true;
                            }
                            else if (et == SkillEffectType.SET_CURESKILL ||
                                     et == SkillEffectType.REMOVE_HARM_BUFF)
                            {
                                if (targetsFriend || data.targetType == MobaSkillData.TargetType.Friend)
                                {
                                    hasAllyHealOrBuff = true;
                                }
                            }
                            else if (et == SkillEffectType.SET_ADD_BUFF && eff.param != null && eff.param.Length > 0)
                            {
                                int buffId = eff.param[0];
                                BuffDescCompress bdesc = ActorDataBase.GetBuffDesc(buffId);
                                if (bdesc != null)
                                {
                                    if (bdesc.iIsControl > 0)
                                    {
                                        flags |= FLAG_HARD_CC;
                                    }
                                    if (targetsEnemy && bdesc.bCategory == 2)
                                    {
                                        hasEnemyDamage = true;
                                    }
                                    else if (targetsFriend && (bdesc.bCategory == 1 || bdesc.bCategory == 0))
                                    {
                                        hasAllyHealOrBuff = true;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // Any TargetType.Friend skill (e.g. #91 Wild Force ult 守护天降, #84 神圣之盾) MUST always be
            // treated as an ally-support skill and NEVER cast on enemies.
            if (data.targetType == MobaSkillData.TargetType.Friend || (hasAllyHealOrBuff && !hasEnemyDamage))
            {
                flags |= FLAG_ALLY_SUPPORT;
            }

            // Global snipe skill (range >= 25m = 250000 D4):
            // STRICTLY active enemy-damaging directional/area skills (iCapIndex <= 30, iIsAIControl == 0).
            // Excludes TargetType.Friend (#91 守护天降), TargetType.Nothing (#29/#60/#63/#38/#98),
            // ally support skills, summoner spells, hidden sub-skills (iCapIndex > 30), and full-map dashes (#88).
            if (data.iDist >= 250000 &&
                (flags & FLAG_SUMMONER) == 0 &&
                (flags & FLAG_ALLY_SUPPORT) == 0 &&
                data.iIsAIControl == 0 &&
                data.iCapIndex > 0 && data.iCapIndex <= 30 &&
                (data.targetType == MobaSkillData.TargetType.Dir || data.targetType == MobaSkillData.TargetType.Area) &&
                hasEnemyDamage)
            {
                flags |= FLAG_GLOBAL_SNIPE;
            }

            // Self-centered AOE enemy damage skill (TargetType.Nothing with enemy damage phases)
            if (data.targetType == MobaSkillData.TargetType.Nothing && hasEnemyDamage && (flags & FLAG_SUMMONER) == 0)
            {
                flags |= FLAG_SELF_AOE_ENEMY;
                if (maxPhaseRadius > 0)
                {
                    radius = maxPhaseRadius;
                }
                else if (data.enemyInRange > 0)
                {
                    radius = data.enemyInRange;
                }
                else if (radius <= 0 || radius > 80000)
                {
                    radius = 45000; // safe 4.5m default for self-AOE
                }
            }
            else if (radius <= 0 && maxPhaseRadius > 0)
            {
                radius = maxPhaseRadius;
            }

            // Bullet speed heuristic when SkillDesc.iSpeed is not mirrored on MobaSkillData
            if (data.iIsBullet > 0)
            {
                if (skillId == SKILL_SHARK_HOOK)
                {
                    speed = 160000; // 16m/s hook speed
                }
                else if ((flags & FLAG_GLOBAL_SNIPE) != 0)
                {
                    speed = 180000; // 18m/s global projectile
                }
                else
                {
                    speed = DEFAULT_BULLET_SPEED_D4;
                }
            }

            _skillCache[slot].SkillId = skillId;
            _skillCache[slot].Flags = flags;
            _skillCache[slot].EffectiveRadiusD4 = radius;
            _skillCache[slot].BulletSpeedD4 = speed;

            effectiveRadiusD4 = radius;
            bulletSpeedD4 = speed;
            return flags;
        }

        // ==================== 2. Runtime ActionMask & Target State Check ====================
        public static bool IsTargetChanneling(BattleActor target)
        {
            if (!IsActorAlive(target) || target.actorInfo.behavior == null ||
                target.actorInfo.behavior.containerArray == null)
            {
                return false;
            }

            SkillContainer common = target.actorInfo.behavior.containerArray.GetCommon();
            if (common == null || common.skillGroups == null) return false;

            List<SkillGroup> groups = common.skillGroups;
            for (int i = 0; i < groups.Count; i++)
            {
                SkillGroup g = groups[i];
                if (g == null || g.currSkill == null) continue;
                MobaSkill sk = g.currSkill;
                if (!sk.IsPlaying()) continue;
                int rad, spd;
                int flags = GetSkillSemanticFlags(sk, out rad, out spd);
                if ((flags & FLAG_CHANNEL) != 0)
                {
                    return true;
                }
            }
            return false;
        }

        public static bool IsSkillMaskedOut(BattleActor owner, MobaSkill skill, BattleActor target, int distD4)
        {
            if (owner == null || skill == null || skill.skillData == null)
            {
                return true;
            }

            int effRadiusD4;
            int bulletSpeedD4;
            int flags = GetSkillSemanticFlags(skill, out effRadiusD4, out bulletSpeedD4);

            // 1) Permanently block summoner spells from entering the regular skill rotation
            if ((flags & FLAG_SUMMONER) != 0)
            {
                return true;
            }

            // 2) Do not interrupt our own active channeling skill with a non-instant cast
            if (IsTargetChanneling(owner) && (flags & FLAG_CLEANSE) == 0)
            {
                return true;
            }

            // 3) Self-AOE enemy skill: prevent empty cast outside effective radius (fixes BUG-AI-02)
            if ((flags & FLAG_SELF_AOE_ENEMY) != 0)
            {
                int safeRad = effRadiusD4 > 800 ? (effRadiusD4 - 800) : effRadiusD4;
                if (distD4 > safeRad)
                {
                    return true;
                }
            }

            // 4) Target state checks (Invulnerable / Unstoppable)
            if (target != null && target.actorInfo != null && target.actorInfo.attrib != null)
            {
                if (target.Team != owner.Team && target.IsInWuDi()) return true;
                // Target is Invulnerable / Stasis (EPSI_WUDI): hold ultimates & high-burst skills
                if (target.actorInfo.attrib.GetState(ActorStateType.EPSI_WUDI))
                {
                    bool isUlt = (skill.skillData.iCapIndex == 3 || skill.skillData.iCoolDown >= 200000);
                    bool isBurst = (skill.skillData.iGankBaseAD + skill.skillData.iGankBaseAP + skill.skillData.iGankBaseReal >= 200);
                    if (isUlt || isBurst || (flags & FLAG_HARD_CC) != 0)
                    {
                        return true;
                    }
                }

                // Target is Unstoppable / Super-Armor (EPSI_ENDURE / EPSI_ENDURE_EX): hold pure hard CC
                if (target.actorInfo.attrib.GetState(ActorStateType.EPSI_ENDURE) ||
                    target.actorInfo.attrib.GetState(ActorStateType.EPSI_ENDURE_EX))
                {
                    if ((flags & FLAG_HARD_CC) != 0 && (flags & FLAG_DASH) == 0)
                    {
                        int baseDmg = skill.skillData.iGankBaseAD + skill.skillData.iGankBaseAP + skill.skillData.iGankBaseReal;
                        if (baseDmg < 250)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        // ==================== 3. Kinematic Linear Lead Prediction ====================
        public static LogicVector3 ComputeKinematicLeadPos(BattleActor owner, BattleActor target, MobaSkill skill)
        {
            if (target == null || target.actorInfo == null || target.actorInfo.Transform == null)
            {
                return default(LogicVector3);
            }

            LogicVector3 targetPos = target.actorInfo.Transform.position;
            if (owner == null || owner.actorInfo == null || owner.actorInfo.Transform == null)
            {
                return targetPos;
            }

            int effRadiusD4;
            int bulletSpeedD4;
            GetSkillSemanticFlags(skill, out effRadiusD4, out bulletSpeedD4);
            if (bulletSpeedD4 <= 10000)
            {
                bulletSpeedD4 = DEFAULT_BULLET_SPEED_D4;
            }

            // Only apply kinematic lead if target is actively moving (not rooted/stunned)
            if (target.actorInfo.attrib != null)
            {
                if (target.actorInfo.attrib.GetState(ActorStateType.EPSI_NO_MOVE))
                {
                    return targetPos;
                }
            }

            int moveSpeedD4 = 0;
            if (target.actorInfo.attrib != null)
            {
                moveSpeedD4 = target.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MOVE_SPEED);
            }
            if (moveSpeedD4 <= 0)
            {
                return targetPos;
            }

            // Check if target is in movement state (RunLS)
            bool isRunning = false;
            if (target.actorInfo.behavior != null && target.actorInfo.behavior.logicMovement != null)
            {
                if (target.actorInfo.behavior.logicMovement.state is RunLS)
                {
                    isRunning = true;
                }
            }
            if (!isRunning)
            {
                return targetPos;
            }

            LogicVector3 ownerPos = owner.actorInfo.Transform.position;
            int distD4 = DistXZ_D4(ownerPos, targetPos);

            // leadMs = clamp(120 + distD4 * 1000L / bulletSpeedD4, 0, 1100)
            long leadMs = 120L + ((long)distD4 * 1000L) / (long)bulletSpeedD4;
            if (leadMs < 0L) leadMs = 0L;
            if (leadMs > 1100L) leadMs = 1100L;

            // faceToD4 is a unit direction vector in D4 (10000 = 1.0)
            LogicVector3 face = target.actorInfo.Transform.faceToD4;
            // displacementD4 = moveSpeedD4 (D4/sec) * leadMs / 1000
            long dispD4 = ((long)moveSpeedD4 * leadMs) / 1000L;
            int dx = (int)((dispD4 * (long)face.x) / 10000L);
            int dz = (int)((dispD4 * (long)face.z) / 10000L);

            return new LogicVector3(targetPos.x + dx, targetPos.y, targetPos.z + dz);
        }

        // ==================== 4. Special Hero Mechanics ====================

        /// <summary>
        /// Scans fairly visible enemy heroes across the map for low-HP global snipe executes
        /// (e.g. #28/#37/#50/#64/#66).
        /// </summary>
        public static bool TryPickGlobalSnipeTarget(BattleActor owner, out MobaSkill snipeSkill, out BattleActor snipeTarget, out LogicVector3 aimPos)
        {
            snipeSkill = null;
            snipeTarget = null;
            aimPos = default(LogicVector3);

            if (!IsActorAlive(owner) || owner.OwnerBattle == null || owner.Team == null ||
                owner.actorInfo.behavior == null || owner.actorInfo.behavior.containerArray == null)
            {
                return false;
            }

            // Find an available global snipe skill on owner
            if (owner.mTomatoMgr == null) return false;
            SkillContainer common = owner.actorInfo.behavior.containerArray.GetCommon();
            if (common == null || common.skillGroups == null) return false;

            MobaSkill foundSkill = null;
            List<SkillGroup> groups = common.skillGroups;
            for (int i = 0; i < groups.Count; i++)
            {
                SkillGroup g = groups[i];
                if (g == null || g.currSkill == null) continue;
                MobaSkill sk = g.currSkill;
                if (sk.skillData == null) continue;
                if (sk.skillData.targetType == MobaSkillData.TargetType.Friend) continue;
                if (!owner.mTomatoMgr.CanCastSkillEx(sk.skillData) || ActorAIUtils.IsTpSkill(sk) || !ActorAIUtils.IsSkill(sk)) continue;
                if (sk.IsRunAttack() || !sk.CanCast()) continue;
                if (sk.iRestCoolDownFrames > 0 || !sk.IsSkillConsumeReady()) continue;
                int rad, spd;
                int flags = GetSkillSemanticFlags(sk, out rad, out spd);
                if ((flags & FLAG_GLOBAL_SNIPE) != 0 && (flags & FLAG_SUMMONER) == 0 && (flags & FLAG_ALLY_SUPPORT) == 0)
                {
                    foundSkill = sk;
                    break;
                }
            }
            if (foundSkill == null) return false;

            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (oppTeam == null || oppTeam.Members == null) return false;

            BattleActor bestTarget = null;
            int lowestHp = int.MaxValue;
            List<BattleActor> enemies = oppTeam.Members;
            for (int i = 0; i < enemies.Count; i++)
            {
                BattleActor e = enemies[i];
                if (!IsActorAlive(e) || e.ActorType != 0) continue;
                if (e.actorInfo.attrib == null) continue;
                if (!WemobaAiVisionAndDodge.IsEnemyFairlyVisible(owner, e)) continue;
                // Fair visibility check: skip hidden/stealthed enemies
                if (e.actorInfo.attrib.GetState(ActorStateType.EPSI_HIDDEN)) continue;
                if (e.actorInfo.attrib.GetState(ActorStateType.EPSI_WUDI)) continue;

                int hpPct = GetHpPctD4(e);
                if (hpPct > 2800) continue; // Only snipe <= 28% HP targets

                int hp = e.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                if (hp < lowestHp)
                {
                    lowestHp = hp;
                    bestTarget = e;
                }
            }

            if (bestTarget == null) return false;

            _sharedTriggerParam.Clean();
            _sharedTriggerParam.specifiedTarget = bestTarget.actorInfo;
            _sharedTriggerParam.findTarget = SkillFindTarget.FindBattleActor;
            if (foundSkill.IsSkillAvaliable_(_sharedTriggerParam) != MobaSkill.SkillAvaliableState.OK)
            {
                return false;
            }

            snipeSkill = foundSkill;
            snipeTarget = bestTarget;
            aimPos = ComputeKinematicLeadPos(owner, bestTarget, foundSkill);
            return true;
        }

        /// <summary>
        /// Smart controller for iIsAIControl == 1 stage2 / form-switch skills
        /// (#29/#48/#59/#60/#63/#98 chase/switch, while preventing #67/#95 from accidentally cancelling ults).
        /// </summary>
        public static bool TryShouldCastStage2Skill(BattleActor owner, MobaSkill skill, BattleActor target, int distD4)
        {
            if (!IsActorAlive(owner) || skill == null || skill.skillData == null)
            {
                return false;
            }

            int roleId = owner.actorInfo.iRole;
            // Prevent #67 / #95 from prematurely cancelling their channeled/toggle ultimates
            if (roleId == 67 || roleId == 95)
            {
                if (target != null && IsActorAlive(target) && distD4 <= 65000)
                {
                    return false;
                }
            }

            EnsureBattleFresh(owner.OwnerBattle);
            int nowMs = owner.OwnerBattle != null ? owner.OwnerBattle.AccuTime : 0;
            int slotIdx = GetHeroSlotIndex(owner);
            if (nowMs - _heroSlots[slotIdx].LastStage2CastMs < 600)
            {
                return false;
            }

            int ownerHpPct = GetHpPctD4(owner);
            int targetHpPct = IsActorAlive(target) ? GetHpPctD4(target) : 10000;

            int effRad, spd;
            int flags = GetSkillSemanticFlags(skill, out effRad, out spd);

            bool shouldCast = false;
            if ((flags & FLAG_DASH) != 0)
            {
                // Follow-up dash/blink: engage if target is killable or healthy enough to chase
                if (target != null && IsActorAlive(target) && distD4 >= 22000 && distD4 <= 90000)
                {
                    if (targetHpPct <= 4500 || ownerHpPct >= 5500)
                    {
                        shouldCast = true;
                    }
                }
            }
            else
            {
                // Form-switch / recast: trigger when in combat range
                if (target != null && IsActorAlive(target) && distD4 <= 75000)
                {
                    shouldCast = true;
                }
            }

            if (shouldCast)
            {
                _heroSlots[slotIdx].LastStage2CastMs = nowMs;
            }
            return shouldCast;
        }

        /// <summary>
        /// Checks if any enemy minion/creep blocks the straight-line hook segment from owner to aimPos.
        /// Pure D4 integer cross/dot product (0 floats).
        /// </summary>
        private static bool IsHookPathBlockedByMinion(BattleActor owner, LogicVector3 startPos, LogicVector3 aimPos)
        {
            if (owner == null || owner.OwnerBattle == null || owner.Team == null) return false;
            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (oppTeam == null || oppTeam.Members == null) return false;

            long vx = (long)aimPos.x - (long)startPos.x;
            long vz = (long)aimPos.z - (long)startPos.z;
            long lenSq = vx * vx + vz * vz;
            if (lenSq <= 10000L) return false;
            int len = Isqrt(lenSq);
            if (len <= 0) return false;

            // Hook collision corridor half-width = 1.1m (11000 D4)
            const long CORRIDOR_HALF_W = 11000L;

            List<BattleActor> enemies = oppTeam.Members;
            for (int i = 0; i < enemies.Count; i++)
            {
                BattleActor m = enemies[i];
                if (!IsActorAlive(m)) continue;
                // Minions (1) and neutral/summoned units block the hook
                if (m.ActorType != 1 && m.ActorType != 2) continue;
                if (m.actorInfo.Transform == null) continue;

                LogicVector3 mp = m.actorInfo.Transform.position;
                long wx = (long)mp.x - (long)startPos.x;
                long wz = (long)mp.z - (long)startPos.z;

                long dot = wx * vx + wz * vz;
                if (dot <= 0L || dot >= lenSq) continue;

                // Perpendicular distance = |wx * vz - wz * vx| / len
                long cross = wx * vz - wz * vx;
                if (cross < 0L) cross = -cross;
                if (cross <= CORRIDOR_HALF_W * (long)len)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Takes over #55 Shark King (1011.xml / 1031.xml):
        /// - Hook (155010): verifies clear minion path + kinematic lead prediction
        /// - Rot (155020): toggles ON when enemy within 3.6m (36000 D4), auto-OFF when no enemy nearby to prevent self-damage.
        /// Returns: -1 = passthrough to vanilla, 0 = false, 1 = true.
        /// </summary>
        public static int OverrideSpecificSkillGroup(BevCondSpecificSkillGroup cond, BevNodeInputParam input)
        {
            if (cond == null || input == null || input.owner == null || input.owner.actorInfo == null)
            {
                return -1;
            }

            BattleActor owner = input.owner;
            if (WemobaSmartAiV2.ResolveHeroAiTier(owner) == WemobaSmartAiV2.TIER_VANILLA)
            {
                return -1;
            }
            if (owner.actorInfo.iRole != HERO_SHARK_KING)
            {
                return -1;
            }

            MobaSkill skill = owner.AIActorAISkillSelect != null
                ? owner.AIActorAISkillSelect.GetGroupSkillInfo(cond.m_SkillGroupID)
                : null;
            if (skill == null || skill.skillData == null)
            {
                return -1;
            }

            int skillId = skill.skillData.iSkillId;

            // Hook (155010): line-of-sight minion check + kinematic lead
            if (skillId == SKILL_SHARK_HOOK)
            {
                if (owner.mTomatoMgr == null || !owner.mTomatoMgr.CanCastSkillEx(skill.skillData) ||
                    !skill.CanCast() || skill.iRestCoolDownFrames > 0 || !skill.IsSkillConsumeReady())
                {
                    return 0;
                }
                BattleActor target = owner.AIActorAIVisual == null ? null : owner.AIActorAIVisual.GetTarget();
                if (!WemobaAiVisionAndDodge.CanTarget(owner, target) || target.ActorType != 0)
                {
                    return 0;
                }
                int distD4 = ActorAIUtils.GetTargetDistance(owner, target);
                int maxHookDist = skill.skillData.iDist > 0 ? skill.skillData.iDist : 110000;
                if (distD4 > maxHookDist || distD4 < 18000)
                {
                    return 0;
                }

                LogicVector3 startPos = owner.actorInfo.Transform.position;
                LogicVector3 leadPos = ComputeKinematicLeadPos(owner, target, skill);
                if (IsHookPathBlockedByMinion(owner, startPos, leadPos))
                {
                    return 0;
                }

                _sharedTriggerParam.Clean();
                _sharedTriggerParam.specifiedTarget = target.actorInfo;
                _sharedTriggerParam.findTarget = SkillFindTarget.FindBattleActor;
                if (skill.IsSkillAvaliable_(_sharedTriggerParam) != MobaSkill.SkillAvaliableState.OK)
                {
                    return 0;
                }

                owner.m_AISystem.SetInputParamSkill(skill);
                CmdCastSkillParam cmd = owner.m_AISystem.GetBevCmdCastSkillParam();
                cmd.seqID = owner.GenSeqID();
                cmd.targetPos = leadPos;
                return 1;
            }

            // Rot (155020): 3.6m (36000 D4) proximity toggle to prevent self-damage
            if (skillId == SKILL_SHARK_ROT)
            {
                if (owner.mTomatoMgr == null || !owner.mTomatoMgr.CanCastSkillEx(skill.skillData) ||
                    !skill.CanCast() || skill.iRestCoolDownFrames > 0 || !skill.IsSkillConsumeReady())
                {
                    return 0;
                }
                EnsureBattleFresh(owner.OwnerBattle);
                int nowMs = owner.OwnerBattle != null ? owner.OwnerBattle.AccuTime : 0;
                int slotIdx = GetHeroSlotIndex(owner);
                if (nowMs - _heroSlots[slotIdx].LastSharkRotToggleMs < 500)
                {
                    return 0;
                }

                bool enemyWithinRot = HasEnemyWithinRadius(owner, 36000);
                bool rotOpen = _heroSlots[slotIdx].SharkRotActive || skill.IsPlaying();

                if (enemyWithinRot && !rotOpen && GetHpPctD4(owner) > 1500)
                {
                    _sharedTriggerParam.Clean();
                    if (skill.IsSkillAvaliable_(_sharedTriggerParam) != MobaSkill.SkillAvaliableState.OK)
                    {
                        return 0;
                    }
                    _heroSlots[slotIdx].SharkRotActive = true;
                    _heroSlots[slotIdx].LastSharkRotToggleMs = nowMs;
                    owner.m_AISystem.SetInputParamSkill(skill);
                    return 1;
                }
                if ((!enemyWithinRot || GetHpPctD4(owner) <= 1200) && rotOpen)
                {
                    _sharedTriggerParam.Clean();
                    if (skill.IsSkillAvaliable_(_sharedTriggerParam) != MobaSkill.SkillAvaliableState.OK)
                    {
                        return 0;
                    }
                    _heroSlots[slotIdx].SharkRotActive = false;
                    _heroSlots[slotIdx].LastSharkRotToggleMs = nowMs;
                    owner.m_AISystem.SetInputParamSkill(skill);
                    return 1;
                }
                return 0;
            }

            return -1;
        }

        private static bool HasEnemyWithinRadius(BattleActor owner, int radiusD4)
        {
            if (owner == null || owner.OwnerBattle == null || owner.Team == null ||
                owner.actorInfo == null || owner.actorInfo.Transform == null)
            {
                return false;
            }
            BattleTeam oppTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (oppTeam == null || oppTeam.Members == null) return false;

            LogicVector3 myPos = owner.actorInfo.Transform.position;
            List<BattleActor> enemies = oppTeam.Members;
            for (int i = 0; i < enemies.Count; i++)
            {
                BattleActor e = enemies[i];
                if (!IsActorAlive(e) || e.actorInfo.Transform == null) continue;
                if (e.ActorType != 0 && e.ActorType != 1) continue;
                if (!WemobaAiVisionAndDodge.IsEnemyFairlyVisible(owner, e)) continue;
                if (DistXZ_D4(myPos, e.actorInfo.Transform.position) <= radiusD4)
                {
                    return true;
                }
            }
            return false;
        }

        // ==================== 5. 10-Summoner-Spell Role Assignment & Tactical Brain ====================

        /// <summary>
        /// Deterministically assigns 2 summoner spells to AI heroes whose slots are both empty (0),
        /// based on HeroDescCompress.bType and iRole.
        /// </summary>
        public static void EnsureBotSummonerSkills(BattleHero hero)
        {
            if (hero == null || WemobaLanSession.IsOnlineGame || BattleUitls.IsPVEMode() || BattleUitls.IsArenaMode() || BattleUitls.IsPlayer(hero))
            {
                return;
            }
            if (hero.actorInfo == null || hero.mPlayerSkillLoader == null)
            {
                return;
            }
            if (MAMI.CoreEntry.gameContext == null || MAMI.CoreEntry.gameContext.TalentSkillMgr == null ||
                !MAMI.CoreEntry.gameContext.TalentSkillMgr.IsOpenTalentSkillSystem())
            {
                return;
            }

            EnsureBattleFresh(hero.OwnerBattle);
            int slotIdx = GetHeroSlotIndex(hero);
            if (_heroSlots[slotIdx].SummonersEnsured)
            {
                return;
            }
            _heroSlots[slotIdx].SummonersEnsured = true;

            MobaSkill s0 = hero.mPlayerSkillLoader.GetSlotMobaSkill(0);
            MobaSkill s1 = hero.mPlayerSkillLoader.GetSlotMobaSkill(1);
            if (s0 != null || s1 != null)
            {
                return;
            }

            int heroIdx = 0;
            bool teamHasSmite = false;
            if (hero.Team != null && hero.Team.Members != null)
            {
                List<BattleActor> members = hero.Team.Members;
                int seq = 0;
                for (int i = 0; i < members.Count; i++)
                {
                    BattleActor m = members[i];
                    if (m == null || m.ActorType != 0) continue;
                    if (m == hero)
                    {
                        heroIdx = seq;
                    }
                    else
                    {
                        BattleHero bh = m as BattleHero;
                        if (bh != null && bh.mPlayerSkillLoader != null)
                        {
                            MobaSkill ms0 = bh.mPlayerSkillLoader.GetSlotMobaSkill(0);
                            MobaSkill ms1 = bh.mPlayerSkillLoader.GetSlotMobaSkill(1);
                            if (IdentifySummonerRole(ms0) == SUMMONER_SMITE || IdentifySummonerRole(ms1) == SUMMONER_SMITE)
                            {
                                teamHasSmite = true;
                            }
                        }
                    }
                    seq++;
                }
            }

            int mapId = BattleServerLogicCtrl.iMapID;
            int roleId = hero.actorInfo.iRole;
            int seed = (mapId == 1914) ? (roleId + heroIdx) : roleId;
            byte heroType = 0;
            HeroDescCompress hdesc = HeroCache.GetHeroConfigByID(roleId);
            if (hdesc != null)
            {
                heroType = hdesc.bType;
            }

            int spell0 = SUMMONER_FLASH;
            int spell1 = SUMMONER_IGNITE;

            switch (heroType)
            {
                case 2: // Mage: Flash + Stasis / Clarity
                    spell0 = SUMMONER_FLASH;
                    spell1 = ((seed & 1) == 0) ? SUMMONER_STASIS : SUMMONER_CLARITY;
                    break;
                case 3: // Marksman / ADC: Flash + Heal / Cleanse
                    spell0 = SUMMONER_FLASH;
                    spell1 = ((seed & 1) == 0) ? SUMMONER_HEAL : SUMMONER_CLEANSE;
                    break;
                case 4: // Assassin: Flash + Smite (max 1 per team) / Ignite
                    spell0 = SUMMONER_FLASH;
                    spell1 = (!teamHasSmite && (seed & 1) != 0) ? SUMMONER_SMITE : SUMMONER_IGNITE;
                    break;
                case 5: // Support / Tank: Flash + Exhaust / Heal
                    spell0 = SUMMONER_FLASH;
                    spell1 = ((seed & 1) == 0) ? SUMMONER_EXHAUST : SUMMONER_HEAL;
                    break;
                default: // Warrior / Tank / Fallback: Flash + Smite (max 1 per team) / Ignite / Barrier
                    spell0 = SUMMONER_FLASH;
                    spell1 = (!teamHasSmite && (seed % 3) == 0) ? SUMMONER_SMITE : (((seed & 1) == 0) ? SUMMONER_IGNITE : SUMMONER_BARRIER);
                    break;
            }

            if (WemobaSurrenderAndModeRules.IsAramMap(mapId) && spell1 == SUMMONER_SMITE)
            {
                spell1 = ((seed & 1) == 0) ? SUMMONER_IGNITE : SUMMONER_BARRIER;
            }

            hero.mPlayerSkillLoader.LoadSkill(0, spell0);
            if (mapId != 1901)
            {
                hero.mPlayerSkillLoader.LoadSkill(1, spell1);
            }
        }

        private static bool CastSummonerSelf(MobaSkill sk, BattleActor owner)
        {
            if (sk == null || sk.skillData == null || owner == null || owner.actorInfo == null) return false;
            _sharedTriggerParam.Clean();
            _sharedTriggerParam.skillData = sk.skillData;
            _sharedTriggerParam.specifiedTarget = owner.actorInfo;
            _sharedTriggerParam.findTarget = SkillFindTarget.FindBattleActor;
            _sharedTriggerParam.bIsSetAttackState = false;
            sk.CastSkill(_sharedTriggerParam);
            return true;
        }

        private static bool CastSummonerTarget(MobaSkill sk, BattleActor target)
        {
            if (sk == null || sk.skillData == null || target == null || target.actorInfo == null) return false;
            _sharedTriggerParam.Clean();
            _sharedTriggerParam.skillData = sk.skillData;
            _sharedTriggerParam.specifiedTarget = target.actorInfo;
            _sharedTriggerParam.findTarget = SkillFindTarget.FindBattleActor;
            _sharedTriggerParam.bIsSetAttackState = false;
            sk.CastSkill(_sharedTriggerParam);
            return true;
        }

        private static bool CastSummonerPos(MobaSkill sk, LogicVector3 dst)
        {
            if (sk == null || sk.skillData == null) return false;
            _sharedTriggerParam.Clean();
            _sharedTriggerParam.skillData = sk.skillData;
            _sharedTriggerParam.specifiedPos = dst;
            _sharedTriggerParam.findTarget = SkillFindTarget.FindPosition;
            _sharedTriggerParam.bIsSetAttackState = false;
            sk.CastSkill(_sharedTriggerParam);
            return true;
        }

        private static bool IsSummonerReady(BattleActor owner, MobaSkill skill)
        {
            if (skill == null || skill.skillData == null) return false;
            if (skill.iRestCoolDownFrames > 0) return false;
            _sharedTriggerParam.Clean();
            _sharedTriggerParam.skillData = skill.skillData;
            return skill.IsSkillAvaliable(_sharedTriggerParam) == MobaSkill.SkillAvaliableState.OK;
        }

        private static bool IsHardCrowdControlled(BattleActor owner)
        {
            if (owner == null || owner.actorInfo == null || owner.actorInfo.attrib == null) return false;
            return owner.actorInfo.attrib.GetState(ActorStateType.EPSI_NO_MOVE) ||
                   owner.actorInfo.attrib.GetState(ActorStateType.EPSI_CAN_NOT_SPELL_ATTACK) ||
                   owner.actorInfo.attrib.GetState(ActorStateType.EPSI_HUNG);
        }

        private static BattleActor FindSmiteableObjective(BattleActor owner, int smiteDmg, int rangeD4)
        {
            if (owner == null || owner.OwnerBattle == null || owner.OwnerBattle.mWhiteTeam == null ||
                owner.OwnerBattle.mWhiteTeam.Members == null || owner.actorInfo.Transform == null)
            {
                return null;
            }
            LogicVector3 myPos = owner.actorInfo.Transform.position;
            List<BattleActor> neutrals = owner.OwnerBattle.mWhiteTeam.Members;
            for (int i = 0; i < neutrals.Count; i++)
            {
                BattleActor n = neutrals[i];
                if (!WemobaAiVisionAndDodge.CanTarget(owner, n)) continue;
                // Dragon/Baron Boss (ActorType == 3) or large Jungle Buff monster (ActorType == 2)
                if (n.ActorType != 3 && n.ActorType != 2) continue;
                int hp = n.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                if (hp <= 0 || hp > smiteDmg) continue;
                if (DistXZ_D4(myPos, n.actorInfo.Transform.position) <= rangeD4)
                {
                    return n;
                }
            }
            return null;
        }

        private static int IdentifySummonerRole(MobaSkill skill)
        {
            if (skill == null || skill.skillData == null) return 0;
            int vr = skill.skillData.iRole;
            if (vr >= SUMMONER_HEAL && vr <= SUMMONER_STASIS)
            {
                return vr;
            }
            return 0;
        }

        /// <summary>
        /// Frame-level tactical brain for all 10 summoner spells.
        /// Evaluates in priority order and dispatches via BattleInput (cmdId = 4).
        /// </summary>
        public static bool TickSummonerSpellBrain(BattleActor owner, BattleActor primaryTarget, int tier, bool imminentLethalHit, int estIncomingDmg)
        {
            if (tier <= 0 || !IsActorAlive(owner) || owner.ActorType != 0 || owner.OwnerBattle == null)
            {
                return false;
            }

            BattleHero hero = owner as BattleHero;
            if (hero == null || hero.mPlayerSkillLoader == null)
            {
                return false;
            }

            EnsureBotSummonerSkills(hero);

            EnsureBattleFresh(owner.OwnerBattle);
            int nowMs = owner.OwnerBattle.AccuTime;
            int slotIdx = GetHeroSlotIndex(owner);

            // Throttle evaluation to every 150ms (unless imminent lethal hit or hard CC)
            if (!imminentLethalHit && !IsHardCrowdControlled(owner))
            {
                if (nowMs - _heroSlots[slotIdx].LastSummonerEvalMs < 150)
                {
                    return false;
                }
            }
            if (nowMs - _heroSlots[slotIdx].LastSummonerCastMs < 400)
            {
                return false;
            }
            _heroSlots[slotIdx].LastSummonerEvalMs = nowMs;

            int ownerHp = owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
            int ownerHpPct = GetHpPctD4(owner);
            int ownerMpPct = GetMpPctD4(owner);
            int ownerLv = GetHeroLevel(owner);
            LogicVector3 ownerPos = owner.actorInfo.Transform.position;

            bool hasTarget = IsActorAlive(primaryTarget) && !primaryTarget.IsInWuDi() && primaryTarget.actorInfo.Transform != null;
            int targetDistD4 = hasTarget ? DistXZ_D4(ownerPos, primaryTarget.actorInfo.Transform.position) : int.MaxValue;
            int targetHpPct = hasTarget ? GetHpPctD4(primaryTarget) : 10000;

            for (int s = 0; s < 2; s++)
            {
                MobaSkill sk = hero.mPlayerSkillLoader.GetSlotMobaSkill(s);
                if (sk == null || sk.skillData == null) continue;
                int vr = IdentifySummonerRole(sk);
                if (vr == 0) continue;

                // Cleanse (24000005): immediate cast when hard-CC'd (can be cast while CC'd)
                if (vr == SUMMONER_CLEANSE)
                {
                    if (sk.iRestCoolDownFrames <= 0 && IsHardCrowdControlled(owner) && PlayerSkillProxy.Inst.CanCastPurification(owner))
                    {
                        if (CastSummonerSelf(sk, owner))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    continue;
                }

                if (vr != SUMMONER_SMITE && !IsSummonerReady(owner, sk)) continue;

                // Stasis (24000009) / Barrier (24000004): before lethal hit or heavy incoming burst
                if (vr == SUMMONER_STASIS || vr == SUMMONER_BARRIER)
                {
                    if (imminentLethalHit || (estIncomingDmg >= ownerHp && ownerHp > 0) || (ownerHpPct <= 2000 && hasTarget && targetDistD4 <= 60000))
                    {
                        if (CastSummonerSelf(sk, owner))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    continue;
                }

                // Smite (24000007): secure Dragon/Baron/Buff when HP <= 350 + lv * 50
                if (vr == SUMMONER_SMITE)
                {
                    int smiteDmg = 350 + ownerLv * 50;
                    int smiteRange = sk.skillData.iDist > 0 ? sk.skillData.iDist : 65000;
                    BattleActor obj = FindSmiteableObjective(owner, smiteDmg, smiteRange);
                    if (obj != null)
                    {
                        if (WemobaHeroFixes.PlaySmite(sk, obj))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    continue;
                }

                // Exhaust (24000002): enemy assassin/burst hero diving into melee range
                if (vr == SUMMONER_EXHAUST)
                {
                    int exRange = sk.skillData.iDist > 0 ? sk.skillData.iDist : 60000;
                    if (hasTarget && primaryTarget.ActorType == 0 && targetDistD4 <= exRange &&
                        (targetDistD4 <= 38000 || ownerHpPct <= 5500))
                    {
                        if (CastSummonerTarget(sk, primaryTarget))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    continue;
                }

                // Ignite (24000006): execute low-HP enemy hero
                if (vr == SUMMONER_IGNITE)
                {
                    int igRange = sk.skillData.iDist > 0 ? sk.skillData.iDist : 60000;
                    if (hasTarget && primaryTarget.ActorType == 0 && targetDistD4 <= igRange && targetHpPct <= 2800)
                    {
                        if (CastSummonerTarget(sk, primaryTarget))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    continue;
                }

                // Heal (24000000): emergency HP recovery in combat
                if (vr == SUMMONER_HEAL)
                {
                    if (ownerHpPct <= 3200 && (imminentLethalHit || (hasTarget && targetDistD4 <= 75000)))
                    {
                        if (CastSummonerSelf(sk, owner))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    continue;
                }

                // Flash (24000003): desperate escape away from threat OR gap-close execute
                if (vr == SUMMONER_FLASH)
                {
                    int flashDist = sk.skillData.iDist > 0 ? sk.skillData.iDist : 45000;
                    if (hasTarget && (imminentLethalHit || (ownerHpPct <= 1800 && targetDistD4 <= 50000)))
                    {
                        // Escape directly away from primaryTarget
                        LogicVector3 tPos = primaryTarget.actorInfo.Transform.position;
                        LogicVector3 awayDir = NormalizeXZ_D4(ownerPos.x - tPos.x, ownerPos.z - tPos.z);
                        LogicVector3 dst = new LogicVector3(
                            ownerPos.x + (int)((long)awayDir.x * (long)flashDist / 10000L),
                            ownerPos.y,
                            ownerPos.z + (int)((long)awayDir.z * (long)flashDist / 10000L));
                        if (CastSummonerPos(sk, dst))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    else if (hasTarget && primaryTarget.ActorType == 0 && targetHpPct <= 1400 &&
                             ownerHpPct >= 5000 && targetDistD4 > 45000 && targetDistD4 <= 85000)
                    {
                        // Gap-close execute
                        LogicVector3 tPos = primaryTarget.actorInfo.Transform.position;
                        LogicVector3 towardDir = NormalizeXZ_D4(tPos.x - ownerPos.x, tPos.z - ownerPos.z);
                        LogicVector3 dst = new LogicVector3(
                            ownerPos.x + (int)((long)towardDir.x * (long)flashDist / 10000L),
                            ownerPos.y,
                            ownerPos.z + (int)((long)towardDir.z * (long)flashDist / 10000L));
                        if (CastSummonerPos(sk, dst))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    continue;
                }

                // Sprint (24000001): chase low-HP fleeing target or escape when low HP
                if (vr == SUMMONER_SPRINT)
                {
                    bool chase = hasTarget && primaryTarget.ActorType == 0 && targetHpPct <= 3500 &&
                                 targetDistD4 >= 45000 && targetDistD4 <= 105000 && ownerHpPct >= 4500;
                    bool escape = ownerHpPct <= 2800 && hasTarget && targetDistD4 <= 65000;
                    if (chase || escape)
                    {
                        if (CastSummonerSelf(sk, owner))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    continue;
                }

                // Clarity (24000008): restore mana when low MP (< 28%)
                if (vr == SUMMONER_CLARITY)
                {
                    if (ownerMpPct <= 2800)
                    {
                        if (CastSummonerSelf(sk, owner))
                        {
                            _heroSlots[slotIdx].LastSummonerCastMs = nowMs;
                            return true;
                        }
                    }
                    continue;
                }
            }

            return false;
        }
    }
}
