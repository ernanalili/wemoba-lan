using Moba;
using MOBAProtocol;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaLanAramBenchUI
    {
        private const int MaxSlots = 10;
        private const int PerRow = 5;

        private sealed class SlotIconLoader
        {
            private readonly int _index;
            private readonly int _heroId;
            private readonly UITexture _target;

            public SlotIconLoader(int index, int heroId, UITexture target) { _index = index; _heroId = heroId; _target = target; }
            public void OnTexture(Texture tex) { if (_target != null && tex != null && ids[_index] == _heroId) _target.mainTexture = tex; }
            public void OnMaterial(Material mat) { if (_target != null && mat != null && ids[_index] == _heroId) _target.material = mat; }
        }

        private static PVPHeroSelectCtrl owner;
        private static GameObject root;
        private static UISprite trayBg, topLine, bottomLine;
        private static UILabel hint, titleLabel;
        private static readonly GameObject[] slotGos = new GameObject[MaxSlots];
        private static readonly UITexture[] slotIcons = new UITexture[MaxSlots];
        private static readonly UILabel[] labels = new UILabel[MaxSlots];
        private static readonly int[] ids = new int[MaxSlots];
        private static readonly int[] loadedIconHeroIds = new int[MaxSlots];
        private static int left, shownHero, shownSkin;
        private static bool offline;
        private static Vector3 previousPosition;
        private static UIButton dice;
        private static Transform backParent;

        private static void ClearAnchors(GameObject go)
        {
            go.transform.localScale = Vector3.one;
            go.transform.localRotation = Quaternion.identity;
            Component[] rects = go.GetComponents(typeof(UIRect));
            for (int i = 0; i < rects.Length; i++) ((UIRect)rects[i]).SetAnchor((Transform)null);
            Component[] anchors = go.GetComponents(typeof(UIAnchor));
            for (int i = 0; i < anchors.Length; i++) ((UIAnchor)anchors[i]).enabled = false;
        }

        private static UILabel CreateLabel(GameObject parent, UILabel source, int width, int height, int fontSize, int depth)
        {
            GameObject go = NGUITools.AddChild(parent);
            UILabel label = (UILabel)go.AddComponent(typeof(UILabel));
            if (source.trueTypeFont != null) label.trueTypeFont = source.trueTypeFont;
            else label.bitmapFont = source.bitmapFont;
            label.rawPivot = UIWidget.Pivot.Center;
            label.alignment = NGUIText.Alignment.Center;
            label.fontSize = fontSize;
            label.color = Color.white;
            label.effectStyle = UILabel.Effect.Outline;
            label.effectColor = new Color(0f, 0f, 0f, 0.9f);
            label.maxLineCount = 1;
            label.width = width;
            label.height = height;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.depth = depth;
            return label;
        }

        private static UISprite FindSolidWhiteSprite(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl.UI_Select != null)
            {
                Transform bg = ctrl.UI_Select.transform.Find("UI_T/Attribute/BG");
                UISprite sp = bg != null ? (UISprite)bg.GetComponent(typeof(UISprite)) : null;
                if (sp != null && sp.atlas != null) return sp;
                Component[] all = ctrl.UI_Select.GetComponentsInChildren(typeof(UISprite), true);
                for (int i = 0; i < all.Length; i++)
                {
                    UISprite cand = (UISprite)all[i];
                    if (cand != null && cand.atlas != null && cand.spriteName == "baikuai") return cand;
                }
            }
            return FindAnySprite(ctrl.dldBtn) ?? FindAnySprite(ctrl.backBtn);
        }

        private static UISprite FindAnySprite(GameObject go)
        {
            if (go == null) return null;
            UISprite sp = (UISprite)go.GetComponent(typeof(UISprite));
            if (sp != null && sp.atlas != null) return sp;
            Component[] all = go.GetComponentsInChildren(typeof(UISprite), true);
            for (int i = 0; i < all.Length; i++) if (((UISprite)all[i]).atlas != null) return (UISprite)all[i];
            return sp;
        }

        private static PVPHeroHeadCtrl FindHeadTemplate(PVPHeroSelectCtrl ctrl)
        {
            PVPHeroHeadCtrl[] teams = ctrl.myTeam;
            for (int t = 0; t < 2; t++, teams = ctrl.enemyTeam)
                for (int i = 0; teams != null && i < teams.Length; i++)
                    if (teams[i] != null && teams[i].icon != null) return teams[i];
            return null;
        }

        private static UISprite AddTintedSprite(GameObject parent, UISprite template, int width, int height, int depth, Color color)
        {
            if (template == null) return null;
            UISprite sp = (UISprite)NGUITools.AddChild(parent).AddComponent(typeof(UISprite));
            sp.atlas = template.atlas; sp.spriteName = template.spriteName; sp.type = UISprite.Type.Sliced;
            sp.rawPivot = UIWidget.Pivot.Center; sp.color = color; sp.width = width; sp.height = height; sp.depth = depth;
            return sp;
        }

        private static void Create(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl.dldPanel != null && !ctrl.dldPanel.activeSelf) ctrl.dldPanel.SetActive(true);
            if (ctrl.dldBtn != null && !ctrl.dldBtn.activeSelf) ctrl.dldBtn.SetActive(true);
            previousPosition = ctrl.heroModel.transform.localPosition;
            // The prefab parents Back under heroListObj. Keep it reachable while the grid is hidden.
            backParent = ctrl.backBtn != null ? ctrl.backBtn.transform.parent : null;
            if (ctrl.backBtn != null && ctrl.UI_Select != null)
            {
                ctrl.backBtn.transform.parent = ctrl.UI_Select.transform;
                ctrl.backBtn.BroadcastMessage("ParentHasChanged", SendMessageOptions.DontRequireReceiver);
            }
            dice = ctrl.dldBtn != null ? (UIButton)ctrl.dldBtn.GetComponent(typeof(UIButton)) : null;
            Transform rollHeroTxt = ctrl.dldPanel != null ? ctrl.dldPanel.transform.Find("rollheroTxt") : null;
            if (rollHeroTxt != null) rollHeroTxt.gameObject.SetActive(false);
            if (ctrl.dldBtn != null)
            {
                Component[] captions = ctrl.dldBtn.GetComponentsInChildren(typeof(UILabel), true);
                for (int i = 0; i < captions.Length; i++)
                    if (captions[i] != ctrl.dldBtnTxt) captions[i].gameObject.SetActive(false);
            }
            if (ctrl.dldBtnTxt != null)
            {
                ctrl.dldBtnTxt.transform.localPosition = new Vector3(18f, 0f, 0f);
                ctrl.dldBtnTxt.fontSize = 22;
            }
            if (ctrl.rollPointTxt != null) ctrl.rollPointTxt.fontSize = 18;

            UILabel fontSrc = ctrl.dldBtnTxt != null ? ctrl.dldBtnTxt : ctrl.rollPointTxt;
            int baseDepth = fontSrc != null ? fontSrc.depth + 10 : 30;
            UISprite whiteTemplate = FindSolidWhiteSprite(ctrl);
            PVPHeroHeadCtrl headTemplate = FindHeadTemplate(ctrl);

            root = NGUITools.AddChild(ctrl.UI_Select);
            root.name = "WemobaAramBench";
            root.transform.localPosition = new Vector3(0f, 204f, 0f);

            trayBg = AddTintedSprite(root, whiteTemplate, 340, 38, baseDepth, new Color(0.05f, 0.08f, 0.14f, 0.78f));
            topLine = AddTintedSprite(root, whiteTemplate, 340, 2, baseDepth + 1, new Color(0.86f, 0.72f, 0.42f, 0.60f));
            bottomLine = AddTintedSprite(root, whiteTemplate, 340, 2, baseDepth + 1, new Color(0.86f, 0.72f, 0.42f, 0.45f));

            titleLabel = CreateLabel(root, fontSrc, 76, 24, 15, baseDepth + 4);
            titleLabel.color = new Color(1f, 0.88f, 0.56f, 1f);
            titleLabel.text = "备选池";

            hint = CreateLabel(root, fontSrc, 320, 28, 16, baseDepth + 4);
            hint.color = new Color(0.82f, 0.87f, 0.95f, 0.96f);
            hint.text = "备选池 · 摇骰子后英雄将落入此处";

            for (int i = 0; i < MaxSlots; i++)
            {
                GameObject go = NGUITools.AddChild(root);
                go.name = "Bench" + i;
                slotGos[i] = go;
                ids[i] = 0;
                loadedIconHeroIds[i] = 0;

                UIWidget hit = (UIWidget)go.AddComponent(typeof(UIWidget));
                hit.rawPivot = UIWidget.Pivot.Center; hit.width = 68; hit.height = 74; hit.depth = baseDepth + 2;

                if (headTemplate != null && headTemplate.border != null)
                {
                    GameObject bGo = NGUITools.AddChild(go, headTemplate.border.gameObject);
                    ClearAnchors(bGo); bGo.transform.localPosition = new Vector3(0f, 8f, 0f);
                    UISprite ring = (UISprite)bGo.GetComponent(typeof(UISprite));
                    ring.rawPivot = UIWidget.Pivot.Center; ring.color = new Color(0.96f, 0.90f, 0.76f, 1f);
                    ring.width = 62; ring.height = 62; ring.depth = baseDepth + 2;
                    bGo.SetActive(true);
                }
                if (headTemplate != null && headTemplate.icon != null)
                {
                    GameObject iGo = NGUITools.AddChild(go, headTemplate.icon.gameObject);
                    ClearAnchors(iGo); iGo.transform.localPosition = new Vector3(0f, 8f, 0f);
                    UITexture tex = (UITexture)iGo.GetComponent(typeof(UITexture));
                    tex.rawPivot = UIWidget.Pivot.Center; tex.mainTexture = null;
                    tex.width = 46; tex.height = 46; tex.depth = baseDepth + 3;
                    iGo.SetActive(true);
                    slotIcons[i] = tex;
                }
                else slotIcons[i] = null;

                labels[i] = CreateLabel(go, fontSrc, 76, 20, 13, baseDepth + 5);
                labels[i].transform.localPosition = new Vector3(0f, -29f, 0f);
                NGUITools.AddWidgetCollider(go);
                UIEventListener.Get(go).onClick = Pick;
                go.SetActive(false);
            }
            owner = ctrl;
        }

        private static void UpdateTrayLayout(int benchCount)
        {
            if (root == null) return;
            if (benchCount <= 0)
            {
                root.transform.localPosition = new Vector3(0f, 214f, 0f);
                if (trayBg != null) { trayBg.width = 336; trayBg.height = 36; }
                if (topLine != null) { topLine.width = 336; topLine.transform.localPosition = new Vector3(0f, 18f, 0f); }
                if (bottomLine != null) { bottomLine.width = 336; bottomLine.transform.localPosition = new Vector3(0f, -18f, 0f); }
                if (titleLabel != null) titleLabel.gameObject.SetActive(false);
                if (hint != null) { hint.transform.localPosition = Vector3.zero; hint.gameObject.SetActive(true); }
                return;
            }

            int shown = benchCount > MaxSlots ? MaxSlots : benchCount;
            int rows = shown > PerRow ? 2 : 1;
            int cols = rows == 1 ? shown : PerRow;
            int slotStepX = 72, rowStepY = 76, titleStrip = 58;
            int trayW = titleStrip + cols * slotStepX + 22;
            if (trayW < 210) trayW = 210;
            int trayH = rows == 1 ? 84 : 160;

            root.transform.localPosition = new Vector3(0f, rows == 1 ? 190f : 152f, 0f);
            if (trayBg != null) { trayBg.width = trayW; trayBg.height = trayH; }
            if (topLine != null) { topLine.width = trayW; topLine.transform.localPosition = new Vector3(0f, trayH * 0.5f, 0f); }
            if (bottomLine != null) { bottomLine.width = trayW; bottomLine.transform.localPosition = new Vector3(0f, -trayH * 0.5f, 0f); }
            if (hint != null) hint.gameObject.SetActive(false);
            if (titleLabel != null)
            {
                titleLabel.gameObject.SetActive(true);
                titleLabel.text = "备选 " + shown;
                titleLabel.transform.localPosition = new Vector3(-trayW * 0.5f + 42f, 0f, 0f);
            }

            float gridCenterX = titleStrip * 0.5f - 4f;
            for (int i = 0; i < shown; i++)
            {
                int row = i / PerRow;
                int rowCount = row == 0 ? (shown > PerRow ? PerRow : shown) : (shown - PerRow);
                float x = gridCenterX + ((i % PerRow) - (rowCount - 1) * 0.5f) * slotStepX;
                float y = rows == 1 ? 0f : (row == 0 ? rowStepY * 0.5f : -rowStepY * 0.5f);
                if (slotGos[i] != null) slotGos[i].transform.localPosition = new Vector3(x, y, 0f);
            }
        }

        internal static void Hide(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null || owner != ctrl) return;
            if (ctrl.backBtn != null && backParent != null)
            {
                ctrl.backBtn.transform.parent = backParent;
                ctrl.backBtn.transform.localPosition = new Vector3(279f, -285f, 0f);
                ctrl.backBtn.BroadcastMessage("ParentHasChanged", SendMessageOptions.DontRequireReceiver);
            }
            backParent = null;
            if (dice != null) dice.enabled = true;
            dice = null;
            if (ctrl.heroListObj != null) ctrl.heroListObj.SetActive(true);
            if (ctrl.dldPanel != null) ctrl.dldPanel.SetActive(false);
            if (ctrl.skinList != null) ctrl.skinList.gameObject.SetActive(false);
            if (ctrl.heroModel != null) { ctrl.heroModel.RemoveHero(); ctrl.heroModel.transform.localPosition = previousPosition; }
            if (root != null) { root.SetActive(false); Object.Destroy(root); }
            root = null;
            trayBg = topLine = bottomLine = null;
            titleLabel = hint = null;
            owner = null;
            shownHero = 0;
            for (int i = 0; i < MaxSlots; i++)
            {
                slotGos[i] = null; slotIcons[i] = null; labels[i] = null;
                ids[i] = 0; loadedIconHeroIds[i] = 0;
            }
        }

        internal static void KeepLayout(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null || ctrl != owner) return;
            if (ctrl.heroListObj != null && ctrl.heroListObj.activeSelf) ctrl.heroListObj.SetActive(false);
            if (ctrl.dldPanel != null && !ctrl.dldPanel.activeSelf) ctrl.dldPanel.SetActive(true);
            if (ctrl.dldBtn != null && !ctrl.dldBtn.activeSelf) ctrl.dldBtn.SetActive(true);
            if (ctrl.skinList != null && !ctrl.skinList.gameObject.activeSelf) ctrl.skinList.gameObject.SetActive(true);
        }

        internal static void Show(PVPHeroSelectCtrl ctrl, bool local, int hero, int skin,
            int remaining, int granted, RoomSnapshotData.BenchHero[] bench)
        {
            if (ctrl == null) return;
            if (owner != ctrl) { if (owner != null) Hide(owner); Create(ctrl); }
            offline = local;
            left = remaining;
            KeepLayout(ctrl);
            if (dice != null) dice.enabled = left > 0;
            if (ctrl.dldMoneyIcon != null) ctrl.dldMoneyIcon.spriteName = "shaizi";
            if (ctrl.dldBtnTxt != null)
            {
                ctrl.dldBtnTxt.text = left > 0 ? "骰子 x" + left : "已用完";
                ctrl.dldBtnTxt.color = left > 0 ? Color.white : Color.gray;
            }
            if (ctrl.rollPointTxt != null)
                ctrl.rollPointTxt.text = "骰子 " + left + "/" + granted + "  ·  点击备选头像免费交换";

            int benchCount = bench != null ? bench.Length : 0;
            UpdateTrayLayout(benchCount);
            for (int i = 0; i < MaxSlots; i++)
            {
                int hid = i < benchCount ? bench[i].HeroId : 0;
                ids[i] = hid;
                if (slotGos[i] != null) slotGos[i].SetActive(hid > 0);
                if (hid <= 0) { loadedIconHeroIds[i] = 0; continue; }
                if (labels[i] != null) labels[i].text = WemobaLanDetRandom.ResolveHeroName(hid);
                if (slotIcons[i] != null && loadedIconHeroIds[i] != hid)
                {
                    loadedIconHeroIds[i] = hid;
                    SlotIconLoader loader = new SlotIconLoader(i, hid, slotIcons[i]);
                    HeroResMgr.LoadHeroHead(hid,
                        new EntryTexture.TextureLoadFinish(loader.OnTexture),
                        new EntryMaterial.MaterialLoadFinish(loader.OnMaterial));
                }
            }

            if (shownHero == hero && shownSkin == skin && ctrl.heroModel.heroId == hero) return;
            HeroDataCS data = new HeroDataCS();
            data.wID = (ushort)hero;
            data.dwUsingSkin = (uint)skin;
            MBHeroData hd = MBHeroData.CreateHeroDataBySeverData(data);
            ctrl.heroModel.gameObject.SetActive(true);
            ctrl.heroModel.transform.localPosition = new Vector3(0f, -14f, 0f);
            if (shownHero != hero || ctrl.heroModel.heroId != hero) ctrl.HeroSelected(hd);
            else
            {
                ctrl.heroModel.UpdateHero(hd);
                ctrl.skinList.ShowSkinList(hd, ctrl.heroModel, skin, ShowSkinFrom.PvpSelect);
            }
            if (skin > 0) ctrl.heroModel.heroSkin = (uint)skin;
            shownHero = hero;
            shownSkin = skin;
            KeepLayout(ctrl);
        }

        internal static void Roll(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null || ctrl != owner) return;
            if (left <= 0) { WemobaLanNativeRoomUI.ShowToast("本局骰子已用完"); return; }
            if (offline) WemobaOfflineCustomRoom.ChangeAramHero(0);
            else WemobaLanSession.RequestAramAction(0);
        }

        private static void Pick(GameObject go)
        {
            for (int i = 0; owner != null && i < MaxSlots; i++)
            {
                if (ids[i] <= 0 || slotGos[i] != go) continue;
                if (offline) WemobaOfflineCustomRoom.ChangeAramHero(ids[i]);
                else WemobaLanSession.RequestAramAction(ids[i]);
                return;
            }
        }
    }
}
