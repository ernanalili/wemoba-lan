using System;
using System.Collections.Generic;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    // Shared HD navigation for LAN and replays. Only a confirmed local PVC
    // driver may opt into the matching built-in scene before ChangeScene.
    public static class WemobaGraphicsQuality
    {
        private const string PrefPictureToggleKey = "Wemoba_PictureToggle_v1";
        private const string PrefFrameRateKey = "Wemoba_FrameRate_v1";

        // PictureToggle values (matching original SystemSetingsCtrl.PictureLevel):
        //   2 = Low (省电), 0 = Middle (流畅), 1 = High (清晰), 3 = HD (超清, default)
        private static bool _pictureToggleLoaded = false;
        private static int _cachedPictureToggle = 3;

        private static bool _pendingHDSelection;
        private static bool _localDriverPending;
        private static string _offlineScene;

        private static bool _frameRateLoaded = false;
        private static int _cachedFrameRate = (int)SystemSetingsConstant.FrameRateType.eFrame60;

        private static bool _applyingQuality = false;
        // v19 mainData starts on Fantastic. Reapplying it rebuilds Android's surface.
        private static int _unityLevel = 1;
        private static bool _bootQualityApplied;
        private static bool _pendingVisuals;
        private static bool _notifyVisuals;
        private static Component[] _touchPlants;
        private static readonly List<TouchBlend> _pausedPlants = new List<TouchBlend>();
        private static GameObject _sceneRoot;
        private static int _visibleTier = -1;

        // Each group is hidden at or below its index. Only restore renderers disabled by us.
        private sealed class DetailGroup
        {
            internal readonly List<Renderer> Items = new List<Renderer>();
            private readonly List<Renderer> hidden = new List<Renderer>();

            internal void SetVisible(bool visible)
            {
                List<Renderer> source = visible ? hidden : Items;
                for (int i = 0; i < source.Count; ++i)
                {
                    Renderer r = source[i];
                    if (r == null || r.enabled == visible) continue;
                    r.enabled = visible;
                    if (!visible) hidden.Add(r);
                }
                if (visible) hidden.Clear();
            }
        }

        private static readonly DetailGroup[] _details = new DetailGroup[3];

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
            // UpdateCallBack.OnSuccess also writes 3 after a resource update.
            // Only OnPic immediately follows its setter with the patched 20141 prompt.
            _pendingHDSelection = val == 3 && GetPictureToggle() != 3;
            if (!_pendingHDSelection) CommitPictureToggle(SanitizePictureToggle(val));
        }

        private static void CommitPictureToggle(int clean)
        {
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

            // Coalesce UI clicks. Never enter the scene-load path from a settings setter.
            if (IsInBattleScene())
            {
                _pendingVisuals = true;
            }
            else
            {
                ApplyGraphicsQuality(false);
            }
        }

        public static void OnPictureTogglePromptIntercept()
        {
            try
            {
                if (_pendingHDSelection)
                {
                    _pendingHDSelection = false;
                    CommitPictureToggle(3);
                }
                int pic = GetPictureToggle();
                Debug.Log("[WemobaGraphics] OnPic=" + pic + " battle=" + IsInBattleScene());
                string tierName = GetPictureTierDisplayName(pic);
                if (IsInBattleScene())
                {
                    _notifyVisuals = true;
                    _pendingVisuals = true;
                }
                else
                {
                    WemobaLanNativeRoomUI.ShowToast("已切换至「" + tierName + "」画质（已保存，进战时应用完整画质）");
                }
            }
            catch
            {
            }
        }

        public static void SafeNotifySceneEffect()
        {
            WemobaBattleRenderGuard.RequestCheck("scene");
            try
            {
                // Patched NotifySceneEffect also runs at FinishBattleAll. Never destroy
                // or deactivate a scene subtree, even during HD flag transitions.
                Messenger.Broadcast("LodSceneEffect");
                if ((CoreEntry.m_isInHDScene || _offlineScene != null) && _sceneRoot == null && !_applyingQuality)
                {
                    // FinishBattleAll runs after LoadLevelAsync. Pay the one-time scan
                    // under loading even for HD, so a later UI click just toggles renderers.
                    GameObject root = GameObject.Find("scene");
                    if (root != null)
                    {
                        IndexDetails(root);
                        _pendingVisuals = true;
                    }
                }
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
            // InitSettings may be called again after a settings migration.
            return GetPictureToggle();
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

        private static bool HasNetworkOrReplayContext()
        {
            return WemobaLanSession.IsOnlineGame || WemobaLanSession.IsOnlineRoom ||
                   WemobaLanSession.IsReplayMode || WemobaLanSession.ActiveReplayCtrl != null ||
                   WemobaLanSession.CurrentMatchInit != null || WemobaLanSession.CurrentRoom != null ||
                   WemobaLanSession.IsBattleStarted;
        }

        internal static void SetLocalDriverPending(bool local)
        {
            _offlineScene = null;
            _localDriverPending = local;
        }

        internal static void SelectBattleScene(Battle battle)
        {
            bool local = _localDriverPending;
            SetLocalDriverPending(false);
            if (!local || !(battle is PVCMobaBattle) || HasNetworkOrReplayContext() ||
                GetPictureToggle() == 3) return;
            try
            {
                // InitMap runs before the driver is known. Keep its canonical stage
                // for MeshMapMgr and spawners, which both normalize HD names.
                // ChangeScene calls the resolver again after Battle.OnInit.
                BattleStageCreationParams stage = battle.CreationParams.stageParams;
                string normal = HDSceneController.GetNormalSceneName(stage.stageName);
                if (normal != "moba2" && normal != "moba3_new") return;
                if (stage.stageID == 1913 || !Application.CanStreamedLevelBeLoaded(normal)) return;
                _offlineScene = normal;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaGraphics] Local scene unavailable: " + ex.Message);
            }
        }

        public static string ResolveBattleSceneName(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName))
            {
                return sceneName;
            }

            string normalized = sceneName;
            // moba2_y has moba2 grid bounds but its navigation and grass are in big-map space.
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
                // Freeze the scene for the entire battle. UI changes only affect the next load.
                if (_offlineScene != null && !HasNetworkOrReplayContext() &&
                    HDSceneController.GetNormalSceneName(normalized) == _offlineScene)
                    return _offlineScene;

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
                // Low tier: leave headroom above the stock pool for projectiles.
                V.MaxEffectInScene = 32;
                V.MaxEffectInScene2 = 48;
                V.MaxSingleEffectInScene = 16;
                V.MaxSingleEffectInScene2 = 24;
            }
            else if (pic == 0)
            {
                // Middle tier
                V.MaxEffectInScene = 48;
                V.MaxEffectInScene2 = 72;
                V.MaxSingleEffectInScene = 20;
                V.MaxSingleEffectInScene2 = 32;
            }
            else
            {
                // High (1) & HD (3)
                V.MaxEffectInScene = pic == 3 ? 88 : 68;
                V.MaxEffectInScene2 = pic == 3 ? 128 : 100;
                V.MaxSingleEffectInScene = 32;
                V.MaxSingleEffectInScene2 = 48;
            }
        }

        // Battle.OnInit precedes BattleCreator.BeginCreateBattleStage / ChangeScene.
        // Commit expensive settings here, before scene textures and cameras are created.
        private static void ApplyLoadingQuality(int pic)
        {
            string target = pic == 2 || pic == 0 ? "Fastest" : "Fantastic";
            try
            {
                string[] names = QualitySettings.names;
                for (int i = 0; names != null && i < names.Length; ++i)
                {
                    if (names[i] != target) continue;
                    if (_unityLevel != i)
                    {
                        // Avoid MSAA changes that can recreate the Android EGLSurface.
                        QualitySettings.SetQualityLevel(i, Application.platform != RuntimePlatform.Android);
                        _unityLevel = i;
                    }
                    return;
                }
                Debug.LogWarning("[WemobaGraphics] Missing quality level " + target);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaGraphics] Loading quality failed: " + ex.Message);
            }
        }

        private static void ApplyRenderSettings(int pic, bool loading)
        {
            bool reduced = pic == 2 || pic == 0;
            LOD_STATE state = reduced ? LOD_STATE.DISABLE : LOD_STATE.ENABLE;
            // HD terrain needs LOD >= 200. Match the two original shader ceilings.
            Shader.globalMaximumLOD = reduced ? 210 : 310;
            ActorDisplayCtrl.IsLowRoleModel = reduced;
            ResPoolForNc.useShrink = pic == 2;
            LODManager lod = LODManager.Instance;
            if (lod != null)
            {
                lod.mForceLOD = true;
                if (loading)
                {
                    // Leave all camera targets exclusively under their owners' control.
                    lod.SetLod(LOD_TYPE.POSTEFFECT, LOD_STATE.DISABLE);
                    lod.SetLod(LOD_TYPE.CAM_R_TEX, state);
                    lod.SetLod(LOD_TYPE.DISTORT, pic == 3 ? LOD_STATE.ENABLE : LOD_STATE.DISABLE);
                }
                lod.SetLod(LOD_TYPE.UIPANEL_INTERVAL, state);
                lod.SetLod(LOD_TYPE.MODEL_LOD, state);
                lod.SetLod(LOD_TYPE.SCENE_EFFECT, state);
                lod.SetLod(LOD_TYPE.EFFECT, state);
                lod.SetLod(LOD_TYPE.SOUND_FAST_BUFF, state);
            }
            // NotifyEffect writes 1 for BOTH reduced tiers. Extreme must be written last.
            if (ResProxy.Res != null)
                ResProxy.Res.SetLOD(pic == 2 ? 2 : (pic == 0 ? 1 : 0));
            EnsureEffectPoolCaps();
        }

        public static void ApplyGraphicsQuality(bool inBattleScene)
        {
            if (_applyingQuality) return;
            _applyingQuality = true;
            try
            {
                int pic = GetPictureToggle();
                if (!_bootQualityApplied)
                {
                    _bootQualityApplied = true;
                    if (!inBattleScene && (pic == 0 || pic == 2) && !IsInBattleScene())
                        ApplyLoadingQuality(pic);
                }
                if (inBattleScene)
                {
                    ClearTrimmedBattleVisualCaches();
                    ApplyLoadingQuality(pic);
                    Debug.Log("[WemobaGraphics] battle picture=" + pic + " qualityIndex=" + _unityLevel +
                              " localScene=" + (_offlineScene ?? "default"));
                    // The new scene does not exist yet. Index it from BattleCamera.LateUpdate.
                    _notifyVisuals = false;
                    _pendingVisuals = true;
                }
                ApplyRenderSettings(pic, inBattleScene);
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
            for (int i = 0; i < _details.Length; ++i)
            {
                if (_details[i] != null) _details[i].SetVisible(true);
                _details[i] = null;
            }
            SetPlantUpdates(true);
            _touchPlants = null;
            _sceneRoot = null;
            _visibleTier = -1;
        }

        // TouchBlend.Update only animates material parameters. Disabled behaviours
        // can still receive Unity trigger events. Never alter their colliders or
        // TouchListener, or reset the material/state owned by the script.
        private static void SetPlantUpdates(bool enabled)
        {
            if (enabled)
            {
                for (int i = 0; i < _pausedPlants.Count; ++i)
                    if (_pausedPlants[i] != null) _pausedPlants[i].enabled = true;
                _pausedPlants.Clear();
            }
            else if (_touchPlants != null && _pausedPlants.Count == 0)
            {
                for (int i = 0; i < _touchPlants.Length; ++i)
                {
                    TouchBlend plant = _touchPlants[i] as TouchBlend;
                    if (plant == null || !plant.enabled) continue;
                    plant.enabled = false;
                    _pausedPlants.Add(plant);
                }
            }
        }

        // v19 maps: only individual decorative meshes under Mesh_GPR and
        // GrassVertexColor. Exclude concealment grass (Dark_grass_017), bushes,
        // stones, terrain and all colliders, including TouchBlend capsules.
        private static int DetailIndex(string name)
        {
            if (name.StartsWith("light_vine_", StringComparison.Ordinal) ||
                name.StartsWith("wzg_Plant07", StringComparison.Ordinal)) return 2;
            // byg_plant_grass001_pre is the concealment mesh under Mesh_GPR/caocong.
            if (name.StartsWith("byg_plant_grass002", StringComparison.Ordinal) ||
                name.StartsWith("byg_plant_grass003", StringComparison.Ordinal) ||
                name.StartsWith("ngg_plant_grass", StringComparison.Ordinal)) return 1;
            if (name.StartsWith("Forest_grass_09_b_pre", StringComparison.Ordinal) ||
                name.StartsWith("Forest_grass_010_c", StringComparison.Ordinal) ||
                name.StartsWith("Forest_grass_01_b_pre", StringComparison.Ordinal) ||
                name.StartsWith("Forest_grass_02_pre", StringComparison.Ordinal) ||
                name.StartsWith("HD_grass_t_01_pre", StringComparison.Ordinal)) return 0;
            return -1;
        }

        private static void IndexDetails(GameObject root)
        {
            ClearTrimmedBattleVisualCaches();
            for (int i = 0; i < _details.Length; ++i) _details[i] = new DetailGroup();
            IndexMeshes(root.transform.Find("Mesh_GPR"));
            Transform grass = root.transform.Find("GrassVertexColor");
            IndexMeshes(grass);
            if (grass != null && _offlineScene == null)
                _touchPlants = grass.gameObject.GetComponentsInChildren(typeof(TouchBlend), true);

            // moba_HD and moba3_HD place their ambient particles at different depths.
            Transform fx = root.transform.Find("scene_lod0/Effect");
            if (fx == null) fx = root.transform.Find("Mesh_GPR/scene_lod0/Effect");
            if (fx != null)
            {
                if (_offlineScene != null)
                {
                    // Baked decorative fire/water planes in the normal maps.
                    Component[] planes = fx.gameObject.GetComponentsInChildren(typeof(MeshRenderer), true);
                    for (int i = 0; i < planes.Length; ++i)
                    {
                        Renderer plane = planes[i] as Renderer;
                        if (plane != null && (plane.name == "FXMakerNewPlanePrefab" || plane.name == "flare 24"))
                            _details[0].Items.Add(plane);
                    }
                }
                Component[] particles = fx.gameObject.GetComponentsInChildren(typeof(ParticleSystem), true);
                for (int i = 0; i < particles.Length; ++i)
                {
                    Renderer r = particles[i].GetComponent(typeof(Renderer)) as Renderer;
                    if (r != null) _details[1].Items.Add(r);
                }
            }
            _sceneRoot = root;
            Debug.Log("[WemobaGraphics] scene details=" + _details[0].Items.Count + "/" +
                      _details[1].Items.Count + "/" + _details[2].Items.Count);
        }

        private static void IndexMeshes(Transform parent)
        {
            if (parent == null) return;
            Component[] items = parent.gameObject.GetComponentsInChildren(typeof(MeshRenderer), true);
            for (int i = 0; i < items.Length; ++i)
            {
                Renderer r = items[i] as Renderer;
                if (r == null) continue;
                string name = r.name;
                int index = DetailIndex(name);
                // These exact HD mesh nodes contain only Transform/MeshFilter/
                // MeshRenderer in all three bundles. Leave the trees themselves.
                if (_offlineScene == null && index < 0)
                {
                    if (name == "light_grass_06a_pre" || name == "lotus_leaf_001_a_pre") index = 1;
                    else if (name == "Forest_tree_016_leaf2_pre" || name == "Forest_tree_016_leaf_pre") index = 0;
                }
                if (index >= 0) _details[index].Items.Add(r);
            }
        }

        internal static void TickBattleVisuals()
        {
            if (!_pendingVisuals || _applyingQuality) return;
            _pendingVisuals = false;
            _applyingQuality = true;
            try
            {
                int pic = GetPictureToggle();
                ApplyRenderSettings(pic, false);
                bool applied = WemobaBattleRenderGuard.ApplyCameraQuality(BattleCamera.Instance);
                WemobaBattleRenderGuard.RequestCheck("quality");
                if (CoreEntry.m_isInHDScene || _offlineScene != null)
                {
                    int tier = pic == 2 ? 0 : (pic == 0 ? 1 : (pic == 1 ? 2 : 3));
                    if (_sceneRoot == null && tier != 3)
                    {
                        GameObject root = GameObject.Find("scene");
                        if (root != null) IndexDetails(root);
                        else applied = false;
                    }
                    if (_sceneRoot != null && _visibleTier != tier)
                    {
                        for (int i = 0; i < _details.Length; ++i)
                            _details[i].SetVisible(tier > i);
                        SetPlantUpdates(tier >= 2);
                        _visibleTier = tier;
                    }
                }
                if (_notifyVisuals)
                {
                    _notifyVisuals = false;
                    WemobaLanNativeRoomUI.ShowToast("「" + GetPictureTierDisplayName(pic) +
                        (applied ? "」渲染设置已生效，已加载资源保持不变" : "」已保存，部分渲染设置下局生效"));
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaGraphics] Battle visuals failed: " + ex);
            }
            finally
            {
                _applyingQuality = false;
            }
        }
    }
}
