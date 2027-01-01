using System;
using System.Collections.Generic;
using System.Reflection;
using MAMI;
using MAMI_Logic;
using Moba;
using Moba.MeshMap;
using Moba.ResPool;
using MobaResDBMeta;

namespace WemobaLan
{
    /// <summary>
    /// Deterministic 5v5 3-lane super-creep (reinforced siege cannon) system for both offline single-player
    /// and 10-peer online lockstep matches (maps 1901, 1902, 1913, 1914; strictly excludes 1v1, 3v3, 1908 DLD, PVE, Arena).
    ///
    /// Rules & Guarantees:
    ///   - Zero RNG consumption, zero floating-point arithmetic in gameplay logic, zero render/camera dependency.
    ///   - Priority 1: Matches true barracks buildings (BattleObjType.EN_ACT_TYPE_BUILDING / ActorType == 4 / IsDogfaceCamp).
    ///   - Priority 2: On maps without barracks (1901/1902/1913/1914), resolves each camp's 3 innermost high-ground
    ///     defense towers directly from Crystal stKillBeforeList.SeqList -> MapMonsterCfg D4 client coordinates
    ///     (avoiding spawnerallfire ks=31 outer-tower iResId=2706 misconfiguration), with live crystal-distance fallback.
    ///   - Unlocks reinforced super creeps (2516/2519 on 1901/1902/1914; 2713/2716 on 1913) on the enemy's corresponding
    ///     world lane (1=Top: Blue path 6 / Red path 3; 2=Mid: Blue path 5 / Red path 2; 3=Bot: Blue path 1 / Red path 4).
    ///   - Spawns 1 reinforced super creep per wave per unlocked lane, or 2 mega super creeps per wave when all 3 enemy
    ///     high-ground lanes are broken, applying pure integer SetAttrBase scaling.
    ///   - Triggers official local HUD banner ("我方/敌方 上/中/下路士兵已强化") and voice notice via cached non-generic
    ///     reflection on MobaGameHeroInfo.AddSuperSoliderTip inside VisualOnlyScope (0 MethodSpec tokens).
    /// </summary>
    internal static class WemobaSuperCreepSystem
    {
        // World lane indices (1-based):
        //   1 = World Top (High Z: Blue SeekPath 6, Red SeekPath 3)
        //   2 = World Mid (Mid  Z: Blue SeekPath 5, Red SeekPath 2)
        //   3 = World Bot (Low  Z: Blue SeekPath 1, Red SeekPath 4)
        private const int LANE_TOP = 1;
        private const int LANE_MID = 2;
        private const int LANE_BOT = 3;

        // Map-matched super creep (siege cannon) CreatureDescNew IDs:
        //   1901 / 1902 / 1914 -> Blue 2516 (n_zhenyingpaobing_pre), Red 2519 (n_zhenyingpaobing_r_pre)
        //   1913 (Unlimited)   -> Blue 2713 (n_zhenyingpaobing_pre), Red 2716 (n_zhenyingpaobing_r_pre)
        private const int SUPER_RES_BLUE_STD = 2516;
        private const int SUPER_RES_RED_STD = 2519;
        private const int SUPER_RES_BLUE_UNLIMIT = 2713;
        private const int SUPER_RES_RED_UNLIMIT = 2716;

        // 3.5m D4 radius tolerance for matching runtime tower LogicTransform position to GroupSpawnDesc coordinates
        // (actual conversion delta is <= 5 D4 units; nearest mid-tier tower is > 350,000 D4 units away).
        private const long HIGH_GROUND_POS_MATCH_RADIUS_D4 = 35000L;
        private const long HIGH_GROUND_POS_MATCH_DIST_SQ = HIGH_GROUND_POS_MATCH_RADIUS_D4 * HIGH_GROUND_POS_MATCH_RADIUS_D4;

        // Minimum AccuTime gap (ms) between super-creep spawns on the same SeekPathID (normal wave interval = 30,000 ms)
        private const int WAVE_DEDUP_WINDOW_MS = 12000;

        private static Battle _boundBattle = null;
        private static int _activeMapId = 0;
        private static bool _targetsScanned = false;
        private static bool _mapHasBarracksBuilding = false;

        // Per-camp unlocked super-creep flags indexed by worldLane (1..3):
        //   _blueReinforcedLane[lane] == true means Red lost its high-ground on `lane`, so BLUE spawns super creeps on `lane`.
        //   _redReinforcedLane[lane]  == true means Blue lost its high-ground on `lane`, so RED spawns super creeps on `lane`.
        private static readonly bool[] _blueReinforcedLane = new bool[4];
        private static readonly bool[] _redReinforcedLane = new bool[4];
        private static int _blueReinforcedCount = 0;
        private static int _redReinforcedCount = 0;

        // Resolved high-ground tower client D4 coordinates indexed by worldLane (1=Top, 2=Mid, 3=Bot)
        private static readonly bool[] _blueHgValid = new bool[4];
        private static readonly int[] _blueHgX = new int[4];
        private static readonly int[] _blueHgZ = new int[4];
        private static int _blueCrystalZ = 0;
        private static bool _blueCrystalValid = false;

        private static readonly bool[] _redHgValid = new bool[4];
        private static readonly int[] _redHgX = new int[4];
        private static readonly int[] _redHgZ = new int[4];
        private static int _redCrystalZ = 0;
        private static bool _redCrystalValid = false;

        // Per-SeekPathID (1..6) last super-creep wave AccuTime (ms)
        private static readonly int[] _lastSuperWaveAccuMs = new int[8];

        // Pre-allocated scratch buffers (zero GC during battle)
        private static readonly MapMonsterCfg _reusableSpawnCfg = new MapMonsterCfg();
        private static readonly int[] _scratchCandX = new int[24];
        private static readonly int[] _scratchCandZ = new int[24];
        private static readonly long[] _scratchCandDistSq = new long[24];

        // Cached non-generic reflection handle for MobaGameHeroInfo.AddSuperSoliderTip(int, int)
        private static bool _tipMethodProbed = false;
        private static MethodInfo _addSuperSoliderTipMethod = null;
        private static readonly Type[] _twoIntParamTypes = new Type[] { typeof(int), typeof(int) };
        private static readonly object[] _tipInvokeArgs = new object[2];

        private struct Wave
        {
            internal PVCSpawnMgr Manager;
            internal int Path, Camp, Res, X, Y, Z, Direction, Step, Radius, Remaining, LastFrame;
            internal int Hp, Attack, Armor, MagicDef;
        }

        private struct VisualEntry
        {
            internal BattleActor Actor;
            internal int Id;
        }

