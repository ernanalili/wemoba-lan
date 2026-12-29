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
            label.fontSize = 17;
            label.width = width;
            label.height = 32;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.depth = source.depth + 12;
            return label;
        }

        private static void Create(PVPHeroSelectCtrl ctrl)
        {
            owner = ctrl;
            previousPosition = ctrl.heroModel.transform.localPosition;
            // The prefab parents Back under heroListObj. Keep it reachable while the grid is hidden.
            backParent = ctrl.backBtn.transform.parent;
            ctrl.backBtn.transform.parent = ctrl.UI_Select.transform;
            ctrl.backBtn.BroadcastMessage("ParentHasChanged", SendMessageOptions.DontRequireReceiver);
            dice = (UIButton)ctrl.dldBtn.GetComponent(typeof(UIButton));
            ctrl.dldPanel.transform.Find("rollheroTxt").gameObject.SetActive(false);
            Component[] captions = ctrl.dldBtn.GetComponentsInChildren(typeof(UILabel), true);
            for (int i = 0; i < captions.Length; i++)
                if (captions[i] != ctrl.dldBtnTxt) captions[i].gameObject.SetActive(false);
            ctrl.dldBtnTxt.transform.localPosition = new Vector3(18f, 0f, 0f);
            ctrl.dldBtnTxt.fontSize = 22;
            ctrl.rollPointTxt.fontSize = 18;
            root = NGUITools.AddChild(ctrl.UI_Select);
            root.name = "WemobaAramBench";
            root.transform.localPosition = new Vector3(0f, 264f, 0f);
            hint = Label(root, ctrl.dldBtnTxt, 520);
            hint.text = "备选池暂无英雄，摇骰子后落入此处";
            UISprite template = (UISprite)ctrl.dldBtn.GetComponentInChildren(typeof(UISprite));
            for (int i = 0; i < labels.Length; i++)
            {
                GameObject go = NGUITools.AddChild(root);
                go.name = "Bench" + i;
                int col = i % 6;
                go.transform.localPosition = new Vector3((col - 2.5f) * 104f + (col < 3 ? -40f : 40f), -(i / 6) * 40f, 0f);
                UISprite bg = (UISprite)go.AddComponent(typeof(UISprite));
                bg.atlas = template.atlas;
                bg.spriteName = template.spriteName;
                bg.type = template.type;
                bg.width = 100;
                bg.height = 38;
                bg.depth = ctrl.dldBtnTxt.depth + 11;
                labels[i] = Label(go, ctrl.dldBtnTxt, 96);
                NGUITools.AddWidgetCollider(go);
                UIEventListener.Get(go).onClick = Pick;
            }
        }

        internal static void Hide(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null || owner != ctrl) return;
            ctrl.backBtn.transform.parent = backParent;
            ctrl.backBtn.transform.localPosition = new Vector3(279f, -285f, 0f);
            ctrl.backBtn.BroadcastMessage("ParentHasChanged", SendMessageOptions.DontRequireReceiver);
            backParent = null;
            dice.enabled = true;
            dice = null;
            ctrl.heroListObj.SetActive(true);
            ctrl.dldPanel.SetActive(false);
            ctrl.skinList.gameObject.SetActive(false);
            ctrl.heroModel.RemoveHero();
            ctrl.heroModel.transform.localPosition = previousPosition;
            root.SetActive(false);
            Object.Destroy(root);
            root = null;
            owner = null;
            shownHero = 0;
            for (int i = 0; i < labels.Length; i++) labels[i] = null;
            hint = null;
        }

        internal static void KeepLayout(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null || ctrl != owner) return;
            if (ctrl.heroListObj.activeSelf) ctrl.heroListObj.SetActive(false);
            if (!ctrl.dldPanel.activeSelf) ctrl.dldPanel.SetActive(true);
            if (!ctrl.dldBtn.activeSelf) ctrl.dldBtn.SetActive(true);
            if (!ctrl.skinList.gameObject.activeSelf) ctrl.skinList.gameObject.SetActive(true);
        }

        internal static void Show(PVPHeroSelectCtrl ctrl, bool local, int hero, int skin,
            int remaining, int granted, RoomSnapshotData.BenchHero[] bench)
        {
            if (owner != ctrl)
            {
                if (owner != null) Hide(owner);
                Create(ctrl);
            }
            offline = local;
            left = remaining;
            KeepLayout(ctrl);
            // Leave the collider and UIEventListener active for the exhausted-dice explanation.
            dice.enabled = left > 0;
            ctrl.dldMoneyIcon.spriteName = "shaizi";
            ctrl.dldBtnTxt.text = left > 0 ? "骰子 x" + left : "已用完";
            ctrl.dldBtnTxt.color = left > 0 ? Color.white : Color.gray;
            ctrl.rollPointTxt.text = "骰子 " + left + "/" + granted + "  ·  点击本队备选英雄免费交换";
            hint.gameObject.SetActive(bench.Length == 0);
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = i < bench.Length ? bench[i].HeroId : 0;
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
