using System;
using MAMI;
using Moba;
using MOBAProtocol;
using UnityEngine;

namespace WemobaLan
{
    // Native avatar picker enhancer:
    // 1) Adds native "更换头像" button + avatar click trigger inside MyInfoCtrl.
    // 2) Populates RoleChangeHeadPanel, fixes degenerate negative-Y BoxColliders on RoleHead items,
    //    separates baseavatar & heroavatar vertically (zero overlap), and wires UIScrollView drag.
    // 3) Syncs local avatar changes into OtherPlayersInfoMgr and clears stale Hero ETC1 material
    //    on PlayerHeadCtrl when switching back to a Basic avatar.
    internal static class WemobaAvatarPickerHelper
    {
        private static int lastPopulatedHeadPanelId;
        private static int lastFixedHeadPanelId;
        private static int lastFixedCommonCount = -1;
        private static int lastFixedHeroCount = -1;
        private static float expectedHeroSectionY;
        private static int lastObservedLogoId = -1;
        private static int lastObservedLogoType = -1;

        internal static void Tick()
        {
            EnsureNativeChangeAvatarButton();
            EnsureRoleHeadChangePanelPopulated();
            CheckOwnAvatarVisualSync();
        }

        private static void OpenNativeAvatarPicker(GameObject go)
        {
            try
            {
                if (UIManager.Instance != null)
                    UIManager.Instance.EnableInterface("RoleChangeHeadPanel");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaAvatar] OpenNativeAvatarPicker failed: " + ex.Message);
            }
        }

        private static void EnsureNativeChangeAvatarButton()
        {
            try
            {
                MyInfoCtrl info = UnityEngine.Object.FindObjectOfType(typeof(MyInfoCtrl)) as MyInfoCtrl;
                if (info == null || !info.gameObject.activeInHierarchy || info.borderBtn == null || info.NameBtn == null)
                    return;

                bool isSelf = info.borderBtn.activeSelf && info.NameBtn.activeSelf;
                Transform parent = info.borderBtn.transform.parent;
                if (parent == null) return;

                Transform existing = parent.Find("WemobaChangeAvatarBtn");
                GameObject avatarBtn = (existing != null) ? existing.gameObject : null;

                if (avatarBtn == null && isSelf)
                {
                    Vector3 borderPos = info.borderBtn.transform.localPosition;
                    Vector3 namePos = info.NameBtn.transform.localPosition;
                    float gap = Mathf.Abs(borderPos.y - namePos.y);
                    if (gap < 36f) gap = 58f;
                    float midY = (borderPos.y + namePos.y) * 0.5f;

                    avatarBtn = UnityEngine.Object.Instantiate(info.borderBtn) as GameObject;
                    if (avatarBtn != null)
                    {
                        avatarBtn.name = "WemobaChangeAvatarBtn";
                        avatarBtn.transform.parent = parent;
                        avatarBtn.transform.localScale = info.borderBtn.transform.localScale;
                        avatarBtn.transform.localRotation = info.borderBtn.transform.localRotation;

                        avatarBtn.transform.localPosition = new Vector3(borderPos.x, midY + gap, borderPos.z);
                        info.borderBtn.transform.localPosition = new Vector3(borderPos.x, midY, borderPos.z);
                        info.NameBtn.transform.localPosition = new Vector3(namePos.x, midY - gap, namePos.z);

                        UILabel lbl = avatarBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                        if (lbl != null) lbl.text = "更换头像";
                        UIEventListener.Get(avatarBtn).onClick = OpenNativeAvatarPicker;
                    }
                }
                else if (avatarBtn != null)
                {
                    if (avatarBtn.activeSelf != isSelf) avatarBtn.SetActive(isSelf);
                    if (isSelf) UIEventListener.Get(avatarBtn).onClick = OpenNativeAvatarPicker;
                }

                if (isSelf && info.roleHeadCtrl != null && info.roleHeadCtrl.gameObject != null)
                {
                    GameObject headGo = info.roleHeadCtrl.gameObject;
                    if (headGo.GetComponent(typeof(Collider)) == null)
                    {
                        BoxCollider col = headGo.AddComponent(typeof(BoxCollider)) as BoxCollider;
                        if (col != null) col.size = new Vector3(110f, 110f, 2f);
                    }
                    UIEventListener.Get(headGo).onClick = OpenNativeAvatarPicker;
                }
            }
            catch { }
        }

