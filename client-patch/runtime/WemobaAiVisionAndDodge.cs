using System;
using System.Collections.Generic;
using MAMI_Logic;
using MagicField;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    /// <summary>
    /// AI Vision (Symmetric Fog-of-War &amp; Team Belief Memory) and Skillshot Dodge Engine.
    /// - 100% pure D4 fixed-point integer arithmetic (Int32/Int64 + LogicVector3 only)
    /// - 100% lockstep deterministic &amp; symmetric across Blue/Red teams (never reads local player perspective)
    /// - 0 generic MethodSpec calls (Mono 2.0 Gate 1c), 0 LINQ/System.Core (Gate 1b), 0 heap allocs on hot paths
    /// </summary>
    public static class WemobaAiVisionAndDodge
    {
        private const int MAX_BELIEF_SLOTS = 16;
        private const int MAX_DODGE_SLOTS = 32;
        private const int DODGE_THROTTLE_MS = 200;

        // Fair vision ranges in D4 (10000 = 1.0m)
        private const int SIGHT_RANGE_HERO_D4 = 130000;
        private const int SIGHT_RANGE_TOWER_D4 = 150000;
        private const int SIGHT_RANGE_MINION_D4 = 110000;

        private const int DEFAULT_OWNER_RADIUS_D4 = 5000;
        private const int DODGE_MARGIN_D4 = 2500;
        private const int DODGE_STEP_EXTRA_D4 = 12000;
        private const int MINION_SHIELD_RANGE_D4 = 25000;
        private const int BUSH_PROBE_WINDOW_MS = 3200;

        private struct BeliefSlot
        {
            public int ActorId;
            public LogicVector3 LastSeenPos;
            public int LastSeenMs;
            public LogicVector3 LastSeenDir;
            public int LastSeenHpPctD4;
            public int WasInGrassId;
        }

        private struct DodgeSlot
        {
            public int ActorId;
            public int LastDodgeMs;
            public LogicVector3 LastDodgePos;
            public bool FlipNormal;
        }

        // teamIdx 0 = Blue, teamIdx 1 = Red
        private static readonly BeliefSlot[] _blueBeliefs = new BeliefSlot[MAX_BELIEF_SLOTS];
        private static readonly BeliefSlot[] _redBeliefs = new BeliefSlot[MAX_BELIEF_SLOTS];
        private static readonly DodgeSlot[] _dodgeSlots = new DodgeSlot[MAX_DODGE_SLOTS];
        private static Battle _lastBattle;
        private static int _lastBeliefTickMs = -1;

        // Keep native iteration order. Snapshot membership and team sight only, independent of local presentation.
        private sealed class Side
        {
            internal readonly List<BattleActor> Heroes = new List<BattleActor>(6);
            internal readonly List<BattleActor> Minions = new List<BattleActor>(32);
            internal readonly List<BattleActor> Monsters = new List<BattleActor>(2);
            internal readonly List<BattleActor> Towers = new List<BattleActor>(16);
            internal readonly List<BattleActor> Fields = new List<BattleActor>(16);

            internal void Build(BattleTeam team)
            {
                Heroes.Clear();
                Minions.Clear();
                Monsters.Clear();
                Towers.Clear();
                Fields.Clear();
                if (team == null || team.Members == null) return;
                List<BattleActor> actors = team.Members;
                for (int i = 0; i < actors.Count; ++i)
                {
                    BattleActor a = actors[i];
                    if (!IsActorAliveValid(a)) continue;
                    switch (a.ActorType)
                    {
                        case 0: Heroes.Add(a); break;
                        case 1: Minions.Add(a); break;
                        case 2: Monsters.Add(a); break;
                        case 5: case 6: Towers.Add(a); break;
                        case 9: Fields.Add(a); break;
                    }
                }
            }
        }

        private static readonly Side Blue = new Side(), Red = new Side();
        private struct Threat
        {
            internal SkillFlow Flow;
            internal SkillNode Node;
            internal BattleActor Caster;
            internal bool BlueVisible, RedVisible;
        }
        private static readonly List<Threat> Threats = new List<Threat>(64);
        private static Battle _snapshotBattle;
        private static int _snapshotMs;

        private static void Snapshot(Battle battle)
        {
            EnsureBattleFresh(battle);
            if (_snapshotBattle == battle && _snapshotMs == battle.AccuTime) return;
            Blue.Build(battle.BlueTeam);
            Red.Build(battle.RedTeam);
            Threats.Clear();
            BattleDriver driver = BattleDriver.Instance;
            List<SkillFlow> flows = driver == null || driver.skillFlowMgr == null ? null : driver.skillFlowMgr.playingFlow;
            if (flows != null)
            {
                for (int i = 0; i < flows.Count; ++i)
                {
                    SkillFlow flow = flows[i];
                    if (flow == null || flow.state != SkillFlowState.Running || flow.runningNode == null) continue;
                    if (flow.skillInfo == null || flow.skillInfo.attacker == null) continue;
                    BattleActor caster = flow.skillInfo.attacker.battleActor;
                    if (caster == null || caster.Team == null) continue;
                    Threat threat = new Threat { Flow = flow, Caster = caster };
                    bool first = true;
                    for (int j = 0; j < flow.runningNode.Count; ++j)
                    {
                        SkillNode node = flow.runningNode[j];
                        if (node == null || node.bIsEnd) continue;
                        if (node is CreateFlyArrow || node is FlyBackArrow || node is CreateHelixArrow || node is RangeHitInterval)
                        {
                            if (first)
                            {
                                first = false;
                                threat.BlueVisible = caster.Team != battle.BlueTeam && IsEnemyFairlyVisibleToTeam(battle.BlueTeam, caster);
                                threat.RedVisible = caster.Team != battle.RedTeam && IsEnemyFairlyVisibleToTeam(battle.RedTeam, caster);
                            }
                            threat.Node = node;
                            Threats.Add(threat);
                        }
                    }
                }
            }
            _snapshotBattle = battle;
            _snapshotMs = battle.AccuTime;
        }

        internal static List<BattleActor> Alive(BattleTeam team, int type)
        {
            Battle battle = team.Owner;
            if (battle == null) return team.Members;
            Side side = team == battle.BlueTeam ? Blue : team == battle.RedTeam ? Red : null;
            if (side == null) return team.Members;
            Snapshot(battle);
            switch (type)
            {
                case 0: return side.Heroes;
                case 1: return side.Minions;
                case 2: return side.Monsters;
                case 5: return side.Towers;
                case 9: return side.Fields;
                default: return team.Members;
            }
        }

        public static void ResetMatchState()
        {
            _snapshotBattle = null;
            Blue.Build(null);
            Red.Build(null);
            Threats.Clear();
            for (int i = 0; i < MAX_BELIEF_SLOTS; i++)
            {
                _blueBeliefs[i] = default(BeliefSlot);
                _redBeliefs[i] = default(BeliefSlot);
            }
            for (int i = 0; i < MAX_DODGE_SLOTS; i++)
            {
                _dodgeSlots[i] = default(DodgeSlot);
            }
            _lastBattle = null;
            _lastBeliefTickMs = -1;
        }

        private static int GetDodgeSlotIndex(int actorId)
        {
            int start = actorId & (MAX_DODGE_SLOTS - 1);
            int emptyIdx = -1;
            for (int i = 0; i < MAX_DODGE_SLOTS; i++)
            {
                int idx = (start + i) & (MAX_DODGE_SLOTS - 1);
                if (_dodgeSlots[idx].ActorId == actorId)
                {
                    return idx;
                }
                if (emptyIdx < 0 && _dodgeSlots[idx].ActorId == 0)
                {
                    emptyIdx = idx;
                }
            }
            int useIdx = emptyIdx >= 0 ? emptyIdx : start;
            _dodgeSlots[useIdx] = default(DodgeSlot);
            _dodgeSlots[useIdx].ActorId = actorId;
            return useIdx;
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

        private static BeliefSlot[] GetTeamBeliefs(BattleTeam team)
        {
            if (team == null) return null;
            if (team.m_TeamType == BattleTeamType.TeamType_Blue) return _blueBeliefs;
            if (team.m_TeamType == BattleTeamType.TeamType_Red) return _redBeliefs;
            return null;
        }

        // BattleActor.IsInvalid also tests the local sceneObj. Only use its logical lifetime flag.
        internal static bool IsActorAliveValid(BattleActor actor)
        {
            if (actor == null || actor.m_isInvalid || actor.ActorId <= 0 || actor.Team == null ||
                actor.OwnerBattle == null || actor.OwnerBattle.ActorManager == null ||
                actor.OwnerBattle.ActorManager.Actors == null || actor.OwnerBattle.ActorManager.GetActorById(actor.ActorId) != actor) return false;
            ActorInfo info = actor.actorInfo;
            return info != null && info.battleActor == actor && !info.IsCleanUP && info.Transform != null &&
                info.attrib != null && (actor.ActorType == 9 ? !info.attrib.bIsDead : info.attrib.IsAlive()) &&
                (info.behavior == null ||
                info.behavior.logicMovement == null || info.behavior.logicMovement.state == null ||
                info.behavior.logicMovement.state.stateId != ActorStateId.Dead);
        }

        private static bool HasTrueSight(BattleTeam team, BattleActor enemy)
        {
            if (team == enemy.Team || team.Members == null) return false;
            LogicVector3 target = GetActorPos(enemy);
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor source = team.Members[i];
                if (!(source is BattleTower || source is BattleBase || source is BattleSpring) ||
                    !IsActorAliveValid(source) || source.Team != team || source.actorInfo.behavior == null) continue;
                List<MobaSkill> skills = source.actorInfo.behavior.mobaSkills;
                if (skills == null || skills.Count == 0 || skills[0] == null) continue;
                long range = skills[0].GetAttackDistance(enemy);
                if (range > 0 && DistSqXZ(GetActorPos(source), target) <= range * range) return true;
            }
            return false;
        }

        // HideController's logic flags, without the client-only grass fade or watcher.IsInvalid.
        private static bool Revealed(BattleTeam team, BattleActor enemy)
        {
            HideController hide = enemy.m_HideController;
            if (hide == null || enemy.IsInXSpace()) return false;
            if (hide.skillShowFlag || enemy.actorInfo.attrib.GetState(ActorStateType.EPSI_FORCE_SHOW)) return true;
            return (hide.delayGrass <= 0 || team.GetGrassMark(hide.delayGrass) || hide.grassCastSkillTime > 0) &&
                (!enemy.actorInfo.attrib.GetState(ActorStateType.EPSI_HIDDEN) || HasTrueSight(team, enemy));
        }

        internal static bool CanTarget(BattleActor watcher, BattleActor target)
        {
            if (!IsActorAliveValid(watcher) || !IsActorAliveValid(target) ||
                target.OwnerBattle != watcher.OwnerBattle || target.Team.m_TeamType == watcher.Team.m_TeamType ||
                target.IsInWuDi() || (target.BuffCtrl != null && target.BuffCtrl.IsInStory()) ||
                watcher.m_HideController == null || (watcher.m_HideController.flashHide && target.IsBiology()) ||
                !Revealed(watcher.Team, target)) return false;
            int type = target.ActorType;
            if (type == 10 || (WemobaSmartAiV2.IsLaneBaron(target) &&
                !IsPointVisibleToTeam(watcher.Team, GetActorPos(target)))) return false;
            CreatureDescCompress desc = target.actorInfo.m_CreatureDes;
            if (desc == null) return true;
            if (target.IsDogface() || type == 4 || type == 7 || type == 14) return desc.iNoSelectFlag != 2;
            return !(type == 17 && desc.iResID == 2001) && !(type == 13 && desc.iCallGroupID == 7300);
        }

        private static LogicVector3 GetActorPos(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null) return LogicVector3.zero;
            return actor.actorInfo.Position;
        }

        private static LogicVector3 GetActorFace(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.Transform == null) return LogicVector3.zero;
            return actor.actorInfo.Transform.faceToD4;
        }

        private static int GetSightRangeD4(BattleActor unit)
        {
            int t = unit.ActorType;
            if (t == 0) return SIGHT_RANGE_HERO_D4;
            if (t == 5 || t == 6 || t == 4 || t == 7) return SIGHT_RANGE_TOWER_D4;
            return SIGHT_RANGE_MINION_D4;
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

        private static int GetHpPctD4(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.attrib == null) return 10000;
            int maxHp = actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
            if (maxHp <= 0) return 10000;
            int curHp = actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
            if (curHp <= 0) return 0;
            long pct = ((long)curHp * 10000L) / (long)maxHp;
            if (pct > 10000L) pct = 10000L;
            return (int)pct;
        }

        private static int GetActorRadiusD4(BattleActor actor)
        {
            if (actor == null) return DEFAULT_OWNER_RADIUS_D4;
            int r = (int)actor.radius;
            if (r <= 1000) return DEFAULT_OWNER_RADIUS_D4;
            return r;
        }

        public static bool IsPointVisibleToTeam(BattleTeam team, LogicVector3 pos)
        {
            if (team == null) return false;
            List<BattleActor> members = team.Members;
            if (members == null) return false;
            int count = members.Count;
            for (int i = 0; i < count; i++)
            {
                BattleActor ally = members[i];
                if (!IsActorAliveValid(ally)) continue;
                int sight = GetSightRangeD4(ally);
                long sightSq = (long)sight * (long)sight;
                if (DistSqXZ(GetActorPos(ally), pos) <= sightSq)
                {
                    return true;
                }
            }
            return false;
        }

        internal static bool IsEnemyFairlyVisibleToTeam(BattleTeam team, BattleActor enemy)
        {
            if (team == null || !IsActorAliveValid(enemy))
            {
                return false;
            }
            if (!Revealed(team, enemy))
            {
                return false;
            }
            return IsPointVisibleToTeam(team, GetActorPos(enemy));
        }

        public static bool IsEnemyFairlyVisible(BattleActor watcher, BattleActor enemy)
        {
            if (watcher == null || watcher.Team == null || !IsActorAliveValid(enemy))
            {
                return false;
            }
            return IsEnemyFairlyVisibleToTeam(watcher.Team, enemy);
        }

        private static void UpdateTeamBeliefsForSide(BattleTeam watcherTeam, BattleTeam enemyTeam, BeliefSlot[] beliefs, int nowMs)
        {
            if (watcherTeam == null || enemyTeam == null || beliefs == null) return;
            List<BattleActor> enemies = Alive(enemyTeam, 0);
            if (enemies == null) return;

            int count = enemies.Count;
            for (int i = 0; i < count; i++)
            {
                BattleActor enemy = enemies[i];
                if (enemy == null || enemy.ActorType != 0 || !IsActorAliveValid(enemy)) continue;
                if (!IsEnemyFairlyVisibleToTeam(watcherTeam, enemy)) continue;

                int actorId = enemy.ActorId;
                int slotIdx = -1;
                int emptyIdx = -1;
                for (int s = 0; s < MAX_BELIEF_SLOTS; s++)
                {
                    if (beliefs[s].ActorId == actorId)
                    {
                        slotIdx = s;
                        break;
                    }
                    if (emptyIdx < 0 && beliefs[s].ActorId == 0)
                    {
                        emptyIdx = s;
                    }
                }
                if (slotIdx < 0)
                {
                    slotIdx = emptyIdx >= 0 ? emptyIdx : (actorId & (MAX_BELIEF_SLOTS - 1));
                }

                beliefs[slotIdx].ActorId = actorId;
                beliefs[slotIdx].LastSeenPos = GetActorPos(enemy);
                beliefs[slotIdx].LastSeenMs = nowMs;
                beliefs[slotIdx].LastSeenDir = GetActorFace(enemy);
                beliefs[slotIdx].LastSeenHpPctD4 = GetHpPctD4(enemy);
                beliefs[slotIdx].WasInGrassId = enemy.m_HideController != null ? enemy.m_HideController.delayGrass : 0;
            }
        }

        public static void TickTeamBeliefs(Battle battle)
        {
            if (battle == null) return;
            EnsureBattleFresh(battle);
            int nowMs = (int)battle.AccuTime;
            // Run at most once per logic frame (prevents 10x redundant O(N^2) scans across 10 AI heroes)
            if (nowMs == _lastBeliefTickMs)
            {
                return;
            }
            _lastBeliefTickMs = nowMs;
            UpdateTeamBeliefsForSide(battle.BlueTeam, battle.RedTeam, _blueBeliefs, nowMs);
            UpdateTeamBeliefsForSide(battle.RedTeam, battle.BlueTeam, _redBeliefs, nowMs);
        }

        private static BattleActor FindEnemyHeroById(BattleTeam enemyTeam, int actorId)
        {
            if (enemyTeam == null || actorId <= 0) return null;
            List<BattleActor> members = enemyTeam.Members;
            if (members == null) return null;
            int count = members.Count;
            for (int i = 0; i < count; i++)
            {
                BattleActor a = members[i];
                if (a != null && a.ActorType == 0 && a.ActorId == actorId)
                {
                    return a;
                }
            }
            return null;
        }

        public static int CountPerceivedEnemiesNear(BattleActor owner, LogicVector3 center, int radiusD4, int memoryWindowMs)
        {
            if (owner == null || owner.Team == null || owner.OwnerBattle == null || radiusD4 <= 0)
            {
                return 0;
            }
            EnsureBattleFresh(owner.OwnerBattle);
            BattleTeam enemyTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (enemyTeam == null || enemyTeam.Members == null) return 0;

            long radSq = (long)radiusD4 * (long)radiusD4;
            int nowMs = (int)owner.OwnerBattle.AccuTime;
            BeliefSlot[] beliefs = GetTeamBeliefs(owner.Team);
            int total = 0;

            List<BattleActor> enemies = Alive(enemyTeam, 0);
            int count = enemies.Count;
            for (int i = 0; i < count; i++)
            {
                BattleActor enemy = enemies[i];
                if (enemy == null || enemy.ActorType != 0 || !IsActorAliveValid(enemy)) continue;

                if (IsEnemyFairlyVisibleToTeam(owner.Team, enemy))
                {
                    if (DistSqXZ(GetActorPos(enemy), center) <= radSq)
                    {
                        total++;
                    }
                }
                else if (beliefs != null && memoryWindowMs > 0)
                {
                    int aid = enemy.ActorId;
                    for (int s = 0; s < MAX_BELIEF_SLOTS; s++)
                    {
                        if (beliefs[s].ActorId == aid)
                        {
                            int age = nowMs - beliefs[s].LastSeenMs;
                            if (age >= 0 && age <= memoryWindowMs && DistSqXZ(beliefs[s].LastSeenPos, center) <= radSq)
                            {
                                total++;
                            }
                            break;
                        }
                    }
                }
            }
            return total;
        }

        public static bool TryGetSuspiciousBushProbe(BattleActor owner, int skillRangeD4, out LogicVector3 probePos)
        {
            probePos = LogicVector3.zero;
            if (!IsActorAliveValid(owner) || owner.Team == null || owner.OwnerBattle == null || skillRangeD4 <= 0)
            {
                return false;
            }
            EnsureBattleFresh(owner.OwnerBattle);
            BeliefSlot[] beliefs = GetTeamBeliefs(owner.Team);
            if (beliefs == null) return false;

            BattleTeam enemyTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (enemyTeam == null) return false;

            int nowMs = (int)owner.OwnerBattle.AccuTime;
            long rangeSq = (long)skillRangeD4 * (long)skillRangeD4;
            LogicVector3 ownerPos = GetActorPos(owner);
            int bestAge = BUSH_PROBE_WINDOW_MS;
            bool found = false;

            for (int s = 0; s < MAX_BELIEF_SLOTS; s++)
            {
                int aid = beliefs[s].ActorId;
                if (aid <= 0) continue;

                int age = nowMs - beliefs[s].LastSeenMs;
                if (age <= 0 || age >= BUSH_PROBE_WINDOW_MS) continue;

                BattleActor enemy = FindEnemyHeroById(enemyTeam, aid);
                if (!IsActorAliveValid(enemy)) continue;
                if (IsEnemyFairlyVisibleToTeam(owner.Team, enemy)) continue;

                long distSq = DistSqXZ(ownerPos, beliefs[s].LastSeenPos);
                if (distSq > rangeSq) continue;

                if (beliefs[s].WasInGrassId > 0 || age < bestAge)
                {
                    if (!found || age < bestAge)
                    {
                        bestAge = age;
                        probePos = beliefs[s].LastSeenPos;
                        found = true;
                    }
                }
            }
            return found;
        }

        private static int GetReactionDelayMs(int tier)
        {
            if (tier >= 4) return 66;
            if (tier >= 2) return 133;
            return 200;
        }

        private static bool TryFindMinionShieldPos(
            BattleActor owner,
            LogicVector3 ownerPos,
            LogicVector3 rayStart,
            long dirX,
            long dirZ,
            long dirLen,
            long ownerProjD4,
            int hitRadiusD4,
            out LogicVector3 shieldPos)
        {
            shieldPos = LogicVector3.zero;
            if (owner == null || owner.Team == null || owner.Team.Members == null || dirLen <= 0L)
            {
                return false;
            }
            long maxDistSq = (long)MINION_SHIELD_RANGE_D4 * (long)MINION_SHIELD_RANGE_D4;
            List<BattleActor> allies = owner.Team.Members;
            int count = allies.Count;
            long bestDistSq = maxDistSq + 1L;
            bool found = false;

            for (int i = 0; i < count; i++)
            {
                BattleActor ally = allies[i];
                if (ally == null || ally.ActorType != 1 || !IsActorAliveValid(ally)) continue;

                LogicVector3 allyPos = GetActorPos(ally);
                long dSq = DistSqXZ(ownerPos, allyPos);
                if (dSq > maxDistSq || dSq >= bestDistSq) continue;

                long relX = (long)allyPos.x - (long)rayStart.x;
                long relZ = (long)allyPos.z - (long)rayStart.z;
                long proj = (relX * dirX + relZ * dirZ) / dirLen;

                // Must be upstream of owner (between projectile and owner)
                if (proj <= 0L || proj >= ownerProjD4) continue;

                long perp = (relX * (-dirZ) + relZ * dirX) / dirLen;
                if (perp < 0L) perp = -perp;
                if (perp > (long)hitRadiusD4 + 4000L) continue;

                // Position directly behind the minion along ray direction
                long behindX = (long)allyPos.x + (dirX * 12000L) / dirLen;
                long behindZ = (long)allyPos.z + (dirZ * 12000L) / dirLen;
                shieldPos = new LogicVector3((int)behindX, ownerPos.y, (int)behindZ);
                bestDistSq = dSq;
                found = true;
            }
            return found;
        }

        private static bool EvaluateLinearSkillshot(
            BattleActor owner,
            LogicVector3 ownerPos,
            LogicVector3 springPos,
            LogicVector3 rayStart,
            LogicVector3 rayDir,
            int rayLengthD4,
            int radiusD4,
            bool canHideBehindMinion,
            bool flipNormal,
            out LogicVector3 dest,
            out bool lethalCore, bool coreOnly)
        {
            dest = LogicVector3.zero;
            lethalCore = false;

            long dx = (long)rayDir.x;
            long dz = (long)rayDir.z;
            long dirLenSq = dx * dx + dz * dz;
            if (dirLenSq <= 0L) return false;
            long dirLen = Isqrt64(dirLenSq);
            if (dirLen <= 0L) return false;

            long relX = (long)ownerPos.x - (long)rayStart.x;
            long relZ = (long)ownerPos.z - (long)rayStart.z;

            // Projection along ray in D4
            long proj = (relX * dx + relZ * dz) / dirLen;
            if (proj < -radiusD4 || proj > (long)rayLengthD4 + (long)radiusD4)
            {
                return false;
            }

            long clampedProj = proj;
            if (clampedProj < 0L) clampedProj = 0L;
            if (clampedProj > (long)rayLengthD4) clampedProj = (long)rayLengthD4;

            long closestX = (long)rayStart.x + (dx * clampedProj) / dirLen;
            long closestZ = (long)rayStart.z + (dz * clampedProj) / dirLen;
            long offX = (long)ownerPos.x - closestX;
            long offZ = (long)ownerPos.z - closestZ;
            long distSq = offX * offX + offZ * offZ;

            int ownerRadius = GetActorRadiusD4(owner);
            long threatRad = (long)radiusD4 + (long)ownerRadius + (long)DODGE_MARGIN_D4;
            if (distSq >= threatRad * threatRad)
            {
                return false;
            }

            long coreRad = threatRad >> 1;
            lethalCore = distSq <= coreRad * coreRad;
            if (coreOnly && !lethalCore) return false;

            if (canHideBehindMinion)
            {
                LogicVector3 shieldPos;
                if (TryFindMinionShieldPos(owner, ownerPos, rayStart, dx, dz, dirLen, proj, radiusD4, out shieldPos))
                {
                    dest = shieldPos;
                    return true;
                }
            }

            // Two perpendicular normals: left (-dz, 0, dx) and right (dz, 0, -dx)
            long escapeDist = threatRad + (long)DODGE_STEP_EXTRA_D4;
            long leftX = closestX + ((-dz) * escapeDist) / dirLen;
            long leftZ = closestZ + (dx * escapeDist) / dirLen;
            long rightX = closestX + (dz * escapeDist) / dirLen;
            long rightZ = closestZ + ((-dx) * escapeDist) / dirLen;

            LogicVector3 leftPos = new LogicVector3((int)leftX, ownerPos.y, (int)leftZ);
            LogicVector3 rightPos = new LogicVector3((int)rightX, ownerPos.y, (int)rightZ);

            // Score both sides: prefer closer to ally spring and closer to current position
            long leftSpringSq = DistSqXZ(leftPos, springPos);
            long rightSpringSq = DistSqXZ(rightPos, springPos);
            long leftMoveSq = DistSqXZ(leftPos, ownerPos);
            long rightMoveSq = DistSqXZ(rightPos, ownerPos);

            // Weighted comparison (shift right to avoid overflow)
            long leftScore = (leftMoveSq >> 8) + (leftSpringSq >> 10);
            long rightScore = (rightMoveSq >> 8) + (rightSpringSq >> 10);

            if (flipNormal)
            {
                dest = leftScore <= rightScore ? rightPos : leftPos;
            }
            else
            {
                dest = leftScore <= rightScore ? leftPos : rightPos;
            }
            return true;
        }

        private static bool EvaluateCircularThreat(
            BattleActor owner,
            LogicVector3 ownerPos,
            LogicVector3 springPos,
            LogicVector3 center,
            int radiusD4,
            out LogicVector3 dest,
            out bool lethalCore, bool coreOnly)
        {
            dest = LogicVector3.zero;
            lethalCore = false;

            int ownerRadius = GetActorRadiusD4(owner);
            long threatRad = (long)radiusD4 + (long)ownerRadius + (long)DODGE_MARGIN_D4;
            long dx = (long)ownerPos.x - (long)center.x;
            long dz = (long)ownerPos.z - (long)center.z;
            long distSq = dx * dx + dz * dz;
            if (distSq >= threatRad * threatRad)
            {
                return false;
            }

            long coreRad = threatRad >> 1;
            lethalCore = distSq <= coreRad * coreRad;
            if (coreOnly && !lethalCore) return false;

            long escapeDist = threatRad + (long)DODGE_STEP_EXTRA_D4;
            if (distSq <= 100L)
            {
                // Directly on center: flee toward ally spring
                dx = (long)springPos.x - (long)center.x;
                dz = (long)springPos.z - (long)center.z;
                distSq = dx * dx + dz * dz;
            }
            long dist = Isqrt64(distSq);
            if (dist <= 0L)
            {
                dest = new LogicVector3(ownerPos.x + (int)escapeDist, ownerPos.y, ownerPos.z);
                return true;
            }

            long destX = (long)center.x + (dx * escapeDist) / dist;
            long destZ = (long)center.z + (dz * escapeDist) / dist;
            dest = new LogicVector3((int)destX, ownerPos.y, (int)destZ);
            return true;
        }

        private static bool IsInMagicFieldDesc(BuffEffectDescCompress desc, LogicVector3 mfPos, LogicVector3 ownerPos, out int maxRadD4)
        {
            maxRadD4 = 25000;
            if (desc == null) return false;
            MagicFieldDef.MFShapeType shapeType = (MagicFieldDef.MFShapeType)desc.iIntParam3;
            int p1 = desc.iIntParam4;
            int p2 = desc.iIntParam5;

            if (shapeType == MagicFieldDef.MFShapeType.CycleShape)
            {
                int r = p2 > 1000 ? p2 : 25000;
                maxRadD4 = r;
                return DistSqXZ(mfPos, ownerPos) <= (long)r * (long)r;
            }
            if (shapeType == MagicFieldDef.MFShapeType.CircularRingShape)
            {
                int outR = p2 > 1000 ? p2 : 30000;
                int inR = p1 > 0 ? p1 : 0;
                maxRadD4 = outR;
                long dSq = DistSqXZ(mfPos, ownerPos);
                return dSq <= (long)outR * (long)outR && dSq >= (long)inR * (long)inR;
            }
            if (shapeType == MagicFieldDef.MFShapeType.RectShape)
            {
                int halfLen = p1 > 1000 ? p1 : 25000;
                int halfWid = p2 > 1000 ? p2 : 15000;
                int bound = halfLen > halfWid ? halfLen : halfWid;
                maxRadD4 = bound;
                return DistSqXZ(mfPos, ownerPos) <= (long)bound * (long)bound;
            }
            return false;
        }

        public static bool TryComputeSkillshotDodge(BattleActor owner, int tier, out LogicVector3 dodgeDest, out bool isLethalThreat)
        {
            dodgeDest = LogicVector3.zero;
            isLethalThreat = false;

            if (!IsActorAliveValid(owner) || owner.Team == null || owner.OwnerBattle == null)
            {
                return false;
            }

            EnsureBattleFresh(owner.OwnerBattle);
            int nowMs = owner.OwnerBattle.AccuTime;
            int slotIdx = GetDodgeSlotIndex(owner.ActorId);
            if (_dodgeSlots[slotIdx].LastDodgeMs > 0 && nowMs >= _dodgeSlots[slotIdx].LastDodgeMs &&
                (nowMs - _dodgeSlots[slotIdx].LastDodgeMs < DODGE_THROTTLE_MS))
            {
                return false;
            }

            int reactionMs = GetReactionDelayMs(tier);
            long reactionD4 = (long)reactionMs * 10L;
            LogicVector3 ownerPos = GetActorPos(owner);
            LogicVector3 springPos = owner.actorInfo.m_SpawnPos;
            bool lowHp = GetHpPctD4(owner) <= 3500;
            // Always classify lethal cores. Defer shield search and escape geometry for grazing hits.
            bool coreOnly = !lowHp && ((owner.OwnerBattle.FrameCount + owner.ActorId) & 1) == 0;

            bool flipNormal = _dodgeSlots[slotIdx].FlipNormal;
            if (_dodgeSlots[slotIdx].LastDodgeMs > 0 && nowMs >= _dodgeSlots[slotIdx].LastDodgeMs)
            {
                int sinceLast = nowMs - _dodgeSlots[slotIdx].LastDodgeMs;
                if (sinceLast <= 1200 && DistSqXZ(ownerPos, _dodgeSlots[slotIdx].LastDodgePos) <= 2500L * 2500L)
                {
                    flipNormal = !flipNormal;
                }
                else if (sinceLast > 1200 || DistSqXZ(ownerPos, _dodgeSlots[slotIdx].LastDodgePos) >= 5000L * 5000L)
                {
                    flipNormal = false;
                }
            }

            bool foundThreat = false;
            Snapshot(owner.OwnerBattle);
            for (int f = 0; f < Threats.Count && !foundThreat; ++f)
            {
                Threat threat = Threats[f];
                SkillNode node = threat.Node;
                BattleActor caster = threat.Caster;
                if (node.bIsEnd || threat.Flow.state != SkillFlowState.Running || caster.Team == null ||
                    caster.Team.m_TeamType == owner.Team.m_TeamType) continue;
                bool casterVisible = owner.Team == owner.OwnerBattle.BlueTeam ? threat.BlueVisible : threat.RedVisible;
                CreateFlyArrow cfa = node as CreateFlyArrow;
                if (cfa != null)
                {
                    if (cfa.mNowTime < reactionD4) continue;
                    if (cfa.bNotAttackHero) continue;
                    if (!casterVisible && !IsPointVisibleToTeam(owner.Team, cfa.mPos)) continue;

                    int rad = cfa.mRadius > 1000 ? cfa.mRadius : (cfa.mDetectRadius > 1000 ? cfa.mDetectRadius : 8000);
                    int rayLen = 150000;
                    bool canHide = !cfa.bPenetrate && !cfa.bNotAttackDogface;
                    bool core;
                    if (EvaluateLinearSkillshot(owner, ownerPos, springPos, cfa.mPos, cfa.mFace, rayLen, rad, canHide, flipNormal, out dodgeDest, out core, coreOnly))
                    {
                        isLethalThreat = core || lowHp;
                        foundThreat = true;
                        break;
                    }
                    continue;
                }

                FlyBackArrow fba = node as FlyBackArrow;
                if (fba != null)
                {
                    if (!casterVisible && !IsPointVisibleToTeam(owner.Team, fba._Pos)) continue;

                    int rad = fba.mDetectRadius > 1000 ? fba.mDetectRadius : 8000;
                    int rayLen = fba.mMaxDist > 10000 ? fba.mMaxDist : 150000;
                    bool canHide = !fba.mbPenetrate;
                    bool core;
                    if (EvaluateLinearSkillshot(owner, ownerPos, springPos, fba._Pos, fba._Face, rayLen, rad, canHide, flipNormal, out dodgeDest, out core, coreOnly))
                    {
                        isLethalThreat = core || lowHp;
                        foundThreat = true;
                        break;
                    }
                    continue;
                }

                CreateHelixArrow cha = node as CreateHelixArrow;
                if (cha != null)
                {
                    if ((long)cha.mNowTime < reactionD4) continue;
                    if (cha.bNotAttackHero) continue;
                    if (!casterVisible && !IsPointVisibleToTeam(owner.Team, cha.mNowPos)) continue;

                    int rad = cha.mDetectRadius > 1000 ? cha.mDetectRadius : 10000;
                    bool core;
                    if (EvaluateCircularThreat(owner, ownerPos, springPos, cha.mNowPos, rad + 3000, out dodgeDest, out core, coreOnly))
                    {
                        isLethalThreat = core || lowHp;
                        foundThreat = true;
                        break;
                    }
                    continue;
                }

                RangeHitInterval rhi = node as RangeHitInterval;
                if (rhi != null)
                {
                    if ((long)rhi.timePassed < reactionD4) continue;
                    if (!casterVisible && !IsPointVisibleToTeam(owner.Team, rhi.hitPos)) continue;

                    int rad = rhi.phaseHit.iRange > 1000 ? rhi.phaseHit.iRange : 25000;
                    bool core;
                    if (EvaluateCircularThreat(owner, ownerPos, springPos, rhi.hitPos, rad, out dodgeDest, out core, coreOnly))
                    {
                        isLethalThreat = core || lowHp;
                        foundThreat = true;
                        break;
                    }
                    continue;
                }
            }

            // Scan enemy MagicFieldActor (ActorType == 9) with fair vision check
            if (!foundThreat)
            {
                BattleTeam enemyTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
                if (enemyTeam != null && enemyTeam.Members != null)
                {
                    List<BattleActor> actors = Alive(enemyTeam, 9);
                    int actorCount = actors.Count;
                    for (int i = 0; i < actorCount && !foundThreat; i++)
                    {
                        BattleActor a = actors[i];
                        if (a == null || a.ActorType != 9 || !IsActorAliveValid(a)) continue;

                        MagicFieldActor mfa = a as MagicFieldActor;
                        if (mfa == null || mfa.bMFIsFinished || mfa.behavior == null) continue;

                        if (!IsEnemyFairlyVisibleToTeam(owner.Team, mfa)) continue;
                        LogicVector3 mfaPos = GetActorPos(mfa);

                        Buff buff = mfa.behavior.GetBuff(mfa.mBuffID);
                        if (buff == null || buff.lstEffects == null) continue;

                        int effCount = buff.lstEffects.Count;
                        for (int e = 0; e < effCount; e++)
                        {
                            MagicFieldBuffEffect mfbe = buff.lstEffects[e] as MagicFieldBuffEffect;
                            if (mfbe == null || mfbe.effectDesc == null) continue;

                            int maxRad;
                            if (IsInMagicFieldDesc(mfbe.effectDesc, mfaPos, ownerPos, out maxRad))
                            {
                                bool core;
                                if (EvaluateCircularThreat(owner, ownerPos, springPos, mfaPos, maxRad, out dodgeDest, out core, coreOnly))
                                {
                                    isLethalThreat = core || lowHp;
                                    foundThreat = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            if (!foundThreat)
            {
                return false;
            }

            // Do not interrupt own active channeling skill for non-lethal threats
            if (!isLethalThreat && WemobaAiSkillAndSummoner.IsTargetChanneling(owner))
            {
                return false;
            }

            _dodgeSlots[slotIdx].LastDodgeMs = nowMs;
            _dodgeSlots[slotIdx].LastDodgePos = ownerPos;
            _dodgeSlots[slotIdx].FlipNormal = flipNormal;
            return true;
        }

        private static int EstimateCasterBurstDamage(BattleActor caster)
        {
            if (caster == null || caster.actorInfo == null || caster.actorInfo.attrib == null) return 300;
            int ad = caster.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ATK);
            int ap = caster.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC);
            int baseDmg = ad > ap ? ad : ap;
            int est = (baseDmg * 15) / 10 + 120;
            return est > 150 ? est : 150;
        }

        public static bool IsImminentLethalHit(BattleActor owner, int windowMs, out int estDamage)
        {
            estDamage = 0;
            if (!IsActorAliveValid(owner) || owner.Team == null || owner.OwnerBattle == null)
            {
                return false;
            }
            if (owner.actorInfo.attrib == null) return false;
            if (windowMs <= 0) windowMs = 150;

            int curHp = owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
            int maxHp = owner.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
            if (curHp <= 0 || maxHp <= 0) return false;

            long windowD4 = (long)windowMs * 10L;
            int ownerRadius = GetActorRadiusD4(owner);
            LogicVector3 ownerPos = GetActorPos(owner);

            Snapshot(owner.OwnerBattle);
            for (int f = 0; f < Threats.Count; ++f)
            {
                Threat threat = Threats[f];
                SkillNode node = threat.Node;
                BattleActor caster = threat.Caster;
                if (node.bIsEnd || threat.Flow.state != SkillFlowState.Running || caster.Team == null ||
                    caster.Team.m_TeamType == owner.Team.m_TeamType) continue;
                bool casterVisible = owner.Team == owner.OwnerBattle.BlueTeam ? threat.BlueVisible : threat.RedVisible;
                CreateFlyArrow cfa = node as CreateFlyArrow;
                if (cfa != null && !cfa.bNotAttackHero)
                {
                    if (!casterVisible && !IsPointVisibleToTeam(owner.Team, cfa.mPos)) continue;
                    int speed = cfa.mArrowSpeed > 1000 ? cfa.mArrowSpeed : 100000;
                    long maxTravelD4 = ((long)speed * windowD4) / 10000L;
                    int rad = (cfa.mRadius > 1000 ? cfa.mRadius : 8000) + ownerRadius;
                    long reach = maxTravelD4 + (long)rad;
                    if (DistSqXZ(cfa.mPos, ownerPos) <= reach * reach)
                    {
                        int dmg = EstimateCasterBurstDamage(caster);
                        if (dmg >= curHp || curHp * 5 <= maxHp)
                        {
                            estDamage = dmg;
                            return true;
                        }
                    }
                    continue;
                }
            }

            // Check imminent enemy tower lethal hit
            BattleTeam enemyTeam = owner.OwnerBattle.GetOppositeTeam(owner.Team);
            if (enemyTeam != null && enemyTeam.Members != null)
            {
                List<BattleActor> enemies = Alive(enemyTeam, 5);
                int count = enemies.Count;
                for (int i = 0; i < count; i++)
                {
                    BattleActor tower = enemies[i];
                    if (tower == null || tower.ActorType != 5 || !IsActorAliveValid(tower)) continue;
                    long towerRangeSq = 120000L * 120000L;
                    if (DistSqXZ(GetActorPos(tower), ownerPos) <= towerRangeSq)
                    {
                        int towerDmg = (tower.actorInfo.attrib != null)
                            ? tower.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ATK)
                            : 350;
                        if (towerDmg < 250) towerDmg = 250;
                        if (towerDmg >= curHp)
                        {
                            estDamage = towerDmg;
                            return true;
                        }
                    }
                }
            }

            return false;
        }
    }
}
