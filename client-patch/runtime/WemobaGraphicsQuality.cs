using System;
using System.Collections.Generic;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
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
        private static string _normalBattleScene, _visualBattleScene;

        private static bool _frameRateLoaded = false;
        private static int _cachedFrameRate = (int)SystemSetingsConstant.FrameRateType.eFrame60;

        private static bool _applyingQuality = false;
        // v19 mainData starts on Fantastic. Reapplying it rebuilds Android's surface.
        private static int _unityLevel = 1;
        private static bool _bootQualityApplied;
        private static bool _pendingVisuals;
        private static bool _notifyVisuals;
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
                if ((clean == 1 || clean == 3) && WemobaBattleRenderGuard.HasDirectCamera)
                    _notifyVisuals = true;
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
            if (!_applyingQuality && IsInBattleScene())
                WemobaBattleMapTheme.ApplyBattleFilterIfNeeded();
            try
            {
                // Patched NotifySceneEffect also runs at FinishBattleAll. Never destroy
                // or deactivate a scene subtree, even during HD flag transitions.
                Messenger.Broadcast("LodSceneEffect");
                if (_sceneRoot == null && !_applyingQuality && IsInBattleScene())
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
            _normalBattleScene = _visualBattleScene = null;
            _localDriverPending = local;
        }

        internal static string NormalizeMapName(string name)
        {
            switch (name)
            {
                case "moba2_y": case "moba2_s": return "moba2";
                case "moba_y": return "moba";
                case "map1_y": case "map1_s": return "map1";
                case "moba3_s": case "moba3_new_s": case "moba3_new_y": return "moba3_new";
                case "moba5_s": case "moba5_y": return "moba5";
                default: return HDSceneController.GetNormalSceneName(name);
            }
        }

        private static bool CanUseNormal(string normal)
        {
            if (normal != "moba3_new" && normal != "moba5" && normal != "map1")
                return false;
            return Application.CanStreamedLevelBeLoaded(normal);
        }

        internal static void SelectBattleScene(Battle battle, bool classicBound)
        {
            bool local = _localDriverPending;
            SetLocalDriverPending(false);
            bool network = LanHooks.ShouldUseAuthoritativeNav() || HasNetworkOrReplayContext();
            string normal = LanHooks.ResolveLogicMapFileName(battle.CreationParams.stageParams.stageName);
            if (WemobaAuthNavData.Resolve(normal) == null) return;
            // Classic and duel preferences belong to the scene, independent of driver creation order.
            if (normal != "moba2" && normal != "map1" && !network &&
                (!local || (!(battle is PVCMobaBattle) && !(battle is PVPMobaBattle)))) return;
            if (normal == "moba2" && LanHooks.ShouldUseAuthoritativeNav() && !classicBound)
                throw new InvalidOperationException("Missing classicmap binding for 1901");
            string visual = WemobaBattleMapTheme.BuiltIn(normal);
            if (visual == null)
            {
                bool allowSD = network || normal == "moba3_new";
                visual = allowSD && GetPictureToggle() != 3 && CanUseNormal(normal)
                    ? normal : DefaultScene(normal);
            }
            _normalBattleScene = normal;
            _visualBattleScene = visual;
            WemobaBattleMapTheme.Freeze(normal, visual);
            Debug.Log("[WemobaGraphics] stage=" + normal + " visual=" + visual);
        }

        public static string ResolveBattleSceneName(string sceneName)
        {
            string normalized = LanHooks.ResolveLogicMapFileName(sceneName);
            if (string.IsNullOrEmpty(normalized)) return sceneName;
            return normalized == _normalBattleScene ? _visualBattleScene : DefaultScene(normalized);
        }

        private static string DefaultScene(string normalized)
        {
            if (EnsureEmbeddedHdResources())
            {
                string hd = HDSceneController.GetHDSceneName(normalized);
                if (HDSceneController.IsHDScene(hd)) return hd;
            }
            return normalized;
        }

        public static bool EnsureEmbeddedHdResources()
        {
            return HDSceneController.HDEnabled() && HDSceneController.HDPackageExists();
        }

        public static bool EnsureOnlineHdMapReady(int canonicalMapId)
        {
            if (canonicalMapId != 1901 && canonicalMapId != 1902 && canonicalMapId != 1913 && canonicalMapId != 1914)
            {
                return true;
            }
            string normal = canonicalMapId == 1901 ? "moba2" : canonicalMapId == 1913 ? "moba5" : "moba3_new";
            // Preflight precedes Battle.OnInit. Check that the shipped WMAP
            // can actually be loaded before waiving the HD package requirement.
            if (canonicalMapId == 1901 && WemobaBattleMapTheme.BuiltIn(normal) != null)
            {
                try { return WemobaAuthNavData.Load(normal).Name == "classicmap"; }
                catch (System.IO.IOException e)
                {
                    Debug.LogError("[WemobaGraphics] classic WMAP " + e.Message);
                    return false;
                }
            }
            if (GetPictureToggle() != 3 && CanUseNormal(normal)) return true;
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
                V.MaxEffectInScene = 24;
                V.MaxEffectInScene2 = 36;
                V.MaxSingleEffectInScene = 10;
                V.MaxSingleEffectInScene2 = 16;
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
                        QualitySettings.SetQualityLevel(i, false);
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
                    ResetUnits();
                    ClearTrimmedBattleVisualCaches();
                    ApplyLoadingQuality(pic);
                    Debug.Log("[WemobaGraphics] battle picture=" + pic + " qualityIndex=" + _unityLevel +
                              " localScene=" + (_normalBattleScene ?? "default"));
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

            _sceneRoot = null;
            _visibleTier = -1;
        }

        // Only reviewed decorative names. Keep the original scene hierarchy and physics intact.
        private static readonly string[] PowerOnly = {
            "Light_tree_003_pre", "light_tree_02a_pre", "light_tree_02b_pre",
            "HD_xiaoguaidian02_e_pre", "HD_object03_c_pre", "HD_Object_zhanlan_02b_pre",
            "HD_Object_zhanlan_02a_pre", "HD_Object_zhanlan_02c_pre", "dark_rock_01b_pre",
            "HD_xiaoguaidian01_b1_pre", "HD_xiaoguaidian01_a1_pre", "Forest_building_chair_pre",
            "dark_bone_01e_pre", "dark_bone_01d_pre", "HD_Stone_ed_001_A_pre",
            "Forest_grass_017_c_pre", "Forest_object_015_c_pre", "Forest_object_015_d_pre"
        };

        private static bool Protected(Transform node, Transform root)
        {
            for (; node != null && node != root; node = node.parent)
            {
                string n = node.name;
                if (n.StartsWith("caocong", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("Dark_grass_017", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("byg_plant_grass001_pre", StringComparison.OrdinalIgnoreCase) ||
                    n.IndexOf("water", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("spring", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("tower", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("crystal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("terrain", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static int DetailIndex(string name)
        {
            if (name == "Light_bush_006_a_a_pre" || name == "dds_plant_frutex004_pre" ||
                name == "wzg_plant_grass003_pre" || name == "Forest_tree_016_leaf2_pre" ||
                name == "Forest_tree_016_leaf_pre" || name == "light_grass_06a_pre" ||
                name == "lotus_leaf_001_a_pre") return 1;
            for (int i = 0; i < PowerOnly.Length; ++i)
                if (name == PowerOnly[i]) return 0;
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
            IndexMeshes(root.transform.Find("GrassVertexColor"));
            IndexMeshes(root.transform.Find("scene_lod0"));
            IndexEffects(root.transform.Find("scene_lod0/Effect"));
            IndexEffects(root.transform.Find("Mesh_GPR/scene_lod0/Effect"));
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
                int index = DetailIndex(r.name);
                if (index >= 0 && !Protected(r.transform, parent)) _details[index].Items.Add(r);
            }
        }

        private static void IndexEffects(Transform fx)
        {
            if (fx == null) return;
            Component[] items = fx.gameObject.GetComponentsInChildren(typeof(Renderer), true);
            for (int i = 0; i < items.Length; ++i)
            {
                Renderer r = items[i] as Renderer;
                if (r == null || Protected(r.transform, fx)) continue;
                if (r is MeshRenderer)
                {
                    Material mat = r.sharedMaterial;
                    if (mat == null || mat.shader == null) continue;
                    string shader = mat.shader.name;
                    if (shader.IndexOf("water", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (mat.renderQueue < 3000 && shader.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) < 0 &&
                        shader.IndexOf("Alpha Blend", StringComparison.OrdinalIgnoreCase) < 0) continue;
                }
                else if (!(r is ParticleSystemRenderer)) continue;
                _details[1].Items.Add(r);
            }
        }

        private static ShadowMeshCombineHelper _pausedShadow;
        private static Renderer _hiddenShadow;

        private static void Shadows(bool reduce)
        {
            if (!reduce && object.ReferenceEquals(_pausedShadow, null)) return;
            ShadowMeshCombineHelper helper = ShadowMeshCombineHelper.instace;
            if (!reduce)
            {
                if (_hiddenShadow != null) _hiddenShadow.enabled = true;
                if (_pausedShadow != null && _pausedShadow == helper && BattleCamera.Instance != null &&
                    BattleCamera.Instance.eventProxy != null && BattleCamera.Instance.isActiveAndEnabled)
                    _pausedShadow.enabled = true;
                _pausedShadow = null;
                _hiddenShadow = null;
                return;
            }
            if (helper == null || !helper.enabled || BattleCamera.Instance == null ||
                BattleCamera.Instance.eventProxy == null) return;
            Renderer r = helper.GetComponent(typeof(MeshRenderer)) as Renderer;
            if (r == null) return;
            helper.enabled = false; // OnDisable unregisters MyPreRender from the battle camera.
            _pausedShadow = helper;
            if (r.enabled)
            {
                _hiddenShadow = r;
                r.enabled = false;
            }
        }

        private struct Skin
        {
            internal SkinnedMeshRenderer Renderer;
            internal SkinQuality Quality;
            internal bool Offscreen;
        }
        private static readonly Dictionary<int, Skin> Skins = new Dictionary<int, Skin>(128);
        private static int _nextSkinFrame;

        private static void RestoreSkins()
        {
            foreach (KeyValuePair<int, Skin> pair in Skins)
            {
                Skin skin = pair.Value;
                if (skin.Renderer == null) continue;
                skin.Renderer.quality = skin.Quality;
                skin.Renderer.updateWhenOffscreen = skin.Offscreen;
            }
            Skins.Clear();
        }

        private static void ReduceSkins(BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> actors = team.Members;
            for (int i = 0; i < actors.Count; ++i)
            {
                BattleActor actor = actors[i];
                if (actor == null || actor.ActorType < 0 || actor.ActorType > 3 || actor.behavior == null ||
                    actor.behavior.actorMovement == null) continue;
                ActorEffectCtrl effects = actor.behavior.actorMovement.actorEffect;
                Renderer[] parts = effects == null ? null : effects.CachedRenderers;
                if (parts == null) continue;
                SkinQuality quality = actor.ActorType == 0 ? SkinQuality.Bone2 : SkinQuality.Bone1;
                for (int j = 0; j < parts.Length; ++j)
                {
                    SkinnedMeshRenderer r = parts[j] as SkinnedMeshRenderer;
                    if (r == null) continue;
                    int id = r.GetInstanceID();
                    Skin old;
                    if (!Skins.TryGetValue(id, out old) || old.Renderer != r)
                        Skins[id] = new Skin { Renderer = r, Quality = r.quality, Offscreen = r.updateWhenOffscreen };
                    if (r.quality != quality) r.quality = quality;
                    if (r.updateWhenOffscreen) r.updateWhenOffscreen = false;
                }
            }
        }

        internal static void EndBattleVisuals()
        {
            WemobaBattleMapTheme.CleanupBattleTheme();
            _normalBattleScene = _visualBattleScene = null;
            _pendingVisuals = _notifyVisuals = false;
            ResetUnits();
            ClearTrimmedBattleVisualCaches();
            WemobaEffectSanitizer.ResetMatchTransientState();
            WemobaBattleRenderGuard.ResetMatch();
        }

        private static void ResetUnits()
        {
            Shadows(false);
            RestoreSkins();
            WemobaEffectSanitizer.RestoreEmission();
            WemobaHudPerf.Reset();
            _nextSkinFrame = 0;
        }

        private static void TickUnits(int pic)
        {
            Shadows(pic == 2 || pic == 0);
            if (pic != 2)
            {
                if (Skins.Count != 0) RestoreSkins();
                WemobaEffectSanitizer.RestoreEmission();
                return;
            }
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null || (!_pendingVisuals && Time.frameCount < _nextSkinFrame)) return;
            _nextSkinFrame = Time.frameCount + 24;
            ReduceSkins(battle.BlueTeam);
            ReduceSkins(battle.RedTeam);
            ReduceSkins(battle.WhiteTeam);
        }

        internal static void TickBattleVisuals()
        {
            if (_applyingQuality) return;
            int pic = GetPictureToggle();
            WemobaBattleMapTheme.ApplyBattleFilterIfNeeded();
            WemobaBattleMapTheme.OnGraphicsQualityChanged(pic);
            if (BattleCamera.Instance != null) WemobaBattleMapTheme.TickSnow(BattleCamera.Instance.camera);
            TickUnits(pic);
            if (!_pendingVisuals)
            {
                WemobaHudPerf.Tick(pic);
                return;
            }
            _pendingVisuals = false;
            _applyingQuality = true;
            try
            {
                ApplyRenderSettings(pic, false);
                bool applied = WemobaBattleRenderGuard.ApplyCameraQuality(BattleCamera.Instance);
                WemobaBattleRenderGuard.RequestCheck("quality");
                if (IsInBattleScene())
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
                        _visibleTier = tier;
                    }
                }
                if (_notifyVisuals)
                {
                    _notifyVisuals = false;
                    if ((pic == 1 || pic == 3) && WemobaBattleRenderGuard.HasDirectCamera)
                        WemobaLanNativeRoomUI.ShowToast("清晰/超清后处理下局生效，已加载模型和地图下局更新");
                    else WemobaLanNativeRoomUI.ShowToast("「" + GetPictureTierDisplayName(pic) +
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
            WemobaHudPerf.Tick(pic);
        }
    }
}
