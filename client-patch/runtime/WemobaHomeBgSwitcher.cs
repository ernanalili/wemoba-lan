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
    ///   并带单调递增序号防连点竞态、旧实例先失活脱离父节点再销毁、新实例自动 21:9 全屏适配与面板重绘。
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

        private sealed class BgSwapCallback : ResProxy.OnFinshInterface
        {
            private readonly string _bgKey;
            private readonly int _seq;

            public BgSwapCallback(string bgKey, int seq)
            {
                _bgKey = bgKey;
                _seq = seq;
            }

            public void OnLoadFinish(ResProxy.ErrorCode ECode, string Name, UnityEngine.Object Obj)
            {
                if (_seq != _liveSwapSeq)
                {
                    return;
                }
                if (ECode != ResProxy.ErrorCode.NoError || Obj == null)
                {
                    Debug.LogWarning("[WemobaHomeBg] Live load failed for " + _bgKey + ", code=" + ECode.ToString());
                    return;
                }
                GameObject newPrefab = Obj as GameObject;
                if (newPrefab == null)
                {
                    Debug.LogWarning("[WemobaHomeBg] Loaded object is not GameObject for " + _bgKey);
                    return;
                }
                _prefabCache[_bgKey] = newPrefab;
                SwapMainEntryBgInstance(_bgKey, newPrefab);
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

        public static string AdvanceAndPickRotateBgKey()
        {
            int len = OfficialHeroBgs.Length;
            int idx = 0;
            try
            {
                idx = PlayerPrefs.GetInt(PrefsIdxKey, 0);
                idx = ((idx % len) + len) % len;
                PlayerPrefs.SetInt(PrefsIdxKey, (idx + 1) % len);
                PlayerPrefs.Save();
            }
            catch
            {
                idx = 0;
            }
            return OfficialHeroBgs[idx];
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

        /// <summary>
        /// 实时热切换首页动态背景（支持在系统设置界面打开时无感后台替换）。
        /// 返回 true 表示已同步替换或已通过 ResProxy 发起主线程异步热替换；
        /// 返回 false 表示当前 ResProxy 不可用，已写入新路径等待下次进入主场景加载。
        /// </summary>
        public static bool ApplyHomeBgLive(string bgKey)
        {
            if (!IsValidOfficialBgKey(bgKey))
            {
                return false;
            }

            _resolvedThisLaunch = true;
            _sessionBgKey = bgKey;
            _liveSwapSeq++;
            int mySeq = _liveSwapSeq;

            try
            {
                MainEntryCtrl.activityPrefabPath = bgKey;
            }
            catch
            {
            }

            try
            {
                // 1. Check in-session prefab cache first for instant 0ms swap
                GameObject cachedPrefab;
                if (_prefabCache.TryGetValue(bgKey, out cachedPrefab) && cachedPrefab != null)
                {
                    SwapMainEntryBgInstance(bgKey, cachedPrefab);
                    return true;
                }

                // 2. Async load via non-generic ResProxy.Res.Load(string, OnFinshInterface)
                if (ResProxy.Res != null)
                {
                    BgSwapCallback cb = new BgSwapCallback(bgKey, mySeq);
                    ResProxy.Res.Load(bgKey, cb);
                    return true;
                }

                // 3. Fallback: clear cached prefab so next MainEntryLogic.PreLoad loads new bgKey
                MainEntryCtrl.activityPrefab = null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBg] ApplyHomeBgLive failed: " + ex.Message);
            }
            return false;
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

        private static void SwapMainEntryBgInstance(string bgKey, GameObject newPrefab)
        {
            if (newPrefab == null)
            {
                return;
            }
            try
            {
                MainEntryCtrl.activityPrefab = newPrefab;
                MainEntryCtrl.activityPrefabPath = bgKey;

                MainEntryCtrl ctrl = FindMainEntryCtrl();
                if (ctrl == null || ctrl.gameObject == null)
                {
                    return;
                }

                // Safely deactivate, detach, and destroy old background BEFORE instantiating new one
                // so two layers NEVER overlap even for a single frame.
                if (ctrl.activityObj != null)
                {
                    GameObject oldObj = ctrl.activityObj;
                    ctrl.activityObj = null;
                    oldObj.SetActive(false);
                    if (oldObj.transform != null)
                    {
                        oldObj.transform.parent = null;
                    }
                    UnityEngine.Object.Destroy(oldObj);
                }

                GameObject newInst = NGUITools.AddChild(ctrl.gameObject, newPrefab);
                ctrl.activityObj = newInst;

                ApplyHomeBg21x9Scale(ctrl);
                ApplyWinterFxToMainEntry(ctrl, IsWinterFestivalFxEnabled());
                ForceRedrawMainEntry(ctrl);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBg] SwapMainEntryBgInstance failed: " + ex.Message);
            }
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

        private static void ApplyWinterFxToMainEntry(MainEntryCtrl ctrl, bool enabled)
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

        private static void ApplyWinterFxToRankMain(RankMainUICtrl rankCtrl, bool enabled)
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

        private static void ApplyHomeBg21x9Scale(MainEntryCtrl ctrl)
        {
            if (ctrl == null || ctrl.activityObj == null || Screen.height <= 0 || Screen.width <= 0)
            {
                return;
            }
            float aspect = (float)Screen.width / (float)Screen.height;
            if (aspect > 1.79f)
            {
                UIRoot root = FindParentUIRoot(ctrl.transform);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
                float fullW = (float)activeH * aspect + 8f;

                int maxBaseW = 0;
                Component[] widgets = ctrl.activityObj.GetComponentsInChildren(typeof(UIWidget), true);
                if (widgets != null)
                {
                    for (int i = 0; i < widgets.Length; i++)
                    {
                        UIWidget w = widgets[i] as UIWidget;
                        if (w != null && w.width > maxBaseW && w.width <= 2048)
                        {
                            maxBaseW = w.width;
                        }
                    }
                }
                if (maxBaseW < 960)
                {
                    maxBaseW = 1136;
                }
                float cover = (fullW > (float)maxBaseW)
                    ? Mathf.Clamp(fullW / (float)maxBaseW, 1.0f, 1.85f)
                    : 1.0f;
                Vector3 als = ctrl.activityObj.transform.localScale;
                if (Mathf.Abs(als.x - cover) > 0.01f || Mathf.Abs(als.y - cover) > 0.01f)
                {
                    ctrl.activityObj.transform.localScale = new Vector3(cover, cover, 1.0f);
                }
            }
            else if (Mathf.Abs(ctrl.activityObj.transform.localScale.x - 1.0f) > 0.01f ||
                     Mathf.Abs(ctrl.activityObj.transform.localScale.y - 1.0f) > 0.01f)
            {
                ctrl.activityObj.transform.localScale = Vector3.one;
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
