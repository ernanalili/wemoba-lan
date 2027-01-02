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

        // Native loadouts store six map-independent IDs. Only the local HUD and
        // shop expand these into map goods; AI calls GetRecommendDescList directly.
        private const int NativeSlots = 6;
        private const int Slots = 10;
        private const string UserKey = "wemoba.custom_arm.user.";
        private const string SchemeKey = "wemoba.custom_arm.scheme.";
        private const string SaveEvent = "UI_HeroDefineEquipInfoSave";
        private static readonly Callback<CSCustomArmSaveRes> NativeSave = OnNativeBuildSaved;
        private static Delegate _saveListeners;
        private static bool _writingBuild;
        private static BattleActor _localActor;
        private static int _localRole, _localActorId;
        private static bool _ownerRefreshPending;
        private static int _goodsMap;
        private static List<PVPShopDesc> _goods;
        private static int _expertHero;
        private static List<DaShenArmDesc> _experts = new List<DaShenArmDesc>();

        private static void RememberHero(int hero)
        {
            DefineEquipMgr mgr = CoreEntry.gameContext.DefineEquipMgr;
            if (mgr != null && hero > 0 && mgr.OpenSystemShowHeroID != hero)
                mgr.SaveConfigOpenShowHeroIDFlag(hero);
        }

        internal static void InitLobbyBuildHero()
        {
            DefineEquipMgr mgr = CoreEntry.gameContext.DefineEquipMgr;
            if (mgr == null || mgr.OpenSystemShowHeroID > 0) return;
            // Match the native editor's Awake selection on a fresh profile, before
            // OnShow can replace it with the hard-coded hero 41.
            int hero = WemobaLanSession.SelectedHeroId;
            if (hero <= 0 || HeroCache.GetHeroConfigByID(hero) == null)
            {
                HeroCS roster = HeroCache.HeroInfo;
                if (roster.wHeroNum == 0) return;
                hero = roster.astHeroList[0].wID;
            }
            RememberHero(hero);
        }

        internal static void CheckControlledHeroChange()
        {
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner != null && (owner.ActorId != _localActorId || owner != _localActor || owner.roleID != _localRole))
                SyncLocalOwnerHeroId();
        }

        internal static BattleActor SyncLocalOwnerHeroId()
        {
            if (WemobaLanSession.IsOfficialRankedMatch() || CoreEntry.gameContext == null ||
                BattleUitls.IsObMode() || WemobaLanSession.IsReplayMode) return null;
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null || owner.IsInvalid || owner.roleID <= 0 || !owner.IsHero()) return null;
            // A pooled BattleActor can change ID. Compare with the ID captured before the switch.
            bool changed = owner.ActorId != _localActorId || owner != _localActor || owner.roleID != _localRole;
            if (!changed && CoreEntry.gameContext.OwnerPlayerID == owner.roleID) return owner;
            CoreEntry.gameContext.OwnerPlayerID = owner.roleID;
            if (changed)
            {
                if (_editing != null && _shop != null) CloseEditor();
                _shopActorId = 0;
                _ownerRefreshPending = _localActor != null;
                _localActorId = owner.ActorId;
                _inBattlePreOrderArmId = 0u;
                _inBattlePreOrderTargetCount = 0u;
            }
            _localActor = owner;
            _localRole = owner.roleID;
            if (changed) RememberHero(_localRole);
            if (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null)
            {
                MobaGameHeroInfo hero = CoreEntry.uiMgr.DataRoot.gameHeroInfo;
                if (hero != null && hero.armRecommendRule != null) hero.armRecommendRule.bQuickItemsReady = false;
            }
            return owner;
        }

        // PopulateQuickItems also enters SyncLocalOwnerHeroId. Rebuild only outside its call stack.
        internal static void RefreshControlledHero()
        {
            BattleActor owner = SyncLocalOwnerHeroId();
            if (owner == null || CoreEntry.uiMgr == null || CoreEntry.uiMgr.DataRoot == null) return;
            MobaGameHeroInfo info = CoreEntry.uiMgr.DataRoot.gameHeroInfo;
            if (info == null || info.armRecommendRule == null) return;
            ArmRecommendRule rule = info.armRecommendRule;
            if (rule.mActorInfoRef == null || rule.mActorInfoRef.Target != owner.actorInfo)
            {
                rule.UnInit();
                rule.Init(owner.actorInfo, ChapterDataCache.CurMainlandID, true, true, true);
                _ownerRefreshPending = true;
            }
            if (!_ownerRefreshPending) return;
            _ownerRefreshPending = false;
            ForceRefreshLocalQuickItems();
            if (_shop != null && _shop.gameObject.activeInHierarchy) RefreshPreOrderGridMarkers(_shop);
        }

        private static int ShopMap()
        {
            switch (BattleServerLogicCtrl.iMapID)
            {
                case 1908: case 1915: return 1908;
                case 1902: case 1913: case 1914: return 1902;
                default: return 1;
            }
        }

        private static PVPShopDesc FindGood(int map, uint id, bool customId)
        {
            if (id == 0) return null;
            if (_goodsMap != map)
            {
                // ArmDataBase reuses goodsList for each category and map.
                _goods = new List<PVPShopDesc>(ArmDataBase.GetPVPShopDescListByMapID(map));
                _goodsMap = map;
            }
            for (int i = 0; i < _goods.Count; i++)
            {
                PVPShopDesc item = _goods[i];
                if ((customId ? item.wCustomArmID : item.wArmID) == id && item.wCustomArmID != 0 &&
                    item.wArmID != 0 && ArmDataBase.GetPVPArmDesc(item.wArmID) != null) return item;
            }
            return null;
        }

        // RestoreLocalBuild and the native expert callback write indices 0..5
        // directly, before notifying our save listener.
        private static void EnsureNativeSlots(DefineEquipMgr mgr, int hero)
        {
            DefineEquipMgr.HeroEquipDetail detail;
            if (!mgr.HeroDefienEquipDic.TryGetValue(hero, out detail)) return;
            while (detail.HeroEquipList.Count < NativeSlots) detail.HeroEquipList.Add(0u);
        }

        private static void SaveUserSlots(int hero, List<uint> slots, int count)
        {
            string prefix = UserKey + hero + ".";
            for (int i = 0; i < Slots; i++)
            {
                string key = prefix + i;
                // A six-item native echo must not erase an existing tail.
                if (i >= count && PlayerPrefs.HasKey(key)) continue;
                int id = i < count && i < slots.Count ? (int)slots[i] : 0;
                if (PlayerPrefs.GetInt(key, -1) != id) PlayerPrefs.SetInt(key, id);
            }
        }

        private static List<uint> UserSlots(int hero)
        {
            string prefix = UserKey + hero + ".";
            if (!PlayerPrefs.HasKey(prefix + 0))
            {
                DaShenArmDesc expert;
                if (ActiveScheme(hero, out expert) == 0) return DefaultSlots(hero);
                if (expert != null)
                {
                    List<uint> copy = new List<uint>(Slots);
                    for (int i = 0; i < Slots; i++)
                        copy.Add(i < NativeSlots && i < expert.ArmList.Length ? expert.ArmList[i] : 0u);
                    return copy;
                }
            }
            List<uint> slots = new List<uint>(Slots);
            for (int i = 0; i < Slots; i++) slots.Add((uint)PlayerPrefs.GetInt(prefix + i));
            return slots;
        }

        private static List<uint> DefaultSlots(int hero)
        {
            List<uint> slots = new List<uint>(Slots);
            CoreEntry.gameContext.DefineEquipMgr.GetRecommendEquipList(1, hero, ref slots);
            while (slots.Count < NativeSlots) slots.Add(0);
            if (slots.Count > NativeSlots) slots.RemoveRange(NativeSlots, slots.Count - NativeSlots);
            List<PVPShopRecommendDesc> defaults = ArmDataBase.GetRecommendDescList(hero, 1, 1);
            for (int i = NativeSlots; i < Slots; i++)
                slots.Add(defaults != null && i < defaults.Count ? defaults[i].wCustomArmID : 0u);
            return slots;
        }

        // Run after BottomHeroDefineEquipCtrl, which writes the original mark
        // back into the dictionary. Rebind only when native panels come/go.
        internal static void TrackNativeBuildSaves()
        {
            Delegate chain;
            Messenger.eventTable.TryGetValue(SaveEvent, out chain);
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (!object.ReferenceEquals(chain, _saveListeners))
            {
                _saveListeners = null;
                if (chain == null) { ReleaseLobby(); return; }
                _saveListeners = Delegate.Combine(Delegate.Remove(chain, NativeSave), NativeSave);
                Messenger.eventTable[SaveEvent] = _saveListeners;
                BottomHeroDefineEquipCtrl active = null;
                Delegate[] handlers = chain.GetInvocationList();
                for (int i = 0; i < handlers.Length; i++)
                {
                    BottomHeroDefineEquipCtrl bar = handlers[i].Target as BottomHeroDefineEquipCtrl;
                    if (bar != null) active = bar;
                }
                if (_lobby != null && (active == null || _lobby.Bar != active)) ReleaseLobby();
                if (_lobby == null && active != null) _lobby = new LobbyBuild(active);
            }
            if (_lobby != null && _lobby.Bar != null) _lobby.Tick();
        }

        private static void OnNativeBuildSaved(CSCustomArmSaveRes res)
        {
            if (_writingBuild || WemobaLanSession.IsOfficialRankedMatch()) return;
            if (_lobby != null) _lobby.Hero = 0;
            int hero = res.iHeroID;
            DefineEquipMgr.HeroEquipDetail detail = CoreEntry.gameContext.DefineEquipMgr.HeroDefienEquipDic[hero];
            if (res.iIsDefaultArm == 1) SaveUserSlots(hero, detail.HeroEquipList, NativeSlots);
            PlayerPrefs.SetInt(SchemeKey + hero, res.iIsDefaultArm);
            if (res.iIsDefaultArm > 1) detail.IsDefaultArm = 1;
            PlayerPrefs.Save();
        }

        public static void EnsureExtraHeroLocalBuildsRestored(DefineEquipMgr mgr)
        {
            if (mgr == null) return;
            EnsureNativeSlots(mgr, 101);
            EnsureNativeSlots(mgr, 102);
            mgr.RestoreLocalBuild(101);
            mgr.RestoreLocalBuild(102);
            _expertHero = 0;
            // Called from the manager constructor too, before game data is ready.
            foreach (KeyValuePair<int, DefineEquipMgr.HeroEquipDetail> pair in mgr.HeroDefienEquipDic)
            {
                int hero = pair.Key;
                EnsureNativeSlots(mgr, hero);
                DefineEquipMgr.HeroEquipDetail detail = pair.Value;
                int mark = detail.IsDefaultArm;
                int stored = PlayerPrefs.GetInt(SchemeKey + hero, -1);
                if (mark == 1 && stored > 1) continue; // verify six IDs when the tables are available
                if (mark == 1) SaveUserSlots(hero, detail.HeroEquipList, NativeSlots);
                if (stored != mark) PlayerPrefs.SetInt(SchemeKey + hero, mark);
                if (mark > 1) detail.IsDefaultArm = 1;
            }
        }

        private static List<DaShenArmDesc> Experts(int hero)
        {
            if (_expertHero != hero)
            {
                _experts.Clear();
                CoreEntry.gameContext.DefineEquipMgr.GetGoodEquipList(hero, ref _experts);
                _expertHero = hero;
            }
            return _experts;
        }

        private static int ActiveScheme(int hero, out DaShenArmDesc expert)
        {
            expert = null;
            DefineEquipMgr mgr = CoreEntry.gameContext.DefineEquipMgr;
            DefineEquipMgr.HeroEquipDetail detail;
            if (!mgr.HeroDefienEquipDic.TryGetValue(hero, out detail)) return 0;
            EnsureNativeSlots(mgr, hero);
            int mark = detail.IsDefaultArm;
            string key = SchemeKey + hero;
            int stored = PlayerPrefs.GetInt(key, -1);
            int scheme = mark == 1 && stored > 1 ? stored : mark;
            if (scheme > 1)
            {
                List<DaShenArmDesc> options = Experts(hero);
                for (int i = 0; i < options.Count; i++)
                {
                    DaShenArmDesc option = options[i];
                    if (option.iID != scheme) continue;
                    int j = 0;
                    while (j < NativeSlots && j < detail.HeroEquipList.Count && j < option.ArmList.Length &&
                        detail.HeroEquipList[j] == option.ArmList[j]) j++;
                    if (j == NativeSlots) expert = option;
                    break;
                }
                detail.IsDefaultArm = 1; // PVPHeroDetailPanelCtrl only recognizes 0 and 1.
                if (expert == null) scheme = 1;
            }
            if (stored != scheme) PlayerPrefs.SetInt(key, scheme);
            if (scheme == 1 && (stored != 1 || !PlayerPrefs.HasKey(UserKey + hero + ".0")))
                SaveUserSlots(hero, detail.HeroEquipList, NativeSlots);
            return scheme;
        }

        private static void SaveBuild(int hero, int scheme, List<uint> slots)
        {
            DefineEquipMgr mgr = CoreEntry.gameContext.DefineEquipMgr;
            EnsureNativeSlots(mgr, hero);
            // Snapshot the live list before replacing it, including changes made
            // in the native editor while the same scheme stayed selected.
            if (scheme == 1) SaveUserSlots(hero, slots, Slots);
            else
            {
                DaShenArmDesc expert;
                if (ActiveScheme(hero, out expert) == 1)
                    SaveUserSlots(hero, mgr.HeroDefienEquipDic[hero].HeroEquipList, NativeSlots);
            }
            PlayerPrefs.SetInt(SchemeKey + hero, scheme);
            _writingBuild = true;
            try
            {
                List<uint> native = new List<uint>(NativeSlots);
                for (int i = 0; i < NativeSlots; i++) native.Add(i < slots.Count ? slots[i] : 0u);
                mgr.SendSaveDefineHeroEquip(hero, native, scheme == 0 ? 0 : 1);
                // A cached, hidden native editor may have echoed its old slots in the synchronous broadcast.
                mgr.RestoreLocalBuild(hero);
                PlayerPrefs.Save();
            }
            finally { _writingBuild = false; }
        }

        private static void CycleBuild(int hero)
        {
            DaShenArmDesc active;
            int scheme = ActiveScheme(hero, out active);
            if (scheme == 0)
            {
                SaveBuild(hero, 1, UserSlots(hero));
                return;
            }
            List<DaShenArmDesc> options = Experts(hero);
            int next = active == null ? 0 : options.IndexOf(active) + 1;
            if (next < options.Count)
            {
                DaShenArmDesc option = options[next];
                SaveBuild(hero, option.iID, new List<uint>(option.ArmList));
            }
            else SaveBuild(hero, 0, DefaultSlots(hero));
        }

        private static string SchemeTitle(int hero, out int scheme)
        {
            DaShenArmDesc expert;
            scheme = ActiveScheme(hero, out expert);
            if (expert != null) return "大神·" + GameDataMgr.GetDBString(expert.szType);
            return scheme == 1 ? "自定义" : "默认";
        }

        private static List<PVPShopRecommendDesc> LocalTargets(BattleActor owner, int map)
        {
            int hero = owner.roleID;
            DaShenArmDesc expert;
            int scheme = ActiveScheme(hero, out expert);
            List<PVPShopRecommendDesc> defaults = scheme == 0 ? ArmDataBase.GetRecommendDescList(hero, map, 1) : null;
            List<uint> custom = scheme == 1 ? UserSlots(hero) : null;
            List<PVPShopRecommendDesc> targets = new List<PVPShopRecommendDesc>(Slots);
            for (int i = 0; i < Slots; i++)
            {
                uint id;
                if (expert != null && i < NativeSlots && i < expert.ArmList.Length) id = expert.ArmList[i];
                else if (custom != null) id = custom[i];
                else if (defaults != null && i < defaults.Count) id = defaults[i].wArmID;
                else break;
                PVPShopDesc item = FindGood(map, id, scheme != 0);
                if (item == null || (IsJungleKnifeArm(item.wArmID) && !HasSmiteSkill(owner.actorInfo))) continue;
                PVPShopRecommendDesc target = new PVPShopRecommendDesc();
                target.iMapID = map;
                target.wHeroID = (ushort)hero;
                target.wArmID = item.wArmID;
                target.wCustomArmID = item.wCustomArmID;
                target.bListID_X = 3;
                target.bListID_Y = (byte)(targets.Count + 1);
                target.bQuickBuy = 1;
                target.bRecommendType = 1;
                targets.Add(target);
            }
            return targets;
        }

        public static void OnStoneSchemeUsed()
        {
            ClampPlayerGemPagesToMaxLv5();
            WemobaLanSession.NotifyLocalStoneSchemeChanged();
        }

        // Clone the original button artwork and font, never its purchase/confirm callback.
        private static UILabel BuildButton(GameObject parent, GameObject template, string name, string text,
            int x, int y, int width, UIEventListener.VoidDelegate click)
        {
            Transform existing = parent.transform.Find(name);
            GameObject go = existing != null ? existing.gameObject : NGUITools.AddChild(parent, template);
            go.name = name;
            go.transform.localPosition = new Vector3(x, y, 0f);
            UIButton button = (UIButton)go.GetComponent(typeof(UIButton));
            button.onClick.Clear();
            button.isEnabled = true;
            UISprite face = (UISprite)go.GetComponent(typeof(UISprite));
            face.SetDimensions(width, 44);
            face.depth = 40;
            if (existing == null) NGUITools.AddWidgetCollider(go);
            else NGUITools.UpdateWidgetCollider(go);
            UIEventListener.Get(go).onClick = click;
            go.SetActive(true);
            UILabel label = (UILabel)go.GetComponentsInChildren(typeof(UILabel), true)[0];
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.SetDimensions(width - 12, 32);
            label.fontSize = 19;
            label.maxLineCount = 1;
            label.alignment = NGUIText.Alignment.Center;
            label.depth = 41;
            label.text = text;
            return label;
        }

        private static LobbyBuild _lobby;

        private static void ReleaseLobby()
        {
            if (_lobby != null) _lobby.Unmount();
            _lobby = null;
        }

        // The native controller owns the first six IDs and their delete callbacks.
        // Keep the four extra widgets out of both native lists, including during save echoes.
        private sealed class LobbyBuild
        {
            internal readonly BottomHeroDefineEquipCtrl Bar;
            internal int Hero;
            private readonly HeroDefineEquipItemCtrl[] items = new HeroDefineEquipItemCtrl[Slots];
            private Transform center;
            private UIEventListener.VoidDelegate nativeClick, nativeSave;
            private readonly Vector3[] positions = new Vector3[NativeSlots], scales = new Vector3[NativeSlots];
            private readonly List<UIEventListener> listeners = new List<UIEventListener>();
            private readonly List<UIEventListener.VoidDelegate> doubleClicks = new List<UIEventListener.VoidDelegate>();
            private int bound, pending = -1, shownCount = -1;
            private string counter;
            private bool editing;
            private GameObject filledByClick;
            private float fillTime;
            private CenterDefineEquipItemCtrl choice;
            private uint chosenId;

            internal LobbyBuild(BottomHeroDefineEquipCtrl bar) { Bar = bar; }

            private bool Mount()
            {
                Transform parent = Bar.transform;
                PlayerDefineEquipPanelCtrl panel = null;
                while (panel == null && parent != null)
                {
                    panel = parent.GetComponent(typeof(PlayerDefineEquipPanelCtrl)) as PlayerDefineEquipPanelCtrl;
                    parent = parent.parent;
                }
                if (panel == null || panel.CenterRootObj == null) return false;
                List<GameObject> roots = Bar.HeroEquipRootObjList;
                Transform first = roots[0].transform;
                Transform last = roots[NativeSlots - 1].transform;
                parent = first.parent;
                // Measure the instantiated prefab including its inactive delete icon.
                // Use the same coordinate space for both mutually exclusive button groups.
                Vector3 origin = first.localPosition;
                Vector3 scale = first.localScale;
                Bounds cell = NGUIMath.CalculateRelativeWidgetBounds(parent, first, true);
                Bounds end = NGUIMath.CalculateRelativeWidgetBounds(parent, last, true);
                float left = Mathf.Min(cell.min.x, end.min.x);
                float right = Mathf.Max(cell.max.x, end.max.x);
                Transform[] neighbors = { Bar.HeroIcon.transform, Bar.GroupBtnFirstObj.transform, Bar.GroupBtnSecondObj.transform };
                for (int i = 0; i < neighbors.Length; i++)
                {
                    Bounds b = NGUIMath.CalculateRelativeWidgetBounds(parent, neighbors[i], true);
                    if (b.max.y <= cell.min.y || b.min.y >= cell.max.y) continue;
                    if (b.max.x <= cell.center.x && b.max.x <= end.center.x) left = Mathf.Max(left, b.max.x);
                    if (b.min.x >= cell.center.x && b.min.x >= end.center.x) right = Mathf.Min(right, b.min.x);
                }
                float pitch = (right - left) / Slots;
                if (pitch <= 2f || cell.size.x <= 0f) return false;
                center = panel.CenterRootObj.transform;
                float ratio = Mathf.Min(1f, (pitch - 2f) / cell.size.x);
                nativeClick = UIEventListener.Get(Bar.heroDefineEquipItemCtrlList[0].gameObject).onClick;
                for (int i = 0; i < Slots; i++)
                {
                    Transform root;
                    if (i < NativeSlots)
                    {
                        root = roots[i].transform;
                        positions[i] = root.localPosition;
                        scales[i] = root.localScale;
                        items[i] = Bar.heroDefineEquipItemCtrlList[i];
                    }
                    else
                    {
                        root = NGUITools.AddChild(parent.gameObject).transform;
                        GameObject go = NGUITools.AddChild(root.gameObject, Bar.HeroEquipPrefab);
                        items[i] = (HeroDefineEquipItemCtrl)go.GetComponent(typeof(HeroDefineEquipItemCtrl));
                    }
                    float x = cell.center.x < end.center.x ? left + (i + .5f) * pitch : right - (i + .5f) * pitch;
                    root.localPosition = new Vector3(x - (cell.center.x - origin.x) * ratio, origin.y, origin.z);
                    root.localScale = scale * ratio;
                    UIEventListener.Get(items[i].gameObject).onClick = Select;
                }
                nativeSave = UIEventListener.Get(Bar.SaveBtnObj).onClick;
                UIEventListener.Get(Bar.SaveBtnObj).onClick = Save;
                return true;
            }

            internal void Unmount()
            {
                for (int i = 0; i < listeners.Count; ++i)
                {
                    UIEventListener listener = listeners[i];
                    if (listener == null) continue;
                    listener.onClick -= Choose;
                    listener.onDoubleClick = doubleClicks[i];
                }
                if (Bar == null || items[0] == null) return;
                UIEventListener.Get(Bar.SaveBtnObj).onClick = nativeSave;
                for (int i = 0; i < NativeSlots; ++i)
                {
                    Transform root = Bar.HeroEquipRootObjList[i].transform;
                    root.localPosition = positions[i];
                    root.localScale = scales[i];
                    UIEventListener.Get(items[i].gameObject).onClick = nativeClick;
                }
                for (int i = NativeSlots; i < Slots; ++i)
                {
                    GameObject root = items[i].transform.parent.gameObject;
                    root.SetActive(false);
                    UnityEngine.Object.Destroy(root);
                }
                if (Bar.HeroID > 0 && Bar.gameObject.activeInHierarchy) Bar.ShowContent(Bar.HeroID);
            }

            internal void Tick()
            {
                if (!Bar.gameObject.activeInHierarchy || Bar.HeroID <= 0) { Hero = 0; return; }
                if (center == null)
                {
                    if (Bar.HeroEquipRootObjList.Count < NativeSlots || Bar.heroDefineEquipItemCtrlList.Count < NativeSlots) return;
                    if (!Mount()) return;
                }
                // New category pages can grow the native pool.
                while (bound < center.childCount)
                {
                    GameObject go = center.GetChild(bound++).gameObject;
                    if (go.GetComponent(typeof(CenterDefineEquipItemCtrl)) == null) continue;
                    UIEventListener listener = UIEventListener.Get(go);
                    listeners.Add(listener);
                    doubleClicks.Add(listener.onDoubleClick);
                    listener.onClick += Choose;
                    listener.onDoubleClick = FillFirstEmpty;
                }
                bool modify = Bar.CurOperState == BottomHeroDefineEquipCtrl.OperState.Modify;
                if (Hero != Bar.HeroID || editing != modify)
                {
                    Hero = Bar.HeroID;
                    editing = modify;
                    filledByClick = null;
                    choice = null;
                    pending = -1;
                    DaShenArmDesc expert;
                    int scheme = ActiveScheme(Hero, out expert);
                    List<uint> user = scheme == 1 || editing ? UserSlots(Hero) : scheme == 0 ? DefaultSlots(Hero) : null;
                    if (editing && scheme != 1 && PlayerPrefs.HasKey(UserKey + Hero + ".0"))
                    {
                        for (int i = 0; i < NativeSlots; i++)
                        {
                            if (user[i] == items[i].EquipID) continue;
                            FillSlot(i, user[i]);
                        }
                    }
                    for (int i = NativeSlots; i < Slots; i++)
                    {
                        items[i].ShowContent(i, user == null ? 0u : user[i], Delete);
                        if (editing) items[i].ShowModifyState();
                    }
                    bool custom = editing || scheme == 1;
                    Bar.EquipEffectNumLb.gameObject.SetActive(custom);
                    Bar.EquipStateLb.text = custom ? "自定义出装" : scheme == 0 ? "默认出装" : "大神出装";
                    if (!custom) return;
                }
                if (Bar.EquipEffectNumLb.gameObject.activeSelf) Count();
            }

            private int Count()
            {
                int n = 0;
                for (int i = 0; i < Slots; i++) if (items[i].EquipID != 0) n++;
                if (n != shownCount)
                {
                    shownCount = n;
                    counter = "(" + n + "/10)";
                }
                if (Bar.EquipEffectNumLb.text != counter)
                {
                    Bar.EquipEffectNumLb.text = counter;
                    PauseEffect.MakeGray(Bar.SaveBtnObj, n == 0);
                }
                return n;
            }

            private bool Current()
            {
                return _lobby == this && Bar != null && Hero > 0 && Hero == Bar.HeroID &&
                    editing == (Bar.CurOperState == BottomHeroDefineEquipCtrl.OperState.Modify) &&
                    !WemobaLanSession.IsOfficialRankedMatch();
            }

            private void Select(GameObject go)
            {
                if (!Current()) return;
                HeroDefineEquipItemCtrl item = (HeroDefineEquipItemCtrl)go.GetComponent(typeof(HeroDefineEquipItemCtrl));
                if (item.EquipID != 0)
                {
                    nativeClick(go);
                    choice = null;
                }
                else if (!editing) return;
                else if (choice != null && choice.gameObject.activeInHierarchy && choice.EquipID == chosenId)
                {
                    Fill(item.Index, chosenId);
                    return;
                }
                pending = editing ? item.Index : -1;
                for (int i = 0; i < Slots; i++) items[i].SelectedFlag = i == item.Index;
            }

            private void Choose(GameObject go)
            {
                if (!editing || !Current()) return;
                choice = (CenterDefineEquipItemCtrl)go.GetComponent(typeof(CenterDefineEquipItemCtrl));
                if (choice.EquipID == 0 || choice.EquipDesc == null) { choice = null; return; }
                chosenId = choice.EquipDesc.wArmID;
                if (pending >= 0)
                {
                    filledByClick = go;
                    fillTime = Time.realtimeSinceStartup;
                    Fill(pending, chosenId);
                }
            }

            private void FillFirstEmpty(GameObject go)
            {
                if (!editing || !Current()) return;
                // NGUI dispatches OnClick before OnDoubleClick.
                if (go == filledByClick && Time.realtimeSinceStartup - fillTime < .35f)
                {
                    filledByClick = null;
                    choice = null;
                    return;
                }
                CenterDefineEquipItemCtrl item = (CenterDefineEquipItemCtrl)go.GetComponent(typeof(CenterDefineEquipItemCtrl));
                if (item.EquipID == 0 || item.EquipDesc == null) return;
                for (int i = 0; i < Slots; i++)
                    if (items[i].EquipID == 0) { Fill(i, item.EquipDesc.wArmID); break; }
            }

            private void FillSlot(int i, uint id)
            {
                // ChangeEquipFromCenter ignores occupied cells. Update the
                // widget if the native list write left its visible ID stale.
                if (i < NativeSlots) Bar.CenterClickChangeHeroEquip(id, i);
                if (items[i].EquipID != id) items[i].ShowContent(i, id);
                items[i].ShowModifyState();
            }

            private void Fill(int i, uint id)
            {
                FillSlot(i, id);
                for (int j = 0; j < Slots; j++) items[j].SelectedFlag = false;
                pending = -1;
                choice = null;
                Count();
            }

            private void Delete(int i, uint id)
            {
                if (!editing || !Current()) return;
                if (i < NativeSlots || i >= Slots || items[i].EquipID != id) return;
                items[i].SetDeleteState(0u);
                if (items[i].SelectedFlag) Messenger.Broadcast("UI_BottomItemDelete");
                items[i].SelectedFlag = false;
                if (pending == i) pending = -1;
                Count();
            }

            private void Save(GameObject go)
            {
                if (!editing || !Current() || Count() == 0) return;
                List<uint> slots = new List<uint>(Slots);
                for (int i = 0; i < Slots; i++) slots.Add(items[i].EquipID);
                SaveBuild(Hero, 1, slots);
                Hero = 0;
                Tick();
            }
        }

        private static GameShopingPanelCtrl _shop;
        private static GameObject _tools, _editor, _putButton;
        private static UILabel _schemeLabel, _editLabel, _putLabel, _tabLabel;
        private static Moba.ArmItem[] _slotIcons;
        private static GameObject[] _slotButtons;
        private static SlotLoad[] _slotLoads;
        private static string _nativeTabText;
        private static Vector4 _fullGrid;
        private static int _shopHero, _shopActorId, _slot;
        private static List<uint> _editing;
        private static UISprite _buyFace, _preOrderFace;
        private static Vector3 _buyPosition;

        // ClearArmDetail in Awake supplies the panel even if the first page is a category.
        // While closed the camera tick does no hierarchy searches or allocations.
        internal static void TickShop()
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (_ownerRefreshPending) RefreshControlledHero();
            if (_shop == null) return;
            if (!_shop.gameObject.activeInHierarchy)
            {
                if (_shopHero != 0) HideShopTools();
                return;
            }
            if (_editing != null && OnAttributePage()) CloseEditor();
            if (_shopHero != 0 && _localRole == _shopHero && _shopActorId == _localActorId) return;
            BattleActor owner = SyncLocalOwnerHeroId();
            if (owner == null || CoreEntry.gameContext.DefineEquipMgr == null) return;
            bool switching = _shopHero != 0;
            if (switching) CloseEditor();
            if (_tools == null) MountShopTools(_shop);
            _shopHero = owner.roleID;
            _shopActorId = owner.ActorId;
            _tools.SetActive(true);
            UpdateSchemeLabel();
            if (switching) RefreshShopBuild();
        }

        private static void HideShopTools()
        {
            if (_preOrderBtnGo != null) _preOrderBtnGo.SetActive(false);
            CloseEditor();
            if (_tools != null)
            {
                LayoutDetailButtons();
                _tools.SetActive(false);
                _tabLabel.text = _nativeTabText;
            }
            _shopActorId = _shopHero = 0;
            _lastSelectedDetailArmId = 0;
        }

        private static void UpdateSchemeLabel()
        {
            int scheme;
            string title = SchemeTitle(_shopHero, out scheme);
            _schemeLabel.text = scheme > 1 ? title : "方案：" + title;
            _tabLabel.text = scheme == 0 ? "推荐" : scheme == 1 ? "自定义" : "大神";
        }

        private static void MountShopTools(GameShopingPanelCtrl shop)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            // main/logic has its origin at the lower right of the 1136 x 640 canvas.
            Transform logic = shop.transform.Find("main/logic");
            Transform tools = logic.Find("WemobaBuildTools");
            _tools = tools != null ? tools.gameObject : NGUITools.AddChild(logic.gameObject);
            _tools.name = "WemobaBuildTools";
            _tools.transform.localPosition = new Vector3(-568f, 320f, 0f);
            _tabLabel = shop.tabList[0].colorText;
            _nativeTabText = _tabLabel.text;
            // Even the glow of equipped slot 6 ends at x=320. Close starts at x=449.
            _schemeLabel = BuildButton(_tools, shop.buyBtn, "WemobaShopScheme", "", 384, 262, 120, OnShopCycle);
            _editLabel = BuildButton(_tools, shop.buyBtn, "WemobaEditBuild", "自定义出装", -503, 222, 118, ToggleEditor);
            _buyFace = (UISprite)shop.buyBtn.GetComponent(typeof(UISprite));
            _buyPosition = shop.buyBtn.transform.localPosition;
            _putLabel = BuildButton(shop.buyBtnCtrl, shop.buyBtn, "WemobaPutArm", "", -68, 0, 78, PutArm);
            _putButton = _putLabel.transform.parent.gameObject;
            _putButton.SetActive(false);
            EnsurePreOrderButton(shop);
        }

        private static void CreateEditor()
        {
            _slotButtons = new GameObject[Slots];
            _slotIcons = new Moba.ArmItem[Slots];
            _slotLoads = new SlotLoad[Slots];
            Transform cached = _tools.transform.Find("WemobaCustomSlots");
            if (cached != null)
            {
                _editor = cached.gameObject;
                for (int i = 0; i < Slots; i++)
                {
                    Transform hit = cached.Find("Slot" + (i + 1));
                    _slotButtons[i] = hit.gameObject;
                    _slotIcons[i] = (Moba.ArmItem)hit.Find("Icon").GetComponent(typeof(Moba.ArmItem));
                }
                return;
            }
            _editor = NGUITools.AddChild(_tools);
            _editor.name = "WemobaCustomSlots";
            _editor.transform.localPosition = new Vector3(-81f, 142f, 0f);
            UISprite source = (UISprite)_shop.transform.Find("main/logic/Main_logic/MainBG").GetComponent(typeof(UISprite));
            UISprite plate = (UISprite)_editor.AddComponent(typeof(UISprite));
            plate.atlas = source.atlas;
            plate.spriteName = source.spriteName;
            plate.SetDimensions(710, 82);
            plate.color = new Color(.04f, .10f, .17f, .98f);
            plate.depth = 20;
            NGUITools.AddWidgetCollider(_editor);
            EditorText(_editor, "点选槽位，再选装备放入", 228, 23, 244);
            BuildButton(_editor, _shop.buyBtn, "Default", "恢复默认", 175, -14, 114, RestoreDefault);
            BuildButton(_editor, _shop.buyBtn, "Close", "关闭", 293, -14, 94, ToggleEditor);
            for (int i = 0; i < Slots; i++)
            {
                GameObject hit = NGUITools.AddChild(_editor);
                hit.name = "Slot" + (i + 1);
                hit.transform.localPosition = new Vector3(-330 + i * 44, 0, 0);
                UIWidget widget = (UIWidget)hit.AddComponent(typeof(UIWidget));
                widget.SetDimensions(44, 76);
                widget.depth = 34;
                NGUITools.AddWidgetCollider(hit);
                UIEventListener.Get(hit).onClick = SelectSlot;
                _slotButtons[i] = hit;
                GameObject icon = NGUITools.AddChild(hit, _shop.armShowList[0].gameObject);
                icon.name = "Icon";
                icon.transform.localPosition = new Vector3(0, 8, 0);
                icon.transform.localScale = new Vector3(.43f, .43f, 1f);
                Collider originalHit = (Collider)icon.GetComponent(typeof(Collider));
                if (originalHit != null) originalHit.enabled = false;
                Moba.ArmItem item = (Moba.ArmItem)icon.GetComponent(typeof(Moba.ArmItem));
                item.SetHandler(null);
                item.Icon.depth = 25;
                item.Kuang.depth = 26;
                item.glow.SetDimensions(100, 100);
                item.glow.depth = 27;
                ((UISprite)icon.transform.Find("di").GetComponent(typeof(UISprite))).depth = 24;
                icon.SetActive(true);
                _slotIcons[i] = item;
                EditorText(hit, (i + 1).ToString(), 0, -27, 30);
            }
        }

        private static void EditorText(GameObject parent, string value, int x, int y, int width)
        {
            GameObject go = NGUITools.AddChild(parent, _shop.comitBtnText.gameObject);
            go.transform.localPosition = new Vector3(x, y, 0f);
            UILabel label = (UILabel)go.GetComponent(typeof(UILabel));
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.SetDimensions(width, 26);
            label.fontSize = 18;
            label.depth = 32;
            label.effectStyle = UILabel.Effect.Outline;
            label.effectColor = Color.black;
            label.text = value;
        }

        private static bool OnAttributePage()
        {
            return _shop.tabType == 6 || (_shop.AttrList != null && _shop.AttrList.activeSelf);
        }

        private static void ToggleEditor(GameObject go)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (_editing != null)
            {
                CloseEditor();
                return;
            }
            if (SyncLocalOwnerHeroId() == null || _shopHero != _localRole || _shopActorId != _localActorId) return;
            if (OnAttributePage())
                _shop.SelectTab(GameShopingPanelCtrl.TabType.Recommend, GameShopingPanelCtrl.SelectTabReason.ChangePage);
            if (_shop.armShowList == null || _shop.armShowList.Length == 0 || _shop.armShowList[0] == null) return;
            if (_editor == null) CreateEditor();
            _editing = UserSlots(_shopHero);
            _slot = 0;
            for (int i = 0; i < Slots; i++)
            {
                UpdateSlotIcon(i);
                if (_editing[_slot] != 0 && _editing[i] == 0) _slot = i;
            }
            _editor.SetActive(true);
            _editLabel.text = "收起出装";
            // Reserve the top 110 units of the scroll viewport, keeping its bottom fixed.
            UIPanel panel = _shop.itemPanelView.panel;
            _fullGrid = panel.baseClipRegion;
            panel.baseClipRegion = new Vector4(_fullGrid.x, _fullGrid.y - 55, _fullGrid.z, _fullGrid.w - 110);
            _shop.itemPanelView.ResetPosition();
            HighlightSlot();
        }

        private static void CloseEditor()
        {
            if (_editing == null) return;
            _editing = null;
            _slot = 0;
            _editor.SetActive(false);
            _editLabel.text = "自定义出装";
            _shop.itemPanelView.panel.baseClipRegion = _fullGrid;
            _shop.itemPanelView.ResetPosition();
            LayoutDetailButtons();
        }

        // The request object itself is the generation token, including A -> B -> A and panel reuse.
        private sealed class SlotLoad
        {
            internal int Index;
            internal uint ArmId;

            internal void Loaded(Texture texture)
            {
                if (_editing == null || _slotLoads == null || _slotLoads[Index] != this) return;
                Moba.ArmItem item = _slotIcons[Index];
                if (item == null || item.itemId != ArmId || item.Icon == null) return;
                item.Icon.mainTexture = texture;
                item.Icon.enabled = true;
            }
        }

        private static void UpdateSlotIcon(int index)
        {
            PVPShopDesc good = FindGood(ShopMap(), _editing[index], true);
            Moba.ArmItem item = _slotIcons[index];
            _slotLoads[index] = null;
            item.Disable();
            item.Icon.mainTexture = null;
            item.itemId = good == null ? 0u : good.wArmID;
            if (item.itemId == 0u) return;
            string border = ArmDataBase.GetWareBorderName(item.itemId);
            if (!string.IsNullOrEmpty(border)) item.Kuang.spriteName = border;
            SlotLoad load = new SlotLoad();
            load.Index = index;
            load.ArmId = item.itemId;
            _slotLoads[index] = load;
            ItemResMgr.LoadItemRes(ArmDataBase.GetWareIcon(load.ArmId), load.Loaded, null, true);
        }

        private static void SelectSlot(GameObject go)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            for (int i = 0; i < Slots; i++)
                if (_slotButtons[i] == go) _slot = i;
            HighlightSlot();
        }

        private static void HighlightSlot()
        {
            for (int i = 0; i < Slots; i++) _slotIcons[i].glow.enabled = i == _slot;
            _putLabel.text = "放入槽" + (_slot + 1);
            LayoutDetailButtons();
        }

        private static bool SelectedGood()
        {
            return _lastSelectedDetailArmId != 0 && _shop.selHandler.selArmItem == null &&
                _shop.selHandler.GetSelShopItemType() == 0 &&
                _shop.selHandler.GetSelShopItemId() == _lastSelectedDetailArmId;
        }

        private static void LayoutDetailButtons()
        {
            if (_tools == null) return;
            bool put = _editing != null && SelectedGood();
            _putButton.SetActive(put);
            bool pre = _preOrderBtnGo != null && _preOrderBtnGo.activeSelf;
            // Keep all actions below SellPrice (y=-216), on the native y=-262 row.
            int dx = put ? 96 : pre ? 76 : 0;
            _buyFace.transform.localPosition = _buyPosition + new Vector3(dx, 0, 0);
            _buyFace.SetDimensions(put ? 78 : pre ? 116 : 146, 56);
            NGUITools.UpdateWidgetCollider(_shop.buyBtn);
            if (!pre) return;
            _preOrderBtnGo.transform.localPosition = new Vector3(put ? 14 : -48, 0, 0);
            _preOrderFace.SetDimensions(put ? 78 : 116, 44);
            _preOrderBtnLbl.width = put ? 70 : 104;
            NGUITools.UpdateWidgetCollider(_preOrderBtnGo);
        }

        private static void PutArm(GameObject go)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (SyncLocalOwnerHeroId() == null || _editing == null || !SelectedGood() ||
                _localRole != _shopHero || _shopActorId != _localActorId) return;
            PVPShopDesc item = FindGood(ShopMap(), _lastSelectedDetailArmId, false);
            if (item == null) return;
            _editing[_slot] = item.wCustomArmID;
            SaveBuild(_shopHero, 1, _editing);
            UpdateSlotIcon(_slot);
            _slot = (_slot + 1) % Slots;
            HighlightSlot();
            RefreshShopBuild();
        }

        private static void RestoreDefault(GameObject go)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (SyncLocalOwnerHeroId() == null || _shopHero != _localRole || _shopActorId != _localActorId) return;
            CloseEditor();
            SaveBuild(_shopHero, 0, DefaultSlots(_shopHero));
            RefreshShopBuild();
        }

        private static void OnShopCycle(GameObject go)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (SyncLocalOwnerHeroId() == null || _shopHero != _localRole || _shopActorId != _localActorId) return;
            CloseEditor();
            CycleBuild(_shopHero);
            RefreshShopBuild();
        }

        private static void RefreshShopBuild()
        {
            // Deselect before rebuilding. The object in a grid cell can now
            // represent a different item. Keep the editor open across replacements.
            if (_editing != null) _shop.selHandler.ClearSelShopItem();
            else LanHooks.ClearShopSelectionAndDetail(_shop);
            UpdateSchemeLabel();
            _shop.UpdateShopList();
            RefreshPreOrderGridMarkers(_shop);
            if (_shop.tabList[0].selected) _shop.itemPanelView.ResetPosition();
            ForceRefreshLocalQuickItems();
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
            get { return WemobaLanSession.IsOfficialRankedMatch() ? 0u : _inBattlePreOrderArmId; }
        }

        private static void ReleaseShop()
        {
            if (_shop != null) HideShopTools();
            _shop = _preOrderOwnerShop = null;
            _tools = _editor = _putButton = _preOrderBtnGo = null;
            _schemeLabel = _editLabel = _putLabel = _tabLabel = _preOrderBtnLbl = null;
            _buyFace = _preOrderFace = null;
            _nativeTabText = null;
            _slotButtons = null;
            _slotIcons = null;
            _slotLoads = null;
            _editing = null;
            _shopActorId = _shopHero = _slot = 0;
            _lastSelectedDetailArmId = 0;
        }

        public static void ResetInBattlePreOrder()
        {
            ReleaseShop();
            ReleaseLobby();
            Delegate chain;
            if (_saveListeners != null && Messenger.eventTable.TryGetValue(SaveEvent, out chain))
            {
                Messenger.eventTable[SaveEvent] = Delegate.Remove(chain, NativeSave);
                Messenger.OnListenerRemoved(SaveEvent);
            }
            _saveListeners = null;
            _experts.Clear();
            _expertHero = 0;
            InjectedHunt.Clear();
            _localActor = null;
            _localActorId = 0;
            _ownerRefreshPending = false;
            _localRole = 0;
            _goodsMap = 0;
            _goods = null;
            _inBattlePreOrderArmId = 0u;
            _inBattlePreOrderTargetCount = 0u;
            _lastSelectedDetailArmId = 0u;
            _suppressPreOrderInShopRecommendPage = false;
        }

        public static void BeginShopRecommendPageScope()
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            TickShop();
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
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (boughtArmId == 0u || _inBattlePreOrderArmId == 0u)
            {
                return;
            }
            CheckPreOrderCompletedAndSyncOwnerId();
        }

        internal static void OnLocalArmSold()
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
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
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            BattleActor owner = SyncLocalOwnerHeroId();
            if (owner == null || CoreEntry.gameContext.battleInfo == null || _inBattlePreOrderArmId == 0u) return;
            int objId = owner.actorInfo.behavior != null ? owner.actorInfo.behavior.objID : owner.ActorId;
            uint targetId = _inBattlePreOrderArmId;
            if (!CompletePreOrderIfReady(objId)) return;
            string armName = ArmDataBase.GetWareName(targetId);
            ForceRefreshLocalQuickItems();
            TipsMgr.ShowTransParentTips(
                "预购装备已合成" + (string.IsNullOrEmpty(armName) ? "" : ("：" + armName)),
                new Color(1f, 0.84f, 0.2f), new Vector3(0f, -150f, 0f), 1.6f, string.Empty);
        }

        public static void OnShopListStatusUpdated(GameShopingPanelCtrl shop)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            TickShop();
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
            MobaGameHeroInfo heroInfo = (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null)
                ? CoreEntry.uiMgr.DataRoot.gameHeroInfo : null;
            if (heroInfo != null && heroInfo.armRecommendRule != null)
            {
                heroInfo.armRecommendRule.bQuickItemsReady = false;
                heroInfo.ForceUpdateQuickItems();
            }
        }

        /// <summary>
        /// Injects pre-ordered target at slot 0 ONLY for ArmRecommendRule quick-buy calculation,
        /// never polluting the shop Recommend tab grid or inserting duplicate icons.
        /// </summary>
        public static List<PVPShopRecommendDesc> ApplyPreOrderToCustomRecommendList(List<PVPShopRecommendDesc> list)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return list;
            if (BattleUitls.CurrentBattle == null || CoreEntry.gameContext == null ||
                CoreEntry.gameContext.battleInfo == null || CoreEntry.gameContext.DefineEquipMgr == null) return list;
            BattleActor owner = SyncLocalOwnerHeroId();
            if (owner == null) return list;
            int map = ShopMap();
            list = LocalTargets(owner, map);
            if (_suppressPreOrderInShopRecommendPage || _inBattlePreOrderArmId == 0u) return list;

            int objId = owner.actorInfo.behavior != null ? owner.actorInfo.behavior.objID : owner.ActorId;
            if (CompletePreOrderIfReady(objId)) return list;
            if (IsJungleKnifeArm(_inBattlePreOrderArmId) && !HasSmiteSkill(owner.actorInfo))
            {
                _inBattlePreOrderArmId = 0u;
                _inBattlePreOrderTargetCount = 0u;
                return list;
            }

            // LocalTargets owns these rows. Never edit native recommendation table entries.
            PVPShopRecommendDesc pre = new PVPShopRecommendDesc();
            pre.wArmID = (ushort)_inBattlePreOrderArmId;
            pre.bQuickBuy = 1;
            pre.bRecommendType = 1;
            pre.bListID_X = 3;
            pre.iMapID = map;
            pre.wHeroID = (ushort)owner.roleID;
            // Move one matching slot to the front. Repeated purchases have distinct ordinals.
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].wArmID != pre.wArmID) continue;
                list.RemoveAt(i);
                break;
            }
            list.Insert(0, pre);
            for (int i = 0; i < list.Count; i++) list[i].bListID_Y = (byte)(i + 1);
            return list;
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
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (playerId != _localActorId || rule == null || _inBattlePreOrderArmId == 0u || !rule.m_useCustomRecommend ||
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
            if (WemobaLanSession.IsOfficialRankedMatch()) return false;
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
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (shop == null || armId == 0u)
            {
                return;
            }
            TickShop();
            _lastSelectedDetailArmId = armId;
            CheckPreOrderCompletedAndSyncOwnerId();
            UpdateDetailRecipeText(shop, armId);
            RefreshPreOrderButtonUI(shop, armId);
        }

        // SelectTab runs on every OnShow, including panels retained after the previous match.
        internal static void BindShop(GameShopingPanelCtrl shop)
        {
            if (WemobaLanSession.IsOfficialRankedMatch() || shop == null || shop == _shop ||
                !shop.gameObject.activeInHierarchy) return;
            ReleaseShop();
            _shop = shop;
        }

        public static void OnPostClearArmDetail(GameShopingPanelCtrl shop)
        {
            if (WemobaLanSession.IsOfficialRankedMatch() || shop == null) return;
            BindShop(shop);
            if (_shop != shop) return;
            _lastSelectedDetailArmId = 0u;
            if (_preOrderBtnGo != null) _preOrderBtnGo.SetActive(false);
            // During a page transition deSelectShopItem clears details before
            // InterceptClearSelShopItem releases lstSelShopItem. Preserve the slot.
            if (!shop.gameObject.activeInHierarchy) HideShopTools();
            else if (_editing != null && shop.selHandler.lstSelShopItem == null) CloseEditor();
            LayoutDetailButtons();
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
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (_preOrderBtnGo != null && _preOrderOwnerShop == shop) return;
            _preOrderOwnerShop = shop;
            _preOrderBtnLbl = BuildButton(shop.buyBtnCtrl, shop.buyBtn, "WemobaPreOrderBtn",
                "预购", -48, 0, 116, OnClickPreOrderButton);
            _preOrderBtnGo = _preOrderBtnLbl.transform.parent.gameObject;
            _preOrderFace = (UISprite)_preOrderBtnGo.GetComponent(typeof(UISprite));
            _preOrderBtnGo.SetActive(false);
        }

        /// <summary>
        /// Uses selHandler.selShopItem / selArmItem directly instead of shop.opType (which official
        /// GameShopingPanelCtrl assigns AFTER InitArmDetail returns), fixing first-click missing button.
        /// </summary>
        private static void RefreshPreOrderButtonUI(GameShopingPanelCtrl shop, uint armId)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (shop == null || shop != _shop || _shopHero == 0) return;
            bool show = armId == _lastSelectedDetailArmId && SelectedGood();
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
            if (show)
            {
                _preOrderBtnLbl.text = (_inBattlePreOrderArmId == armId) ? "[ffd700]取消预购[-]" : "预购";
            }
            if (_preOrderBtnGo != null) _preOrderBtnGo.SetActive(show);
            LayoutDetailButtons();
        }

        private static void OnClickPreOrderButton(GameObject go)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            BattleActor owner = SyncLocalOwnerHeroId();
            if (owner == null || owner.ActorId != _shopActorId || go != _preOrderBtnGo ||
                _preOrderOwnerShop == null || _lastSelectedDetailArmId == 0u)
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
    }
}