        private static readonly List<Wave> Pending = new List<Wave>(6);
        private static readonly List<VisualEntry> Visuals = new List<VisualEntry>(12);
        private static readonly LogicVector3[] Reserved = new LogicVector3[2];
        private static WemobaAuthNavEngine _spawnNav;
        private static readonly int[] SpawnColumns = new int[] { 1, -1, 0, -2, 2, -3, 3 };
        private static readonly Callback<ResPoolNodeMgr, ResCollector> CollectCannons = CollectClassicCannons;
        private static readonly Callback<ResPoolNodeMgr> PoolCannons = PoolClassicCannons;

        // Match Messenger's typed event contract without invoking generic AddListener/RemoveListener.
        private static void BindOnce(string key, Delegate handler, bool add)
        {
            Delegate chain;
            Messenger.eventTable.TryGetValue(key, out chain);
            if (chain != null) chain = Delegate.Remove(chain, handler);
            if (add)
            {
                Messenger.OnListenerAdding(key, handler);
                chain = Delegate.Combine(chain, handler);
            }
            if (chain == null) Messenger.eventTable.Remove(key);
            else Messenger.eventTable[key] = chain;
        }

        internal static void PrepareClassicPool(GroupSpawnDesc desc, string mapName)
        {
            bool classic = desc != null && WemobaGraphicsQuality.NormalizeMapName(mapName) == "moba2";
            BindOnce("OnCollectRole", CollectCannons, classic);
            BindOnce("OnPreLoadRole", PoolCannons, false);
        }

        private static void CollectClassicCannons(ResPoolNodeMgr mgr, ResCollector collector)
        {
            BindOnce("OnCollectRole", CollectCannons, false);
            mgr.CollectDogface(SUPER_RES_BLUE_STD, collector);
            mgr.CollectDogface(SUPER_RES_RED_STD, collector);
            BindOnce("OnPreLoadRole", PoolCannons, true);
        }

        private static void PoolClassicCannons(ResPoolNodeMgr mgr)
        {
            BindOnce("OnPreLoadRole", PoolCannons, false);
            mgr.PreLoadActor(SUPER_RES_BLUE_STD);
            mgr.PreLoadActor(SUPER_RES_RED_STD);
        }

        internal static void CancelClassicPool()
        {
            BindOnce("OnCollectRole", CollectCannons, false);
            BindOnce("OnPreLoadRole", PoolCannons, false);
        }

        internal static void Reset()
        {
            CancelClassicPool();
            ResetWaves();
        }

        internal static void ResetWaves()
        {
            _boundBattle = null;
            ResetStateInternal();
        }

        private static void ResetStateInternal()
        {
            _activeMapId = 0;
            _spawnNav = null;
            Pending.Clear();
            Visuals.Clear();
            _targetsScanned = false;
            _mapHasBarracksBuilding = false;
            _blueReinforcedCount = 0;
            _redReinforcedCount = 0;
            _blueCrystalZ = 0;
            _blueCrystalValid = false;
            _redCrystalZ = 0;
            _redCrystalValid = false;

            for (int i = 0; i < 4; i++)
            {
                _blueReinforcedLane[i] = false;
                _redReinforcedLane[i] = false;
                _blueHgValid[i] = false;
                _blueHgX[i] = 0;
                _blueHgZ[i] = 0;
                _redHgValid[i] = false;
                _redHgX[i] = 0;
                _redHgZ[i] = 0;
            }
            for (int i = 0; i < 8; i++)
            {
                _lastSuperWaveAccuMs[i] = -100000;
            }
        }

        internal static void OnBuildingOrTowerDead(Battle battle, BattleActor deadActor)
        {
            if (battle == null || deadActor == null)
            {
                return;
            }
            if (!EnsureBoundAndSupported5v5(battle))
            {
                return;
            }

            int actorType = deadActor.ActorType;
            int roleId = deadActor.roleID;
            bool isBarracks = (actorType == 4) || (roleId > 0 && ActorDataBase.IsDogfaceCamp(roleId));
            bool isTower = (actorType == 5);
            if (!isBarracks && !isTower)
            {
                return;
            }

            int deadCampId = ResolveActorCampId(deadActor);
            if (deadCampId != 1 && deadCampId != 2)
            {
                return;
            }

            if (!_targetsScanned)
            {
                ScanHighGroundTargets(battle);
            }

            int posX;
            int posZ;
            if (!TryGetActorLogicPosD4(deadActor, out posX, out posZ))
            {
                return;
            }

            int worldLane = 0;
            if (isBarracks)
            {
                worldLane = ClassifyBarracksWorldLane(deadCampId, posX, posZ);
            }
            else if (!_mapHasBarracksBuilding && isTower)
            {
                worldLane = MatchHighGroundTowerWorldLane(deadCampId, posX, posZ);
            }

            if (worldLane < LANE_TOP || worldLane > LANE_BOT)
            {
                return;
            }

            int reinforcedCampId = (deadCampId == 1) ? 2 : 1;
            if (!UnlockReinforcedLane(reinforcedCampId, worldLane))
            {
                return;
            }

            TriggerLocalSuperSoldierBannerVisualOnly(reinforcedCampId, worldLane);
        }