        private static int CountActiveChildren(UIGrid grid)
        {
            if (grid == null) return 0;
            Transform t = grid.transform;
            int count = 0;
            for (int i = 0; i < t.childCount; i++)
            {
                if (t.GetChild(i).gameObject.activeSelf) count++;
            }
            return count;
        }

        private static void DisableSectionAutoLayout(UIGrid grid)
        {
            if (grid == null) return;
            UpdateContent uc = grid.GetComponent(typeof(UpdateContent)) as UpdateContent;
            if (uc != null)
            {
                uc.mAlwaysBuild = false;
                uc.buildByFixUpdate = false;
                uc.enabled = false;
            }
            Transform sec = grid.transform.parent;
            if (sec == null) return;
            UIAnchor anchor = sec.GetComponent(typeof(UIAnchor)) as UIAnchor;
            if (anchor != null)
            {
                anchor.runOnlyOnce = true;
                anchor.enabled = false;
            }
            Transform bg = sec.Find("bg");
            if (bg != null)
            {
                Transform line = bg.Find("line");
                if (line != null)
                {
                    UIWidget lineWidget = line.GetComponent(typeof(UIWidget)) as UIWidget;
                    if (lineWidget != null)
                    {
                        lineWidget.SetAnchor((Transform)null);
                        lineWidget.width = 658;
                        lineWidget.height = 4;
                    }
                }
            }
        }

        private static void FixRoleHeadItems(UIGrid grid, UIScrollView sv, Vector3 originLocalPos)
        {
            if (grid == null) return;
            grid.transform.localPosition = originLocalPos;
            grid.arrangement = UIGrid.Arrangement.Horizontal;
            grid.pivot = UIWidget.Pivot.Top;
            grid.maxPerLine = 5;
            grid.cellWidth = 125f;
            grid.cellHeight = 125f;
            grid.animateSmoothly = false;
            grid.hideInactive = true;
            Transform t = grid.transform;
            int activeCount = 0;
            for (int i = 0; i < t.childCount; i++)
            {
                GameObject child = t.GetChild(i).gameObject;
                if (!child.activeSelf) continue;
                activeCount++;
                child.transform.localScale = Vector3.one;
                BoxCollider col = child.GetComponent(typeof(BoxCollider)) as BoxCollider;
                if (col == null) col = child.AddComponent(typeof(BoxCollider)) as BoxCollider;
                if (col != null)
                {
                    // RoleHead.prefab ships with m_Size.y = -99.8 (negative!), breaking Android raycasts.
                    col.size = new Vector3(100f, 100f, 4f);
                    col.center = new Vector3(0f, -50f, 0f);
                    col.enabled = true;
                }
                RoleHeadCtrl headCtrl = child.GetComponent(typeof(RoleHeadCtrl)) as RoleHeadCtrl;
                if (headCtrl != null && headCtrl.HeadTexture != null && headCtrl.HeadTexture.depth < 12)
                {
                    headCtrl.HeadTexture.depth = 12;
                }
                if (sv != null)
                {
                    UIDragScrollView drag = child.GetComponent(typeof(UIDragScrollView)) as UIDragScrollView;
                    if (drag == null) drag = child.AddComponent(typeof(UIDragScrollView)) as UIDragScrollView;
                    if (drag != null) drag.scrollView = sv;
                }
            }
            grid.Reposition();
            UIWidget gridWidget = grid.GetComponent(typeof(UIWidget)) as UIWidget;
            if (gridWidget != null)
            {
                int rows = activeCount > 0 ? ((activeCount + 4) / 5) : 1;
                gridWidget.SetDimensions(600, Math.Max(100, rows * 125 - 25));
            }
        }

