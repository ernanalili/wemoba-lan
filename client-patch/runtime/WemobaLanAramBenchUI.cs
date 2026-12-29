using Moba;
using MOBAProtocol;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaLanAramBenchUI
    {
        private static PVPHeroSelectCtrl owner;
        private static GameObject root;
        private static UILabel hint;
        private static readonly UILabel[] labels = new UILabel[12];
        private static readonly int[] ids = new int[12];
        private static int left, shownHero, shownSkin;
        private static bool offline;
        private static Vector3 previousPosition;
        private static UIButton dice;
        private static Transform backParent;

        private static UILabel Label(GameObject parent, UILabel source, int width)
        {
            GameObject go = NGUITools.AddChild(parent);
            UILabel label = (UILabel)go.AddComponent(typeof(UILabel));
            if (source.trueTypeFont != null) label.trueTypeFont = source.trueTypeFont;
            else label.bitmapFont = source.bitmapFont;
            label.fontSize = 18;
            label.color = Color.white;
            label.effectStyle = UILabel.Effect.Outline;
            label.effectColor = new Color(0f, 0f, 0f, 0.85f);
            label.width = width;
            label.height = 32;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.depth = source.depth + 12;
            return label;
        }

        private static UISprite FindTemplateSprite(GameObject go)
        {
            if (go == null) return null;
            UISprite sp = (UISprite)go.GetComponent(typeof(UISprite));
            if (sp != null && sp.atlas != null) return sp;
            Component[] all = go.GetComponentsInChildren(typeof(UISprite), true);
            for (int i = 0; i < all.Length; i++)
            {
                UISprite cand = (UISprite)all[i];
                if (cand != null && cand.atlas != null) return cand;
            }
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
            root = NGUITools.AddChild(ctrl.UI_Select);
            root.name = "WemobaAramBench";
            root.transform.localPosition = new Vector3(0f, 218f, 0f);
            UILabel fontSrc = ctrl.dldBtnTxt != null ? ctrl.dldBtnTxt : ctrl.rollPointTxt;
            hint = Label(root, fontSrc, 520);
            hint.text = "备选池暂无英雄，摇骰子后落入此处";
            UISprite template = FindTemplateSprite(ctrl.dldBtn);
            if (template == null) template = FindTemplateSprite(ctrl.backBtn);
            for (int i = 0; i < labels.Length; i++)
            {
                GameObject go = NGUITools.AddChild(root);
                go.name = "Bench" + i;
                int col = i % 6;
                go.transform.localPosition = new Vector3((col - 2.5f) * 108f + (col < 3 ? -32f : 32f), -(i / 6) * 44f, 0f);
                if (template != null)
                {
                    UISprite bg = (UISprite)go.AddComponent(typeof(UISprite));
                    bg.atlas = template.atlas;
                    bg.spriteName = template.spriteName;
                    bg.type = template.type;
                    bg.color = new Color(0.22f, 0.32f, 0.48f, 0.94f);
                    bg.width = 102;
                    bg.height = 38;
                    bg.depth = fontSrc.depth + 11;
                }
                labels[i] = Label(go, fontSrc, 96);
                NGUITools.AddWidgetCollider(go);
                UIEventListener.Get(go).onClick = Pick;
            }
            owner = ctrl;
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
            if (ctrl.heroModel != null)
            {
                ctrl.heroModel.RemoveHero();
                ctrl.heroModel.transform.localPosition = previousPosition;
            }
            if (root != null)
            {
                root.SetActive(false);
                Object.Destroy(root);
            }
            root = null;
            owner = null;
            shownHero = 0;
            for (int i = 0; i < labels.Length; i++) labels[i] = null;
            hint = null;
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
            if (owner != ctrl)
            {
                if (owner != null) Hide(owner);
                Create(ctrl);
            }
            offline = local;
            left = remaining;
            KeepLayout(ctrl);
            // Leave the collider and UIEventListener active for the exhausted-dice explanation.
            if (dice != null) dice.enabled = left > 0;
            if (ctrl.dldMoneyIcon != null) ctrl.dldMoneyIcon.spriteName = "shaizi";
            if (ctrl.dldBtnTxt != null)
            {
                ctrl.dldBtnTxt.text = left > 0 ? "骰子 x" + left : "已用完";
                ctrl.dldBtnTxt.color = left > 0 ? Color.white : Color.gray;
            }
            if (ctrl.rollPointTxt != null)
                ctrl.rollPointTxt.text = "骰子 " + left + "/" + granted + "  ·  点击本队备选英雄免费交换";
            int benchCount = bench != null ? bench.Length : 0;
            if (hint != null) hint.gameObject.SetActive(benchCount == 0);
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = i < benchCount ? bench[i].HeroId : 0;
                if (labels[i] == null) continue;
                labels[i].transform.parent.gameObject.SetActive(ids[i] > 0);
                if (ids[i] > 0) labels[i].text = WemobaLanDetRandom.ResolveHeroName(ids[i]);
            }
            if (shownHero == hero && shownSkin == skin && ctrl.heroModel.heroId == hero) return;
            HeroDataCS data = new HeroDataCS();
            data.wID = (ushort)hero;
            data.dwUsingSkin = (uint)skin;
            MBHeroData hd = MBHeroData.CreateHeroDataBySeverData(data);
            ctrl.heroModel.gameObject.SetActive(true);
            ctrl.heroModel.transform.localPosition = Vector3.zero;
            if (shownHero != hero || ctrl.heroModel.heroId != hero)
            {
                // Native selection binds model, skills, stones, attributes and the skin list.
                ctrl.HeroSelected(hd);
            }
            else
            {
                // A skin acknowledgment must not re-roll the native single-player preview teams.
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
            if (left <= 0)
            {
                WemobaLanNativeRoomUI.ShowToast("本局骰子已用完");
                return;
            }
            if (offline) WemobaOfflineCustomRoom.ChangeAramHero(0);
            else WemobaLanSession.RequestAramAction(0);
        }

        private static void Pick(GameObject go)
        {
            for (int i = 0; owner != null && i < ids.Length; i++)
            {
                if (ids[i] <= 0 || labels[i].transform.parent.gameObject != go) continue;
                if (offline) WemobaOfflineCustomRoom.ChangeAramHero(ids[i]);
                else WemobaLanSession.RequestAramAction(ids[i]);
                return;
            }
        }
    }
}
