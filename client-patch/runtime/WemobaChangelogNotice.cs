using System;
using UnityEngine;

namespace WemobaLan
{
    public static class WemobaChangelogNotice
    {
        private const string LegacyEntryBtnName = "__WemobaChangelogBtn__";
        private const string NoticeIconName = "__WemobaNoticeIcon__";
        private const string PanelRootName = "__WemobaChangelogPanel__";
        private const string BottomBarSlotPath = "DiBianLanAnchor/DiBianLan_logic/DiBianLan/GameObject/YouXiang_lojic";
        private const float ViewCenterY = -24f;
        private const float ViewWidth = 624f;
        private const float ViewHeight = 336f;
        private const float TrackHeight = 320f;
        private const float MinThumbHeight = 44f;

        private const string NoticeTitle = "更新公告";
        private const string NoticeBody =
            "v27-hf19（2027-01-02）\n" +
            "\n" +
            "· 大厅和商店的出装方案扩至10格，选人界面移除出装按钮。\n" +
            "· 修正克隆模式（1914）小地图。投票结束后有15秒可调整召唤师技能。\n" +
            "· 调整打野刀经验奖励，初级刀每只野怪额外获得2点经验，升级后为4点。\n" +
            "· 赵云前两击追加伤害，大招命中后可立即行动。吕布追戟距离增至12米，大招围墙不再随击飞目标升空。\n" +
            "· 孙悟空筋斗云增至10.45米，分身瞬发并承接锁定。低于25%生命时可自动分身，中断大招按剩余时间返还冷却。\n" +
            "· 地精之神一、二技能射程增至11米。礼物和奇迹可触发真伤、眩晕和击退，大招期间加速并频繁触发被动。两位英雄新增被动倒计时和血条就绪提示。\n" +
            "· 吞神童子印记可叠4层，持续8秒。强化普攻改为法术伤害，封印只触发一次眩晕并附加30%易伤，往生花伤害提高。\n" +
            "· 叶晓晓单挑也能打满4击，返回后加速。地缚守护范围和护盾增强，大招末段击退、眩晕并获得护盾，拔刀斩可回血、减冷却。\n" +
            "· 排位对局仍100%沿用官方规则和数值。\n" +
            "\n" +
            "v27-hf18（2027-01-02）\n" +
            "\n" +
            "· 选人时，锁定前切换英雄也会实时更新顶部队伍头像。\n" +
            "· 加宽局内技能说明框，靠近屏幕边缘时自动调整位置，避免文字超出屏幕。\n" +
            "· 修复各模式下自定义出装与局内推荐不同步的问题。选人时可切换默认、自定义和大神方案，局内商店也能直接编辑 6 个出装槽位。\n" +
            "· 斗战神金箍棒强化期间，大招指示圈和旋转特效随范围实时缩放。二技能加速后的总移速为（基础移速＋额外移速）×150%。\n" +
            "\n" +
            "v27-hf17（2027-01-02）\n" +
            "\n" +
            "【对局规则与画面】\n" +
            "· 排位赛继续严格采用官方原版规则、数值、技能描述和长按提示。以下自定义平衡调整仅在非排位生效。\n" +
            "· 5V5 大乱斗（1908）恢复开局 2 级、1000 金，每秒获得 2 金。\n" +
            "· 修复小地图夜景显示及风暴天使皮肤（10391）美术资源显示问题。\n" +
            "\n" +
            "【英雄调整与修复】\n" +
            "· 小爱神的隐身陷阱不再露出特效，显形时恢复正常透明度。\n" +
            "· 牛头人之神新增金色时光沙漏复活特效。自身死亡时若大招未处于冷却且蓝量充足，自动消耗法力并进入冷却复活自身。自动复活不受公共冷却限制。\n" +
            "· 牛头复活时降低周围敌人50%移动速度和30%攻击速度，持续5秒。\n" +
            "· 优化叶晓晓技能数值平衡，被动伤害合计计入英雄等级加成。\n" +
            "· 灵狐公主恢复大招晕眩。吞神童子恢复 5 秒封印，期间目标施法会晕眩 2 秒。\n" +
            "· 孙悟空释放分身后加速，闪现不再破隐，假身被敌方击杀会解除本体隐身，筋斗云距离为 9.45 米。金箍棒变大期间，大招范围扩大 15%（5 米至 5.75 米）。\n" +
            "\n" +
            "【联机房间与战绩】\n" +
            "· 结算后可返回原房间，房主已开启选人或新对局时可直接接续。选人锁定后无法离房。\n" +
            "· 等待期间可暂离到大厅，通过悬浮按钮返回房间。短暂断网后自动重连，开始选人时自动返回。\n" +
            "· 优化选人界面英雄列表展开键和队友名称显示，修复连续回放自动进入下一局的问题。\n" +
            "· 房间和局内聊天支持语音转文字，可编辑后发送。取消识别后恢复语音通话录音。\n" +
            "· 战绩增加装备、经济、等级、伤害和承伤明细，修复结算显示截断及人机统计差异影响积分的问题。\n" +
            "\n" +
            "【局内信息】\n" +
            "· 对战面板新增「个人详细属性」页签，同级参考韧性计入装备和增益。\n" +
            "· 非排位补全全英雄精确技能公式。长按技能可按当前属性实时算值，伤害合计为减伤前数值。\n" +
            "\n" +
            "v27-hf16（2027-01-01）\n" +
            "\n" +
            "【排位赛】\n" +
            "· 单人匹配改为创建 5V5 联机房间（可选 1901 小地图 / 1902 大地图，支持补人机，与普通匹配房一致）\n" +
            "· 排位对局内全部采用官方数值与规则\n" +
            "\n" +
            "【大乱斗】\n" +
            "· 5V5 大乱斗（1908）开局 2 级 / 1000 金 / 每秒 2 金\n" +
            "· 5V5 火力大乱斗（1915）维持现状\n" +
            "\n" +
            "【兵线与野怪】\n" +
            "· 非排位模式 0~5 分钟保持官方血量，5~20 分钟逐步提升新出生小兵与野怪生命值至 +120%\n" +
            "\n" +
            "【英雄调整与修复】\n" +
            "· 众神之王（宙斯）、矮人之神：恢复官方数值与机制\n" +
            "· 路西法：恢复官方数值与机制（修复大招结束后多沉默问题），仅非排位大招 CD 微调为 55 秒\n" +
            "· 雷神之锤：修复大招不回血；1 技能恢复攻击小兵与野怪\n" +
            "· 灵狐公主：恢复大招 1 秒晕眩，取消击杀返还冷却\n" +
            "· 牛头人之神：大招新增金色复活印记，满足施法条件时阵亡自动对自己施放\n" +
            "· 吕布、叶晓晓：修复 2 技能护盾公式异常\n" +
            "· 孙悟空：筋斗云距离提升，分身加速 50% 持续 1.5 秒，闪现不再破隐\n" +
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
            UIToggle toggle = slotGo.GetComponent(typeof(UIToggle)) as UIToggle;
            if (toggle != null) toggle.enabled = false;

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

