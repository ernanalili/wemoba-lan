using System;
using UnityEngine;

namespace WemobaLan
{
    public static class WemobaChangelogNotice
    {
        private const string LegacyEntryBtnName = "__WemobaChangelogBtn__";
        private const string PanelRootName = "__WemobaChangelogPanel__";
        private const string BottomBarSlotPath = "DiBianLanAnchor/DiBianLan_logic/DiBianLan/GameObject/YouXiang_lojic";
        private const float ViewCenterY = -24f;
        private const float ViewWidth = 624f;
        private const float ViewHeight = 336f;
        private const float TrackHeight = 320f;
        private const float MinThumbHeight = 44f;

        private const string NoticeTitle = "更新公告";
        private const string NoticeBody =
            "v27-hf15（2027-01-01）\n" +
            "\n" +
            "【排位赛】\n" +
            "· 单人匹配改为创建 5V5 十人联机房间（可选 1901 小地图 / 1902 大地图）\n" +
            "· 排位对局内全部采用官方数值与规则\n" +
            "\n" +
            "【大乱斗】\n" +
            "· 5V5 大乱斗（1908）恢复官方设定：Lv3 / 1400 金币 / 正常自然跳钱\n" +
            "· 5V5 火力大乱斗（1915）维持现状\n" +
            "\n" +
            "【兵线与野怪】\n" +
            "· 非排位模式 0~5 分钟保持官方血量，5~20 分钟逐步提升新出生小兵与野怪生命值至 +120%\n" +
            "\n" +
            "【英雄调整与修复】\n" +
            "· 众神之王（宙斯）、矮人之神：恢复官方数值与机制\n" +
            "· 路西法：恢复官方数值与机制（修复大招结束后多沉默问题），仅非排位大招 CD 微调为 55 秒\n" +
            "· 雷神之锤：修复大招不回血；1 技能恢复攻击小兵与野怪\n" +
            "· 灵狐公主：修复大招击杀返还 50% 冷却仅一血生效的问题\n" +
            "· 牛头人之神：修复大招无法对友方英雄释放的问题\n" +
            "· 吕布、叶晓晓：修复 2 技能护盾公式异常\n" +
            "· 孙悟空：2 技能改用独立移速 Buff，不再覆盖众神之力\n" +
            "· 小丑傀儡师：补齐 Lv0 傀儡攻速与攻击力系数调整\n" +
            "· 科技之神：Lv0 大招保持 40 秒，Lv1 / Lv2 为 50 / 40 秒\n" +
            "· 戚歌：修复野怪仍会被击退及晕眩初始化的问题\n" +
            "· 斯巴达之王：1 技能特效与伤害范围对齐\n" +
            "· 净化：修复非排位模式无法立即解除船长 1 技能击飞的问题\n" +
            "· 船长：修复非排位模式大招期间可闪现出去的问题\n" +
            "· 男枪：修复联机大招无法拖动转动的问题\n" +
            "· 鲨鱼：优化出钩闪现窗口判定及双鲨鱼拉取终点兜底\n" +
            "\n" +
            "【装备与系统】\n" +
            "· 打野刀：恢复各刀原生狩猎伤害与映射（猎人短刀 +20，进阶 +40），补齐离线与 AI 买卖同步，修正巨刃与法刃合成材料错配\n" +
            "· 被动组与配方：补齐 5327/6327/5347/6347 被动组隔离，修正 6349 暴烈护甲跨系列配方与部分装备描述\n" +
            "· 沙盒：开启停兵后同步暂停水晶出兵计时，修复更换英雄下一页按钮失效\n" +
            "· 战斗与结算：修复点击切敌后自动切换目标、结算页面名称错位\n" +
            "· 违禁词：扩充昵称与聊天敏感词库并支持全角字母数字识别";

        private static MainEntryCtrl _boundCtrl;
        private static GameObject _panelRoot;
        private static GameObject _scrollGo;
        private static UIPanel _clipPanel;
        private static UIScrollView _scrollView;
        private static UILabel _bodyLabel;
        private static UIWidget _thumbWidget;
        private static bool _isOpen;

