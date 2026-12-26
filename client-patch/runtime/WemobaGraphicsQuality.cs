using System;
using System.Collections.Generic;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// v10 Zero-Desync Graphics Quality & Independent Frame Rate Controller.
    /// Locks all battle clients onto the identical authoritative HD scene geometry
    /// (preventing NavMesh / MapBaseY / GrassTriggerObj desync across mixed quality tiers)
    /// while applying 4-tier pure rendering degradation and orthogonal 30-60 FPS control.
    /// </summary>
    public static class WemobaGraphicsQuality
    {
        private const string PrefPictureToggleKey = "Wemoba_PictureToggle_v1";
        private const string PrefFrameRateKey = "Wemoba_FrameRate_v1";

        // PictureToggle values (matching original SystemSetingsCtrl.PictureLevel):
        //   2 = Low (省电), 0 = Middle (流畅), 1 = High (清晰), 3 = HD (超清, default)
        private static bool _pictureToggleLoaded = false;
        private static int _cachedPictureToggle = 3;

        private static bool _frameRateLoaded = false;
        private static int _cachedFrameRate = (int)SystemSetingsConstant.FrameRateType.eFrame60;

        private static bool _applyingQuality = false;
        private static int _lastAppliedPic = -1;
        private static bool _lastAppliedInBattle = false;
        private static float _lastQualityApplyRealtime = -10f;
        private static GameObject _cachedBattleSceneLod0 = null;

        private static readonly List<GameObject> _trimmedGameObjects = new List<GameObject>();
        private static readonly List<Behaviour> _trimmedBehaviours = new List<Behaviour>();
        private static readonly List<Collider> _trimmedColliders = new List<Collider>();
        private static readonly List<ParticleSystem> _trimmedParticles = new List<ParticleSystem>();
        private static readonly List<Renderer> _trimmedRenderers = new List<Renderer>();

        private static int SanitizePictureToggle(int val)
        {
            if (val == 0 || val == 1 || val == 2 || val == 3)
            {
                return val;
            }
            return 3;
        }

        private static int SanitizeFrameRate(int val)
        {
            switch (val)
            {
                case (int)SystemSetingsConstant.FrameRateType.e2Frame30:
                case (int)SystemSetingsConstant.FrameRateType.eFrame20:
                case (int)SystemSetingsConstant.FrameRateType.eFrame30:
                    return (int)SystemSetingsConstant.FrameRateType.eFrame30;
                case (int)SystemSetingsConstant.FrameRateType.eFrame40:
                    return (int)SystemSetingsConstant.FrameRateType.eFrame40;
                case (int)SystemSetingsConstant.FrameRateType.eFrame50:
                    return (int)SystemSetingsConstant.FrameRateType.eFrame50;
                case (int)SystemSetingsConstant.FrameRateType.eFrame60:
                    return (int)SystemSetingsConstant.FrameRateType.eFrame60;
                case (int)SystemSetingsConstant.FrameRateType.eFrame20new:
                    return (int)SystemSetingsConstant.FrameRateType.eFrame20new;
                default:
                    return (int)SystemSetingsConstant.FrameRateType.eFrame60;
            }
        }

        public static int GetPictureToggle()
        {
            if (!_pictureToggleLoaded)
            {
                _pictureToggleLoaded = true;
                try
                {
                    int raw = PlayerPrefs.GetInt(PrefPictureToggleKey, 3);
                    _cachedPictureToggle = SanitizePictureToggle(raw);
                }
                catch
                {
                    _cachedPictureToggle = 3;
                }
            }
            return _cachedPictureToggle;
        }

        public static bool IsInBattleScene()
        {
            try
            {
                if (BattleUitls.CurrentBattle != null)
                {
                    return true;
                }
                if (CoreEntry.transActionMgr != null && CoreEntry.transActionMgr.currentSceneType == SceneType.Battle)
                {
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        private static string GetPictureTierDisplayName(int pic)
        {
            switch (pic)
            {
                case 2: return "省电";
                case 0: return "流畅";
                case 1: return "清晰";
                case 3:
                default: return "超清";
            }
        }

        public static void SetPictureToggle(int val)
        {
            int clean = SanitizePictureToggle(val);
            _pictureToggleLoaded = true;
            _cachedPictureToggle = clean;
            try
            {
                PlayerPrefs.SetInt(PrefPictureToggleKey, clean);
                PlayerPrefs.SetInt(SystemSetingsConstant.PictureToggle, clean);
                PlayerPrefs.Save();
            }
            catch
            {
            }

            ActorDisplayCtrl.IsLowRoleModel = (clean == 2 || clean == 0);
            try
            {
                if (ResProxy.Res != null)
                {
                    ResProxy.Res.SetLOD(clean == 2 ? 2 : (clean == 0 ? 1 : 0));
                }
            }
            catch
            {
            }

            ApplyGraphicsQuality(IsInBattleScene());
            EnsureEffectPoolCaps();
            LanHooks.ApplyFrameRateAndVSync();
        }

        public static void OnPictureTogglePromptIntercept()
        {
            try
            {
                int pic = GetPictureToggle();
                string tierName = GetPictureTierDisplayName(pic);
                if (IsInBattleScene())
                {
                    WemobaLanNativeRoomUI.ShowToast("已切换至「" + tierName + "」画质（实时生效，角色模型下局更新）");
                }
                else
                {
                    WemobaLanNativeRoomUI.ShowToast("已切换至「" + tierName + "」画质（无需重启，进战自动生效）");
                }
            }
            catch
            {
            }
        }

        public static void SafeNotifySceneEffect()
        {
            try
            {
                LODManager lod = LODManager.Instance;
                if (lod == null) return;

                // In HD-locked maps (CoreEntry.m_isInHDScene), scene/scene_lod0 holds essential walls/rocks/bushes.
                // Never deactivate it on HD maps, otherwise Low/Mid quality loses jungle terrain geometry.
                bool enableSceneEff = CoreEntry.m_isInHDScene || lod.EnableSceneEffect();
                GameObject lod0 = _cachedBattleSceneLod0;
                if (lod0 == null)
                {
                    lod0 = GameObject.Find("scene/scene_lod0");
                    if (lod0 != null)
                    {
                        _cachedBattleSceneLod0 = lod0;
                    }
                }
                if (lod0 != null)
                {
                    lod0.SetActive(enableSceneEff);
                }

                Messenger.Broadcast("LodSceneEffect");
            }
            catch
            {
            }
        }

        public static void SyncSystemSettingsToggles(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null) return;
            try
            {
                int pic = GetPictureToggle();
                if (ctrl.m_picToggleList != null)
                {
                    for (int i = 0; i < ctrl.m_picToggleList.Count; i++)
                    {
                        UIToggle t = ctrl.m_picToggleList[i];
                        if (t == null) continue;
                        bool want = false;
                        if (i == 0) want = (pic == 2);
                        else if (i == 1) want = (pic == 0);
                        else if (i == 2) want = (pic == 1);
                        else if (i == 3) want = (pic == 3);
                        t.value = want;
                    }
                }

                WemobaHighRefreshRate.SyncSystemSettingsFrameToggles(ctrl);
                WemobaHighRefreshRate.RefreshAllLabels();
            }
            catch
            {
            }
        }

        public static int GetDefaultLodLevel()
        {
            // Default first-install tier = 3 (HD) so SystemSetingsDataCache.InitSettings()
            // keeps PictureToggle=3 and does not force FrameRate down to 30fps.
            return 3;
        }

        public static SystemSetingsConstant.FrameRateType GetFrameRateSetting()
        {
            if (!_frameRateLoaded)
            {
                _frameRateLoaded = true;
                try
                {
                    int raw = PlayerPrefs.GetInt(
                        PrefFrameRateKey,
                        (int)SystemSetingsConstant.FrameRateType.eFrame60);
                    // Old builds stored native 40/50 here. High refresh has its own key.
                    if (raw == (int)SystemSetingsConstant.FrameRateType.eFrame40 ||
                        raw == (int)SystemSetingsConstant.FrameRateType.eFrame50)
                    {
                        raw = (int)SystemSetingsConstant.FrameRateType.eFrame60;
                        PlayerPrefs.SetInt(PrefFrameRateKey, raw);
                        PlayerPrefs.SetInt(SystemSetingsConstant.FrameRateToggle, raw);
                        PlayerPrefs.Save();
                    }
                    _cachedFrameRate = SanitizeFrameRate(raw);
                }
                catch
                {
                    _cachedFrameRate = (int)SystemSetingsConstant.FrameRateType.eFrame60;
                }
            }
            return (SystemSetingsConstant.FrameRateType)_cachedFrameRate;
        }

        public static void SetFrameRateSetting(SystemSetingsConstant.FrameRateType val)
        {
            if (val == SystemSetingsConstant.FrameRateType.eFrame40)
            {
                WemobaHighRefreshRate.SetHighFpsCap(90);
                return;
            }
            if (val == SystemSetingsConstant.FrameRateType.eFrame50)
            {
                WemobaHighRefreshRate.SetHighFpsCap(120);
                return;
            }

            int clean = SanitizeFrameRate((int)val);
            _frameRateLoaded = true;
            _cachedFrameRate = clean;
            WemobaHighRefreshRate.ClearHighFpsOverrideSilently();
            try
            {
                PlayerPrefs.SetInt(PrefFrameRateKey, clean);
                PlayerPrefs.SetInt(SystemSetingsConstant.FrameRateToggle, clean);
                PlayerPrefs.Save();
            }
            catch
            {
            }

            LanHooks.ApplyFrameRateAndVSync();
            WemobaHighRefreshRate.ApplyAndroidDisplayRefreshRate(ResolveTargetFps(), true);
        }

        public static int ResolveTargetFps()
        {
            if (WemobaLanSession.IsReplayMode && WemobaLanSession.ActiveReplayCtrl != null)
            {
                int rFps = WemobaLanSession.ActiveReplayCtrl.TargetFps;
                if (rFps < 10) rFps = 10;
                if (rFps > 120) rFps = 120;
                return rFps;
            }

            int highCap = WemobaHighRefreshRate.GetHighFpsCap();
            if (highCap == 90 || highCap == 120)
            {
                return highCap;
            }

            SystemSetingsConstant.FrameRateType fr = GetFrameRateSetting();
            switch (fr)
            {
                case SystemSetingsConstant.FrameRateType.eFrame20new:
                    return 20;
                case SystemSetingsConstant.FrameRateType.eFrame30:
                case SystemSetingsConstant.FrameRateType.e2Frame30:
                case SystemSetingsConstant.FrameRateType.eFrame20:
                    return 30;
                case SystemSetingsConstant.FrameRateType.eFrame40:
                    return 40;
                case SystemSetingsConstant.FrameRateType.eFrame50:
                    return 50;
                case SystemSetingsConstant.FrameRateType.eFrame60:
                default:
                    return 60;
            }
        }

        /// <summary>
        /// Always routes battle maps to the single authoritative HD scene base whenever
        /// HDScenes bundle is available, regardless of PictureToggle (0/1/2/3), and never
        /// diverges into *_s low-poly scenes whose baked NavMesh / GrassTriggerObj differ.
        /// </summary>
        public static string ResolveBattleSceneName(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName))
            {
                return sceneName;
            }

            string normalized = sceneName;
            if (normalized == "moba2_y" || normalized == "moba2_s")
            {
                normalized = "moba2";
            }
            else if (normalized == "map1_y")
            {
                normalized = "map1";
            }
            else if (normalized == "moba_y")
            {
                normalized = "moba";
            }
            else if (normalized == "moba3_s" || normalized == "moba3_new_s")
            {
                normalized = "moba3_new";
            }

            try
            {
                if (HDSceneController.HDEnabled() && HDSceneController.HDPackageExists())
                {
                    string hdName = HDSceneController.GetHDSceneName(normalized);
                    if (!string.IsNullOrEmpty(hdName) && HDSceneController.IsHDScene(hdName))
                    {
                        return hdName;
                    }
                }
            }
            catch
            {
            }

            return normalized;
        }

        public static bool EnsureEmbeddedHdResources()
        {
            try
            {
                return HDSceneController.HDEnabled() && HDSceneController.HDPackageExists();
            }
            catch
            {
                return false;
            }
        }

        public static bool EnsureOnlineHdMapReady(int canonicalMapId)
        {
            if (canonicalMapId != 1901 && canonicalMapId != 1902 && canonicalMapId != 1913 && canonicalMapId != 1914)
            {
                return true;
            }
            bool ready = EnsureEmbeddedHdResources();
            if (!ready)
            {
                try
                {
                    WemobaLanNativeRoomUI.ShowToast("缺少高清地图资源包，无法开启联机对局");
                }
                catch
                {
                }
                return false;
            }
            return true;
        }

        public static void EnsureEffectPoolCaps()
        {
            int pic = GetPictureToggle();
            if (pic == 2)
            {
                // Low tier: reduced ceiling to save CPU/GPU while staying far above original 10/3 so projectiles are never dropped.
                V.MaxEffectInScene = 64;
                V.MaxEffectInScene2 = 96;
                V.MaxSingleEffectInScene = 16;
                V.MaxSingleEffectInScene2 = 24;
            }
            else if (pic == 0)
            {
                // Middle tier
                V.MaxEffectInScene = 80;
                V.MaxEffectInScene2 = 120;
                V.MaxSingleEffectInScene = 20;
                V.MaxSingleEffectInScene2 = 32;
            }
            else
            {
                // High (1) & HD (3)
                V.MaxEffectInScene = 128;
                V.MaxEffectInScene2 = 192;
                V.MaxSingleEffectInScene = 32;
                V.MaxSingleEffectInScene2 = 48;
            }
        }

        private static int ResolveUnityQualityLevelIndex(int pic)
        {
            string[] names = QualitySettings.names;
            if (names == null || names.Length == 0)
            {
                return -1;
            }
            string preferredA;
            string preferredB;
            int fallbackIdx;
            if (pic == 2)
            {
                preferredA = "fastest";
                preferredB = "fast";
                fallbackIdx = 0;
            }
            else if (pic == 0)
            {
                preferredA = "simple";
                preferredB = "fast";
                fallbackIdx = (names.Length > 2) ? (names.Length / 3) : 0;
            }
            else if (pic == 1)
            {
                preferredA = "beautiful";
                preferredB = "good";
                fallbackIdx = (names.Length > 2) ? (names.Length - 2) : (names.Length - 1);
            }
            else
            {
                preferredA = "fantastic";
                preferredB = "beautiful";
                fallbackIdx = names.Length - 1;
            }

            int idxB = -1;
            for (int i = 0; i < names.Length; i++)
            {
                if (string.IsNullOrEmpty(names[i])) continue;
                string lower = names[i].ToLower();
                if (lower == preferredA) return i;
                if (idxB < 0 && lower == preferredB) idxB = i;
            }
            if (idxB >= 0) return idxB;
            if (fallbackIdx < 0) fallbackIdx = 0;
            if (fallbackIdx >= names.Length) fallbackIdx = names.Length - 1;
            return fallbackIdx;
        }

        private static void ApplySafeUnityQualityProperties(int pic, bool inBattleScene)
        {
            // Never pass applyExpensiveChanges: true (nor call twice via LODManager.NotifyGlobalQuality):
            // applyExpensiveChanges: false applies Unity's non-destructive quality level properties
            // without destroying/recreating Android GLES surface/FBO -> zero black screen on rapid switching.
            try
            {
                int qIdx = ResolveUnityQualityLevelIndex(pic);
                if (qIdx >= 0)
                {
                    QualitySettings.SetQualityLevel(qIdx, false);
                }
                if (pic == 2)
                {
                    // Official LODManager floor is 210: game terrain/wall/bush shaders have minimum SubShader LOD 200;
                    // anything below 200 causes black terrain patches and missing walls/foliage.
                    Shader.globalMaximumLOD = 210;
                }
                else if (pic == 0)
                {
                    Shader.globalMaximumLOD = 250;
                }
                else if (pic == 1)
                {
                    Shader.globalMaximumLOD = 310;
                }
                else
                {
                    Shader.globalMaximumLOD = 600;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaGraphics] ApplySafeUnityQualityProperties failed: " + ex.Message);
            }
        }

        private static void ApplySafeDistort(LODManager lod, bool enableDistort, bool inBattleScene)
        {
            if (!inBattleScene)
            {
                return;
            }
            try
            {
                LOD_STATE want = enableDistort ? LOD_STATE.ENABLE : LOD_STATE.DISABLE;
                if (lod != null && lod.GetLod(LOD_TYPE.DISTORT) != want)
                {
                    // SetLod triggers NotifyDistort() exactly once when state actually changes.
                    lod.SetLod(LOD_TYPE.DISTORT, want);
                }
                if (!enableDistort && BattleCamera.Instance != null)
                {
                    Camera cam = BattleCamera.Instance.camera;
                    if (cam == null)
                    {
                        cam = BattleCamera.Instance.GetComponent(typeof(Camera)) as Camera;
                    }
                    if (cam != null && cam.targetTexture != null)
                    {
                        cam.targetTexture = null;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaGraphics] ApplySafeDistort failed: " + ex.Message);
            }
        }

        public static void ApplyGraphicsQuality(bool inBattleScene)
        {
            if (_applyingQuality)
            {
                return;
            }
            int pic = GetPictureToggle();
            float now = Time.realtimeSinceStartup;
            if (_lastAppliedPic == pic && _lastAppliedInBattle == inBattleScene &&
                (now - _lastQualityApplyRealtime) >= 0f && (now - _lastQualityApplyRealtime) < 0.25f)
            {
                return;
            }
            _applyingQuality = true;
            try
            {
                ApplySafeUnityQualityProperties(pic, inBattleScene);

                bool isLowOrMid = (pic == 2 || pic == 0);
                ActorDisplayCtrl.IsLowRoleModel = isLowOrMid;
                if (ResProxy.Res != null)
                {
                    ResProxy.Res.SetLOD(pic == 2 ? 2 : (pic == 0 ? 1 : 0));
                }

                LODManager lod = LODManager.Instance;
                if (lod != null)
                {
                    lod.mForceLOD = true;
                    LOD_STATE tierState = isLowOrMid ? LOD_STATE.DISABLE : LOD_STATE.ENABLE;
                    // Never touch GLOBAL_QUALITY_HIGH (triggers QualitySettings.SetQualityLevel(..., true))
                    // or SHADER_LOD_HIGH (handled directly above) or POSTEFFECT (RT leak in WeMobaPostProcessChain).
                    lod.SetLod(LOD_TYPE.CAM_R_TEX, tierState);
                    lod.SetLod(LOD_TYPE.MODEL_LOD, tierState);
                    lod.SetLod(LOD_TYPE.SCENE_EFFECT, tierState);
                    lod.SetLod(LOD_TYPE.EFFECT, tierState);
                    lod.SetLod(LOD_TYPE.SOUND_FAST_BUFF, tierState);
                    if (lod.GetLod(LOD_TYPE.POSTEFFECT) != LOD_STATE.DISABLE)
                    {
                        lod.SetLod(LOD_TYPE.POSTEFFECT, LOD_STATE.DISABLE);
                    }

                    if (inBattleScene)
                    {
                        SafeNotifySceneEffect();
                        ApplySafeDistort(lod, pic == 3, true);
                    }
                }

                EnsureEffectPoolCaps();

                if (inBattleScene)
                {
                    ApplyBattleSceneVisualTrim(pic);
                }
                else
                {
                    _cachedBattleSceneLod0 = null;
                    ClearTrimmedBattleVisualCaches();
                }

                _lastAppliedPic = pic;
                _lastAppliedInBattle = inBattleScene;
                _lastQualityApplyRealtime = now;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaGraphics] ApplyGraphicsQuality failed: " + ex);
            }
            finally
            {
                _applyingQuality = false;
            }
        }

        public static void ClearTrimmedBattleVisualCaches()
        {
            _trimmedGameObjects.Clear();
            _trimmedBehaviours.Clear();
            _trimmedColliders.Clear();
            _trimmedParticles.Clear();
            _trimmedRenderers.Clear();
        }

        private static void RestoreTrimmedBattleVisuals()
        {
            for (int i = 0; i < _trimmedGameObjects.Count; i++)
            {
                GameObject go = _trimmedGameObjects[i];
                if (go != null)
                {
                    try { go.SetActive(true); } catch { }
                }
            }
            _trimmedGameObjects.Clear();

            for (int i = 0; i < _trimmedBehaviours.Count; i++)
            {
                Behaviour b = _trimmedBehaviours[i];
                if (b != null)
                {
                    try { b.enabled = true; } catch { }
                }
            }
            _trimmedBehaviours.Clear();

            for (int i = 0; i < _trimmedColliders.Count; i++)
            {
                Collider c = _trimmedColliders[i];
                if (c != null)
                {
                    try { c.enabled = true; } catch { }
                }
            }
            _trimmedColliders.Clear();

            for (int i = 0; i < _trimmedParticles.Count; i++)
            {
                ParticleSystem ps = _trimmedParticles[i];
                if (ps != null)
                {
                    try { ps.Play(); } catch { }
                }
            }
            _trimmedParticles.Clear();

            for (int i = 0; i < _trimmedRenderers.Count; i++)
            {
                Renderer r = _trimmedRenderers[i];
                if (r != null)
                {
                    try { r.enabled = true; } catch { }
                }
            }
            _trimmedRenderers.Clear();
        }

        private static void ApplyBattleSceneVisualTrim(int pic)
        {
            RestoreTrimmedBattleVisuals();
            if (pic == 3)
            {
                return;
            }

            // 1. Hide ambient scene_lod0 decorations on Low (2) & Middle (0) ONLY on non-HD scenes.
            //    On HD-locked maps (CoreEntry.m_isInHDScene), scene_lod0 contains essential rock/wall/bush geometry.
            if ((pic == 2 || pic == 0) && !CoreEntry.m_isInHDScene)
            {
                try
                {
                    GameObject lod0 = _cachedBattleSceneLod0;
                    if (lod0 == null)
                    {
                        lod0 = GameObject.Find("scene/scene_lod0");
                        if (lod0 != null)
                        {
                            _cachedBattleSceneLod0 = lod0;
                        }
                    }
                    if (lod0 != null && lod0.activeSelf)
                    {
                        lod0.SetActive(false);
                        _trimmedGameObjects.Add(lod0);
                    }
                }
                catch
                {
                }
            }

            // 2. Disable up to 3,454 dynamic bending foliage scripts (and their pure-visual CapsuleColliders)
            //    on Low (2), Middle (0), and High (1). Never touches GrassTriggerObj or CtrlElement!
            try
            {
                UnityEngine.Object[] blends = UnityEngine.Object.FindObjectsOfType(typeof(TouchBlend));
                if (blends != null)
                {
                    for (int i = 0; i < blends.Length; i++)
                    {
                        TouchBlend tb = blends[i] as TouchBlend;
                        if (tb == null) continue;
                        if (tb.enabled)
                        {
                            tb.enabled = false;
                            _trimmedBehaviours.Add(tb);
                        }
                        GameObject go = tb.gameObject;
                        if (go != null &&
                            go.GetComponent(typeof(GrassTriggerObj)) == null &&
                            go.GetComponent(typeof(CtrlElement)) == null)
                        {
                            CapsuleCollider cap = go.GetComponent(typeof(CapsuleCollider)) as CapsuleCollider;
                            if (cap != null && cap.enabled)
                            {
                                cap.enabled = false;
                                _trimmedColliders.Add(cap);
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            // 3. Disable T4MPlantObjSC markers on Low (2) & Middle (0)
            if (pic == 2 || pic == 0)
            {
                try
                {
                    UnityEngine.Object[] plants = UnityEngine.Object.FindObjectsOfType(typeof(T4MPlantObjSC));
                    if (plants != null)
                    {
                        for (int i = 0; i < plants.Length; i++)
                        {
                            T4MPlantObjSC p = plants[i] as T4MPlantObjSC;
                            if (p != null && p.enabled)
                            {
                                p.enabled = false;
                                _trimmedBehaviours.Add(p);
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            // 4. On Low (2) only: pause purely ambient scene ParticleSystemUpdateControl nodes under scene hierarchy
            if (pic == 2)
            {
                try
                {
                    UnityEngine.Object[] psCtrls = UnityEngine.Object.FindObjectsOfType(typeof(ParticleSystemUpdateControl));
                    if (psCtrls != null)
                    {
                        for (int i = 0; i < psCtrls.Length; i++)
                        {
                            ParticleSystemUpdateControl ctrl = psCtrls[i] as ParticleSystemUpdateControl;
                            if (ctrl == null || ctrl.gameObject == null) continue;
                            if (!IsAmbientSceneDecorationNode(ctrl.transform)) continue;

                            if (ctrl.enabled)
                            {
                                ctrl.enabled = false;
                                _trimmedBehaviours.Add(ctrl);
                            }
                            ParticleSystem ps = ctrl.GetComponent(typeof(ParticleSystem)) as ParticleSystem;
                            if (ps != null && !ps.isPaused)
                            {
                                ps.Pause();
                                _trimmedParticles.Add(ps);
                            }
                            Renderer psRen = ctrl.GetComponent(typeof(Renderer)) as Renderer;
                            if (psRen != null && psRen.enabled)
                            {
                                psRen.enabled = false;
                                _trimmedRenderers.Add(psRen);
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }

        private static bool IsAmbientSceneDecorationNode(Transform tr)
        {
            if (tr == null) return false;
            bool underScene = false;
            Transform cur = tr;
            int depth = 0;
            while (cur != null && depth < 16)
            {
                string n = cur.name;
                if (!string.IsNullOrEmpty(n))
                {
                    string low = n.ToLowerInvariant();
                    if (low.IndexOf("hero", StringComparison.Ordinal) >= 0 ||
                        low.IndexOf("actor", StringComparison.Ordinal) >= 0 ||
                        low.IndexOf("tower", StringComparison.Ordinal) >= 0 ||
                        low.IndexOf("crystal", StringComparison.Ordinal) >= 0 ||
                        low.IndexOf("fountain", StringComparison.Ordinal) >= 0 ||
                        low.IndexOf("buff", StringComparison.Ordinal) >= 0 ||
                        low.IndexOf("skill", StringComparison.Ordinal) >= 0 ||
                        low.IndexOf("boss", StringComparison.Ordinal) >= 0)
                    {
                        return false;
                    }
                    if (low == "scene" || low.StartsWith("scene_", StringComparison.Ordinal) ||
                        low.StartsWith("moba", StringComparison.Ordinal))
                    {
                        underScene = true;
                    }
                }
                cur = cur.parent;
                depth++;
            }
            return underScene;
        }
    }
}
