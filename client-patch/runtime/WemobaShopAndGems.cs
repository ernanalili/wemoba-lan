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
        // BuyArm removes materials one at a time. ApplyArmAttrib truncates
        // each ratio and multiplies it by base HP, ignoring max-HP modifiers.
        // Scale once across the whole purchase, using both effective limits.
        private struct PurchaseHealth
        {
            private readonly int hp;
            internal readonly int limit;

            internal PurchaseHealth(ActorInfo actor)
            {
                hp = actor.attrib.GetAttr(AttrType.EN_ATTR_HP);
                limit = actor.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
            }

            internal PurchaseHealth(ActorInfo actor, uint id)
            {
                PVPArmDesc item = ArmDataBase.GetPVPArmDesc(id);
                if (item == null || item.dwMax_Hp == 0)
                {
                    hp = limit = 0;
                    return;
                }
                hp = actor.attrib.GetAttr(AttrType.EN_ATTR_HP);
                limit = actor.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
            }

            internal void Finish(ActorInfo actor)
            {
                if (WemobaLanSession.IsOfficialRankedMatch()) return;
                if (hp <= 0 || limit <= 0 || actor.IsDead()) return;
                ActorAttribute attr = actor.attrib;
                int max = attr.GetAttr(AttrType.EN_ATTR_MAX_HP);
                if (max <= 0) return;
                long scaled = ((long)hp * max + limit / 2) / limit;
                int value = (int)Math.Min(max, Math.Max(hp, scaled));
                if (attr.GetAttr(AttrType.EN_ATTR_HP) == value) return;
                attr.SetAttrBase(AttrType.EN_ATTR_HP, value);
                LanHooks.BroadcastTyped1("BloodChanged", actor);
            }
        }

        internal static bool IsJungleKnifeArm(uint id)
        {
            // Ranked uses the native shop's eligibility and virtual role handling.
            if (WemobaLanSession.IsOfficialRankedMatch()) return false;
            return id == 1501u || id == 1521u || id == 1522u || id == 1523u ||
                id == 5501u || id == 5521u || id == 5522u || id == 5523u ||
                id == 6501u || id == 6521u || id == 6522u || id == 6523u;
        }

        internal static bool HasSmiteSkill(ActorInfo actor)
        {
            if (actor == null || actor.behavior == null || actor.behavior.mobaSkills == null) return false;
            List<Moba.Skill.MobaSkill> skills = actor.behavior.mobaSkills;
            for (int i = 0; i < skills.Count; i++)
            {
                Moba.Skill.MobaSkill sk = skills[i];
                if (sk != null && sk.skillData != null &&
                    (sk.skillData.iRole == 24000007 || sk.skillData.iSkillId == 9000009))
                {
                    return true;
                }
            }
            return false;
        }

        private static readonly Dictionary<int, int> InjectedHunt = new Dictionary<int, int>();

        internal static void ResetHuntSkills()
        {
            InjectedHunt.Clear();
        }

        // Release only our hidden skill before the item manager can restore a suppressed
        // virtual role (selling a higher priority burn or spellblade, for example).
        internal static void BeforeArmChange(ActorInfo actor)
        {
            int skill;
            int id = actor.behavior.objID;
            if (!InjectedHunt.TryGetValue(id, out skill)) return;
            InjectedHunt.Remove(id);
            actor.behavior.DelMobaSkill(ActorDataBase.GetSkill(skill));
        }

        internal static void SyncJungleHuntSkill(ActorInfo actor)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            ActorBehavior beh = actor.behavior;
            int role = 0, skill = 0;
            // Group 33 selects one active buff across all three shop series.
            List<Buff> active = beh.lstBuff;
            for (int i = 0; i < active.Count; i++)
            {
                Buff buff = active[i];
                if (buff.bFinished || buff.bIsStoped) continue;
                switch (buff.buffId)
                {
                    case 15010004: role = 21000018; skill = 7160018; break;
                    case 15210004: role = 21000019; skill = 7160019; break;
                    case 15220004: role = 21000020; skill = 7160021; break;
                    case 15230004: role = 21000022; skill = 7160023; break;
                }
                if (skill != 0) break;
            }
            int previous;
            if (InjectedHunt.TryGetValue(beh.objID, out previous) && previous != skill)
                BeforeArmChange(actor);
            // mobaSkills only exposes Common. Hunt lives in Hide (cap 16180..16230).
            if (skill == 0 || beh.containerArray.FindMobaSkillInfoById(skill) != null) return;
            Moba.Skill.MobaSkillData data = ActorDataBase.GetSkill(skill);
            if (data.iRole != role) throw new InvalidOperationException("Unexpected hunt role for " + skill);
            // Do not load the entire role: 21000020/22 would re-enable suppressed group 9/16 passives.
            beh.AddMobaSkill(data);
            InjectedHunt[beh.objID] = skill;
        }

        internal static bool BuyArm(BattleInfo battle, uint id, ActorInfo actor, uint money, ref int cost)
        {
            if (IsJungleKnifeArm(id) && !HasSmiteSkill(actor)) return false;
            PurchaseHealth health = new PurchaseHealth(actor, id);
            BeforeArmChange(actor);
            bool bought = battle.BuyArm(id, actor, money, ref cost);
            SyncJungleHuntSkill(actor);
            if (bought) health.Finish(actor);
            return bought;
        }

        // BuyAttrArm replaces the previous level with two SetAttrBase calls.
        internal static bool BuyAttrArm(BattleInfo battle, uint id, ActorInfo actor, uint money, ref int cost)
        {
            PurchaseHealth health = new PurchaseHealth(actor);
            if (!battle.BuyAttrArm(id, actor, money, ref cost)) return false;
            if (actor.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP) != health.limit) health.Finish(actor);
            return true;
        }

        internal static bool BuyLocalAttrArm(GameShopingPanelCtrl shop)
        {
            if (insideLocalBuy || (MobaGameType.gameType != GameType.SINGLE &&
                MobaGameType.gameType != GameType.PVE)) return false;
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null) return false;
            ActorInfo actor = owner.actorInfo;
            PurchaseHealth health = new PurchaseHealth(actor);
            insideLocalBuy = true;
            try { shop._BuyAttr(); }
            finally { insideLocalBuy = false; }
            if (actor.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP) != health.limit) health.Finish(actor);
            return true;
        }

        private static bool insideLocalBuy;

        internal static bool BuyLocalHealthArm(GameShopingPanelCtrl shop, uint id)
        {
            if (insideLocalBuy || id == 0 || (MobaGameType.gameType != GameType.SINGLE &&
                MobaGameType.gameType != GameType.PVE)) return false;
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null) return false;
            ActorInfo actor = owner.actorInfo;
            PurchaseHealth health = new PurchaseHealth(actor, id);
            // A non-HP spellblade upgrade can suppress 1523's virtual role as well.
            if (health.limit == 0 && !IsJungleKnifeArm(id) && !actor.behavior.HasBuff(15230004) &&
                !actor.behavior.HasBuff(15220004) && !InjectedHunt.ContainsKey(actor.behavior.objID)) return false;
            BeforeArmChange(actor);
            // Both frozen hooks are prefixes. Re-enter the native body once
            // to retain price checks, material consumption and shop callbacks.
            insideLocalBuy = true;
            try
            {
                if (shop != null) shop._Buy();
                else CoreEntry.uiMgr.DataRoot.gameHeroInfo.SendQuickBuyArm(id);
            }
            finally
            {
                insideLocalBuy = false;
            }
            SyncJungleHuntSkill(actor);
            health.Finish(actor);
            return true;
        }

        internal static bool SellLocalArm(GameShopingPanelCtrl shop)
        {
            if (insideLocalBuy || shop == null || MobaGameType.gameType != GameType.SINGLE) return false;
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null || shop.selHandler == null) return false;
            ActorInfo actor = owner.actorInfo;
            if (!IsJungleKnifeArm(shop.selHandler.GetSelArmItemId()) && !InjectedHunt.ContainsKey(actor.behavior.objID)) return false;
            BeforeArmChange(actor);
            insideLocalBuy = true;
            try { shop._Sell(); }
            finally { insideLocalBuy = false; }
            SyncJungleHuntSkill(actor);
            return true;
        }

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

        private const string RecipeSectionMarker = "\n\n[ffd700]── 合成与预购 ──[-]";
        private const string PreOrderNamePrefix = "[ffd700][预购][-]";

        private static uint _inBattlePreOrderArmId = 0u;
        private static uint _inBattlePreOrderTargetCount = 0u;
        private static GameObject _preOrderBtnGo;
        private static UILabel _preOrderBtnLbl;
        private static GameShopingPanelCtrl _preOrderOwnerShop;
        private static uint _lastSelectedDetailArmId;
        private static bool _suppressPreOrderInShopRecommendPage = false;

        public static uint ActivePreOrderArmId
        {
            get { return _inBattlePreOrderArmId; }
        }

        public static void ResetInBattlePreOrder()
        {
            _inBattlePreOrderArmId = 0u;
            _inBattlePreOrderTargetCount = 0u;
            _lastSelectedDetailArmId = 0u;
            _preOrderBtnGo = null;
            _preOrderBtnLbl = null;
            _preOrderOwnerShop = null;
            _suppressPreOrderInShopRecommendPage = false;
        }

        public static void BeginShopRecommendPageScope()
        {
            _suppressPreOrderInShopRecommendPage = true;
        }

        public static void EndShopRecommendPageScope()
        {
            _suppressPreOrderInShopRecommendPage = false;
        }

        /// <summary>
        /// Called on both in-shop and top-right quick-buy purchases (offline &amp; online) so
        /// completing a pre-ordered item with the shop closed immediately clears pre-order &amp; notifies.
        /// </summary>
        public static void OnLocalArmBought(uint boughtArmId)
        {
            if (boughtArmId == 0u || _inBattlePreOrderArmId == 0u)
            {
                return;
            }
            CheckPreOrderCompletedAndSyncOwnerId();
        }

        internal static void OnLocalArmSold()
        {
            if (_inBattlePreOrderArmId == 0u) return;
            uint before = _inBattlePreOrderTargetCount;
            CheckPreOrderCompletedAndSyncOwnerId();
            if (_inBattlePreOrderTargetCount >= before || CoreEntry.uiMgr == null || CoreEntry.uiMgr.DataRoot == null) return;
            MobaGameHeroInfo hero = CoreEntry.uiMgr.DataRoot.gameHeroInfo;
            if (hero != null && hero.armRecommendRule != null) hero.armRecommendRule.bQuickItemsReady = false;
        }

        private static bool CompletePreOrderIfReady(int objId)
        {
            uint cnt = CoreEntry.gameContext.battleInfo.GetArmCountInList(objId, _inBattlePreOrderArmId);
            if (_inBattlePreOrderTargetCount == 0u) _inBattlePreOrderTargetCount = 1u;
            if (cnt + 1u < _inBattlePreOrderTargetCount) _inBattlePreOrderTargetCount = cnt + 1u;
            if (cnt < _inBattlePreOrderTargetCount) return false;
            _inBattlePreOrderArmId = 0u;
            _inBattlePreOrderTargetCount = 0u;
            return true;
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
                        int objId = (owner.actorInfo != null && owner.actorInfo.behavior != null)
                            ? owner.actorInfo.behavior.objID
                            : owner.ActorId;
                        uint targetId = _inBattlePreOrderArmId;
                        if (CompletePreOrderIfReady(objId))
                        {
                            string armName = ArmDataBase.GetWareName(targetId);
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

        public static void OnShopListStatusUpdated(GameShopingPanelCtrl shop)
        {
            CheckPreOrderCompletedAndSyncOwnerId();
            RefreshPreOrderGridMarkers(shop);
            if (shop != null && _lastSelectedDetailArmId != 0u && shop.showDetailArmId == _lastSelectedDetailArmId)
            {
                UpdateDetailRecipeText(shop, _lastSelectedDetailArmId);
                RefreshPreOrderButtonUI(shop, _lastSelectedDetailArmId);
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

        /// <summary>
        /// Injects pre-ordered target at slot 0 ONLY for ArmRecommendRule quick-buy calculation,
        /// never polluting the shop Recommend tab grid or inserting duplicate icons.
        /// </summary>
        public static List<PVPShopRecommendDesc> ApplyPreOrderToCustomRecommendList(List<PVPShopRecommendDesc> list)
        {
            if (_inBattlePreOrderArmId == 0u || list == null || _suppressPreOrderInShopRecommendPage)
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
                if (owner != null && !owner.IsInvalid)
                {
                    int objId = (owner.actorInfo != null && owner.actorInfo.behavior != null)
                        ? owner.actorInfo.behavior.objID
                        : owner.ActorId;
                    if (CompletePreOrderIfReady(objId))
                    {
                        return list;
                    }
                    if (IsJungleKnifeArm(_inBattlePreOrderArmId) && !HasSmiteSkill(owner.actorInfo))
                    {
                        _inBattlePreOrderArmId = 0u;
                        _inBattlePreOrderTargetCount = 0u;
                        return list;
                    }
                }

                List<PVPShopRecommendDesc> result = new List<PVPShopRecommendDesc>(list.Count + 1);
                byte nextY = 1;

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

        // WalkRecommendTree skips a node and its entire subtree once its ordinal is owned.
        // Share ordinals across branches, counting children only for missing parents.
        private static void CountParts(ArmRecommendRule.QuickBuyItem parent, BattleInfo bi, int playerId,
            Dictionary<uint, uint> counts, List<ArmRecommendRule.QuickBuyItem> parts)
        {
            for (int i = 0; i < parent.parts.Count; i++)
            {
                ArmRecommendRule.QuickBuyItem part = parent.parts[i];
                uint count;
                counts.TryGetValue(part.itemId, out count);
                part.brotherNum = counts[part.itemId] = count + 1u;
                parts.Add(part);
                if (part.parts.Count > 0 && part.brotherNum > bi.GetArmCountInList(playerId, part.itemId))
                    CountParts(part, bi, playerId, counts, parts);
            }
        }

        public static void OnPostPopulateQuickItems(ArmRecommendRule rule, int playerId)
        {
            if (rule == null || _inBattlePreOrderArmId == 0u || !rule.m_useCustomRecommend ||
                rule.composeTargetItems == null || CoreEntry.gameContext == null) return;
            BattleInfo bi = CoreEntry.gameContext.battleInfo;
            if (bi == null) return;
            for (int i = 0; i < rule.composeTargetItems.Count; i++)
            {
                ArmRecommendRule.QuickBuyItem qi = rule.composeTargetItems[i];
                if (qi == null || qi.itemId != _inBattlePreOrderArmId) continue;
                uint next = bi.GetArmCountInList(playerId, qi.itemId) + 1u;
                uint historyNext = bi.GetHistoryRecordCount(playerId, qi.itemId) + 1u;
                qi.reqNum = _inBattlePreOrderTargetCount > next ? _inBattlePreOrderTargetCount : next;
                qi.brotherNum = historyNext > next ? historyNext : next;
                Dictionary<uint, uint> counts = new Dictionary<uint, uint>();
                List<ArmRecommendRule.QuickBuyItem> parts = new List<ArmRecommendRule.QuickBuyItem>();
                CountParts(qi, bi, playerId, counts, parts);
                for (int j = 0; j < parts.Count; j++) parts[j].reqNum = counts[parts[j].itemId];
                break;
            }
        }

        /// <summary>
        /// M4-1: Fix original GameShopingPanelCtrl::DrawComItemLinks bug where nested
        /// DrawCompItemLinks cleared shared `armItemList` mid-loop, dropping 2nd-tier lines.
        /// Restricts links strictly to adjacent columns (|colA - colB| == 1) to avoid spurious cross-column lines.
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
                int itemCol = armItem.Pos % 3;
                List<PVPArmDesc> composeList = ArmDataBase.GetComposeList(armItem.itemId);
                if (composeList != null)
                {
                    for (int i = 0; i < composeList.Count; i++)
                    {
                        List<ArmShopingItem> upperCtrls = FindAdjacentItemCtrlsById(shop, composeList[i].dwID, itemCol + 1);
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

        private static List<ArmShopingItem> FindAdjacentItemCtrlsById(GameShopingPanelCtrl shop, uint armId, int targetCol)
        {
            List<ArmShopingItem> found = new List<ArmShopingItem>();
            if (shop.itemList == null || armId == 0u || targetCol < 0 || targetCol > 2)
            {
                return found;
            }
            for (int i = 0; i < shop.itemList.Length; i++)
            {
                ArmShopingItem it = shop.itemList[i];
                if (it != null && it.IsEnable && it.gameObject != null && it.gameObject.activeSelf &&
                    it.itemId == armId && (it.Pos % 3) == targetCol)
                {
                    found.Add(it);
                }
            }
            return found;
        }

        private static void DrawLinksForSingleItem(GameShopingPanelCtrl shop, ArmShopingItem item, bool subLevel)
        {
            if (item == null) return;
            int itemCol = item.Pos % 3;
            List<ArmShopingItem> connected = new List<ArmShopingItem>();
            if (!subLevel)
            {
                int matNum = 0;
                ushort[] mats = ArmDataBase.GetMaterialList(item.itemId, ref matNum);
                if (mats != null && matNum > 0)
                {
                    for (int i = 0; i < matNum && i < mats.Length; i++)
                    {
                        List<ArmShopingItem> matCtrls = FindAdjacentItemCtrlsById(shop, mats[i], itemCol - 1);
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
                                    List<ArmShopingItem> subCtrls = FindAdjacentItemCtrlsById(shop, subMats[k], itemCol - 2);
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
                    List<ArmShopingItem> upCtrls = FindAdjacentItemCtrlsById(shop, composeList[k].dwID, itemCol + 1);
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
        /// M4-2: Append/update full recipe tree (with exact owned-count deduction) + compose targets + Pre-Order button.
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
                UpdateDetailRecipeText(shop, armId);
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

        private static void UpdateDetailRecipeText(GameShopingPanelCtrl shop, uint armId)
        {
            if (shop == null || shop.AttrText == null || armId == 0u)
            {
                return;
            }
            string cur = shop.AttrText.text ?? string.Empty;
            int markerIdx = cur.IndexOf(RecipeSectionMarker);
            string baseText = (markerIdx >= 0) ? cur.Substring(0, markerIdx) : cur;
            string extra = BuildRecipeAndComposeSummary(armId);
            if (!string.IsNullOrEmpty(extra))
            {
                shop.AttrText.text = baseText + RecipeSectionMarker + extra;
            }
            else
            {
                shop.AttrText.text = baseText;
            }
        }

        private static void RefreshPreOrderGridMarkers(GameShopingPanelCtrl shop)
        {
            if (shop == null || shop.itemList == null)
            {
                return;
            }
            try
            {
                for (int i = 0; i < shop.itemList.Length; i++)
                {
                    ArmShopingItem it = shop.itemList[i];
                    if (it == null || !it.IsEnable || it.itemId == 0u || it.name == null)
                    {
                        continue;
                    }
                    string rawName = ArmDataBase.GetWareName(it.itemId);
                    if (string.IsNullOrEmpty(rawName))
                    {
                        continue;
                    }
                    if (_inBattlePreOrderArmId != 0u && it.itemId == _inBattlePreOrderArmId)
                    {
                        string marked = PreOrderNamePrefix + rawName;
                        if (it.name.text != marked)
                        {
                            it.name.text = marked;
                        }
                    }
                    else if (it.name.text != rawName)
                    {
                        it.name.text = rawName;
                    }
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
                    playerObjId = (owner.actorInfo != null && owner.actorInfo.behavior != null)
                        ? owner.actorInfo.behavior.objID
                        : owner.ActorId;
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
                sb.Append("\n[ffd700]★ 当前已设为预购目标（快捷栏优先推送散件）[-]");
            }

            int matNum = 0;
            ushort[] mats = ArmDataBase.GetMaterialList(armId, ref matNum);
            if (mats != null && matNum > 0)
            {
                sb.Append("\n[ffd700]【合成配方】[-]\n");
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
                sb.Append("\n[7fd4ff]【可合成装备】[-]\n→ ");
                for (int i = 0; i < composeList.Count; i++)
                {
                    if (i > 0) sb.Append(" / ");
                    uint cid = composeList[i].dwID;
                    uint displayPrice = (playerObjId > 0 && CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
                        ? CoreEntry.gameContext.battleInfo.GetItemRealPrice(playerObjId, cid)
                        : ArmDataBase.GetPVPArmPrice(cid);
                    sb.Append(ArmDataBase.GetWareName(cid)).Append("(").Append(displayPrice).Append(")");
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
                float targetY = bp.y + 56f;
                if (shop.sellPriceObject != null && shop.sellPriceObject.transform.parent == parent)
                {
                    float priceY = shop.sellPriceObject.transform.localPosition.y;
                    if (Mathf.Abs(priceY - targetY) < 42f)
                    {
                        targetY = Mathf.Max(bp.y, priceY) + 48f;
                    }
                }
                clone.transform.localPosition = new Vector3(bp.x, targetY, bp.z);
                _preOrderBtnGo = clone;
            }
            _preOrderOwnerShop = shop;
            _preOrderBtnLbl = _preOrderBtnGo.GetComponentInChildren(typeof(UILabel)) as UILabel;
            UIEventListener.Get(_preOrderBtnGo).onClick = OnClickPreOrderButton;
        }

        /// <summary>
        /// Uses selHandler.selShopItem / selArmItem directly instead of shop.opType (which official
        /// GameShopingPanelCtrl assigns AFTER InitArmDetail returns), fixing first-click missing button.
        /// </summary>
        private static void RefreshPreOrderButtonUI(GameShopingPanelCtrl shop, uint armId)
        {
            if (shop == null || shop.buyBtn == null)
            {
                return;
            }
            bool show = (armId != 0u &&
                         shop.selHandler != null &&
                         shop.selHandler.selShopItem != null &&
                         shop.selHandler.selShopItem.GetType() == 0 &&
                         shop.selHandler.selShopItem.itemId == armId &&
                         shop.selHandler.selArmItem == null);
            if (show && CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
            {
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (owner != null && !owner.IsInvalid)
                {
                    int objId = (owner.actorInfo != null && owner.actorInfo.behavior != null)
                        ? owner.actorInfo.behavior.objID
                        : owner.ActorId;
                    uint cnt = CoreEntry.gameContext.battleInfo.GetArmCountInList(objId, armId);
                    if (cnt >= 6u && _inBattlePreOrderArmId != armId)
                    {
                        show = false;
                    }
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
            if (wasActive)
            {
                _inBattlePreOrderArmId = 0u;
                _inBattlePreOrderTargetCount = 0u;
            }
            else
            {
                if (CoreEntry.gameContext == null || CoreEntry.gameContext.battleInfo == null) return;
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (owner == null || owner.IsInvalid) return;
                if (IsJungleKnifeArm(targetId) && !HasSmiteSkill(owner.actorInfo))
                {
                    TipsMgr.ShowSysTips("需携带【惩戒】才可预购打野刀", null, string.Empty, 1.8f);
                    return;
                }
                int objId = (owner.actorInfo != null && owner.actorInfo.behavior != null)
                    ? owner.actorInfo.behavior.objID : owner.ActorId;
                BattleInfo bi = CoreEntry.gameContext.battleInfo;
                // Match ArmRecommendRule.ShowInQuickBuyList, including different shoes of equal quality.
                if (ArmDataBase.GetArmType(targetId) == 4)
                {
                    int quality = ArmDataBase.GetArmQuality(targetId);
                    List<CSArmDataOne> arms = bi.GetArmList(objId);
                    for (int i = 0; arms != null && i < arms.Count; i++)
                    {
                        uint id = arms[i].dwArmID;
                        if (ArmDataBase.GetArmType(id) != 4 || ArmDataBase.GetArmQuality(id) < quality) continue;
                        TipsMgr.ShowTransParentTips("已拥有同品质或更高品质的鞋子，无法重复预购",
                            new Color(1f, 0.84f, 0.2f), new Vector3(0f, -150f, 0f), 1.6f, string.Empty);
                        return;
                    }
                }
                uint ownedCount = bi.GetArmCountInList(objId, targetId);
                if (ownedCount >= 6u) return;
                _inBattlePreOrderArmId = targetId;
                _inBattlePreOrderTargetCount = ownedCount + 1u;
            }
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
                RefreshPreOrderGridMarkers(_preOrderOwnerShop);
                UpdateDetailRecipeText(_preOrderOwnerShop, targetId);
                RefreshPreOrderButtonUI(_preOrderOwnerShop, targetId);
            }
            catch
            {
            }
        }
    }
}
