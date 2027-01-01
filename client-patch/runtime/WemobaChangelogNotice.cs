using System;
using UnityEngine;

namespace WemobaLan
{
    public static class WemobaChangelogNotice
    {
        private const string EntryBtnName = "__WemobaChangelogBtn__";
        private const string PanelRootName = "__WemobaChangelogPanel__";

        private const string NoticeTitle = "更新公告";
        private const string NoticeBody =
            "v27-hf13（2027-01-01）\n" +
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
        private static GameObject _entryBtn;
        private static GameObject _panelRoot;
        private static bool _isOpen;
        private static Texture2D _whiteTex;
        private static Font _ttfFont;
        private static UIFont _uiFont;

        public static bool IsOpen { get { return _isOpen && _panelRoot != null && _panelRoot.activeSelf; } }

        public static void AttachToMainEntry(MainEntryCtrl ctrl)
        {
            if (ctrl == null || ctrl.gameObject == null) return;
            EnsureWhiteTex();
            HarvestFont(ctrl.gameObject);

            // Attach directly to MainEntryCtrl root (screen center) so popup never sinks under the bottom bar.
            Transform parentTr = ctrl.transform;

            if (_boundCtrl == ctrl && _entryBtn != null && _panelRoot != null)
            {
                return;
            }
            _boundCtrl = ctrl;
            _isOpen = false;

            Transform oldBtn = parentTr.Find(EntryBtnName);
            if (oldBtn != null)
            {
                oldBtn.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(oldBtn.gameObject);
            }
            Transform oldPanel = parentTr.Find(PanelRootName);
            if (oldPanel != null)
            {
                oldPanel.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(oldPanel.gameObject);
            }

            Transform legacyAnchor = ctrl.transform.Find("DiBianLanAnchor");
            if (legacyAnchor != null)
            {
                Transform lb = legacyAnchor.Find(EntryBtnName);
                if (lb != null) { lb.gameObject.SetActive(false); UnityEngine.Object.Destroy(lb.gameObject); }
                Transform lp = legacyAnchor.Find(PanelRootName);
                if (lp != null) { lp.gameObject.SetActive(false); UnityEngine.Object.Destroy(lp.gameObject); }
            }

            int layer = parentTr.gameObject.layer;
            // Wrap button in its own UIPanel so it sits cleanly above lobby background at top-right empty slot.
            _entryBtn = BuildButton(
                parentTr,
                EntryBtnName,
                new Vector3(410f, 276f, 0f),
                86,
                34,
                new Color(0.10f, 0.16f, 0.26f, 0.92f),
                new Color(0.75f, 0.85f, 0.98f, 0.65f),
                "公告",
                17,
                new Color(1f, 0.94f, 0.76f, 1f),
                2,
                layer,
                new UIEventListener.VoidDelegate(OnEntryClicked));
            UIPanel btnPanel = (UIPanel)_entryBtn.AddComponent(typeof(UIPanel));
            btnPanel.depth = 115;

            _panelRoot = BuildPanel(parentTr, layer);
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

        private static void OnEntryClicked(GameObject go)
        {
            if (_panelRoot == null) return;
            bool nextOpen = !_isOpen;
            if (nextOpen)
            {
                WemobaHomeThemeDrawer.CloseDrawerIfOpen();
            }
            _isOpen = nextOpen;
            _panelRoot.SetActive(_isOpen);
        }

        private static void OnCloseClicked(GameObject go)
        {
            CloseIfOpen();
        }

        private static GameObject BuildPanel(Transform parent, int layer)
        {
            GameObject root = new GameObject(PanelRootName);
            root.layer = layer;
            root.transform.parent = parent;
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.identity;
            root.transform.localScale = Vector3.one;

            UIPanel rootPanel = (UIPanel)root.AddComponent(typeof(UIPanel));
            rootPanel.depth = 120;

            // Dim backdrop (click to close)
            GameObject maskGo = CreateRect(root.transform, "Mask", 0f, 0f, 2400, 1400,
                new Color(0f, 0f, 0f, 0.56f), 1, layer);
            BoxCollider maskCol = (BoxCollider)maskGo.AddComponent(typeof(BoxCollider));
            maskCol.size = new Vector3(2400f, 1400f, 1f);
            UIEventListener.Get(maskGo).onClick = new UIEventListener.VoidDelegate(OnCloseClicked);

            // Card border + background (680x440, safely clear of top & bottom bars at activeHeight=640)
            CreateRect(root.transform, "Border", 0f, 0f, 684, 444,
                new Color(0.55f, 0.72f, 0.94f, 0.68f), 2, layer);
            GameObject cardBg = CreateRect(root.transform, "Bg", 0f, 0f, 680, 440,
                new Color(0.07f, 0.11f, 0.18f, 0.97f), 3, layer);
            BoxCollider cardCol = (BoxCollider)cardBg.AddComponent(typeof(BoxCollider));
            cardCol.size = new Vector3(680f, 440f, 1f);

            // Header divider & title
            CreateRect(root.transform, "HeaderLine", 0f, 158f, 640, 2,
                new Color(0.55f, 0.72f, 0.94f, 0.35f), 4, layer);
            CreateLabel(root.transform, "Title", -300f, 188f, 320, 34, 24, NoticeTitle,
                new Color(1f, 0.93f, 0.74f, 1f), 5, layer, UIWidget.Pivot.Left, NGUIText.Alignment.Left);

            BuildButton(
                root.transform,
                "CloseBtn",
                new Vector3(276f, 188f, 0f),
                74,
                34,
                new Color(0.42f, 0.16f, 0.18f, 0.94f),
                new Color(0.95f, 0.65f, 0.65f, 0.58f),
                "关闭",
                17,
                Color.white,
                6,
                layer,
                new UIEventListener.VoidDelegate(OnCloseClicked));

            // Scrollable text viewport centered below header
            GameObject scrollGo = new GameObject("Scroll");
            scrollGo.layer = layer;
            scrollGo.transform.parent = root.transform;
            scrollGo.transform.localPosition = new Vector3(0f, -26f, 0f);
            scrollGo.transform.localRotation = Quaternion.identity;
            scrollGo.transform.localScale = Vector3.one;

            UIPanel clipPanel = (UIPanel)scrollGo.AddComponent(typeof(UIPanel));
            clipPanel.depth = 122;
            clipPanel.clipping = UIDrawCall.Clipping.SoftClip;
            clipPanel.baseClipRegion = new Vector4(0f, 0f, 628f, 344f);
            clipPanel.clipSoftness = new Vector2(2f, 8f);
            clipPanel.clipOffset = Vector2.zero;

            UIScrollView scrollView = (UIScrollView)scrollGo.AddComponent(typeof(UIScrollView));
            scrollView.movement = UIScrollView.Movement.Vertical;
            scrollView.dragEffect = UIScrollView.DragEffect.MomentumAndSpring;
            scrollView.disableDragIfFits = false;
            scrollView.contentPivot = UIWidget.Pivot.TopLeft;

            UILabel bodyLabel = CreateLabel(
                scrollGo.transform,
                "Body",
                -296f,
                160f,
                592,
                920,
                17,
                NoticeBody,
                new Color(0.91f, 0.95f, 1f, 1f),
                8,
                layer,
                UIWidget.Pivot.TopLeft,
                NGUIText.Alignment.Left);
            bodyLabel.overflowMethod = UILabel.Overflow.ResizeHeight;
            bodyLabel.spacingY = 6;

            int dragH = 1040;
            GameObject dragGo = new GameObject("DragSurface");
            dragGo.layer = layer;
            dragGo.transform.parent = scrollGo.transform;
            dragGo.transform.localPosition = new Vector3(0f, 160f - dragH * 0.5f, 0f);
            dragGo.transform.localRotation = Quaternion.identity;
            dragGo.transform.localScale = Vector3.one;
            BoxCollider dragCol = (BoxCollider)dragGo.AddComponent(typeof(BoxCollider));
            dragCol.size = new Vector3(628f, (float)dragH, 1f);
            UIDragScrollView dragComp = (UIDragScrollView)dragGo.AddComponent(typeof(UIDragScrollView));
            dragComp.scrollView = scrollView;

            return root;
        }

        private static GameObject BuildButton(
            Transform parent, string name, Vector3 pos, int width, int height,
            Color bgColor, Color borderColor, string text, int fontSize, Color textColor,
            int depth, int layer, UIEventListener.VoidDelegate onClick)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent;
            go.transform.localPosition = pos;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            CreateRect(go.transform, "Border", 0f, 0f, width + 2, height + 2, borderColor, depth, layer);
            CreateRect(go.transform, "Bg", 0f, 0f, width, height, bgColor, depth + 1, layer);
            CreateLabel(go.transform, "Label", 0f, 0f, width - 8, height - 4, fontSize, text,
                textColor, depth + 2, layer, UIWidget.Pivot.Center, NGUIText.Alignment.Center);

            BoxCollider col = (BoxCollider)go.AddComponent(typeof(BoxCollider));
            col.size = new Vector3((float)width, (float)height, 1f);
            UIEventListener.Get(go).onClick = onClick;
            return go;
        }

        private static GameObject CreateRect(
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
            tex.color = color;
            tex.SetDimensions(w, h);
            tex.depth = depth;
            return go;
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
            lb.fontSize = fontSize;
            lb.color = color;
            lb.pivot = pivot;
            lb.alignment = alignment;
            lb.effectStyle = UILabel.Effect.Outline;
            lb.effectColor = new Color(0f, 0f, 0f, 0.72f);
            lb.SetDimensions(w, h);
            lb.depth = depth;
            lb.text = text ?? string.Empty;
            return lb;
        }

        private static void EnsureWhiteTex()
        {
            if (_whiteTex != null) return;
            _whiteTex = new Texture2D(2, 2, TextureFormat.ARGB32, false);
            _whiteTex.name = "WemobaChangelogWhite";
            _whiteTex.SetPixels(new Color[] { Color.white, Color.white, Color.white, Color.white });
            _whiteTex.Apply();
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
                if (_uiFont == null && lb.bitmapFont != null)
                {
                    _uiFont = lb.bitmapFont;
                }
            }
        }
    }
}
