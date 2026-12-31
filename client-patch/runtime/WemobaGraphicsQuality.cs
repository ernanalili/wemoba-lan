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
        private const string PrefCharOutlineKey = "Wemoba_CharOutline_v1";

        // PictureToggle values (matching original SystemSetingsCtrl.PictureLevel):
        //   2 = Low (省电), 0 = Middle (流畅), 1 = High (清晰), 3 = 高清 (SD, default), 4 = HD
        private static bool _pictureToggleLoaded = false;
        private static int _cachedPictureToggle = 3;

        private static int _pendingPicture = -1;
        private static string _normalBattleScene, _visualBattleScene;

        private static bool _frameRateLoaded = false;
        private static int _cachedFrameRate = (int)SystemSetingsConstant.FrameRateType.eFrame60;

        private static bool _charOutlineLoaded = false;
        private static bool _cachedCharOutline = true;
        private static bool _outlineDirty = false;
        private static int _nextOutlineFrame = 0;
        private static Shader _noOutlineOpaque;
        private static Shader _noOutlineTransparent;
        private static readonly Dictionary<int, OutlineBackup> _outlineBackups = new Dictionary<int, OutlineBackup>(64);

        private struct OutlineBackup
        {
            internal Material Mat;
            internal Shader OrigShader;
            internal bool HasSize;
            internal float OrigSize;
        }

        public static bool IsCharOutlineEnabled()
        {
            if (!_charOutlineLoaded)
            {
                _cachedCharOutline = PlayerPrefs.GetInt(PrefCharOutlineKey, 1) != 0;
                _charOutlineLoaded = true;
            }
            return _cachedCharOutline;
        }

        public static void SetCharOutlineEnabled(bool enabled)
        {
            _charOutlineLoaded = true;
            _cachedCharOutline = enabled;
            try
            {
                PlayerPrefs.SetInt(PrefCharOutlineKey, enabled ? 1 : 0);
                PlayerPrefs.Save();
            }
            catch
            {
            }
            _outlineDirty = true;
            _nextOutlineFrame = 0;
        }

        private static void RestoreOutlines()
        {
            if (_outlineBackups.Count == 0) return;
            foreach (KeyValuePair<int, OutlineBackup> kv in _outlineBackups)
            {
                OutlineBackup b = kv.Value;
                if (b.Mat == null) continue;
                if (b.OrigShader != null && b.Mat.shader != b.OrigShader)
                    b.Mat.shader = b.OrigShader;
                if (b.HasSize && b.Mat.HasProperty("_OutLightSize"))
                    b.Mat.SetFloat("_OutLightSize", b.OrigSize);
            }
            _outlineBackups.Clear();
        }

        private static void ApplyOutlineToRenderer(Renderer r)
        {
            if (r == null) return;
            Material[] mats = r.sharedMaterials;
            if (mats == null) return;
            for (int i = 0; i < mats.Length; ++i)
            {
                Material m = mats[i];
                if (m == null || m.shader == null) continue;
                string sn = m.shader.name;
                Shader target = null;
                if (sn == "Moba/Charater-Low Quality")
                {
                    if (_noOutlineOpaque == null) _noOutlineOpaque = Shader.Find("Moba/Charater-Low Quality-NoOutLine");
                    target = _noOutlineOpaque;
                }
                else if (sn == "Moba/Charater-Low Quality-Transparent")
                {
                    if (_noOutlineTransparent == null) _noOutlineTransparent = Shader.Find("Moba/Charater-Low Quality-Transparent-NoOutLine");
                    target = _noOutlineTransparent;
                }
                bool hasSize = m.HasProperty("_OutLightSize");
                if (target == null && !hasSize) continue;
                int id = m.GetInstanceID();
                if (!_outlineBackups.ContainsKey(id))
                {
                    _outlineBackups[id] = new OutlineBackup
                    {
                        Mat = m,
                        OrigShader = m.shader,
                        HasSize = hasSize,
                        OrigSize = hasSize ? m.GetFloat("_OutLightSize") : 0f
                    };
                }
                if (target != null && m.shader != target) m.shader = target;
                else if (hasSize && m.GetFloat("_OutLightSize") != 0f) m.SetFloat("_OutLightSize", 0f);
            }
        }

        private static void ApplyOutlineToTeam(BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> actors = team.Members;
            for (int i = 0; i < actors.Count; ++i)
            {
                BattleActor actor = actors[i];
                if (actor == null || actor.behavior == null || actor.behavior.actorMovement == null) continue;
                ActorEffectCtrl effects = actor.behavior.actorMovement.actorEffect;
                Renderer[] parts = effects == null ? null : effects.CachedRenderers;
                if (parts == null) continue;
                for (int j = 0; j < parts.Length; ++j)
                    ApplyOutlineToRenderer(parts[j]);
            }
        }

        private static void TickOutlines(Battle battle)
        {
            bool enabled = IsCharOutlineEnabled();
            if (enabled)
            {
                if (_outlineDirty || _outlineBackups.Count > 0)
                {
                    RestoreOutlines();
                    _outlineDirty = false;
                }
                return;
            }
            if (!_outlineDirty && Time.frameCount < _nextOutlineFrame) return;
            bool fullScan = _outlineDirty;
            _outlineDirty = false;
            _nextOutlineFrame = Time.frameCount + 24;
            if (battle != null)
            {
                ApplyOutlineToTeam(battle.BlueTeam);
                ApplyOutlineToTeam(battle.RedTeam);
                ApplyOutlineToTeam(battle.WhiteTeam);
            }
            if (fullScan)
            {
                UnityEngine.Object[] all = UnityEngine.Object.FindObjectsOfType(typeof(Renderer));
                if (all != null)
                {
                    for (int i = 0; i < all.Length; ++i)
                        ApplyOutlineToRenderer(all[i] as Renderer);
                }
            }
        }

        private static bool _applyingQuality = false;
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
            if (val >= 0 && val <= 4)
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
                bool migrate = !PlayerPrefs.HasKey(PrefPictureToggleKey) &&
                               PlayerPrefs.HasKey(SystemSetingsConstant.PictureToggle);
                int raw = PlayerPrefs.GetInt(migrate ? SystemSetingsConstant.PictureToggle : PrefPictureToggleKey, 3);
                _cachedPictureToggle = SanitizePictureToggle(raw);
                if (migrate)
                {
                    PlayerPrefs.SetInt(PrefPictureToggleKey, _cachedPictureToggle);
                    PlayerPrefs.Save();
                }
                _pictureToggleLoaded = true;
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
                case 4: return "HD";
                default: return "高清";
            }
        }

        public static void SetPictureToggle(int val)
        {
            // UpdateCallBack writes 3 and Init demotes 3 to 1 if the HD bundle
            // is missing. Only an actual OnPic click follows with prompt 20141.
            bool defer = val == 3 || (val == 1 && GetPictureToggle() == 3 && !HDSceneController.HDPackageExists());
            _pendingPicture = defer ? val : -1;
            if (!defer) CommitPictureToggle(SanitizePictureToggle(val));
        }

        private static void CommitPictureToggle(int clean)
        {
            _pictureToggleLoaded = true;
            _pendingPicture = -1;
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
                if (clean == 4 && WemobaBattleRenderGuard.HasDirectCamera)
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
                if (_pendingPicture >= 0) CommitPictureToggle(_pendingPicture);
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
                    WemobaLanNativeRoomUI.ShowToast("已切换至『" + tierName + "』画质，进战生效");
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

        private static readonly int[] PictureValues = { 2, 0, 1, 3, 4 };
        private static readonly int[] PictureX = { -104, -5, 94, 216, 338 };

        private static void OnSelectHD(GameObject go)
        {
            CommitPictureToggle(4);
            OnPictureTogglePromptIntercept();
        }

        public static void SyncSystemSettingsToggles(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null) return;
            int pic = GetPictureToggle();
            UIToggle template = ctrl.m_picToggleList[3];
            Transform row = template.transform.parent;
            // Keep the clone outside Init's list: stock OnPic maps unknown names to Middle.
            Transform extra = row.Find("5");
            if (extra == null)
            {
                GameObject clone = NGUITools.AddChild(row.gameObject, template.gameObject);
                clone.name = "5";
                extra = clone.transform;
                ((UILabel)extra.Find("Label").GetComponent(typeof(UILabel))).text = "HD";
            }
            UIToggle hd = (UIToggle)extra.GetComponent(typeof(UIToggle));
            hd.group = template.group;
            UIEventListener.Get(extra.gameObject).onClick = new UIEventListener.VoidDelegate(OnSelectHD);
            // SystemSetting checkbox local bounds [-408,600]. Leave room for the
            // 98px check glow, the two wider labels and the help link [389,588].
            row.parent.Find("tips").localPosition = new Vector3(594f, 33f, 0f);
            for (int i = 0; i < PictureValues.Length; ++i)
            {
                UIToggle t = i == 4 ? hd : ctrl.m_picToggleList[i];
                t.gameObject.SetActive(true);
                t.transform.localPosition = new Vector3(PictureX[i], 31f, 0f);
                t.transform.Find("Label").localPosition = new Vector3(i < 3 ? -52f : -62f, 0f, 0f);
                t.transform.Find("check").localScale = new Vector3(0.66f, 0.66f, 1f);
                BoxCollider hit = (BoxCollider)t.GetComponent(typeof(BoxCollider));
                hit.center = new Vector3(i < 3 ? -20f : -30f, 0f, 0f);
                hit.size = new Vector3(i < 3 ? 92f : 114f, 52f, 2f);
                t.instantTween = true;
                // A started grouped toggle ignores value=false unless this flag is set.
                t.optionCanBeNone = true;
                t.value = pic == PictureValues[i];
                t.optionCanBeNone = false;
            }
            WemobaHighRefreshRate.SyncSystemSettingsFrameToggles(ctrl);
            WemobaHighRefreshRate.RefreshAllLabels();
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

            LanHooks.ApplyDisplaySettings(true);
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

        internal static void ClearBattleSceneSelection()
        {
            _normalBattleScene = _visualBattleScene = null;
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

        internal static void SelectBattleScene(Battle battle, bool classicBound)
        {
            ClearBattleSceneSelection();
            string normal = LanHooks.ResolveLogicMapFileName(battle.CreationParams.stageParams.stageName);
            if (WemobaAuthNavData.Resolve(normal) == null) return;
            if (normal == "moba2" && LanHooks.ShouldUseAuthoritativeNav() && !classicBound)
                throw new InvalidOperationException("Missing classicmap binding for 1901");
            // Freeze only the visual choice. Stage, WMAP and spawners keep the logical name.
            string visual = PreferredBuiltIn(normal) ?? DefaultScene(normal);
            _normalBattleScene = normal;
            _visualBattleScene = visual;
            WemobaBattleMapTheme.Freeze(normal, visual);
            Debug.Log("[WemobaGraphics] stage=" + normal + " visual=" + visual);
        }

        public static string ResolveBattleSceneName(string sceneName)
        {
            string normalized = LanHooks.ResolveLogicMapFileName(sceneName);
            if (string.IsNullOrEmpty(normalized)) return sceneName;
            if (normalized == _normalBattleScene) return _visualBattleScene;
            return PreferredBuiltIn(normalized) ?? DefaultScene(normalized);
        }

        // Preflight and scene loading must agree, including before Battle.OnInit.
        private static string PreferredBuiltIn(string normal)
        {
            if (normal != "moba2" && normal != "moba3_new" && normal != "moba5" && normal != "map1")
                return null;
            string theme = WemobaBattleMapTheme.BuiltIn(normal);
            if (theme != null) return theme;
            if (normal != "map1" && GetPictureToggle() == 4) return null;
            return Application.CanStreamedLevelBeLoaded(normal) ? normal : null;
        }

        private static string DefaultScene(string normalized)
        {
            if (GetPictureToggle() != 4) return normalized;
            string hd = HDSceneController.GetHDSceneName(normalized);
            return HDSceneController.IsHDScene(hd) && EnsureEmbeddedHdResources() ? hd : normalized;
        }

        public static bool EnsureEmbeddedHdResources()
        {
            // Match TransAction.LoadScene: HDEnable.ini is a legacy preference,
            // not a prerequisite for loading the installed scene bundle.
            return HDSceneController.HDPackageExists();
        }

        public static bool EnsureOnlineHdMapReady(int canonicalMapId)
        {
            // MapDesc.szMaskFileName, before battle creation (clone shares 1902).
            string normal;
            switch (canonicalMapId)
            {
                case 1901:
                    normal = "moba2";
                    try
                    {
                        if (WemobaAuthNavData.Load(normal).Name != "classicmap") return false;
                    }
                    catch (System.IO.IOException e)
                    {
                        Debug.LogError("[WemobaGraphics] classic WMAP " + e.Message);
                        return false;
                    }
                    break;
                case 1902: case 1914: normal = "moba3_new"; break;
                case 1913: normal = "moba5"; break;
                default: return true;
            }
            if (PreferredBuiltIn(normal) != null || EnsureEmbeddedHdResources()) return true;
            WemobaLanNativeRoomUI.ShowToast("缺少高清地图资源包，无法开启对局");
            return false;
        }

        public static void EnsureEffectPoolCaps()
        {
            int pic = GetPictureToggle();
            if (pic == 2)
            {
                // Low tier (省电): tighter scene effect budget while keeping projectiles reliable.
                V.MaxEffectInScene = 18;
                V.MaxEffectInScene2 = 28;
                V.MaxSingleEffectInScene = 8;
                V.MaxSingleEffectInScene2 = 12;
            }
            else if (pic == 0)
            {
                // Middle tier (流畅)
                V.MaxEffectInScene = 40;
                V.MaxEffectInScene2 = 60;
                V.MaxSingleEffectInScene = 16;
                V.MaxSingleEffectInScene2 = 24;
            }
            else if (pic == 1)
            {
                // High tier (清晰): crisp visuals with guarded teamfight cap
                V.MaxEffectInScene = 56;
                V.MaxEffectInScene2 = 84;
                V.MaxSingleEffectInScene = 24;
                V.MaxSingleEffectInScene2 = 36;
            }
            else
            {
                // 高清 and HD: restore full pre-0f12b87 effect pool ceiling
                V.MaxEffectInScene = 128;
                V.MaxEffectInScene2 = 192;
                V.MaxSingleEffectInScene = 32;
                V.MaxSingleEffectInScene2 = 48;
            }
        }

        // This player strips GetQualityLevel. mainData boots at 1 and our LOD
        // hooks replace all three stock global quality writers.
        private static bool kirinQualityApplied;

        private static void ApplyRenderSettings(int pic, bool loading)
        {
            if (!kirinQualityApplied && WemobaBattleResolution.IsKirin)
            {
                QualitySettings.SetQualityLevel(0, true);
                kirinQualityApplied = true;
            }
            bool reduced = WemobaBattleResolution.Low(pic);
            LOD_STATE state = reduced ? LOD_STATE.DISABLE : LOD_STATE.ENABLE;
            Shader.globalMaximumLOD = 310;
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
                    // DistortEffect.Start must not bind an unchecked target.
                    // The active rig opts in once its final pass is available.
                    lod.SetLod(LOD_TYPE.DISTORT, LOD_STATE.DISABLE);
                }
                // CAM_R_TEX is a state flag only. SetCamRTSize would broadcast
                // LodCamRTex and replace an active camera target behind its owner.
                lod.SetLod(LOD_TYPE.CAM_R_TEX, state);
                lod.SetLod(LOD_TYPE.UIPANEL_INTERVAL, state);
                lod.SetLod(LOD_TYPE.MODEL_LOD, state);
                lod.SetLod(LOD_TYPE.SCENE_EFFECT, LOD_STATE.ENABLE);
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
                if (inBattleScene)
                {
                    ResetUnits();
                    ClearTrimmedBattleVisualCaches();
                    // The new scene does not exist yet. Index it from BattleCamera.LateUpdate.
                    _notifyVisuals = false;
                    _pendingVisuals = true;
                    _outlineDirty = !IsCharOutlineEnabled();
                }
                ApplyRenderSettings(pic, inBattleScene);
                if (inBattleScene)
                    Debug.Log("[WemobaGraphics] battle picture=" + pic +
                              " localScene=" + (_normalBattleScene ?? "default"));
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
            "Forest_building_chair_pre"
        };

        private static bool Protected(Transform node, Transform root)
        {
            for (; node != null && node != root; node = node.parent)
            {
                string n = node.name;
                if (n.IndexOf("caocong", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("grass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("bush", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("lantern", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("rune", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("wall", StringComparison.OrdinalIgnoreCase) >= 0 ||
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
            if (name == "Forest_tree_016_leaf2_pre" || name == "Forest_tree_016_leaf_pre" ||
                name == "lotus_leaf_001_a_pre") return 1;
            for (int i = 0; i < PowerOnly.Length; ++i)
                if (name == PowerOnly[i]) return 0;
            if (name.StartsWith("light_vine_", StringComparison.Ordinal) ||
                name.StartsWith("wzg_Plant07", StringComparison.Ordinal)) return 2;
            return -1;
        }

        private static void IndexDetails(GameObject root)
        {
            ClearTrimmedBattleVisualCaches();
            for (int i = 0; i < _details.Length; ++i) _details[i] = new DetailGroup();
            IndexMeshes(root.transform.Find("Mesh_GPR"));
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
            Component[] items = fx.gameObject.GetComponentsInChildren(typeof(ParticleSystemRenderer), true);
            for (int i = 0; i < items.Length; ++i)
            {
                Renderer r = items[i] as Renderer;
                if (r == null || Protected(r.transform, fx)) continue;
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

        private static int _lastSkinPic = -1;

        private static void ReduceSkins(BattleTeam team, int pic)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> actors = team.Members;
            for (int i = 0; i < actors.Count; ++i)
            {
                BattleActor actor = actors[i];
                if (actor == null || actor.ActorType < 0 || actor.ActorType > 3 || actor.behavior == null ||
                    actor.behavior.actorMovement == null) continue;
                bool isHero = actor.ActorType == 0;
                // On High/HD never downgrade hero skinning quality; only trim non-hero CPU skinning.
                if (isHero && (pic == 1 || pic == 3)) continue;
                ActorEffectCtrl effects = actor.behavior.actorMovement.actorEffect;
                Renderer[] parts = effects == null ? null : effects.CachedRenderers;
                if (parts == null) continue;
                SkinQuality quality = pic == 2 ? SkinQuality.Bone1
                    : (pic == 0 ? (isHero ? SkinQuality.Bone2 : SkinQuality.Bone1) : SkinQuality.Bone1);
                bool changeQuality = pic != 3;
                for (int j = 0; j < parts.Length; ++j)
                {
                    SkinnedMeshRenderer r = parts[j] as SkinnedMeshRenderer;
                    if (r == null) continue;
                    int id = r.GetInstanceID();
                    Skin old;
                    if (!Skins.TryGetValue(id, out old) || old.Renderer != r)
                        Skins[id] = new Skin { Renderer = r, Quality = r.quality, Offscreen = r.updateWhenOffscreen };
                    if (changeQuality && r.quality != quality) r.quality = quality;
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
            RestoreOutlines();
            _outlineDirty = false;
            _nextOutlineFrame = 0;
            WemobaEffectSanitizer.RestoreEmission();
            WemobaHudPerf.Reset();
            _nextSkinFrame = 0;
            _lastSkinPic = -1;
        }

        private static void TickUnits(int pic)
        {
            Shadows(pic == 2 || pic == 0);
            if (pic != _lastSkinPic)
            {
                if (Skins.Count != 0) RestoreSkins();
                _lastSkinPic = pic;
                _nextSkinFrame = 0;
            }
            if (pic != 2) WemobaEffectSanitizer.RestoreEmission();
            Battle battle = BattleUitls.CurrentBattle;
            TickOutlines(battle);
            if (pic == 4) return;
            if (battle == null || (!_pendingVisuals && Time.frameCount < _nextSkinFrame)) return;
            _nextSkinFrame = Time.frameCount + 24;
            ReduceSkins(battle.BlueTeam, pic);
            ReduceSkins(battle.RedTeam, pic);
            ReduceSkins(battle.WhiteTeam, pic);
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
                    if (pic == 4 && !HDSceneController.IsHDScene(Application.loadedLevelName))
                        WemobaLanNativeRoomUI.ShowToast("已切换至『HD』画质，下一局切换至 HD 高清地图");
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
