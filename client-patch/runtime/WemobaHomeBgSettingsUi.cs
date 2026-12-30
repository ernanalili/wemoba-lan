using System;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 大厅【系统设置】（SystemSetingsCtrl）第 3 页签「个性设置」激活器与主题控制中心：
    /// - 激活并改造原被隐藏的第 3 页签（videoLeftBtn / videoRightPanel）为「个性设置」
    /// - 清理【基础设置】底栏重影（隐藏 04/01/05/02，仅保留开场动画）并隐藏底部停服外链 OtherSet
    /// - 页签内集成：冬季飘雪红福开关、10 套官方动态首页背景 + 随机轮播、4 套官方大厅主题音乐、
    ///   技能侧边距 / 左右对称内缩 / 单机我方挂机拓展设置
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

        private static readonly int[] SkillMarginPresets = new int[] { 0, 18, 40, 60, 80 };

        private static readonly Color ColorSelectedBg = new Color(1.0f, 0.86f, 0.35f, 1.0f);
        private static readonly Color ColorSelectedText = new Color(1.0f, 0.98f, 0.86f, 1.0f);
        private static readonly Color ColorNormalBg = new Color(0.68f, 0.78f, 0.90f, 0.90f);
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

        private static UISprite _skillMarginSprite;
        private static UILabel _skillMarginLabel;
        private static UISprite _targetSprite;
        private static UILabel _targetLabel;
        private static UISprite _skillSyncSprite;
        private static UILabel _skillSyncLabel;
        private static UISprite _allyAfkSprite;
        private static UILabel _allyAfkLabel;
        private static UISprite _inputBufferSprite;
        private static UILabel _inputBufferLabel;
        private static UISprite _powerSaverAllyVfxSprite;
        private static UILabel _powerSaverAllyVfxLabel;
        private static UISprite _cancelModeSprite;
        private static UILabel _cancelModeLabel;
        private static UILabel _opCancelModeLabel;

        private const string WildRiftOpSectionName = "__WemobaWildRiftOpSection__";
        private const string CustomHudOpBtnName = "__WemobaOpCustomHud__";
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
            // Eliminate duplicate overlap on buttom02 (04 @ X=-300) and hide migrated legacy buttons (01/05/02);
            // keep native m_FirstMovieCGButton (buttom02/03 "开场动画") visible.
            SetButtonActiveSafe(ctrl.m_PlatformActiveButton, false);
            SetButtonActiveSafe(ctrl.m_ForumButton, false);
            SetButtonActiveSafe(ctrl.m_KefuButton, false);
            SetButtonActiveSafe(ctrl.m_OfficialButton, false);

            // Hide defunct Tencent legal/Xinyue/CDKey section ("OtherSet")
            if (ctrl.m_BaseInfoButtonOrientation != null &&
                ctrl.m_BaseInfoButtonOrientation.transform != null &&
                ctrl.m_BaseInfoButtonOrientation.transform.parent != null)
            {
                ctrl.m_BaseInfoButtonOrientation.transform.parent.gameObject.SetActive(false);
            }
        }

        private static void AttachCustomHudButtonToOperationTab(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null || ctrl.OperSetPanel == null || ctrl.openMyVideoBtn == null) return;
            Transform opBgTr = ctrl.OperSetPanel.transform.Find("BG");
            if (opBgTr == null || opBgTr.Find(CustomHudOpBtnName) != null) return;
            int uiLayer = opBgTr.gameObject.layer;
            Font ttfFont = null;
            UIFont bmpFont = null;
            UILabel anyOpLbl = opBgTr.GetComponentInChildren(typeof(UILabel)) as UILabel;
            HarvestFont(anyOpLbl, ctrl.openMyVideoBtn, out ttfFont, out bmpFont);

            GameObject holder = new GameObject(CustomHudOpBtnName);
            holder.layer = uiLayer;
            holder.transform.parent = opBgTr;
            holder.transform.localPosition = Vector3.zero;
            holder.transform.localRotation = Quaternion.identity;
            holder.transform.localScale = Vector3.one;

            UISprite sp;
            UILabel lb;
            CloneOptionButton(
                ctrl.openMyVideoBtn, holder.transform, "BtnOpCustomHud", "自定义键位布局",
                365f, 118f, 240, 48, 20,
                new UIEventListener.VoidDelegate(WemobaCustomHudLayout.OpenFromLobby),
                out sp, out lb);
            if (sp != null) sp.color = ColorSelectedBg;
            if (lb != null) lb.color = ColorSelectedText;

            UISprite cSp;
            CloneOptionButton(
                ctrl.openMyVideoBtn, holder.transform, "BtnOpCancelMode", WemobaSkillCancelFix.ModeShortLabel,
                110f, 118f, 240, 48, 20,
                new UIEventListener.VoidDelegate(WemobaSkillCancelFix.CycleCancelMode),
                out cSp, out _opCancelModeLabel);
            if (cSp != null) cSp.color = ColorNormalBg;
            if (_opCancelModeLabel != null) _opCancelModeLabel.color = ColorNormalText;
        }

        // ==================== Tab 2: Wild Rift Target-Lock Section inside Operation Tab ====================

        private static void AttachWildRiftTargetingToOperationTab(SystemSetingsCtrl ctrl)
        {
            if (WemobaWildRiftTargeting.FeatureHidden) return;
            if (ctrl == null || ctrl.OperSetPanel == null || ctrl.openMyVideoBtn == null)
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
            UILabel anyOpLbl = opBgTr.GetComponentInChildren(typeof(UILabel)) as UILabel;
            HarvestFont(anyOpLbl, ctrl.openMyVideoBtn, out ttfFont, out bmpFont);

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
                    ctrl.openMyVideoBtn, sec.transform, "WildRiftStyle_" + i,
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
                headerLbl.text = "个性与主题设置";
            }

            // Hide legacy video recorder elements
            if (ctrl.videoQualityGo != null) ctrl.videoQualityGo.SetActive(false);
            if (ctrl.openMyVideoBtn != null) ctrl.openMyVideoBtn.SetActive(false);
            if (ctrl.videoLabel1 != null && ctrl.videoLabel1.gameObject != null) ctrl.videoLabel1.gameObject.SetActive(false);
            if (ctrl.videoLabel2 != null && ctrl.videoLabel2.gameObject != null) ctrl.videoLabel2.gameObject.SetActive(false);

            // 5. Repurpose native OpenVideoToggle -> Winter Snow & Red-Fu switch
            SetupWinterToggle(ctrl);

            // 6. Build or reuse __WemobaPersonalRoot__
            Transform existingRoot = bgTr.Find(PersonalRootName);
            if (existingRoot == null)
            {
                BuildPersonalPanelContent(ctrl, bgTr, headerLbl);
            }
            else
            {
                _personalRoot = existingRoot.gameObject;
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

        private static void ClearBufferAndVfxButtons()
        {
            _inputBufferSprite = null;
            _inputBufferLabel = null;
            _powerSaverAllyVfxSprite = null;
            _powerSaverAllyVfxLabel = null;
        }

        private static void BuildPersonalPanelContent(SystemSetingsCtrl ctrl, Transform bgTr, UILabel fontSourceLabel)
        {
            ClearBufferAndVfxButtons();
            GameObject btnTemplate = ctrl.openMyVideoBtn;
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

            // Section 4: Controls & Singleplayer Extensions (X ∈ [-288, +520])
            CreateSectionLabel(
                root.transform, "SecTitle_Controls", "操控与单机设置",
                -288f, -196f, 300, 30, 22, ColorSectionTitle,
                UIWidget.Pivot.Left, NGUIText.Alignment.Left, uiLayer, ttfFont, bmpFont);

            if (WemobaWildRiftTargeting.FeatureHidden)
            {
                _targetSprite = null;
                _targetLabel = null;
                CloneOptionButton(
                    btnTemplate, root.transform, "BtnSkillMargin", FormatSkillMarginText(),
                    -159f, -246f, 258, 48, 19,
                    new UIEventListener.VoidDelegate(OnSkillMarginClicked),
                    out _skillMarginSprite, out _skillMarginLabel);

                CloneOptionButton(
                    btnTemplate, root.transform, "BtnSkillSync", FormatSkillSyncText(),
                    116f, -246f, 258, 48, 19,
                    new UIEventListener.VoidDelegate(OnSkillSyncClicked),
                    out _skillSyncSprite, out _skillSyncLabel);

                CloneOptionButton(
                    btnTemplate, root.transform, "BtnAllyAfk", FormatAllyAfkText(),
                    391f, -246f, 258, 48, 19,
                    new UIEventListener.VoidDelegate(OnAllyAfkClicked),
                    out _allyAfkSprite, out _allyAfkLabel);
            }
            else
            {
                CloneOptionButton(
                    btnTemplate, root.transform, "BtnSkillMargin", FormatSkillMarginText(),
                    -193f, -246f, 190, 48, 19,
                    new UIEventListener.VoidDelegate(OnSkillMarginClicked),
                    out _skillMarginSprite, out _skillMarginLabel);

                CloneOptionButton(
                    btnTemplate, root.transform, "BtnSkillSync", FormatSkillSyncText(),
                    13f, -246f, 190, 48, 19,
                    new UIEventListener.VoidDelegate(OnSkillSyncClicked),
                    out _skillSyncSprite, out _skillSyncLabel);

                CloneOptionButton(
                    btnTemplate, root.transform, "BtnTargetStyle", WemobaWildRiftTargeting.Label,
                    219f, -246f, 190, 48, 19,
                    new UIEventListener.VoidDelegate(WemobaWildRiftTargeting.Cycle),
                    out _targetSprite, out _targetLabel);

                CloneOptionButton(
                    btnTemplate, root.transform, "BtnAllyAfk", FormatAllyAfkText(),
                    425f, -246f, 190, 48, 19,
                    new UIEventListener.VoidDelegate(OnAllyAfkClicked),
                    out _allyAfkSprite, out _allyAfkLabel);
            }

            CloneOptionButton(
                btnTemplate, root.transform, "BtnInputBuffer", WemobaInputBuffer.Label,
                -90f, -302f, 396, 48, 19,
                new UIEventListener.VoidDelegate(OnInputBufferClicked),
                out _inputBufferSprite, out _inputBufferLabel);

            CloneOptionButton(
                btnTemplate, root.transform, "BtnPowerSaverAllyVfx", WemobaVfxBudget.AllyTrimLabel,
                322f, -302f, 396, 48, 19,
                new UIEventListener.VoidDelegate(OnPowerSaverAllyVfxClicked),
                out _powerSaverAllyVfxSprite, out _powerSaverAllyVfxLabel);

            UISprite hudSp;
            UILabel hudLb;
            CloneOptionButton(
                btnTemplate, root.transform, "BtnLobbyCustomHud", "自定义按键布局（位置 / 大小 / 透明度）",
                -90f, -360f, 396, 50, 19,
                new UIEventListener.VoidDelegate(WemobaCustomHudLayout.OpenFromLobby),
                out hudSp, out hudLb);
            if (hudSp != null) hudSp.color = ColorSelectedBg;
            if (hudLb != null) hudLb.color = ColorSelectedText;

            CloneOptionButton(
                btnTemplate, root.transform, "BtnLobbyCancelMode", WemobaSkillCancelFix.ModeLongLabel,
                322f, -360f, 396, 50, 18,
                new UIEventListener.VoidDelegate(WemobaSkillCancelFix.CycleCancelMode),
                out _cancelModeSprite, out _cancelModeLabel);
            if (_cancelModeSprite != null) _cancelModeSprite.color = ColorNormalBg;
            if (_cancelModeLabel != null) _cancelModeLabel.color = ColorNormalText;
        }

        internal static void RefreshCancelModeLabel()
        {
            if (_cancelModeLabel != null) _cancelModeLabel.text = WemobaSkillCancelFix.ModeLongLabel;
            if (_opCancelModeLabel != null) _opCancelModeLabel.text = WemobaSkillCancelFix.ModeShortLabel;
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

        private static void OnSkillMarginClicked(GameObject go)
        {
            try
            {
                int cur = WemobaSkillMargin.GetRightInsetPermille();
                int next = SkillMarginPresets[0];
                for (int i = 0; i < SkillMarginPresets.Length; i++)
                {
                    if (SkillMarginPresets[i] > cur)
                    {
                        next = SkillMarginPresets[i];
                        break;
                    }
                }
                WemobaSkillMargin.SetRightInsetPermille(next);
                RefreshPersonalTabViews();

                float effRatio = WemobaSkillMargin.GetBattleRightInsetRatio();
                int px = Mathf.RoundToInt(effRatio * (float)Screen.width);
                string pctStr = (next / 10).ToString() + "." + (next % 10).ToString() + "%";
                ShowToast("技能侧边距：" + pctStr + "（内缩 " + px + "px，已实时生效）");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] OnSkillMarginClicked failed: " + ex.Message);
            }
        }

        private static void OnSkillSyncClicked(GameObject go)
        {
            try
            {
                bool next = !WemobaSkillMargin.IsSyncLeftEnabled();
                WemobaSkillMargin.SetSyncLeft(next);
                RefreshPersonalTabViews();
                ShowToast(next ? "技能侧边距：左右对称同步内缩" : "技能侧边距：仅调整右侧技能区");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] OnSkillSyncClicked failed: " + ex.Message);
            }
        }

        private static void OnAllyAfkClicked(GameObject go)
        {
            try
            {
                int next = (WemobaSingleplayerCampaign.GetOfflineAllyAfkCount() + 1) % 5;
                WemobaSingleplayerCampaign.SetOfflineAllyAfkCount(next);
                RefreshPersonalTabViews();

                string tip = (next <= 0)
                    ? "我方人机挂机限制已关闭（单机全员正常参战）"
                    : ((next >= 4)
                        ? "单机难度加成：我方人机全员挂机（仅单机生效，联机不受影响）"
                        : ("单机难度加成：开局随机 " + next + " 名我方人机挂机（仅单机生效，联机不受影响）"));
                ShowToast(tip);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] OnAllyAfkClicked failed: " + ex.Message);
            }
        }

        private static void OnInputBufferClicked(GameObject go)
        {
            WemobaInputBuffer.Cycle();
            RefreshPersonalTabViews();
            ShowToast(!WemobaInputBuffer.IsEnabled ? "技能预输入缓冲：已关闭" :
                WemobaInputBuffer.BufferWindowMs == 120 ? "技能预输入缓冲：120ms（紧凑）" :
                "技能预输入缓冲：180ms（推荐，兼顾联机延迟）");
        }

        private static void OnPowerSaverAllyVfxClicked(GameObject go)
        {
            WemobaVfxBudget.ToggleAllyTrim();
            RefreshPersonalTabViews();
            ShowToast(WemobaVfxBudget.TrimAllyNonUltInPowerSaver
                ? "省电档精简队友非大招特效：已开启（仅省电档团战生效，超清/清晰不变）"
                : "省电档精简队友非大招特效：已关闭");
        }

        // ==================== View Refresh & UI Helpers ====================

        internal static void RefreshTargetStyle()
        {
            int style = WemobaWildRiftTargeting.Style;
            if (_targetLabel != null)
            {
                _targetLabel.text = WemobaWildRiftTargeting.Label;
                ApplyButtonStyle(_targetSprite, _targetLabel, style != 0);
            }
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

            // 4. Controls & singleplayer extension buttons
            RefreshTargetStyle();
            if (_skillMarginLabel != null)
            {
                _skillMarginLabel.text = FormatSkillMarginText();
                ApplyButtonStyle(_skillMarginSprite, _skillMarginLabel, WemobaSkillMargin.GetRightInsetPermille() != 18);
            }
            if (_skillSyncLabel != null)
            {
                _skillSyncLabel.text = FormatSkillSyncText();
                ApplyButtonStyle(_skillSyncSprite, _skillSyncLabel, WemobaSkillMargin.IsSyncLeftEnabled());
            }
            if (_allyAfkLabel != null)
            {
                _allyAfkLabel.text = FormatAllyAfkText();
                ApplyButtonStyle(_allyAfkSprite, _allyAfkLabel, WemobaSingleplayerCampaign.GetOfflineAllyAfkCount() > 0);
            }
            if (_personalRoot == null)
            {
                ClearBufferAndVfxButtons();
                return;
            }
            if (_inputBufferLabel != null)
            {
                _inputBufferLabel.text = WemobaInputBuffer.Label;
                ApplyButtonStyle(_inputBufferSprite, _inputBufferLabel, WemobaInputBuffer.IsEnabled);
            }
            if (_powerSaverAllyVfxLabel != null)
            {
                _powerSaverAllyVfxLabel.text = WemobaVfxBudget.AllyTrimLabel;
                ApplyButtonStyle(_powerSaverAllyVfxSprite, _powerSaverAllyVfxLabel, WemobaVfxBudget.TrimAllyNonUltInPowerSaver);
            }
        }

        private static void ApplyButtonStyle(UISprite sp, UILabel lbl, bool selected)
        {
            if (sp != null)
            {
                sp.color = selected ? ColorSelectedBg : ColorNormalBg;
            }
            if (lbl != null)
            {
                lbl.color = selected ? ColorSelectedText : ColorNormalText;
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
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            go.SetActive(true);

            if (go.GetComponent(typeof(UIDragScrollView)) == null)
                go.AddComponent(typeof(UIDragScrollView));

            // Clear and disable UIButton so UIButtonColor hover/press tweens never overwrite selected gold tint
            UIButton uiBtn = go.GetComponent(typeof(UIButton)) as UIButton;
            if (uiBtn != null)
            {
                if (uiBtn.onClick != null)
                {
                    uiBtn.onClick.Clear();
                }
                uiBtn.enabled = false;
            }

            UISprite sp = go.GetComponent(typeof(UISprite)) as UISprite;
            if (sp != null)
            {
                sp.pivot = UIWidget.Pivot.Center;
                sp.width = w;
                sp.height = h;
                sp.depth = 5;
                sp.color = ColorNormalBg;
                outSprite = sp;
            }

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

            UILabel lbl = go.GetComponentInChildren(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                lbl.pivot = UIWidget.Pivot.Center;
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
                lbl.pivot = pivot;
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
                UILabel lbl = fallbackGo.GetComponentInChildren(typeof(UILabel)) as UILabel;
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

        private static string FormatSkillMarginText()
        {
            int p = WemobaSkillMargin.GetRightInsetPermille();
            return "技能边距:" + (p / 10).ToString() + "." + (p % 10).ToString() + "%";
        }

        private static string FormatSkillSyncText()
        {
            return WemobaSkillMargin.IsSyncLeftEnabled() ? "左右对称:开" : "左右对称:关";
        }

        private static string FormatAllyAfkText()
        {
            int c = WemobaSingleplayerCampaign.GetOfflineAllyAfkCount();
            if (c <= 0) return "我方挂机:关";
            if (c >= 4) return "我方挂机:全员";
            return "我方挂机:" + c.ToString() + "人";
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