        private static UIAtlas _panelAtlas;
        private static UIAtlas _closeAtlas;
        private static Texture2D _whiteTex;
        private static Font _ttfFont;
        private static UIFont _uiFont;

        public static bool IsOpen { get { return _isOpen && _panelRoot != null && _panelRoot.activeSelf; } }

        public static void AttachToMainEntry(MainEntryCtrl ctrl)
        {
            if (ctrl == null || ctrl.gameObject == null) return;
            EnsureWhiteTex();
            HarvestFont(ctrl.gameObject);
            HarvestOfficialAtlases(ctrl);

            Transform parentTr = ctrl.transform;
            DestroyLegacyObjects(parentTr);
            Transform legacyAnchor = parentTr.Find("DiBianLanAnchor");
            if (legacyAnchor != null) DestroyLegacyObjects(legacyAnchor);

            Transform slotTr = parentTr.Find(BottomBarSlotPath);
            if (slotTr != null)
            {
                ConfigureBottomBarButton(ctrl, slotTr.gameObject);
            }
            else
            {
                Debug.LogWarning("[WemobaChangelogNotice] Bottom bar slot not found: " + BottomBarSlotPath);
            }

            if (_boundCtrl == ctrl && _panelRoot != null)
            {
                return;
            }
            _boundCtrl = ctrl;
            _isOpen = false;

            Transform oldPanel = parentTr.Find(PanelRootName);
            if (oldPanel != null)
            {
                oldPanel.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(oldPanel.gameObject);
            }

            _panelRoot = BuildPanel(parentTr, parentTr.gameObject.layer);
            _panelRoot.SetActive(false);
        }

        public static void CloseIfOpen()
        {
            _isOpen = false;
            if (_panelRoot != null && _panelRoot.activeSelf)
            {
                _panelRoot.SetActive(false);
            }
        }

        private static void DestroyLegacyObjects(Transform root)
        {
            Transform oldBtn = root.Find(LegacyEntryBtnName);
            if (oldBtn != null)
            {
                oldBtn.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(oldBtn.gameObject);
            }
        }

        private static void ConfigureBottomBarButton(MainEntryCtrl ctrl, GameObject slotGo)
        {
            slotGo.SetActive(true);

            EntryUI entryUi = slotGo.GetComponent(typeof(EntryUI)) as EntryUI;
            if (entryUi != null) entryUi.enabled = false;

            ClearUiButtonClicks(slotGo);
            UIEventListener.VoidDelegate onClick = new UIEventListener.VoidDelegate(OnEntryClicked);
            UIEventListener.Get(slotGo).onClick = onClick;

            Transform contentTr = slotGo.transform.Find("YouXiang");
            if (contentTr == null && slotGo.transform.childCount > 0)
            {
                contentTr = slotGo.transform.GetChild(0);
            }
            if (contentTr == null) return;

            contentTr.gameObject.SetActive(true);
            ClearUiButtonClicks(contentTr.gameObject);
            if (contentTr.GetComponent(typeof(Collider)) != null)
            {
                UIEventListener.Get(contentTr.gameObject).onClick = onClick;
            }

            UILabel refLabel = FindReferenceBottomBarLabel(ctrl);
            // Disable every descendant UILabel except the single owned "Label" on contentTr.
            Component[] allLabels = slotGo.GetComponentsInChildren(typeof(UILabel), true);
            UILabel primaryLabel = null;
            Transform upperLbl = contentTr.Find("Label");
            if (upperLbl != null) primaryLabel = upperLbl.GetComponent(typeof(UILabel)) as UILabel;
            if (allLabels != null)
            {
                for (int i = 0; i < allLabels.Length; i++)
                {
                    UILabel lb = allLabels[i] as UILabel;
                    if (lb == null || lb == primaryLabel) continue;
                    lb.text = string.Empty;
                    lb.gameObject.SetActive(false);
                }
            }

            // Keep only the main envelope icon UISprite; hide any badge, dot, or baked text sprite.
            Component[] allSprites = slotGo.GetComponentsInChildren(typeof(UISprite), true);
            UISprite iconSprite = null;
            int bestScore = int.MinValue;
            if (allSprites != null)
            {
                for (int i = 0; i < allSprites.Length; i++)
                {
                    UISprite sp = allSprites[i] as UISprite;
                    if (sp == null) continue;
                    string lower = (sp.name ?? string.Empty).ToLower();
                    if (lower.Contains("red") || lower.Contains("dot") || lower.Contains("hong") ||
                        lower.Contains("tip") || lower.Contains("num") || lower.Contains("clip") ||
                        lower.Contains("dian") || lower.Contains("zi") || lower.Contains("txt") ||
                        lower.Contains("text") || lower.Contains("label"))
                    {
                        sp.gameObject.SetActive(false);
                        continue;
                    }
                    int score = sp.width * sp.height;
                    if (sp.name == "Sprite") score += 100000;
                    if (sp.transform.localPosition.y >= -6f) score += 50000;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        iconSprite = sp;
                    }
                }
                for (int i = 0; i < allSprites.Length; i++)
                {
                    UISprite sp = allSprites[i] as UISprite;
                    if (sp == null) continue;
                    bool keep = (sp == iconSprite);
                    sp.gameObject.SetActive(keep);
                    if (keep && sp.GetComponent(typeof(Collider)) != null)
                    {
                        UIEventListener.Get(sp.gameObject).onClick = onClick;
                    }
                }
            }

