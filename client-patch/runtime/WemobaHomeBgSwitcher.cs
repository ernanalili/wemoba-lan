using System;
using System.Collections.Generic;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 《全民超神》10 套官方高清动态首页背景切换、启动轮播与冬季飘雪/红福装饰控制中心。
    /// 严格遵守 Unity 4.6.7p3 / Mono 2.0 工程铁律：
    /// - 零 MonoBehaviour 子类、零 OnGUI、零泛型 MethodSpec、零 Delegate.op_Equality。
    /// - 通过 ResProxy.Res.Load(string, ResProxy.OnFinshInterface) 非泛型接口实现首页无感实时热切换，
    ///   并带单调递增序号防连点竞态、隐藏预备新实例、成功后销毁旧实例、新实例自动 21:9 全屏适配与面板重绘。
    /// </summary>
    public static class WemobaHomeBgSwitcher
    {
        public const string PrefsIdxKey = "wemoba_home_bg_idx";
        public const string PrefsRotateKey = "wemoba_home_bg_rotate";
        public const string PrefsModeKey = "wemoba_home_bg_mode_v2";
        public const string PrefsWinterFxKey = "wemoba_home_winter_fx_v1";
        public const string FestivalWinterHeroBg = "UI_BG_jgns";
        public const int ModeRotateAll = -1;

        private static readonly string[] OfficialHeroBgs = new string[]
        {
            "UI_BG_jgns", // 0. 极光女神（默认）
            "UI_BG_ydn",  // 1. 智慧女神
            "UI_BG_szs",  // 2. 圣战神
            "UI_BG_lfe",  // 3. 风暴天使（拉斐尔，官服隐藏）
            "UI_BG_jlns", // 4. 精灵女神（官服隐藏）
            "UI_BG_aywz", // 5. 暗影舞者
            "UI_BG_xsm",  // 6. 超神小师妹
            "UI_BG_zltj", // 7. 功夫之神
            "UI_BG_srzs", // 8. 兽人之神
            "UI_BG_djzs"  // 9. 地精之神（官服隐藏）
        };

        private static readonly string[] OfficialHeroBgShortNames = new string[]
        {
            "极光女神",
            "智慧女神",
            "圣战神",
            "风暴天使",
            "精灵女神",
            "暗影舞者",
            "小师妹",
            "功夫之神",
            "兽人之神",
            "地精之神"
        };

        private static readonly string[] OfficialHeroBgFullNames = new string[]
        {
            "极光女神",
            "智慧女神",
            "圣战神",
            "风暴天使",
            "精灵女神",
            "暗影舞者",
            "超神小师妹",
            "功夫之神",
            "兽人之神",
            "地精之神"
        };

        private static bool _resolvedThisLaunch = false;
        private static string _sessionBgKey = null;

        private static bool _modeLoaded = false;
        private static int _savedMode = 0;

        private static bool _winterFxLoaded = false;
        private static bool _winterFxEnabled = true;

        private static int _liveSwapSeq = 0;
        private static readonly Dictionary<string, GameObject> _prefabCache = new Dictionary<string, GameObject>();

        private const int MaxCachedPrefabs = 3;
        private static readonly List<string> _recentKeys = new List<string>(MaxCachedPrefabs);

        private static void RememberPrefab(string key, GameObject prefab)
        {
            _recentKeys.Remove(key);
            if (_recentKeys.Count >= MaxCachedPrefabs)
            {
                _prefabCache.Remove(_recentKeys[0]);
                _recentKeys.RemoveAt(0);
            }
            _recentKeys.Add(key);
            _prefabCache[key] = prefab;
        }

        public static void TrimCacheOnBattleEnter()
        {
            ++_liveSwapSeq; // A late lobby callback must not repopulate the cache in battle.
            for (int i = _recentKeys.Count - 1; i >= 0; --i)
            {
                string key = _recentKeys[i];
                if (key == _sessionBgKey) continue;
                _prefabCache.Remove(key);
                _recentKeys.RemoveAt(i);
            }
        }

        private sealed class BgSwapCallback : ResProxy.OnFinshInterface
        {
            private readonly string _bgKey;
            private readonly int _seq;
            private readonly int _mode;
            private readonly bool _showToast;
            private bool _finished;

            public BgSwapCallback(string bgKey, int seq, int mode, bool showToast)
            {
                _bgKey = bgKey;
                _seq = seq;
                _mode = mode;
                _showToast = showToast;
            }

            public void OnLoadFinish(ResProxy.ErrorCode ECode, string Name, UnityEngine.Object Obj)
            {
                Complete(ECode == ResProxy.ErrorCode.NoError ? Obj as GameObject : null);
            }

            public void Complete(GameObject prefab)
            {
                if (_finished || _seq != _liveSwapSeq) return;
                _finished = true;
                bool live = false;
                bool success = prefab != null && SwapMainEntryBgInstance(prefab, _seq, out live);
                if (_seq != _liveSwapSeq) return;
                if (success)
                {
                    // No saved preference, rotation cursor or preload pointer changes before commit.
                    MainEntryCtrl.activityPrefab = prefab;
                    MainEntryCtrl.activityPrefabPath = _bgKey;
                    _sessionBgKey = _bgKey;
                    _resolvedThisLaunch = true;
                    RememberPrefab(_bgKey, prefab);
                    if (_mode == ModeRotateAll) CommitRotation(_bgKey);
                    SetSavedMode(_mode);
                }
                WemobaHomeBgSettingsUi.OnHomeBgResult(_bgKey, _mode, _showToast, success, live);
            }
        }

        public static int BgCount
        {
            get { return OfficialHeroBgs.Length; }
        }

        public static bool IsValidOfficialBgKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }
            for (int i = 0; i < OfficialHeroBgs.Length; i++)
            {
                if (OfficialHeroBgs[i] == key)
                {
                    return true;
                }
            }
            return false;
        }

        public static int GetIndexByBgKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return -1;
            }
            for (int i = 0; i < OfficialHeroBgs.Length; i++)
            {
                if (OfficialHeroBgs[i] == key)
                {
                    return i;
                }
            }
            return -1;
        }

        public static string GetBgKeyByIndex(int index)
        {
            if (index < 0 || index >= OfficialHeroBgs.Length)
            {
                return FestivalWinterHeroBg;
            }
            return OfficialHeroBgs[index];
        }

        public static string GetBgShortNameByIndex(int index)
        {
            if (index == ModeRotateAll)
            {
                return "随机轮播";
            }
            if (index < 0 || index >= OfficialHeroBgShortNames.Length)
            {
                return OfficialHeroBgShortNames[0];
            }
            return OfficialHeroBgShortNames[index];
        }

        public static string GetBgFullNameByKey(string key)
        {
            int idx = GetIndexByBgKey(key);
            if (idx >= 0 && idx < OfficialHeroBgFullNames.Length)
            {
                return OfficialHeroBgFullNames[idx];
            }
            return OfficialHeroBgFullNames[0];
        }

        private static void EnsureModeLoaded()
        {
            if (_modeLoaded)
            {
                return;
            }
            _modeLoaded = true;
            try
            {
                if (PlayerPrefs.HasKey(PrefsModeKey))
                {
                    int raw = PlayerPrefs.GetInt(PrefsModeKey, 0);
                    if (raw == ModeRotateAll || (raw >= 0 && raw < OfficialHeroBgs.Length))
                    {
                        _savedMode = raw;
                    }
                    else
                    {
                        _savedMode = 0;
                    }
                }
                else if (PlayerPrefs.GetInt(PrefsRotateKey, 0) == 1)
                {
                    // Migrate legacy rotate flag to v2 rotate mode
                    _savedMode = ModeRotateAll;
                }
                else
                {
                    _savedMode = 0;
                }
            }
            catch
            {
                _savedMode = 0;
            }
        }

        public static int GetSavedMode()
        {
            EnsureModeLoaded();
            return _savedMode;
        }

        public static void SetSavedMode(int mode)
        {
            EnsureModeLoaded();
            int safeMode = (mode == ModeRotateAll || (mode >= 0 && mode < OfficialHeroBgs.Length)) ? mode : 0;
            _savedMode = safeMode;
            try
            {
                PlayerPrefs.SetInt(PrefsModeKey, safeMode);
                PlayerPrefs.SetInt(PrefsRotateKey, (safeMode == ModeRotateAll) ? 1 : 0);
                PlayerPrefs.Save();
            }
            catch
            {
            }
        }

        private static void EnsureWinterFxLoaded()
        {
            if (_winterFxLoaded)
            {
                return;
            }
            _winterFxLoaded = true;
            try
            {
                _winterFxEnabled = (PlayerPrefs.GetInt(PrefsWinterFxKey, 1) != 0);
            }
            catch
            {
                _winterFxEnabled = true;
            }
        }

        public static bool IsWinterFestivalFxEnabled()
        {
            EnsureWinterFxLoaded();
            return _winterFxEnabled;
        }

        public static bool SetWinterFestivalFxEnabled(bool enabled)
        {
            EnsureWinterFxLoaded();
            _winterFxEnabled = enabled;
            try
            {
                PlayerPrefs.SetInt(PrefsWinterFxKey, enabled ? 1 : 0);
                PlayerPrefs.Save();
            }
            catch
            {
            }
            return ApplyWinterFxLive(enabled);
        }

        private static string PeekRotateBgKey()
        {
            int len = OfficialHeroBgs.Length;
            int idx = 0;
            try { idx = PlayerPrefs.GetInt(PrefsIdxKey, 0); }
            catch { }
            return OfficialHeroBgs[((idx % len) + len) % len];
        }

        private static void CommitRotation(string key)
        {
            try { PlayerPrefs.SetInt(PrefsIdxKey, (GetIndexByBgKey(key) + 1) % OfficialHeroBgs.Length); }
            catch { }
        }

        public static string AdvanceAndPickRotateBgKey()
        {
            string key = PeekRotateBgKey();
            CommitRotation(key);
            try { PlayerPrefs.Save(); } catch { }
            return key;
        }

        public static string ResolveSavedBgKey(string fallbackKey)
        {
            string safeFallback = IsValidOfficialBgKey(fallbackKey) ? fallbackKey : FestivalWinterHeroBg;
            try
            {
                if (_resolvedThisLaunch && IsValidOfficialBgKey(_sessionBgKey))
                {
                    MainEntryCtrl.activityPrefabPath = _sessionBgKey;
                    return _sessionBgKey;
                }

                string chosen = safeFallback;
                int mode = GetSavedMode();
                if (mode == ModeRotateAll)
                {
                    chosen = AdvanceAndPickRotateBgKey();
                }
                else if (mode >= 0 && mode < OfficialHeroBgs.Length)
                {
                    chosen = OfficialHeroBgs[mode];
                }

                if (!IsValidOfficialBgKey(chosen))
                {
                    chosen = FestivalWinterHeroBg;
                }

                _resolvedThisLaunch = true;
                _sessionBgKey = chosen;
                MainEntryCtrl.activityPrefabPath = chosen;
                return chosen;
            }
            catch
            {
                _resolvedThisLaunch = true;
                _sessionBgKey = safeFallback;
                try
                {
                    MainEntryCtrl.activityPrefabPath = safeFallback;
                }
                catch
                {
                }
                return safeFallback;
            }
        }

        // Keep the last committed selection visible while a new request is pending.
        public static void ApplyHomeBgLive(int mode, bool showToast)
        {
            if (mode != ModeRotateAll && (mode < 0 || mode >= BgCount)) mode = 0;
            string key = mode == ModeRotateAll ? PeekRotateBgKey() : GetBgKeyByIndex(mode);
            BgSwapCallback request = new BgSwapCallback(key, ++_liveSwapSeq, mode, showToast);
            try
            {
                GameObject cached;
                if (_prefabCache.TryGetValue(key, out cached) && cached != null)
                {
                    request.Complete(cached);
                    return;
                }
                if (ResProxy.Res != null)
                {
                    if (showToast) WemobaHomeBgSettingsUi.ShowBackgroundLoading(key);
                    ResProxy.Res.Load(key, request);
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBg] ApplyHomeBgLive failed: " + ex.Message);
            }
            request.Complete(null);
        }

        /// <summary>
        /// 实时切换首页与排行抽屉的冬季飘雪特效（effectObjs）及底栏红福积雪装饰（festivalObj）。
        /// </summary>
        public static bool ApplyWinterFxLive(bool enabled)
        {
            bool applied = false;
            try
            {
                MainEntryCtrl mainCtrl = FindMainEntryCtrl();
                if (mainCtrl != null)
                {
                    ApplyWinterFxToMainEntry(mainCtrl, enabled);
                    ForceRedrawMainEntry(mainCtrl);
                    applied = true;
                }

                RankMainUICtrl rankCtrl = FindRankMainCtrl();
                if (rankCtrl != null)
                {
                    ApplyWinterFxToRankMain(rankCtrl, enabled);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBg] ApplyWinterFxLive failed: " + ex.Message);
            }
            return applied;
        }

        private static bool SwapMainEntryBgInstance(GameObject prefab, int seq, out bool live)
        {
            live = false;
            MainEntryCtrl ctrl = FindMainEntryCtrl();
            // No lobby instance yet: the loaded prefab will be consumed by MainEntryCtrl.OnShow.
            if (ctrl == null) return true;
            GameObject old = ctrl.activityObj;
            bool wasActive = old != null && old.activeSelf;
            GameObject staging = null;
            GameObject next = null;
            try
            {
                staging = new GameObject("__WemobaBgStaging__");
                staging.SetActive(false);
                staging.layer = ctrl.gameObject.layer;
                next = NGUITools.AddChild(staging, prefab);
                if (next == null || next.transform.parent != staging.transform) return false;
                next.SetActive(false);
                next.transform.parent = ctrl.transform;
                next.transform.localPosition = Vector3.zero;
                next.transform.localRotation = Quaternion.identity;
                next.transform.localScale = Vector3.one;
                ApplyHomeBgAdaptiveScale(ctrl, next);
                if (seq != _liveSwapSeq) return false;

                // No frame boundary here. Keep the old instance intact until activation succeeds.
                next.SetActive(true);
                if (next == null || !next.activeSelf || seq != _liveSwapSeq) return false;
                ApplyWinterFxToMainEntry(ctrl, IsWinterFestivalFxEnabled());
                if (old != null) old.SetActive(false);
                ctrl.activityObj = next;
                live = ctrl.gameObject.activeInHierarchy;
            }
            catch (Exception ex)
            {
                if (ctrl != null) ctrl.activityObj = old;
                if (old != null && wasActive) old.SetActive(true);
                Debug.LogWarning("[WemobaHomeBg] SwapMainEntryBgInstance failed: " + ex.Message);
                return false;
            }
            finally
            {
                if (next != null && (ctrl == null || ctrl.activityObj != next))
                {
                    next.SetActive(false);
                    UnityEngine.Object.Destroy(next);
                }
                if (staging != null) UnityEngine.Object.Destroy(staging);
            }

            if (old != null) UnityEngine.Object.Destroy(old);
            ForceRedrawMainEntry(ctrl);
            return true;
        }

        private static MainEntryCtrl FindMainEntryCtrl()
        {
            try
            {
                MainEntryCtrl active = UnityEngine.Object.FindObjectOfType(typeof(MainEntryCtrl)) as MainEntryCtrl;
                if (active != null)
                {
                    return active;
                }
                if (UIManager.Instance != null && UIManager.Instance._interface != null)
                {
                    UIInterface ui;
                    if (UIManager.Instance._interface.TryGetValue("MainUI", out ui) &&
                        ui != null && !ui.Destroyed && ui.go != null)
                    {
                        return ui.go.GetComponent(typeof(MainEntryCtrl)) as MainEntryCtrl;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static RankMainUICtrl FindRankMainCtrl()
        {
            try
            {
                if (RankMainUICtrl.Instance != null)
                {
                    return RankMainUICtrl.Instance;
                }
                RankMainUICtrl active = UnityEngine.Object.FindObjectOfType(typeof(RankMainUICtrl)) as RankMainUICtrl;
                if (active != null)
                {
                    return active;
                }
                if (UIManager.Instance != null && UIManager.Instance._interface != null)
                {
                    UIInterface ui;
                    if (UIManager.Instance._interface.TryGetValue("RankUI", out ui) &&
                        ui != null && !ui.Destroyed && ui.go != null)
                    {
                        return ui.go.GetComponent(typeof(RankMainUICtrl)) as RankMainUICtrl;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        internal static void ApplyWinterFxToMainEntry(MainEntryCtrl ctrl, bool enabled)
        {
            if (ctrl == null)
            {
                return;
            }
            if (ctrl.festivalObj != null && ctrl.festivalObj.activeSelf != enabled)
            {
                ctrl.festivalObj.SetActive(enabled);
            }
            if (ctrl.effectObjs != null)
            {
                for (int i = 0; i < ctrl.effectObjs.Length; i++)
                {
                    if (ctrl.effectObjs[i] != null && ctrl.effectObjs[i].activeSelf != enabled)
                    {
                        ctrl.effectObjs[i].SetActive(enabled);
                    }
                }
            }
        }

        internal static void ApplyWinterFxToRankMain(RankMainUICtrl rankCtrl, bool enabled)
        {
            if (rankCtrl == null)
            {
                return;
            }
            if (rankCtrl.festivalObj != null && rankCtrl.festivalObj.activeSelf != enabled)
            {
                rankCtrl.festivalObj.SetActive(enabled);
            }
            if (rankCtrl.effectObjs != null)
            {
                for (int i = 0; i < rankCtrl.effectObjs.Length; i++)
                {
                    if (rankCtrl.effectObjs[i] != null && rankCtrl.effectObjs[i].activeSelf != enabled)
                    {
                        rankCtrl.effectObjs[i].SetActive(enabled);
                    }
                }
            }
        }

        private static UIRoot FindParentUIRoot(Transform tr)
        {
            while (tr != null)
            {
                UIRoot r = tr.GetComponent(typeof(UIRoot)) as UIRoot;
                if (r != null)
                {
                    return r;
                }
                tr = tr.parent;
            }
            return null;
        }

        private static UITexture FindHomeBgBaseTexture(GameObject background)
        {
            if (background == null)
            {
                return null;
            }
            UITexture fallback = null;
            Component[] widgets = background.GetComponentsInChildren(typeof(UITexture), true);
            if (widgets != null)
            {
                for (int i = 0; i < widgets.Length; i++)
                {
                    UITexture tex = widgets[i] as UITexture;
                    if (tex == null || tex.gameObject == null) continue;
                    if (tex.gameObject.name == "TextureBG01")
                    {
                        return tex;
                    }
                    if (fallback == null && tex.depth <= -2 && tex.width >= 1000 && tex.width <= 2048)
                    {
                        fallback = tex;
                    }
                }
            }
            return fallback;
        }

        public static void ApplyHomeBgAdaptiveScale(MainEntryCtrl ctrl, GameObject background)
        {
            if (ctrl == null || background == null || Screen.height <= 0 || Screen.width <= 0)
            {
                return;
            }

            // Keep root (hero portrait TextureBG02+, hair/wings/weapons/VFX) at 1:1 so wide screens never crop heads.
            Vector3 rootScale = background.transform.localScale;
            if (Mathf.Abs(rootScale.x - 1.0f) > 0.005f || Mathf.Abs(rootScale.y - 1.0f) > 0.005f)
            {
                background.transform.localScale = Vector3.one;
            }

            UITexture bgTex = FindHomeBgBaseTexture(background);
            if (bgTex == null || bgTex.transform == null)
            {
                return;
            }

            float aspect = (float)Screen.width / (float)Screen.height;
            if (aspect > 1.79f)
            {
                UIRoot root = FindParentUIRoot(ctrl.transform);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
                float fullW = (float)activeH * aspect + 16f;
                float fullH = (float)activeH + 8f;

                float baseW = (bgTex.width > 0) ? (float)bgTex.width : 1136f;
                float baseH = (bgTex.height > 0) ? (float)bgTex.height : 852f;
                Vector3 bgPos = bgTex.transform.localPosition;
                float scaleX = (fullW + 2f * Mathf.Abs(bgPos.x)) / baseW;
                float scaleY = (fullH + 2f * Mathf.Abs(bgPos.y)) / baseH;
                float bgCover = Mathf.Clamp(Mathf.Max(1.0f, Mathf.Max(scaleX, scaleY)), 1.0f, 2.0f);

                Vector3 tls = bgTex.transform.localScale;
                if (Mathf.Abs(tls.x - bgCover) > 0.005f || Mathf.Abs(tls.y - bgCover) > 0.005f)
                {
                    bgTex.transform.localScale = new Vector3(bgCover, bgCover, 1.0f);
                }
            }
            else
            {
                Vector3 tls = bgTex.transform.localScale;
                if (Mathf.Abs(tls.x - 1.0f) > 0.005f || Mathf.Abs(tls.y - 1.0f) > 0.005f)
                {
                    bgTex.transform.localScale = Vector3.one;
                }
            }
        }

        private static void ForceRedrawMainEntry(MainEntryCtrl ctrl)
        {
            if (ctrl == null || !ctrl.gameObject.activeInHierarchy)
            {
                return;
            }
            try
            {
                if (ctrl.fHomePagePanel != null)
                {
                    ctrl.fHomePagePanel.RebuildAllDrawCalls();
                    ctrl.fHomePagePanel.ForceRender(true);
                }
                if (ctrl.activityObj != null)
                {
                    Component[] panels = ctrl.activityObj.GetComponentsInChildren(typeof(UIPanel), true);
                    if (panels != null)
                    {
                        for (int i = 0; i < panels.Length; i++)
                        {
                            UIPanel p = panels[i] as UIPanel;
                            if (p != null)
                            {
                                p.RebuildAllDrawCalls();
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }
    }
}
