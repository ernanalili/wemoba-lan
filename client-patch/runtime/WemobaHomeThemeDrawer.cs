using System;
using System.Reflection;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 仿《英雄联盟手游》主页轻入口「主题」+ 右侧半透明实时预览浮层。
    /// - 入口复用 MainUI_01 底栏闲置的 OB_logic（pos=[401.1, 0, 0]，紧邻右侧「设置」），
    ///   受 DiBianLanAnchor 锚定，16:9 与 21:9 零裁切、零遮挡；
    /// - 右侧 340x460 浮层卡停靠在 X=[+205..+545]，100% 露出中央动态大英雄与冬季飘雪实时预览；
    /// - 复用主页已加载原生九宫格图集 sanjimianban_bg 与 Baoshi_Icon，彻底杜绝纯色块；
    /// - 严格遵守 Unity 4.6.7p3 / Mono 2.0 工程铁律（-nostdlib -sdk:2 -warnaserror、
    ///   零 MonoBehaviour 子类、零 OnGUI、零泛型 MethodSpec、零 Delegate.op_Equality、零 System.Linq、零闭包）。
    /// </summary>
    public static class WemobaHomeThemeDrawer
    {
        private const string DrawerRootName = "__WemobaHomeThemeDrawer__";
        private const string ThemeIconName = "__WemobaThemeIcon__";
        private const string BgBtnPrefix = "DrawerBg_";
        private const string BgmBtnPrefix = "DrawerBgm_";
        private const int MaxBgButtons = 11;
        private const int MaxBgmButtons = 4;

        private static readonly Color PanelBgColor = new Color(0.85f, 0.92f, 1f, 0.92f);
        private static readonly Color PanelFallbackBgColor = new Color(0.08f, 0.13f, 0.22f, 0.92f);
        private static readonly Color SelectedBtnColor = new Color(1f, 0.85f, 0.35f, 1f);
        private static readonly Color UnselectedBtnColor = new Color(0.24f, 0.34f, 0.48f, 0.92f);
        private static readonly Color CloseBtnColor = new Color(0.45f, 0.16f, 0.18f, 0.92f);
        private static readonly Color TitleTextColor = new Color(1f, 0.94f, 0.78f, 1f);
        private static readonly Color SectionTextColor = new Color(0.76f, 0.88f, 1f, 1f);
        private static readonly Color SelectedTextColor = new Color(1f, 0.99f, 0.90f, 1f);
        private static readonly Color UnselectedTextColor = new Color(0.86f, 0.91f, 0.98f, 1f);
        private static readonly Color EntryIconColor = new Color(0.75f, 0.93f, 1f, 1f);
        private static readonly Color EntryLabelColor = new Color(0.95f, 0.90f, 0.72f, 1f);

        private static MainEntryCtrl _boundMainCtrl;
        private static GameObject _drawerRoot;
        private static bool _drawerOpen;
        private static GameObject _homePage, _battlePage;
        private static readonly UIWidget[] _tabBgs = new UIWidget[2];
        private static readonly UILabel[] _tabLabels = new UILabel[2];
        private static readonly UIWidget[] _mapBgs = new UIWidget[8];
        private static readonly UILabel[] _mapLabels = new UILabel[8];

        private static UIAtlas _panelAtlas;
        private static Font _cachedTtfFont;
        private static UIFont _cachedUiFont;
        private static Texture2D _whiteTex, _pill;

        private static readonly int[] _bgBtnModes = new int[MaxBgButtons];
        private static readonly UIWidget[] _bgBtnBgs = new UIWidget[MaxBgButtons];
        private static readonly UILabel[] _bgBtnLabels = new UILabel[MaxBgButtons];
        private static int _bgBtnCount;

        private static UIWidget _winterFxBtnBg;
        private static UILabel _winterFxBtnLabel;

        private static readonly UIWidget[] _bgmBtnBgs = new UIWidget[MaxBgmButtons];
        private static readonly UILabel[] _bgmBtnLabels = new UILabel[MaxBgmButtons];
        private static int _bgmBtnCount;

        /// <summary>
        /// 幂等挂接到主页 MainEntryCtrl：改造底栏 OB_logic 为「主题」入口并构建右侧实时预览浮层。
        /// 反复切回主页可安全调用；若 MainEntryCtrl 被重建则自动重新挂接。
        /// </summary>
        public static void AttachToMainEntry(MainEntryCtrl ctrl)
        {
            if (ctrl == null || ctrl.gameObject == null)
            {
                return;
            }

            try
            {
                WemobaHomeBgSettingsUi.RegisterExternalRefreshCallback(
                    new WemobaHomeBgSettingsUi.ThemeRefreshCallback(RefreshDrawerVisuals));

                HarvestPanelAtlas(ctrl);
                HarvestFont(ctrl.gameObject);
                EnsureWhiteTex();

                GameObject obGo = FindObEntryObject(ctrl);
                if (obGo != null)
                {
                    ConfigureThemeEntryButton(ctrl, obGo);
                }
                RelayoutVisibleBottomBarButtons(ctrl);
                bool reuse = _boundMainCtrl == ctrl && _drawerRoot != null;
                if (!reuse)
                {
                    ResetDrawerCache();
                    _boundMainCtrl = ctrl;
                }
                LayoutTicker(ctrl);

                if (reuse)
                {
                    if (_drawerOpen)
                    {
                        RefreshDrawerVisuals();
                    }
                    WemobaChangelogNotice.AttachToMainEntry(ctrl);
                    return;
                }

                Transform anchorTr = ctrl.transform.Find("DiBianLanAnchor");
                Transform parentTr = (anchorTr != null) ? anchorTr : ctrl.transform;

                Transform existing = parentTr.Find(DrawerRootName);
                if (existing != null)
                {
                    existing.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(existing.gameObject);
                }

                BuildDrawer(parentTr);
                RefreshDrawerVisuals();
                WemobaChangelogNotice.AttachToMainEntry(ctrl);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeThemeDrawer] AttachToMainEntry failed: " + ex.Message);
            }
        }

        internal static bool IsDrawerOpen
        {
            get { return _drawerOpen && _drawerRoot != null && _drawerRoot.activeInHierarchy; }
        }

        private static readonly string[] OrderedBottomBarNames = new string[]
        {
            "HeroBG_lojic",
            "BattleSetting_lojic",
            "TalentSkill_lojic",
            "YouXiang_lojic",
            "RenWu_lojic",
            "BeiBao_lojic",
            "League_lojic",
            "HaoYou_lojic",
            "OB_logic",
            "SetBG_lojic"
        };

        private static void RelayoutVisibleBottomBarButtons(MainEntryCtrl ctrl)
        {
            if (ctrl == null || ctrl.transform == null)
            {
                return;
            }
            Transform barRoot = ctrl.transform.Find("DiBianLanAnchor/DiBianLan_logic/DiBianLan/GameObject");
            if (barRoot == null)
            {
                return;
            }
            Transform popup = barRoot.Find("BattleSetting_lojic/GameObject");
            if (popup != null)
            {
                ((UIWidget)popup.GetComponent(typeof(UIWidget))).SetAnchor((Transform)null);
                popup.localPosition = Vector3.zero;
                LayoutBattleOption(popup.Find("button_Equipment"), 96f);
                LayoutBattleOption(popup.Find("button_setting"), 160f);
                LayoutBattleOption(popup.Find("button_Stone"), 224f);
            }
            Transform[] visible = new Transform[OrderedBottomBarNames.Length];
            int count = 0;
            for (int i = 0; i < OrderedBottomBarNames.Length; i++)
            {
                Transform tr = barRoot.Find(OrderedBottomBarNames[i]);
                if (tr != null && tr.gameObject.activeSelf)
                {
                    visible[count++] = tr;
                }
            }
            if (count < 2 || count > 8)
            {
                return;
            }
            const float leftX = -225f;
            const float rightX = 475f;
            float step = (rightX - leftX) / (float)(count - 1);
            for (int i = 0; i < count; i++)
            {
                Vector3 lp = visible[i].localPosition;
                visible[i].localPosition = new Vector3(leftX + step * (float)i, lp.y, lp.z);
            }
        }

        private static void LayoutBattleOption(Transform button, float y)
        {
            button.localPosition = new Vector3(0f, y, 0f);
            UIPanel panel = (UIPanel)button.GetComponent(typeof(UIPanel));
            panel.depth = 45;
            panel.RebuildAllDrawCalls();
        }

        private static FChatMiniPanel _ticker;

        private static void LayoutTicker(MainEntryCtrl ctrl)
        {
            Transform chat = ctrl.transform.Find("Main/logic/ChatRoom_lojin");
            if (chat == null) return;
            _ticker = (FChatMiniPanel)chat.GetComponent(typeof(FChatMiniPanel));
            // Main/logic is offset -30. Keep the 420-wide strip clear of the rank board and adventure icon.
            Vector3 shown = new Vector3(120f, -174f, 0f);
            Vector3 hidden = new Vector3(-607f, shown.y, 0f);
            _ticker.rightTarget.localPosition = shown;
            ResizeTickerBackground(_ticker.openBtn);
            ResizeTickerBackground(chat.Find("snow/openBtnBG").gameObject);
            UITweenPosAnimation animation = ctrl.Tween;
            chat.localPosition = shown;
            SetTickerTween(animation, animation.EnterPosAnimation, chat, "enterPos", hidden, shown);
            SetTickerTween(animation, animation.ExitPosAnimation, chat, "exitPos", shown, hidden);
            // MainEntryCtrl toggles individual buttons, leaving their container active.
            BindBattleMenuClick(ctrl.bzBtn);
            BindBattleMenuClick(ctrl.bzBg);
            BindBattleMenuClick(ctrl.equBtn);
            BindBattleMenuClick(ctrl.kjBtn);
            BindBattleMenuClick(ctrl.stoneBtn);
            // FChatMiniPanel.setAnchor can run after either entrance animation.
            Messenger.RemoveListener("UI_CHAT_MAINUI_FINISH", FitTickerText);
            Messenger.RemoveListener("UI_CHAT_RANKUI_FINISH", FitTickerText);
            Messenger.AddListener("UI_CHAT_MAINUI_FINISH", FitTickerText);
            Messenger.AddListener("UI_CHAT_RANKUI_FINISH", FitTickerText);
            FitTickerText();
        }

        private static void SetTickerTween(UITweenPosAnimation animation, TweenPosition[] tweens,
            Transform chat, string prefix, Vector3 from, Vector3 to)
        {
            // UITweenPosAnimation.Awake snapshots the endpoints and reuses them on every show/hide.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            for (int i = 0; i < tweens.Length; ++i)
            {
                TweenPosition tween = tweens[i];
                if (tween == null || tween.mTrans != chat) continue;
                tween.from = from;
                tween.to = to;
                if (tween.enabled) tween.Sample(tween.tweenFactor, false);
                ((Vector3[])typeof(UITweenPosAnimation).GetField(prefix + "From", flags).GetValue(animation))[i] = from;
                ((Vector3[])typeof(UITweenPosAnimation).GetField(prefix + "To", flags).GetValue(animation))[i] = to;
            }
        }

        private static void ResizeTickerBackground(GameObject go)
        {
            ((UISprite)go.GetComponent(typeof(UISprite))).SetDimensions(420, 60);
            NGUITools.UpdateWidgetCollider(go);
        }

        private static void BindBattleMenuClick(GameObject button)
        {
            UIEventListener listener = UIEventListener.Get(button);
            listener.onClick -= OnBattleMenuClick;
            listener.onClick += OnBattleMenuClick;
        }

        private static void OnBattleMenuClick(GameObject button)
        {
            // Runs after ShowBZList / HideBzMenu, in the same click dispatch.
            FitTickerText();
        }

        private static void FitTickerText()
        {
            MainEntryCtrl ctrl = _boundMainCtrl;
            if (_ticker == null || ctrl == null) return;
            bool open = ctrl.equBtn.activeSelf || ctrl.kjBtn.activeSelf || ctrl.stoneBtn.activeSelf;
            if (_ticker.gameObject.activeSelf == open) _ticker.gameObject.SetActive(!open);
            if (open) return;
            // Re-enabling the ticker can reapply FChatMiniPanel's native anchors.
            // Use FChatText's widget-relative placement instead of its hardcoded aspect offsets.
            _ticker.chatView.chatText.isMin = false;
            UIPanel panel = _ticker.panel;
            panel.SetAnchor((Transform)null);
            panel.baseClipRegion = new Vector4(-210f - panel.transform.localPosition.x, 0f, 404f, 60f);
            if (_ticker.chatView.showChat && _ticker.gameObject.activeInHierarchy)
                _ticker.chatView.ShowChat();
        }

        /// <summary>
        /// 在切场景或打开系统设置等互斥界面时安全收起主题浮层。
        /// </summary>
        public static void CloseDrawerIfOpen()
        {
            _drawerOpen = false;
            WemobaChangelogNotice.CloseIfOpen();
            try
            {
                if (_drawerRoot != null && _drawerRoot.activeSelf)
                {
                    _drawerRoot.SetActive(false);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// 刷新浮层内全部 11 个背景格、飘雪开关胶囊与 4 个 BGM 格的高亮态。
        /// 供本浮层内部与系统设置「个性设置」页签双向实时同步调用。
        /// </summary>
        public static void RefreshDrawerVisuals()
        {
            if (_drawerRoot == null)
            {
                return;
            }

            try
            {
                for (int group = 0; group < 3; ++group)
                {
                    int first = WemobaBattleMapTheme.First[group];
                    int selectedMap = first + WemobaBattleMapTheme.Read(group);
                    for (int i = first; i < WemobaBattleMapTheme.First[group+1]; ++i)
                        ApplySelectableStyle(_mapBgs[i], _mapLabels[i], i == selectedMap);
                }
                int savedMode = WemobaHomeBgSwitcher.GetSavedMode();
                for (int i = 0; i < _bgBtnCount; i++)
                {
                    bool selected = (_bgBtnModes[i] == savedMode);
                    ApplySelectableStyle(_bgBtnBgs[i], _bgBtnLabels[i], selected);
                }

                bool fxOn = WemobaHomeBgSwitcher.IsWinterFestivalFxEnabled();
                ApplySelectableStyle(_winterFxBtnBg, _winterFxBtnLabel, fxOn);
                if (_winterFxBtnLabel != null)
                {
                    _winterFxBtnLabel.text = fxOn ? "已开启" : "已关闭";
                }

                int savedBgm = WemobaHomeBgSettingsUi.GetSavedBgmTheme();
                for (int j = 0; j < _bgmBtnCount; j++)
                {
                    bool selected = (j == savedBgm);
                    ApplySelectableStyle(_bgmBtnBgs[j], _bgmBtnLabels[j], selected);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeThemeDrawer] RefreshDrawerVisuals failed: " + ex.Message);
            }
        }

        private static void ApplySelectableStyle(UIWidget bg, UILabel lbl, bool selected)
        {
            if (bg != null)
            {
                bg.color = selected ? SelectedBtnColor : UnselectedBtnColor;
            }
            if (lbl != null)
            {
                lbl.color = selected ? SelectedTextColor : UnselectedTextColor;
            }
        }

        private static GameObject FindObEntryObject(MainEntryCtrl ctrl)
        {
            if (ctrl == null || ctrl.transform == null)
            {
                return null;
            }

            Transform exact = ctrl.transform.Find("DiBianLanAnchor/DiBianLan_logic/DiBianLan/GameObject/OB_logic");
            if (exact != null)
            {
                return exact.gameObject;
            }

            Component[] entries = ctrl.gameObject.GetComponentsInChildren(typeof(EntryUI), true);
            if (entries != null)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    EntryUI entry = entries[i] as EntryUI;
                    if (entry != null && entry.MainEntry == UIEntryFun.OBMainEntry)
                    {
                        return entry.gameObject;
                    }
                }
            }

            return null;
        }

        private static void ConfigureThemeEntryButton(MainEntryCtrl ctrl, GameObject obGo)
        {
            obGo.SetActive(true);

            EntryUI entryUi = obGo.GetComponent(typeof(EntryUI)) as EntryUI;
            if (entryUi != null)
            {
                entryUi.enabled = false;
            }

            ClearUiButtonClicks(obGo);

            UIEventListener.VoidDelegate clickDelegate = new UIEventListener.VoidDelegate(OnThemeEntryClicked);
            UIEventListener rootEv = UIEventListener.Get(obGo);
            if (rootEv != null)
            {
                rootEv.onClick = clickDelegate;
            }

            Transform obChild = obGo.transform.Find("OB");
            if (obChild == null)
            {
                return;
            }

            obChild.gameObject.SetActive(true);
            ClearUiButtonClicks(obChild.gameObject);

            if (obChild.GetComponent(typeof(Collider)) != null)
            {
                UIEventListener childEv = UIEventListener.Get(obChild.gameObject);
                if (childEv != null)
                {
                    childEv.onClick = clickDelegate;
                }
            }

            // 图标替换：优先借用 stoneBtn（或同图集）的 Baoshi_Icon
            UIAtlas baoshiAtlas = FindBaoshiAtlas(ctrl);
            Transform origSpriteTr = obChild.Find("Sprite");
            if (baoshiAtlas != null)
            {
                if (origSpriteTr != null)
                {
                    origSpriteTr.gameObject.SetActive(false);
                }

                Transform customIconTr = obChild.Find(ThemeIconName);
                GameObject iconGo;
                UISprite iconSp;
                if (customIconTr != null)
                {
                    iconGo = customIconTr.gameObject;
                    iconSp = iconGo.GetComponent(typeof(UISprite)) as UISprite;
                    if (iconSp == null)
                    {
                        iconSp = iconGo.AddComponent(typeof(UISprite)) as UISprite;
                    }
                }
                else
                {
                    iconGo = new GameObject(ThemeIconName);
                    iconGo.layer = obChild.gameObject.layer;
                    iconGo.transform.parent = obChild;
                    iconGo.transform.localRotation = Quaternion.identity;
                    iconGo.transform.localScale = Vector3.one;
                    iconSp = iconGo.AddComponent(typeof(UISprite)) as UISprite;
                }

                iconGo.SetActive(true);
                iconGo.transform.localPosition = new Vector3(0f, 8f, 0f);
                if (iconSp != null)
                {
                    iconSp.atlas = baoshiAtlas;
                    iconSp.spriteName = "Baoshi_Icon";
                    iconSp.type = UISprite.Type.Simple;
                    iconSp.width = 34;
                    iconSp.height = 36;
                    iconSp.depth = 12;
                    iconSp.color = EntryIconColor;
                }
            }
            else if (origSpriteTr != null)
            {
                origSpriteTr.gameObject.SetActive(true);
                UISprite origSp = origSpriteTr.GetComponent(typeof(UISprite)) as UISprite;
                if (origSp != null)
                {
                    origSp.color = EntryIconColor;
                }
            }

            // 隐藏旧小写 label，激活并美化大写 Label 为暖金色「主题」
            Transform lowerLblTr = obChild.Find("label");
            if (lowerLblTr != null)
            {
                lowerLblTr.gameObject.SetActive(false);
            }

            Transform upperLblTr = obChild.Find("Label");
            UILabel titleLbl = null;
            if (upperLblTr != null)
            {
                upperLblTr.gameObject.SetActive(true);
                upperLblTr.localPosition = new Vector3(0f, -20f, 0f);
                titleLbl = upperLblTr.GetComponent(typeof(UILabel)) as UILabel;
            }
            else
            {
                titleLbl = CreateLabel(
                    obChild.gameObject, "Label", 0f, -20f, 56, 24, 18,
                    "主题", EntryLabelColor, NGUIText.Alignment.Center, 20, obChild.gameObject.layer);
            }

            if (titleLbl != null)
            {
                titleLbl.rawPivot = UIWidget.Pivot.Center;
                titleLbl.alignment = NGUIText.Alignment.Center;
                titleLbl.transform.localScale = Vector3.one;
                titleLbl.text = "主题";
                titleLbl.fontSize = 18;
                titleLbl.width = 56;
                titleLbl.height = 24;
                titleLbl.color = EntryLabelColor;
                titleLbl.depth = 20;
                titleLbl.overflowMethod = UILabel.Overflow.ShrinkContent;
            }
        }

        private static void ClearUiButtonClicks(GameObject go)
        {
            if (go == null)
            {
                return;
            }
            UIButton btn = go.GetComponent(typeof(UIButton)) as UIButton;
            if (btn != null && btn.onClick != null)
            {
                btn.onClick.Clear();
            }
        }

        private static void BuildDrawer(Transform parentTr)
        {
            int uiLayer = parentTr.gameObject.layer;

            _drawerRoot = new GameObject(DrawerRootName);
            _drawerRoot.layer = uiLayer;
            _drawerRoot.transform.parent = parentTr;
            _drawerRoot.transform.localPosition = Vector3.zero;
            _drawerRoot.transform.localRotation = Quaternion.identity;
            _drawerRoot.transform.localScale = Vector3.one;

            UIPanel panel = _drawerRoot.AddComponent(typeof(UIPanel)) as UIPanel;
            if (panel != null)
            {
                panel.depth = 4600;
            }

            // 全屏透明关闭层（点空白立即收起，不遮挡视觉）
            GameObject maskGo = new GameObject("BgDismissMask");
            maskGo.layer = uiLayer;
            maskGo.transform.parent = _drawerRoot.transform;
            maskGo.transform.localPosition = Vector3.zero;
            maskGo.transform.localRotation = Quaternion.identity;
            maskGo.transform.localScale = Vector3.one;

            UITexture maskTex = maskGo.AddComponent(typeof(UITexture)) as UITexture;
            if (maskTex != null)
            {
                maskTex.mainTexture = _whiteTex;
                maskTex.shader = Shader.Find("Unlit/Transparent Colored");
                maskTex.width = 3000;
                maskTex.height = 1800;
                maskTex.color = new Color(0f, 0f, 0f, 0.01f);
                maskTex.depth = 1;
            }

            BoxCollider maskCol = maskGo.AddComponent(typeof(BoxCollider)) as BoxCollider;
            if (maskCol != null)
            {
                maskCol.size = new Vector3(3000f, 1800f, 2f);
                maskCol.center = Vector3.zero;
            }

            UIEventListener maskEv = UIEventListener.Get(maskGo);
            if (maskEv != null)
            {
                maskEv.onClick = new UIEventListener.VoidDelegate(OnCloseDrawerClicked);
            }

            // 右侧半透明浮层卡（328x436，停靠 X=+340, Y=+346，底边 +128 净空底栏 30px，右侧远离对战大按钮）
            GameObject cardRoot = new GameObject("CardRoot");
            cardRoot.layer = uiLayer;
            cardRoot.transform.parent = _drawerRoot.transform;
            cardRoot.transform.localPosition = new Vector3(340f, 346f, 0f);
            cardRoot.transform.localRotation = Quaternion.identity;
            cardRoot.transform.localScale = Vector3.one;

            UIWidget cardBg = CreatePanelSurface(
                cardRoot, "CardBg", 0f, 0f, 328, 436,
                (_panelAtlas != null) ? PanelBgColor : PanelFallbackBgColor,
                5, uiLayer);
            if (cardBg != null)
            {
                BoxCollider cardBlock = cardBg.gameObject.AddComponent(typeof(BoxCollider)) as BoxCollider;
                if (cardBlock != null)
                {
                    cardBlock.size = new Vector3(328f, 436f, 2f);
                    cardBlock.center = Vector3.zero;
                }
            }

            // 顶栏（Y = +194）：左侧标题 + 右侧「×」关闭按钮
            CreateLabel(
                cardRoot, "HeaderTitle", -24f, 194f, 232, 28, 20,
                "主题装扮", TitleTextColor, NGUIText.Alignment.Left, 10, uiLayer);

            UIWidget closeBg;
            UILabel closeLbl;
            CreateDrawerButton(
                cardRoot, "DrawerCloseBtn", 132f, 194f, 34, 30,
                CloseBtnColor, "×", 20, 10, uiLayer,
                new UIEventListener.VoidDelegate(OnCloseDrawerClicked),
                out closeBg, out closeLbl);
            if (closeBg != null)
            {
                closeBg.color = CloseBtnColor;
            }
            if (closeLbl != null)
            {
                closeLbl.color = TitleTextColor;
            }

            _homePage = Page(cardRoot, "LobbyPage");
            _battlePage = Page(cardRoot, "BattlePage");
            for (int i = 0; i < 2; ++i)
                CreateDrawerButton(cardRoot, i == 0 ? "LobbyTab" : "BattleTab", i == 0 ? -76 : 76, 163,
                    142, 28, UnselectedBtnColor, i == 0 ? "大厅装扮" : "战斗地图", 16, 12, uiLayer,
                    OnTab, out _tabBgs[i], out _tabLabels[i]);

            for (int group = 0; group < 3; ++group)
            {
                float y = 114 - group * 99;
                CreateLabel(_battlePage, "MapTitle" + group, 0, y, 294, 26, group == 2 ? 16 : 18,
                    WemobaBattleMapTheme.Titles[group], SectionTextColor, NGUIText.Alignment.Left, 10, uiLayer);
                int first = WemobaBattleMapTheme.First[group], count = WemobaBattleMapTheme.First[group+1] - first;
                int stride = 300 / count;
                for (int j = 0; j < count; ++j)
                {
                    int index = first + j;
                    CreateDrawerButton(_battlePage, index.ToString(), -150 + stride*(j+.5f), y-40,
                        stride-6, 36, UnselectedBtnColor, WemobaBattleMapTheme.Options[index], 16, 12, uiLayer,
                        WemobaBattleMapTheme.Choose, out _mapBgs[index], out _mapLabels[index]);
                }
            }
            CreateLabel(_battlePage, "MapHint", 0, -181, 302, 26, 14, WemobaBattleMapTheme.Hint,
                SectionTextColor, NGUIText.Alignment.Center, 10, uiLayer);
            SelectTab(false);

            // 区域 1：首页动态背景（2 列 × 6 行，共 11 格）
            CreateLabel(
                _homePage, "SecBgTitle", 0f, 134f, 294, 22, 16,
                "首页背景（实时预览）", SectionTextColor, NGUIText.Alignment.Left, 10, uiLayer);

            UIEventListener.VoidDelegate bgClickDelegate = new UIEventListener.VoidDelegate(OnBgModeButtonClicked);
            int bgTotal = WemobaHomeBgSwitcher.BgCount;
            if (bgTotal < 0)
            {
                bgTotal = 0;
            }
            int slotCount = bgTotal + 1;
            if (slotCount > MaxBgButtons)
            {
                slotCount = MaxBgButtons;
            }

            _bgBtnCount = 0;
            for (int slot = 0; slot < slotCount; slot++)
            {
                int mode = (slot == 0) ? WemobaHomeBgSwitcher.ModeRotateAll : (slot - 1);
                int col = slot % 2;
                int row = slot / 2;
                float x = (col == 0) ? -76f : 76f;
                float y = 106f - (float)row * 32f;

                string btnName = BgBtnPrefix + mode.ToString();
                string shortName = WemobaHomeBgSwitcher.GetBgShortNameByIndex(mode);

                UIWidget btnBg;
                UILabel btnLbl;
                CreateDrawerButton(
                    _homePage, btnName, x, y, 142, 28,
                    UnselectedBtnColor, shortName, 15, 12, uiLayer,
                    bgClickDelegate, out btnBg, out btnLbl);

                _bgBtnModes[_bgBtnCount] = mode;
                _bgBtnBgs[_bgBtnCount] = btnBg;
                _bgBtnLabels[_bgBtnCount] = btnLbl;
                _bgBtnCount++;
            }

            // 区域 2：冬季飘雪与红福（Y = -88 单行横条）
            CreateLabel(
                _homePage, "SecWinterTitle", -62f, -88f, 176, 26, 17,
                "冬季飘雪与红福", UnselectedTextColor, NGUIText.Alignment.Left, 10, uiLayer);

            CreateDrawerButton(
                _homePage, "DrawerWinterFxBtn", 92f, -88f, 112, 30,
                UnselectedBtnColor, "已开启", 15, 12, uiLayer,
                new UIEventListener.VoidDelegate(OnWinterFxButtonClicked),
                out _winterFxBtnBg, out _winterFxBtnLabel);

            // 区域 3：大厅主题音乐（2 × 2 网格）
            CreateLabel(
                _homePage, "SecBgmTitle", 0f, -120f, 294, 22, 16,
                "大厅主题音乐", SectionTextColor, NGUIText.Alignment.Left, 10, uiLayer);

            UIEventListener.VoidDelegate bgmClickDelegate = new UIEventListener.VoidDelegate(OnBgmButtonClicked);
            int bgmCount = WemobaHomeBgSettingsUi.GetBgmThemeCount();
            if (bgmCount < 0)
            {
                bgmCount = 0;
            }
            if (bgmCount > MaxBgmButtons)
            {
                bgmCount = MaxBgmButtons;
            }

            _bgmBtnCount = 0;
            for (int b = 0; b < bgmCount; b++)
            {
                int col = b % 2;
                int row = b / 2;
                float x = (col == 0) ? -76f : 76f;
                float y = -150f - (float)row * 36f;

                string btnName = BgmBtnPrefix + b.ToString();
                string bgmName = WemobaHomeBgSettingsUi.GetBgmShortName(b);

                UIWidget btnBg;
                UILabel btnLbl;
                CreateDrawerButton(
                    _homePage, btnName, x, y, 142, 32,
                    UnselectedBtnColor, bgmName, 15, 12, uiLayer,
                    bgmClickDelegate, out btnBg, out btnLbl);

                _bgmBtnBgs[_bgmBtnCount] = btnBg;
                _bgmBtnLabels[_bgmBtnCount] = btnLbl;
                _bgmBtnCount++;
            }

            _drawerOpen = false;
            _drawerRoot.SetActive(false);
        }

        private static GameObject Page(GameObject card, string name)
        {
            GameObject page = new GameObject(name);
            page.layer = card.layer;
            page.transform.parent = card.transform;
            page.transform.localPosition = Vector3.zero;
            page.transform.localRotation = Quaternion.identity;
            page.transform.localScale = Vector3.one;
            return page;
        }

        private static void OnTab(GameObject go)
        {
            SelectTab(go.name == "BattleTab");
        }

        private static void SelectTab(bool battle)
        {
            _homePage.SetActive(!battle);
            _battlePage.SetActive(battle);
            ApplySelectableStyle(_tabBgs[0], _tabLabels[0], !battle);
            ApplySelectableStyle(_tabBgs[1], _tabLabels[1], battle);
            UILabel selected = _tabLabels[battle ? 1 : 0];
            if (selected != null)
            {
                selected.color = new Color(.10f, .15f, .22f, 1);
                selected.effectStyle = UILabel.Effect.None;
            }
        }

        private static Texture2D TabTexture()
        {
            if (_pill != null) return _pill;
            _pill = new Texture2D(142, 28, TextureFormat.RGBA32, false);
            _pill.wrapMode = TextureWrapMode.Clamp;
            Color32[] pixels = new Color32[142*28];
            for (int i = 0; i < pixels.Length; ++i)
            {
                float x = Mathf.Max(0, Mathf.Abs(i % 142 - 70.5f) - 57);
                float y = i / 142 - 13.5f;
                float alpha = Mathf.Clamp01(14.5f - Mathf.Sqrt(x*x + y*y));
                pixels[i] = new Color32(255, 255, 255, (byte)(255 * alpha));
            }
            _pill.SetPixels32(pixels);
            _pill.Apply(false, true);
            return _pill;
        }

        internal static UIWidget CreatePanelSurface(
            GameObject parent, string name, float x, float y,
            int width, int height, Color color, int depth, int layer)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent.transform;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            bool pill = parent.name == "LobbyTab" || parent.name == "BattleTab";
            if (!pill && _panelAtlas != null)
            {
                UISprite sp = go.AddComponent(typeof(UISprite)) as UISprite;
                if (sp != null)
                {
                    sp.atlas = _panelAtlas;
                    sp.spriteName = "sanjimianban_bg";
                    sp.type = UISprite.Type.Sliced;
                    sp.width = width;
                    sp.height = height;
                    sp.color = color;
                    sp.depth = depth;
                    return sp;
                }
            }

            UITexture tex = go.AddComponent(typeof(UITexture)) as UITexture;
            if (tex != null)
            {
                tex.mainTexture = pill ? TabTexture() : _whiteTex;
                tex.shader = Shader.Find("Unlit/Transparent Colored");
                tex.width = width;
                tex.height = height;
                tex.color = color;
                tex.depth = depth;
                return tex;
            }

            return null;
        }

        internal static UILabel CreateLabel(
            GameObject parent, string name, float x, float y,
            int width, int height, int fontSize, string text,
            Color color, NGUIText.Alignment alignment, int depth, int layer)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent.transform;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UILabel lbl = go.AddComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                if (_cachedTtfFont != null)
                {
                    lbl.trueTypeFont = _cachedTtfFont;
                }
                else if (_cachedUiFont != null)
                {
                    lbl.bitmapFont = _cachedUiFont;
                }
                lbl.rawPivot = UIWidget.Pivot.Center;
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                lbl.fontSize = fontSize;
                lbl.SetDimensions(width, height);
                lbl.color = color;
                lbl.text = text;
                lbl.alignment = alignment;
                lbl.effectStyle = UILabel.Effect.Outline;
                lbl.effectColor = new Color(0f, 0f, 0f, 0.85f);
                lbl.effectDistance = new Vector2(1f, 1f);
                lbl.depth = depth;
            }
            return lbl;
        }

        internal static void CreateDrawerButton(
            GameObject parent, string name, float x, float y,
            int width, int height, Color bgColor, string text,
            int fontSize, int baseDepth, int layer,
            UIEventListener.VoidDelegate onClick,
            out UIWidget bgWidget, out UILabel lblWidget)
        {
            GameObject btnGo = new GameObject(name);
            btnGo.layer = layer;
            btnGo.transform.parent = parent.transform;
            btnGo.transform.localPosition = new Vector3(x, y, 0f);
            btnGo.transform.localRotation = Quaternion.identity;
            btnGo.transform.localScale = Vector3.one;

            bgWidget = CreatePanelSurface(btnGo, "Bg", 0f, 0f, width, height, bgColor, baseDepth, layer);

            BoxCollider bc = btnGo.AddComponent(typeof(BoxCollider)) as BoxCollider;
            if (bc != null)
            {
                bc.size = new Vector3((float)width, (float)height, 2f);
                bc.center = Vector3.zero;
            }

            UIEventListener ev = UIEventListener.Get(btnGo);
            if (ev != null)
            {
                ev.onClick = onClick;
            }

            lblWidget = CreateLabel(
                btnGo, "Label", 0f, 0f, width - 10, height - 4, fontSize,
                text, UnselectedTextColor, NGUIText.Alignment.Center, baseDepth + 1, layer);
        }

        private static void OnThemeEntryClicked(GameObject go)
        {
            try
            {
                if (_drawerRoot == null)
                {
                    return;
                }
                _drawerOpen = !_drawerOpen;
                _drawerRoot.SetActive(_drawerOpen);
                if (_drawerOpen)
                {
                    RefreshDrawerVisuals();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeThemeDrawer] OnThemeEntryClicked failed: " + ex.Message);
            }
        }

        private static void OnCloseDrawerClicked(GameObject go)
        {
            CloseDrawerIfOpen();
        }

        private static void OnBgModeButtonClicked(GameObject go)
        {
            if (go == null || string.IsNullOrEmpty(go.name))
            {
                return;
            }
            if (!go.name.StartsWith(BgBtnPrefix))
            {
                return;
            }

            string numStr = go.name.Substring(BgBtnPrefix.Length);
            int mode;
            if (!int.TryParse(numStr, out mode))
            {
                return;
            }

            try
            {
                WemobaHomeBgSettingsUi.SetHomeBgModeAndApply(mode, true);
                RefreshDrawerVisuals();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeThemeDrawer] OnBgModeButtonClicked failed: " + ex.Message);
            }
        }

        private static void OnWinterFxButtonClicked(GameObject go)
        {
            try
            {
                bool nextEnabled = !WemobaHomeBgSwitcher.IsWinterFestivalFxEnabled();
                WemobaHomeBgSettingsUi.SetWinterFxAndApply(nextEnabled, true);
                RefreshDrawerVisuals();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeThemeDrawer] OnWinterFxButtonClicked failed: " + ex.Message);
            }
        }

        private static void OnBgmButtonClicked(GameObject go)
        {
            if (go == null || string.IsNullOrEmpty(go.name))
            {
                return;
            }
            if (!go.name.StartsWith(BgmBtnPrefix))
            {
                return;
            }

            string numStr = go.name.Substring(BgmBtnPrefix.Length);
            int idx;
            if (!int.TryParse(numStr, out idx))
            {
                return;
            }

            try
            {
                WemobaHomeBgSettingsUi.SetBgmTheme(idx, true);
                RefreshDrawerVisuals();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeThemeDrawer] OnBgmButtonClicked failed: " + ex.Message);
            }
        }

        private static void HarvestPanelAtlas(MainEntryCtrl ctrl)
        {
            if (_panelAtlas != null && _panelAtlas.GetSprite("sanjimianban_bg") != null)
            {
                return;
            }

            UIAtlas found = TryFindAtlasWithSprite(ctrl.equBtn, "sanjimianban_bg");
            if (found == null)
            {
                found = TryFindAtlasWithSprite(ctrl.kjBtn, "sanjimianban_bg");
            }
            if (found == null)
            {
                found = TryFindAtlasWithSprite(ctrl.stoneBtn, "sanjimianban_bg");
            }
            if (found == null && ctrl.gameObject != null)
            {
                found = TryFindAtlasWithSprite(ctrl.gameObject, "sanjimianban_bg");
            }
            if (found != null)
            {
                _panelAtlas = found;
            }
        }

        private static UIAtlas FindBaoshiAtlas(MainEntryCtrl ctrl)
        {
            if (ctrl != null)
            {
                UIAtlas found = TryFindAtlasWithSprite(ctrl.stoneBtn, "Baoshi_Icon");
                if (found != null)
                {
                    return found;
                }
            }
            if (_panelAtlas != null && _panelAtlas.GetSprite("Baoshi_Icon") != null)
            {
                return _panelAtlas;
            }
            if (ctrl != null && ctrl.gameObject != null)
            {
                return TryFindAtlasWithSprite(ctrl.gameObject, "Baoshi_Icon");
            }
            return null;
        }

        private static UIAtlas TryFindAtlasWithSprite(GameObject root, string spriteName)
        {
            if (root == null || string.IsNullOrEmpty(spriteName))
            {
                return null;
            }
            try
            {
                Component[] sprites = root.GetComponentsInChildren(typeof(UISprite), true);
                if (sprites != null)
                {
                    for (int i = 0; i < sprites.Length; i++)
                    {
                        UISprite sp = sprites[i] as UISprite;
                        if (sp != null && sp.atlas != null && sp.atlas.GetSprite(spriteName) != null)
                        {
                            return sp.atlas;
                        }
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        internal static void HarvestFont(GameObject root)
        {
            if (_cachedTtfFont != null || _cachedUiFont != null || root == null)
            {
                return;
            }
            try
            {
                Component[] labels = root.GetComponentsInChildren(typeof(UILabel), true);
                if (labels != null)
                {
                    for (int i = 0; i < labels.Length; i++)
                    {
                        UILabel l = labels[i] as UILabel;
                        if (l == null)
                        {
                            continue;
                        }
                        if (l.trueTypeFont != null)
                        {
                            _cachedTtfFont = l.trueTypeFont;
                            return;
                        }
                        if (l.bitmapFont != null)
                        {
                            if (l.bitmapFont.isDynamic && l.bitmapFont.dynamicFont != null)
                            {
                                _cachedTtfFont = l.bitmapFont.dynamicFont;
                                return;
                            }
                            if (_cachedUiFont == null)
                            {
                                _cachedUiFont = l.bitmapFont;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        internal static void EnsureWhiteTex()
        {
            if (_whiteTex != null)
            {
                return;
            }
            _whiteTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            Color[] px = new Color[] { Color.white, Color.white, Color.white, Color.white };
            _whiteTex.SetPixels(px);
            _whiteTex.Apply(false, false);
            _whiteTex.hideFlags = HideFlags.HideAndDontSave;
        }

        private static void ResetDrawerCache()
        {
            _boundMainCtrl = null;
            _homePage = _battlePage = null;
            Array.Clear(_mapBgs, 0, _mapBgs.Length);
            Array.Clear(_mapLabels, 0, _mapLabels.Length);
            Array.Clear(_tabBgs, 0, _tabBgs.Length);
            Array.Clear(_tabLabels, 0, _tabLabels.Length);
            _drawerRoot = null;
            _drawerOpen = false;
            _bgBtnCount = 0;
            for (int i = 0; i < MaxBgButtons; i++)
            {
                _bgBtnModes[i] = 0;
                _bgBtnBgs[i] = null;
                _bgBtnLabels[i] = null;
            }
            _winterFxBtnBg = null;
            _winterFxBtnLabel = null;
            _bgmBtnCount = 0;
            for (int j = 0; j < MaxBgmButtons; j++)
            {
                _bgmBtnBgs[j] = null;
                _bgmBtnLabels[j] = null;
            }
        }
    }
}