            if (primaryLabel == null)
            {
                primaryLabel = CreateLabel(
                    contentTr, "Label", 0f, -20f, 56, 24, 18, "公告",
                    new Color(0.86f, 0.90f, 0.96f, 1f), 20, contentTr.gameObject.layer,
                    UIWidget.Pivot.Center, NGUIText.Alignment.Center);
            }
            primaryLabel.gameObject.SetActive(true);
            ApplyBottomBarLabelStyle(primaryLabel, refLabel);
        }

        private static UILabel FindReferenceBottomBarLabel(MainEntryCtrl ctrl)
        {
            Transform setTr = ctrl.transform.Find("DiBianLanAnchor/DiBianLan_logic/DiBianLan/GameObject/SetBG_lojic");
            if (setTr == null) return null;
            Component[] labels = setTr.gameObject.GetComponentsInChildren(typeof(UILabel), true);
            if (labels == null) return null;
            for (int i = 0; i < labels.Length; i++)
            {
                UILabel lb = labels[i] as UILabel;
                if (lb != null && lb.gameObject.activeInHierarchy) return lb;
            }
            return null;
        }

        private static void ApplyBottomBarLabelStyle(UILabel dst, UILabel refLbl)
        {
            dst.rawPivot = UIWidget.Pivot.Center;
            dst.alignment = NGUIText.Alignment.Center;
            dst.overflowMethod = UILabel.Overflow.ShrinkContent;
            dst.transform.localScale = Vector3.one;
            if (refLbl != null)
            {
                dst.fontSize = refLbl.fontSize;
                dst.color = refLbl.color;
                dst.effectStyle = refLbl.effectStyle;
                dst.effectColor = refLbl.effectColor;
                dst.effectDistance = refLbl.effectDistance;
                dst.width = Mathf.Max(56, refLbl.width);
                dst.height = Mathf.Max(24, refLbl.height);
                dst.depth = refLbl.depth;
                Vector3 rp = refLbl.transform.localPosition;
                dst.transform.localPosition = new Vector3(0f, rp.y, rp.z);
            }
            else
            {
                dst.fontSize = 18;
                dst.color = new Color(0.86f, 0.90f, 0.96f, 1f);
                dst.width = 56;
                dst.height = 24;
                dst.transform.localPosition = new Vector3(0f, -20f, 0f);
            }
            dst.text = "公告";
        }

