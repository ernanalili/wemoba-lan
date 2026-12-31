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

        private static UIButton _surrender;
        private static UIScrollView _settingsScroll;
        private static bool _settingsVisible;
        private static UILabel _pvpValueLabel;
        private static UILabel _targetLabel;
        private static UIToggle _syncToggle;
        private static readonly GameObject[] CancelChecks = new GameObject[3];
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
            Transform content = ctrl.transform.Find("Scroll View/GameObject");
            UIScrollView scroll = (UIScrollView)content.parent.GetComponent(typeof(UIScrollView));
            if (_settingsScroll == scroll) return;
            _settingsScroll = scroll;
            _surrender = ctrl.m_SurrenderBtn;
            _settingsVisible = false;

            Transform title = content.Find("biaoti2");
            Transform choice = content.Find("0/05");
            Transform volume = content.Find("MusicToggle/BGMusicVolume");
            float bottom = NGUIMath.CalculateRelativeWidgetBounds(content, content, false).min.y;
            UIPanel clip = (UIPanel)content.parent.GetComponent(typeof(UIPanel));
            GameObject group = NGUITools.AddChild(content.gameObject);
            group.name = "WemobaSettings";
            group.transform.localPosition = new Vector3(clip.baseClipRegion.x - content.localPosition.x, bottom - 54f, 0f);
            GameObject heading = Clone(group, title, "Title", 0, 0);
            ((UILabel)heading.transform.Find("Label").GetComponent(typeof(UILabel))).text = "拓展设置";

            Transform label = choice.Find("Label");
            string[] names = { "指定区取消", "拖出范围", "双模式" };
            for (int i = 0; i < names.Length; ++i)
            {
                GameObject option = NGUITools.AddChild(group);
                option.name = "Cancel" + i;
                option.transform.localPosition = new Vector3((i - 1) * 168, -61, 0);
                GameObject radio = Clone(option, choice.Find("Sprite"), "Radio", -54, 0);
                CancelChecks[i] = radio.transform.Find("Sprite").gameObject;
                Caption(option, label, names[i], 24, 0, 108);
                Click(option, 160, 54, OnPvpCancelModeClicked);
            }

            _pvpValueLabel = Caption(group, label, "", -122, -131, 210);
            Click(_pvpValueLabel.gameObject, 210, 48, OnCyclePresetClicked);
            // The child icons identify the signs. The outer sprite names are reversed.
            Click(Clone(group, volume.Find("sub"), "Minus", 86, -131), 54, 54, OnStepMinusClicked);
            Click(Clone(group, volume.Find("add"), "Plus", 188, -131), 54, 54, OnStepPlusClicked);

            Caption(group, label, "左右对称", -122, -201, 210);
            GameObject toggle = Clone(group, ctrl.m_IsPickPointMoveToggle.transform, "Symmetric", 137, -201);
            toggle.transform.Find("04").gameObject.SetActive(false);
            toggle.transform.Find("norm").localPosition = Vector3.zero;
            toggle.transform.Find("check").localPosition = Vector3.zero;
            _syncToggle = (UIToggle)toggle.GetComponent(typeof(UIToggle));
            // One click handler owns the preference. UIToggle.value drives its native check artwork.
            _syncToggle.enabled = false;
            _syncToggle.onChange.Clear();
            Click(toggle, 144, 56, OnToggleSyncClicked);

            Transform button = ctrl.m_SurrenderBtn.transform;
            ActionButton(group, button, "自定义键位", -116, -390, WemobaCustomHudLayout.Open);
            ActionButton(group, button, "修复黑屏", 116, -390, OnRepairRender);
            _targetLabel = WemobaWildRiftTargeting.FeatureHidden ? null :
                ActionButton(group, button, WemobaWildRiftTargeting.Label, 0, -464, WemobaWildRiftTargeting.Cycle);

            Component[] nodes = group.GetComponentsInChildren(typeof(Transform), true);
            for (int i = 0; i < nodes.Length; ++i)
            {
                GameObject go = nodes[i].gameObject;
                UIDragScrollView drag = go.GetComponent(typeof(UIDragScrollView)) as UIDragScrollView;
                if (drag == null) drag = (UIDragScrollView)go.AddComponent(typeof(UIDragScrollView));
                drag.scrollView = scroll;
            }
            // Attach after vertical drag binding so the slider owns horizontal drags.
            WemobaCameraSwipe.Attach(group, ctrl.m_BGMusicVolumeProgress, 0f, -308f, false);
            RefreshAllLabels();
        }

        // Init runs inside Awake, before the child scroll view is necessarily awake.
        // Reused panels also need to return to the first native option on each open.
        internal static void RefreshSettingsVisibility()
        {
            if (_settingsScroll == null) return;
            bool open = _settingsScroll.gameObject.activeInHierarchy;
            if (open && !_settingsVisible && _settingsScroll.panel != null)
            {
                if (_surrender != null && !WemobaLanSession.IsOnlineGame && !BattleUitls.IsLeagueMode() &&
                    !(BattleUitls.CurrentBattle != null && BattleUitls.CurrentBattle.IsGuideMode()))
                    _surrender.gameObject.SetActive(true);
                _settingsScroll.currentMomentum = Vector3.zero;
                _settingsScroll.ResetPosition();
                RefreshAllLabels();
            }
            _settingsVisible = open && _settingsScroll.panel != null;
        }

        private static GameObject Clone(GameObject parent, Transform source, string name, float x, float y)
        {
            GameObject go = NGUITools.AddChild(parent, source.gameObject);
            go.name = name;
            go.transform.localPosition = new Vector3(x, y, 0);
            go.SetActive(true);
            Component[] colliders = go.GetComponentsInChildren(typeof(BoxCollider), true);
            for (int i = 0; i < colliders.Length; ++i) ((BoxCollider)colliders[i]).enabled = false;
            return go;
        }

        private static void Click(GameObject go, int width, int height, UIEventListener.VoidDelegate callback)
        {
            BoxCollider box = go.GetComponent(typeof(BoxCollider)) as BoxCollider;
            if (box == null) box = (BoxCollider)go.AddComponent(typeof(BoxCollider));
            box.center = Vector3.zero;
            box.size = new Vector3(width, height, 2);
            box.enabled = true;
            UIButton button = go.GetComponent(typeof(UIButton)) as UIButton;
            if (button != null)
            {
                button.onClick.Clear();
                button.enabled = true;
            }
            UIEventListener.Get(go).onClick = callback;
        }

        private static UILabel Caption(GameObject parent, Transform source, string text, int x, int y, int width)
        {
            GameObject go = Clone(parent, source, "Caption", x, y);
            UILabel label = (UILabel)go.GetComponent(typeof(UILabel));
            label.rawPivot = UIWidget.Pivot.Center;
            label.alignment = NGUIText.Alignment.Center;
            label.SetDimensions(width, 32);
            label.fontSize = 21;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.text = text;
            return label;
        }

        private static UILabel ActionButton(GameObject parent, Transform source, string text, int x, int y,
            UIEventListener.VoidDelegate callback)
        {
            GameObject go = Clone(parent, source, "Action", x, y);
            Click(go, 176, 60, callback);
            ((UISprite)go.GetComponent(typeof(UISprite))).SetDimensions(176, 60);
            PauseEffect.MakeGray(go, false);
            UILabel label = (UILabel)go.transform.Find("Label").GetComponent(typeof(UILabel));
            label.SetDimensions(158, 36);
            label.fontSize = 22;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.text = text;
            return label;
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

        private static void OnPvpCancelModeClicked(GameObject go)
        {
            for (int i = 0; i < CancelChecks.Length; ++i)
                if (CancelChecks[i].transform.IsChildOf(go.transform))
                {
                    WemobaSkillCancelFix.SetCancelMode(i);
                    return;
                }
        }

        internal static void RefreshAllLabels()
        {
            string text = FormatMarginShort();
            if (_pvpValueLabel != null) _pvpValueLabel.text = text;
            if (_targetLabel != null) _targetLabel.text = WemobaWildRiftTargeting.Label;
            if (_syncToggle != null) _syncToggle.value = _syncLeft;
            for (int i = 0; i < CancelChecks.Length; ++i)
            {
                if (CancelChecks[i] == null) continue;
                bool selected = i == WemobaSkillCancelFix.CancelMode;
                CancelChecks[i].SetActive(selected);
                if (selected) ((UISprite)CancelChecks[i].GetComponent(typeof(UISprite))).alpha = 1f;
            }
            if (_settingsScroll != null) _settingsScroll.UpdateScrollbars(true);
            if (_sysMarginLabel != null) _sysMarginLabel.text = text;
            if (_sysSyncLabel != null) _sysSyncLabel.text = _syncLeft ? "左右对称:开" : "左右对称:关";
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
