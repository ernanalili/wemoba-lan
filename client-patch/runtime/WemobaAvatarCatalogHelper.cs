using System;
using System.Collections.Generic;
using MAMI;
using Moba;
using MOBAProtocol;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    // Unlocks all official playable hero avatars (bHeroState == 0) inside RoleChangeHeadPanel
    // instead of limiting the picker to the 2 starter heroes in local HeroCache.HeroInfo.
    internal static class WemobaAvatarCatalogHelper
    {
        private static void OnClickExtraRoleHead(GameObject go)
        {
            try
            {
                if (go == null) return;
                RoleHeadCtrl ctrl = go.GetComponent(typeof(RoleHeadCtrl)) as RoleHeadCtrl;
                if (ctrl == null || ctrl.HeadIcon == null) return;
                if (RoleInfoCache.playerBase != null && RoleInfoCache.playerBase.stLogoID != null &&
                    ctrl.HeadIcon.iconType == RoleInfoCache.playerBase.stLogoID.bType &&
                    ctrl.HeadIcon.wID == RoleInfoCache.playerBase.stLogoID.wID)
                {
                    if (UIManager.Instance != null) UIManager.Instance.DisableInterface("RoleChangeHeadPanel");
                    return;
                }
                IdTypeItem item = new IdTypeItem();
                item.bType = ctrl.HeadIcon.iconType;
                item.wID = ctrl.HeadIcon.wID;
                RoleHeadAndBorderMgr.SendChangeLogoReq(1, item);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaAvatar] OnClickExtraRoleHead failed: " + ex.Message);
            }
        }

        internal static void EnsureAllPlayableHeroAvatars(RoleHeadChangePanelCtrl panel)
        {
            if (panel == null || panel.RoleHeroHeadContainer == null || panel.RoleHeadPrefab == null) return;
            GameDataMgr dm = CoreEntry.dataMgr;
            if (dm == null || dm.gameTables == null) return;
            object rawTable;
            if (!dm.gameTables.TryGetValue(typeof(HeroDescCompress).GetHashCode(), out rawTable)) return;
            GameData<DataKey1, HeroDescCompress> tbl = rawTable as GameData<DataKey1, HeroDescCompress>;
            if (tbl == null || tbl.dataTable == null) return;

            Transform gridTr = panel.RoleHeroHeadContainer.transform;
            Dictionary<string, bool> existing = new Dictionary<string, bool>();
            for (int i = 0; i < gridTr.childCount; i++)
            {
                GameObject ch = gridTr.GetChild(i).gameObject;
                if (ch.activeSelf) existing[ch.name] = true;
            }

            List<ushort> heroIds = new List<ushort>(80);
            foreach (KeyValuePair<DataKey1, HeroDescCompress> kv in tbl.dataTable)
            {
                HeroDescCompress h = kv.Value;
                if (h != null && h.wID > 0 && h.wID < 200 && h.bHeroState == 0)
                    heroIds.Add(h.wID);
            }
            heroIds.Sort();

            for (int i = 0; i < heroIds.Count; i++)
            {
                ushort heroId = heroIds[i];
                string key = "2_" + heroId;
                if (existing.ContainsKey(key)) continue;
                string icon = HeroCache.GetHeroIcon(heroId);
                if (string.IsNullOrEmpty(icon)) continue;
                HeadIconDec dec = new HeadIconDec();
                dec.wID = heroId;
                dec.iconType = 2;
                dec.icon = icon;
                GameObject go = NGUITools.AddChild(panel.RoleHeroHeadContainer.gameObject, panel.RoleHeadPrefab);
                if (go == null) continue;
                go.name = key;
                UIEventListener.Get(go).onClick = OnClickExtraRoleHead;
                RoleHeadCtrl ctrl = go.GetComponent(typeof(RoleHeadCtrl)) as RoleHeadCtrl;
                if (ctrl != null) ctrl.UpdateRoleHead(dec);
                go.SetActive(true);
                existing[key] = true;
            }

            Transform heroSec = gridTr.parent;
            if (heroSec != null)
            {
                Transform bg = heroSec.Find("bg");
                if (bg != null)
                {
                    Component[] labels = bg.gameObject.GetComponentsInChildren(typeof(UILabel), true);
                    if (labels != null)
                    {
                        for (int i = 0; i < labels.Length; i++)
                        {
                            UILabel lbl = labels[i] as UILabel;
                            if (lbl != null && lbl.text != null && lbl.text.IndexOf("紫色", StringComparison.Ordinal) >= 0)
                                lbl.text = "已解锁全英雄头像（共 " + existing.Count + " 个），下滑选择";
                        }
                    }
                }
            }
        }
    }
}
