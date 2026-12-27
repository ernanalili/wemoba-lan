using System;
using System.Collections.Generic;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    // Replay/recycle only. Pressure affects newly played effects, never their lifetime.
    public static class WemobaVfxBudget
    {
        public static bool Enabled = true;
        public static bool EnablePowerSaverBudget = true;
        public static bool EnableSmoothBudget = true;
        private const string TrimAllyKey = "wemoba_vfx_trim_ally_ps_v1";
        private static int _trimAlly = -1;

        private static void LoadAllyTrimSetting()
        {
            if (_trimAlly < 0) _trimAlly = PlayerPrefs.GetInt(TrimAllyKey, 0) == 1 ? 1 : 0;
        }

        public static bool TrimAllyNonUltInPowerSaver
        {
            get
            {
                LoadAllyTrimSetting();
                return _trimAlly != 0;
            }
            set
            {
                _trimAlly = value ? 1 : 0;
                PlayerPrefs.SetInt(TrimAllyKey, _trimAlly);
                PlayerPrefs.Save();
            }
        }

        internal static string AllyTrimLabel
        {
            get { return TrimAllyNonUltInPowerSaver ? "省电精简队友特效:开" : "省电精简队友特效:关"; }
        }

        internal static void ToggleAllyTrim()
        {
            TrimAllyNonUltInPowerSaver = !TrimAllyNonUltInPowerSaver;
        }

        private enum WeightTier { Light, Clip3, MidHeavy, Heavy }
        private enum LoadLevel { Normal, Busy, Teamfight }
        private enum OwnerKind { Unknown, LocalPlayer, Ally, Enemy }

        private struct PrefabMeta
        {
            internal EffectPlayer Ep;
            internal WeightTier Tier;
            internal bool IsExempt, IsUltimate;
        }

        private static readonly string[] ExemptNames = {
            "_area", "yujing", "warn", "tishi", "_ring", "circle", "indicator", "range",
            "xuanyun", "stun", "meihuo", "bingdong", "freeze", "chenmo", "silence",
            "dingshen", "jifei", "kongju", "shihua", "chaofeng",
            "tower", "fangyuta", "jidi", "shuijing", "crystal", "nexus"
        };
        private static readonly string[] UltimateNames = { "skill03", "skilla03", "spell03", "dazhao" };
        private static readonly Dictionary<int, PrefabMeta> _metaCache = new Dictionary<int, PrefabMeta>(256);
        private static readonly Dictionary<int, OwnerKind> _rootObjOwner = new Dictionary<int, OwnerKind>(128);
        private static int _nextOwnerFrame;

        private static bool Matches(string name, string[] keywords)
        {
            for (int i = 0; i < keywords.Length; ++i)
                if (name.IndexOf(keywords[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static PrefabMeta Classify(int id, EffectPlayer ep, GameObject obj)
        {
            PrefabMeta meta;
            if (_metaCache.TryGetValue(id, out meta) && object.ReferenceEquals(meta.Ep, ep)) return meta;

            int count = ep.particleSys == null ? 0 : ep.particleSys.Length;
            meta.Ep = ep;
            meta.Tier = count >= 8 ? WeightTier.Heavy : count >= 5 ? WeightTier.MidHeavy :
                        ep.ClipGroup == 3 ? WeightTier.Clip3 : WeightTier.Light;
            string name = obj.name;
            meta.IsExempt = Matches(name, ExemptNames);
            meta.IsUltimate = Matches(name, UltimateNames);
            _metaCache[id] = meta;
            return meta;
        }

        private static void IndexTeam(BattleTeam team, BattleActor local)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; ++i)
            {
                BattleActor actor = members[i];
                if (actor == null || actor.actorInfo == null) continue;
                GameObject obj = actor.actorInfo.sceneObj;
                if (obj == null) continue;
                OwnerKind owner = OwnerKind.Unknown;
                if (actor == local) owner = OwnerKind.LocalPlayer;
                else if (local.Team != null && actor.Team != null)
                    owner = actor.Team.m_TeamType == local.Team.m_TeamType ? OwnerKind.Ally : OwnerKind.Enemy;
                _rootObjOwner[obj.GetInstanceID()] = owner;
            }
        }

        private static OwnerKind Owner(EffectPlayer ep, GameObject parent)
        {
            // Play(pos, rot) can leave parentAttach from a previous, unrecycled play.
            if (parent == null) return OwnerKind.Unknown;
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null) return OwnerKind.Unknown;
            int frame = Time.frameCount;
            if (frame >= _nextOwnerFrame)
            {
                _rootObjOwner.Clear();
                BattleActor local = BattleUitls.GetOwnerControlledActor();
                if (local == null) return OwnerKind.Unknown;
                IndexTeam(battle.BlueTeam, local);
                IndexTeam(battle.RedTeam, local);
                _nextOwnerFrame = frame + 60;
            }

            OwnerKind owner;
            if (ep.parentAttach != null && _rootObjOwner.TryGetValue(ep.parentAttach.GetInstanceID(), out owner))
                return owner;
            for (Transform tr = parent.transform; tr != null; tr = tr.parent)
                if (_rootObjOwner.TryGetValue(tr.gameObject.GetInstanceID(), out owner)) return owner;
            return OwnerKind.Unknown;
        }

        // The shipped UnityEngine.dll exposes only get_maxParticles. Burst-only
        // systems can be trimmed by index, but their native capacity is read-only.
        private struct Budget
        {
            internal readonly float Scale;
            internal readonly int Keep;
            internal readonly bool TrimTrails;

            internal Budget(float scale, int keep, bool trimTrails)
            {
                Scale = scale;
                Keep = keep;
                TrimTrails = trimTrails;
            }
        }

        private static LoadLevel Pressure(int pic)
        {
            int total = _active.Count;
            if (pic == 2)
            {
                if (total >= 16 || _activeHeavy >= 4) return LoadLevel.Teamfight;
                if (total >= 9 || _activeHeavy >= 2) return LoadLevel.Busy;
                return LoadLevel.Normal;
            }
            if (pic == 1)
            {
                if (total >= 34 || _activeHeavy >= 9) return LoadLevel.Teamfight;
                return LoadLevel.Normal;
            }
            if (total >= 26 || _activeHeavy >= 7) return LoadLevel.Teamfight;
            if (total >= 16 || _activeHeavy >= 4) return LoadLevel.Busy;
            return LoadLevel.Normal;
        }

        private static Budget SelectBudget(int pic, LoadLevel load, PrefabMeta meta, OwnerKind owner)
        {
            const int all = int.MaxValue;
            bool heavy = meta.Tier == WeightTier.Heavy;
            bool local = owner == OwnerKind.LocalPlayer;
            bool core = local || meta.IsUltimate;
            if (pic == 1)
            {
                int keepHigh = heavy ? (core ? 8 : 7) : all;
                return new Budget(0.75f, keepHigh, false);
            }
            if (pic == 0)
            {
                if (load == LoadLevel.Normal) return new Budget(0.80f, all, false);
                if (load == LoadLevel.Busy) return new Budget(0.70f, heavy ? 6 : all, false);
                int keep = heavy ? (core ? 6 : 5) : meta.Tier == WeightTier.MidHeavy ? 4 : all;
                return new Budget(0.55f, keep, heavy);
            }

            if (load == LoadLevel.Normal)
                return heavy ? new Budget(0.45f, local ? 7 : 5, false)
                             : new Budget(0.55f, all, false);
            if (load == LoadLevel.Busy)
                return heavy ? new Budget(0.35f, local ? 5 : meta.IsUltimate ? 4 : 3, true)
                             : new Budget(0.40f, core ? all : 3, false);
            if (TrimAllyNonUltInPowerSaver && owner == OwnerKind.Ally && !meta.IsUltimate &&
                meta.Tier >= WeightTier.MidHeavy)
                return new Budget(0.25f, 2, true);
            return heavy ? new Budget(0.28f, local ? 4 : meta.IsUltimate ? 4 : 3, true)
                         : new Budget(0.32f, core ? 4 : 3, true);
        }

        private struct PsOrig
        {
            internal ParticleSystem Ps;
            internal float EmissionRate;
            internal bool EnableEmission;
        }

        private struct TrailOrig
        {
            internal TrailRenderer Trail;
            internal bool Enabled;
        }

        private sealed class ActiveEntry
        {
            internal bool IsHeavy;
            internal readonly List<int> ModifiedPsIds = new List<int>(24);
            internal readonly List<int> ModifiedTrailIds = new List<int>(2);
        }

        private static readonly Dictionary<int, PsOrig> _origPs = new Dictionary<int, PsOrig>(512);
        private static readonly Dictionary<int, TrailOrig> _origTrails = new Dictionary<int, TrailOrig>(128);
        private static readonly Dictionary<int, ActiveEntry> _active = new Dictionary<int, ActiveEntry>(128);
        private static readonly Stack<ActiveEntry> _pool = new Stack<ActiveEntry>();
        private static int _activeHeavy;
        private static int _lastPic = -1;
        private static bool _legacyRates;

        private static void Apply(ActiveEntry entry, EffectPlayer ep, Budget budget, bool ultimate)
        {
            ParticleSystem[] systems = ep.particleSys;
            // Destroyed or already disabled children must not consume the primary slots.
            float scale = ultimate ? Mathf.Max(0.50f, budget.Scale) : budget.Scale;
            int ordinal = 0;
            for (int i = 0; systems != null && i < systems.Length; ++i)
            {
                ParticleSystem ps = systems[i];
                if (ps == null) continue;
                bool emitting = ps.enableEmission;
                if (!emitting) continue;
                ++ordinal;
                if (ultimate && ordinal <= 2) continue;
                int id = ps.GetInstanceID();
                if (_origPs.ContainsKey(id)) continue;
                PsOrig orig;
                orig.Ps = ps;
                orig.EmissionRate = ps.emissionRate;
                orig.EnableEmission = emitting;

                bool disable = ordinal > budget.Keep;
                float rate = orig.EmissionRate;
                if (rate > 0f) rate = Mathf.Max(1f, rate * scale);
                if (!disable && rate == orig.EmissionRate) continue;

                _origPs.Add(id, orig);
                entry.ModifiedPsIds.Add(id);
                if (disable) ps.enableEmission = false;
                if (rate != orig.EmissionRate) ps.emissionRate = rate;
            }

            TrailRenderer[] trails = ep.trailRender;
            if (!budget.TrimTrails || trails == null) return;
            for (int i = 1; i < trails.Length; ++i)
            {
                TrailRenderer trail = trails[i];
                if (trail == null || !trail.enabled) continue;
                int id = trail.GetInstanceID();
                if (_origTrails.ContainsKey(id)) continue;
                _origTrails.Add(id, new TrailOrig { Trail = trail, Enabled = true });
                entry.ModifiedTrailIds.Add(id);
                trail.enabled = false;
            }
        }

        private static void Restore(ActiveEntry entry)
        {
            for (int i = 0; i < entry.ModifiedPsIds.Count; ++i)
            {
                int id = entry.ModifiedPsIds[i];
                PsOrig orig = _origPs[id];
                if (orig.Ps != null)
                {
                    orig.Ps.emissionRate = orig.EmissionRate;
                    orig.Ps.enableEmission = orig.EnableEmission;
                }
                _origPs.Remove(id);
            }
            entry.ModifiedPsIds.Clear();
            for (int i = 0; i < entry.ModifiedTrailIds.Count; ++i)
            {
                int id = entry.ModifiedTrailIds[i];
                TrailOrig orig = _origTrails[id];
                if (orig.Trail != null) orig.Trail.enabled = orig.Enabled;
                _origTrails.Remove(id);
            }
            entry.ModifiedTrailIds.Clear();
        }

        private static void Release(int id)
        {
            ActiveEntry entry;
            if (!_active.TryGetValue(id, out entry)) return;
            Restore(entry);
            _active.Remove(id);
            if (entry.IsHeavy) --_activeHeavy;
            _pool.Push(entry);
        }

        private static void RestoreAll(bool keepActive)
        {
            foreach (KeyValuePair<int, ActiveEntry> pair in _active)
            {
                Restore(pair.Value);
                if (!keepActive) _pool.Push(pair.Value);
            }
            if (keepActive) return;
            _active.Clear();
            _activeHeavy = 0;
        }

        internal static void ResetMatch()
        {
            LoadAllyTrimSetting();
            RestoreAll(false);
            _pool.Clear();
            _metaCache.Clear();
            _rootObjOwner.Clear();
            _nextOwnerFrame = 0;
            _lastPic = -1;
            _legacyRates = false;
        }

        internal static void OnQualityRestoreCheck(int pic)
        {
            // TickUnits calls this every smooth frame. Keep pressure across budgeted tiers.
            if (_lastPic == pic) return;
            _lastPic = pic;
            if (_active.Count != 0) RestoreAll(pic == 0 || pic == 1 || pic == 2);
        }

        internal static bool OnPostReplayEffect(PoolResItem item, EffectPlayer ep, GameObject parent)
        {
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            OnQualityRestoreCheck(pic);
            if (!Enabled)
            {
                if (_active.Count != 0) RestoreAll(false);
                _legacyRates = true;
                return false;
            }
            if (_legacyRates)
            {
                // Re-enabling mid-match must not snapshot the legacy half-rate.
                WemobaEffectSanitizer.RestoreEmission();
                _legacyRates = false;
            }

            bool power = pic == 2;
            bool useBudget = power ? EnablePowerSaverBudget : ((pic == 0 || pic == 1) && EnableSmoothBudget);
            if (!useBudget)
            {
                if (_active.Count != 0) RestoreAll(false);
                return true;
            }
            if (item == null || item.obj == null || ep == null) return true;

            int id = ep.GetInstanceID();
            Release(id);
            PrefabMeta meta = Classify(id, ep, item.obj);
            ActiveEntry entry = _pool.Count == 0 ? new ActiveEntry() : _pool.Pop();
            entry.IsHeavy = meta.Tier == WeightTier.Heavy;
            _active.Add(id, entry);
            if (entry.IsHeavy) ++_activeHeavy;

            // Count exempt and light effects toward pressure without modifying them.
            if (meta.IsExempt || meta.Tier == WeightTier.Light) return true;
            LoadLevel load = Pressure(pic);
            if (pic == 1 && (load != LoadLevel.Teamfight || !entry.IsHeavy)) return true;
            if (pic == 0 && ((load == LoadLevel.Normal && !entry.IsHeavy) ||
                             (load == LoadLevel.Busy && meta.Tier == WeightTier.Clip3))) return true;
            bool needsOwner = power ? entry.IsHeavy || load != LoadLevel.Normal
                                    : entry.IsHeavy && load == LoadLevel.Teamfight;
            OwnerKind owner = needsOwner ? Owner(ep, parent) : OwnerKind.Unknown;
            Budget budget = SelectBudget(pic, load, meta, owner);
            Apply(entry, ep, budget, meta.IsUltimate);
            return true;
        }

        internal static void OnPostEffectPlayerRecycle(EffectPlayer ep)
        {
            if (_active.Count == 0 || ep == null) return;
            OnQualityRestoreCheck(WemobaGraphicsQuality.GetPictureToggle());
            Release(ep.GetInstanceID());
        }
    }
}