        private static void ClearUiButtonClicks(GameObject go)
        {
            UIButton btn = go.GetComponent(typeof(UIButton)) as UIButton;
            if (btn != null && btn.onClick != null) btn.onClick.Clear();
        }

        private static void OnEntryClicked(GameObject go)
        {
            if (_panelRoot == null) return;
            bool nextOpen = !_isOpen;
            if (nextOpen)
            {
                WemobaHomeThemeDrawer.CloseDrawerIfOpen();
                ResetScrollToTop();
            }
            _isOpen = nextOpen;
            _panelRoot.SetActive(_isOpen);
            if (_isOpen) UpdateScrollThumb();
        }

        private static void OnCloseClicked(GameObject go)
        {
            CloseIfOpen();
        }

        private static void ResetScrollToTop()
        {
            if (_scrollView != null) _scrollView.DisableSpring();
            if (_scrollGo != null) _scrollGo.transform.localPosition = new Vector3(0f, ViewCenterY, 0f);
            if (_clipPanel != null) _clipPanel.clipOffset = Vector2.zero;
        }

        private static void OnScrollMoved(float x, float y)
        {
            UpdateScrollThumb();
        }

        private static void UpdateScrollThumb()
        {
            if (_thumbWidget == null || _clipPanel == null) return;
            float contentH = (_bodyLabel != null) ? (float)_bodyLabel.height + 24f : 900f;
            if (contentH <= ViewHeight + 1f)
            {
                _thumbWidget.height = (int)TrackHeight;
                _thumbWidget.transform.localPosition = new Vector3(304f, ViewCenterY, 0f);
                return;
            }
            float thumbH = Mathf.Clamp(TrackHeight * (ViewHeight / contentH), MinThumbHeight, TrackHeight);
            _thumbWidget.height = Mathf.RoundToInt(thumbH);
            float maxScroll = contentH - ViewHeight;
            float t = Mathf.Clamp01(-_clipPanel.clipOffset.y / maxScroll);
            float travel = (TrackHeight - thumbH) * 0.5f;
            float y = ViewCenterY + travel - t * travel * 2f;
            _thumbWidget.transform.localPosition = new Vector3(304f, y, 0f);
        }

