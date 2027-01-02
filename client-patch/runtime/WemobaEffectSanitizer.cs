using System;
using System.Collections;
using System.Collections.Generic;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// W2: Pure visual-layer VFX pool & near-clip giant-fog guardrail (100% Zero-Desync).
    /// Eliminates official-game map-wide blue/white mist artifacts caused by:
    /// 1. ResPoolForNc.ReplayEffect calling SetActiveRecursively(true) while EffectPlayer is at (0,-1000,0)
    ///    with un-cleared pooled particles or stale _SCALE_ON camera matrices;
    /// 2. EffectPlayer.Play(Vector3, Quaternion) & OnRecyle() leaking _SCALE_ON / localScale;
    /// 3. Low-queue ZTestOff / translucent cloud billboards (e.g. AnYingWuZhe_skilla03_buff*, BaoFengXue*)
    ///    entering the battle camera near-clip plane (zDist < 5.5) and blowing up across 60-70% of the screen.
    /// Strictly Unity 4.6.7p3 / Mono 2.0 compliant (zero generic MethodSpec, zero MonoBehaviour subclasses).
    /// </summary>
    public static class WemobaEffectSanitizer
    {
        // Legitimate ground rings & AoE indicators reach 12m (towers), 20m (fountain), up to ~35m (global ults).
        // Only clamp truly runaway/corrupt scale explosions (> 50f or NaN/Infinity) so tower range rings are never shrunk.
        private const float MaxSafeScale = 50.0f;
        private const float MinSafeScale = 0.05f;
        private const float MaxSafeAbsY = 80.0f;
        private const float NearClipHideZ = 4.5f;
        private const float NearClipRestoreZ = 5.2f;

        private static readonly Dictionary<int, bool> _hiddenByPosition = new Dictionary<int, bool>();
        private static readonly Dictionary<int, bool> _hiddenByNearClip = new Dictionary<int, bool>();
        private static readonly Dictionary<string, bool> _loggedPrefabs = new Dictionary<string, bool>();
        private static readonly Dictionary<int, float> _origTrailTimes = new Dictionary<int, float>();

        private static readonly Dictionary<int, bool> _suspectMatCache = new Dictionary<int, bool>(256);
        private static int _cameraFrame = -1;
        private static Camera _battleCamera;
        private static Vector3 _cameraPos, _cameraFwd;

        internal static Camera FrameBattleCamera()
        {
            int frame = Time.frameCount;
            if (_cameraFrame == frame) return _battleCamera;
            _cameraFrame = frame;
            BattleCamera battle = BattleCamera.Instance;
            _battleCamera = battle != null ? battle.camera : null;
            if (_battleCamera == null) _battleCamera = Camera.main;
            if (_battleCamera != null)
            {
                Transform tr = _battleCamera.transform;
                _cameraPos = tr.position;
                _cameraFwd = tr.forward;
            }
            return _battleCamera;
        }

        public static void ResetMatchTransientState()
        {
            RestoreEmission();
            WemobaVfxBudget.ResetMatch();
            foreach (PlayerState state in Players.Values) UnbindSpin(state);
            Players.Clear();
            _cameraFrame = -1;
            _battleCamera = null;
            _suspectMatCache.Clear();
            _hiddenByPosition.Clear();
            _hiddenByNearClip.Clear();
            _loggedPrefabs.Clear();
            _origTrailTimes.Clear();
        }

        private sealed class PlayerState
        {
            internal EffectPlayer Owner;
            internal IList Systems, PendingTrails;
            internal TrailRenderer[] Trails;
            internal Renderer[] Renderers;
            internal bool Fog, Guarded;
            internal string PrefabName;
            internal bool SpinPrefab, BladeGuard;
            internal BattleActorHandle SpinCaster;
            internal List<SpinNode> SpinNodes;
            internal bool SpinScaled;
        }
        private static readonly Dictionary<int, PlayerState> Players = new Dictionary<int, PlayerState>(256);

        private static PlayerState Cached(EffectPlayer ep)
        {
            int key = ep.GetInstanceID();
            PlayerState state;
            if (!Players.TryGetValue(key, out state) || !object.ReferenceEquals(state.Owner, ep))
            {
                state = new PlayerState();
                state.Owner = ep;
                state.PrefabName = ep.gameObject.name;
                state.SpinPrefab = IsSpinPrefab(state.PrefabName);
                state.BladeGuard = state.PrefabName.StartsWith("daofengshaonv_skilla02_fire", StringComparison.OrdinalIgnoreCase);
                state.Systems = ep.sysNeedActive;
                state.PendingTrails = ep.trailNeedActive;
                Players[key] = state;
            }
            state.Trails = ep.trailRender;
            if (state.Renderers != ep.renders)
            {
                state.Renderers = ep.renders;
                state.Fog = false;
                if (ep.renders != null)
                    for (int i = 0; i < ep.renders.Length; ++i)
                    {
                        ParticleSystemRenderer r = ep.renders[i] as ParticleSystemRenderer;
                        if (r != null && IsSuspectFogOrTranslucentMaterial(r.sharedMaterial))
                        {
                            state.Fog = true;
                            break;
                        }
                    }
            }
            return state;
        }

        private static bool IsSpinPrefab(string name)
        {
            const string fire = "H_douzhanshen_skilla03_fire";
            if (!name.StartsWith(fire, StringComparison.OrdinalIgnoreCase)) return false;
            if (name.EndsWith("(Clone)", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 7);
            return name.Length == fire.Length ||
                string.Equals(name, fire + "_pifu01", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, fire + "_pifu02", StringComparison.OrdinalIgnoreCase);
        }

        private struct SpinNode
        {
            internal Transform Node;
            internal Vector3 Original;
        }

        private static void CacheSpinNodes(PlayerState state)
        {
            if (state.SpinNodes == null) state.SpinNodes = new List<SpinNode>();
            Transform root = state.Owner.selfTrans;
            List<Transform> visual = new List<Transform>();
            List<Transform> shaderScaled = new List<Transform>();
            for (int i = 0; i < state.Renderers.Length; ++i)
            {
                Renderer renderer = state.Renderers[i];
                if (renderer == null || renderer.transform == root) continue;
                Material[] materials = renderer.sharedMaterials;
                for (int j = 0; j < materials.Length; ++j)
                {
                    Material mat = materials[j];
                    if (mat == null) continue;
                    Transform node = renderer.transform;
                    if (mat.HasProperty("_ScaleSize"))
                    {
                        // Never scale the transform of a shader-scaled particle or any of its parents.
                        for (; node != null && node != root; node = node.parent)
                            if (!shaderScaled.Contains(node)) shaderScaled.Add(node);
                        break;
                    }
                    if (!visual.Contains(node)) visual.Add(node);
                }
            }
            for (int i = 0; i < visual.Count; ++i)
            {
                Transform node = visual[i];
                if (shaderScaled.Contains(node)) continue;
                // Nested renderers without the uniform inherit the outer renderer's scale once.
                Transform parent = node.parent;
                while (parent != null && parent != root &&
                    (!visual.Contains(parent) || shaderScaled.Contains(parent))) parent = parent.parent;
                if (parent != root) continue;
                SpinNode part = new SpinNode();
                part.Node = node;
                part.Original = node.localScale;
                state.SpinNodes.Add(part);
            }
        }

        private static void ScaleSpinNodes(PlayerState state, bool enhanced)
        {
            state.SpinScaled = enhanced;
            float factor = state.BladeGuard ? 1.25f : 1.15f;
            for (int i = 0; i < state.SpinNodes.Count; ++i)
            {
                SpinNode part = state.SpinNodes[i];
                if (part.Node != null) part.Node.localScale = enhanced ? part.Original * factor : part.Original;
            }
        }

        private static void ResetSpinScale(PlayerState state)
        {
            ScaleSpinNodes(state, false);
            EffectPlayer ep = state.Owner;
            if (ep == null) return;
            // Recycle can clear bScale and the camera before this hook. Reset the uniform directly.
            ep.fScaleSize = 1f;
            for (int i = 0; i < ep.mats.Count; ++i)
            {
                Material mat = ep.mats[i].mat;
                if (mat != null && mat.HasProperty("_ScaleSize")) mat.SetFloat("_ScaleSize", 1f);
            }
            ep.SetParam(1f, 1f);
            ep.selfTrans.localScale = Vector3.one;
        }

        private static void UnbindSpin(PlayerState state)
        {
            if (state.SpinCaster.battleActor == null && !(state.BladeGuard && state.SpinScaled)) return;
            state.SpinCaster.Clear();
            ResetSpinScale(state);
            state.SpinNodes.Clear();
        }

        private static void SyncSpin(PlayerState state)
        {
            BattleActor caster = state.SpinCaster.battleActor;
            if (caster == null) return;
            if (WemobaLanSession.IsOfficialRankedMatch() || !state.SpinCaster.IsVaild() || caster.actorInfo == null ||
                caster.actorInfo.IsCleanUP || caster.actorInfo.iRole != 38 || caster.actorInfo.IsDead())
            {
                UnbindSpin(state);
                return;
            }
            EffectPlayer ep = state.Owner;
            bool enhanced = WemobaHeroFixes.IsMonkeySpinEnhanced(caster.actorInfo);
            if (!enhanced)
            {
                if (state.SpinScaled || ep.bScale || ep.fScaleSize != 1f) ResetSpinScale(state);
                return;
            }
            if (state.SpinScaled && ep.bScale && ep.fScaleSize == 1.15f) return;
            ScaleSpinNodes(state, true);
            ScaleEffect(ep, 1.15f);
        }

        private static void ScaleEffect(EffectPlayer ep, float scale)
        {
            // CacheMats instantiated renderer.materials in Awake. Reuse those per-player
            // instances instead of letting OpenScale populate the list from sharedMaterials.
            ep.allMats.Clear();
            for (int i = 0; i < ep.mats.Count; ++i)
                if (ep.mats[i].mat != null && ep.mats[i].mat.HasProperty("_ScaleSize")) ep.allMats.Add(ep.mats[i].mat);
            ep.selfTrans.localScale = Vector3.one;
            ep.SetParam(1f, scale);
            SyncScaleMaterialsNow(ep);
        }

        private static void BindSpin(PlayerState state, GameObject parent)
        {
            UnbindSpin(state);
            if (WemobaLanSession.IsOfficialRankedMatch() || parent == null) return;
            ActorEffectCtrl ctrl = state.Owner.parentAttackEffectCtrl;
            ActorMovement movement = ctrl != null ? ctrl.actorMove : null;
            for (Transform t = parent.transform; movement == null && t != null; t = t.parent)
                movement = t.GetComponent(typeof(ActorMovement)) as ActorMovement;
            if (movement == null) return;
            BattleActor actor = movement.OwnerActor;
            if (actor == null || actor.actorInfo == null || actor.actorInfo.iRole != 38) return;
            CacheSpinNodes(state);
            state.SpinCaster = BattleActorHandle.CreateHandle(actor);
            SyncSpin(state);
        }

        // ClipGroup 3 is the native pool's first discard tier. Never scale critical effects.
        private static readonly Dictionary<ParticleSystem, float> Rates = new Dictionary<ParticleSystem, float>();
        private static void ReduceEmission(ParticleSystem[] systems)
        {
            if (systems == null) return;
            for (int i = 0; i < systems.Length; ++i)
            {
                ParticleSystem ps = systems[i];
                if (ps == null || Rates.ContainsKey(ps)) continue;
                float rate = ps.emissionRate;
                if (rate > 0f)
                {
                    Rates.Add(ps, rate);
                    ps.emissionRate = rate * 0.5f;
                }
            }
        }

        internal static void RestoreEmission()
        {
            WemobaVfxBudget.OnQualityRestoreCheck(WemobaGraphicsQuality.GetPictureToggle());
            if (Rates.Count == 0) return;
            foreach (KeyValuePair<ParticleSystem, float> pair in Rates)
                if (pair.Key != null) pair.Key.emissionRate = pair.Value;
            Rates.Clear();
        }

        private static void DisableScaleKeywords(List<Material> mats)
        {
            if (mats == null) return;
            int cnt = mats.Count;
            for (int i = 0; i < cnt; i++)
            {
                Material m = mats[i];
                if (m != null)
                {
                    m.DisableKeyword("_SCALE_ON");
                    m.EnableKeyword("_SCALE_OFF");
                }
            }
        }

        private static void SyncScaleMaterialsNow(EffectPlayer ep)
        {
            if (ep == null || !ep.bScale || ep.allMats == null) return;
            Camera cam = ep.mCamera != null ? ep.mCamera : Camera.main;
            if (cam == null) return;
            ep.mCamera = cam;

            Transform tr = ep.trans != null ? ep.trans : ep.selfTrans;
            if (tr == null) return;
            ep.trans = tr;

            if (ep.fScaleSize > MaxSafeScale) ep.fScaleSize = MaxSafeScale;
            else if (ep.fScaleSize < MinSafeScale) ep.fScaleSize = MinSafeScale;

            Vector3 p = tr.position;
            Vector4 pos4 = new Vector4(p.x, p.y, p.z, 0f);
            Matrix4x4 c2w = cam.cameraToWorldMatrix;
            int cnt = ep.allMats.Count;
            for (int i = 0; i < cnt; i++)
            {
                Material m = ep.allMats[i];
                if (m == null) continue;
                m.SetMatrix("_Camera2World", c2w);
                m.SetVector("_ScalePosInWorld", pos4);
                m.SetFloat("_ScaleSize", ep.fScaleSize);
            }
        }

        private static void RestoreGuardedRenderers(EffectPlayer ep)
        {
            if (ep == null || ep.renders == null || (_hiddenByPosition.Count == 0 && _hiddenByNearClip.Count == 0)) return;
            Renderer[] renders = ep.renders;
            for (int i = 0; i < renders.Length; i++)
            {
                Renderer r = renders[i];
                if (r == null) continue;
                int id = r.GetInstanceID();
                if (_hiddenByPosition.Remove(id) | _hiddenByNearClip.Remove(id))
                {
                    r.enabled = ep._rendererFlag;
                }
            }
        }

        /// <summary>
        /// Prefix of EffectPlayer::Play(Vector3 pos, Quaternion qRot):
        /// Reset stale _SCALE_ON shader state and scale fields omitted by the parentless Play overload.
        /// </summary>
        public static void OnPreEffectPlayerPlayPos(EffectPlayer ep)
        {
            if (ep == null) return;
            try
            {
                ep.bScale = false;
                ep.fScaleSize = 1f;
                DisableScaleKeywords(ep.allMats);
                RestoreGuardedRenderers(ep);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Postfix of ResPoolForNc::ReplayEffect:
        /// Snap parent-bound effects out of Play()'s (0,-1000,0) hiding point, clear pooled particles,
        /// and synchronize _SCALE_ON matrices before the first rendered frame.
        /// </summary>
        public static void OnPostReplayEffect(PoolResItem item, Vector3 pos, GameObject parent)
        {
            if (item == null || item.obj == null || item.effectPlayer == null) return;
            EffectPlayer ep = item.effectPlayer;
            PlayerState state = Cached(ep);
            try
            {
                if (!WemobaVfxBudget.OnPostReplayEffect(item, ep, parent) && ep.ClipGroup == 3 && WemobaGraphicsQuality.GetPictureToggle() == 2)
                    ReduceEmission(ep.particleSys);
                Transform tr = item.obj.transform;
                if (parent != null && tr.position.y < -500f)
                {
                    tr.position = parent.transform.position + ep.offset;
                }
                else if (tr.position.y < -500f && Mathf.Abs(pos.y) <= MaxSafeAbsY)
                {
                    tr.position = pos;
                }

                if (ep.particleSys != null)
                {
                    for (int i = 0; i < ep.particleSys.Length; i++)
                    {
                        ParticleSystem ps = ep.particleSys[i];
                        if (ps != null)
                        {
                            ps.Clear(true);
                        }
                    }
                }

                // Restore any TrailRenderer.time zeroed on recycle, and drop stale sysNeedActive after ReplayEffect activation
                TrailRenderer[] trails = state.Trails;
                if (trails != null)
                {
                    for (int i = 0; i < trails.Length; i++)
                    {
                        TrailRenderer trail = trails[i];
                        if (trail == null) continue;
                        float origTime;
                        if (_origTrailTimes.TryGetValue(trail.GetInstanceID(), out origTime) && origTime > 0f)
                        {
                            trail.time = origTime;
                        }
                    }
                }
                if (state.Systems != null) state.Systems.Clear();

                if (ep.bScale)
                {
                    SyncScaleMaterialsNow(ep);
                }
                else
                {
                    DisableScaleKeywords(ep.allMats);
                }
            }
            catch
            {
            }
            if (state.SpinPrefab) BindSpin(state, parent);
            if (state.BladeGuard)
            {
                UnbindSpin(state);
                if (WemobaLanSession.IsOfficialRankedMatch()) return;
                CacheSpinNodes(state);
                ScaleSpinNodes(state, true);
                ScaleEffect(ep, 1.25f);
            }
        }

        /// <summary>
        /// Postfix of EffectPlayer::OnRecyle():
        /// Cleanly stop/clear particles, reset _SCALE_ON & localScale, and restore any guarded renderers.
        /// </summary>
        public static void OnPostEffectPlayerRecycle(EffectPlayer ep)
        {
            if (ep == null) return;
            PlayerState state = Cached(ep);
            UnbindSpin(state);
            try
            {
                // 1. Detach all bindList sub-points so LateUpdate never drags stale child VFX during URF high-frequency reuse
                if (ep.bindList != null)
                {
                    for (int i = 0; i < ep.bindList.Length; i++)
                    {
                        ep.bindList[i].bindPointTransform = null;
                        ep.bindList[i].targetChildTrans = null;
                    }
                }

                // 2. Clear rootParent / offset / deferred activation queues omitted by vanilla EffectPlayer.OnRecyle()
                ep.offset = Vector3.zero;
                ep.rootParent = null;
                if (state.Systems != null) state.Systems.Clear();
                if (state.PendingTrails != null) state.PendingTrails.Clear();

                WemobaVfxBudget.OnPostEffectPlayerRecycle(ep);
                // 3. Stop/clear particles and zero TrailRenderer (caching original time for next replay)
                if (ep.particleSys != null)
                {
                    for (int i = 0; i < ep.particleSys.Length; i++)
                    {
                        ParticleSystem ps = ep.particleSys[i];
                        if (ps != null)
                        {
                            ps.enableEmission = false;
                            ps.Clear(true);
                        }
                    }
                }
                TrailRenderer[] trails = state.Trails;
                if (trails != null)
                {
                    for (int i = 0; i < trails.Length; i++)
                    {
                        TrailRenderer trail = trails[i];
                        if (trail == null) continue;
                        int tid = trail.GetInstanceID();
                        if (trail.time > 0f && !_origTrailTimes.ContainsKey(tid))
                        {
                            _origTrailTimes[tid] = trail.time;
                        }
                        trail.time = 0f;
                    }
                }

                // 4. Move isFadeOut effects off-screen immediately so 0.3s fadeout never lingers at dash collision spots
                if (ep.isFadeOut)
                {
                    ep.beginFadeout = false;
                    if (ep.selfTrans != null)
                    {
                        ep.selfTrans.localPosition = new Vector3(0f, -1000f, 0f);
                    }
                }

                ep.bScale = false;
                ep.fScaleSize = 1f;
                DisableScaleKeywords(ep.allMats);

                if (ep.selfTrans != null)
                {
                    ep.selfTrans.localScale = Vector3.one;
                }
                RestoreGuardedRenderers(ep);
            }
            catch
            {
            }
        }

        private static bool IsSuspectFogOrTranslucentMaterial(Material mat)
        {
            if (mat == null) return false;
            int id = mat.GetInstanceID();
            bool suspect;
            if (!_suspectMatCache.TryGetValue(id, out suspect))
            {
                suspect = ClassifyMaterial(mat);
                _suspectMatCache[id] = suspect;
            }
            return suspect;
        }

        private static bool ClassifyMaterial(Material mat)
        {
            if (mat.renderQueue <= 2401 && mat.renderQueue >= 2000)
            {
                return true;
            }
            Shader sh = mat.shader;
            if (sh == null) return false;
            string sname = sh.name;
            if (string.IsNullOrEmpty(sname)) return false;
            return sname.IndexOf("ZTestOff", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   sname.IndexOf("Alpha Blend", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   sname.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   sname.IndexOf("Effect", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsFiniteVector(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z) &&
                   !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);
        }

        private static void LogGuardOnce(string goName, Vector3 pos, float zDist, float scale, int rq, string shaderName)
        {
            if (string.IsNullOrEmpty(goName)) goName = "unknown";
            if (_loggedPrefabs.ContainsKey(goName)) return;
            if (_loggedPrefabs.Count >= 32) return;
            _loggedPrefabs[goName] = true;
            Debug.Log("[WemobaEffectSanitizer] guarded go=" + goName +
                      " pos=" + pos.ToString() +
                      " zDist=" + zDist.ToString("F2") +
                      " scale=" + scale.ToString("F2") +
                      " rq=" + rq +
                      " shader=" + (shaderName ?? ""));
        }

        /// <summary>
        /// Postfix of EffectPlayer::LateUpdate():
        /// Pure visual guardrail against NaN/extreme-Y/scale blowup and near-camera translucent cloud washout.
        /// </summary>
        public static void OnPostEffectPlayerLateUpdate(EffectPlayer ep)
        {
            if (ep == null || ep.selfTrans == null || ep.renders == null) return;
            if (BattleUitls.CurrentBattle == null) return;
            PlayerState state = Cached(ep);
            if (state.SpinCaster.battleActor != null) SyncSpin(state);

            try
            {
                Transform tr = ep.selfTrans;
                Vector3 pos = tr.position;
                bool badPos = !IsFiniteVector(pos) || Mathf.Abs(pos.y) > MaxSafeAbsY;

                // Clamp runaway scale
                if (ep.bScale && ep.fScaleSize > MaxSafeScale)
                {
                    ep.fScaleSize = MaxSafeScale;
                    SyncScaleMaterialsNow(ep);
                }
                Vector3 ls = tr.localScale;
                if (!IsFiniteVector(ls) || Mathf.Abs(ls.x) > MaxSafeScale || Mathf.Abs(ls.y) > MaxSafeScale || Mathf.Abs(ls.z) > MaxSafeScale)
                {
                    tr.localScale = new Vector3(
                        Mathf.Clamp(float.IsNaN(ls.x) ? 1f : ls.x, -MaxSafeScale, MaxSafeScale),
                        Mathf.Clamp(float.IsNaN(ls.y) ? 1f : ls.y, -MaxSafeScale, MaxSafeScale),
                        Mathf.Clamp(float.IsNaN(ls.z) ? 1f : ls.z, -MaxSafeScale, MaxSafeScale));
                }

                if (!badPos && !state.Guarded && !state.Fog) return;
                Camera cam = FrameBattleCamera();
                if (!badPos && !state.Guarded && cam != null &&
                    Vector3.Dot(pos - _cameraPos, _cameraFwd) >= NearClipRestoreZ + 12f) return;
                state.Guarded = false;
                Renderer[] renders = ep.renders;

                for (int i = 0; i < renders.Length; i++)
                {
                    Renderer r = renders[i];
                    if (r == null) continue;
                    int layer = r.gameObject.layer;
                    // Never touch UI / NGUI layers
                    if (layer == 5 || layer == 8) continue;

                    int rid = r.GetInstanceID();
                    if (badPos)
                    {
                        state.Guarded = true;
                        if (r.enabled)
                        {
                            r.enabled = false;
                            _hiddenByPosition[rid] = true;
                            LogGuardOnce(state.PrefabName, pos, -1f, ls.x, 0, "badPos");
                        }
                        continue;
                    }

                    // Position guard applies to every renderer, independent of the particle guard.
                    if (_hiddenByPosition.Remove(rid) && !_hiddenByNearClip.ContainsKey(rid))
                    {
                        r.enabled = ep._rendererFlag;
                    }

                    ParticleSystemRenderer psr = r as ParticleSystemRenderer;
                    Material mat = psr != null ? psr.sharedMaterial : null;
                    if (psr == null || !IsSuspectFogOrTranslucentMaterial(mat))
                    {
                        if (_hiddenByNearClip.Remove(rid)) r.enabled = ep._rendererFlag;
                        continue;
                    }

                    if (cam == null)
                    {
                        if (_hiddenByNearClip.ContainsKey(rid)) state.Guarded = true;
                        continue;
                    }
                    Vector3 center = psr.bounds.center;
                    if (!IsFiniteVector(center)) center = pos;
                    float zDist = Vector3.Dot(center - _cameraPos, _cameraFwd);

                    if (zDist < NearClipHideZ && zDist > -10f)
                    {
                        if (psr.enabled)
                        {
                            psr.enabled = false;
                            _hiddenByNearClip[rid] = true;
                            if (_loggedPrefabs.Count < 32)
                                LogGuardOnce(state.PrefabName, center, zDist, ls.x, mat.renderQueue, "near-clip");
                        }
                    }
                    else if (zDist >= NearClipRestoreZ && _hiddenByNearClip.Remove(rid))
                    {
                        psr.enabled = ep._rendererFlag;
                    }
                    if (_hiddenByNearClip.ContainsKey(rid)) state.Guarded = true;
                }
            }
            catch
            {
            }
        }
    }
}
