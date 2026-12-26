using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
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

        private static readonly FieldInfo _fiRootParent =
            typeof(EffectPlayer).GetField("rootParent", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo _fiSysNeedActive =
            typeof(EffectPlayer).GetField("sysNeedActive", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo _fiTrailNeedActive =
            typeof(EffectPlayer).GetField("trailNeedActive", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo _fiTrailRender =
            typeof(EffectPlayer).GetField("trailRender", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo _fiBeginFadeout =
            typeof(EffectPlayer).GetField("beginFadeout", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public static void ResetMatchTransientState()
        {
            _hiddenByPosition.Clear();
            _hiddenByNearClip.Clear();
            _loggedPrefabs.Clear();
            _origTrailTimes.Clear();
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
                    r.enabled = true;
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
            try
            {
                EffectPlayer ep = item.effectPlayer;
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
                if (_fiTrailRender != null)
                {
                    TrailRenderer[] trails = _fiTrailRender.GetValue(ep) as TrailRenderer[];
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
                }
                if (_fiSysNeedActive != null)
                {
                    IList pending = _fiSysNeedActive.GetValue(ep) as IList;
                    if (pending != null) pending.Clear();
                }

                // One-shot diagnostic if Longqishi dash VFX ever binds onto a non-Longqishi hero
                if (parent != null && item.obj != null)
                {
                    string effName = item.obj.name;
                    string pName = !string.IsNullOrEmpty(ep.parentName) ? ep.parentName : parent.name;
                    if (!string.IsNullOrEmpty(effName) && !string.IsNullOrEmpty(pName) &&
                        effName.IndexOf("Longqishi_skilla02", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        pName.IndexOf("longqishi", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        LogGuardOnce("CrossHeroBind:" + effName + "->" + pName, tr.position, 0f, ep.fScaleSize, 0,
                            Environment.StackTrace);
                    }
                }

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
        }

        /// <summary>
        /// Postfix of EffectPlayer::OnRecyle():
        /// Cleanly stop/clear particles, reset _SCALE_ON & localScale, and restore any guarded renderers.
        /// </summary>
        public static void OnPostEffectPlayerRecycle(EffectPlayer ep)
        {
            if (ep == null) return;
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
                if (_fiRootParent != null) _fiRootParent.SetValue(ep, null);
                if (_fiSysNeedActive != null)
                {
                    IList list = _fiSysNeedActive.GetValue(ep) as IList;
                    if (list != null) list.Clear();
                }
                if (_fiTrailNeedActive != null)
                {
                    IList list = _fiTrailNeedActive.GetValue(ep) as IList;
                    if (list != null) list.Clear();
                }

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
                if (_fiTrailRender != null)
                {
                    TrailRenderer[] trails = _fiTrailRender.GetValue(ep) as TrailRenderer[];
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
                }

                // 4. Move isFadeOut effects off-screen immediately so 0.3s fadeout never lingers at dash collision spots
                if (ep.isFadeOut)
                {
                    if (_fiBeginFadeout != null) _fiBeginFadeout.SetValue(ep, false);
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

            Camera cam = Camera.main;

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

                Transform camTr = cam != null ? cam.transform : null;
                Vector3 camPos = camTr != null ? camTr.position : Vector3.zero;
                Vector3 camFwd = camTr != null ? camTr.forward : Vector3.zero;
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
                        if (r.enabled)
                        {
                            r.enabled = false;
                            _hiddenByPosition[rid] = true;
                            LogGuardOnce(ep.gameObject.name, pos, -1f, ls.x, 0, "badPos");
                        }
                        continue;
                    }

                    // Position guard applies to every renderer, independent of the particle guard.
                    if (_hiddenByPosition.Remove(rid) && !_hiddenByNearClip.ContainsKey(rid))
                    {
                        r.enabled = true;
                    }

                    ParticleSystemRenderer psr = r as ParticleSystemRenderer;
                    Material mat = psr != null ? psr.sharedMaterial : null;
                    if (psr == null || !IsSuspectFogOrTranslucentMaterial(mat))
                    {
                        if (_hiddenByNearClip.Remove(rid)) r.enabled = true;
                        continue;
                    }

                    if (camTr == null) continue;
                    Vector3 center = psr.bounds.center;
                    if (!IsFiniteVector(center)) center = pos;
                    float zDist = Vector3.Dot(center - camPos, camFwd);

                    if (zDist < NearClipHideZ && zDist > -10f)
                    {
                        if (psr.enabled)
                        {
                            psr.enabled = false;
                            _hiddenByNearClip[rid] = true;
                            string shName = (mat != null && mat.shader != null) ? mat.shader.name : "";
                            LogGuardOnce(ep.gameObject.name, center, zDist, ls.x, mat != null ? mat.renderQueue : 0, shName);
                        }
                    }
                    else if (zDist >= NearClipRestoreZ && _hiddenByNearClip.Remove(rid))
                    {
                        psr.enabled = true;
                    }
                }
            }
            catch
            {
            }
        }
    }
}