        private static GameObject BuildPanel(Transform parent, int layer)
        {
            GameObject root = new GameObject(PanelRootName);
            root.layer = layer;
            root.transform.parent = parent;
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.identity;
            root.transform.localScale = Vector3.one;

            // Sit above lobby hero VFX and theme drawer (4600).
            UIPanel rootPanel = (UIPanel)root.AddComponent(typeof(UIPanel));
            rootPanel.depth = 4610;

            GameObject maskGo = CreateRect(root.transform, "Mask", 0f, 0f, 2600, 1600,
                new Color(0f, 0f, 0f, 0.62f), 1, layer);
            BoxCollider maskCol = (BoxCollider)maskGo.AddComponent(typeof(BoxCollider));
            maskCol.size = new Vector3(2600f, 1600f, 2f);
            UIEventListener.Get(maskGo).onClick = new UIEventListener.VoidDelegate(OnCloseClicked);

            // Official 9-slice panel frame (sanjimianban_bg).
            UIWidget frameBg = CreateOfficialSliced(root.transform, "CardBg", _panelAtlas, "sanjimianban_bg",
                0f, 0f, 700, 460, new Color(0.90f, 0.94f, 1f, 0.98f), new Color(0.08f, 0.12f, 0.20f, 0.97f), 2, layer);
            BoxCollider cardCol = (BoxCollider)frameBg.gameObject.AddComponent(typeof(BoxCollider));
            cardCol.size = new Vector3(700f, 460f, 2f);

            // Official opaque inner content recess.
            CreateOfficialSliced(root.transform, "ContentRecess", _panelAtlas, "sanjimianban_butoumingquyu",
                0f, ViewCenterY, 648, 356, new Color(0.70f, 0.78f, 0.90f, 0.85f), new Color(0.05f, 0.08f, 0.14f, 0.85f), 3, layer);

            // Official header banner + centered gold title + divider.
            CreateOfficialSliced(root.transform, "TitleBanner", _panelAtlas, "slice_title_bg",
                0f, 192f, 668, 52, new Color(0.88f, 0.94f, 1f, 0.92f), new Color(0.11f, 0.18f, 0.30f, 0.90f), 4, layer);
            CreateRect(root.transform, "HeaderLine", 0f, 162f, 648, 2,
                new Color(0.76f, 0.66f, 0.42f, 0.55f), 5, layer);
            CreateLabel(root.transform, "Title", 0f, 192f, 320, 36, 24, NoticeTitle,
                new Color(1f, 0.93f, 0.72f, 1f), 6, layer, UIWidget.Pivot.Center, NGUIText.Alignment.Center);

            // Official close button sprite (highest collider depth inside rootPanel).
            BuildCloseButton(root.transform, layer);

            // Scrollable text viewport (child panel above rootPanel).
            _scrollGo = new GameObject("Scroll");
            _scrollGo.layer = layer;
            _scrollGo.transform.parent = root.transform;
            _scrollGo.transform.localPosition = new Vector3(0f, ViewCenterY, 0f);
            _scrollGo.transform.localRotation = Quaternion.identity;
            _scrollGo.transform.localScale = Vector3.one;

            _clipPanel = (UIPanel)_scrollGo.AddComponent(typeof(UIPanel));
            _clipPanel.depth = 4612;
            _clipPanel.clipping = UIDrawCall.Clipping.SoftClip;
            _clipPanel.baseClipRegion = new Vector4(0f, 0f, ViewWidth, ViewHeight);
            _clipPanel.clipSoftness = new Vector2(0f, 6f);
            _clipPanel.clipOffset = Vector2.zero;

            _scrollView = (UIScrollView)_scrollGo.AddComponent(typeof(UIScrollView));
            _scrollView.movement = UIScrollView.Movement.Vertical;
            _scrollView.mDisableMove = false;
            _scrollView.restrictWithinPanel = true;
            _scrollView.disableDragIfFits = false;
            _scrollView.dragEffect = UIScrollView.DragEffect.MomentumAndSpring;
            _scrollView.contentPivot = UIWidget.Pivot.TopLeft;
            _scrollView.scrollWheelFactor = 0.35f;
            _scrollView.m_OnAfterScrollViewMove = new UIScrollView.OnAfterScrollViewMove(OnScrollMoved);

            _bodyLabel = CreateLabel(
                _scrollGo.transform, "Body", -298f, 158f, 590, 1000, 17, NoticeBody,
                new Color(0.92f, 0.95f, 1f, 1f), 8, layer, UIWidget.Pivot.TopLeft, NGUIText.Alignment.Left);
            _bodyLabel.overflowMethod = UILabel.Overflow.ResizeHeight;
            _bodyLabel.spacingY = 6;
            _bodyLabel.text = NoticeBody;

            // Static hit surface on rootPanel (depth 10 > CardBg 2) so NGUI always routes drags to ScrollView.
            GameObject dragGo = CreateRect(root.transform, "DragSurface", 0f, ViewCenterY,
                (int)ViewWidth, (int)ViewHeight, new Color(1f, 1f, 1f, 0.004f), 10, layer);
            BoxCollider dragCol = (BoxCollider)dragGo.AddComponent(typeof(BoxCollider));
            dragCol.size = new Vector3(ViewWidth, ViewHeight, 2f);
            UIDragScrollView dragComp = (UIDragScrollView)dragGo.AddComponent(typeof(UIDragScrollView));
            dragComp.scrollView = _scrollView;

            // Visual vertical scrollbar indicator on right edge of viewport.
            CreateRect(root.transform, "ScrollTrack", 304f, ViewCenterY, 6, (int)TrackHeight,
                new Color(1f, 1f, 1f, 0.14f), 12, layer);
            _thumbWidget = CreateRectWidget(root.transform, "ScrollThumb", 304f, ViewCenterY + 100f, 6, 96,
                new Color(0.88f, 0.78f, 0.54f, 0.78f), 13, layer);

            return root;
        }

