using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using MAMI;
using Moba;
using MOBAProtocol;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Standalone offline/local persistence store for currencies, owned skins,
    /// owned heroes, bag item deltas, daily dianjin/energy/chest counters.
    /// Zero third-party dependencies. Compatible with Unity 4.7 / Mono 2.0.
    /// </summary>
    public static class LocalShopState
    {
        private const string SaveFileName = "wemoba_local_shop.dat";
        private static bool _loaded = false;

        // 6 persistent currencies synced into BagCache.BagData
        public static ulong Money = 500000UL;            // 金币 ullMoney
        public static ulong Diamond = 50000UL;           // 钻石 ullDiamond
        public static ulong PvpMoney = 20000UL;          // PVP币 ullPvpMoney
        public static ulong ChallengeMoney = 20000UL;    // 挑战币 ullChallengeMoney
        public static ulong AsyncArenaScore = 20000UL;   // 竞技场积分 ullAsyncArenaScore
        public static ulong LeagueMoney = 20000UL;       // 公会币 ullLeagueMoney

        // Persistent unlocks & counters
        public static readonly HashSet<int> OwnedSkins = new HashSet<int>();
        public static readonly HashSet<int> OwnedHeroes = new HashSet<int>();
        public static readonly Dictionary<uint, int> WareDeltas = new Dictionary<uint, int>();

        public static uint Energy = 120U;
        public static uint BuyEnergyCount = 0U;
        public static uint DianJinCount = 0U;
        public static uint ShopRefreshCount = 0U;
        public static uint ChestDrawTotal = 0U;
        public static uint ChestDailyDraw = 0U;

        private static string SavePath
        {
            get
            {
                try
                {
                    return Path.Combine(Application.persistentDataPath, SaveFileName);
                }
                catch
                {
                    return SaveFileName;
                }
            }
        }

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string path = SavePath;
                if (!File.Exists(path))
                {
                    SeedFromBagIfAvailable();
                    Save();
                    return;
                }

                List<string> lineList = new List<string>();
                using (StreamReader sr = new StreamReader(path, Encoding.UTF8))
                {
                    string l;
                    while ((l = sr.ReadLine()) != null) lineList.Add(l);
                }
                for (int i = 0; i < lineList.Count; i++)
                {
                    string line = lineList[i];
                    if (string.IsNullOrEmpty(line)) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();

                    switch (key)
                    {
                        case "money": ParseUlong(val, ref Money); break;
                        case "diamond": ParseUlong(val, ref Diamond); break;
                        case "pvp_money": ParseUlong(val, ref PvpMoney); break;
                        case "challenge_money": ParseUlong(val, ref ChallengeMoney); break;
                        case "arena_score": ParseUlong(val, ref AsyncArenaScore); break;
                        case "league_money": ParseUlong(val, ref LeagueMoney); break;
                        case "energy": ParseUint(val, ref Energy); break;
                        case "buy_energy_count": ParseUint(val, ref BuyEnergyCount); break;
                        case "dianjin_count": ParseUint(val, ref DianJinCount); break;
                        case "shop_refresh_count": ParseUint(val, ref ShopRefreshCount); break;
                        case "chest_draw_total": ParseUint(val, ref ChestDrawTotal); break;
                        case "chest_daily_draw": ParseUint(val, ref ChestDailyDraw); break;
                        case "owned_skins": ParseIntSet(val, OwnedSkins); break;
                        case "owned_heroes": ParseIntSet(val, OwnedHeroes); break;
                        case "ware_deltas": ParseWareDeltas(val, WareDeltas); break;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalShop] Load failed: " + ex.Message);
            }
            ApplyToBagData();
        }

        private static void SeedFromBagIfAvailable()
        {
            try
            {
                BagCS bag = BagCache.BagData;
                if (bag == null) return;
                if (bag.ullMoney > Money) Money = bag.ullMoney;
                if (bag.ullDiamond > Diamond) Diamond = bag.ullDiamond;
                if (bag.ullPvpMoney > PvpMoney) PvpMoney = bag.ullPvpMoney;
                if (bag.ullChallengeMoney > ChallengeMoney) ChallengeMoney = bag.ullChallengeMoney;
                if (bag.ullAsyncArenaScore > AsyncArenaScore) AsyncArenaScore = bag.ullAsyncArenaScore;
                if (bag.ullLeagueMoney > LeagueMoney) LeagueMoney = bag.ullLeagueMoney;
            }
            catch
            {
            }
        }

        public static void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder(512);
                sb.Append("money=").Append(Money).Append('\n');
                sb.Append("diamond=").Append(Diamond).Append('\n');
                sb.Append("pvp_money=").Append(PvpMoney).Append('\n');
                sb.Append("challenge_money=").Append(ChallengeMoney).Append('\n');
                sb.Append("arena_score=").Append(AsyncArenaScore).Append('\n');
                sb.Append("league_money=").Append(LeagueMoney).Append('\n');
                sb.Append("energy=").Append(Energy).Append('\n');
                sb.Append("buy_energy_count=").Append(BuyEnergyCount).Append('\n');
                sb.Append("dianjin_count=").Append(DianJinCount).Append('\n');
                sb.Append("shop_refresh_count=").Append(ShopRefreshCount).Append('\n');
                sb.Append("chest_draw_total=").Append(ChestDrawTotal).Append('\n');
                sb.Append("chest_daily_draw=").Append(ChestDailyDraw).Append('\n');

                sb.Append("owned_skins=");
                AppendIntSet(sb, OwnedSkins);
                sb.Append('\n');

                sb.Append("owned_heroes=");
                AppendIntSet(sb, OwnedHeroes);
                sb.Append('\n');

                sb.Append("ware_deltas=");
                bool first = true;
                foreach (KeyValuePair<uint, int> kv in WareDeltas)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(kv.Key).Append(':').Append(kv.Value);
                }
                sb.Append('\n');

                using (StreamWriter sw = new StreamWriter(SavePath, false, Encoding.UTF8))
                {
                    sw.Write(sb.ToString());
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalShop] Save failed: " + ex.Message);
            }
        }

        public static void ApplyToBagData()
        {
            try
            {
                BagCS bag = BagCache.BagData;
                if (bag == null) return;
                bag.ullMoney = Money;
                bag.ullDiamond = Diamond;
                bag.ullPvpMoney = PvpMoney;
                bag.ullChallengeMoney = ChallengeMoney;
                bag.ullAsyncArenaScore = AsyncArenaScore;
                bag.ullLeagueMoney = LeagueMoney;
            }
            catch
            {
            }
        }

        public static ulong GetCurrency(byte moneyType)
        {
            EnsureLoaded();
            switch (moneyType)
            {
                case 1: return Money;           // EN_MONEYTYPE_MONEY
                case 2: return Diamond;         // EN_MONEYTYPE_DIAMOND
                case 3: return PvpMoney;        // EN_MONEYTYPE_PVP
                case 4: return ChallengeMoney;  // EN_MONEYTYPE_CHALLENGE
                case 6: return AsyncArenaScore; // EN_MONEYTYPE_ASYNCARENASCORE
                case 7: return LeagueMoney;     // EN_MONEYTYPE_LEAGUE
                default: return Diamond;
            }
        }

        public static bool TrySpendCurrency(byte moneyType, ulong amount)
        {
            EnsureLoaded();
            if (amount == 0UL) return true;
            switch (moneyType)
            {
                case 1:
                    if (Money < amount) return false;
                    Money -= amount;
                    break;
                case 2:
                    if (Diamond < amount) return false;
                    Diamond -= amount;
                    break;
                case 3:
                    if (PvpMoney < amount) return false;
                    PvpMoney -= amount;
                    break;
                case 4:
                    if (ChallengeMoney < amount) return false;
                    ChallengeMoney -= amount;
                    break;
                case 6:
                    if (AsyncArenaScore < amount) return false;
                    AsyncArenaScore -= amount;
                    break;
                case 7:
                    if (LeagueMoney < amount) return false;
                    LeagueMoney -= amount;
                    break;
                default:
                    if (Diamond < amount) return false;
                    Diamond -= amount;
                    break;
            }
            ApplyToBagData();
            Save();
            BroadcastSimple("UIEvent_BagItemUpdate_MoneyChanged");
            return true;
        }

        public static void AddCurrency(byte moneyType, ulong amount)
        {
            EnsureLoaded();
            if (amount == 0UL) return;
            switch (moneyType)
            {
                case 1: Money += amount; break;
                case 2: Diamond += amount; break;
                case 3: PvpMoney += amount; break;
                case 4: ChallengeMoney += amount; break;
                case 6: AsyncArenaScore += amount; break;
                case 7: LeagueMoney += amount; break;
                default: Diamond += amount; break;
            }
            ApplyToBagData();
            Save();
            BroadcastSimple("UIEvent_BagItemUpdate_MoneyChanged");
        }

        public static bool HasOwnedSkin(int skinId)
        {
            EnsureLoaded();
            return skinId > 0 && OwnedSkins.Contains(skinId);
        }

        public static void MarkSkinOwned(int skinId)
        {
            EnsureLoaded();
            if (skinId <= 0) return;
            OwnedSkins.Add(skinId);
            Save();
        }

        public static bool HasOwnedHero(int heroId)
        {
            EnsureLoaded();
            return heroId > 0 && OwnedHeroes.Contains(heroId);
        }

        public static void MarkHeroOwned(int heroId)
        {
            EnsureLoaded();
            if (heroId <= 0) return;
            OwnedHeroes.Add(heroId);
            Save();
        }

        public static void AddWare(uint wareId, int delta)
        {
            EnsureLoaded();
            if (wareId == 0U || delta == 0) return;
            int prev = 0;
            WareDeltas.TryGetValue(wareId, out prev);
            int next = prev + delta;
            if (next < 0) next = 0;
            WareDeltas[wareId] = next;

            try
            {
                WareOneCS existing = BagCache.GetBagWareOneCS(wareId);
                int baseNum = existing != null ? (int)existing.wNum : 0;
                int finalNum = baseNum + delta;
                if (finalNum < 0) finalNum = 0;
                if (finalNum > 65535) finalNum = 65535;
                WareOneCS updated = existing != null ? existing : new WareOneCS();
                updated.dwID = wareId;
                updated.wNum = (ushort)finalNum;
                BagCache.UpdateWareCache(0, updated);
            }
            catch
            {
            }

            Save();
            BroadcastSimple("UIEvent_BagItemUpdate_ItemChanged");
        }

        /// <summary>
        /// Uses non-generic Messenger.Broadcast(string) directly (zero MethodSpec).
        /// </summary>
        public static void BroadcastSimple(string eventName)
        {
            try
            {
                Messenger.Broadcast(eventName);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Invokes Messenger.Broadcast&lt;T&gt;(string, T) via reflection so this assembly
        /// emits ZERO cross-module generic MethodSpec tokens (Unity 4.7 Mono 2.0 safe).
        /// </summary>
        public static void BroadcastTyped(string eventName, object payload)
        {
            if (string.IsNullOrEmpty(eventName) || payload == null) return;
            try
            {
                Type msgType = typeof(Messenger);
                MethodInfo[] methods = msgType.GetMethods(BindingFlags.Public | BindingFlags.Static);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo mi = methods[i];
                    if (mi.Name != "Broadcast" || !mi.IsGenericMethodDefinition) continue;
                    Type[] gargs = mi.GetGenericArguments();
                    ParameterInfo[] parms = mi.GetParameters();
                    if (gargs.Length == 1 && parms.Length == 2)
                    {
                        MethodInfo closed = mi.MakeGenericMethod(new Type[] { payload.GetType() });
                        closed.Invoke(null, new object[] { eventName, payload });
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalShop] BroadcastTyped(" + eventName + ") failed: " + ex.Message);
            }
        }

        private static void ParseUlong(string s, ref ulong target)
        {
            ulong v;
            if (ulong.TryParse(s, out v)) target = v;
        }

        private static void ParseUint(string s, ref uint target)
        {
            uint v;
            if (uint.TryParse(s, out v)) target = v;
        }

        private static void ParseIntSet(string s, HashSet<int> set)
        {
            if (string.IsNullOrEmpty(s)) return;
            string[] parts = s.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                int v;
                if (int.TryParse(parts[i].Trim(), out v) && v > 0) set.Add(v);
            }
        }

        private static void AppendIntSet(StringBuilder sb, HashSet<int> set)
        {
            bool first = true;
            foreach (int v in set)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(v);
            }
        }

        private static void ParseWareDeltas(string s, Dictionary<uint, int> map)
        {
            if (string.IsNullOrEmpty(s)) return;
            string[] parts = s.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                string item = parts[i].Trim();
                int colon = item.IndexOf(':');
                if (colon <= 0) continue;
                uint id;
                int delta;
                if (uint.TryParse(item.Substring(0, colon), out id) &&
                    int.TryParse(item.Substring(colon + 1), out delta) &&
                    id > 0U)
                {
                    map[id] = delta;
                }
            }
        }
    }

    /// <summary>
    /// Complete offline/local shop, skin store, treasure chest lottery,
    /// top-bar quick currency refill, and hero shard compose handlers.
    /// Every public method is non-generic static for safe IL hooking via LanHooks.
    /// </summary>
    public static class WemobaLocalShop
    {
        private const int SkinShopId = 4;
        private const int MallShopId = 3;
        private const uint DiamondQuickRefillAmount = 10000U;
        private const uint EnergyRefillCostDiamond = 50U;
        private const uint EnergyRefillAmount = 120U;
        private const uint ShopRefreshCost = 20U;

        private static int NextInt(int maxExclusive)
        {
            return maxExclusive <= 1 ? 0 : UnityEngine.Random.Range(0, maxExclusive);
        }

        private static void Toast(string msg)
        {
            try
            {
                TipsMgr.ShowSysTips(msg, null, string.Empty, 2.0f);
            }
            catch
            {
                Debug.Log("[WemobaLocalShop] " + msg);
            }
        }

        private static byte DefaultMoneyTypeForShop(byte shopId)
        {
            switch (shopId)
            {
                case 2: return 3; // PVP coin
                case 5: return 4; // Challenge coin
                case 6: return 6; // Async arena score
                case 7: return 7; // League coin
                default: return 1; // Gold
            }
        }

        // ---------------- 1. 综合商城 + 大商城 + 出售 ----------------

        public static bool InterceptShopListReq(byte shopId)
        {
            LocalShopState.EnsureLoaded();
            if (shopId == SkinShopId)
            {
                PopulateLocalSkinShopList();
                return true;
            }

            CSRefreshShopListRes res = BuildLocalShopListRes(shopId);
            LocalShopState.BroadcastTyped("UIEvent_BackShopList_Res", res);
            return true;
        }

        public static bool InterceptShopRefreshReq(byte shopId)
        {
            LocalShopState.EnsureLoaded();
            byte moneyType = DefaultMoneyTypeForShop(shopId);
            if (!LocalShopState.TrySpendCurrency(moneyType, ShopRefreshCost))
            {
                Toast("货币不足，无法刷新商店");
                return true;
            }
            LocalShopState.ShopRefreshCount++;
            LocalShopState.Save();

            if (shopId == SkinShopId)
            {
                PopulateLocalSkinShopList();
                return true;
            }

            CSRefreshShopListRes res = BuildLocalShopListRes(shopId);
            LocalShopState.BroadcastTyped("UIEvent_BackRefreshShopList_Res", res);
            return true;
        }

        private static CSRefreshShopListRes BuildLocalShopListRes(byte shopId)
        {
            CSRefreshShopListRes res = new CSRefreshShopListRes();
            res.bShopID = shopId;
            res.wRefreshCount = (ushort)Math.Min(LocalShopState.ShopRefreshCount, 65535U);
            res.dwLastRefreshTime = (uint)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;

            List<CSShopListOne> items = new List<CSShopListOne>();
            byte defaultMoney = DefaultMoneyTypeForShop(shopId);

            try
            {
                Dictionary<uint, WareDescCompress> cfg = BagCache.WareConfigList;
                if (cfg != null && cfg.Count > 0)
                {
                    List<uint> keys = new List<uint>(cfg.Keys);
                    int targetCount = Math.Min(8, keys.Count);
                    for (int i = 0; i < targetCount; i++)
                    {
                        int pickIdx = NextInt(keys.Count);
                        uint wareId = keys[pickIdx];
                        WareDescCompress desc = cfg[wareId];
                        keys.RemoveAt(pickIdx);

                        uint price = desc.dwMoneyPrice > 0U ? desc.dwMoneyPrice
                            : (desc.dwDiamondPrice > 0U ? desc.dwDiamondPrice : 100U);
                        byte mType = desc.dwMoneyPrice > 0U ? (byte)1
                            : (desc.dwDiamondPrice > 0U ? (byte)2 : defaultMoney);

                        CSShopListOne one = new CSShopListOne();
                        one.dwWareID = wareId;
                        one.bWareType = desc.bType;
                        one.wNum = 1;
                        one.bMoneyType = mType;
                        one.dwMoneyValue = price;
                        one.bIsSell = 0;
                        items.Add(one);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalShop] BuildLocalShopListRes warning: " + ex.Message);
            }

            res.bListNum = (byte)items.Count;
            res.astShopList = items.ToArray();
            return res;
        }

        public static bool InterceptBuyWareReq(
            ushort wShopID,
            ushort wBuyID,
            uint dwWareID,
            ushort wWareNum,
            byte bCheckMoneyType,
            uint dwCheckMoneyValue,
            byte bWareType)
        {
            LocalShopState.EnsureLoaded();
            if (wShopID == SkinShopId)
            {
                return InterceptBuySkin(dwWareID != 0U ? dwWareID : (uint)wBuyID);
            }

            ulong totalCost = (ulong)dwCheckMoneyValue;
            if (!LocalShopState.TrySpendCurrency(bCheckMoneyType, totalCost))
            {
                Toast("货币不足，无法购买");
                return true;
            }

            LocalShopState.AddWare(dwWareID, wWareNum > 0 ? (int)wWareNum : 1);

            CSBuyWareRes res = new CSBuyWareRes();
            res.stReq = new CSBuyWareReq();
            res.stReq.wShopID = wShopID;
            res.stReq.wBuyID = wBuyID;
            res.stReq.stCheck = new TradeCheckOne();
            res.stReq.stCheck.dwWareID = dwWareID;
            res.stReq.stCheck.wWareNum = wWareNum;
            res.stReq.stCheck.bCheckMoneyType = bCheckMoneyType;
            res.stReq.stCheck.dwCheckMoneyValue = dwCheckMoneyValue;
            res.stReq.stCheck.bWareType = bWareType;

            LocalShopState.BroadcastTyped("UIEvent_BuyWare_BackRes", res);
            Toast("购买成功");
            return true;
        }

        public static bool InterceptMallBuyWareItemReq(
            int shopType,
            uint id,
            uint buyId,
            uint wareId,
            int wareNum,
            int moneyType,
            uint totalPrice)
        {
            LocalShopState.EnsureLoaded();
            byte mType = (byte)moneyType;
            if (!LocalShopState.TrySpendCurrency(mType, totalPrice))
            {
                Toast("货币不足，无法购买");
                return true;
            }

            if (wareId > 0U)
            {
                LocalShopState.AddWare(wareId, wareNum > 0 ? wareNum : 1);
            }

            CSShopMallBuyWareRes res = new CSShopMallBuyWareRes();
            res.stShopMallOne = new ShopMallOneCS();
            res.stShopMallOne.dwID = id;
            res.stShopMallOne.dwGoodsID = buyId;
            res.stShopMallOne.dwPrice = totalPrice;
            res.stShopMallOne.bMoneyType = mType;
            res.stShopMallOne.wRemaindLimitCount = 999;

            LocalShopState.BroadcastTyped("UI_BuyWareItemResponse", res);
            LocalShopState.BroadcastSimple("UIEvent_BagItemUpdate_MoneyChanged");
            LocalShopState.BroadcastSimple("UIEvent_BagItemUpdate_ItemChanged");
            Toast("购买成功");
            return true;
        }

        public static bool InterceptSellItem(ushort wSellWareNum, TradeCheckOne[] astSellWareList)
        {
            LocalShopState.EnsureLoaded();
            ulong earnedGold = 0UL;
            if (astSellWareList != null)
            {
                int count = Math.Min((int)wSellWareNum, astSellWareList.Length);
                for (int i = 0; i < count; i++)
                {
                    TradeCheckOne item = astSellWareList[i];
                    if (item == null || item.dwWareID == 0U || item.wWareNum == 0) continue;
                    LocalShopState.AddWare(item.dwWareID, -(int)item.wWareNum);
                    uint unitPrice = item.dwCheckMoneyValue > 0U ? item.dwCheckMoneyValue : 50U;
                    earnedGold += (ulong)unitPrice * (ulong)item.wWareNum;
                }
            }
            if (earnedGold > 0UL)
            {
                LocalShopState.AddCurrency(1, earnedGold);
                Toast("出售成功，获得金币 +" + earnedGold);
            }
            return true;
        }

        // ---------------- 2. 皮肤商店与永久拥有 ----------------

        private static void PopulateLocalSkinShopList()
        {
            try
            {
                List<CSSkinShopListOne> list = new List<CSSkinShopListOne>();
                int seq = 0;
                for (int skinId = 1; skinId <= 200; skinId++)
                {
                    int heroId = HeroSkinMgr.GetHeroIdBySkinId(skinId);
                    if (heroId <= 0) continue;
                    CSSkinShopListOne one = new CSSkinShopListOne();
                    one.dwSkinID = (uint)skinId;
                    one.dwWareID = (uint)skinId;
                    one.dwWareCount = 1U;
                    one.bColor = 2;
                    one.iSequence = seq++;
                    list.Add(one);
                    if (list.Count >= 48) break;
                }

                // Update active SkinShopMgr instance if discoverable via reflection
                FieldInfo listField = typeof(SkinShopMgr).GetField("SkinShopList", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo instProp = typeof(SkinShopMgr).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                if (listField != null && instProp != null)
                {
                    object inst = instProp.GetValue(null, null);
                    if (inst != null) listField.SetValue(inst, list);
                }

                LocalShopState.BroadcastSimple("UI_SkinShopUpdate");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalShop] PopulateLocalSkinShopList warning: " + ex.Message);
            }
        }

        public static bool InterceptBuySkin(uint skinId)
        {
            LocalShopState.EnsureLoaded();
            int sid = (int)skinId;
            if (sid <= 0) return true;

            if (LocalShopState.HasOwnedSkin(sid))
            {
                Toast("已拥有该皮肤");
                return true;
            }

            if (!LocalShopState.TrySpendCurrency(2, 288UL))
            {
                Toast("钻石不足，可点击顶部 + 号补充");
                return true;
            }

            LocalShopState.MarkSkinOwned(sid);
            int heroId = 0;
            try
            {
                heroId = HeroSkinMgr.GetHeroIdBySkinId(sid);
                if (heroId > 0) LocalPreferences41.SaveSkin(heroId, sid);
            }
            catch
            {
            }

            CSBuyHeroSkinRes skinRes = new CSBuyHeroSkinRes();
            skinRes.chResult = 0;
            skinRes.dwSkinID = skinId;
            LocalShopState.BroadcastTyped("Event_CsBuySkin", skinRes);

            CSBuyWareRes wareRes = new CSBuyWareRes();
            wareRes.stReq = new CSBuyWareReq();
            wareRes.stReq.wShopID = SkinShopId;
            wareRes.stReq.wBuyID = (ushort)(skinId & 0xFFFFU);
            LocalShopState.BroadcastTyped("UIEvent_BuyWare_BackRes", wareRes);
            LocalShopState.BroadcastSimple("UI_SkinShopUpdate");
            Toast("皮肤购买成功，已永久拥有！");
            return true;
        }

        public static bool OrOwnedSkin(bool original, int skinId)
        {
            if (original) return true;
            return LocalShopState.HasOwnedSkin(skinId);
        }

        // ---------------- 3. 寻宝 / 宝箱十连抽 ----------------

        public static bool InterceptRequestChestInfo(NEW_AWARD_BOX_TYPE type)
        {
            LocalShopState.EnsureLoaded();
            CSGetAwardBoxWareListRes info = BuildChestInfo(type);
            if (ChestCache.boxInfoDic == null)
            {
                ChestCache.boxInfoDic = new Dictionary<NEW_AWARD_BOX_TYPE, CSGetAwardBoxWareListRes>();
            }
            ChestCache.boxInfoDic[type] = info;
            LocalShopState.BroadcastTyped("Event_GetChestInfoComplete", info);
            return true;
        }

        public static bool InterceptChestLottery(byte drawType, byte moneyType, uint moneyValue)
        {
            LocalShopState.EnsureLoaded();
            if (!LocalShopState.TrySpendCurrency(moneyType, moneyValue))
            {
                Toast("货币不足，无法开启宝箱");
                return true;
            }

            bool isTen = (moneyValue >= 1000U);
            int dropCount = isTen ? 10 : 1;
            DropDataOne[] drops = new DropDataOne[dropCount];
            for (int i = 0; i < dropCount; i++)
            {
                DropDataOne d = new DropDataOne();
                int roll = NextInt(100);
                if (roll < 20)
                {
                    // Gold bundle
                    d.bDropType = 1;
                    d.stData = new DropDataUnion();
                    d.stData.stMoney = new MoneyOne();
                    d.stData.stMoney.bMoneyType = 1;
                    d.stData.stMoney.dwMoneyValue = (uint)(500 + NextInt(1500));
                    LocalShopState.AddCurrency(1, d.stData.stMoney.dwMoneyValue);
                }
                else
                {
                    // Random ware item
                    uint wareId = PickRandomWareId();
                    ushort qty = (ushort)(1 + NextInt(3));
                    d.bDropType = 2;
                    d.stData = new DropDataUnion();
                    d.stData.stWare = new WareOne();
                    d.stData.stWare.dwID = wareId;
                    d.stData.stWare.wNum = qty;
                    LocalShopState.AddWare(wareId, qty);
                }
                drops[i] = d;
            }

            LocalShopState.ChestDrawTotal += (uint)dropCount;
            LocalShopState.ChestDailyDraw += (uint)dropCount;
            LocalShopState.Save();

            CSDrawScoreAwardBoxRes res = new CSDrawScoreAwardBoxRes();
            res.bDrawType = drawType;
            res.dwResult = 0U;
            res.bWareNum = (byte)drops.Length;
            res.astWareList = drops;
            res.bMoneyType = moneyType;
            res.dwMoneyValue = moneyValue;
            res.iNeedResetDiamond = 50;
            res.bDrawTimws = (byte)Math.Min(LocalShopState.ChestDrawTotal, 255U);
            res.bDailyDrawTimes = (byte)Math.Min(LocalShopState.ChestDailyDraw, 255U);

            LocalShopState.BroadcastTyped("Event_GetChestAwards", res);
            return true;
        }

        public static bool InterceptChestRefresh(byte drawType)
        {
            LocalShopState.EnsureLoaded();
            if (!LocalShopState.TrySpendCurrency(2, 50U))
            {
                Toast("钻石不足，无法刷新奖池");
                return true;
            }
            NEW_AWARD_BOX_TYPE boxType = (NEW_AWARD_BOX_TYPE)drawType;
            CSGetAwardBoxWareListRes refreshed = BuildChestInfo(boxType);
            if (ChestCache.boxInfoDic == null)
            {
                ChestCache.boxInfoDic = new Dictionary<NEW_AWARD_BOX_TYPE, CSGetAwardBoxWareListRes>();
            }
            ChestCache.boxInfoDic[boxType] = refreshed;
            LocalShopState.BroadcastTyped("Event_ExgCreditAwards", refreshed);
            Toast("奖池已刷新");
            return true;
        }

        private static CSGetAwardBoxWareListRes BuildChestInfo(NEW_AWARD_BOX_TYPE type)
        {
            CSGetAwardBoxWareListRes info = new CSGetAwardBoxWareListRes();
            info.bDrawType = (byte)type;
            info.bMoneyType = 2;
            info.dwMoneyValue = 288U;
            info.iNeedResetDiamond = 50;
            info.bDrawTimws = (byte)Math.Min(LocalShopState.ChestDrawTotal, 255U);
            info.bDailyDrawTimes = (byte)Math.Min(LocalShopState.ChestDailyDraw, 255U);
            info.astWareList = new AwardWareData[0];
            info.bWareNum = 0;
            info.astHaveWareList = new DropDataOne[0];
            info.bHaveWareNum = 0;
            return info;
        }

        private static uint PickRandomWareId()
        {
            try
            {
                Dictionary<uint, WareDescCompress> cfg = BagCache.WareConfigList;
                if (cfg != null && cfg.Count > 0)
                {
                    int target = NextInt(cfg.Count);
                    int i = 0;
                    foreach (uint id in cfg.Keys)
                    {
                        if (i == target) return id;
                        i++;
                    }
                }
            }
            catch
            {
            }
            return 1001U;
        }

        // ---------------- 4. 顶栏 3 个 + 号快捷补充 & 碎片合成 ----------------

        public static bool InterceptDianJinReq(
            BuyGoldCtrl ctrl,
            ushort wBegCount,
            ushort wEndCount,
            ulong ullConsumeMoney,
            ulong bugMeney,
            int buyCount)
        {
            LocalShopState.EnsureLoaded();
            if (ullConsumeMoney > 0UL && !LocalShopState.TrySpendCurrency(2, ullConsumeMoney))
            {
                if (ctrl != null) ctrl.CanBuy = true;
                Toast("钻石不足，可点击顶部 + 号补充");
                return true;
            }

            ulong goldGain = bugMeney > 0UL ? bugMeney : (ulong)(Math.Max(1, buyCount) * 50000);
            LocalShopState.DianJinCount += (uint)Math.Max(1, buyCount);
            LocalShopState.AddCurrency(1, goldGain);
            if (ctrl != null) ctrl.CanBuy = true;

            Toast("点金成功！获得金币 +" + goldGain);
            return true;
        }

        public static bool InterceptOpenBuyDiamond()
        {
            LocalShopState.EnsureLoaded();
            LocalShopState.AddCurrency(2, DiamondQuickRefillAmount);
            Toast("已补充钻石 +" + DiamondQuickRefillAmount);
            return true;
        }

        public static bool InterceptBuyEnergyReq()
        {
            LocalShopState.EnsureLoaded();
            if (!LocalShopState.TrySpendCurrency(2, EnergyRefillCostDiamond))
            {
                Toast("钻石不足，可点击顶部 + 号补充");
                return true;
            }
            LocalShopState.Energy += EnergyRefillAmount;
            LocalShopState.BuyEnergyCount++;
            LocalShopState.Save();
            LocalShopState.BroadcastSimple("UIEvent_BagItemUpdate_MoneyChanged");
            Toast("体力已补充 +" + EnergyRefillAmount);
            return true;
        }

        public static bool InterceptComposeHero(ushort wGenHeroID, ushort wCheckExistHeroPartNum)
        {
            LocalShopState.EnsureLoaded();
            if (wGenHeroID == 0) return true;
            LocalShopState.MarkHeroOwned((int)wGenHeroID);
            LocalShopState.BroadcastSimple("UIEvent_BagItemUpdate_ItemChanged");
            Toast("英雄合成解锁成功！");
            return true;
        }
    }
}