        internal static void OnAfterSpawnCreepGroup(
            PVCSpawnMgr mgr,
            Battle battle,
            PVCSpawnMgr.SpawnGroupInfo groupInfo,
            GroupSpawnOne groupSpawnOne,
            int groupIndex)
        {
            if (mgr == null || battle == null || groupInfo == null || groupSpawnOne == null)
            {
                return;
            }
            if (!EnsureBoundAndSupported5v5(battle))
            {
                return;
            }

            int seekPathId = groupSpawnOne.iSeekPathID;
            int campId;
            int worldLane;
            if (!TryMapSeekPathToCampAndWorldLane(seekPathId, out campId, out worldLane))
            {
                return;
            }

            bool unlocked = (campId == 1) ? _blueReinforcedLane[worldLane] : _redReinforcedLane[worldLane];
            if (!unlocked)
            {
                return;
            }

            // Strictly match periodic 30s regular lane creep waves (exclude 120s cannon groups, initial buildings, and jungle)
            if (groupInfo.refreshType != 1 || groupInfo.refreshInterval <= 0 || groupInfo.refreshInterval > 45000)
            {
                return;
            }
            if (groupSpawnOne.iMonsterNum <= 0 ||
                groupSpawnOne.astMonsterList == null ||
                groupSpawnOne.astMonsterList.Length == 0)
            {
                return;
            }

            MapMonsterCfg firstCfg = groupSpawnOne.astMonsterList[0];
            if (firstCfg == null || firstCfg.iResId <= 0)
            {
                return;
            }

            int firstResId = firstCfg.iResId;
            if (firstResId == SUPER_RES_BLUE_STD ||
                firstResId == SUPER_RES_RED_STD ||
                firstResId == SUPER_RES_BLUE_UNLIMIT ||
                firstResId == SUPER_RES_RED_UNLIMIT)
            {
                return;
            }
            if (ActorDataBase.GetMonsterType(firstResId) != BattleObjType.EN_ACT_TYPE_DOGFACE)
            {
                return;
            }
            if (ActorDataBase.GetRoleCampId(firstResId) != campId)
            {
                return;
            }

            int accuMs = battle.AccuTime;
            int prevAccuMs = _lastSuperWaveAccuMs[seekPathId];
            if (prevAccuMs >= 0 && accuMs >= prevAccuMs && (accuMs - prevAccuMs) < WAVE_DEDUP_WINDOW_MS)
            {
                return;
            }

            if (!_targetsScanned)
            {
                ScanHighGroundTargets(battle);
            }

            bool useUnlimitedFamily = (_activeMapId == 1913) || (firstResId >= 2711 && firstResId <= 2716);
            int superResId;
            if (campId == 1)
            {
                superResId = useUnlimitedFamily ? SUPER_RES_BLUE_UNLIMIT : SUPER_RES_BLUE_STD;
            }
            else
            {
                superResId = useUnlimitedFamily ? SUPER_RES_RED_UNLIMIT : SUPER_RES_RED_STD;
            }

            int unlockedCount = (campId == 1) ? _blueReinforcedCount : _redReinforcedCount;
            bool allThreeUnlocked = (unlockedCount >= 3);
            int spawnCount = allThreeUnlocked ? 2 : 1;

            int radius = Math.Max(8000, ActorDataBase.GetBodyRadius(superResId));
            Wave wave = new Wave {
                Manager = mgr, Path = seekPathId, Camp = campId, Res = superResId, Remaining = spawnCount,
                X = firstCfg.X, Y = firstCfg.Y, Z = firstCfg.Z, Direction = firstCfg.iDirection, Radius = radius,
                Step = radius + Math.Max(radius, ActorDataBase.GetBodyRadius(firstResId)) + 1000
            };
            ComputeDeterministicSuperStats(accuMs, allThreeUnlocked, out wave.Hp, out wave.Attack,
                out wave.Armor, out wave.MagicDef);
            // Deduplicate only after the entire wave is either placed or owned by the retry queue.
            if (!SpawnWave(battle, ref wave)) Pending.Add(wave);
            _lastSuperWaveAccuMs[seekPathId] = accuMs;
        }

        internal static void ClearPendingWaves()
        {
            Pending.Clear();
        }

        internal static void RetryWaves(Battle battle)
        {
            if (battle == null || battle != _boundBattle) return;
            for (int i = 0; i < Pending.Count; ++i)
            {
                Wave wave = Pending[i];
                if (wave.LastFrame == battle.FrameCount) continue;
                if (SpawnWave(battle, ref wave)) Pending.RemoveAt(i--);
                else Pending[i] = wave;
            }
        }

        private static bool SpawnWave(Battle battle, ref Wave wave)
        {
            wave.LastFrame = battle.FrameCount;
            BattleTeam team = wave.Camp == 1 ? battle.BlueTeam : battle.RedTeam;
            if (team == null || team.Members == null || battle.m_AIMapPathSystem == null ||
                battle.m_AIMapPathSystem.m_MobaPathList == null) return false;
            List<LogicVector3> path = battle.m_AIMapPathSystem.GetMobaSeekPath(wave.Path);
            if (path == null || path.Count == 0) return false;
            MapSpec spec = battle.mMeshMap.GetMapSpec();
            int x = wave.X + spec.LeftDownPointX, z = wave.Y + spec.LeftDownPointZ;
            if (_spawnNav == null)
                _spawnNav = new WemobaAuthNavEngine(WemobaAuthNavData.Load(_activeMapId.ToString()));

            // First seven rows use the initial tangent. Expand along actual segments, bounded
            // to the spawn end of the lane so congestion cannot teleport a cannon to the front.
            int count = 0, travelled = 0, step = wave.Step;
            int ox = x, oz = z;
            for (int i = 0; i < path.Count && count < wave.Remaining && travelled < 14 * step; ++i)
            {
                int dx = path[i].x - ox, dz = path[i].z - oz;
                int length = WemobaSmartAiV2.IntSqrt64((long)dx * dx + (long)dz * dz);
                if (length < step && travelled == 0) continue;
                if (length == 0) continue;
                int ux = (int)((long)dx * step / length), uz = (int)((long)dz * step / length);
                int start = travelled == 0 ? 0 : step;
                int end = Math.Min(14 * step - travelled, travelled == 0 ? Math.Max(length, 6 * step) : length);
                for (int d = start; d <= end && count < wave.Remaining; d += step)
                {
                    int cx = ox + (int)((long)dx * d / length), cz = oz + (int)((long)dz * d / length);
                    for (int j = 0; j < SpawnColumns.Length && count < wave.Remaining; ++j)
                    {
                        int side = SpawnColumns[j];
                        int px = cx - side * uz, pz = cz + side * ux;
                        long a = (long)px - x, b = (long)pz - z;
                        long gap = step - 100;
                        if (a*a + b*b < gap*gap) continue;
                        if (count != 0)
                        {
                            a = (long)px - Reserved[0].x;
                            b = (long)pz - Reserved[0].z;
                            if (a*a + b*b < gap*gap) continue;
                        }
                        if (FreeCannonSlot(battle, px, pz, wave.Radius))
                            Reserved[count++] = new LogicVector3(px, 0, pz);
                    }
                }
                travelled += length;
                ox = path[i].x;
                oz = path[i].z;
            }
            if (count != wave.Remaining) return false;
            for (int i = 0; i < count; ++i)
            {
                _reusableSpawnCfg.iResId = wave.Res;
                _reusableSpawnCfg.X = Reserved[i].x - spec.LeftDownPointX;
                _reusableSpawnCfg.Y = Reserved[i].z - spec.LeftDownPointZ;
                _reusableSpawnCfg.Z = wave.Z;
                _reusableSpawnCfg.iDirection = wave.Direction;
                _reusableSpawnCfg.iCampId = wave.Camp;
                _reusableSpawnCfg.iKillSeq = 0;
                int before = team.Members.Count;
                wave.Manager.CreateBattleActor(_reusableSpawnCfg, -1, wave.Path);
                if (team.Members.Count <= before) return false;
                BattleActor spawned = team.Members[before];
                ApplyDeterministicSuperStats(spawned, wave.Res, wave.Hp, wave.Attack, wave.Armor, wave.MagicDef);
                --wave.Remaining;
            }
            return true;
        }

