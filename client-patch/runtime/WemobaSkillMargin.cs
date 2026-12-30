using System;
using System.Reflection;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// W8-A: Customizable In-Battle Skill Side-Margin (0.0% ~ 8.0%, clamped <= 160px)
    /// with optional symmetric left/right inset, live 1-frame HUD anchor refresh, and PlayerPrefs persistence.
    /// Strictly Unity 4.6.7p3 / Mono 2.0 compliant:
    /// - Zero generic MethodSpec, zero new MonoBehaviour subclasses, zero OnGUI, zero Delegate.op_Equality.
    /// </summary>
    public static class WemobaSkillMargin
    {
        private const string PrefRightInsetPermilleKey = "Wemoba_BattleRightInsetPct_v1";
        private const string PrefSyncLeftKey = "Wemoba_BattleInsetSyncLeft_v1";

        private const int DefaultRightInsetPermille = 18; // 1.8% default matching prior release feel
        private const int MinPermille = 0;
        private const int MaxPermille = 80; // 8.0% max
        private const int StepPermille = 10; // 1.0% +/- step
        private static readonly int[] PresetPermilles = new int[] { 0, 18, 40, 60, 80 };

        private static bool _loaded = false;
        private static int _rightInsetPermille = DefaultRightInsetPermille;
        private static bool _syncLeft = false;

        private static Texture2D _whiteTex;
        private static Font _cachedTtfFont;
        private static UIFont _cachedUiFont;

        private static UILabel _pvpValueLabel;
        private static UILabel _targetLabel;
        private static UITexture[] _pvpCancelBgs;
        private static UILabel[] _pvpCancelLabels;
        private static UILabel _pvpSyncLabel;
        private static UILabel _sysMarginLabel;
        private static UILabel _sysSyncLabel;

        private static MethodInfo _miUiAnchorUpdate;
        private static bool _miUiAnchorChecked = false;

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                int raw = PlayerPrefs.GetInt(PrefRightInsetPermilleKey, DefaultRightInsetPermille);
                _rightInsetPermille = Mathf.Clamp(raw, MinPermille, MaxPermille);
                _syncLeft = (PlayerPrefs.GetInt(PrefSyncLeftKey, 0) != 0);
            }
            catch
            {
                _rightInsetPermille = DefaultRightInsetPermille;
                _syncLeft = false;
            }
        }

        public static int GetRightInsetPermille()
        {
            EnsureLoaded();
            return _rightInsetPermille;
        }

        public static bool IsSyncLeftEnabled()
        {
            EnsureLoaded();
            return _syncLeft;
        }

        public static bool HasCustomUserMargin()
        {
            EnsureLoaded();
            return _rightInsetPermille != DefaultRightInsetPermille || _syncLeft;
        }

        /// <summary>
        /// Effective right-side inset ratio in [0f, 0.08f], clamped by physical 160px cap so
        /// skills never collide with center HUD or left joystick/portraits on any screen ratio.
        /// </summary>
        public static float GetBattleRightInsetRatio()
        {
            EnsureLoaded();
            int w = Screen.width;
            int h = Screen.height;
            if (w <= 0 || h <= 0) return 0f;

            float aspect = (float)w / (float)h;
            // Preserve native 0f inset on 16:9 / tablet ONLY when user left default untouched.
            // If user explicitly adjusts margin (e.g. tablet/phone player wants inward shift), honor it!
            if (aspect <= 1.85f && !HasCustomUserMargin())
            {
                return 0f;
            }

            float ratio = (float)_rightInsetPermille / 1000f;
            float maxByPx = 160f / (float)w;
            if (ratio > maxByPx) ratio = maxByPx;
            return Mathf.Clamp(ratio, 0f, 0.08f);
        }

        public static float GetBattleLeftInsetRatio(float aspect)
        {
            EnsureLoaded();
            if (_syncLeft)
            {
                return GetBattleRightInsetRatio();
            }
            return (aspect > 1.85f) ? 0.04f : 0f;
        }

        public static void SetRightInsetPermille(int permille)
        {
            EnsureLoaded();
            int clamped = Mathf.Clamp(permille, MinPermille, MaxPermille);
            _rightInsetPermille = clamped;
            try
            {
                PlayerPrefs.SetInt(PrefRightInsetPermilleKey, clamped);
                PlayerPrefs.Save();
            }
            catch
            {
            }
            RefreshBattleHudAnchors();
            RefreshAllLabels();
        }

        public static void SetSyncLeft(bool enabled)
        {
            EnsureLoaded();
            _syncLeft = enabled;
            try
            {
                PlayerPrefs.SetInt(PrefSyncLeftKey, enabled ? 1 : 0);
                PlayerPrefs.Save();
            }
            catch
            {
            }
            RefreshBattleHudAnchors();
            RefreshAllLabels();
        }

        public static void RefreshBattleHudAnchors()
        {
            if (BattleUitls.CurrentBattle == null) return;
            try
            {
                UICamera.OnScreenResize resizeCb = UICamera.onScreenResize;
                if (!object.ReferenceEquals(resizeCb, null))
                {
                    resizeCb();
                }
            }
            catch
            {
            }

            try
            {
                if (!_miUiAnchorChecked)
                {
                    _miUiAnchorChecked = true;
                    _miUiAnchorUpdate = typeof(UIAnchor).GetMethod(
                        "Update",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                }
                if (_miUiAnchorUpdate != null)
                {
                    UnityEngine.Object[] anchors = UnityEngine.Object.FindObjectsOfType(typeof(UIAnchor));
                    if (anchors != null)
                    {
                        for (int i = 0; i < anchors.Length; i++)
                        {
                            UIAnchor a = anchors[i] as UIAnchor;
                            if (a == null || !a.gameObject.activeInHierarchy) continue;
                            UIAnchor.Side s = a.side;
                            if (s == UIAnchor.Side.Right || s == UIAnchor.Side.TopRight || s == UIAnchor.Side.BottomRight ||
                                s == UIAnchor.Side.Left || s == UIAnchor.Side.TopLeft || s == UIAnchor.Side.BottomLeft)
                            {
                                try { _miUiAnchorUpdate.Invoke(a, null); } catch { }
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            try
            {
                FixMiniMapSignalAnchorForWideAndMargin();
            }
            catch
            {
            }

            try
            {
                UnityEngine.Object[] rects = UnityEngine.Object.FindObjectsOfType(typeof(UIRect));
                if (rects != null)
                {
                    for (int i = 0; i < rects.Length; i++)
                    {
                        UIRect r = rects[i] as UIRect;
                        if (r != null && r.isAnchored && r.gameObject.activeInHierarchy)
                        {
                            try { r.UpdateAnchors(); } catch { }
                        }
                    }
                }
            }
            catch
            {
            }

            WemobaSkillCancelFix.RequestRefreshAfterHudAnchorUpdate();
            WemobaWildRiftTargeting.RefreshSkillOverlapGuard();
        }

        private static UnityEngine.Object[] _miniMaps;

        /// <summary>
        /// Native MobaMiniMap.UIModeSettingChanged anchors Wuzhishan signalSel to LEFT edge (0f, 1043..1124),
        /// hardcoded for 1136px 16:9. On wide screens / symmetric high skill margin, MiniMap shifts right while
        /// QuickShop shifts left, causing the attack-signal button to collide directly over the 2nd quick-buy item.
        /// Re-anchor it to the exact native right-edge-relative offsets (1f, -93..-12, top -90, bottom -188),
        /// identical on 16:9 and cleanly under the Shop button on any aspect ratio / margin.
        /// </summary>
        public static void FixMiniMapSignalAnchorForWideAndMargin(bool envChanged = false)
        {
            if (BattleUitls.CurrentBattle == null) return;
            try
            {
                UnityEngine.Object[] maps = _miniMaps;
                if (maps != null)
                    for (int i = 0; i < maps.Length && !envChanged; i++) envChanged = maps[i] == null;
                if (envChanged || maps == null || maps.Length == 0)
                    maps = _miniMaps = UnityEngine.Object.FindObjectsOfType(typeof(MobaMiniMap));
                if (maps == null) return;
                for (int i = 0; i < maps.Length; i++)
                {
                    MobaMiniMap mm = maps[i] as MobaMiniMap;
                    if (mm == null || mm.signalSel == null) continue;
                    UIWidget w = mm.signalSel.GetComponent(typeof(UIWidget)) as UIWidget;
                    if (w == null || !w.isAnchored) continue;
                    // Guard: only remap when anchored to a full-HUD panel/camera (not a narrow child widget)
                    UIWidget anchorWidget = w.leftAnchor.rect as UIWidget;
                    if (anchorWidget != null && anchorWidget.width > 0 && anchorWidget.width < 900) continue;
                    // Only remap Wuzhishan right-side layout (native leftAnchor relative==0 && absolute>=900)
                    if (Mathf.Abs(w.leftAnchor.relative) < 0.01f && w.leftAnchor.absolute >= 900)
                    {
                        w.leftAnchor.Set(1f, -93f);
                        w.rightAnchor.Set(1f, -12f);
                        w.bottomAnchor.Set(1f, -188f);
                        w.topAnchor.Set(1f, -90f);
                        w.ResetAnchors();
                    }
                }
            }
            catch
            {
            }
        }

        // ==================== Lobby Settings (SystemSetingsCtrl) ====================

        public static void AttachToSystemSettings(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null) return;
            EnsureLoaded();
            try
            {
                // Repurpose dead Tencent Kefu button -> Skill Side-Margin cycle
                UIButton marginBtn = ctrl.m_KefuButton;
                if (marginBtn != null && marginBtn.gameObject != null)
                {
                    marginBtn.gameObject.SetActive(true);
                    if (marginBtn.onClick != null) marginBtn.onClick.Clear();
                    UIEventListener ev = UIEventListener.Get(marginBtn.gameObject);
                    if (ev != null) ev.onClick = new UIEventListener.VoidDelegate(OnCyclePresetClicked);
                    UILabel lbl = marginBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                    _sysMarginLabel = lbl;
                    if (lbl != null)
                    {
                        lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                    }
                }

                // Repurpose dead Tencent CDKey button -> Symmetric Left/Right inset toggle
                UIButton syncBtn = ctrl.m_CDKeyButton;
                if (syncBtn != null && syncBtn.gameObject != null)
                {
                    syncBtn.gameObject.SetActive(true);
                    if (syncBtn.onClick != null) syncBtn.onClick.Clear();
                    UIEventListener ev = UIEventListener.Get(syncBtn.gameObject);
                    if (ev != null) ev.onClick = new UIEventListener.VoidDelegate(OnToggleSyncClicked);
                    UILabel lbl = syncBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                    _sysSyncLabel = lbl;
                    if (lbl != null)
                    {
                        lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                    }
                }

                RefreshAllLabels();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaSkillMargin] AttachToSystemSettings failed: " + ex.Message);
            }
        }

        // ==================== In-Battle Settings (PVPSetingsCtrl) ====================

        public static void AttachToPvpSettings(PVPSetingsCtrl ctrl)
        {
            if (ctrl == null || ctrl.gameObject == null) return;
            EnsureLoaded();
            try
            {
                Transform existing = ctrl.transform.Find("__WemobaSkillMarginBar__");
                if (existing != null)
                {
                    existing.gameObject.SetActive(true);
                    RefreshAllLabels();
                    return;
                }

                EnsureWhiteTex();
                HarvestFont(ctrl.gameObject);

                int uiLayer = ctrl.gameObject.layer;
                int basePanelDepth = 0;
                UIPanel parentPanel = ctrl.gameObject.GetComponent(typeof(UIPanel)) as UIPanel;
                if (parentPanel != null)
                {
                    basePanelDepth = parentPanel.depth;
                }

                // Clean top-right bar right beside centered "设置" title (shezi X:[-77..+77], Y:+223)
                GameObject root = new GameObject("__WemobaSkillMarginBar__");
                root.layer = uiLayer;
                root.transform.parent = ctrl.transform;
                root.transform.localPosition = new Vector3(310f, 223f, 0f);
                root.transform.localRotation = Quaternion.identity;
                root.transform.localScale = Vector3.one;

                UIPanel barPanel = root.AddComponent(typeof(UIPanel)) as UIPanel;
                if (barPanel != null)
                {
                    barPanel.depth = basePanelDepth + 60;
                }

                Color borderGold = new Color(0.84f, 0.67f, 0.28f, 0.90f);
                Color btnBg = new Color(0.12f, 0.18f, 0.28f, 0.94f);
                Color pillBg = new Color(0.08f, 0.12f, 0.20f, 0.94f);

                if (!WemobaWildRiftTargeting.FeatureHidden)
                {
                    // Centered cleanly on left side of "设置" title (absolute X = 310 - 610 = -300, Y = +223; no FPS button in battle).
                    _targetLabel = CreateButton(root, "BtnTargetStyle", WemobaWildRiftTargeting.Label, -610f, 0f, 176, 34, btnBg, borderGold, 10, uiLayer,
                        new UIEventListener.VoidDelegate(WemobaWildRiftTargeting.Cycle));
                    _pvpCancelBgs = null;
                    _pvpCancelLabels = null;
                }
                else
                {
                    _targetLabel = null;
                    // Top-left bar cleanly spaced: [自定义键位] + [修复黑屏]
                    CreateButton(root, "BtnCustomHud", "自定义键位", -606f, 0f, 146, 34, btnBg, borderGold, 10, uiLayer,
                        new UIEventListener.VoidDelegate(WemobaCustomHudLayout.Open));

                    // Bottom-right free strip (Y = -259 -> local Y = -482, right of "确定" button at X=+137):
                    // All 3 cancel modes split out side-by-side for direct 1-tap selection
                    GameObject cancelRow = new GameObject("PvpCancelModeRow");
                    cancelRow.layer = uiLayer;
                    cancelRow.transform.parent = root.transform;
                    cancelRow.transform.localPosition = new Vector3(108f, -482f, 0f);
                    cancelRow.transform.localRotation = Quaternion.identity;
                    cancelRow.transform.localScale = Vector3.one;

                    _pvpCancelBgs = new UITexture[3];
                    _pvpCancelLabels = new UILabel[3];
                    string[] cNames = new string[] { "指定区取消", "拖出范围", "双模式" };
                    int[] cWidths = new int[] { 102, 88, 76 };
                    float[] cXs = new float[] { -98f, 3f, 91f };
                    UIEventListener.VoidDelegate cDel = new UIEventListener.VoidDelegate(OnPvpCancelModeClicked);
                    for (int i = 0; i < 3; i++)
                    {
                        UITexture bgTex;
                        _pvpCancelLabels[i] = CreateSelectableButton(
                            cancelRow, "PvpCancel_" + i, cNames[i], cXs[i], 0f, cWidths[i], 36,
                            btnBg, borderGold, 10, uiLayer, cDel, out bgTex);
                        _pvpCancelBgs[i] = bgTex;
                    }
                }
                // Absolute X [-200,-92], to the left of title (starts -77).
                CreateButton(root, "BtnRepairRender", "修复黑屏", -456f, 0f, 108, 34, btnBg, borderGold, 10, uiLayer,
                    new UIEventListener.VoidDelegate(OnRepairRender));
                CreateButton(root, "BtnMarginMinus", "-", -160f, 0f, 38, 34, btnBg, borderGold, 10, uiLayer,
                    new UIEventListener.VoidDelegate(OnStepMinusClicked));
                _pvpValueLabel = CreateButton(root, "BtnMarginPreset", FormatMarginShort(), -52f, 0f, 168, 34, pillBg, borderGold, 10, uiLayer,
                    new UIEventListener.VoidDelegate(OnCyclePresetClicked));
                CreateButton(root, "BtnMarginPlus", "+", 56f, 0f, 38, 34, btnBg, borderGold, 10, uiLayer,
                    new UIEventListener.VoidDelegate(OnStepPlusClicked));
                _pvpSyncLabel = CreateButton(root, "BtnMarginSync", FormatSyncShort(), 134f, 0f, 106, 34, btnBg, borderGold, 10, uiLayer,
                    new UIEventListener.VoidDelegate(OnToggleSyncClicked));

                RefreshAllLabels();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaSkillMargin] AttachToPvpSettings failed: " + ex.Message);
            }
        }

        private static void OnRepairRender(GameObject go)
        {
            if (WemobaBattleRenderGuard.ForceDirectCameraOutput(BattleCamera.Instance))
                ShowToast("已切换主相机直出，若仍异常请切画质或重进");
            else
                ShowToast("战斗相机暂不可用，请稍后重试");
        }

        private static void OnStepMinusClicked(GameObject go)
        {
            int cur = GetRightInsetPermille();
            int next = cur - StepPermille;
            if (next < MinPermille) next = MinPermille;
            SetRightInsetPermille(next);
            ShowMarginToast();
        }

        private static void OnStepPlusClicked(GameObject go)
        {
            int cur = GetRightInsetPermille();
            int next = cur + StepPermille;
            if (next > MaxPermille) next = MaxPermille;
            SetRightInsetPermille(next);
            ShowMarginToast();
        }

        private static void OnCyclePresetClicked(GameObject go)
        {
            int cur = GetRightInsetPermille();
            int next = PresetPermilles[0];
            for (int i = 0; i < PresetPermilles.Length; i++)
            {
                if (PresetPermilles[i] > cur)
                {
                    next = PresetPermilles[i];
                    break;
                }
            }
            SetRightInsetPermille(next);
            ShowMarginToast();
        }

        private static void OnToggleSyncClicked(GameObject go)
        {
            bool next = !IsSyncLeftEnabled();
            SetSyncLeft(next);
            ShowToast(next ? "技能侧边距：左右对称同步内缩" : "技能侧边距：仅调整右侧技能区");
        }

        private static void ShowMarginToast()
        {
            float effRatio = GetBattleRightInsetRatio();
            int px = Mathf.RoundToInt(effRatio * (float)Screen.width);
            string pctStr = (_rightInsetPermille / 10).ToString() + "." + (_rightInsetPermille % 10).ToString() + "%";
            ShowToast("技能侧边距：" + pctStr + "（内缩 " + px + "px，已实时生效）");
        }

        private static string FormatMarginShort()
        {
            EnsureLoaded();
            string pctStr = (_rightInsetPermille / 10).ToString() + "." + (_rightInsetPermille % 10).ToString() + "%";
            return "技能边距:" + pctStr;
        }

        private static string FormatSyncShort()
        {
            EnsureLoaded();
            return _syncLeft ? "对称:开" : "对称:关";
        }

        private static void OnPvpCancelModeClicked(GameObject go)
        {
            if (go == null || string.IsNullOrEmpty(go.name)) return;
            const string prefix = "PvpCancel_";
            if (!go.name.StartsWith(prefix, StringComparison.Ordinal)) return;
            int mode;
            if (int.TryParse(go.name.Substring(prefix.Length), out mode))
            {
                WemobaSkillCancelFix.SetCancelMode(mode);
            }
        }

        internal static void RefreshAllLabels()
        {
            string mText = FormatMarginShort();
            string sText = FormatSyncShort();
            if (_pvpValueLabel != null) _pvpValueLabel.text = mText;
            if (_targetLabel != null) _targetLabel.text = WemobaWildRiftTargeting.Label;
            if (_pvpCancelBgs != null && _pvpCancelLabels != null)
            {
                int cur = WemobaSkillCancelFix.CancelMode;
                Color selBg = new Color(0.56f, 0.40f, 0.10f, 0.96f);
                Color normBg = new Color(0.12f, 0.18f, 0.28f, 0.94f);
                Color selText = new Color(1.0f, 0.96f, 0.72f, 1.0f);
                for (int i = 0; i < _pvpCancelBgs.Length && i < _pvpCancelLabels.Length; i++)
                {
                    bool active = (i == cur);
                    if (_pvpCancelBgs[i] != null) _pvpCancelBgs[i].color = active ? selBg : normBg;
                    if (_pvpCancelLabels[i] != null) _pvpCancelLabels[i].color = active ? selText : Color.white;
                }
            }
            if (_pvpSyncLabel != null) _pvpSyncLabel.text = sText;
            if (_sysMarginLabel != null) _sysMarginLabel.text = mText;
            if (_sysSyncLabel != null) _sysSyncLabel.text = _syncLeft ? "左右对称:开" : "左右对称:关";
        }

        private static UILabel CreateButton(
            GameObject parent, string name, string text, float x, float y,
            int w, int h, Color bgColor, Color borderColor, int depth, int layer,
            UIEventListener.VoidDelegate onClick)
        {
            UITexture unusedBg;
            return CreateSelectableButton(parent, name, text, x, y, w, h, bgColor, borderColor, depth, layer, onClick, out unusedBg);
        }

        private static UILabel CreateSelectableButton(
            GameObject parent, string name, string text, float x, float y,
            int w, int h, Color bgColor, Color borderColor, int depth, int layer,
            UIEventListener.VoidDelegate onClick, out UITexture bgTex)
        {
            GameObject btn = new GameObject(name);
            btn.layer = layer;
            btn.transform.parent = parent.transform;
            btn.transform.localPosition = new Vector3(x, y, 0f);
            btn.transform.localRotation = Quaternion.identity;
            btn.transform.localScale = Vector3.one;

            CreateSolidRect(btn, "Border", w + 2, h + 2, borderColor, depth, layer);
            bgTex = CreateSolidRect(btn, "Bg", w, h, bgColor, depth + 1, layer);

            BoxCollider col = btn.AddComponent(typeof(BoxCollider)) as BoxCollider;
            if (col != null)
            {
                col.size = new Vector3((float)w, (float)h, 2f);
                col.center = Vector3.zero;
            }

            UIEventListener ev = UIEventListener.Get(btn);
            if (ev != null) ev.onClick = onClick;

            GameObject lblObj = new GameObject("Label");
            lblObj.layer = layer;
            lblObj.transform.parent = btn.transform;
            lblObj.transform.localPosition = Vector3.zero;
            lblObj.transform.localRotation = Quaternion.identity;
            lblObj.transform.localScale = Vector3.one;

            UILabel lbl = lblObj.AddComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                if (_cachedTtfFont != null) lbl.trueTypeFont = _cachedTtfFont;
                else if (_cachedUiFont != null) lbl.bitmapFont = _cachedUiFont;
                lbl.fontSize = 17;
                lbl.width = w - 6;
                lbl.height = h - 4;
                lbl.color = Color.white;
                lbl.text = text;
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                lbl.alignment = NGUIText.Alignment.Center;
                lbl.depth = depth + 2;
            }
            return lbl;
        }

        private static UITexture CreateSolidRect(GameObject parent, string name, int w, int h, Color c, int depth, int layer)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent.transform;
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UITexture tex = go.AddComponent(typeof(UITexture)) as UITexture;
            if (tex != null)
            {
                tex.mainTexture = _whiteTex;
                tex.shader = Shader.Find("Unlit/Transparent Colored");
                tex.width = w;
                tex.height = h;
                tex.color = c;
                tex.depth = depth;
            }
            return tex;
        }

        private static void EnsureWhiteTex()
        {
            if (_whiteTex != null) return;
            _whiteTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            _whiteTex.SetPixels(new Color[] { Color.white, Color.white, Color.white, Color.white });
            _whiteTex.Apply(false, false);
            _whiteTex.hideFlags = HideFlags.HideAndDontSave;
        }

        private static void HarvestFont(GameObject root)
        {
            if (_cachedTtfFont != null || _cachedUiFont != null || root == null) return;
            try
            {
                Component[] comps = root.GetComponentsInChildren(typeof(UILabel), true);
                if (comps != null)
                {
                    for (int i = 0; i < comps.Length; i++)
                    {
                        UILabel l = comps[i] as UILabel;
                        if (l == null) continue;
                        if (l.trueTypeFont != null) { _cachedTtfFont = l.trueTypeFont; return; }
                        if (l.bitmapFont != null && _cachedUiFont == null) _cachedUiFont = l.bitmapFont;
                    }
                }
            }
            catch
            {
            }
        }

        private static void ShowToast(string msg)
        {
            try
            {
                TipsMgr.ShowTransParentTips(msg, Color.white, new Vector3(0f, 160f, 0f), 1.6f, string.Empty);
            }
            catch
            {
            }
        }
    }
}