            // Disable every descendant UILabel except our single owned "Label" on contentTr.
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

            // Native "youxiang" sprite (35x52) bakes "邮箱" text into the PNG; disable it and render
            // the clean textless envelope sprite "youxiang-" (34x23) from the exact same atlas instead.
            UIAtlas iconAtlas = null;
            int iconDepth = 12;
            Color iconColor = Color.white;
            Component[] allSprites = slotGo.GetComponentsInChildren(typeof(UISprite), true);
            if (allSprites != null)
            {
                for (int i = 0; i < allSprites.Length; i++)
                {
                    UISprite sp = allSprites[i] as UISprite;
                    if (sp == null || sp.name == NoticeIconName) continue;
                    if (iconAtlas == null && sp.atlas != null && sp.atlas.GetSprite("youxiang-") != null)
                    {
                        iconAtlas = sp.atlas;
                        iconDepth = sp.depth;
                        iconColor = sp.color;
                    }
                    sp.enabled = false;
                    if (sp.gameObject != slotGo && sp.gameObject != contentTr.gameObject)
                    {
                        sp.gameObject.SetActive(false);
                    }
                }
            }
            if (iconAtlas == null) iconAtlas = FindAtlasInRoot(ctrl.gameObject, "youxiang-");

            if (iconAtlas != null)
            {
                Transform iconTr = contentTr.Find(NoticeIconName);
                GameObject iconGo;
                UISprite iconSp;
                if (iconTr != null)
                {
                    iconGo = iconTr.gameObject;
                    iconSp = iconGo.GetComponent(typeof(UISprite)) as UISprite;
                    if (iconSp == null) iconSp = (UISprite)iconGo.AddComponent(typeof(UISprite));
                }
                else
                {
                    iconGo = new GameObject(NoticeIconName);
                    iconGo.layer = contentTr.gameObject.layer;
                    iconGo.transform.parent = contentTr;
                    iconGo.transform.localRotation = Quaternion.identity;
                    iconGo.transform.localScale = Vector3.one;
                    iconSp = (UISprite)iconGo.AddComponent(typeof(UISprite));
                }
                iconGo.SetActive(true);
                iconGo.transform.localPosition = new Vector3(0f, 11f, 0f);
                iconSp.enabled = true;
                iconSp.atlas = iconAtlas;
                iconSp.spriteName = "youxiang-";
                iconSp.type = UISprite.Type.Simple;
                iconSp.width = 34;
                iconSp.height = 24;
                iconSp.depth = iconDepth;
                iconSp.color = iconColor;
            }

            if (primaryLabel == null)
            {
                primaryLabel = CreateLabel(
                    contentTr, "Label", 0f, -20f, 56, 24, 17, "公告",
                    new Color(0.66f, 0.71f, 0.78f, 1f), 20, contentTr.gameObject.layer,
                    UIWidget.Pivot.Center, NGUIText.Alignment.Center);
            }
            primaryLabel.gameObject.SetActive(true);
            ApplyBottomBarLabelStyle(primaryLabel);
        }

        private static void ApplyBottomBarLabelStyle(UILabel dst)
        {
            dst.rawPivot = UIWidget.Pivot.Center;
            dst.alignment = NGUIText.Alignment.Center;
            dst.overflowMethod = UILabel.Overflow.ShrinkContent;
            dst.transform.localScale = Vector3.one;
            dst.fontSize = 17;
            dst.color = new Color(0.66f, 0.71f, 0.78f, 1f);
            dst.effectStyle = UILabel.Effect.Outline;
            dst.effectColor = new Color(0f, 0f, 0f, 0.72f);
            dst.effectDistance = new Vector2(1f, 1f);
            dst.width = 56;
            dst.height = 24;
            dst.depth = 20;
            dst.transform.localPosition = new Vector3(0f, -20f, 0f);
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