        private static void UpdateSectionLineAndCollider(Transform sec, float lineY, float minHeight)
        {
            if (sec == null) return;
            Transform bg = sec.Find("bg");
            if (bg != null)
            {
                Transform line = bg.Find("line");
                if (line != null) line.localPosition = new Vector3(0f, lineY, 0f);
            }
            BoxCollider col = sec.GetComponent(typeof(BoxCollider)) as BoxCollider;
            if (col != null)
            {
                float h = Mathf.Max(minHeight, 120f - lineY);
                col.size = new Vector3(658f, h, 1f);
                col.center = new Vector3(0f, 120f - h * 0.5f, 0f);
            }
        }

        private static void FixRoleHeadChangePanelLayout(RoleHeadChangePanelCtrl panel, bool resetScroll)
        {
            if (panel == null) return;
            // Disable UpdateContent (mAlwaysBuild=true with stale cached widgets), UIAnchor on sections,
            // and topAnchor/bottomAnchor on bg/line so NGUI never snaps heroavatar back onto baseavatar.
            DisableSectionAutoLayout(panel.RoleCommonHeadContainer);
            DisableSectionAutoLayout(panel.RoleHeroHeadContainer);
            DisableSectionAutoLayout(panel.RoleSpeciHeadContainer);

            UIScrollView sv = panel.GetComponentInChildren(typeof(UIScrollView)) as UIScrollView;
            Transform baseSec = panel.RoleCommonHeadContainer != null ? panel.RoleCommonHeadContainer.transform.parent : null;
            Transform heroSec = panel.RoleHeroHeadContainer != null ? panel.RoleHeroHeadContainer.transform.parent : null;
            if (baseSec != null) baseSec.localPosition = Vector3.zero;

            FixRoleHeadItems(panel.RoleCommonHeadContainer, sv, new Vector3(0f, 12f, 0f));
            FixRoleHeadItems(panel.RoleHeroHeadContainer, sv, new Vector3(0f, -13f, 0f));

            int commonCount = CountActiveChildren(panel.RoleCommonHeadContainer);
            int commonRows = commonCount > 0 ? ((commonCount + 4) / 5) : 1;
            float lineY = 12f - (commonRows - 1) * 125f - 126f;
            UpdateSectionLineAndCollider(baseSec, lineY, 200f);

            int heroCount = CountActiveChildren(panel.RoleHeroHeadContainer);
            expectedHeroSectionY = lineY - 128f;
            if (heroSec != null)
            {
                heroSec.gameObject.SetActive(heroCount > 0);
                if (heroCount > 0)
                {
                    heroSec.localPosition = new Vector3(0f, expectedHeroSectionY, 0f);
                    int heroRows = (heroCount + 4) / 5;
                    UpdateSectionLineAndCollider(heroSec, -13f - (heroRows - 1) * 125f - 126f, 265f);
                }
            }

            if (panel.RoleSpeciHeadContainer != null && panel.RoleSpeciHeadContainer.transform.parent != null &&
                CountActiveChildren(panel.RoleSpeciHeadContainer) == 0)
                panel.RoleSpeciHeadContainer.transform.parent.gameObject.SetActive(false);

            if (sv != null)
            {
                sv.UpdateScrollbars(true);
                if (resetScroll) sv.ResetPosition();
            }
        }

