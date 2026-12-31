using System;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 大厅【系统设置】（SystemSetingsCtrl）第 3 页签「个性设置」激活器与主题控制中心：
    /// - 激活并改造原被隐藏的第 3 页签（videoLeftBtn / videoRightPanel）为「个性设置」
    /// - 基础设置管理勿扰与省电特效，操作设置管理操控与单机选项，个性设置集中管理大厅主题。
    /// 严格遵守 Unity 4.6.7p3 / Mono 2.0 工程铁律（零 MonoBehaviour、零 OnGUI、零泛型 MethodSpec、零 Delegate.op_Equality、零 LINQ）。
    /// </summary>
    public static class WemobaHomeBgSettingsUi
    {
        private const string PrefBgmThemeKey = "wemoba_lobby_bgm_theme_v1";
        private const string PersonalRootName = "__WemobaPersonalRoot__";

        private static readonly string[] BgmShortNames = new string[]
        {
            "经典原版",
            "春节节日",
            "圣诞主题",
            "一周年"
        };

        private static readonly string[] BgmInterfacePaths = new string[]
        {
            "AudioEvent/Music/Interface",
            "AudioEvent/Music/Interface_festival",
            "AudioEvent/Music/Interface_christmas",
            "AudioEvent/Music/Interface_birthday"
        };

        private static readonly string[] BgmLoginPaths = new string[]
        {
            "AudioEvent/Music/Login",
            "AudioEvent/Music/Login_festival",
            "AudioEvent/Music/Login_christmas",
            "AudioEvent/Music/Login_birthday"
        };

        private static readonly Color ColorSelectedText = new Color(1.0f, 0.98f, 0.86f, 1.0f);
        private static readonly Color ColorNormalText = new Color(0.92f, 0.95f, 1.0f, 0.95f);
        private static readonly Color ColorSectionTitle = new Color(0.96f, 0.86f, 0.56f, 1.0f);
        private static readonly Color ColorHintText = new Color(0.76f, 0.82f, 0.90f, 0.92f);

        private static bool _bgmLoaded = false;
        private static int _bgmThemeIdx = 0;

        public delegate void ThemeRefreshCallback();

        private static ThemeRefreshCallback _externalRefreshCb;

        private static UIToggle _boundTabToggle;
        private static UIPanel _videoScrollPanel;
        private static GameObject _personalRoot;
        private static UIToggle _winterToggle;
        private static bool _syncingWinterToggle;

        private static UISprite[] _bgBtnSprites;
        private static UILabel[] _bgBtnLabels;
        private static int[] _bgBtnModes;

        private static UISprite[] _bgmBtnSprites;
        private static UILabel[] _bgmBtnLabels;

        private static UIToggle _presence, _allyTrim, _charOutline, _symmetric;
        private static UIProgressExtend _marginSlider;
        private static bool _syncingMargin;
        private static UILabel _marginTitle, _allyAfkLabel;
        private static readonly int[] BufferWindows = { 0, 120, 180 };
        private static readonly GameObject[] BufferChecks = new GameObject[3];
        private static GameObject[] _opCancelChecks;
        private static UILabel[] _opCancelLabels;

        private const string WildRiftOpSectionName = "__WemobaWildRiftOpSection__";
        private const string CustomHudOpBtnName = "__WemobaOpCustomHud__";
        private const string CancelOpSectionName = "__WemobaOpCancelSection__";
        private static readonly string[] CancelModeTitles = new string[]
        {
            "指定区域取消",
            "拖出范围取消",
            "双模式取消"
        };
        private static readonly string[] CancelModeHints = new string[]
        {
            "(拖入取消区)",
            "(原版滑出范围)",
            "(推荐·两者皆可)"
        };
        private static readonly string[] WildRiftOpBtnTitles = new string[]
        {
            "原版切敌",
            "手游头像锁敌",
            "手游头像+普攻拖拽"
        };
        private static readonly string[] WildRiftOpDescs = new string[]
        {
            "当前：保持游戏原版切敌与自动选敌逻辑",
            "当前：局内右侧显示敌方英雄头像，点击头像即刻精准锁敌（再点解锁）",
            "当前：支持头像锁敌 + 按住普攻键向任意敌方单位360°拖拽瞄准"
        };
        private static UISprite[] _opTargetSprites;
        private static UILabel[] _opTargetLabels;
        private static UILabel _opTargetDescLabel;

        // ==================== Public Static API Contract ====================

        public static int GetBgmThemeCount()
        {
            return BgmShortNames.Length;
        }

        public static string GetBgmShortName(int idx)
        {
            if (idx < 0 || idx >= BgmShortNames.Length)
            {
                return BgmShortNames[0];
            }
            return BgmShortNames[idx];
        }

        public static int GetSavedBgmTheme()
        {
            EnsureBgmLoaded();
            return _bgmThemeIdx;
        }

        public static void ApplySavedLobbyBgm(bool playNowIfInLobby)
        {
            EnsureBgmLoaded();
            try
            {
                string uiBgm = BgmInterfacePaths[_bgmThemeIdx];
                string loginBgm = BgmLoginPaths[_bgmThemeIdx];
                AudioDef.PATH_BGM_UI_BMG = uiBgm;
                AudioDef.PATH_BGM_MUSIC_LOGIN = loginBgm;

                if (playNowIfInLobby && BattleUitls.CurrentBattle == null && CoreEntry.bgmMgr != null)
                {
                    CoreEntry.bgmMgr.PlayBGM(uiBgm);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] ApplySavedLobbyBgm failed: " + ex.Message);
            }
        }

        public static void SetBgmTheme(int idx, bool showToast)
        {
            try
            {
                EnsureBgmLoaded();
                if (idx < 0 || idx >= BgmInterfacePaths.Length)
                {
                    idx = 0;
                }
                _bgmThemeIdx = idx;
                try
                {
                    PlayerPrefs.SetInt(PrefBgmThemeKey, _bgmThemeIdx);
                    PlayerPrefs.Save();
                }
                catch
                {
                }
                ApplySavedLobbyBgm(true);
                RefreshAllThemeViews();
                if (showToast)
                {
                    ShowToast("大厅主题音乐：" + BgmShortNames[_bgmThemeIdx] + "（已实时切换）");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] SetBgmTheme failed: " + ex.Message);
            }
        }

        public static void SetHomeBgModeAndApply(int mode, bool showToast)
        {
            WemobaHomeBgSwitcher.ApplyHomeBgLive(mode, showToast);
        }

        internal static void OnHomeBgResult(string key, int mode, bool showToast, bool success, bool live)
        {
            RefreshAllThemeViews();
            if (!showToast) return;
            string name = WemobaHomeBgSwitcher.GetBgFullNameByKey(key);
            if (!success)
            {
                ShowToast("首页背景：" + name + " 加载失败，已保留原背景");
                return;
            }
            string prefix = mode == WemobaHomeBgSwitcher.ModeRotateAll ? "首页轮播：" : "首页背景：";
            ShowToast(prefix + name + (live ? "（已实时生效）" : "（返回首页生效）"));
        }

        internal static void ShowBackgroundLoading(string key)
        {
            ShowToast("正在加载首页背景：" + WemobaHomeBgSwitcher.GetBgFullNameByKey(key));
        }

        public static void SetWinterFxAndApply(bool enabled, bool showToast)
        {
            try
            {
                bool liveApplied = WemobaHomeBgSwitcher.SetWinterFestivalFxEnabled(enabled);
                RefreshAllThemeViews();

                if (showToast)
                {
                    string suffix = liveApplied ? "（已实时生效）" : "（返回首页生效）";
                    string tip = enabled
                        ? ("冬季飘雪与红福装饰：已开启" + suffix)
                        : ("冬季飘雪与红福装饰：已关闭" + suffix);
                    ShowToast(tip);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] SetWinterFxAndApply failed: " + ex.Message);
            }
        }

        public static void RegisterExternalRefreshCallback(ThemeRefreshCallback cb)
        {
            _externalRefreshCb = cb;
        }

        public static void RefreshAllThemeViews()
        {
            try
            {
                RefreshPersonalTabViews();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] RefreshPersonalTabViews failed: " + ex.Message);
            }

            try
            {
                if (!object.ReferenceEquals(_externalRefreshCb, null))
                {
                    _externalRefreshCb();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] External refresh callback failed: " + ex.Message);
            }
        }

        public static void AttachToSystemSettings(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null)
            {
                return;
            }

            try
            {
                CleanupBaseSettingsFooterAndOtherSet(ctrl);
                AttachWildRiftTargetingToOperationTab(ctrl);
                AttachCustomHudButtonToOperationTab(ctrl);
                AttachOperationControls(ctrl);
                SetupPersonalSettingsTab(ctrl);
                RefreshAllThemeViews();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] AttachToSystemSettings failed: " + ex.Message);
            }
        }

        // ==================== Base Settings Cleanup ====================

        private static void CleanupBaseSettingsFooterAndOtherSet(SystemSetingsCtrl ctrl)
        {
            SetButtonActiveSafe(ctrl.m_FirstMovieCGButton, false);
            WemobaSkillMargin.AttachToSystemSettings(ctrl);
            SetButtonActiveSafe(ctrl.m_PlatformActiveButton, false);
            SetButtonActiveSafe(ctrl.m_ForumButton, false);
            SetButtonActiveSafe(ctrl.m_OfficialButton, false);

            // Hide legacy gamepad diagram section ("手柄操作说明" / HandelControlerSet) and collapse void height
            if (ctrl.m_GamepadSoundControlerLayer != null)
            {
                ctrl.m_GamepadSoundControlerLayer.SetActive(false);
            }
            if (ctrl.BaseSetPanel != null)
            {
                ctrl.BaseSetPanel.transform.parent.Find("buttom").gameObject.SetActive(false);
                UIScrollView baseSv = (UIScrollView)ctrl.BaseSetPanel.GetComponent(typeof(UIScrollView));
                Transform baseBgTr = ctrl.BaseSetPanel.transform.Find("BG");
                Transform spriteBgTr = (baseBgTr != null) ? baseBgTr.Find("SpriteBG") : null;
                if (spriteBgTr != null)
                {
                    Transform gamepadSet = spriteBgTr.Find("HandelControlerSet");
                    if (gamepadSet != null) gamepadSet.gameObject.SetActive(false);

                    spriteBgTr.Find("PushSet").gameObject.SetActive(false);
                    spriteBgTr.Find("OtherSet").gameObject.SetActive(false);
                    Transform checks = spriteBgTr.Find("BaseSet/checkbox");
                    Transform energy = checks.Find("RecvEnergyToggle");
                    energy.gameObject.SetActive(false);
                    _presence = AddSwitch(energy, "WemobaDoNotDisturb", "勿扰模式", energy.localPosition,
                        -276f, baseSv, PresenceChanged);
                    _allyTrim = AddSwitch(energy, "WemobaAllyTrim", "省电精简队友特效",
                        new Vector3(40f, energy.localPosition.y - 105f, 0f), -358f, baseSv, AllyTrimChanged);
                    bool inBattle = WemobaGraphicsQuality.IsInBattleScene();
                    Transform existingOutline = checks.Find("WemobaCharOutline");
                    if (inBattle)
                    {
                        if (existingOutline != null) existingOutline.gameObject.SetActive(false);
                        _charOutline = null;
                    }
                    else
                    {
                        _charOutline = AddSwitch(energy, "WemobaCharOutline", "角色描边",
                            new Vector3(40f, energy.localPosition.y - 210f, 0f), -276f, baseSv, CharOutlineChanged);
                        _charOutline.gameObject.SetActive(true);
                        _charOutline.value = WemobaGraphicsQuality.IsCharOutlineEnabled();
                    }
                    RefreshPresence();
                    _allyTrim.value = WemobaVfxBudget.TrimAllyNonUltInPowerSaver;

                    // Keep the native top edge at 268. Reserve room for the 3rd switch only outside battle.
                    Transform card = spriteBgTr.Find("bg");
                    ((UISprite)card.GetComponent(typeof(UISprite))).height = inBattle ? 600 : 704;
                    card.localPosition = new Vector3(card.localPosition.x, inBattle ? -32f : -84f, card.localPosition.z);
                }
                if (baseSv != null)
                {
                    baseSv.currentMomentum = Vector3.zero;
                    baseSv.ResetPosition();
                    baseSv.UpdateScrollbars(true);
                }
            }
        }

        private static UIToggle AddSwitch(Transform source, string name, string text, Vector3 position,
            float labelX, UIScrollView scroll, EventDelegate.Callback changed)
        {
            Transform existing = source.parent.Find(name);
            if (existing != null) return (UIToggle)existing.GetComponent(typeof(UIToggle));
            GameObject go = NGUITools.AddChild(source.parent.gameObject, source.gameObject);
            go.name = name;
            go.transform.localPosition = position;
            UIToggle toggle = (UIToggle)go.GetComponent(typeof(UIToggle));
            toggle.group = 0;
            toggle.instantTween = true;
            toggle.onChange.Clear();
            UIEventListener.Get(go).onClick = null;
            Transform help = go.transform.Find("Sprite");
            UILabel label = (UILabel)help.Find("Label").GetComponent(typeof(UILabel));
            label.transform.parent = go.transform;
            help.gameObject.SetActive(false);
            label.transform.localScale = Vector3.one;
            label.rawPivot = UIWidget.Pivot.Left;
            label.alignment = NGUIText.Alignment.Left;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.transform.localPosition = new Vector3(labelX, 31f, 0f);
            label.SetDimensions((int)(-172f - labelX), 32);
            label.fontSize = 22;
            label.color = Color.white;
            label.text = text;
            // A single hit target keeps both tapping and scrolling available over the caption.
            BoxCollider hit = (BoxCollider)go.GetComponent(typeof(BoxCollider));
            hit.center = new Vector3((labelX - 33f) * 0.5f, 31f, 0f);
            hit.size = new Vector3(-33f - labelX, 54f, 2f);
            BindDragScrollView(go, scroll);
            EventDelegate.Add(toggle.onChange, changed);
            go.SetActive(true);
            return toggle;
        }

        internal static void RefreshPresence()
        {
            if (_presence != null) _presence.value = WemobaLanSession.DoNotDisturb;
        }

        private static void PresenceChanged()
        {
            if (_presence.value != WemobaLanSession.DoNotDisturb) WemobaSocial.TogglePresence();
        }

        private static void AllyTrimChanged()
        {
            if (_allyTrim.value == WemobaVfxBudget.TrimAllyNonUltInPowerSaver) return;
            WemobaVfxBudget.ToggleAllyTrim();
            ShowToast(_allyTrim.value ? "省电档精简队友非大招特效：已开启" : "省电档精简队友非大招特效：已关闭");
        }

        private static void CharOutlineChanged()
        {
            if (_charOutline == null || _charOutline.value == WemobaGraphicsQuality.IsCharOutlineEnabled()) return;
            WemobaGraphicsQuality.SetCharOutlineEnabled(_charOutline.value);
            ShowToast(_charOutline.value ? "角色描边：已开启（进战生效）" : "角色描边：已关闭（进战生效）");
        }

        private static void SymmetricChanged()
        {
            if (_symmetric.value != WemobaSkillMargin.IsSyncLeftEnabled())
                WemobaSkillMargin.SetSyncLeft(_symmetric.value);
        }

        private static void AttachOperationControls(SystemSetingsCtrl ctrl)
        {
            Transform root = ctrl.OperSetPanel.transform.Find("BG");
            UIScrollView scroll = (UIScrollView)ctrl.OperSetPanel.GetComponent(typeof(UIScrollView));
            Transform point = ctrl.m_IsPickPointMoveToggle.transform;
            _symmetric = AddSwitch(point, "WemobaSymmetric", "左右对称",
                new Vector3(point.localPosition.x, ctrl.m_PickTargetToggle.transform.localPosition.y, 0f),
                -276f, scroll, SymmetricChanged);
            if (root.Find("WemobaCameraSwipe") == null)
            {
                Transform bg = root.Find("bg");
                for (int i = 0; i < bg.childCount; i++)
                {
                    UISprite card = bg.GetChild(i).GetComponent(typeof(UISprite)) as UISprite;
                    if (card == null || card.spriteName != "black_bg") continue;
                    Vector3 center = card.transform.localPosition;
                    float bottom = center.y - card.height * 0.5f;
                    float mid = bg.localPosition.x + center.x;
                    card.height += 360;
                    card.transform.localPosition = center - new Vector3(0f, 180f, 0f);
                    if (card.GetComponent(typeof(Collider)) == null) NGUITools.AddWidgetCollider(card.gameObject, true);
                    BindDragScrollView(card.gameObject, scroll);
                    _marginSlider = WemobaCameraSwipe.CloneSlider(root.gameObject, ctrl.m_BGMusicVolumeProgress,
                        "WemobaSkillMargin", mid - 232f, bottom - 56f, 17, out _marginTitle);
                    EventDelegate.Add(_marginSlider.onChange, MarginChanged);
                    UIProgressExtend camera = WemobaCameraSwipe.Attach(root.gameObject, ctrl.m_BGMusicVolumeProgress,
                        mid + 232f, bottom - 56f, true);
                    BindDragScrollView(_marginSlider.gameObject, scroll);
                    BindDragScrollView(camera.gameObject, scroll);
                    BuildOperationRows(ctrl, root, scroll, bottom);
                    break;
                }
            }
            if (scroll != null)
            {
                scroll.movement = UIScrollView.Movement.Vertical;
                scroll.mDisableMove = false;
                scroll.disableDragIfFits = false;
            }
            RefreshMarginControls();
            RefreshOperationRows();
            if (scroll != null) scroll.UpdateScrollbars(true);
        }

        internal static void RefreshMarginControls()
        {
            if (_symmetric != null) _symmetric.value = WemobaSkillMargin.IsSyncLeftEnabled();
            if (_marginSlider == null) return;
            int p = WemobaSkillMargin.GetRightInsetPermille();
            // The thumb snaps to the nearest stop. Preserve legacy values until the user moves it.
            _syncingMargin = true;
            try { _marginSlider.value = Mathf.RoundToInt(p / 5f) / 16f; }
            finally { _syncingMargin = false; }
            _marginTitle.text = "技能边距 " + (p / 10) + "." + (p % 10) + "%";
        }

        private static void MarginChanged()
        {
            if (_syncingMargin) return;
            int p = Mathf.RoundToInt(_marginSlider.value * 16f) * 5;
            if (p != WemobaSkillMargin.GetRightInsetPermille()) WemobaSkillMargin.SetRightInsetPermille(p);
        }

        private static void BuildOperationRows(SystemSetingsCtrl ctrl, Transform root, UIScrollView scroll, float bottom)
        {
            GameObject rows = NGUITools.AddChild(root.gameObject);
            rows.name = "WemobaOperationRows";
            rows.transform.localPosition = new Vector3(0f, bottom, 0f);
            int layer = rows.layer;
            Font ttf;
            UIFont bmp;
            HarvestFont(_opCancelLabels[0], ctrl.m_FirstMovieCGButton.gameObject, out ttf, out bmp);
            CreateSectionLabel(rows.transform, "BufferTitle", "技能预输入缓冲", -270f, -142f, 196, 32, 22,
                Color.white, UIWidget.Pivot.Left, NGUIText.Alignment.Left, layer, ttf, bmp);
            Transform radio = _opCancelChecks[0].transform.parent;
            for (int i = 0; i < BufferWindows.Length; ++i)
            {
                GameObject item = NGUITools.AddChild(rows);
                item.name = "Buffer_" + BufferWindows[i];
                item.transform.localPosition = new Vector3(20f + i * 198f, -142f, 0f);
                ((BoxCollider)item.AddComponent(typeof(BoxCollider))).size = new Vector3(178f, 64f, 2f);
                UIEventListener.Get(item).onClick = OnBufferClicked;
                BufferChecks[i] = AddRadio(item, radio, -58f, 0f);
                CreateSectionLabel(item.transform, "Label", i == 0 ? "关闭" : BufferWindows[i] + "ms",
                    18f, 0f, 112, 32, 22, Color.white, UIWidget.Pivot.Center, NGUIText.Alignment.Center, layer, ttf, bmp);
            }
            CreateSectionLabel(rows.transform, "AfkTitle", "单机我方挂机", -270f, -224f, 196, 32, 22,
                Color.white, UIWidget.Pivot.Left, NGUIText.Alignment.Left, layer, ttf, bmp);
            _allyAfkLabel = CreateSectionLabel(rows.transform, "AfkCount", "", 218f, -224f, 144, 32, 22,
                Color.white, UIWidget.Pivot.Center, NGUIText.Alignment.Center, layer, ttf, bmp);
            for (int i = 0; i < 2; ++i)
            {
                string sign = i == 0 ? "sub" : "add";
                GameObject step = NGUITools.AddChild(rows, ctrl.m_BGMusicVolumeProgress.transform.Find(sign).gameObject);
                step.name = sign;
                step.transform.localPosition = new Vector3(i == 0 ? 62f : 374f, -224f, 0f);
                ((UIButton)step.GetComponent(typeof(UIButton))).onClick.Clear();
                UIEventListener.Get(step).onClick = OnAllyAfkClicked;
            }
            GameObject spacer = NGUITools.AddChild(rows);
            spacer.name = "BottomSpacer";
            spacer.transform.localPosition = new Vector3(96f, -350f, 0f);
            ((UIWidget)spacer.AddComponent(typeof(UIWidget))).SetDimensions(100, 64);
            BindDragScrollView(rows, scroll);
        }

        private static void RefreshOperationRows()
        {
            int window = WemobaInputBuffer.IsEnabled ? WemobaInputBuffer.BufferWindowMs : 0;
            for (int i = 0; i < BufferChecks.Length; i++)
                if (BufferChecks[i] != null) BufferChecks[i].SetActive(window == BufferWindows[i]);
            int count = WemobaSingleplayerCampaign.GetOfflineAllyAfkCount();
            if (_allyAfkLabel != null) _allyAfkLabel.text = count == 0 ? "关" : count == 4 ? "全员" : count + "人";
        }

        private static void OnBufferClicked(GameObject go)
        {
            for (int i = 0; i < BufferChecks.Length; ++i)
                if (BufferChecks[i].transform.parent == go.transform)
                {
                    WemobaInputBuffer.SetBufferWindowMs(BufferWindows[i]);
                    RefreshOperationRows();
                    return;
                }
        }

        private static void OnAllyAfkClicked(GameObject go)
        {
            int count = WemobaSingleplayerCampaign.GetOfflineAllyAfkCount();
            WemobaSingleplayerCampaign.SetOfflineAllyAfkCount(Mathf.Clamp(count + (go.name == "add" ? 1 : -1), 0, 4));
            RefreshOperationRows();
        }

        private static void AttachCustomHudButtonToOperationTab(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null || ctrl.OperSetPanel == null || ctrl.m_FirstMovieCGButton == null) return;
            Transform opBgTr = ctrl.OperSetPanel.transform.Find("BG");
            if (opBgTr == null) return;

            UIScrollView opSv = ctrl.OperSetPanel.GetComponent(typeof(UIScrollView)) as UIScrollView;
            int uiLayer = opBgTr.gameObject.layer;
            Font ttfFont = null;
            UIFont bmpFont = null;
            UILabel anyOpLbl = (UILabel)opBgTr.Find("Sprite/Label").GetComponent(typeof(UILabel));
            HarvestFont(anyOpLbl, ctrl.m_FirstMovieCGButton.gameObject, out ttfFont, out bmpFont);

            // 1. Place "自定义键位布局" cleanly in the empty right half of the "操作模式" top header bar (Y=196)
            if (opBgTr.Find(CustomHudOpBtnName) == null)
            {
                GameObject holder = new GameObject(CustomHudOpBtnName);
                holder.layer = uiLayer;
                holder.transform.parent = opBgTr;
                holder.transform.localPosition = Vector3.zero;
                holder.transform.localRotation = Quaternion.identity;
                holder.transform.localScale = Vector3.one;

                UISprite sp;
                UILabel lb;
                CloneOptionButton(
                    ctrl.m_FirstMovieCGButton.gameObject, holder.transform, "BtnOpCustomHud", "自定义键位布局",
                    420f, 196f, 208, 48, 20,
                    new UIEventListener.VoidDelegate(WemobaCustomHudLayout.OpenFromLobby),
                    out sp, out lb);
                if (sp != null) { sp.color = Color.white; sp.depth = 6; }
                if (lb != null) { lb.color = Color.white; lb.depth = 7; }
                BindDragScrollView(holder, opSv);
            }

            // 2. Insert dedicated native-styled "取消施法模式" 3-way radio section between "操作模式" and "选敌模式"
            if (opBgTr.Find(CancelOpSectionName) != null)
            {
                RefreshCancelModeLabel();
                return;
            }

            const float shiftY = -188f;
            Transform bgGroup = null;
            GameObject headerStripTpl = null;
            GameObject dividerLineTpl = null;
            GameObject titlePillTpl = null;
            GameObject radioToggleTpl = null;

            for (int i = 0; i < opBgTr.childCount; i++)
            {
                Transform ch = opBgTr.GetChild(i);
                if (ch == null || ch.name == CustomHudOpBtnName) continue;
                string nm = ch.name;
                if (nm == "bg")
                {
                    bgGroup = ch;
                    for (int j = 0; j < ch.childCount; j++)
                    {
                        Transform sub = ch.GetChild(j);
                        if (sub == null) continue;
                        UISprite bgSp = sub.GetComponent(typeof(UISprite)) as UISprite;
                        if (bgSp != null && bgSp.height >= 1000)
                        {
                            bgSp.height += 188;
                            Vector3 bp = sub.localPosition;
                            sub.localPosition = new Vector3(bp.x, bp.y - 94f, bp.z);
                        }
                        else
                        {
                            if (bgSp != null && bgSp.spriteName == "baikuai" && headerStripTpl == null)
                                headerStripTpl = sub.gameObject;
                            if (bgSp != null && bgSp.spriteName == "T_Icon_BlackXian_01" && dividerLineTpl == null)
                                dividerLineTpl = sub.gameObject;
                            if (sub.localPosition.y < -70f)
                            {
                                Vector3 bp = sub.localPosition;
                                sub.localPosition = new Vector3(bp.x, bp.y + shiftY, bp.z);
                            }
                        }
                    }
                }
                else if (nm == "checkbox")
                {
                    for (int j = 0; j < ch.childCount; j++)
                    {
                        Transform sub = ch.GetChild(j);
                        if (sub == null) continue;
                        if (radioToggleTpl == null && sub.name == "2" && sub.localPosition.y > 50f)
                            radioToggleTpl = sub.gameObject;
                        // checkbox parent sits at Y=-23.7, so localY < -46 corresponds to BG Y < -70
                        if (sub.localPosition.y < -46f)
                        {
                            Vector3 bp = sub.localPosition;
                            sub.localPosition = new Vector3(bp.x, bp.y + shiftY, bp.z);
                        }
                    }
                }
                else
                {
                    if (titlePillTpl == null && nm == "Sprite" && ch.localPosition.y < -80f && ch.localPosition.y > -160f)
                        titlePillTpl = ch.gameObject;
                    if (ch.localPosition.y < -70f)
                    {
                        Vector3 bp = ch.localPosition;
                        ch.localPosition = new Vector3(bp.x, bp.y + shiftY, bp.z);
                    }
                }
            }

            // Native section header bar aligned with bgGroup (X=66 inside bgGroup -> BG X=96)
            if (bgGroup != null)
            {
                if (headerStripTpl != null)
                {
                    GameObject strip = UnityEngine.Object.Instantiate(headerStripTpl) as GameObject;
                    if (strip != null)
                    {
                        strip.name = "__WemobaCancelStrip__";
                        strip.transform.parent = bgGroup;
                        strip.transform.localPosition = new Vector3(66f, -115f, 0f);
                        strip.transform.localRotation = Quaternion.identity;
                        strip.transform.localScale = Vector3.one;
                    }
                }
                if (dividerLineTpl != null)
                {
                    GameObject topLine = UnityEngine.Object.Instantiate(dividerLineTpl) as GameObject;
                    if (topLine != null)
                    {
                        topLine.name = "__WemobaCancelLineTop__";
                        topLine.transform.parent = bgGroup;
                        topLine.transform.localPosition = new Vector3(66f, -72f, 0f);
                        topLine.transform.localRotation = Quaternion.identity;
                        topLine.transform.localScale = Vector3.one;
                    }
                    GameObject botLine = UnityEngine.Object.Instantiate(dividerLineTpl) as GameObject;
                    if (botLine != null)
                    {
                        botLine.name = "__WemobaCancelLineBot__";
                        botLine.transform.parent = bgGroup;
                        botLine.transform.localPosition = new Vector3(66f, -158f, 0f);
                        botLine.transform.localRotation = Quaternion.identity;
                        botLine.transform.localScale = Vector3.one;
                    }
                }
            }

            GameObject sec = new GameObject(CancelOpSectionName);
            sec.layer = uiLayer;
            sec.transform.parent = opBgTr;
            sec.transform.localPosition = Vector3.zero;
            sec.transform.localRotation = Quaternion.identity;
            sec.transform.localScale = Vector3.one;

            if (titlePillTpl != null)
            {
                GameObject pill = UnityEngine.Object.Instantiate(titlePillTpl) as GameObject;
                if (pill != null)
                {
                    pill.name = "CancelModeTitle";
                    pill.transform.parent = sec.transform;
                    pill.transform.localPosition = new Vector3(66f, -117f, 0f);
                    pill.transform.localRotation = Quaternion.identity;
                    pill.transform.localScale = Vector3.one;
                    UILabel pLbl = (UILabel)pill.transform.Find("Label").GetComponent(typeof(UILabel));
                    if (pLbl != null)
                    {
                        pLbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                        pLbl.rawPivot = UIWidget.Pivot.Center;
                        pLbl.alignment = NGUIText.Alignment.Center;
                        pLbl.transform.localPosition = Vector3.zero;
                        pLbl.SetDimensions(184, 30);
                        pLbl.text = "取消施法模式";
                        pLbl.MarkAsChanged();
                    }
                }
            }
            else
            {
                CreateSectionLabel(
                    sec.transform, "CancelModeTitle", "取消施法模式",
                    66f, -117f, 220, 32, 22, ColorSectionTitle,
                    UIWidget.Pivot.Center, NGUIText.Alignment.Center, uiLayer, ttfFont, bmpFont);
            }

            // Build 3 native-style radio checkmarks side-by-side: 指定区域取消 | 拖出范围取消 | 双模式取消
            _opCancelChecks = new GameObject[3];
            _opCancelLabels = new UILabel[3];
            float[] colX = new float[] { -224f, 96f, 416f };
            UIEventListener.VoidDelegate cancelDel = new UIEventListener.VoidDelegate(OnOpCancelModeRadioClicked);
            for (int i = 0; i < 3; i++)
            {
                GameObject item = new GameObject("OpCancelMode_" + i);
                item.layer = uiLayer;
                item.transform.parent = sec.transform;
                item.transform.localPosition = new Vector3(colX[i], -206f, 0f);
                item.transform.localRotation = Quaternion.identity;
                item.transform.localScale = Vector3.one;

                BoxCollider col = item.AddComponent(typeof(BoxCollider)) as BoxCollider;
                if (col != null)
                {
                    col.size = new Vector3(296f, 82f, 2f);
                    col.center = new Vector3(0f, -6f, 0f);
                }
                UIEventListener ev = UIEventListener.Get(item);
                if (ev != null) ev.onClick = cancelDel;

                UILabel mainLbl = CreateSectionLabel(
                    item.transform, "MainLbl", CancelModeTitles[i],
                    -24f, 6f, 184, 30, 22, ColorNormalText,
                    UIWidget.Pivot.Center, NGUIText.Alignment.Center, uiLayer, ttfFont, bmpFont);
                _opCancelLabels[i] = mainLbl;

                CreateSectionLabel(
                    item.transform, "SubLbl", CancelModeHints[i],
                    -24f, -24f, 196, 24, 16, ColorHintText,
                    UIWidget.Pivot.Center, NGUIText.Alignment.Center, uiLayer, ttfFont, bmpFont);

                _opCancelChecks[i] = AddRadio(item, radioToggleTpl.transform, 90f, -6f);
            }

            BindDragScrollView(sec, opSv);
            if (opSv != null)
            {
                opSv.UpdateScrollbars(true);
            }
            RefreshCancelModeLabel();
        }

        private static void OnOpCancelModeRadioClicked(GameObject go)
        {
            if (go == null || string.IsNullOrEmpty(go.name)) return;
            const string prefix = "OpCancelMode_";
            if (!go.name.StartsWith(prefix, StringComparison.Ordinal)) return;
            int mode;
            if (int.TryParse(go.name.Substring(prefix.Length), out mode))
            {
                WemobaSkillCancelFix.SetCancelMode(mode);
            }
        }

        private static GameObject AddRadio(GameObject item, Transform template, float x, float y)
        {
            GameObject norm = NGUITools.AddChild(item, template.Find("norm").gameObject);
            norm.name = "norm";
            norm.transform.localPosition = new Vector3(x, y, 0f);
            norm.SetActive(true);
            GameObject check = NGUITools.AddChild(item, template.Find("check").gameObject);
            check.name = "check";
            check.transform.localPosition = new Vector3(x + 2f, y - 2f, 0f);
            ((UISprite)check.GetComponent(typeof(UISprite))).alpha = 1f;
            return check;
        }

        internal static void BindDragScrollView(GameObject root, UIScrollView sv)
        {
            if (root == null || sv == null || root.GetComponent(typeof(UISlider)) != null) return;
            Collider hit = root.GetComponent(typeof(Collider)) as Collider;
            if ((hit == null || !hit.enabled) && root.GetComponent(typeof(UILabel)) != null)
            {
                hit = NGUITools.AddWidgetCollider(root, true);
                hit.enabled = true;
            }
            if (hit != null && hit.enabled)
            {
                UIDragScrollView drag = root.GetComponent(typeof(UIDragScrollView)) as UIDragScrollView;
                if (drag == null) drag = (UIDragScrollView)root.AddComponent(typeof(UIDragScrollView));
                drag.scrollView = sv;
                drag.enabled = true;
                // Child labels must not intercept their parent button or radio click.
                return;
            }
            Transform t = root.transform;
            for (int i = 0; i < t.childCount; ++i)
                BindDragScrollView(t.GetChild(i).gameObject, sv);
        }

        // ==================== Tab 2: Wild Rift Target-Lock Section inside Operation Tab ====================

        private static void AttachWildRiftTargetingToOperationTab(SystemSetingsCtrl ctrl)
        {
            if (WemobaWildRiftTargeting.FeatureHidden) return;
            if (ctrl == null || ctrl.OperSetPanel == null || ctrl.m_FirstMovieCGButton == null)
            {
                return;
            }
            Transform opBgTr = ctrl.OperSetPanel.transform.Find("BG");
            if (opBgTr == null)
            {
                return;
            }
            if (opBgTr.Find(WildRiftOpSectionName) != null)
            {
                RefreshTargetStyle();
                return;
            }

            const float shiftY = -140f;
            for (int i = 0; i < opBgTr.childCount; i++)
            {
                Transform ch = opBgTr.GetChild(i);
                if (ch == null) continue;
                string nm = ch.name;
                if (nm == "bg")
                {
                    for (int j = 0; j < ch.childCount; j++)
                    {
                        Transform sub = ch.GetChild(j);
                        if (sub == null) continue;
                        UISprite bgSp = sub.GetComponent(typeof(UISprite)) as UISprite;
                        if (bgSp != null && bgSp.height >= 1000)
                        {
                            bgSp.height += 140;
                            Vector3 bp = sub.localPosition;
                            sub.localPosition = new Vector3(bp.x, bp.y - 70f, bp.z);
                        }
                        else if (sub.localPosition.y < -370f)
                        {
                            Vector3 bp = sub.localPosition;
                            sub.localPosition = new Vector3(bp.x, bp.y + shiftY, bp.z);
                        }
                    }
                }
                else if (nm == "checkbox")
                {
                    for (int j = 0; j < ch.childCount; j++)
                    {
                        Transform sub = ch.GetChild(j);
                        if (sub != null && sub.localPosition.y < -370f)
                        {
                            Vector3 bp = sub.localPosition;
                            sub.localPosition = new Vector3(bp.x, bp.y + shiftY, bp.z);
                        }
                    }
                }
                else if (ch.localPosition.y < -370f)
                {
                    Vector3 bp = ch.localPosition;
                    ch.localPosition = new Vector3(bp.x, bp.y + shiftY, bp.z);
                }
            }

            int uiLayer = opBgTr.gameObject.layer;
            Font ttfFont = null;
            UIFont bmpFont = null;
            UILabel anyOpLbl = (UILabel)opBgTr.Find("Sprite/Label").GetComponent(typeof(UILabel));
            HarvestFont(anyOpLbl, ctrl.m_FirstMovieCGButton.gameObject, out ttfFont, out bmpFont);

            GameObject sec = new GameObject(WildRiftOpSectionName);
            sec.layer = uiLayer;
            sec.transform.parent = opBgTr;
            sec.transform.localPosition = Vector3.zero;
            sec.transform.localRotation = Quaternion.identity;
            sec.transform.localScale = Vector3.one;

            CreateSectionLabel(
                sec.transform, "Title", "LOL手游切敌模式",
                -288f, -382f, 200, 30, 22, ColorSectionTitle,
                UIWidget.Pivot.Left, NGUIText.Alignment.Left, uiLayer, ttfFont, bmpFont);

            CreateSectionLabel(
                sec.transform, "Hint", "支持敌方头像锁敌与普攻拖拽瞄准（点击即时生效）",
                -82f, -382f, 600, 28, 17, ColorHintText,
                UIWidget.Pivot.Left, NGUIText.Alignment.Left, uiLayer, ttfFont, bmpFont);

            _opTargetSprites = new UISprite[3];
            _opTargetLabels = new UILabel[3];
            UIEventListener.VoidDelegate clickDel = new UIEventListener.VoidDelegate(OnOpWildRiftStyleClicked);
            float[] xs = new float[] { -160f, 116f, 392f };
            for (int i = 0; i < 3; i++)
            {
                UISprite sp;
                UILabel lb;
                CloneOptionButton(
                    ctrl.m_FirstMovieCGButton.gameObject, sec.transform, "WildRiftStyle_" + i,
                    WildRiftOpBtnTitles[i],
                    xs[i], -438f, 256, 50, 20, clickDel, out sp, out lb);
                _opTargetSprites[i] = sp;
                _opTargetLabels[i] = lb;
            }

            _opTargetDescLabel = CreateSectionLabel(
                sec.transform, "ModeDesc", WildRiftOpDescs[0],
                -288f, -486f, 808, 28, 17, ColorHintText,
                UIWidget.Pivot.Left, NGUIText.Alignment.Left, uiLayer, ttfFont, bmpFont);

            UIScrollView sv = ctrl.OperSetPanel.GetComponent(typeof(UIScrollView)) as UIScrollView;
            if (sv != null)
            {
                sv.UpdateScrollbars(true);
            }
            RefreshTargetStyle();
        }

        private static void OnOpWildRiftStyleClicked(GameObject go)
        {
            if (go == null || string.IsNullOrEmpty(go.name))
            {
                return;
            }
            const string prefix = "WildRiftStyle_";
            if (!go.name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return;
            }
            int style;
            if (int.TryParse(go.name.Substring(prefix.Length), out style))
            {
                WemobaWildRiftTargeting.SetStyle(style, true);
            }
        }

        // ==================== Tab 3: Personal Settings Setup ====================

        private static void SetupPersonalSettingsTab(SystemSetingsCtrl ctrl)
        {
            if (ctrl.videoLeftBtn == null || ctrl.videoRightPanel == null)
            {
                return;
            }

            // 1. Activate both left tab button and right panel container
            ctrl.videoLeftBtn.SetActive(true);
            ctrl.videoRightPanel.SetActive(true);

            // 2. Rename left tab 3 labels ("录像设置" -> "个性设置")
            Component[] tabLabels = ctrl.videoLeftBtn.GetComponentsInChildren(typeof(UILabel), true);
            if (tabLabels != null)
            {
                for (int i = 0; i < tabLabels.Length; i++)
                {
                    UILabel lbl = tabLabels[i] as UILabel;
                    if (lbl != null)
                    {
                        lbl.text = "个性设置";
                    }
                }
            }

            // 3. Locate group == 2 UIToggle on videoLeftBtn and bind change callback once
            UIToggle group2Toggle = FindGroup2Toggle(ctrl.videoLeftBtn);
            if (group2Toggle != null && _boundTabToggle != group2Toggle)
            {
                _boundTabToggle = group2Toggle;
                EventDelegate.Add(group2Toggle.onChange, new EventDelegate.Callback(OnPersonalTabToggleChanged));
            }

            // 4. Locate Scroll View & BG inside VideoRecorder
            Transform scrollTr = ctrl.videoRightPanel.transform.Find("Scroll View");
            _videoScrollPanel = (scrollTr != null) ? (scrollTr.GetComponent(typeof(UIPanel)) as UIPanel) : null;
            Transform bgTr = (scrollTr != null) ? scrollTr.Find("BG") : null;
            if (bgTr == null)
            {
                return;
            }

            // Update panel header title ("录像设置" -> "个性与主题设置")
            Transform headerLblTr = bgTr.Find("Sprite/Label");
            UILabel headerLbl = (headerLblTr != null) ? (headerLblTr.GetComponent(typeof(UILabel)) as UILabel) : null;
            if (headerLbl != null)
            {
                headerLbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                headerLbl.rawPivot = UIWidget.Pivot.Center;
                headerLbl.alignment = NGUIText.Alignment.Center;
                headerLbl.transform.localPosition = Vector3.zero;
                headerLbl.SetDimensions(184, 30);
                headerLbl.text = "个性与主题设置";
            }

            // Hide legacy video recorder elements
            if (ctrl.videoQualityGo != null) ctrl.videoQualityGo.SetActive(false);
            if (ctrl.openMyVideoBtn != null) ctrl.openMyVideoBtn.SetActive(false);
            if (ctrl.videoLabel1 != null && ctrl.videoLabel1.gameObject != null) ctrl.videoLabel1.gameObject.SetActive(false);
            if (ctrl.videoLabel2 != null && ctrl.videoLabel2.gameObject != null) ctrl.videoLabel2.gameObject.SetActive(false);

            // 5. Repurpose native OpenVideoToggle -> Winter Snow & Red-Fu switch
            SetupWinterToggle(ctrl);

            // 6. Build or reuse __WemobaPersonalRoot__ & enable full vertical scrolling
            ConfigurePersonalScrollContainer(bgTr);
            Transform existingRoot = bgTr.Find(PersonalRootName);
            if (existingRoot == null)
            {
                BuildPersonalPanelContent(ctrl, bgTr, headerLbl);
            }
            else
            {
                _personalRoot = existingRoot.gameObject;
            }
            UIScrollView personalSv = (_videoScrollPanel != null)
                ? (_videoScrollPanel.GetComponent(typeof(UIScrollView)) as UIScrollView) : null;
            if (_personalRoot != null && personalSv != null)
            {
                BindDragScrollView(_personalRoot, personalSv);
            }

            // 7. Sync initial visibility so inactive transparent tab NEVER intercepts Tab 1/2 clicks
            bool isTabSelected = (group2Toggle != null && group2Toggle.value);
            if (!isTabSelected)
            {
                UIWidget vrWidget = ctrl.videoRightPanel.GetComponent(typeof(UIWidget)) as UIWidget;
                if (vrWidget != null)
                {
                    vrWidget.alpha = 0f;
                }
            }
            ApplyPersonalTabVisibility(isTabSelected);
        }

        private static void SetupWinterToggle(SystemSetingsCtrl ctrl)
        {
            _winterToggle = ctrl.videoRecorderToggle;
            if (_winterToggle == null || _winterToggle.gameObject == null)
            {
                return;
            }

            // Parent is BG/checkbox (Y = -23.66), child controls offset Y = +32 -> local Y = 104 lands cleanly at BG Y ≈ +112
            _winterToggle.transform.localPosition = new Vector3(6.88f, 104f, 0f);

            Transform spriteTr = _winterToggle.transform.Find("Sprite");
            if (spriteTr != null)
            {
                // Disable stale "?" video-recorder tooltip trigger while keeping its child Label visible
                Component tipsCtrl = spriteTr.GetComponent(typeof(ShowTipsPromptCtrl));
                MonoBehaviour tipsMb = tipsCtrl as MonoBehaviour;
                if (tipsMb != null) tipsMb.enabled = false;

                BoxCollider tipCol = spriteTr.GetComponent(typeof(BoxCollider)) as BoxCollider;
                if (tipCol != null) tipCol.enabled = false;

                UISprite tipIcon = spriteTr.GetComponent(typeof(UISprite)) as UISprite;
                if (tipIcon != null) tipIcon.enabled = false;

                Transform lblTr = spriteTr.Find("Label");
                UILabel titleLbl = (lblTr != null) ? (lblTr.GetComponent(typeof(UILabel)) as UILabel) : null;
                if (titleLbl != null)
                {
                    titleLbl.text = "飘雪红福";
                }
            }

            // Completely replace legacy OnOpenVideoRecorderToggle click handler
            UIEventListener ev = UIEventListener.Get(_winterToggle.gameObject);
            if (ev != null)
            {
                ev.onClick = null;
            }

            EventDelegate.Add(_winterToggle.onChange, new EventDelegate.Callback(OnWinterToggleChanged));
            SyncWinterToggle();
        }

        private static void BuildPersonalPanelContent(SystemSetingsCtrl ctrl, Transform bgTr, UILabel fontSourceLabel)
        {
            GameObject btnTemplate = ctrl.m_FirstMovieCGButton.gameObject;
            int uiLayer = bgTr.gameObject.layer;

            GameObject root = new GameObject(PersonalRootName);
            root.layer = uiLayer;
            root.transform.parent = bgTr;
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.identity;
            root.transform.localScale = Vector3.one;
            _personalRoot = root;

            Font ttfFont = null;
            UIFont bmpFont = null;
            HarvestFont(fontSourceLabel, btnTemplate, out ttfFont, out bmpFont);

            // Section 1 right-side hint next to OpenVideoToggle (Y ≈ +112), aligned inside BG X ∈ [-288, +520]
            CreateSectionLabel(
                root.transform, "WinterFxHint", "开关首页雪花与底栏红福装饰（实时生效）",
                20f, 112f, 500, 28, 18, ColorHintText,
                UIWidget.Pivot.Left, NGUIText.Alignment.Left, uiLayer, ttfFont, bmpFont);

            // Section 2: Home Dynamic Background (11 buttons: Rotate + 10 official BGs, 2 rows x 6 cols, X ∈ [-288, +518])
            CreateSectionLabel(
                root.transform, "SecTitle_HomeBg", "首页动态背景",
                -288f, 64f, 300, 30, 22, ColorSectionTitle,
                UIWidget.Pivot.Left, NGUIText.Alignment.Left, uiLayer, ttfFont, bmpFont);

            int bgCount = WemobaHomeBgSwitcher.BgCount;
            int totalBgBtns = bgCount + 1;
            _bgBtnSprites = new UISprite[totalBgBtns];
            _bgBtnLabels = new UILabel[totalBgBtns];
            _bgBtnModes = new int[totalBgBtns];

            UIEventListener.VoidDelegate bgClickDel = new UIEventListener.VoidDelegate(OnBgModeBtnClicked);
            for (int i = 0; i < totalBgBtns; i++)
            {
                int mode = (i == 0) ? WemobaHomeBgSwitcher.ModeRotateAll : (i - 1);
                int row = i / 6;
                int col = i % 6;
                float bx = -225f + (float)col * 136f;
                float by = (row == 0) ? 18f : -36f;

                _bgBtnModes[i] = mode;
                UISprite sp;
                UILabel lb;
                CloneOptionButton(
                    btnTemplate, root.transform, "BgMode_" + mode,
                    WemobaHomeBgSwitcher.GetBgShortNameByIndex(mode),
                    bx, by, 126, 44, 18, bgClickDel, out sp, out lb);
                _bgBtnSprites[i] = sp;
                _bgBtnLabels[i] = lb;
            }

            // Section 3: Lobby Theme BGM (4 buttons, 1 row x 4 cols, X ∈ [-288, +520])
            CreateSectionLabel(
                root.transform, "SecTitle_LobbyBgm", "大厅主题音乐",
                -288f, -92f, 300, 30, 22, ColorSectionTitle,
                UIWidget.Pivot.Left, NGUIText.Alignment.Left, uiLayer, ttfFont, bmpFont);

            int bgmCount = BgmShortNames.Length;
            _bgmBtnSprites = new UISprite[bgmCount];
            _bgmBtnLabels = new UILabel[bgmCount];

            UIEventListener.VoidDelegate bgmClickDel = new UIEventListener.VoidDelegate(OnBgmThemeBtnClicked);
            for (int i = 0; i < bgmCount; i++)
            {
                float bx = -193f + (float)i * 206f;
                UISprite sp;
                UILabel lb;
                CloneOptionButton(
                    btnTemplate, root.transform, "BgmTheme_" + i,
                    BgmShortNames[i],
                    bx, -138f, 190, 46, 19, bgmClickDel, out sp, out lb);
                _bgmBtnSprites[i] = sp;
                _bgmBtnLabels[i] = lb;
            }
        }

        private static void ConfigurePersonalScrollContainer(Transform bgTr)
        {
            if (bgTr == null || _videoScrollPanel == null) return;
            UIScrollView scroll = _videoScrollPanel.GetComponent(typeof(UIScrollView)) as UIScrollView;
            if (scroll != null)
            {
                scroll.movement = UIScrollView.Movement.Vertical;
                scroll.mDisableMove = false;
                scroll.disableDragIfFits = true;
                scroll.dragEffect = UIScrollView.DragEffect.MomentumAndSpring;
                scroll.restrictWithinPanel = true;
            }

            // Header ends at 150. The music buttons end at -161 with 25 px of padding.
            Transform bgHolder = bgTr.Find("bg");
            if (bgHolder != null)
            {
                for (int i = 0; i < bgHolder.childCount; i++)
                {
                    Transform ch = bgHolder.GetChild(i);
                    if (ch == null) continue;
                    UISprite sp = ch.GetComponent(typeof(UISprite)) as UISprite;
                    if (sp != null && sp.spriteName == "black_bg")
                    {
                        sp.height = 336;
                        Vector3 p = ch.localPosition;
                        ch.localPosition = new Vector3(p.x, -18f, p.z);
                    }
                }
            }

            // Ensure BG itself has a full-area BoxCollider + UIDragScrollView so dragging blank background scrolls smoothly
            BoxCollider bgCol = bgTr.GetComponent(typeof(BoxCollider)) as BoxCollider;
            if (bgCol == null)
            {
                bgCol = bgTr.gameObject.AddComponent(typeof(BoxCollider)) as BoxCollider;
            }
            if (bgCol != null)
            {
                bgCol.center = new Vector3(96f, 24f, 0f);
                bgCol.size = new Vector3(1008f, 420f, 2f);
                bgCol.enabled = true;
            }
            UIDragScrollView bgDrag = bgTr.GetComponent(typeof(UIDragScrollView)) as UIDragScrollView;
            if (bgDrag == null)
            {
                bgDrag = bgTr.gameObject.AddComponent(typeof(UIDragScrollView)) as UIDragScrollView;
            }
            if (bgDrag != null && scroll != null)
            {
                bgDrag.scrollView = scroll;
            }
        }

        internal static void RefreshCancelModeLabel()
        {
            int cur = WemobaSkillCancelFix.CancelMode;
            if (_opCancelChecks != null)
            {
                for (int i = 0; i < _opCancelChecks.Length; i++)
                {
                    if (_opCancelChecks[i] != null)
                    {
                        _opCancelChecks[i].SetActive(i == cur);
                    }
                    if (_opCancelLabels != null && i < _opCancelLabels.Length && _opCancelLabels[i] != null)
                    {
                        _opCancelLabels[i].color = (i == cur) ? ColorSelectedText : ColorNormalText;
                    }
                }
            }
        }

        // ==================== Event Callbacks ====================

        private static void OnPersonalTabToggleChanged()
        {
            try
            {
                bool active = (_boundTabToggle != null && _boundTabToggle.value);
                ApplyPersonalTabVisibility(active);
                if (active) RefreshAllThemeViews();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] OnPersonalTabToggleChanged failed: " + ex.Message);
            }
        }

        private static void ApplyPersonalTabVisibility(bool visible)
        {
            if (_personalRoot != null && _personalRoot.activeSelf != visible)
            {
                _personalRoot.SetActive(visible);
            }
            if (_winterToggle != null && _winterToggle.gameObject != null &&
                _winterToggle.gameObject.activeSelf != visible)
            {
                _winterToggle.gameObject.SetActive(visible);
            }
            if (visible && _videoScrollPanel != null)
            {
                UIScrollView scroll = _videoScrollPanel.GetComponent(typeof(UIScrollView)) as UIScrollView;
                if (scroll != null)
                {
                    scroll.movement = UIScrollView.Movement.Vertical;
                    scroll.mDisableMove = false;
                    scroll.disableDragIfFits = true;
                    scroll.restrictWithinPanel = true;
                    scroll.ResetPosition();
                    scroll.UpdateScrollbars(true);
                }
                _videoScrollPanel.RebuildAllDrawCalls();
            }
        }

        private static void SyncWinterToggle()
        {
            if (_winterToggle == null || _syncingWinterToggle) return;
            bool enabled = WemobaHomeBgSwitcher.IsWinterFestivalFxEnabled();
            if (_winterToggle.value == enabled) return;
            _syncingWinterToggle = true;
            try { _winterToggle.value = enabled; }
            finally { _syncingWinterToggle = false; }
        }

        private static void OnWinterToggleChanged()
        {
            if (_syncingWinterToggle || _winterToggle == null || UIToggle.current != _winterToggle) return;
            // Start also emits onChange when the formerly inactive tab is opened.
            bool enabled = _winterToggle.value;
            if (enabled != WemobaHomeBgSwitcher.IsWinterFestivalFxEnabled())
            {
                SetWinterFxAndApply(enabled, true);
            }
        }

        private static void OnBgModeBtnClicked(GameObject go)
        {
            if (go == null || string.IsNullOrEmpty(go.name))
            {
                return;
            }
            const string prefix = "BgMode_";
            if (!go.name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return;
            }
            int mode;
            if (int.TryParse(go.name.Substring(prefix.Length), out mode))
            {
                SetHomeBgModeAndApply(mode, true);
            }
        }

        private static void OnBgmThemeBtnClicked(GameObject go)
        {
            if (go == null || string.IsNullOrEmpty(go.name))
            {
                return;
            }
            const string prefix = "BgmTheme_";
            if (!go.name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return;
            }
            int idx;
            if (int.TryParse(go.name.Substring(prefix.Length), out idx))
            {
                SetBgmTheme(idx, true);
            }
        }

        // ==================== View Refresh & UI Helpers ====================

        internal static void RefreshTargetStyle()
        {
            int style = WemobaWildRiftTargeting.Style;
            if (_opTargetSprites != null && _opTargetLabels != null)
            {
                for (int i = 0; i < _opTargetSprites.Length && i < _opTargetLabels.Length; i++)
                {
                    ApplyButtonStyle(_opTargetSprites[i], _opTargetLabels[i], i == style);
                }
            }
            if (_opTargetDescLabel != null && style >= 0 && style < WildRiftOpDescs.Length)
            {
                _opTargetDescLabel.text = WildRiftOpDescs[style];
            }
        }

        private static void RefreshPersonalTabViews()
        {
            // 1. Winter FX native toggle
            SyncWinterToggle();

            // 2. Background selection highlight
            if (_bgBtnSprites != null && _bgBtnLabels != null && _bgBtnModes != null)
            {
                int savedMode = WemobaHomeBgSwitcher.GetSavedMode();
                for (int i = 0; i < _bgBtnModes.Length; i++)
                {
                    ApplyButtonStyle(_bgBtnSprites[i], _bgBtnLabels[i], _bgBtnModes[i] == savedMode);
                }
            }

            // 3. Lobby BGM row selection highlight
            if (_bgmBtnSprites != null && _bgmBtnLabels != null)
            {
                int savedBgm = GetSavedBgmTheme();
                for (int i = 0; i < _bgmBtnSprites.Length; i++)
                {
                    ApplyButtonStyle(_bgmBtnSprites[i], _bgmBtnLabels[i], i == savedBgm);
                }
            }
        }

        private static void ApplyButtonStyle(UISprite sp, UILabel lbl, bool selected)
        {
            if (sp != null)
            {
                sp.spriteName = selected ? "huangse_teshubtn_zhong" : "new_btn";
                sp.color = Color.white;
            }
            if (lbl != null)
            {
                lbl.color = Color.white;
                lbl.effectStyle = selected ? UILabel.Effect.Outline : UILabel.Effect.Shadow;
                lbl.effectColor = Color.black;
            }
        }

        private static void CloneOptionButton(
            GameObject template, Transform parent, string name, string text,
            float x, float y, int w, int h, int fontSize,
            UIEventListener.VoidDelegate onClick,
            out UISprite outSprite, out UILabel outLabel)
        {
            outSprite = null;
            outLabel = null;
            if (template == null || parent == null)
            {
                return;
            }

            GameObject go = UnityEngine.Object.Instantiate(template) as GameObject;
            if (go == null)
            {
                return;
            }
            go.name = name;
            go.layer = parent.gameObject.layer;
            go.transform.parent = parent;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            UISprite sp = go.GetComponent(typeof(UISprite)) as UISprite;
            sp.SetAnchor((Transform)null);
            go.SetActive(true);

            if (go.GetComponent(typeof(UIDragScrollView)) == null)
                go.AddComponent(typeof(UIDragScrollView));

            // Keep native button artwork untinted.
            UIButton uiBtn = go.GetComponent(typeof(UIButton)) as UIButton;
            if (uiBtn != null)
            {
                if (uiBtn.onClick != null)
                {
                    uiBtn.onClick.Clear();
                }
                uiBtn.enabled = false;
            }

            sp.rawPivot = UIWidget.Pivot.Center;
            sp.transform.localPosition = new Vector3(x, y, 0f);
            sp.SetDimensions(w, h);
            sp.depth = 5;
            sp.color = Color.white;
            outSprite = sp;

            BoxCollider col = go.GetComponent(typeof(BoxCollider)) as BoxCollider;
            if (col == null)
            {
                col = go.AddComponent(typeof(BoxCollider)) as BoxCollider;
            }
            if (col != null)
            {
                col.size = new Vector3((float)w, (float)h, 2f);
                col.center = Vector3.zero;
                col.enabled = true;
            }

            UILabel lbl = go.transform.Find("Label").GetComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                lbl.rawPivot = UIWidget.Pivot.Center;
                lbl.transform.localScale = Vector3.one;
                lbl.transform.localPosition = Vector3.zero;
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                lbl.alignment = NGUIText.Alignment.Center;
                lbl.width = w - 16;
                lbl.height = h - 8;
                lbl.fontSize = fontSize;
                lbl.depth = 6;
                lbl.color = ColorNormalText;
                lbl.text = text;
                outLabel = lbl;
            }

            UIEventListener ev = UIEventListener.Get(go);
            if (ev != null)
            {
                ev.onClick = onClick;
            }
        }

        private static UILabel CreateSectionLabel(
            Transform parent, string name, string text,
            float x, float y, int w, int h, int fontSize, Color color,
            UIWidget.Pivot pivot, NGUIText.Alignment align, int layer,
            Font ttfFont, UIFont bmpFont)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UILabel lbl = go.AddComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                if (ttfFont != null) lbl.trueTypeFont = ttfFont;
                else if (bmpFont != null) lbl.bitmapFont = bmpFont;
                lbl.rawPivot = pivot;
                lbl.alignment = align;
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                lbl.width = w;
                lbl.height = h;
                lbl.fontSize = fontSize;
                lbl.color = color;
                lbl.effectStyle = UILabel.Effect.Shadow;
                lbl.effectColor = Color.black;
                lbl.depth = 6;
                lbl.text = text;
            }
            return lbl;
        }

        private static UIToggle FindGroup2Toggle(GameObject go)
        {
            if (go == null)
            {
                return null;
            }
            Component[] toggles = go.GetComponents(typeof(UIToggle));
            if (toggles != null)
            {
                for (int i = 0; i < toggles.Length; i++)
                {
                    UIToggle t = toggles[i] as UIToggle;
                    if (t != null && t.group == 2)
                    {
                        return t;
                    }
                }
            }
            return null;
        }

        private static void HarvestFont(UILabel primary, GameObject fallbackGo, out Font ttfFont, out UIFont bmpFont)
        {
            ttfFont = null;
            bmpFont = null;
            if (primary != null)
            {
                if (primary.trueTypeFont != null) { ttfFont = primary.trueTypeFont; return; }
                if (primary.bitmapFont != null) { bmpFont = primary.bitmapFont; return; }
            }
            if (fallbackGo != null)
            {
                UILabel lbl = (UILabel)fallbackGo.transform.Find("Label").GetComponent(typeof(UILabel));
                if (lbl != null)
                {
                    if (lbl.trueTypeFont != null) { ttfFont = lbl.trueTypeFont; return; }
                    if (lbl.bitmapFont != null) { bmpFont = lbl.bitmapFont; }
                }
            }
        }

        private static void SetButtonActiveSafe(UIButton btn, bool active)
        {
            if (btn != null && btn.gameObject != null && btn.gameObject.activeSelf != active)
            {
                btn.gameObject.SetActive(active);
            }
        }

        private static void EnsureBgmLoaded()
        {
            if (_bgmLoaded) return;
            _bgmLoaded = true;
            try
            {
                int raw = PlayerPrefs.GetInt(PrefBgmThemeKey, 0);
                _bgmThemeIdx = (raw >= 0 && raw < BgmInterfacePaths.Length) ? raw : 0;
            }
            catch
            {
                _bgmThemeIdx = 0;
            }
        }

        internal static void ShowSettingsToast(string msg)
        {
            ShowToast(msg);
        }

        private static void ShowToast(string msg)
        {
            try
            {
                Vector3 pos = WemobaHomeThemeDrawer.IsDrawerOpen
                    ? new Vector3(-110f, 256f, 0f)
                    : new Vector3(0f, 256f, 0f);
                TipsMgr.ShowTransParentTips(msg, Color.white, pos, 1.8f, string.Empty);
            }
            catch
            {
            }
        }
    }
}