        private static bool FreeCannonSlot(Battle battle, int x, int z, int radius)
        {
            int poly, dx, dz;
            if (!_spawnNav.ContainsPointD4(x, z, out poly) ||
                _spawnNav.NearWallD4(x, z, x, z, radius, out dx, out dz)) return false;
            return ClearOfActors(battle.BlueTeam, x, z, radius) && ClearOfActors(battle.RedTeam, x, z, radius);
        }

        private static bool ClearOfActors(BattleTeam team, int x, int z, int radius)
        {
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor other = team.Members[i];
                if (other == null || other.actorInfo == null || other.actorInfo.Transform == null || other.actorInfo.IsDead()) continue;
                LogicVector3 p = other.actorInfo.Transform.position;
                long u = (long)p.x - x, v = (long)p.z - z;
                long clearance = radius + (long)other.radius + 100;
                if (u * u + v * v < clearance * clearance) return false;
            }
            return true;
        }

        private static readonly FieldInfo ColorTracks = typeof(MtlEffEntry).GetField("changeColorTrack",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo BodyMaterials = typeof(MtlEffEntry).GetField("coreBodyMtl",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo BodyRenderers = typeof(MtlEffEntry).GetField("coreBodyRender",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        internal static void FlushCannonVisuals()
        {
            if (Visuals.Count == 0) return;
            for (int i = 0; i < Visuals.Count; ++i)
            {
                VisualEntry item = Visuals[i];
                BattleActor actor = item.Actor;
                if (actor.ActorId != item.Id || actor.OwnerBattle != _boundBattle ||
                    !WemobaAiVisionAndDodge.IsActorAliveValid(actor)) continue;
                ResetCannonVisual(actor.actorInfo);
                RefreshHeadBloodVisualOnly(actor.actorInfo);
            }
            Visuals.Clear();
        }

        private static void ResetCannonVisual(ActorInfo info)
        {
            WemobaLanDetRandom.BeginVisualOnlyScope();
            try
            {
                MtlEffEntry effect = info.mtlEff;
                if (effect == null) return;
                // Awake caches per-renderer instances. Never touch shared prefab materials.
                System.Collections.IList tracks = (System.Collections.IList)ColorTracks.GetValue(effect);
                List<UnityEngine.Material> materials = (List<UnityEngine.Material>)BodyMaterials.GetValue(effect);
                List<UnityEngine.Renderer> renderers = (List<UnityEngine.Renderer>)BodyRenderers.GetValue(effect);
                if (tracks == null || materials == null || renderers == null) return;
                // OnReset dereferences every cached shader, even after the first dirty one.
                for (int i = 0; i < materials.Count; ++i)
                    if (materials[i] == null || materials[i].shader == null) return;
                bool dirty = tracks.Count != 0 || effect.hideFlag || effect.EffectPlayerAlpha != 1f;
                for (int i = 0; !dirty && i < renderers.Count; ++i)
                    dirty = renderers[i] != null && !renderers[i].enabled;
                for (int i = 0; !dirty && i < materials.Count; ++i)
                {
                    UnityEngine.Material m = materials[i];
                    dirty = (m.HasProperty("_Color") && m.GetColor("_Color") != UnityEngine.Color.white) ||
                        m.shader.name.IndexOf("-Transparent", StringComparison.Ordinal) >= 0;
                    string[] keys = m.shaderKeywords;
                    for (int j = 0; !dirty && keys != null && j < keys.Length; ++j)
                        dirty = keys[j].StartsWith("_RIM_", StringComparison.Ordinal);
                }
                if (!dirty) return;
                tracks.Clear();
                effect.hideFlag = false;
                effect.OnReset();
                // SetClear also walks uncached child materials without null checks.
                effect.EffectPlayerAlpha = 1f;
                for (int i = 0; i < materials.Count; ++i)
                {
                    UnityEngine.Material m = materials[i];
                    if (m == null || m.shader == null) continue;
                    m.DisableKeyword("_RIM_OFF");
                    m.DisableKeyword("_RIM_BLUE");
                    m.DisableKeyword("_RIM_GOLD");
                    m.DisableKeyword("_RIM_HARD");
                    m.DisableKeyword("_RIM_IMAGE");
                    if (m.HasProperty("_Color")) effect.ChangeColorShaderEnd(m);
                }
            }
            finally { WemobaLanDetRandom.EndVisualOnlyScope(); }
        }

        private static bool EnsureBoundAndSupported5v5(Battle battle)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return false;
            if (!object.ReferenceEquals(battle, _boundBattle))
            {
                ResetStateInternal();
                _boundBattle = battle;
                _activeMapId = ResolveSupported5v5ThreeLaneMapId(battle);
                if (_activeMapId != 0)
                {
                    ScanHighGroundTargets(battle);
                }
            }
            else if (_activeMapId == 0)
            {
                return false;
            }
            return _activeMapId != 0;
        }

        private static int ResolveSupported5v5ThreeLaneMapId(Battle battle)
        {
            if (battle == null)
            {
                return 0;
            }

            if (WemobaLanSession.IsOnlineGame)
            {
                int onlineMapId = (WemobaLanSession.CurrentMatchInit != null)
                    ? WemobaLanSession.CurrentMatchInit.MapId
                    : 0;
                if (onlineMapId <= 0)
                {
                    onlineMapId = ChapterDataCache.CurMainlandID;
                }
                if (onlineMapId <= 0)
                {
                    onlineMapId = BattleServerLogicCtrl.iMapID;
                }
                return IsThreeLane5v5MapId(onlineMapId) ? onlineMapId : 0;
            }

            // Offline mode guards: strictly exclude PVE, Challenge, AsyncArena, Guide, 1v1, 3v3, and 1908 Brawl (DLD)
            if (BattleUitls.IsPVEMode() ||
                BattleUitls.IsArenaMode() ||
                BattleUitls.Is1V1Mode() ||
                BattleUitls.Is3V3Mode() ||
                BattleUitls.IsRANDOMPVP() ||
                BattleUitls.IsLocalBrawl())
            {
                return 0;
            }
            if (battle.IsPveMobaMode() || battle.IsGuideMode() || battle.IsPVEHDMode())
            {
                return 0;
            }

            int mid = ChapterDataCache.CurMainlandID;
            if (mid <= 0)
            {
                mid = BattleServerLogicCtrl.iMapID;
            }
            if (mid <= 0 && battle.m_BattleTimer != null)
            {
                mid = battle.m_BattleTimer.mainlandID;
            }
            if (IsThreeLane5v5MapId(mid))
            {
                return mid;
            }
            if (WemobaSurrenderAndModeRules.IsAramMap(mid) || mid == 1 || mid == 3)
            {
                return 0;
            }

            if (BattleUitls.Is5v5Mode())
            {
                string stageName = battle.CreationParams.stageParams.stageName;
                if (!string.IsNullOrEmpty(stageName))
                {
                    if (stageName.StartsWith("moba2", StringComparison.OrdinalIgnoreCase))
                    {
                        return 1901;
                    }
                    if (stageName.StartsWith("moba3", StringComparison.OrdinalIgnoreCase))
                    {
                        return 1902;
                    }
                    if (stageName.StartsWith("moba5", StringComparison.OrdinalIgnoreCase))
                    {
                        return 1913;
                    }
                }
            }
            return 0;
        }

        private static bool IsThreeLane5v5MapId(int mapId)
        {
            return mapId == 1901 || mapId == 1902 || mapId == 1913 || mapId == 1914;
        }

        private static bool TryMapSeekPathToCampAndWorldLane(int seekPathId, out int campId, out int worldLane)
        {
            switch (seekPathId)
            {
                case 6:
                    campId = 1;
                    worldLane = LANE_TOP;
                    return true;
                case 5:
                    campId = 1;
                    worldLane = LANE_MID;
                    return true;
                case 1:
                    campId = 1;
                    worldLane = LANE_BOT;
                    return true;
                case 3:
                    campId = 2;
                    worldLane = LANE_TOP;
                    return true;
                case 2:
                    campId = 2;
                    worldLane = LANE_MID;
                    return true;
                case 4:
                    campId = 2;
                    worldLane = LANE_BOT;
                    return true;
                default:
                    campId = 0;
                    worldLane = 0;
                    return false;
            }
        }

        private static void ScanHighGroundTargets(Battle battle)
        {
            if (battle == null)
            {
                return;
            }

            bool blueOk = false;
            bool redOk = false;

            GroupSpawnDesc spawnDesc = battle.PVPSpawnDesc;
            if (spawnDesc != null && spawnDesc.astSpawnList != null && spawnDesc.iGroupCnt > 0 && battle.mMeshMap != null)
            {
                MapSpec spec = battle.mMeshMap.GetMapSpec();
                if (spec != null)
                {
                    int leftDownX = spec.LeftDownPointX;
                    int leftDownZ = spec.LeftDownPointZ;
                    ScanBarracksFlagFromSpawnDesc(spawnDesc);
                    blueOk = ScanCampHighGroundFromSpawnDesc(spawnDesc, 1, leftDownX, leftDownZ);
                    redOk = ScanCampHighGroundFromSpawnDesc(spawnDesc, 2, leftDownX, leftDownZ);
                }
            }

            if (!blueOk)
            {
                blueOk = ScanCampHighGroundFromLiveTeam(battle.BlueTeam, 1);
            }
            if (!redOk)
            {
                redOk = ScanCampHighGroundFromLiveTeam(battle.RedTeam, 2);
            }

            if (blueOk && redOk)
            {
                _targetsScanned = true;
            }
        }

        private static void ScanBarracksFlagFromSpawnDesc(GroupSpawnDesc spawnDesc)
        {
            int gMax = spawnDesc.iGroupCnt;
            if (gMax > spawnDesc.astSpawnList.Length)
            {
                gMax = spawnDesc.astSpawnList.Length;
            }
            for (int g = 0; g < gMax; g++)
            {
                GroupSpawnOne grp = spawnDesc.astSpawnList[g];
                if (grp == null || grp.astMonsterList == null || grp.iMonsterNum <= 0)
                {
                    continue;
                }
                int mMax = grp.iMonsterNum;
                if (mMax > grp.astMonsterList.Length)
                {
                    mMax = grp.astMonsterList.Length;
                }
                for (int m = 0; m < mMax; m++)
                {
                    MapMonsterCfg cfg = grp.astMonsterList[m];
                    if (cfg == null || cfg.iResId <= 0)
                    {
                        continue;
                    }
                    if (ActorDataBase.IsDogfaceCamp(cfg.iResId) ||
                        ActorDataBase.GetMonsterType(cfg.iResId) == BattleObjType.EN_ACT_TYPE_BUILDING)
                    {
                        _mapHasBarracksBuilding = true;
                        return;
                    }
                }
            }
        }

        private static bool ScanCampHighGroundFromSpawnDesc(GroupSpawnDesc spawnDesc, int campId, int leftDownX, int leftDownZ)
        {
            MapMonsterCfg crystalCfg = null;
            int gMax = spawnDesc.iGroupCnt;
            if (gMax > spawnDesc.astSpawnList.Length)
            {
                gMax = spawnDesc.astSpawnList.Length;
            }

            for (int g = 0; g < gMax && crystalCfg == null; g++)
            {
                GroupSpawnOne grp = spawnDesc.astSpawnList[g];
                if (grp == null || grp.astMonsterList == null || grp.iMonsterNum <= 0)
                {
                    continue;
                }
                int mMax = grp.iMonsterNum;
                if (mMax > grp.astMonsterList.Length)
                {
                    mMax = grp.astMonsterList.Length;
                }
                for (int m = 0; m < mMax; m++)
                {
                    MapMonsterCfg cfg = grp.astMonsterList[m];
                    if (cfg == null || cfg.iResId <= 0)
                    {
                        continue;
                    }
                    if (ActorDataBase.GetMonsterType(cfg.iResId) == BattleObjType.EN_ACT_TYPE_HOME)
                    {
                        int cId = (cfg.iCampId == 1 || cfg.iCampId == 2)
                            ? cfg.iCampId
                            : ActorDataBase.GetRoleCampId(cfg.iResId);
                        if (cId == campId)
                        {
                            crystalCfg = cfg;
                            break;
                        }
                    }
                }
            }

            if (crystalCfg == null)
            {
                return false;
            }

            int crystalClientX = crystalCfg.X + leftDownX;
            int crystalClientZ = crystalCfg.Y + leftDownZ;
            SetCrystalCoordZ(campId, crystalClientZ);

            int foundCount = 0;

            // Primary path: resolve exact prerequisite iKillSeq entries from Crystal.stKillBeforeList.SeqList
            if (crystalCfg.stKillBeforeList != null && crystalCfg.stKillBeforeList.SeqList != null)
            {
                int[] seqList = crystalCfg.stKillBeforeList.SeqList;
                for (int s = 0; s < seqList.Length && foundCount < _scratchCandX.Length; s++)
                {
                    int reqSeq = seqList[s];
                    if (reqSeq <= 0)
                    {
                        continue;
                    }
                    MapMonsterCfg towerCfg = FindTowerCfgByKillSeq(spawnDesc, gMax, campId, reqSeq);
                    if (towerCfg != null)
                    {
                        int tx = towerCfg.X + leftDownX;
                        int tz = towerCfg.Y + leftDownZ;
                        if (!ContainsCoordInScratch(foundCount, tx, tz))
                        {
                            _scratchCandX[foundCount] = tx;
                            _scratchCandZ[foundCount] = tz;
                            long dx = (long)tx - (long)crystalClientX;
                            long dz = (long)tz - (long)crystalClientZ;
                            _scratchCandDistSq[foundCount] = dx * dx + dz * dz;
                            foundCount++;
                        }
                    }
                }
            }

            // Secondary path (if stKillBeforeList did not yield 3 towers): collect all camp towers and pick 3 closest to Crystal
            if (foundCount < 3)
            {
                foundCount = 0;
                for (int g = 0; g < gMax; g++)
                {
                    GroupSpawnOne grp = spawnDesc.astSpawnList[g];
                    if (grp == null || grp.astMonsterList == null || grp.iMonsterNum <= 0)
                    {
                        continue;
                    }
                    int mMax = grp.iMonsterNum;
                    if (mMax > grp.astMonsterList.Length)
                    {
                        mMax = grp.astMonsterList.Length;
                    }
                    for (int m = 0; m < mMax && foundCount < _scratchCandX.Length; m++)
                    {
                        MapMonsterCfg cfg = grp.astMonsterList[m];
                        if (cfg == null || cfg.iResId <= 0)
                        {
                            continue;
                        }
                        if (ActorDataBase.GetMonsterType(cfg.iResId) != BattleObjType.EN_ACT_TYPE_TOWER)
                        {
                            continue;
                        }
                        int cId = (cfg.iCampId == 1 || cfg.iCampId == 2)
                            ? cfg.iCampId
                            : ActorDataBase.GetRoleCampId(cfg.iResId);
                        if (cId != campId)
                        {
                            continue;
                        }
                        int tx = cfg.X + leftDownX;
                        int tz = cfg.Y + leftDownZ;
                        if (!ContainsCoordInScratch(foundCount, tx, tz))
                        {
                            _scratchCandX[foundCount] = tx;
                            _scratchCandZ[foundCount] = tz;
                            long dx = (long)tx - (long)crystalClientX;
                            long dz = (long)tz - (long)crystalClientZ;
                            _scratchCandDistSq[foundCount] = dx * dx + dz * dz;
                            foundCount++;
                        }
                    }
                }
                if (foundCount < 3)
                {
                    return false;
                }
                SortScratchByDistSqAsc(foundCount);
                foundCount = 3;
            }
            else if (foundCount > 3)
            {
                SortScratchByDistSqAsc(foundCount);
                foundCount = 3;
            }

            // Sort the 3 high-ground towers by clientZ descending: [0]=World Top, [1]=World Mid, [2]=World Bot
            SortScratchFirstThreeByZDesc();
            CommitCampHighGroundCoords(campId);
            return true;
        }

        private static MapMonsterCfg FindTowerCfgByKillSeq(GroupSpawnDesc spawnDesc, int gMax, int campId, int killSeq)
        {
            for (int g = 0; g < gMax; g++)
            {
                GroupSpawnOne grp = spawnDesc.astSpawnList[g];
                if (grp == null || grp.astMonsterList == null || grp.iMonsterNum <= 0)
                {
                    continue;
                }
                int mMax = grp.iMonsterNum;
                if (mMax > grp.astMonsterList.Length)
                {
                    mMax = grp.astMonsterList.Length;
                }
                for (int m = 0; m < mMax; m++)
                {
                    MapMonsterCfg cfg = grp.astMonsterList[m];
                    if (cfg == null || cfg.iResId <= 0 || cfg.iKillSeq != killSeq)
                    {
                        continue;
                    }
                    BattleObjType objType = ActorDataBase.GetMonsterType(cfg.iResId);
                    if (objType != BattleObjType.EN_ACT_TYPE_TOWER && objType != BattleObjType.EN_ACT_TYPE_BUILDING)
                    {
                        continue;
                    }
                    int cId = (cfg.iCampId == 1 || cfg.iCampId == 2)
                        ? cfg.iCampId
                        : ActorDataBase.GetRoleCampId(cfg.iResId);
                    if (cId == campId)
                    {
                        return cfg;
                    }
                }
            }
            return null;
        }

        private static bool ScanCampHighGroundFromLiveTeam(BattleTeam team, int campId)
        {
            if (team == null || team.Members == null)
            {
                return false;
            }
            List<BattleActor> members = team.Members;
            int mCount = members.Count;

            bool foundCrystal = false;
            int crystalX = 0;
            int crystalZ = 0;

            for (int i = 0; i < mCount; i++)
            {
                BattleActor a = members[i];
                if (a == null)
                {
                    continue;
                }
                if (a.ActorType == 4 || (a.roleID > 0 && ActorDataBase.IsDogfaceCamp(a.roleID)))
                {
                    _mapHasBarracksBuilding = true;
                }
                if (a.ActorType == 6 && TryGetActorLogicPosD4(a, out crystalX, out crystalZ))
                {
                    foundCrystal = true;
                }
            }

            if (!foundCrystal)
            {
                return false;
            }

            SetCrystalCoordZ(campId, crystalZ);

            int towerCount = 0;
            for (int i = 0; i < mCount && towerCount < _scratchCandX.Length; i++)
            {
                BattleActor a = members[i];
                if (a == null || a.ActorType != 5)
                {
                    continue;
                }
                int tx;
                int tz;
                if (!TryGetActorLogicPosD4(a, out tx, out tz))
                {
                    continue;
                }
                if (!ContainsCoordInScratch(towerCount, tx, tz))
                {
                    _scratchCandX[towerCount] = tx;
                    _scratchCandZ[towerCount] = tz;
                    long dx = (long)tx - (long)crystalX;
                    long dz = (long)tz - (long)crystalZ;
                    _scratchCandDistSq[towerCount] = dx * dx + dz * dz;
                    towerCount++;
                }
            }

            if (towerCount < 3)
            {
                return false;
            }

            SortScratchByDistSqAsc(towerCount);
            SortScratchFirstThreeByZDesc();
            CommitCampHighGroundCoords(campId);
            return true;
        }

        private static bool ContainsCoordInScratch(int count, int x, int z)
        {
            for (int i = 0; i < count; i++)
            {
                int dx = _scratchCandX[i] - x;
                if (dx < 0) dx = -dx;
                int dz = _scratchCandZ[i] - z;
                if (dz < 0) dz = -dz;
                if (dx <= 500 && dz <= 500)
                {
                    return true;
                }
            }
            return false;
        }

        private static void SortScratchByDistSqAsc(int count)
        {
            for (int i = 1; i < count; i++)
            {
                int kx = _scratchCandX[i];
                int kz = _scratchCandZ[i];
                long kd = _scratchCandDistSq[i];
                int j = i - 1;
                while (j >= 0 && (_scratchCandDistSq[j] > kd || (_scratchCandDistSq[j] == kd && _scratchCandZ[j] < kz)))
                {
                    _scratchCandX[j + 1] = _scratchCandX[j];
                    _scratchCandZ[j + 1] = _scratchCandZ[j];
                    _scratchCandDistSq[j + 1] = _scratchCandDistSq[j];
                    j--;
                }
                _scratchCandX[j + 1] = kx;
                _scratchCandZ[j + 1] = kz;
                _scratchCandDistSq[j + 1] = kd;
            }
        }

        private static void SortScratchFirstThreeByZDesc()
        {
            for (int i = 1; i < 3; i++)
            {
                int kx = _scratchCandX[i];
                int kz = _scratchCandZ[i];
                long kd = _scratchCandDistSq[i];
                int j = i - 1;
                while (j >= 0 && (_scratchCandZ[j] < kz || (_scratchCandZ[j] == kz && _scratchCandX[j] > kx)))
                {
                    _scratchCandX[j + 1] = _scratchCandX[j];
                    _scratchCandZ[j + 1] = _scratchCandZ[j];
                    _scratchCandDistSq[j + 1] = _scratchCandDistSq[j];
                    j--;
                }
                _scratchCandX[j + 1] = kx;
                _scratchCandZ[j + 1] = kz;
                _scratchCandDistSq[j + 1] = kd;
            }
        }

        private static void SetCrystalCoordZ(int campId, int z)
        {
            if (campId == 1)
            {
                _blueCrystalZ = z;
                _blueCrystalValid = true;
            }
            else if (campId == 2)
            {
                _redCrystalZ = z;
                _redCrystalValid = true;
            }
        }

        private static void CommitCampHighGroundCoords(int campId)
        {
            if (campId == 1)
            {
                for (int lane = LANE_TOP; lane <= LANE_BOT; lane++)
                {
                    _blueHgX[lane] = _scratchCandX[lane - 1];
                    _blueHgZ[lane] = _scratchCandZ[lane - 1];
                    _blueHgValid[lane] = true;
                }
            }
            else if (campId == 2)
            {
                for (int lane = LANE_TOP; lane <= LANE_BOT; lane++)
                {
                    _redHgX[lane] = _scratchCandX[lane - 1];
                    _redHgZ[lane] = _scratchCandZ[lane - 1];
                    _redHgValid[lane] = true;
                }
            }
        }

        private static int MatchHighGroundTowerWorldLane(int deadCampId, int posX, int posZ)
        {
            bool[] validArr = (deadCampId == 1) ? _blueHgValid : _redHgValid;
            int[] hxArr = (deadCampId == 1) ? _blueHgX : _redHgX;
            int[] hzArr = (deadCampId == 1) ? _blueHgZ : _redHgZ;

            int bestLane = 0;
            long bestDistSq = HIGH_GROUND_POS_MATCH_DIST_SQ;

            for (int lane = LANE_TOP; lane <= LANE_BOT; lane++)
            {
                if (!validArr[lane])
                {
                    continue;
                }
                long dx = (long)posX - (long)hxArr[lane];
                long dz = (long)posZ - (long)hzArr[lane];
                long dSq = dx * dx + dz * dz;
                if (dSq <= bestDistSq)
                {
                    bestDistSq = dSq;
                    bestLane = lane;
                }
            }
            return bestLane;
        }

        private static int ClassifyBarracksWorldLane(int deadCampId, int posX, int posZ)
        {
            bool[] validArr = (deadCampId == 1) ? _blueHgValid : _redHgValid;
            int[] hxArr = (deadCampId == 1) ? _blueHgX : _redHgX;
            int[] hzArr = (deadCampId == 1) ? _blueHgZ : _redHgZ;

            if (validArr[LANE_TOP] && validArr[LANE_MID] && validArr[LANE_BOT])
            {
                int nearestLane = LANE_MID;
                long nearestDistSq = long.MaxValue;
                for (int lane = LANE_TOP; lane <= LANE_BOT; lane++)
                {
                    long dx = (long)posX - (long)hxArr[lane];
                    long dz = (long)posZ - (long)hzArr[lane];
                    long dSq = dx * dx + dz * dz;
                    if (dSq < nearestDistSq)
                    {
                        nearestDistSq = dSq;
                        nearestLane = lane;
                    }
                }
                return nearestLane;
            }

            bool hasCrystal = (deadCampId == 1) ? _blueCrystalValid : _redCrystalValid;
            if (hasCrystal)
            {
                int cz = (deadCampId == 1) ? _blueCrystalZ : _redCrystalZ;
                int relZ = posZ - cz;
                if (relZ > 90000)
                {
                    return LANE_TOP;
                }
                if (relZ < -90000)
                {
                    return LANE_BOT;
                }
                return LANE_MID;
            }

            return 0;
        }

        private static bool UnlockReinforcedLane(int reinforcedCampId, int worldLane)
        {
            if (worldLane < LANE_TOP || worldLane > LANE_BOT)
            {
                return false;
            }
            if (reinforcedCampId == 1)
            {
                if (_blueReinforcedLane[worldLane])
                {
                    return false;
                }
                _blueReinforcedLane[worldLane] = true;
                _blueReinforcedCount++;
                return true;
            }
            if (reinforcedCampId == 2)
            {
                if (_redReinforcedLane[worldLane])
                {
                    return false;
                }
                _redReinforcedLane[worldLane] = true;
                _redReinforcedCount++;
                return true;
            }
            return false;
        }

        private static void ComputeDeterministicSuperStats(
            int accuMs,
            bool allThreeUnlocked,
            out int maxHp,
            out int atk,
            out int armor,
            out int magicDef)
        {
            int elapsedMin = (accuMs > 0) ? (accuMs / 60000) : 0;
            if (elapsedMin > 20)
            {
                elapsedMin = 20;
            }

            if (allThreeUnlocked)
            {
                maxHp = 2800 + elapsedMin * 110;
                atk = 145 + elapsedMin * 8;
                armor = 80 + elapsedMin * 4;
                magicDef = 55 + elapsedMin * 3;
            }
            else
            {
                maxHp = 2200 + elapsedMin * 90;
                atk = 115 + elapsedMin * 6;
                armor = 60 + elapsedMin * 3;
                magicDef = 40 + elapsedMin * 2;
            }
        }

        // Both drivers advance Battle.FrameCount in AccumulateTime. Scale only new lives.
        private static int SpawnMaxHealth(BattleActor actor, int hp)
        {
            Battle battle = actor.OwnerBattle;
            if (WemobaLanSession.IsOfficialRankedMatch() || (!(battle is PVCMobaBattle) && !(battle is PVPMobaBattle)) ||
                battle.IsPveMobaMode() || battle.IsGuideMode() ||
                battle.IsPVEHDMode() || BattleUitls.IsPVEMode() || BattleUitls.IsArenaMode() ||
                (!WemobaLanSession.IsOnlineGame && GodxModesLocal.ChallengeActive())) return hp;
            const int start = 5 * 60 * 15;
            const int ramp = 15 * 60 * 15;
            int elapsed = Math.Min(battle.FrameCount - start, ramp);
            if (elapsed <= 0) return hp;
            return (int)Math.Min(int.MaxValue, hp + (long)hp * elapsed * 120 / (ramp * 100));
        }

        internal static void ScaleSpawnHealth(BattleActor actor)
        {
            if (actor.GetCaller() != null || actor.Team == null) return;
            if (actor.ActorType == 1)
            {
                if (!(actor is BattleDogface) || (actor.Team != actor.OwnerBattle.RedTeam &&
                    actor.Team != actor.OwnerBattle.BlueTeam)) return;
            }
            else if ((!(actor is BattleMonster) && !(actor is BattleBoss)) || actor.Team.m_TeamType != BattleTeamType.TeamType_White) return;

            ActorAttribute attr = actor.actorInfo.attrib;
            int limit = attr.GetAttrBase(AttrType.EN_ATTR_MAX_HP);
            int scaled = SpawnMaxHealth(actor, limit);
            if (limit <= 0 || scaled == limit) return;
            int hp = attr.GetAttrBase(AttrType.EN_ATTR_HP);
            attr.SetAttrBase(AttrType.EN_ATTR_MAX_HP, scaled);
            attr.SetAttrBase(AttrType.EN_ATTR_HP, (int)((long)hp * scaled / limit));
        }

        private static void ApplyDeterministicSuperStats(
            BattleActor actor,
            int expectedResId,
            int targetMaxHp,
            int targetAtk,
            int targetArmor,
            int targetMagicDef)
        {
            if (actor == null || actor.roleID != expectedResId || actor.actorInfo == null)
            {
                return;
            }
            ActorAttribute attrib = actor.actorInfo.attrib;
            if (attrib == null)
            {
                return;
            }

            // Compare two independently scaled floors. Never multiply the spawned base a second time.
            targetMaxHp = SpawnMaxHealth(actor, targetMaxHp);
            if (attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP) < targetMaxHp)
            {
                attrib.SetAttrBase(AttrType.EN_ATTR_MAX_HP, targetMaxHp);
            }
            attrib.SetAttrBase(AttrType.EN_ATTR_HP, targetMaxHp);

            if (attrib.GetAttrValue(AttrType.EN_ATTR_ATK) < targetAtk)
            {
                attrib.SetAttrBase(AttrType.EN_ATTR_ATK, targetAtk);
            }
            if (attrib.GetAttrValue(AttrType.EN_ATTR_ARMOR) < targetArmor)
            {
                attrib.SetAttrBase(AttrType.EN_ATTR_ARMOR, targetArmor);
            }
            if (attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC_DEF) < targetMagicDef)
            {
                attrib.SetAttrBase(AttrType.EN_ATTR_MAGIC_DEF, targetMagicDef);
            }

            Visuals.Add(new VisualEntry { Actor = actor, Id = actor.ActorId });
        }

