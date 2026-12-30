using System;
using System.Collections.Generic;
using MAMI;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    public sealed class HeroChoiceInfo
    {
        public int HeroId;
        public string Name = "";
        public List<SkinChoiceInfo> Skins = new List<SkinChoiceInfo>();
    }

    public sealed class SkinChoiceInfo
    {
        public int SkinId;
        public string Name = "";
    }

    public static class WemobaLanDetRandom
    {
        private const int LEGACY_HIJACK_SKIN_ID = 65500;

        // Stage B [Batch H1]: Exclude skins missing H_R_/H_T_ portrait assets in APK (#28:10283, #39:10391, 1101, 10521)
        public static bool IsBlacklistedSkinId(int skinId)
        {
            return skinId == LEGACY_HIJACK_SKIN_ID || skinId == 10283 || skinId == 10391 || skinId == 1101 || skinId == 10521;
        }

        private const ulong FNV_OFFSET_BASIS_64 = 14695981039346656037UL;
        private const ulong FNV_PRIME_64 = 1099511628211UL;

        private static uint _baseSeed = 1u;
        private static uint _detRandomCounter = 0u;
        private static ulong _logicRngDigest = 0UL;
        private static readonly RandSeq _auxLogicRand = new RandSeq();
        private static bool _auxLogicRandSeeded = false;

        // Explicit authoritative logic whitelist: ONLY authoritative 15Hz lockstep frames
        // (_authLogicScopeDepth > 0 && _visualOnlyScopeDepth == 0) advance _auxLogicRand / _detRandomCounter;
        // all async loading, 30/60/120fps render ticks, UI, audio, and disconnect idle frames use _visualOnlyRand.
        private static int _authLogicScopeDepth = 0;
        private static int _visualOnlyScopeDepth = 0;
        private static uint _visualRandomCounter = 0u;
        private static readonly RandSeq _visualOnlyRand = new RandSeq();
        private static bool _visualRandSeeded = false;

        private static bool _heroDbPrepared = false;
        private static List<HeroChoiceInfo> _cachedHeroCatalog;

        private static Dictionary<int, List<int>> _ownedNonDefaultSkinsByHero = null;
        private static int _cachedOwnSkinListCount = -1;

        public static void BeginAuthoritativeLogicScope()
        {
            if (_authLogicScopeDepth < 0)
            {
                _authLogicScopeDepth = 0;
            }
            _authLogicScopeDepth++;
        }

        public static void EndAuthoritativeLogicScope()
        {
            if (_authLogicScopeDepth > 0)
            {
                _authLogicScopeDepth--;
            }
            else
            {
                _authLogicScopeDepth = 0;
            }
        }

        public static void BeginVisualOnlyScope()
        {
            if (_visualOnlyScopeDepth < 0)
            {
                _visualOnlyScopeDepth = 0;
            }
            _visualOnlyScopeDepth++;
        }

        public static void EndVisualOnlyScope()
        {
            if (_visualOnlyScopeDepth > 0)
            {
                _visualOnlyScopeDepth--;
            }
            else
            {
                _visualOnlyScopeDepth = 0;
            }
        }

        public static void ResetBattleState()
        {
            _baseSeed = 1u;
            _authLogicScopeDepth = 0;
            _visualOnlyScopeDepth = 0;
            _detRandomCounter = 0u;
            _logicRngDigest = 0UL;
            _visualRandomCounter = 0u;
            _auxLogicRandSeeded = false;
            _visualRandSeeded = false;
        }

        public static void SeedAll(uint seed)
        {
            if (seed == 0u) seed = 1u;
            _baseSeed = seed;
            _authLogicScopeDepth = 0;
            _visualOnlyScopeDepth = 0;

            int s1 = (int)(Mix32(seed ^ 0x9E3779B9u) & 0x7FFFFFFFu);
            int s2 = (int)(Mix32(seed ^ 0x85EBCA6Bu) & 0x7FFFFFFFu);
            int s3 = (int)(Mix32(seed ^ 0xC2B2AE35u) & 0x7FFFFFFFu);
            long auxSeed = (long)(Mix32(seed ^ 0xD1B54A35u) & 0x7FFFFFFFu);
            if (auxSeed == 0L) auxSeed = 1L;
            long visSeed = (long)(Mix32(seed ^ 0xA24BAED5u) & 0x7FFFFFFFu);
            if (visSeed == 0L) visSeed = 1L;

            _auxLogicRand.BeginRandom(auxSeed);
            _auxLogicRandSeeded = true;

            _visualOnlyRand.BeginRandom(visSeed);
            _visualRandSeeded = true;

            // Touch lazy singletons BEFORE resetting _detRandomCounter / _visualRandomCounter!
            // BattleRandMgr..ctor() invokes CreateDetRandom() on first construction; resetting counters
            // AFTER singleton initialization guarantees cold-start vs warm-second-match phones start at 0u.
            if (BattleRandMgr.Inst != null)
            {
                BattleRandMgr.Inst.mRand = new System.Random(s1);
            }
            // Stage A [P1-1]: Refresh stale System.Random references cached inside EliteSkillMgr.EliteNode
            // from previous matches so warm-second-match clients match cold-start clients identically.
            try
            {
                EliteSkillMgr eliteMgr = EliteSkillMgr.Inst;
                if (eliteMgr != null && eliteMgr.mEliteNode != null && BattleRandMgr.Inst != null)
                {
                    for (int i = 0; i < eliteMgr.mEliteNode.Length; i++)
                    {
                        EliteSkillMgr.EliteNode en = eliteMgr.mEliteNode[i];
                        if (en != null)
                        {
                            en.mRand = BattleRandMgr.Inst.mRand;
                        }
                    }
                }
            }
            catch
            {
            }
            GetAroundPosNode.sRand = new System.Random(s2);
            RandomSummonPosNode.sRand = new System.Random(s3);
            ReseedStaticRandomFields(typeof(RandomValidPosNode), seed, 0x517CC1B7u);

            _detRandomCounter = 0u;
            _logicRngDigest = 0UL;
            _visualRandomCounter = 0u;
        }

        private static void ReseedStaticRandomFields(Type targetType, uint baseSeed, uint saltBase)
        {
            if (targetType == null) return;
            try
            {
                System.Reflection.FieldInfo[] fields = targetType.GetFields(
                    System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic);
                if (fields == null) return;
                uint saltIdx = 0u;
                for (int i = 0; i < fields.Length; i++)
                {
                    System.Reflection.FieldInfo fi = fields[i];
                    if (fi != null && !fi.IsLiteral && fi.FieldType == typeof(System.Random))
                    {
                        // Touching static field via GetValue/SetValue forces Mono class .cctor initialization before counter reset
                        object existing = fi.GetValue(null);
                        int sr = (int)(Mix32(baseSeed ^ (saltBase + (saltIdx * 0x9E3779B9u))) & 0x7FFFFFFFu);
                        if (sr == 0) sr = 1;
                        if (existing != null || sr > 0)
                        {
                            fi.SetValue(null, new System.Random(sr));
                        }
                        saltIdx++;
                    }
                }
            }
            catch
            {
            }
        }

        public static uint DetRandomCounter
        {
            get { return _detRandomCounter; }
        }

        public static ulong LogicRngDigest
        {
            get { return _logicRngDigest; }
        }

        private static bool IsInAuthoritativeRngScope()
        {
            return _authLogicScopeDepth > 0 && _visualOnlyScopeDepth <= 0;
        }

        private static void MixLogicRngSample(uint tag, int val)
        {
            ulong h = (_logicRngDigest == 0UL) ? FNV_OFFSET_BASIS_64 : _logicRngDigest;
            h ^= (ulong)(tag & 0xFFu);
            h *= FNV_PRIME_64;
            uint u = (uint)val;
            h ^= (ulong)(u & 0xFFu); h *= FNV_PRIME_64;
            h ^= (ulong)((u >> 8) & 0xFFu); h *= FNV_PRIME_64;
            h ^= (ulong)((u >> 16) & 0xFFu); h *= FNV_PRIME_64;
            h ^= (ulong)((u >> 24) & 0xFFu); h *= FNV_PRIME_64;
            _logicRngDigest = h;
        }

        public static System.Random CreateDetRandom()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return new System.Random();
            }
            if (!IsInAuthoritativeRngScope())
            {
                _visualRandomCounter++;
                uint visMixed = Mix32((_baseSeed ^ 0x517CC1B7u) + (_visualRandomCounter * 0x6D2B79F5u));
                int visSeed = (int)(visMixed & 0x7FFFFFFFu);
                if (visSeed == 0) visSeed = 1;
                return new System.Random(visSeed);
            }
            _detRandomCounter++;
            uint mixed = Mix32(_baseSeed + (_detRandomCounter * 0x6D2B79F5u));
            int seed = (int)(mixed & 0x7FFFFFFFu);
            if (seed == 0) seed = 1;
            MixLogicRngSample(1u, seed);
            return new System.Random(seed);
        }

        public static int DetRangeInt(int min, int max)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return UnityEngine.Random.Range(min, max);
            }
            if (max <= min) return min;
            if (!IsInAuthoritativeRngScope())
            {
                if (_visualRandSeeded)
                {
                    return _visualOnlyRand.NextRange(min, max);
                }
                _visualRandomCounter++;
                uint visMixed = Mix32((_baseSeed ^ 0x7F4A7C15u) ^ (_visualRandomCounter * 0x27D4EB2Du));
                uint visSpan = (uint)(max - min);
                return min + (int)(visMixed % visSpan);
            }
            int result;
            if (_auxLogicRandSeeded)
            {
                result = _auxLogicRand.NextRange(min, max);
            }
            else
            {
                _detRandomCounter++;
                uint mixed = Mix32(_baseSeed ^ (_detRandomCounter * 0x27D4EB2Du));
                uint span = (uint)(max - min);
                result = min + (int)(mixed % span);
            }
            MixLogicRngSample(2u, result);
            return result;
        }

        public static uint Mix32(uint x)
        {
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x;
        }

        // ---------------- Pure V54 Offline Bot & Arena Defending Bot Uniform Non-Default Skin Picker ----------------
        // Uses native HeroSkinMgr::GetOwnSkinList() + HeroSkinMgr::GetHeroIdBySkinId() with zero log spam and zero stutter.

        public static int PickRandomNonDefaultBotSkin(int heroId)
        {
            if (heroId <= 0) return 0;
            try
            {
                int defSkinId = GetDefaultSkinIdForHero(heroId);
                Dictionary<int, List<int>> ownedMap = GetOrBuildOwnedNonDefaultSkinsMap();
                List<int> ownedList;
                if (ownedMap != null && ownedMap.TryGetValue(heroId, out ownedList) && ownedList != null && ownedList.Count > 0)
                {
                    int pick = UnityEngine.Random.Range(0, ownedList.Count);
                    int sid = ownedList[pick];
                    if (sid > 0 && sid != defSkinId && !IsBlacklistedSkinId(sid))
                    {
                        return sid;
                    }
                }

                // Fallback to ResDB skin list if GetOwnSkinList() has no non-default skin for this hero
                List<SkinChoiceInfo> allSkins = ResolveHeroSkins(heroId);
                if (allSkins != null && allSkins.Count > 1)
                {
                    int idx = 1 + UnityEngine.Random.Range(0, allSkins.Count - 1);
                    return allSkins[idx].SkinId;
                }
            }
            catch
            {
            }
            return 0;
        }

        private static void EnsureHeroDbPrepared()
        {
            if (_heroDbPrepared) return;
            try
            {
                Growth35.Prepare();
                _heroDbPrepared = true;
            }
            catch
            {
            }
        }

        private static HeroDescCompress GetCanonicalHeroConfig(int heroId)
        {
            if (heroId <= 0) return null;
            EnsureHeroDbPrepared();
            try
            {
                HeroDescCompress cfg = HeroCache.GetHeroConfigByID(heroId);
                if (cfg != null) return cfg;
            }
            catch
            {
            }
            try
            {
                // Pass bSelf=true so HeroCache::GetHeroDataByID never branches into IsLeagueMode() / GetGuildShareHero!
                MBHeroData hd = HeroCache.GetHeroDataByID(heroId, true);
                if (hd == null) hd = MBHeroData.CreateHeroDataById(heroId);
                if (hd != null) return hd.HeroConfig;
            }
            catch
            {
            }
            return null;
        }

        public static int GetDefaultSkinIdForHero(int heroId)
        {
            try
            {
                HeroDescCompress cfg = GetCanonicalHeroConfig(heroId);
                if (cfg != null && cfg.stDefaultSkin != null)
                {
                    return cfg.stDefaultSkin.iSkinID;
                }
            }
            catch
            {
            }
            return 0;
        }

        private static Dictionary<int, List<int>> GetOrBuildOwnedNonDefaultSkinsMap()
        {
            try
            {
                List<int> ownSkins = HeroSkinMgr.GetOwnSkinList();
                int count = (ownSkins != null) ? ownSkins.Count : 0;
                if (_ownedNonDefaultSkinsByHero != null && count == _cachedOwnSkinListCount && count > 0)
                {
                    return _ownedNonDefaultSkinsByHero;
                }

                Dictionary<int, List<int>> map = new Dictionary<int, List<int>>();
                if (ownSkins != null)
                {
                    for (int i = 0; i < ownSkins.Count; i++)
                    {
                        int skinId = ownSkins[i];
                        if (skinId <= 0 || IsBlacklistedSkinId(skinId)) continue;
                        int hId = HeroSkinMgr.GetHeroIdBySkinId(skinId);
                        if (hId <= 0) continue;
                        int defId = GetDefaultSkinIdForHero(hId);
                        if (skinId == defId) continue;

                        List<int> bucket;
                        if (!map.TryGetValue(hId, out bucket))
                        {
                            bucket = new List<int>(4);
                            map[hId] = bucket;
                        }
                        if (!bucket.Contains(skinId))
                        {
                            bucket.Add(skinId);
                        }
                    }
                }

                _ownedNonDefaultSkinsByHero = map;
                _cachedOwnSkinListCount = count;
                return _ownedNonDefaultSkinsByHero;
            }
            catch
            {
                return _ownedNonDefaultSkinsByHero;
            }
        }

        // Authoritative 73 playable hero IDs synced with server/src/hero_roster.ts (REAL_BOT_HERO_ROSTER)
        private static readonly int[] CANONICAL_PLAYABLE_HERO_IDS = new int[]
        {
            22, 23, 27, 28, 29, 30, 33, 34, 35, 36,
            37, 38, 39, 40, 41, 42, 43, 44, 45, 46,
            47, 48, 49, 50, 51, 52, 53, 54, 55, 56,
            57, 58, 59, 60, 61, 62, 63, 64, 65, 66,
            67, 68, 69, 70, 71, 72, 73, 74, 75, 76,
            77, 78, 79, 80, 81, 82, 83, 84, 85, 86,
            87, 88, 89, 90, 91, 92, 93, 94, 95, 96,
            97, 98, 102
        };

        // ---------------- Hero / Skin / Map Deterministic ResDB Catalog ----------------
        // 100% independent of local player hero/skin ownership, cold-start Growth35 timing,
        // IsLeagueMode() state, system time, or device locale.

        public static List<HeroChoiceInfo> GetValidHeroCatalog()
        {
            EnsureHeroDbPrepared();
            if (_cachedHeroCatalog != null && _cachedHeroCatalog.Count == CANONICAL_PLAYABLE_HERO_IDS.Length && _heroDbPrepared)
            {
                return _cachedHeroCatalog;
            }

            List<HeroChoiceInfo> result = new List<HeroChoiceInfo>(CANONICAL_PLAYABLE_HERO_IDS.Length);
            int dbVerifiedCount = 0;
            try
            {
                for (int i = 0; i < CANONICAL_PLAYABLE_HERO_IDS.Length; i++)
                {
                    int id = CANONICAL_PLAYABLE_HERO_IDS[i];
                    if (IsValidPlayableHero(id))
                    {
                        dbVerifiedCount++;
                    }
                    HeroChoiceInfo info = new HeroChoiceInfo();
                    info.HeroId = id;
                    info.Name = ResolveHeroName(id);
                    info.Skins = ResolveHeroSkins(id);
                    result.Add(info);
                }
            }
            catch
            {
            }

            if (_heroDbPrepared && result.Count == CANONICAL_PLAYABLE_HERO_IDS.Length && dbVerifiedCount == CANONICAL_PLAYABLE_HERO_IDS.Length)
            {
                _cachedHeroCatalog = result;
            }
            return result;
        }

        public static bool IsValidPlayableHero(int heroId)
        {
            if (heroId <= 0) return false;
            EnsureHeroDbPrepared();
            try
            {
                if (!HeroCache.HasRosterPortrait(heroId))
                {
                    return false;
                }
                // Check AllHeroList with bSelf=true after Growth35.Prepare() (never branching on IsLeagueMode),
                // falling back to static ResDB HeroConfig if AllHeroList was not yet populated.
                MBHeroData hd = HeroCache.GetHeroDataByID(heroId, true);
                if (hd != null)
                {
                    return hd.HeroConfig != null;
                }
                return GetCanonicalHeroConfig(heroId) != null;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsValidSkinForHero(int heroId, int skinId)
        {
            if (skinId == 0) return true;
            if (skinId < 0 || IsBlacklistedSkinId(skinId)) return false;
            try
            {
                HeroDescCompress cfg = GetCanonicalHeroConfig(heroId);
                if (cfg == null || cfg.astSkinList == null) return false;
                for (int i = 0; i < cfg.astSkinList.Length; i++)
                {
                    SkinInfo si = cfg.astSkinList[i];
                    if (si != null && si.iSkinID == skinId && HeroSkinMgr.GetSkinDesc(skinId) != null)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        internal static int[] PickerIds() { return (int[])CANONICAL_PLAYABLE_HERO_IDS.Clone(); }

        public static string ResolveHeroName(int heroId)
        {
            if (heroId <= 0) return "随机英雄";
            try
            {
                HeroDescCompress cfg = GetCanonicalHeroConfig(heroId);
                if (cfg != null)
                {
                    string n = cfg.GetString(cfg.szName);
                    if (!string.IsNullOrEmpty(n)) return n;
                }
            }
            catch
            {
            }
            return "英雄#" + heroId;
        }

        public static string ResolveSkinName(int heroId, int skinId)
        {
            if (skinId <= 0) return "经典原皮";
            try
            {
                HeroSkinDesc desc = HeroSkinMgr.GetSkinDesc(skinId);
                if (desc != null && desc.szName != null)
                {
                    string s = GameDataMgr.GetDBString(desc.szName);
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch
            {
            }
            return "皮肤#" + skinId;
        }

        public static List<SkinChoiceInfo> ResolveHeroSkins(int heroId)
        {
            List<SkinChoiceInfo> list = new List<SkinChoiceInfo>();
            SkinChoiceInfo defSkin = new SkinChoiceInfo();
            defSkin.SkinId = 0;
            defSkin.Name = "经典原皮";
            list.Add(defSkin);

            try
            {
                HeroDescCompress cfg = GetCanonicalHeroConfig(heroId);
                if (cfg != null && cfg.astSkinList != null)
                {
                    int defId = (cfg.stDefaultSkin != null) ? cfg.stDefaultSkin.iSkinID : 0;
                    for (int i = 0; i < cfg.astSkinList.Length; i++)
                    {
                        SkinInfo si = cfg.astSkinList[i];
                        if (si == null || si.iSkinID <= 0 || si.iSkinID == defId || IsBlacklistedSkinId(si.iSkinID))
                        {
                            continue;
                        }
                        HeroSkinDesc sd = HeroSkinMgr.GetSkinDesc(si.iSkinID);
                        if (sd == null) continue;
                        bool exists = false;
                        for (int k = 0; k < list.Count; k++)
                        {
                            if (list[k].SkinId == si.iSkinID) { exists = true; break; }
                        }
                        if (!exists)
                        {
                            SkinChoiceInfo item = new SkinChoiceInfo();
                            item.SkinId = si.iSkinID;
                            item.Name = ResolveSkinName(heroId, si.iSkinID);
                            list.Add(item);
                        }
                    }
                }
            }
            catch
            {
            }
            return list;
        }

        private static List<MatchRosterSlot> BuildSlotOrderedRoster(List<MatchRosterSlot> roster)
        {
            List<MatchRosterSlot> ordered = new List<MatchRosterSlot>(roster.Count);
            for (int i = 0; i < roster.Count; i++)
            {
                MatchRosterSlot item = roster[i];
                if (item != null)
                {
                    ordered.Add(item);
                }
            }
            // Non-generic insertion sort by (Slot, Team, PlayerId) -> zero generic MethodSpec tokens
            for (int i = 1; i < ordered.Count; i++)
            {
                MatchRosterSlot cur = ordered[i];
                int j = i - 1;
                while (j >= 0 && CompareRosterSlots(ordered[j], cur) > 0)
                {
                    ordered[j + 1] = ordered[j];
                    j--;
                }
                ordered[j + 1] = cur;
            }
            return ordered;
        }

        private static int CompareRosterSlots(MatchRosterSlot a, MatchRosterSlot b)
        {
            if (a.Slot != b.Slot) return (a.Slot < b.Slot) ? -1 : 1;
            if (a.Team != b.Team) return (a.Team < b.Team) ? -1 : 1;
            return string.CompareOrdinal(a.PlayerId ?? string.Empty, b.PlayerId ?? string.Empty);
        }

        private static int ResolveTeamCloneHeroDeterministically(
            uint randomSeed,
            int team,
            List<MatchRosterSlot> ordered,
            List<int> validIds,
            int avoidHeroIdIfAllRandom)
        {
            // Priority 1: Human players on this team who explicitly selected a valid playable hero!
            // Never allow an AI bot at Slot 0 or Slot 5 to overwrite a human player's choice at Slot 1..4 / 6..9.
            List<int> humanCandidates = new List<int>();
            List<int> humanVoteCounts = new List<int>();
            for (int i = 0; i < ordered.Count; i++)
            {
                MatchRosterSlot s = ordered[i];
                if (s.Team != team || s.IsAi) continue;
                if (!IsValidPlayableHero(s.HeroId)) continue;

                int idx = -1;
                for (int k = 0; k < humanCandidates.Count; k++)
                {
                    if (humanCandidates[k] == s.HeroId)
                    {
                        idx = k;
                        break;
                    }
                }
                if (idx >= 0)
                {
                    humanVoteCounts[idx] = humanVoteCounts[idx] + 1;
                }
                else
                {
                    humanCandidates.Add(s.HeroId);
                    humanVoteCounts.Add(1);
                }
            }

            if (humanCandidates.Count > 0)
            {
                int maxVotes = 0;
                for (int i = 0; i < humanVoteCounts.Count; i++)
                {
                    if (humanVoteCounts[i] > maxVotes)
                    {
                        maxVotes = humanVoteCounts[i];
                    }
                }
                List<int> topTied = new List<int>();
                for (int i = 0; i < humanCandidates.Count; i++)
                {
                    if (humanVoteCounts[i] == maxVotes)
                    {
                        topTied.Add(humanCandidates[i]);
                    }
                }
                if (topTied.Count == 1)
                {
                    return topTied[0];
                }
                uint tieMix = Mix32(randomSeed ^ ((uint)team * 0xC2B2AE35u) ^ 0x1914u);
                return topTied[(int)(tieMix % (uint)topTied.Count)];
            }

            // Priority 2: Any pre-assigned valid AI hero on this team (if explicitly configured by server)
            for (int i = 0; i < ordered.Count; i++)
            {
                MatchRosterSlot s = ordered[i];
                if (s.Team == team && IsValidPlayableHero(s.HeroId))
                {
                    return s.HeroId;
                }
            }

            // Priority 3: All-random / all-AI team -> deterministic pick from validIds (avoiding identical
            // mirror vs enemy team when >1 hero exists in catalog so solo/co-op vs AI Clone gets distinct matchup).
            List<int> pool = new List<int>(validIds.Count);
            if (avoidHeroIdIfAllRandom > 0 && validIds.Count > 1)
            {
                for (int i = 0; i < validIds.Count; i++)
                {
                    if (validIds[i] != avoidHeroIdIfAllRandom)
                    {
                        pool.Add(validIds[i]);
                    }
                }
            }
            if (pool.Count == 0)
            {
                pool = validIds;
            }
            uint randMix = Mix32(randomSeed ^ ((uint)team * 0x9E3779B9u) ^ 0x19147777u);
            return pool[(int)(randMix % (uint)pool.Count)];
        }

        public static void ResolveMatchRosterDeterministically(MatchInitData init)
        {
            if (init == null) return;
            int canonicalMapId = ResolveCanonicalMapId(init.Mode, init.MapId);
            init.MapId = canonicalMapId;
            if (init.Roster == null || init.Roster.Count == 0) return;

            List<MatchRosterSlot> ordered = BuildSlotOrderedRoster(init.Roster);

            List<HeroChoiceInfo> catalog = GetValidHeroCatalog();
            List<int> validIds = new List<int>(catalog.Count);
            for (int i = 0; i < catalog.Count; i++)
            {
                validIds.Add(catalog[i].HeroId);
            }
            if (validIds.Count == 0)
            {
                int[] fallback = new int[] { 22, 23, 28, 29, 30, 33, 34, 35, 36, 37 };
                for (int i = 0; i < fallback.Length; i++) validIds.Add(fallback[i]);
            }

            // 1. 大乱斗 (1908): 全部槽位按严格 Slot 升序与 RandomSeed 全局不重复确定性分配
            if (WemobaSurrenderAndModeRules.IsAramMap(canonicalMapId))
            {
                List<int> globalUsed = new List<int>();
                for (int pass = 0; pass < 2; pass++)
                {
                    bool humanPass = (pass == 0);
                    for (int i = 0; i < ordered.Count; i++)
                    {
                        MatchRosterSlot slot = ordered[i];
                        if (slot.IsAi == humanPass) continue;
                        if (IsValidPlayableHero(slot.HeroId) && !globalUsed.Contains(slot.HeroId))
                        {
                            slot.ResolvedHeroId = slot.HeroId;
                            globalUsed.Add(slot.ResolvedHeroId);
                        }
                        else
                        {
                            slot.ResolvedHeroId = 0;
                        }
                    }
                }

                for (int i = 0; i < ordered.Count; i++)
                {
                    MatchRosterSlot slot = ordered[i];
                    if (slot.ResolvedHeroId <= 0)
                    {
                        List<int> available = new List<int>();
                        for (int k = 0; k < validIds.Count; k++)
                        {
                            if (!globalUsed.Contains(validIds[k]))
                            {
                                available.Add(validIds[k]);
                            }
                        }
                        List<int> pool = (available.Count > 0) ? available : validIds;
                        uint hMix = Mix32(init.RandomSeed ^ ((uint)(slot.Slot + 1) * 0x9E3779B9u) ^ ((uint)slot.Team * 0x85EBCA6Bu));
                        slot.ResolvedHeroId = pool[(int)(hMix % (uint)pool.Count)];
                        globalUsed.Add(slot.ResolvedHeroId);
                    }
                    bool humanKeptHero = !slot.IsAi && slot.HeroId > 0 && (slot.HeroId == slot.ResolvedHeroId);
                    ResolveDeterministicSlotSkin(init.RandomSeed, slot, humanKeptHero);
                }
                return;
            }

            // 2. 克隆模式 (1914): 每队优先从本队真人显式所选英雄中确定性投票选出克隆英雄（绝不被 0/5 号人机随机覆盖），
            //    全人机或全未选队伍由 RandomSeed 确定性抽取，双端 100% 比特级一致。
            if (canonicalMapId == 1914)
            {
                int blueCloneHeroId = ResolveTeamCloneHeroDeterministically(init.RandomSeed, 1, ordered, validIds, 0);
                int redCloneHeroId = ResolveTeamCloneHeroDeterministically(init.RandomSeed, 2, ordered, validIds, blueCloneHeroId);

                for (int i = 0; i < ordered.Count; i++)
                {
                    MatchRosterSlot slot = ordered[i];
                    int cloneHeroId = (slot.Team == 1) ? blueCloneHeroId : redCloneHeroId;
                    slot.ResolvedHeroId = cloneHeroId;
                    bool humanPickedThisCloneHero = !slot.IsAi && slot.HeroId > 0 && (slot.HeroId == cloneHeroId);
                    ResolveDeterministicSlotSkin(init.RandomSeed, slot, humanPickedThisCloneHero);
                }
                return;
            }

            // 3. 常规 1v1 / 3v3 / 5v5 (1901/1902) / 无限火力 (1913):
            //    按严格 Slot 升序处理，真人显式选人优先保留，人机与未选槽位在同队内确定性去重补位。
            List<int> usedTeam1 = new List<int>();
            List<int> usedTeam2 = new List<int>();

            // Pass 0: Human explicit picks
            for (int i = 0; i < ordered.Count; i++)
            {
                MatchRosterSlot slot = ordered[i];
                if (slot.IsAi)
                {
                    slot.ResolvedHeroId = 0;
                    continue;
                }
                if (IsValidPlayableHero(slot.HeroId))
                {
                    List<int> teamUsed = (slot.Team == 1) ? usedTeam1 : usedTeam2;
                    if (!teamUsed.Contains(slot.HeroId))
                    {
                        slot.ResolvedHeroId = slot.HeroId;
                        teamUsed.Add(slot.ResolvedHeroId);
                    }
                    else
                    {
                        // Stage A-5 [BUG-P1-01]: Deduplicate same-team human hero collision deterministically in Pass 2
                        slot.ResolvedHeroId = 0;
                    }
                }
                else
                {
                    slot.ResolvedHeroId = 0;
                }
            }

            // Pass 1: Pre-specified AI picks that do not collide with teamUsed
            for (int i = 0; i < ordered.Count; i++)
            {
                MatchRosterSlot slot = ordered[i];
                if (!slot.IsAi) continue;
                List<int> teamUsed = (slot.Team == 1) ? usedTeam1 : usedTeam2;
                if (IsValidPlayableHero(slot.HeroId) && !teamUsed.Contains(slot.HeroId))
                {
                    slot.ResolvedHeroId = slot.HeroId;
                    teamUsed.Add(slot.ResolvedHeroId);
                }
                else
                {
                    slot.ResolvedHeroId = 0;
                }
            }

            // Pass 2: Deterministic deduplicated fill for all unresolved slots + deterministic skin resolution
            for (int i = 0; i < ordered.Count; i++)
            {
                MatchRosterSlot slot = ordered[i];
                List<int> teamUsed = (slot.Team == 1) ? usedTeam1 : usedTeam2;

                if (slot.ResolvedHeroId <= 0)
                {
                    List<int> available = new List<int>();
                    for (int k = 0; k < validIds.Count; k++)
                    {
                        if (!teamUsed.Contains(validIds[k]))
                        {
                            available.Add(validIds[k]);
                        }
                    }
                    List<int> pool = (available.Count > 0) ? available : validIds;
                    uint hMix = Mix32(init.RandomSeed ^ ((uint)(slot.Slot + 1) * 0x9E3779B9u) ^ ((uint)slot.Team * 0x85EBCA6Bu));
                    slot.ResolvedHeroId = pool[(int)(hMix % (uint)pool.Count)];
                    if (!teamUsed.Contains(slot.ResolvedHeroId))
                    {
                        teamUsed.Add(slot.ResolvedHeroId);
                    }
                }

                bool humanKeptHero = !slot.IsAi && slot.HeroId > 0 && (slot.HeroId == slot.ResolvedHeroId);
                ResolveDeterministicSlotSkin(init.RandomSeed, slot, humanKeptHero);
            }
        }

        private static void ResolveDeterministicSlotSkin(uint randomSeed, MatchRosterSlot slot, bool playerPickedThisHero)
        {
            int defSkinId = GetDefaultSkinIdForHero(slot.ResolvedHeroId);
            if (!slot.IsAi && playerPickedThisHero && (slot.SkinId == 0 || (defSkinId > 0 && slot.SkinId == defSkinId)))
            {
                slot.ResolvedSkinId = 0;
            }
            else if (!slot.IsAi && playerPickedThisHero && slot.SkinId > 0 && IsValidSkinForHero(slot.ResolvedHeroId, slot.SkinId))
            {
                slot.ResolvedSkinId = slot.SkinId;
            }
            else if (slot.IsAi && slot.SkinId > 0 && IsValidSkinForHero(slot.ResolvedHeroId, slot.SkinId))
            {
                slot.ResolvedSkinId = slot.SkinId;
            }
            else
            {
                List<SkinChoiceInfo> skins = ResolveHeroSkins(slot.ResolvedHeroId);
                if (skins.Count > 1)
                {
                    int safeSkinSalt = (slot.SkinId > 0 && slot.SkinId != LEGACY_HIJACK_SKIN_ID) ? slot.SkinId : 0;
                    uint sMix = Mix32(randomSeed ^ ((uint)(slot.Slot + 17) * 0x85EBCA6Bu) ^ (uint)safeSkinSalt);
                    int nonDefIdx = 1 + (int)(sMix % (uint)(skins.Count - 1));
                    slot.ResolvedSkinId = skins[nonDefIdx].SkinId;
                }
                else
                {
                    slot.ResolvedSkinId = 0;
                }
            }
        }

        public static int ResolveCanonicalMapId(string mode, int requestedMapId)
        {
            string normMode = string.IsNullOrEmpty(mode) ? "5v5" : mode.Trim().ToLowerInvariant();
            if (normMode == "5v5")
            {
                if (requestedMapId == 1901 || requestedMapId == 1902 || WemobaSurrenderAndModeRules.IsAramMap(requestedMapId) || requestedMapId == 1913 || requestedMapId == 1914)
                {
                    return requestedMapId;
                }
                return 1902;
            }
            if (requestedMapId == 1)
            {
                return 1;
            }
            if (normMode == "3v3")
            {
                return 1;
            }
            return 1;
        }
    }
}