        private static void BuildCloseButton(Transform parent, int layer)
        {
            GameObject go = new GameObject("CloseBtn");
            go.layer = layer;
            go.transform.parent = parent;
            go.transform.localPosition = new Vector3(310f, 192f, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            if (_closeAtlas != null && _closeAtlas.GetSprite("close") != null)
            {
                UISprite sp = (UISprite)go.AddComponent(typeof(UISprite));
                sp.atlas = _closeAtlas;
                sp.spriteName = "close";
                sp.type = UISprite.Type.Simple;
                sp.width = 48;
                sp.height = 44;
                sp.depth = 20;
            }
            else
            {
                CreateOfficialSliced(go.transform, "Bg", _panelAtlas, "huangse_teshubtn_zhong",
                    0f, 0f, 68, 34, Color.white, new Color(0.45f, 0.18f, 0.18f, 0.96f), 20, layer);
                CreateLabel(go.transform, "Label", 0f, 0f, 60, 28, 17, "关闭",
                    Color.white, 21, layer, UIWidget.Pivot.Center, NGUIText.Alignment.Center);
            }

            BoxCollider col = (BoxCollider)go.AddComponent(typeof(BoxCollider));
            col.size = new Vector3(60f, 52f, 2f);
            UIEventListener.Get(go).onClick = new UIEventListener.VoidDelegate(OnCloseClicked);
        }

        private static UIWidget CreateOfficialSliced(
            Transform parent, string name, UIAtlas atlas, string spriteName,
            float x, float y, int w, int h, Color tint, Color fallbackColor, int depth, int layer)
        {
            if (atlas != null && atlas.GetSprite(spriteName) != null)
            {
                GameObject go = new GameObject(name);
                go.layer = layer;
                go.transform.parent = parent;
                go.transform.localPosition = new Vector3(x, y, 0f);
                go.transform.localRotation = Quaternion.identity;
                go.transform.localScale = Vector3.one;

                UISprite sp = (UISprite)go.AddComponent(typeof(UISprite));
                sp.atlas = atlas;
                sp.spriteName = spriteName;
                sp.type = UISprite.Type.Sliced;
                sp.width = w;
                sp.height = h;
                sp.color = tint;
                sp.depth = depth;
                return sp;
            }
            return CreateRectWidget(parent, name, x, y, w, h, fallbackColor, depth, layer);
        }

        private static GameObject CreateRect(
            Transform parent, string name, float x, float y, int w, int h,
            Color color, int depth, int layer)
        {
            return CreateRectWidget(parent, name, x, y, w, h, color, depth, layer).gameObject;
        }

        private static UIWidget CreateRectWidget(
            Transform parent, string name, float x, float y, int w, int h,
            Color color, int depth, int layer)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UITexture tex = (UITexture)go.AddComponent(typeof(UITexture));
            tex.mainTexture = _whiteTex;
            tex.shader = Shader.Find("Unlit/Transparent Colored");
            tex.color = color;
            tex.SetDimensions(w, h);
            tex.depth = depth;
            return tex;
        }