        private static int ResolveActorCampId(BattleActor actor)
        {
            if (actor == null)
            {
                return 0;
            }
            if (actor.Team != null)
            {
                if (actor.Team.m_TeamType == BattleTeamType.TeamType_Blue)
                {
                    return 1;
                }
                if (actor.Team.m_TeamType == BattleTeamType.TeamType_Red)
                {
                    return 2;
                }
            }
            if (actor.roleID > 0)
            {
                int camp = ActorDataBase.GetRoleCampId(actor.roleID);
                if (camp == 1 || camp == 2)
                {
                    return camp;
                }
            }
            return 0;
        }

        private static bool TryGetActorLogicPosD4(BattleActor actor, out int x, out int z)
        {
            if (actor != null && actor.actorInfo != null && actor.actorInfo.Transform != null)
            {
                LogicVector3 p = actor.actorInfo.Transform.position;
                x = p.x;
                z = p.z;
                return true;
            }
            x = 0;
            z = 0;
            return false;
        }

        private static void RefreshHeadBloodVisualOnly(ActorInfo info)
        {
            if (info == null || info.headInfo == null)
            {
                return;
            }
            WemobaLanDetRandom.BeginVisualOnlyScope();
            try
            {
                info.headInfo.UpdateBloodSyncDisp();
            }
            catch
            {
            }
            finally
            {
                WemobaLanDetRandom.EndVisualOnlyScope();
            }
        }