        private static void EnsureRoleHeadChangePanelPopulated()
        {
            try
            {
                RoleHeadChangePanelCtrl panel = UnityEngine.Object.FindObjectOfType(typeof(RoleHeadChangePanelCtrl)) as RoleHeadChangePanelCtrl;
                if (panel == null || !panel.gameObject.activeInHierarchy)
                {
                    lastPopulatedHeadPanelId = 0;
                    lastFixedHeadPanelId = 0;
                    lastFixedCommonCount = -1;
                    lastFixedHeroCount = -1;
                    return;
                }
                int id = panel.GetInstanceID();
                int commonCount = CountActiveChildren(panel.RoleCommonHeadContainer);
                int heroCount = CountActiveChildren(panel.RoleHeroHeadContainer);
                bool populated = commonCount > 0 || heroCount > 0;
                if (!populated && lastPopulatedHeadPanelId != id)
                {
                    bool empty = (RoleHeadAndBorderMgr.headCommList == null || RoleHeadAndBorderMgr.headCommList.Count == 0) &&
                                 (RoleHeadAndBorderMgr.headheroList == null || RoleHeadAndBorderMgr.headheroList.Count == 0);
                    if (empty) GodxLocalProfile.FillHeads(1);
                    if ((RoleHeadAndBorderMgr.headCommList != null && RoleHeadAndBorderMgr.headCommList.Count > 0) ||
                        (RoleHeadAndBorderMgr.headheroList != null && RoleHeadAndBorderMgr.headheroList.Count > 0))
                    {
                        lastPopulatedHeadPanelId = id;
                        Messenger.Broadcast("UI_RoleHeadListUpdate");
                    }
                }
                if (lastFixedHeadPanelId != id || CountActiveChildren(panel.RoleHeroHeadContainer) < 70)
                    WemobaAvatarCatalogHelper.EnsureAllPlayableHeroAvatars(panel);

                commonCount = CountActiveChildren(panel.RoleCommonHeadContainer);
                heroCount = CountActiveChildren(panel.RoleHeroHeadContainer);
                if (commonCount > 0 || heroCount > 0)
                {
                    bool countChanged = lastFixedHeadPanelId != id || lastFixedCommonCount != commonCount || lastFixedHeroCount != heroCount;
                    if (countChanged)
                    {
                        lastFixedHeadPanelId = id;
                        lastFixedCommonCount = commonCount;
                        lastFixedHeroCount = heroCount;
                        FixRoleHeadChangePanelLayout(panel, true);
                    }
                    else if (heroCount > 0 && panel.RoleHeroHeadContainer != null && panel.RoleHeroHeadContainer.transform.parent != null)
                    {
                        Transform heroSec = panel.RoleHeroHeadContainer.transform.parent;
                        if (Mathf.Abs(heroSec.localPosition.y - expectedHeroSectionY) > 2f)
                            FixRoleHeadChangePanelLayout(panel, false);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaAvatar] EnsureRoleHeadChangePanelPopulated failed: " + ex.Message);
            }
        }

        private static void CheckOwnAvatarVisualSync()
        {
            try
            {
                if (RoleInfoCache.playerBase == null || RoleInfoCache.playerBase.stLogoID == null) return;
                int id = (int)RoleInfoCache.playerBase.stLogoID.wID;
                int tp = (int)RoleInfoCache.playerBase.stLogoID.bType;
                if (lastObservedLogoId < 0)
                {
                    lastObservedLogoId = id;
                    lastObservedLogoType = tp;
                    return;
                }
                if (id != lastObservedLogoId || tp != lastObservedLogoType)
                {
                    lastObservedLogoId = id;
                    lastObservedLogoType = tp;
                    RefreshOwnAvatarVisuals();
                }
            }
            catch { }
        }

        internal static void RefreshOwnAvatarVisuals()
        {
            try
            {
                if (RoleInfoCache.playerBase == null || RoleInfoCache.playerID == 0UL) return;
                CSSimRole existing;
                OtherPlayersInfoMgr.s_playerRoleInfoDict.TryGetValue(RoleInfoCache.playerID, out existing);
                GodxLocalProfile.SelfRole(RoleInfoCache.playerID, existing);

                bool isHeroHead = RoleInfoCache.playerBase.stLogoID != null && RoleInfoCache.playerBase.stLogoID.bType == 2;
                UnityEngine.Object[] heads = UnityEngine.Object.FindObjectsOfType(typeof(PlayerHeadCtrl));
                if (heads != null)
                {
                    for (int i = 0; i < heads.Length; i++)
                    {
                        PlayerHeadCtrl ctrl = heads[i] as PlayerHeadCtrl;
                        if (ctrl == null || !ctrl.gameObject.activeInHierarchy) continue;
                        if (ctrl.RoleID != RoleInfoCache.playerID && ctrl.RoleID != 0UL) continue;
                        if (!isHeroHead && ctrl.playerIcon != null && ctrl.playerIcon.material != null)
                        {
                            ctrl.playerIcon.material = null;
                        }
                        ctrl.UpdatePlayerHeadByOpenID(RoleInfoCache.playerID);
                    }
                }
            }
            catch { }
        }
    }
}