        private static UILabel CreateLabel(
            Transform parent, string name, float x, float y, int w, int h,
            int fontSize, string text, Color color, int depth, int layer,
            UIWidget.Pivot pivot, NGUIText.Alignment alignment)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UILabel lb = (UILabel)go.AddComponent(typeof(UILabel));
            if (_ttfFont != null) lb.trueTypeFont = _ttfFont;
            else if (_uiFont != null) lb.bitmapFont = _uiFont;
            // Use rawPivot so NGUI never shifts localPosition from default Center (100x100) corners.
            lb.rawPivot = pivot;
            lb.alignment = alignment;
            lb.fontSize = fontSize;
            lb.color = color;
            lb.effectStyle = UILabel.Effect.Outline;
            lb.effectColor = new Color(0f, 0f, 0f, 0.85f);
            lb.effectDistance = new Vector2(1f, 1f);
            lb.SetDimensions(w, h);
            lb.depth = depth;
            lb.text = text ?? string.Empty;
            return lb;
        }

        private static void HarvestOfficialAtlases(MainEntryCtrl ctrl)
        {
            if (_panelAtlas != null && _panelAtlas.GetSprite("sanjimianban_bg") != null &&
                _closeAtlas != null && _closeAtlas.GetSprite("close") != null)
            {
                return;
            }
            if (_panelAtlas == null)
            {
                _panelAtlas = FindAtlasInRoot(ctrl.equBtn, "sanjimianban_bg");
                if (_panelAtlas == null) _panelAtlas = FindAtlasInRoot(ctrl.kjBtn, "sanjimianban_bg");
                if (_panelAtlas == null) _panelAtlas = FindAtlasInRoot(ctrl.gameObject, "sanjimianban_bg");
            }
            if (_closeAtlas == null && _panelAtlas != null && _panelAtlas.GetSprite("close") != null)
            {
                _closeAtlas = _panelAtlas;
            }
            if (_panelAtlas == null || _closeAtlas == null)
            {
                UnityEngine.Object[] all = Resources.FindObjectsOfTypeAll(typeof(UIAtlas));
                if (all != null)
                {
                    int bestScore = -1;
                    for (int i = 0; i < all.Length; i++)
                    {
                        UIAtlas at = all[i] as UIAtlas;
                        if (at == null) continue;
                        if (_closeAtlas == null && at.GetSprite("close") != null) _closeAtlas = at;
                        if (_panelAtlas == null && at.GetSprite("sanjimianban_bg") != null)
                        {
                            int score = 1;
                            if (at.GetSprite("sanjimianban_butoumingquyu") != null) score += 2;
                            if (at.GetSprite("slice_title_bg") != null) score += 2;
                            if (at.GetSprite("close") != null) score += 2;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                _panelAtlas = at;
                            }
                        }
                    }
                }
            }
            if (_closeAtlas == null && _panelAtlas != null && _panelAtlas.GetSprite("close") != null)
            {
                _closeAtlas = _panelAtlas;
            }
        }

        private static UIAtlas FindAtlasInRoot(GameObject root, string spriteName)
        {
            if (root == null) return null;
            Component[] sprites = root.GetComponentsInChildren(typeof(UISprite), true);
            if (sprites == null) return null;
            for (int i = 0; i < sprites.Length; i++)
            {
                UISprite sp = sprites[i] as UISprite;
                if (sp != null && sp.atlas != null && sp.atlas.GetSprite(spriteName) != null)
                {
                    return sp.atlas;
                }
            }
            return null;
        }

        private static void EnsureWhiteTex()
        {
            if (_whiteTex != null) return;
            _whiteTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            _whiteTex.name = "WemobaChangelogWhite";
            _whiteTex.SetPixels(new Color[] { Color.white, Color.white, Color.white, Color.white });
            _whiteTex.Apply(false, false);
            _whiteTex.hideFlags = HideFlags.HideAndDontSave;
        }

        private static void HarvestFont(GameObject root)
        {
            if (_ttfFont != null || _uiFont != null || root == null) return;
            Component[] labels = root.GetComponentsInChildren(typeof(UILabel), true);
            if (labels == null) return;
            for (int i = 0; i < labels.Length; i++)
            {
                UILabel lb = labels[i] as UILabel;
                if (lb == null) continue;
                if (lb.trueTypeFont != null)
                {
                    _ttfFont = lb.trueTypeFont;
                    return;
                }
                if (lb.bitmapFont != null)
                {
                    if (lb.bitmapFont.isDynamic && lb.bitmapFont.dynamicFont != null)
                    {
                        _ttfFont = lb.bitmapFont.dynamicFont;
                        return;
                    }
                    if (_uiFont == null) _uiFont = lb.bitmapFont;
                }
            }
        }
    }
}