        private static void TriggerLocalSuperSoldierBannerVisualOnly(int reinforcedCampId, int worldLane)
        {
            if (reinforcedCampId != 1 && reinforcedCampId != 2)
            {
                return;
            }
            if (worldLane < LANE_TOP || worldLane > LANE_BOT)
            {
                return;
            }

            WemobaLanDetRandom.BeginVisualOnlyScope();
            try
            {
                if (CoreEntry.uiMgr == null || CoreEntry.uiMgr.DataRoot == null)
                {
                    return;
                }
                MobaGameHeroInfo heroInfo = CoreEntry.uiMgr.DataRoot.gameHeroInfo;
                if (heroInfo == null)
                {
                    return;
                }

                if (!_tipMethodProbed)
                {
                    _tipMethodProbed = true;
                    _addSuperSoliderTipMethod = typeof(MobaGameHeroInfo).GetMethod(
                        "AddSuperSoliderTip",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null,
                        _twoIntParamTypes,
                        null);
                }

                if (_addSuperSoliderTipMethod != null)
                {
                    // MobaGameHeroInfo.AddSuperSoliderTip(TeamID, LineID) expects LineID in TeamID's camera perspective
                    // (flips 3 - LineID + 1 when local player's camp != TeamID because Red camera is rotated 180 degrees).
                    int campPerspectiveLineId = (reinforcedCampId == 1) ? worldLane : (4 - worldLane);
                    _tipInvokeArgs[0] = reinforcedCampId;
                    _tipInvokeArgs[1] = campPerspectiveLineId;
                    _addSuperSoliderTipMethod.Invoke(heroInfo, _tipInvokeArgs);
                }
            }
            catch
            {
            }
            finally
            {
                WemobaLanDetRandom.EndVisualOnlyScope();
            }
        }
    }
}
