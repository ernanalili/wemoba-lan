using System;
using System.Collections.Generic;
using System.Text;
using MAMI;
using Moba;
using MOBAProtocol;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Standalone local-persistence module for WeMOBA offline/LAN peripheral systems:
    ///   1. Daily Sign-In / 7-Day Login / Cumulative Rewards (SignCache)
    ///   2. Local Mailbox with 2 pre-seeded welcome/welfare mails & claim-all (MailBoxDataCache)
    ///   3. Hero Star-Up / Color-Up / EXP Potion & Equipment LevelUp/StarUp/ColorUp persistence (HeroCache & EquipmentCache)
    ///   4. Local 20-entry Match History ring buffer (PVPMatchRecordMgr) & privacy toggle (RoleInfoCache)
    ///
    /// STRICT COMPATIBILITY: Unity 4.7 / Mono 2.0 (mcs -nostdlib -sdk:2).
    /// All entry points are public static and NON-GENERIC to prevent Mono.Cecil MethodSpec issues.
    /// Does NOT intercept BagCache::SendSellItem or HeroCache::SendComposeHero (handled by WemobaLocalShop.cs).
    /// </summary>
    public static class WemobaLocalSystems
    {
        // -------------------- PlayerPrefs Keys --------------------
        private const string PREF_SIGN_MONTH = "wemoba_ls_sign_month";
        private const string PREF_SIGN_MASK = "wemoba_ls_sign_mask";
        private const string PREF_SIGN_TIMES = "wemoba_ls_sign_times";
        private const string PREF_SIGN_SEVEN_MASK = "wemoba_ls_sign_seven";
        private const string PREF_SIGN_ACC_MASK = "wemoba_ls_sign_acc";
        private const string PREF_SIGN_LAST_DATE = "wemoba_ls_sign_last_date";

        private const string PREF_MAIL_READ_PREFIX = "wemoba_ls_mail_read_";
        private const string PREF_MAIL_CLAIMED_PREFIX = "wemoba_ls_mail_claimed_";

        private const string PREF_HERO_DELTA_PREFIX = "wemoba_ls_hero_";
        private const string PREF_EQUIP_DELTA_PREFIX = "wemoba_ls_equip_";

        private const string PREF_RECORD_LIST = "wemoba_ls_records_v1";
        private const string PREF_PRIVACY_PREFIX = "wemoba_ls_pvp_hide_";

        private const int MAX_LOCAL_RECORDS = 20;

        private const uint DEFAULT_SIGN_GOLD = 2000u;
        private const uint DEFAULT_SIGN_DIAMOND = 80u;
        private const uint DEFAULT_ACC_GOLD = 5000u;
        private const uint DEFAULT_ACC_DIAMOND = 200u;

        // ====================================================================
        //  Shared Helpers: Currency / Inventory / Time / UTF-8
        // ====================================================================

        private static uint UnixNow()
        {
            DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            double sec = (DateTime.UtcNow - epoch).TotalSeconds;
            return (sec > 0.0) ? (uint)sec : 0u;
        }

        private static int TodayKey()
        {
            DateTime now = DateTime.Now;
            return now.Year * 10000 + now.Month * 100 + now.Day;
        }

        private static byte[] ToUtf8Bytes(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return new byte[1];
            }
            byte[] raw = Encoding.UTF8.GetBytes(text);
            byte[] padded = new byte[raw.Length + 1];
            Array.Copy(raw, 0, padded, 0, raw.Length);
            return padded;
        }

        private static void GrantCurrency(ulong addGold, ulong addDiamond)
        {
            try
            {
                BagCS bag = BagCache.BagData;
                if (bag == null)
                {
                    return;
                }
                if (addGold > 0UL)
                {
                    bag.ullMoney = bag.ullMoney + addGold;
                }
                if (addDiamond > 0UL)
                {
                    bag.ullDiamond = bag.ullDiamond + addDiamond;
                    bag.ullTotalDiamond = bag.ullTotalDiamond + addDiamond;
                }
                Messenger.Broadcast("UIEvent_BagItemUpdate_MoneyChanged");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] GrantCurrency error: " + ex.Message);
            }
        }

        private static void GrantOrUpdateWare(uint wareId, int deltaCount)
        {
            if (wareId == 0u || deltaCount == 0)
            {
                return;
            }
            try
            {
                BagCS bag = BagCache.BagData;
                if (bag == null)
                {
                    return;
                }
                if (bag.astWareList == null)
                {
                    bag.astWareList = new WareOneCS[0];
                }
                int count = (int)bag.wWareNum;
                if (count > bag.astWareList.Length)
                {
                    count = bag.astWareList.Length;
                }

                for (int i = 0; i < count; i++)
                {
                    WareOneCS item = bag.astWareList[i];
                    if (item != null && item.dwID == wareId)
                    {
                        long next = (long)item.wNum + (long)deltaCount;
                        if (next < 0L) next = 0L;
                        if (next > 65535L) next = 65535L;
                        item.wNum = (ushort)next;
                        BagCache.UpdateWareCache(i, item);
                        Messenger.Broadcast("UIEvent_BagItemUpdate_ItemChanged");
                        return;
                    }
                }

                if (deltaCount > 0)
                {
                    int newLen = count + 1;
                    WareOneCS[] nextArr = new WareOneCS[newLen];
                    if (count > 0)
                    {
                        Array.Copy(bag.astWareList, 0, nextArr, 0, count);
                    }
                    WareOneCS added = new WareOneCS();
                    added.dwID = wareId;
                    added.wNum = (ushort)(deltaCount > 65535 ? 65535 : deltaCount);
                    nextArr[count] = added;
                    bag.astWareList = nextArr;
                    bag.wWareNum = (ushort)newLen;
                    BagCache.UpdateWareCache(count, added);
                    Messenger.Broadcast("UIEvent_BagItemUpdate_ItemChanged");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] GrantOrUpdateWare error: " + ex.Message);
            }
        }

        // ====================================================================
        //  1. Daily Sign-In / 7-Day Gift / Cumulative Rewards (SignCache)
        // ====================================================================

        private static CSSignInInfo BuildCurrentSignInInfo()
        {
            DateTime now = DateTime.Now;
            int savedMonth = PlayerPrefs.GetInt(PREF_SIGN_MONTH, 0);
            if (savedMonth != now.Month)
            {
                savedMonth = now.Month;
                PlayerPrefs.SetInt(PREF_SIGN_MONTH, savedMonth);
                PlayerPrefs.SetInt(PREF_SIGN_MASK, 0);
                PlayerPrefs.SetInt(PREF_SIGN_TIMES, 0);
                PlayerPrefs.SetInt(PREF_SIGN_ACC_MASK, 0);
                PlayerPrefs.Save();
            }

            int todayKey = TodayKey();
            int lastDate = PlayerPrefs.GetInt(PREF_SIGN_LAST_DATE, 0);
            int signTimes = PlayerPrefs.GetInt(PREF_SIGN_TIMES, 0);
            int accMask = PlayerPrefs.GetInt(PREF_SIGN_ACC_MASK, 0);
            int sevenMask = PlayerPrefs.GetInt(PREF_SIGN_SEVEN_MASK, 0);
            bool signedToday = (lastDate == todayKey);

            CSSignInInfo info = new CSSignInInfo();
            info.dwFirstLoginTime = UnixNow() - 86400u * 7u;
            info.bMonth = (byte)savedMonth;
            info.bSignTimes = (byte)(signTimes > 31 ? 31 : (signTimes < 0 ? 0 : signTimes));
            info.bTodayIndex = (byte)now.Day;
            info.bTodayState = (byte)(signedToday ? 1 : 0);
            info.bBackSignTimes = 0;
            info.wAccRewardBitMap = (ushort)(accMask & 0xFFFF);
            info.wNewLoginRewardMap = (ushort)(sevenMask & 0xFFFF);

            LoginRewardActivity act = new LoginRewardActivity();
            act.bNum = 1;
            LoginRewardActivityOne one = new LoginRewardActivityOne();
            one.dwActivityID = 1u;
            one.dwLastLoginTime = UnixNow();
            int loginCount = signTimes + (signedToday ? 0 : 1);
            if (loginCount < 1) loginCount = 1;
            if (loginCount > 7) loginCount = 7;
            one.bLoginCount = (byte)loginCount;
            one.bRewardCount = (byte)CountBits(sevenMask);
            act.astActivity = new LoginRewardActivityOne[] { one };
            info.stRewardActivity = act;

            return info;
        }

        private static int CountBits(int mask)
        {
            int c = 0;
            int v = mask;
            while (v != 0)
            {
                c += (v & 1);
                v = (v >> 1) & 0x7FFFFFFF;
            }
            return c;
        }

        private static void ApplySignInInfoToCache(CSSignInInfo info)
        {
            try
            {
                CSSignInInfo cur = SignCache.signInData;
                if (cur != null && info != null)
                {
                    cur.dwFirstLoginTime = info.dwFirstLoginTime;
                    cur.bMonth = info.bMonth;
                    cur.bSignTimes = info.bSignTimes;
                    cur.bTodayIndex = info.bTodayIndex;
                    cur.bTodayState = info.bTodayState;
                    cur.bBackSignTimes = info.bBackSignTimes;
                    cur.wAccRewardBitMap = info.wAccRewardBitMap;
                    cur.wNewLoginRewardMap = info.wNewLoginRewardMap;
                    cur.stRewardActivity = info.stRewardActivity;
                }
            }
            catch
            {
            }
        }

        public static bool OnSendGetSignInDataReq()
        {
            try
            {
                CSSignInInfo info = BuildCurrentSignInInfo();
                ApplySignInInfoToCache(info);

                CSGetSignInDataRes res = new CSGetSignInDataRes();
                res.stSignInInfo = info;
                Messenger.Broadcast<CSGetSignInDataRes>("UIEvent_GetSignInDataRes", res);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendGetSignInDataReq error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendSignInReq(byte bIndex, byte bMonth, byte bIsBackSign, ushort wDiamondNum)
        {
            try
            {
                int mask = PlayerPrefs.GetInt(PREF_SIGN_MASK, 0);
                int times = PlayerPrefs.GetInt(PREF_SIGN_TIMES, 0);
                int bit = (bIndex >= 1 && bIndex <= 31) ? (1 << (bIndex - 1)) : 0;

                if (bit == 0 || (mask & bit) == 0)
                {
                    if (bit != 0) mask = mask | bit;
                    times = times + 1;
                    PlayerPrefs.SetInt(PREF_SIGN_MASK, mask);
                    PlayerPrefs.SetInt(PREF_SIGN_TIMES, times);
                    PlayerPrefs.SetInt(PREF_SIGN_LAST_DATE, TodayKey());
                    PlayerPrefs.Save();

                    GrantCurrency(DEFAULT_SIGN_GOLD, DEFAULT_SIGN_DIAMOND);
                }

                CSSignInInfo info = BuildCurrentSignInInfo();
                ApplySignInInfoToCache(info);

                CSDailySignInRes res = new CSDailySignInRes();
                res.bIndex = bIndex;
                res.dwResult = 0u;
                res.stSignInInfo = info;
                res.stReward = new DropDataOne();
                Messenger.Broadcast<CSDailySignInRes>("UIEvent_Sign_Back", res);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendSignInReq error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendAccRewardReq(uint dwRewardID)
        {
            try
            {
                int accMask = PlayerPrefs.GetInt(PREF_SIGN_ACC_MASK, 0);
                int bitIdx = (dwRewardID > 0u && dwRewardID <= 15u) ? ((int)dwRewardID - 1) : 0;
                int bit = 1 << bitIdx;

                if ((accMask & bit) == 0)
                {
                    accMask = accMask | bit;
                    PlayerPrefs.SetInt(PREF_SIGN_ACC_MASK, accMask);
                    PlayerPrefs.Save();
                    GrantCurrency(DEFAULT_ACC_GOLD, DEFAULT_ACC_DIAMOND);
                }

                CSSignInInfo info = BuildCurrentSignInInfo();
                ApplySignInInfoToCache(info);

                CSGetSignInRewardRes res = new CSGetSignInRewardRes();
                res.bRewardID = (byte)(dwRewardID & 0xFFu);
                res.dwResult = 0u;
                res.bNum = 0;
                res.astReward = new DropDataOne[0];
                res.stSignInInfo = info;
                Messenger.Broadcast<CSGetSignInRewardRes>("UIEvent_AccRewardRes", res);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendAccRewardReq error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendSevenReq(uint dwRewardID)
        {
            try
            {
                int sevenMask = PlayerPrefs.GetInt(PREF_SIGN_SEVEN_MASK, 0);
                int bitIdx = (dwRewardID > 0u && dwRewardID <= 15u) ? ((int)dwRewardID - 1) : 0;
                int bit = 1 << bitIdx;

                if ((sevenMask & bit) == 0)
                {
                    sevenMask = sevenMask | bit;
                    PlayerPrefs.SetInt(PREF_SIGN_SEVEN_MASK, sevenMask);
                    PlayerPrefs.Save();
                    GrantCurrency(DEFAULT_ACC_GOLD, DEFAULT_ACC_DIAMOND);
                }

                CSSignInInfo info = BuildCurrentSignInInfo();
                ApplySignInInfoToCache(info);

                CSGetSignInRewardRes res = new CSGetSignInRewardRes();
                res.bRewardID = (byte)(dwRewardID & 0xFFu);
                res.dwResult = 0u;
                res.bNum = 0;
                res.astReward = new DropDataOne[0];
                res.stSignInInfo = info;
                Messenger.Broadcast<CSGetSignInRewardRes>("UIEvent_SignInRewardRes", res);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendSevenReq error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendNewSignReq(int index)
        {
            try
            {
                int sevenMask = PlayerPrefs.GetInt(PREF_SIGN_SEVEN_MASK, 0);
                int bitIdx = (index >= 0 && index <= 15) ? index : 0;
                int bit = 1 << bitIdx;

                if ((sevenMask & bit) == 0)
                {
                    sevenMask = sevenMask | bit;
                    PlayerPrefs.SetInt(PREF_SIGN_SEVEN_MASK, sevenMask);
                    PlayerPrefs.Save();
                    GrantCurrency(DEFAULT_SIGN_GOLD, DEFAULT_SIGN_DIAMOND);
                }

                CSSignInInfo info = BuildCurrentSignInInfo();
                info.wNewLoginRewardMap = (ushort)(sevenMask & 0xFFFF);
                ApplySignInInfoToCache(info);

                CSGetNewSignInRewardRes res = new CSGetNewSignInRewardRes();
                res.dwResult = 0u;
                res.iIndex = index;
                res.wRewardBitMap = (ushort)(sevenMask & 0xFFFF);
                Messenger.Broadcast<CSGetNewSignInRewardRes>("UIEvent_GetNewSignInRewardRes", res);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendNewSignReq error: " + ex.Message);
            }
            return true;
        }

        // ====================================================================
        //  2. Local Mailbox & Claim-All (MailBoxDataCache)
        // ====================================================================

        private struct LocalMailSeed
        {
            public int Index;
            public string Sender;
            public string Title;
            public string Content;
            public ulong Gold;
            public ulong Diamond;
            public uint WareId;
            public int WareNum;
        }

        private static LocalMailSeed[] GetSeededMails()
        {
            LocalMailSeed m1 = new LocalMailSeed();
            m1.Index = 9001;
            m1.Sender = "泽比拉指挥部";
            m1.Title = "欢迎回到泽比拉大陆";
            m1.Content = "欢迎体验《全民超神》本地联机修复版！随信附赠欢迎补给：金币 10000、钻石 500、经验药水 x5。";
            m1.Gold = 10000UL;
            m1.Diamond = 500UL;
            m1.WareId = 0u;
            m1.WareNum = 0;

            LocalMailSeed m2 = new LocalMailSeed();
            m2.Index = 9002;
            m2.Sender = "活动管理员";
            m2.Title = "全英雄福利补给";
            m2.Content = "感谢支持本地复刻版！随信发放强化福利：金币 20000、钻石 1000，祝你超神连胜！";
            m2.Gold = 20000UL;
            m2.Diamond = 1000UL;
            m2.WareId = 0u;
            m2.WareNum = 0;

            return new LocalMailSeed[] { m1, m2 };
        }

        private static bool IsMailClaimed(int mailIndex)
        {
            return PlayerPrefs.GetInt(PREF_MAIL_CLAIMED_PREFIX + mailIndex.ToString(), 0) == 1;
        }

        private static bool IsMailRead(int mailIndex)
        {
            return PlayerPrefs.GetInt(PREF_MAIL_READ_PREFIX + mailIndex.ToString(), 0) == 1;
        }

        private static MailOneCS BuildMailOneCS(LocalMailSeed seed, ROLE_MAIL_TYPE mailType)
        {
            MailOneCS m = new MailOneCS();
            m.iIndex = seed.Index;
            m.iMailType = (int)mailType;
            m.ullSenderRoleID = 0UL;
            m.szSenderName = ToUtf8Bytes(seed.Sender);
            m.szTitle = ToUtf8Bytes(seed.Title);
            m.szContent = ToUtf8Bytes(seed.Content);
            m.dwSendTime = UnixNow() - (uint)((seed.Index == 9001) ? 3600 : 600);
            m.dwDuration = 86400u * 30u;
            m.bIsOpen = (byte)(IsMailRead(seed.Index) ? 1 : 0);

            MailAcceCS acce = new MailAcceCS();
            if (!IsMailClaimed(seed.Index))
            {
                List<AcceWareOneCS> wares = new List<AcceWareOneCS>();
                if (seed.Gold > 0UL)
                {
                    AcceWareOneCS w = new AcceWareOneCS();
                    w.dwWareID = 1u;
                    w.dwWareNum = (uint)seed.Gold;
                    w.bWareType = 1;
                    wares.Add(w);
                }
                if (seed.Diamond > 0UL)
                {
                    AcceWareOneCS w = new AcceWareOneCS();
                    w.dwWareID = 2u;
                    w.dwWareNum = (uint)seed.Diamond;
                    w.bWareType = 2;
                    wares.Add(w);
                }
                if (seed.WareId > 0u && seed.WareNum > 0)
                {
                    AcceWareOneCS w = new AcceWareOneCS();
                    w.dwWareID = seed.WareId;
                    w.dwWareNum = (uint)seed.WareNum;
                    w.bWareType = 0;
                    wares.Add(w);
                }
                acce.bWareNum = (byte)wares.Count;
                acce.astWareList = wares.ToArray();
            }
            else
            {
                acce.bWareNum = 0;
                acce.astWareList = new AcceWareOneCS[0];
            }
            m.stAcce = acce;
            return m;
        }

        private static MailBoxDataCache.MailBox GetMailBoxByType(ROLE_MAIL_TYPE mailType)
        {
            return (mailType == ROLE_MAIL_TYPE.ROLE_MAIL_TYPE_SYS_MAIL)
                ? MailBoxDataCache.SysMailBox
                : MailBoxDataCache.SNGMailBox;
        }

        public static bool OnSendGetMailListReq(ROLE_MAIL_TYPE mailType)
        {
            try
            {
                MailBoxDataCache.MailBox box = GetMailBoxByType(mailType);
                if (box != null && mailType == ROLE_MAIL_TYPE.ROLE_MAIL_TYPE_SYS_MAIL)
                {
                    LocalMailSeed[] seeds = GetSeededMails();
                    for (int i = 0; i < seeds.Length; i++)
                    {
                        if (IsMailClaimed(seeds[i].Index))
                        {
                            continue;
                        }
                        if (box.GetMailOneCS(seeds[i].Index) == null)
                        {
                            box.Add(BuildMailOneCS(seeds[i], mailType));
                        }
                    }
                    box.SortWithTime();
                }

                if (mailType == ROLE_MAIL_TYPE.ROLE_MAIL_TYPE_SYS_MAIL)
                {
                    Messenger.Broadcast("UI_FirstOpenSysMailArrive");
                }
                else
                {
                    Messenger.Broadcast("UI_FirstOpenSNGMailArrive");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendGetMailListReq error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendOpenCurrMailReq(int mailIndex, ROLE_MAIL_TYPE mailType)
        {
            try
            {
                PlayerPrefs.SetInt(PREF_MAIL_READ_PREFIX + mailIndex.ToString(), 1);
                PlayerPrefs.Save();

                MailBoxDataCache.MailBox box = GetMailBoxByType(mailType);
                if (box != null)
                {
                    MailOneCS one = box.GetMailOneCS(mailIndex);
                    if (one != null)
                    {
                        one.bIsOpen = 1;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendOpenCurrMailReq error: " + ex.Message);
            }
            return true;
        }

        private static bool ClaimSeedIfPending(LocalMailSeed seed)
        {
            if (IsMailClaimed(seed.Index))
            {
                return false;
            }
            PlayerPrefs.SetInt(PREF_MAIL_READ_PREFIX + seed.Index.ToString(), 1);
            PlayerPrefs.SetInt(PREF_MAIL_CLAIMED_PREFIX + seed.Index.ToString(), 1);
            PlayerPrefs.Save();

            GrantCurrency(seed.Gold, seed.Diamond);
            if (seed.WareId > 0u && seed.WareNum > 0)
            {
                GrantOrUpdateWare(seed.WareId, seed.WareNum);
            }
            return true;
        }

        public static bool OnSendGetCurrMailAcceCSReq(MailBoxContentShow mail)
        {
            if (mail == null)
            {
                return true;
            }
            try
            {
                int mailIndex = mail.MailIndex;
                ROLE_MAIL_TYPE mailType = mail.MailType;

                LocalMailSeed[] seeds = GetSeededMails();
                for (int i = 0; i < seeds.Length; i++)
                {
                    if (seeds[i].Index == mailIndex)
                    {
                        ClaimSeedIfPending(seeds[i]);
                        break;
                    }
                }

                MailBoxDataCache.MailBox box = GetMailBoxByType(mailType);
                if (box != null)
                {
                    box.DeleteMail(mailIndex, mailType, -1);
                }
                Messenger.Broadcast<int, ROLE_MAIL_TYPE>("UI_FetchSingleMailAccesSucc", mailIndex, mailType);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendGetCurrMailAcceCSReq error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendFetchAllReq(ROLE_MAIL_TYPE mailType)
        {
            try
            {
                bool claimedAny = false;
                MailBoxDataCache.MailBox box = GetMailBoxByType(mailType);
                if (mailType == ROLE_MAIL_TYPE.ROLE_MAIL_TYPE_SYS_MAIL)
                {
                    LocalMailSeed[] seeds = GetSeededMails();
                    for (int i = 0; i < seeds.Length; i++)
                    {
                        if (ClaimSeedIfPending(seeds[i]))
                        {
                            claimedAny = true;
                        }
                        if (box != null)
                        {
                            box.DeleteMail(seeds[i].Index, mailType, -1);
                        }
                    }
                }
                Messenger.Broadcast<bool, ROLE_MAIL_TYPE, bool>("UI_FetchMailAccesSucc", claimedAny, mailType, false);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendFetchAllReq error: " + ex.Message);
            }
            return true;
        }

        // ====================================================================
        //  3. Hero Star-Up / Color-Up / EXP Potion & Equipment Enhancement
        //     (HeroCache & EquipmentCache — persisted via PlayerPrefs)
        // ====================================================================

        private static string HeroDeltaKey(int heroId)
        {
            return PREF_HERO_DELTA_PREFIX + heroId.ToString();
        }

        private static string EquipDeltaKey(int heroId, uint equipId)
        {
            return PREF_EQUIP_DELTA_PREFIX + heroId.ToString() + "_" + equipId.ToString();
        }

        private static void LoadHeroDelta(int heroId, out int level, out int exp, out int star, out int color)
        {
            level = 0;
            exp = 0;
            star = 0;
            color = 0;
            string raw = PlayerPrefs.GetString(HeroDeltaKey(heroId), "");
            if (string.IsNullOrEmpty(raw)) return;
            string[] parts = raw.Split('|');
            if (parts.Length >= 4)
            {
                int.TryParse(parts[0], out level);
                int.TryParse(parts[1], out exp);
                int.TryParse(parts[2], out star);
                int.TryParse(parts[3], out color);
            }
        }

        private static void SaveHeroDelta(int heroId, int level, int exp, int star, int color)
        {
            string val = level.ToString() + "|" + exp.ToString() + "|" + star.ToString() + "|" + color.ToString();
            PlayerPrefs.SetString(HeroDeltaKey(heroId), val);
            PlayerPrefs.Save();
        }

        private static void LoadEquipDelta(int heroId, uint equipId, out int level, out int star, out int color)
        {
            level = 0;
            star = 0;
            color = 0;
            string raw = PlayerPrefs.GetString(EquipDeltaKey(heroId, equipId), "");
            if (string.IsNullOrEmpty(raw)) return;
            string[] parts = raw.Split('|');
            if (parts.Length >= 3)
            {
                int.TryParse(parts[0], out level);
                int.TryParse(parts[1], out star);
                int.TryParse(parts[2], out color);
            }
        }

        private static void SaveEquipDelta(int heroId, uint equipId, int level, int star, int color)
        {
            string val = level.ToString() + "|" + star.ToString() + "|" + color.ToString();
            PlayerPrefs.SetString(EquipDeltaKey(heroId, equipId), val);
            PlayerPrefs.Save();
        }

        /// <summary>
        /// Overlay saved hero & equipment growth deltas onto a HeroDataCS instance.
        /// Call at the end of Growth35::Build / HeroCache::GetHeroSeverDataByID so progress
        /// survives restarts and automatically applies in Adventure/Challenge/Arena.
        /// </summary>
        public static void ApplyGrowthDeltaToHero(HeroDataCS data)
        {
            if (data == null)
            {
                return;
            }
            try
            {
                int heroId = (int)data.wID;
                int lv, exp, star, color;
                LoadHeroDelta(heroId, out lv, out exp, out star, out color);

                if (data.stAttrData == null)
                {
                    data.stAttrData = new AttrInfoCS();
                }
                if (lv > data.stAttrData.wLevel) data.stAttrData.wLevel = (ushort)(lv > 60 ? 60 : lv);
                if (exp > 0) data.stAttrData.dwExp = (uint)exp;
                if (star > data.stAttrData.bStar) data.stAttrData.bStar = (byte)(star > 5 ? 5 : star);
                if (color > data.stAttrData.bColor) data.stAttrData.bColor = (byte)(color > 15 ? 15 : color);

                if (data.astWearedArmList != null)
                {
                    for (int i = 0; i < data.astWearedArmList.Length; i++)
                    {
                        WearedArmOneCS arm = data.astWearedArmList[i];
                        if (arm == null || arm.dwArmID == 0u) continue;
                        int elv, estar, ecolor;
                        LoadEquipDelta(heroId, arm.dwArmID, out elv, out estar, out ecolor);
                        if (arm.stAttrData == null)
                        {
                            arm.stAttrData = new AttrInfoCS();
                        }
                        if (elv > arm.stAttrData.wLevel) arm.stAttrData.wLevel = (ushort)(elv > 60 ? 60 : elv);
                        if (estar > arm.stAttrData.bStar) arm.stAttrData.bStar = (byte)(estar > 5 ? 5 : estar);
                        if (ecolor > arm.stAttrData.bColor) arm.stAttrData.bColor = (byte)(ecolor > 15 ? 15 : ecolor);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] ApplyGrowthDeltaToHero error: " + ex.Message);
            }
        }

        public static bool OnSendHeroStarUp(ushort wHeroID, ushort wHeroPartNum, ushort wCheckExistHeroPartNum)
        {
            try
            {
                HeroDataCS h = HeroCache.GetHeroSeverDataByID((int)wHeroID);
                if (h == null) return true;
                if (h.stAttrData == null) h.stAttrData = new AttrInfoCS();

                byte nextStar = (byte)(h.stAttrData.bStar < 5 ? (h.stAttrData.bStar + 1) : 5);
                h.stAttrData.bStar = nextStar;
                SaveHeroDelta((int)wHeroID, h.stAttrData.wLevel, (int)h.stAttrData.dwExp, nextStar, h.stAttrData.bColor);

                HeroCache.UpdateHeroAtt(h);

                CSHeroStarUpRes res = new CSHeroStarUpRes();
                res.wHeroID = wHeroID;
                res.bHeroStar = nextStar;
                res.dwHeroStarVal = 0u;
                Messenger.Broadcast<CSHeroStarUpRes>("Event_CSHeroStarUpRes", res);
                Messenger.Broadcast<FightingUpType, int>("UIEvent_FIGHTING_CHG_FINISH", (FightingUpType)0, (int)wHeroID);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendHeroStarUp error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendHeroColorUp(ushort wHeroID, uint wID, ushort wNum, byte bCheckHeroColor, bool autoBuyWare, uint dwNeedDiamond)
        {
            try
            {
                HeroDataCS h = HeroCache.GetHeroSeverDataByID((int)wHeroID);
                if (h == null) return true;
                if (h.stAttrData == null) h.stAttrData = new AttrInfoCS();

                byte nextColor = (byte)(h.stAttrData.bColor < 15 ? (h.stAttrData.bColor + 1) : 15);
                h.stAttrData.bColor = nextColor;
                SaveHeroDelta((int)wHeroID, h.stAttrData.wLevel, (int)h.stAttrData.dwExp, h.stAttrData.bStar, nextColor);

                HeroCache.UpdateHeroAtt(h);

                CSHeroColorUpRes res = new CSHeroColorUpRes();
                res.wHeroID = wHeroID;
                res.bNewHeroColor = nextColor;
                Messenger.Broadcast<CSHeroColorUpRes>("Event_CSHeroColorUpRes", res);
                Messenger.Broadcast<FightingUpType, int>("UIEvent_FIGHTING_CHG_FINISH", (FightingUpType)0, (int)wHeroID);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendHeroColorUp error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendHeroUseWare(ushort wHeroID, WareOneCS stWareInfo, ushort wCheckNum, uint dwNeedMoney)
        {
            try
            {
                HeroDataCS h = HeroCache.GetHeroSeverDataByID((int)wHeroID);
                if (h == null) return true;
                if (h.stAttrData == null) h.stAttrData = new AttrInfoCS();

                int count = (stWareInfo != null && stWareInfo.wNum > 0) ? (int)stWareInfo.wNum : 1;
                if (stWareInfo != null && stWareInfo.dwID > 0u)
                {
                    GrantOrUpdateWare(stWareInfo.dwID, -count);
                }

                int nextLevel = (int)h.stAttrData.wLevel + count;
                if (nextLevel > 60) nextLevel = 60;
                h.stAttrData.wLevel = (ushort)nextLevel;
                SaveHeroDelta((int)wHeroID, nextLevel, (int)h.stAttrData.dwExp, h.stAttrData.bStar, h.stAttrData.bColor);

                HeroCache.UpdateHeroAtt(h);

                CSHeroUseWareRes res = new CSHeroUseWareRes();
                res.wHeroID = wHeroID;
                Messenger.Broadcast<CSHeroUseWareRes>("Event_CSHeroUseWareRes", res);
                Messenger.Broadcast<FightingUpType, int>("UIEvent_FIGHTING_CHG_FINISH", (FightingUpType)0, (int)wHeroID);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendHeroUseWare error: " + ex.Message);
            }
            return true;
        }

        public static bool OnEquipLevelUp(int heroID, uint equipID, int wareNum, WareOneCS[] astWareList, uint needMoney)
        {
            try
            {
                WearedArmOneCS arm = HeroCache.GetHeroWareArmByID(heroID, equipID);
                if (arm == null) return true;
                if (arm.stAttrData == null) arm.stAttrData = new AttrInfoCS();

                int nextLv = (int)arm.stAttrData.wLevel + 1;
                if (nextLv > 60) nextLv = 60;
                arm.stAttrData.wLevel = (ushort)nextLv;
                SaveEquipDelta(heroID, equipID, nextLv, arm.stAttrData.bStar, arm.stAttrData.bColor);

                HeroDataCS h = HeroCache.GetHeroSeverDataByID(heroID);
                if (h != null) HeroCache.UpdateHeroAtt(h);

                Messenger.Broadcast<CSArmSubMsgID, int, int>(
                    "UIEvent_ARM_LEVEL_FINISH",
                    CSArmSubMsgID.CS_SUB_MSGID_GAMESVR_ARM_USE_WARE,
                    heroID,
                    (int)equipID);
                Messenger.Broadcast<FightingUpType, int>("UIEvent_FIGHTING_CHG_FINISH", (FightingUpType)0, heroID);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnEquipLevelUp error: " + ex.Message);
            }
            return true;
        }

        public static bool OnEquipAverLevelUp(int heroID, List<WareOneCS> astWareList)
        {
            try
            {
                HeroDataCS h = HeroCache.GetHeroSeverDataByID(heroID);
                if (h == null || h.astWearedArmList == null) return true;

                for (int i = 0; i < h.astWearedArmList.Length; i++)
                {
                    WearedArmOneCS arm = h.astWearedArmList[i];
                    if (arm == null || arm.dwArmID == 0u) continue;
                    if (arm.stAttrData == null) arm.stAttrData = new AttrInfoCS();
                    int nextLv = (int)arm.stAttrData.wLevel + 1;
                    if (nextLv > 60) nextLv = 60;
                    arm.stAttrData.wLevel = (ushort)nextLv;
                    SaveEquipDelta(heroID, arm.dwArmID, nextLv, arm.stAttrData.bStar, arm.stAttrData.bColor);
                }
                HeroCache.UpdateHeroAtt(h);

                Messenger.Broadcast<CSArmSubMsgID, int>(
                    "UIEvent_ARM_AVER_LEVEL_FINISH",
                    CSArmSubMsgID.CS_SUB_MSGID_GAMESVR_ARM_EQUAL_LEVELUP,
                    heroID);
                Messenger.Broadcast<FightingUpType, int>("UIEvent_FIGHTING_CHG_FINISH", (FightingUpType)0, heroID);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnEquipAverLevelUp error: " + ex.Message);
            }
            return true;
        }

        public static bool OnEquipColorUp(int heroID, uint equipID, uint needMoney, bool autoBuyWare, uint needDiamond)
        {
            try
            {
                WearedArmOneCS arm = HeroCache.GetHeroWareArmByID(heroID, equipID);
                if (arm == null) return true;
                if (arm.stAttrData == null) arm.stAttrData = new AttrInfoCS();

                byte nextColor = (byte)(arm.stAttrData.bColor < 15 ? (arm.stAttrData.bColor + 1) : 15);
                arm.stAttrData.bColor = nextColor;
                SaveEquipDelta(heroID, equipID, arm.stAttrData.wLevel, arm.stAttrData.bStar, nextColor);

                HeroDataCS h = HeroCache.GetHeroSeverDataByID(heroID);
                if (h != null) HeroCache.UpdateHeroAtt(h);

                Messenger.Broadcast<CSArmSubMsgID, int, int>(
                    "UIEvent_ARM_COLOR_FINISH",
                    CSArmSubMsgID.CS_SUB_MSGID_GAMESVR_ARM_COLOR_UP,
                    heroID,
                    (int)equipID);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnEquipColorUp error: " + ex.Message);
            }
            return true;
        }

        public static bool OnEquipStarUp(int heroID, uint equipID, uint money)
        {
            return DoEquipStarUp(heroID, equipID);
        }

        public static bool OnEquipDiamondStarUp(int heroID, uint equipID, uint needMoney)
        {
            return DoEquipStarUp(heroID, equipID);
        }

        private static bool DoEquipStarUp(int heroID, uint equipID)
        {
            try
            {
                WearedArmOneCS arm = HeroCache.GetHeroWareArmByID(heroID, equipID);
                if (arm == null) return true;
                if (arm.stAttrData == null) arm.stAttrData = new AttrInfoCS();

                byte nextStar = (byte)(arm.stAttrData.bStar < 5 ? (arm.stAttrData.bStar + 1) : 5);
                arm.stAttrData.bStar = nextStar;
                SaveEquipDelta(heroID, equipID, arm.stAttrData.wLevel, nextStar, arm.stAttrData.bColor);

                HeroDataCS h = HeroCache.GetHeroSeverDataByID(heroID);
                if (h != null) HeroCache.UpdateHeroAtt(h);

                Messenger.Broadcast<CSArmSubMsgID, int, int>(
                    "UIEvent_ARM_STAR_FINISH",
                    CSArmSubMsgID.CS_SUB_MSGID_GAMESVR_ARM_STAR_UP,
                    heroID,
                    (int)equipID);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] DoEquipStarUp error: " + ex.Message);
            }
            return true;
        }

        // ====================================================================
        //  4. Local 20-Entry Match History Ring Buffer & Privacy Toggle
        // ====================================================================

        private struct LocalRecordEntry
        {
            public int Id;
            public int MatchType;
            public int MainlandId;
            public int Score;
            public int IsWin;
            public int IsSaved;
            public uint Timestamp;
        }

        private static List<LocalRecordEntry> LoadLocalRecords()
        {
            List<LocalRecordEntry> list = new List<LocalRecordEntry>();
            string raw = PlayerPrefs.GetString(PREF_RECORD_LIST, "");
            if (string.IsNullOrEmpty(raw))
            {
                return list;
            }
            string[] rows = raw.Split(';');
            for (int i = 0; i < rows.Length; i++)
            {
                if (string.IsNullOrEmpty(rows[i])) continue;
                string[] cols = rows[i].Split(',');
                if (cols.Length < 7) continue;
                LocalRecordEntry e = new LocalRecordEntry();
                int.TryParse(cols[0], out e.Id);
                int.TryParse(cols[1], out e.MatchType);
                int.TryParse(cols[2], out e.MainlandId);
                int.TryParse(cols[3], out e.Score);
                int.TryParse(cols[4], out e.IsWin);
                int.TryParse(cols[5], out e.IsSaved);
                uint.TryParse(cols[6], out e.Timestamp);
                list.Add(e);
            }
            return list;
        }

        private static void SaveLocalRecords(List<LocalRecordEntry> list)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append(';');
                LocalRecordEntry e = list[i];
                sb.Append(e.Id).Append(',')
                  .Append(e.MatchType).Append(',')
                  .Append(e.MainlandId).Append(',')
                  .Append(e.Score).Append(',')
                  .Append(e.IsWin).Append(',')
                  .Append(e.IsSaved).Append(',')
                  .Append(e.Timestamp);
            }
            PlayerPrefs.SetString(PREF_RECORD_LIST, sb.ToString());
            PlayerPrefs.Save();
        }

        /// <summary>
        /// Append a finished offline/LAN match into the local 20-entry ring buffer.
        /// Call from LanHooks.OnBattleComplete or settlement code.
        /// </summary>
        public static void RecordLocalMatch(int matchType, int mainlandId, int score, bool isWin)
        {
            try
            {
                List<LocalRecordEntry> list = LoadLocalRecords();
                int nextId = 1;
                if (list.Count > 0)
                {
                    nextId = list[0].Id + 1;
                }
                LocalRecordEntry entry = new LocalRecordEntry();
                entry.Id = nextId;
                entry.MatchType = matchType;
                entry.MainlandId = mainlandId;
                entry.Score = score;
                entry.IsWin = isWin ? 1 : 0;
                entry.IsSaved = 0;
                entry.Timestamp = UnixNow();

                list.Insert(0, entry);
                while (list.Count > MAX_LOCAL_RECORDS)
                {
                    list.RemoveAt(list.Count - 1);
                }
                SaveLocalRecords(list);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] RecordLocalMatch error: " + ex.Message);
            }
        }

        public static bool OnSendGetRecordData()
        {
            try
            {
                List<LocalRecordEntry> list = LoadLocalRecords();
                CSGetPvpResultRecordRes res = new CSGetPvpResultRecordRes();
                res.bNum = (byte)(list.Count > 255 ? 255 : list.Count);
                PvpBattleStatisticOneCS[] arr = new PvpBattleStatisticOneCS[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    LocalRecordEntry e = list[i];
                    PvpBattleStatisticOneCS one = new PvpBattleStatisticOneCS();
                    one.bIsSaved = (byte)e.IsSaved;
                    one.iMatchType = e.MatchType;
                    one.iMainlandID = e.MainlandId;
                    one.iScore = e.Score;
                    one.bIsPassive = 0;
                    arr[i] = one;
                }
                res.astRecord = arr;

                if (PVPMatchRecordMgr.MatchRecordData != null)
                {
                    PVPMatchRecordMgr.MatchRecordData.Init(res);
                }
                PVPMatchRecordMgr.SendGetMsgDataFlag = true;
                Messenger.Broadcast("UI_GetPVPRecordData");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendGetRecordData error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendSaveRecordData(int id, bool save)
        {
            try
            {
                List<LocalRecordEntry> list = LoadLocalRecords();
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Id == id || i == id)
                    {
                        LocalRecordEntry e = list[i];
                        e.IsSaved = save ? 1 : 0;
                        list[i] = e;
                        break;
                    }
                }
                SaveLocalRecords(list);
                Messenger.Broadcast("UI_SavePVPRecordData");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendSaveRecordData error: " + ex.Message);
            }
            return true;
        }

        public static bool OnSendSetSimplePVPHideReq(byte bPvpType, byte bIsHide)
        {
            try
            {
                PlayerPrefs.SetInt(PREF_PRIVACY_PREFIX + bPvpType.ToString(), (bIsHide != 0) ? 1 : 0);
                PlayerPrefs.Save();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLocalSystems] OnSendSetSimplePVPHideReq error: " + ex.Message);
            }
            return true;
        }

        public static bool GetLocalSimplePVPHide(byte bPvpType)
        {
            return PlayerPrefs.GetInt(PREF_PRIVACY_PREFIX + bPvpType.ToString(), 0) == 1;
        }
    }
}
