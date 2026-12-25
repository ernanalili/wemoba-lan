using System;
using System.Collections.Generic;
using System.Text;
using MAMI;
using MAMI_Logic;
using Moba;
using MobaResDBMeta;
using MOBAProtocol;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// M1 (Lv9 gem isolation: hidden from player UI, backend AI only),
    /// M2 (Online custom Lv5 stone_ids sync via MATCH_INIT.roster),
    /// M4 (Shop 3-column compose link bugfix, recipe tree text & in-battle Pre-Order).
    /// Zero generic MethodSpec, zero System.Core, 100% local-only UI for M4 (zero desync risk).
    /// </summary>
    public static class WemobaShopAndGems
    {
        // ==================== M1 & M2: Gem Isolation & Online Custom Lv5 Sync ====================

        public static void ClampPlayerGemPagesToMaxLv5()
        {
            try
            {
                StoneSchemeList list = PVPStoneCache.stStoneSchemeList;
                if (list == null || list.astStoneSchemeListList == null)
                {
                    return;
                }
                for (int i = 0; i < list.bStoneSchemeListNum && i < list.astStoneSchemeListList.Length; i++)
                {
                    StoneScheme s = list.astStoneSchemeListList[i];
                    if (s == null || s.StoneSlotList == null)
                    {
                        continue;
                    }
                    VersusStoneLevels40.ReadLegacySlots(s.StoneSlotList);
                }
            }
            catch
            {
            }
        }

        public static byte SelectOnlineStonePage(byte playerPage, ActorInfo info)
        {
            int slot;
            if (WemobaLanSession.TryResolveOnlineActorSlot(info, out slot))
            {
                if (slot >= 0 && slot < 10)
                {
                    return (byte)(200 + slot);
                }
            }
            return 255;
        }

        public static PreciousStoneDesc FindVersusStone(uint id)
        {
            if (id < 2011u || id > 2109u)
            {
                return null;
            }
            uint rem = id % 10u;
            if (rem == 0u || rem > 9u)
            {
                return null;
            }
            try
            {
                PreciousStoneDesc desc = PVPStoneCache.GetPStoneDesc(id);
                if (desc != null && desc.bLevel >= 1 && desc.bLevel <= 9)
                {
                    return desc;
                }
            }
            catch
            {
            }
            return null;
        }

        public static StoneScheme ReadVersusStoneScheme(byte page, int heroId, string[] presets)
        {
            try
            {
                // Online slot-indexed scheme (200..209)
                if (WemobaLanSession.IsOnlineGame && page >= 200 && page < 210)
                {
                    int slot = page - 200;
                    if (WemobaLanSession.IsOnlineSlotAi(slot))
                    {
                        // Backend AI keeps full Lv9 preset (never exposed to player UI)
                        return BuildPresetScheme(heroId, presets, false);
                    }
                    int[] customIds = WemobaLanSession.GetOnlineSlotStoneIds(slot);
                    StoneScheme custom = BuildSchemeFromStoneIds(customIds, true);
                    if (custom != null && custom.bStoneSlotNum > 0)
                    {
                        return custom;
                    }
                    // Fallback for empty/legacy human slot: fair Lv5 preset by hero class
                    return BuildPresetScheme(heroId, presets, true);
                }

                // Offline player page (< 200): strictly clamped to Lv1..5
                if (!WemobaLanSession.IsOnlineGame && page != 255)
                {
                    StoneScheme playerScheme = PVPStoneCache.GetStoneScheme(page);
                    if (playerScheme != null && playerScheme.StoneSlotList != null)
                    {
                        VersusStoneLevels40.ReadLegacySlots(playerScheme.StoneSlotList);
                    }
                    return playerScheme;
                }

                // Offline AI (page == 255) keeps Lv9 preset; online fallback (255) clamps to Lv5
                return BuildPresetScheme(heroId, presets, WemobaLanSession.IsOnlineGame);
            }
            catch
            {
            }
            return null;
        }

        private static StoneScheme BuildSchemeFromStoneIds(int[] ids, bool clampLv5)
        {
            if (ids == null || ids.Length == 0)
            {
                return null;
            }
            StoneScheme scheme = new StoneScheme();
            if (scheme.StoneSlotList == null)
            {
                return scheme;
            }
            for (int i = 0; i < ids.Length && scheme.bStoneSlotNum < scheme.StoneSlotList.Length; i++)
            {
                int sid = clampLv5 ? WemobaLanSession.ClampSinglePlayerStoneIdToLv5(ids[i]) : ids[i];
                if (sid <= 0) continue;
                PreciousStoneDesc desc = FindVersusStone((uint)sid);
                if (desc != null)
                {
                    byte slotIdx = scheme.bStoneSlotNum;
                    scheme.bStoneSlotNum = (byte)(slotIdx + 1);
                    scheme.StoneSlotList[slotIdx] = sid;
                }
            }
            return scheme;
        }

        private static StoneScheme BuildPresetScheme(int heroId, string[] presets, bool clampLv5)
        {
            string[] usePresets = (presets != null && presets.Length > 0) ? presets : LoadingArtwork.GemDefaults;
            int heroType = HeroCache.GetHeroType(heroId);
            int idx = (heroType >= 1 && heroType <= 4) ? (heroType - 1) : 4;
            if (usePresets == null || idx < 0 || idx >= usePresets.Length || string.IsNullOrEmpty(usePresets[idx]))
            {
                return null;
            }

            StoneScheme scheme = new StoneScheme();
            if (scheme.StoneSlotList == null)
            {
                return scheme;
            }
            string[] tokens = usePresets[idx].Split(new char[] { ' ' });
            for (int i = 0; i < tokens.Length && scheme.bStoneSlotNum < scheme.StoneSlotList.Length; i++)
            {
                int rawId;
                if (!int.TryParse(tokens[i], out rawId) || rawId <= 0)
                {
                    continue;
                }
                int targetId = clampLv5 ? WemobaLanSession.ClampSinglePlayerStoneIdToLv5(rawId) : rawId;
                PreciousStoneDesc desc = FindVersusStone((uint)targetId);
                if (desc != null)
                {
                    byte slotIdx = scheme.bStoneSlotNum;
                    scheme.bStoneSlotNum = (byte)(slotIdx + 1);
                    scheme.StoneSlotList[slotIdx] = targetId;
                }
            }
            return scheme;
        }

        public static bool InterceptSendUseStoneScheme(int schemeId)
        {
            try
            {
                LocalPreferences41.SaveSelectedHeroPage(schemeId);
                PVPStoneCache.SendUseRoleStoneChcemeReq(schemeId);
            }
            catch
            {
            }
            return true;
        }

        public static void EnsureExtraHeroLocalBuildsRestored(DefineEquipMgr mgr)
        {
            if (mgr == null) return;
            try
            {
                mgr.RestoreLocalBuild(101);
                mgr.RestoreLocalBuild(102);
            }
            catch
            {
            }
        }

        public static void OnStoneSchemeUsed()
        {
            try
            {
                ClampPlayerGemPagesToMaxLv5();
                WemobaLanSession.NotifyLocalStoneSchemeChanged();
            }
            catch
            {
            }
        }

        // ==================== M4: Shop Compose Links Fix, Recipe Tree Text & In-Battle Pre-Order ====================

        private static uint _inBattlePreOrderArmId = 0u;
        private static GameObject _preOrderBtnGo;
        private static UILabel _preOrderBtnLbl;
        private static GameShopingPanelCtrl _preOrderOwnerShop;
        private static uint _lastSelectedDetailArmId;

        public static uint ActivePreOrderArmId
        {
            get { return _inBattlePreOrderArmId; }
        }

        public static void ResetInBattlePreOrder()
        {
            _inBattlePreOrderArmId = 0u;
            _lastSelectedDetailArmId = 0u;
            _preOrderBtnGo = null;
            _preOrderBtnLbl = null;
            _preOrderOwnerShop = null;
        }

        public static void CheckPreOrderCompletedAndSyncOwnerId()
        {
            try
            {
                if (CoreEntry.gameContext == null || CoreEntry.gameContext.battleInfo == null)
                {
                    return;
                }
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (owner != null && !owner.IsInvalid && owner.roleID > 0)
                {
                    if (CoreEntry.gameContext.OwnerPlayerID != owner.roleID)
                    {
                        CoreEntry.gameContext.OwnerPlayerID = owner.roleID;
                    }
                    if (_inBattlePreOrderArmId != 0u)
                    {
                        uint cnt = CoreEntry.gameContext.battleInfo.GetArmCountInList(owner.ActorId, _inBattlePreOrderArmId);
                        if (cnt > 0u)
                        {
                            string armName = ArmDataBase.GetWareName(_inBattlePreOrderArmId);
                            _inBattlePreOrderArmId = 0u;
                            ForceRefreshLocalQuickItems();
                            try
                            {
                                TipsMgr.ShowTransParentTips(
                                    "预购装备已合成" + (string.IsNullOrEmpty(armName) ? "" : ("：" + armName)),
                                    new Color(1f, 0.84f, 0.2f),
                                    new Vector3(0f, -150f, 0f),
                                    1.6f,
                                    string.Empty);
                            }
                            catch
                            {
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static void ForceRefreshLocalQuickItems()
        {
            try
            {
                MobaGameHeroInfo heroInfo = (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null)
                    ? CoreEntry.uiMgr.DataRoot.gameHeroInfo : null;
                if (heroInfo != null && heroInfo.armRecommendRule != null)
                {
                    heroInfo.armRecommendRule.bQuickItemsReady = false;
                    heroInfo.ForceUpdateQuickItems();
                }
            }
            catch
            {
            }
        }

        public static List<PVPShopRecommendDesc> ApplyPreOrderToCustomRecommendList(List<PVPShopRecommendDesc> list)
        {
            if (_inBattlePreOrderArmId == 0u || list == null)
            {
                return list;
            }
            try
            {
                Battle battle = BattleUitls.CurrentBattle;
                if (battle == null || CoreEntry.gameContext == null || CoreEntry.gameContext.battleInfo == null)
                {
                    return list;
                }
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (owner != null && !owner.IsInvalid &&
                    CoreEntry.gameContext.battleInfo.GetArmCountInList(owner.ActorId, _inBattlePreOrderArmId) > 0u)
                {
                    _inBattlePreOrderArmId = 0u;
                    return list;
                }

                uint histCount = (owner != null && !owner.IsInvalid)
                    ? CoreEntry.gameContext.battleInfo.GetHistoryRecordCount(owner.ActorId, _inBattlePreOrderArmId)
                    : 0u;
                int insertCount = (int)histCount + 1;
                if (insertCount < 1) insertCount = 1;
                if (insertCount > 6) insertCount = 6;

                List<PVPShopRecommendDesc> result = new List<PVPShopRecommendDesc>(list.Count + insertCount);
                byte nextY = 1;
                for (int k = 0; k < insertCount; k++)
                {
                    PVPShopRecommendDesc pre = new PVPShopRecommendDesc();
                    pre.wArmID = (ushort)_inBattlePreOrderArmId;
                    pre.bQuickBuy = 1;
                    pre.bRecommendType = 1;
                    pre.bListID_X = 3;
                    pre.bListID_Y = nextY++;
                    if (list.Count > 0 && list[0] != null)
                    {
                        pre.iMapID = list[0].iMapID;
                        pre.wHeroID = list[0].wHeroID;
                    }
                    result.Add(pre);
                }
                Dictionary<ushort, bool> seenArmIds = new Dictionary<ushort, bool>();
                seenArmIds[(ushort)_inBattlePreOrderArmId] = true;
                for (int i = 0; i < list.Count; i++)
                {
                    PVPShopRecommendDesc src = list[i];
                    if (src == null || src.wArmID == _inBattlePreOrderArmId || seenArmIds.ContainsKey(src.wArmID))
                    {
                        continue;
                    }
                    seenArmIds[src.wArmID] = true;
                    PVPShopRecommendDesc copy = new PVPShopRecommendDesc();
                    copy.iMapID = src.iMapID;
                    copy.wHeroID = src.wHeroID;
                    copy.wArmID = src.wArmID;
                    copy.bRecommendType = src.bRecommendType;
                    copy.bListID_X = src.bListID_X;
                    copy.bListID_Y = nextY++;
                    copy.bQuickBuy = src.bQuickBuy;
                    copy.wCustomArmID = src.wCustomArmID;
                    copy.bCustomRecommendType = src.bCustomRecommendType;
                    result.Add(copy);
                }
                return result;
            }
            catch
            {
                return list;
            }
        }

        /// <summary>
        /// M4-1: Fix original GameShopingPanelCtrl::DrawComItemLinks bug where nested
        /// DrawCompItemLinks cleared shared `armItemList` mid-loop, dropping 2nd-tier lines.
        /// Uses purely local Lists so every Col0 <-> Col1 <-> Col2 link renders cleanly.
        /// </summary>
        public static bool InterceptDrawComItemLinks(GameShopingPanelCtrl shop, ShopingItem item)
        {
            if (shop == null || item == null || item.itemId == 0u)
            {
                return true;
            }
            ArmShopingItem armItem = item as ArmShopingItem;
            if (armItem == null)
            {
                return true;
            }
            try
            {
                DrawLinksForSingleItem(shop, armItem, false);
                List<PVPArmDesc> composeList = ArmDataBase.GetComposeList(armItem.itemId);
                if (composeList != null)
                {
                    for (int i = 0; i < composeList.Count; i++)
                    {
                        List<ArmShopingItem> upperCtrls = FindItemCtrlsById(shop, composeList[i].dwID);
                        for (int j = 0; j < upperCtrls.Count; j++)
                        {
                            DrawLinksForSingleItem(shop, upperCtrls[j], true);
                        }
                    }
                }
            }
            catch
            {
            }
            return true;
        }

        private static List<ArmShopingItem> FindItemCtrlsById(GameShopingPanelCtrl shop, uint armId)
        {
            List<ArmShopingItem> found = new List<ArmShopingItem>();
            if (shop.itemList == null || armId == 0u)
            {
                return found;
            }
            for (int i = 0; i < shop.itemList.Length; i++)
            {
                ArmShopingItem it = shop.itemList[i];
                if (it != null && it.gameObject != null && it.gameObject.activeSelf && it.itemId == armId)
                {
                    found.Add(it);
                }
            }
            return found;
        }

        private static void DrawLinksForSingleItem(GameShopingPanelCtrl shop, ArmShopingItem item, bool subLevel)
        {
            if (item == null) return;
            List<ArmShopingItem> connected = new List<ArmShopingItem>();
            if (!subLevel)
            {
                int matNum = 0;
                ushort[] mats = ArmDataBase.GetMaterialList(item.itemId, ref matNum);
                if (mats != null && matNum > 0)
                {
                    for (int i = 0; i < matNum && i < mats.Length; i++)
                    {
                        List<ArmShopingItem> matCtrls = FindItemCtrlsById(shop, mats[i]);
                        for (int j = 0; j < matCtrls.Count; j++)
                        {
                            connected.Add(matCtrls[j]);
                            int subMatNum = 0;
                            ushort[] subMats = ArmDataBase.GetMaterialList(mats[i], ref subMatNum);
                            if (subMats != null && subMatNum > 0)
                            {
                                List<ArmShopingItem> subConnected = new List<ArmShopingItem>();
                                for (int k = 0; k < subMatNum && k < subMats.Length; k++)
                                {
                                    List<ArmShopingItem> subCtrls = FindItemCtrlsById(shop, subMats[k]);
                                    for (int m = 0; m < subCtrls.Count; m++)
                                    {
                                        subConnected.Add(subCtrls[m]);
                                    }
                                }
                                if (subConnected.Count > 0)
                                {
                                    subConnected.Add(matCtrls[j]);
                                    for (int s = 0; s < subConnected.Count; s++)
                                    {
                                        subConnected[s].ShowLinks(subConnected, shop.linesa, shop.linesb);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            List<PVPArmDesc> composeList = ArmDataBase.GetComposeList(item.itemId);
            if (composeList != null && composeList.Count > 0)
            {
                for (int k = 0; k < composeList.Count; k++)
                {
                    List<ArmShopingItem> upCtrls = FindItemCtrlsById(shop, composeList[k].dwID);
                    for (int m = 0; m < upCtrls.Count; m++)
                    {
                        connected.Add(upCtrls[m]);
                    }
                }
            }
            if (connected.Count > 0)
            {
                connected.Add(item);
                for (int l = 0; l < connected.Count; l++)
                {
                    connected[l].ShowLinks(connected, shop.linesa, shop.linesb);
                }
            }
        }

        /// <summary>
        /// M4-2: Append full recipe tree (with exact owned-count deduction) + compose targets + Pre-Order button.
        /// </summary>
        public static void OnPostInitArmDetail(GameShopingPanelCtrl shop, uint armId)
        {
            if (shop == null || armId == 0u)
            {
                return;
            }
            _lastSelectedDetailArmId = armId;
            try
            {
                CheckPreOrderCompletedAndSyncOwnerId();
                if (shop.AttrText != null)
                {
                    string extra = BuildRecipeAndComposeSummary(armId);
                    if (!string.IsNullOrEmpty(extra))
                    {
                        string cur = shop.AttrText.text ?? "";
                        if (!cur.Contains("【合成配方】") && !cur.Contains("【可合成装备】") && !cur.Contains("★ 当前已设为预购目标"))
                        {
                            shop.AttrText.text = cur + extra;
                        }
                    }
                }
                RefreshPreOrderButtonUI(shop, armId);
            }
            catch
            {
            }
        }

        public static void OnPostClearArmDetail(GameShopingPanelCtrl shop)
        {
            _lastSelectedDetailArmId = 0u;
            try
            {
                if (_preOrderBtnGo != null)
                {
                    _preOrderBtnGo.SetActive(false);
                }
            }
            catch
            {
            }
        }

        private static Dictionary<uint, int> CopyOwnedArmCounts(out int playerObjId)
        {
            Dictionary<uint, int> counts = new Dictionary<uint, int>();
            playerObjId = 0;
            try
            {
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (owner != null && !owner.IsInvalid)
                {
                    playerObjId = owner.ActorId;
                }
                else if (CoreEntry.gameContext != null)
                {
                    playerObjId = CoreEntry.gameContext.OwnerPlayerObjID;
                }
                if (playerObjId > 0 && CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
                {
                    List<MOBAProtocol.CSArmDataOne> owned = CoreEntry.gameContext.battleInfo.GetArmList(playerObjId);
                    if (owned != null)
                    {
                        for (int i = 0; i < owned.Count; i++)
                        {
                            MOBAProtocol.CSArmDataOne entry = owned[i];
                            uint id = entry != null ? entry.dwArmID : 0u;
                            if (id == 0u) continue;
                            int c;
                            counts.TryGetValue(id, out c);
                            counts[id] = c + 1;
                        }
                    }
                }
            }
            catch
            {
            }
            return counts;
        }

        private static bool ConsumeOwned(Dictionary<uint, int> ownedCounts, uint armId)
        {
            int c;
            if (ownedCounts.TryGetValue(armId, out c) && c > 0)
            {
                ownedCounts[armId] = c - 1;
                return true;
            }
            return false;
        }

        private static string BuildRecipeAndComposeSummary(uint armId)
        {
            StringBuilder sb = new StringBuilder(256);
            int playerObjId;
            Dictionary<uint, int> owned = CopyOwnedArmCounts(out playerObjId);

            if (_inBattlePreOrderArmId == armId)
            {
                sb.Append("\n[ffd700]★ 当前已设为预购目标（右上角快捷栏优先推送散件）[-]");
            }

            int matNum = 0;
            ushort[] mats = ArmDataBase.GetMaterialList(armId, ref matNum);
            if (mats != null && matNum > 0)
            {
                sb.Append("\n\n[ffd700]【合成配方】[-]\n");
                List<uint> subLinesIds = new List<uint>();
                for (int i = 0; i < matNum && i < mats.Length; i++)
                {
                    if (i > 0) sb.Append(" + ");
                    uint mid = mats[i];
                    string mname = ArmDataBase.GetWareName(mid);
                    bool hasIt = ConsumeOwned(owned, mid);
                    if (hasIt)
                    {
                        sb.Append(mname).Append("[94fb46](已有)[-]");
                    }
                    else
                    {
                        sb.Append(mname).Append("(").Append(ArmDataBase.GetPVPArmPrice(mid)).Append(")");
                        int smNum = 0;
                        ushort[] sm = ArmDataBase.GetMaterialList(mid, ref smNum);
                        if (sm != null && smNum > 0)
                        {
                            subLinesIds.Add(mid);
                        }
                    }
                }
                for (int i = 0; i < subLinesIds.Count; i++)
                {
                    uint mid = subLinesIds[i];
                    int smNum = 0;
                    ushort[] sm = ArmDataBase.GetMaterialList(mid, ref smNum);
                    if (sm == null || smNum <= 0) continue;
                    sb.Append("\n  └ ").Append(ArmDataBase.GetWareName(mid)).Append(" = ");
                    for (int j = 0; j < smNum && j < sm.Length; j++)
                    {
                        if (j > 0) sb.Append(" + ");
                        uint smid = sm[j];
                        string sname = ArmDataBase.GetWareName(smid);
                        if (ConsumeOwned(owned, smid))
                        {
                            sb.Append(sname).Append("[94fb46](已有)[-]");
                        }
                        else
                        {
                            sb.Append(sname).Append("(").Append(ArmDataBase.GetPVPArmPrice(smid)).Append(")");
                        }
                    }
                }
                if (playerObjId > 0 && CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
                {
                    uint realPrice = CoreEntry.gameContext.battleInfo.GetItemRealPrice(playerObjId, armId);
                    sb.Append("\n当前合成需花费：[ffd700]").Append(realPrice).Append("[-] 金币");
                }
            }

            List<PVPArmDesc> composeList = ArmDataBase.GetComposeList(armId);
            if (composeList != null && composeList.Count > 0)
            {
                sb.Append("\n\n[7fd4ff]【可合成装备】[-]\n→ ");
                for (int i = 0; i < composeList.Count; i++)
                {
                    if (i > 0) sb.Append(" / ");
                    uint cid = composeList[i].dwID;
                    sb.Append(ArmDataBase.GetWareName(cid)).Append("(").Append(ArmDataBase.GetPVPArmPrice(cid)).Append(")");
                }
            }

            return sb.ToString();
        }

        private static void EnsurePreOrderButton(GameShopingPanelCtrl shop)
        {
            if (shop == null || shop.buyBtn == null)
            {
                return;
            }
            if (_preOrderBtnGo != null && _preOrderOwnerShop == shop)
            {
                return;
            }
            Transform parent = shop.buyBtn.transform.parent;
            if (parent == null)
            {
                return;
            }
            Transform existing = parent.Find("WemobaPreOrderBtn");
            if (existing != null)
            {
                _preOrderBtnGo = existing.gameObject;
            }
            else
            {
                GameObject clone = UnityEngine.Object.Instantiate(shop.buyBtn) as GameObject;
                if (clone == null)
                {
                    return;
                }
                clone.name = "WemobaPreOrderBtn";
                clone.transform.parent = parent;
                clone.transform.localScale = shop.buyBtn.transform.localScale;
                Vector3 bp = shop.buyBtn.transform.localPosition;
                // Place directly above buyBtn to avoid colliding with sellPriceObject or 21:9 edges
                clone.transform.localPosition = new Vector3(bp.x, bp.y + 56f, bp.z);
                _preOrderBtnGo = clone;
            }
            _preOrderOwnerShop = shop;
            _preOrderBtnLbl = _preOrderBtnGo.GetComponentInChildren(typeof(UILabel)) as UILabel;
            UIEventListener.Get(_preOrderBtnGo).onClick = OnClickPreOrderButton;
        }

        private static void RefreshPreOrderButtonUI(GameShopingPanelCtrl shop, uint armId)
        {
            if (shop == null || shop.buyBtn == null)
            {
                return;
            }
            bool show = (armId != 0u &&
                         shop.opType == GameShopingPanelCtrl.OpType.Buy &&
                         shop.selHandler != null &&
                         shop.selHandler.selShopItem != null &&
                         shop.selHandler.selShopItem.GetType() == 0);
            if (show && CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
            {
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (owner != null && !owner.IsInvalid &&
                    CoreEntry.gameContext.battleInfo.GetArmCountInList(owner.ActorId, armId) > 0u)
                {
                    show = false;
                }
            }
            if (!show)
            {
                if (_preOrderBtnGo != null)
                {
                    _preOrderBtnGo.SetActive(false);
                }
                return;
            }
            EnsurePreOrderButton(shop);
            if (_preOrderBtnGo != null)
            {
                _preOrderBtnGo.SetActive(true);
                if (_preOrderBtnLbl != null)
                {
                    _preOrderBtnLbl.text = (_inBattlePreOrderArmId == armId) ? "[ffd700]取消预购[-]" : "预购";
                }
            }
        }

        private static void OnClickPreOrderButton(GameObject go)
        {
            if (_preOrderOwnerShop == null || _lastSelectedDetailArmId == 0u)
            {
                return;
            }
            uint targetId = _lastSelectedDetailArmId;
            bool wasActive = (_inBattlePreOrderArmId == targetId);
            _inBattlePreOrderArmId = wasActive ? 0u : targetId;
            ForceRefreshLocalQuickItems();

            try
            {
                string armName = ArmDataBase.GetWareName(targetId);
                TipsMgr.ShowTransParentTips(
                    wasActive ? "已取消预购" : ("已预购：" + armName),
                    new Color(1f, 0.84f, 0.2f),
                    new Vector3(0f, -150f, 0f),
                    1.3f,
                    string.Empty);
                _preOrderOwnerShop.UpdateShopListStatus();
                RefreshPreOrderButtonUI(_preOrderOwnerShop, targetId);
            }
            catch
            {
            }
        }
    }
}
