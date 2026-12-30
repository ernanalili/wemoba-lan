using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MAMI_Logic;
using MOBAProtocol;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    public static class WemobaCareerAndReplay
    {
        private const uint CAREER_MAGIC = 0x574D4352u; // "WMCR"
        private const int CAREER_VERSION = 2;
        private const int MAX_UNSAVED_MATCHES = 20;
        private const int MAX_SAVED_MATCHES = 5;
        private const int MAX_DESERIALIZE_COUNT = 256;

        private const string ACH_PREFIX = "Wemoba.CareerAch.v1.";
        private const string ACH_GRADE_EXP_LO = ACH_PREFIX + "GradeExpLo";
        private const string ACH_GRADE_EXP_HI = ACH_PREFIX + "GradeExpHi";
        private const string ACH_WIN_COUNT = ACH_PREFIX + "WinCount";
        private const string ACH_FAIL_COUNT = ACH_PREFIX + "FailCount";
        private const string ACH_MVP_COUNT = ACH_PREFIX + "MvpCount";
        private const string ACH_KILL_NUM = ACH_PREFIX + "KillNum";
        private const string ACH_DEATH_NUM = ACH_PREFIX + "DeathNum";
        private const string ACH_ASSIST_NUM = ACH_PREFIX + "AssistNum";
        private const string ACH_MAX_KILL = ACH_PREFIX + "MaxKill";
        private const string ACH_DOUBLE_KILL = ACH_PREFIX + "DoubleKill";
        private const string ACH_TRIPLE_KILL = ACH_PREFIX + "TripleKill";
        private const string ACH_FOUR_KILL = ACH_PREFIX + "FourKill";
        private const string ACH_FIVE_KILL = ACH_PREFIX + "FiveKill";
        private const string ACH_GODLIKE = ACH_PREFIX + "Godlike";
        private const string ACH_CUR_STREAK = ACH_PREFIX + "CurStreak";
        private const string ACH_MAX_STREAK = ACH_PREFIX + "MaxStreak";

        private sealed class StoredPlayer
        {
            public ulong RoleId;
            public int TeamId;
            public int HeroId;
            public int Money;
            public ushort PlayerLevel;
            public ushort HeroLevel;
            public byte IsPassivePlay;
            public ushort[] Stat1 = new ushort[20];
            public int Stat1Count;
            public int[] Stat2 = new int[40];
            public byte Stat2Count;
            public uint[] Arms = new uint[6];
            public uint ArmCount;
            public int RoleSkillCnt;
            public int[] RoleSkills = new int[3];
            public string RoleName = string.Empty;
        }

        private sealed class StoredCamp
        {
            public int CampId;
            public int KillTowerNum;
            public List<StoredPlayer> Players = new List<StoredPlayer>(5);
        }

        private sealed class StoredMatch
        {
            public byte IsSaved;
            public int MapId;
            public int MatchType;
            public int Score;
            public int WinCamp;
            public int EndReason;
            public int DurationSec;
            public int PvpType;
            public int EndTime;
            public string ReplayFileName = string.Empty;
            public List<StoredCamp> Camps = new List<StoredCamp>(2);
        }

        private sealed class StoredHeroStat
        {
            public ushort HeroId;
            public uint Wins;
            public uint Losses;
            public uint Kills;
            public uint Deaths;
            public uint Assists;
        }

        private static bool _careerLoaded;
        private static readonly List<StoredMatch> _matches = new List<StoredMatch>(32);
        private static readonly List<StoredHeroStat> _heroStats = new List<StoredHeroStat>(64);

        private static string GetCareerFilePath()
        {
            return Application.persistentDataPath + "/wemoba_career_v1.dat";
        }

        public static string GetReplayDirectory()
        {
            return Application.persistentDataPath + "/replays/";
        }

        public static bool HasLocalReplay(string fileName)
        {
            return false;
        }

        public static bool IsSavedMatchListFull()
        {
            EnsureCareerLoaded();
            return CountSavedMatches() >= MAX_SAVED_MATCHES;
        }

        // ====================================================================
        // 1. Career History & Hero Win-Rate Persistence + PVPMatchRecordMgr Loopback
        // ====================================================================

        public static void RecordCompletedMatch(
            PvpBattleStatistic stat,
            bool isWin,
            int mapId,
            int matchType,
            int durationSec,
            string replayFileName)
        {
            RecordCompletedMatch(stat, isWin, mapId, matchType, durationSec);
        }

        public static void RecordCompletedMatch(
            PvpBattleStatistic stat,
            bool isWin,
            int mapId,
            int matchType,
            int durationSec)
        {
            if (stat == null)
            {
                return;
            }

            EnsureCareerLoaded();

            int nowUnix = GetUnixTimestampSeconds();
            int endTime = stat.iEndTime > 0 ? stat.iEndTime : nowUnix;
            if (endTime <= 0)
            {
                endTime = 1;
            }
            // Ensure unique EndTime key for PVPMatchRecordMgr lookup
            for (int i = 0; i < _matches.Count; i++)
            {
                if (_matches[i].EndTime == endTime)
                {
                    endTime++;
                    i = -1;
                }
            }

            StoredMatch rec = new StoredMatch();
            rec.IsSaved = 0;
            rec.MapId = mapId;
            rec.MatchType = matchType != 0 ? matchType : stat.iMatchType;
            rec.Score = isWin ? 1 : 0;
            rec.WinCamp = stat.iWinCamp;
            rec.EndReason = stat.iEndReason;
            rec.DurationSec = durationSec > 0 ? durationSec : stat.iTime;
            rec.PvpType = stat.iPvpType;
            rec.EndTime = endTime;
            rec.ReplayFileName = string.Empty;

            ulong localRoleId = GetLocalRoleId();
            StoredPlayer localPlayer = null;
            StoredPlayer fallbackPlayer = null;

            int campCount = stat.iCampNum;
            if (stat.astCampStatistic == null)
            {
                campCount = 0;
            }
            else if (campCount > stat.astCampStatistic.Length)
            {
                campCount = stat.astCampStatistic.Length;
            }
            if (campCount > 2)
            {
                campCount = 2;
            }

            for (int c = 0; c < campCount; c++)
            {
                PvpCampStatistic srcCamp = stat.astCampStatistic[c];
                if (srcCamp == null)
                {
                    continue;
                }
                StoredCamp dstCamp = new StoredCamp();
                dstCamp.CampId = srcCamp.iCampID;
                dstCamp.KillTowerNum = srcCamp.iKillTowerNum;

                int pCount = srcCamp.iPlayerNum;
                if (srcCamp.astPlayerStatistic == null)
                {
                    pCount = 0;
                }
                else if (pCount > srcCamp.astPlayerStatistic.Length)
                {
                    pCount = srcCamp.astPlayerStatistic.Length;
                }
                if (pCount > 5)
                {
                    pCount = 5;
                }

                for (int p = 0; p < pCount; p++)
                {
                    PvpPlayerStatistic sp = srcCamp.astPlayerStatistic[p];
                    if (sp == null)
                    {
                        continue;
                    }
                    StoredPlayer dp = new StoredPlayer();
                    dp.RoleId = sp.ullRoleID;
                    dp.TeamId = sp.iTeamID;
                    dp.HeroId = sp.iHeroID;
                    dp.Money = sp.iMoney;
                    dp.PlayerLevel = sp.wPlayerLevel;
                    dp.HeroLevel = sp.wHeroLevel;
                    dp.IsPassivePlay = sp.bIsPassivePlay;

                    int s1 = sp.iStatisticNum;
                    if (sp.StatisticData == null)
                    {
                        s1 = 0;
                    }
                    else
                    {
                        if (s1 > sp.StatisticData.Length) s1 = sp.StatisticData.Length;
                        if (s1 > 20) s1 = 20;
                    }
                    dp.Stat1Count = s1;
                    for (int k = 0; k < s1; k++)
                    {
                        dp.Stat1[k] = sp.StatisticData[k];
                    }

                    int s2 = sp.bStaticsNum2;
                    if (sp.StatisticData2 == null)
                    {
                        s2 = 0;
                    }
                    else
                    {
                        if (s2 > sp.StatisticData2.Length) s2 = sp.StatisticData2.Length;
                        if (s2 > 40) s2 = 40;
                    }
                    dp.Stat2Count = (byte)s2;
                    for (int k = 0; k < s2; k++)
                    {
                        dp.Stat2[k] = sp.StatisticData2[k];
                    }

                    uint armNum = sp.dwArmNum;
                    if (sp.ArmList == null)
                    {
                        armNum = 0;
                    }
                    else
                    {
                        if (armNum > (uint)sp.ArmList.Length) armNum = (uint)sp.ArmList.Length;
                        if (armNum > 6u) armNum = 6u;
                    }
                    dp.ArmCount = armNum;
                    for (int k = 0; k < (int)armNum; k++)
                    {
                        dp.Arms[k] = sp.ArmList[k];
                    }

                    if (sp.stRoleSkill != null)
                    {
                        int skillCnt = sp.stRoleSkill.iSkillCnt;
                        if (skillCnt < 0) skillCnt = 0;
                        if (skillCnt > 3) skillCnt = 3;
                        dp.RoleSkillCnt = skillCnt;
                        if (sp.stRoleSkill.SkillList != null)
                        {
                            for (int k = 0; k < skillCnt && k < sp.stRoleSkill.SkillList.Length; k++)
                            {
                                dp.RoleSkills[k] = sp.stRoleSkill.SkillList[k];
                            }
                        }
                    }

                    if (srcCamp.aszRoleName != null && p < srcCamp.iNameNum && p < srcCamp.aszRoleName.Length && srcCamp.aszRoleName[p] != null)
                    {
                        dp.RoleName = DecodeUtf8NullTerminated(srcCamp.aszRoleName[p]);
                    }

                    dstCamp.Players.Add(dp);

                    if (fallbackPlayer == null)
                    {
                        fallbackPlayer = dp;
                    }
                    if (localRoleId != 0ul && dp.RoleId == localRoleId)
                    {
                        localPlayer = dp;
                    }
                }
                rec.Camps.Add(dstCamp);
            }

            _matches.Insert(0, rec);
            SortMatchesDescending();
            PruneMatches();

            StoredPlayer heroOwner = localPlayer ?? fallbackPlayer;
            if (heroOwner != null && heroOwner.HeroId > 0)
            {
                uint kills = heroOwner.Stat1Count > 1 ? (uint)heroOwner.Stat1[1] : 0u;
                uint assists = heroOwner.Stat1Count > 2 ? (uint)heroOwner.Stat1[2] : 0u;
                uint deaths = heroOwner.Stat1Count > 4 ? (uint)heroOwner.Stat1[4] : 0u;
                UpdateHeroStat((ushort)heroOwner.HeroId, isWin, kills, deaths, assists);
            }

            SaveCareerToDisk();
            if (!WemobaAccountAuth.IsLoggedIn) RefreshInMemoryMatchAndHeroRecords();
        }

        private static void RefreshInMemoryMatchAndHeroRecords()
        {
            CSGetPvpResultRecordRes res = new CSGetPvpResultRecordRes();

            int recCount = _matches.Count;
            if (recCount > 15)
            {
                recCount = 15;
            }
            res.bNum = (byte)recCount;
            for (int i = 0; i < recCount; i++)
            {
                res.astRecord[i] = BuildProtocolMatchRecord(_matches[i]);
            }

            int heroCount = _heroStats.Count;
            if (heroCount > 200)
            {
                heroCount = 200;
            }
            res.wHeroNum = (ushort)heroCount;
            res.stPersonalRankHeroInfo.wHeroNum = (ushort)heroCount;
            res.stPersonalRankBigInfo.wHeroNum = (ushort)heroCount;
            for (int i = 0; i < heroCount; i++)
            {
                StoredHeroStat hs = _heroStats[i];
                FillHeroPerformance(res.astHeroPerformance[i], hs);
                FillHeroPerformance(res.stPersonalRankHeroInfo.astHeroPerformance[i], hs);
                FillHeroPerformance(res.stPersonalRankBigInfo.astHeroPerformance[i], hs);
            }

            PVPMatchRecordMgr.MatchRecordData.Clear();
            List<PvpBattleStatisticOneCS> list = PVPMatchRecordMgr.MatchRecordData.MatchRecordList;
            if (list != null)
            {
                for (int i = 0; i < recCount; i++)
                {
                    list.Add(res.astRecord[i]);
                }
            }
            PVPMatchRecordMgr.HeroRecordData.Clear();
            PVPMatchRecordMgr.HeroRecordData.Init(res);
            PVPMatchRecordMgr.personalRankHeroInfo = res.stPersonalRankHeroInfo;
            PVPMatchRecordMgr.personalRankBigHeroInfo = res.stPersonalRankBigInfo;
            PVPMatchRecordMgr.SendGetMsgDataFlag = true;
        }

        public static bool InterceptSendGetRecordData()
        {
            if (WemobaAccountAuth.IsLoggedIn) WemobaSocialNative.Records(WemobaSocial.Self);
            else
            {
                EnsureCareerLoaded();
                RefreshInMemoryMatchAndHeroRecords();
            }

            Messenger.Broadcast("UI_GetPVPRecordData");
            Messenger.Broadcast("UI_UpdatePVPRecordData");
            return true;
        }

        public static bool InterceptSendSaveRecordData(int recordIdx, bool save)
        {
            if (WemobaAccountAuth.IsLoggedIn)
            {
                WemobaLanNativeRoomUI.ShowToast("联机战绩由服务器保留最近 20 场");
                return true;
            }
            EnsureCareerLoaded();

            StoredMatch target = null;
            for (int i = 0; i < _matches.Count; i++)
            {
                if (_matches[i].EndTime == recordIdx)
                {
                    target = _matches[i];
                    break;
                }
            }
            if (target == null && recordIdx >= 0 && recordIdx < _matches.Count)
            {
                target = _matches[recordIdx];
            }

            int resolvedRecordId = recordIdx;
            if (target != null)
            {
                resolvedRecordId = target.EndTime;
                if (save)
                {
                    int savedCount = CountSavedMatches();
                    if (target.IsSaved == 0 && savedCount >= MAX_SAVED_MATCHES)
                    {
                        save = false;
                    }
                    else
                    {
                        target.IsSaved = 1;
                    }
                }
                else
                {
                    target.IsSaved = 0;
                }
                PruneMatches();
                SaveCareerToDisk();
            }

            CSMsgResUnion union = new CSMsgResUnion();
            union.stResOK = new CSMsgResBodyOK();
            union.stResOK.stBody = new CSMsgResBodyUnion();
            CSSavePvpResultRecordRes saveRes = new CSSavePvpResultRecordRes();
            saveRes.iRecordID = resolvedRecordId;
            saveRes.iIsSave = save ? 1 : 0;
            union.stResOK.stBody.stSavePvpResultRecordRes = saveRes;

            PVPMatchRecordMgr.MatchRecordData.Save(saveRes);
            Messenger.Broadcast("UI_SavePVPRecordData");
            return true;
        }

        // ====================================================================
        // 2. 25-Tier Career Military Grade & Multi-Kill Achievement Persistence
        // ====================================================================

        public static void AccumulateCareerAchievements(
            bool isWin,
            bool isMvp,
            int kills,
            int deaths,
            int assists,
            int maxMultiKill,
            bool isGodlike)
        {
            ulong gradeExp = ReadUInt64Pref(ACH_GRADE_EXP_LO, ACH_GRADE_EXP_HI);
            ulong deltaExp = isWin ? 120ul : 50ul;
            if (isMvp)
            {
                deltaExp += 40ul;
            }
            gradeExp += deltaExp;
            WriteUInt64Pref(ACH_GRADE_EXP_LO, ACH_GRADE_EXP_HI, gradeExp);

            if (isWin)
            {
                AddIntPref(ACH_WIN_COUNT, 1);
                int curStreak = PlayerPrefs.GetInt(ACH_CUR_STREAK, 0) + 1;
                PlayerPrefs.SetInt(ACH_CUR_STREAK, curStreak);
                int maxStreak = PlayerPrefs.GetInt(ACH_MAX_STREAK, 0);
                if (curStreak > maxStreak)
                {
                    PlayerPrefs.SetInt(ACH_MAX_STREAK, curStreak);
                }
            }
            else
            {
                AddIntPref(ACH_FAIL_COUNT, 1);
                PlayerPrefs.SetInt(ACH_CUR_STREAK, 0);
            }

            if (isMvp)
            {
                AddIntPref(ACH_MVP_COUNT, 1);
            }
            if (kills > 0)
            {
                AddIntPref(ACH_KILL_NUM, kills);
                int maxKill = PlayerPrefs.GetInt(ACH_MAX_KILL, 0);
                if (kills > maxKill)
                {
                    PlayerPrefs.SetInt(ACH_MAX_KILL, kills);
                }
            }
            if (deaths > 0)
            {
                AddIntPref(ACH_DEATH_NUM, deaths);
            }
            if (assists > 0)
            {
                AddIntPref(ACH_ASSIST_NUM, assists);
            }

            if (maxMultiKill >= 5)
            {
                AddIntPref(ACH_FIVE_KILL, 1);
            }
            else if (maxMultiKill == 4)
            {
                AddIntPref(ACH_FOUR_KILL, 1);
            }
            else if (maxMultiKill == 3)
            {
                AddIntPref(ACH_TRIPLE_KILL, 1);
            }
            else if (maxMultiKill == 2)
            {
                AddIntPref(ACH_DOUBLE_KILL, 1);
            }

            if (isGodlike)
            {
                AddIntPref(ACH_GODLIKE, 1);
            }

            PlayerPrefs.Save();
        }

        public static void HydrateRoleAchievementInfo(PvpAchievementInfoCS info)
        {
            if (WemobaAccountAuth.IsLoggedIn)
            {
                WemobaSocialNative.Achievement(info);
                return;
            }
            if (info == null)
            {
                return;
            }

            ulong gradeExp = ReadUInt64Pref(ACH_GRADE_EXP_LO, ACH_GRADE_EXP_HI);
            if (gradeExp > info.ullGradeExp)
            {
                info.ullGradeExp = gradeExp;
            }

            uint winCount = ReadUInt32Pref(ACH_WIN_COUNT);
            if (winCount > info.dwWinCount) info.dwWinCount = winCount;

            uint failCount = ReadUInt32Pref(ACH_FAIL_COUNT);
            if (failCount > info.dwFailCount) info.dwFailCount = failCount;

            uint mvpCount = ReadUInt32Pref(ACH_MVP_COUNT);
            if (mvpCount > info.dwMvpNum) info.dwMvpNum = mvpCount;

            uint killNum = ReadUInt32Pref(ACH_KILL_NUM);
            if (killNum > info.dwKillNum) info.dwKillNum = killNum;

            uint deathNum = ReadUInt32Pref(ACH_DEATH_NUM);
            if (deathNum > info.dwDeathNum) info.dwDeathNum = deathNum;

            uint assistNum = ReadUInt32Pref(ACH_ASSIST_NUM);
            if (assistNum > info.dwAssistNum) info.dwAssistNum = assistNum;

            uint maxKill = ReadUInt32Pref(ACH_MAX_KILL);
            if (maxKill > info.dwMaxKillNum) info.dwMaxKillNum = maxKill;

            uint doubleKill = ReadUInt32Pref(ACH_DOUBLE_KILL);
            if (doubleKill > info.dwDoubleKill) info.dwDoubleKill = doubleKill;

            uint tripleKill = ReadUInt32Pref(ACH_TRIPLE_KILL);
            if (tripleKill > info.dwTripleKill) info.dwTripleKill = tripleKill;

            uint fourKill = ReadUInt32Pref(ACH_FOUR_KILL);
            if (fourKill > info.dwFourKill) info.dwFourKill = fourKill;

            uint fiveKill = ReadUInt32Pref(ACH_FIVE_KILL);
            if (fiveKill > info.dwFiveKill) info.dwFiveKill = fiveKill;

            uint godlike = ReadUInt32Pref(ACH_GODLIKE);
            if (godlike > info.dwGodLikeNum) info.dwGodLikeNum = godlike;

            uint curStreak = ReadUInt32Pref(ACH_CUR_STREAK);
            info.dwContinueWinNum = curStreak;

            uint maxStreak = ReadUInt32Pref(ACH_MAX_STREAK);
            if (maxStreak > info.dwMaxContinueWinNum) info.dwMaxContinueWinNum = maxStreak;

            try
            {
                if (RoleInfoCache.PlayerBattleInfo != null &&
                    RoleInfoCache.PlayerBattleInfo.stPeraonalRankInfo != null &&
                    RoleInfoCache.PlayerBattleInfo.stPeraonalRankInfo.stAchievementInfo != null &&
                    RoleInfoCache.PlayerBattleInfo.stPeraonalRankInfo.stAchievementInfo != info)
                {
                    PvpAchievementInfoCS rankAch = RoleInfoCache.PlayerBattleInfo.stPeraonalRankInfo.stAchievementInfo;
                    rankAch.ullGradeExp = info.ullGradeExp;
                    rankAch.dwWinCount = info.dwWinCount;
                    rankAch.dwFailCount = info.dwFailCount;
                    rankAch.dwMvpNum = info.dwMvpNum;
                    rankAch.dwKillNum = info.dwKillNum;
                    rankAch.dwDeathNum = info.dwDeathNum;
                    rankAch.dwAssistNum = info.dwAssistNum;
                    rankAch.dwMaxKillNum = info.dwMaxKillNum;
                    rankAch.dwDoubleKill = info.dwDoubleKill;
                    rankAch.dwTripleKill = info.dwTripleKill;
                    rankAch.dwFourKill = info.dwFourKill;
                    rankAch.dwFiveKill = info.dwFiveKill;
                    rankAch.dwGodLikeNum = info.dwGodLikeNum;
                    rankAch.dwContinueWinNum = info.dwContinueWinNum;
                    rankAch.dwMaxContinueWinNum = info.dwMaxContinueWinNum;
                }
            }
            catch
            {
            }
        }

        // ====================================================================
        // 3. Offline Ranked Win-Streak Bonus & Loss-MVP Protection
        // ====================================================================

        public static int ComputeRankedPointsDelta(bool isWin, bool isMvp, int winStreak, int currentPoints)
        {
            if (isWin)
            {
                int bonus = winStreak >= 3 ? 50 : 0;
                return 200 + bonus;
            }

            int loss = isMvp ? -90 : -180;
            if (currentPoints + loss < 0)
            {
                return -currentPoints;
            }
            return loss;
        }

        // ====================================================================
        // 4. Local Replay Recording Stubs (Plan A: disabled, no .wrep files written)
        // ====================================================================

        public static void BeginLocalReplayRecording(
            int mapId,
            int matchType,
            int seed,
            int[] blueHeroes,
            int[] redHeroes)
        {
        }

        public static void RecordLocalReplayFrame(int frameIdx, List<BattleInput> inputs)
        {
        }

        public static string FinishLocalReplayRecording()
        {
            return string.Empty;
        }

        // ====================================================================
        // Internal Persistence & Protocol Helpers
        // ====================================================================

        private static void EnsureCareerLoaded()
        {
            if (_careerLoaded)
            {
                return;
            }
            _careerLoaded = true;
            _matches.Clear();
            _heroStats.Clear();

            string path = GetCareerFilePath();
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (BinaryReader br = new BinaryReader(fs, Encoding.UTF8))
                {
                    uint magic = br.ReadUInt32();
                    if (magic != CAREER_MAGIC)
                    {
                        return;
                    }
                    int version = br.ReadInt32();
                    if (version != 1 && version != CAREER_VERSION)
                    {
                        return;
                    }

                    int matchCount = br.ReadInt32();
                    if (matchCount < 0 || matchCount > MAX_DESERIALIZE_COUNT)
                    {
                        return;
                    }
                    for (int i = 0; i < matchCount; i++)
                    {
                        StoredMatch m = new StoredMatch();
                        m.IsSaved = br.ReadByte();
                        m.MapId = br.ReadInt32();
                        m.MatchType = br.ReadInt32();
                        m.Score = br.ReadInt32();
                        m.WinCamp = br.ReadInt32();
                        m.EndReason = br.ReadInt32();
                        m.DurationSec = br.ReadInt32();
                        m.PvpType = br.ReadInt32();
                        m.EndTime = br.ReadInt32();
                        m.ReplayFileName = br.ReadString();

                        int campCount = br.ReadInt32();
                        if (campCount < 0 || campCount > MAX_DESERIALIZE_COUNT)
                        {
                            _matches.Clear();
                            _heroStats.Clear();
                            return;
                        }
                        for (int c = 0; c < campCount; c++)
                        {
                            StoredCamp camp = new StoredCamp();
                            camp.CampId = br.ReadInt32();
                            camp.KillTowerNum = br.ReadInt32();
                            int pCount = br.ReadInt32();
                            if (pCount < 0 || pCount > MAX_DESERIALIZE_COUNT)
                            {
                                _matches.Clear();
                                _heroStats.Clear();
                                return;
                            }
                            for (int p = 0; p < pCount; p++)
                            {
                                StoredPlayer pl = new StoredPlayer();
                                pl.RoleId = br.ReadUInt64();
                                pl.TeamId = br.ReadInt32();
                                pl.HeroId = br.ReadInt32();
                                pl.Money = br.ReadInt32();
                                pl.PlayerLevel = br.ReadUInt16();
                                pl.HeroLevel = br.ReadUInt16();
                                pl.IsPassivePlay = br.ReadByte();
                                pl.RoleName = br.ReadString();

                                int rawS1 = br.ReadInt32();
                                if (rawS1 < 0 || rawS1 > MAX_DESERIALIZE_COUNT)
                                {
                                    _matches.Clear();
                                    _heroStats.Clear();
                                    return;
                                }
                                pl.Stat1Count = rawS1 > 20 ? 20 : rawS1;
                                for (int k = 0; k < rawS1; k++)
                                {
                                    ushort v = br.ReadUInt16();
                                    if (k < 20)
                                    {
                                        pl.Stat1[k] = v;
                                    }
                                }

                                int rawS2 = br.ReadByte();
                                pl.Stat2Count = (byte)(rawS2 > 40 ? 40 : rawS2);
                                for (int k = 0; k < rawS2; k++)
                                {
                                    int v = br.ReadInt32();
                                    if (k < 40)
                                    {
                                        pl.Stat2[k] = v;
                                    }
                                }

                                uint rawArmCount = br.ReadUInt32();
                                if (rawArmCount > (uint)MAX_DESERIALIZE_COUNT)
                                {
                                    _matches.Clear();
                                    _heroStats.Clear();
                                    return;
                                }
                                pl.ArmCount = rawArmCount > 6u ? 6u : rawArmCount;
                                for (int k = 0; k < (int)rawArmCount; k++)
                                {
                                    uint v = br.ReadUInt32();
                                    if (k < 6)
                                    {
                                        pl.Arms[k] = v;
                                    }
                                }

                                if (version >= 2)
                                {
                                    int rawSkillCnt = br.ReadInt32();
                                    if (rawSkillCnt < 0 || rawSkillCnt > MAX_DESERIALIZE_COUNT)
                                    {
                                        _matches.Clear();
                                        _heroStats.Clear();
                                        return;
                                    }
                                    pl.RoleSkillCnt = rawSkillCnt > 3 ? 3 : rawSkillCnt;
                                    for (int k = 0; k < rawSkillCnt; k++)
                                    {
                                        int sk = br.ReadInt32();
                                        if (k < 3)
                                        {
                                            pl.RoleSkills[k] = sk;
                                        }
                                    }
                                }

                                camp.Players.Add(pl);
                            }
                            m.Camps.Add(camp);
                        }
                        _matches.Add(m);
                    }

                    int heroCount = br.ReadInt32();
                    if (heroCount < 0 || heroCount > MAX_DESERIALIZE_COUNT)
                    {
                        _matches.Clear();
                        _heroStats.Clear();
                        return;
                    }
                    for (int i = 0; i < heroCount; i++)
                    {
                        StoredHeroStat hs = new StoredHeroStat();
                        hs.HeroId = br.ReadUInt16();
                        hs.Wins = br.ReadUInt32();
                        hs.Losses = br.ReadUInt32();
                        hs.Kills = br.ReadUInt32();
                        hs.Deaths = br.ReadUInt32();
                        hs.Assists = br.ReadUInt32();
                        _heroStats.Add(hs);
                    }
                }
            }
            catch
            {
                _matches.Clear();
                _heroStats.Clear();
            }
        }

        private static void SaveCareerToDisk()
        {
            string path = GetCareerFilePath();
            string tmpPath = path + ".tmp";
            try
            {
                using (FileStream fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (BinaryWriter bw = new BinaryWriter(fs, Encoding.UTF8))
                {
                    bw.Write(CAREER_MAGIC);
                    bw.Write(CAREER_VERSION);

                    bw.Write(_matches.Count);
                    for (int i = 0; i < _matches.Count; i++)
                    {
                        StoredMatch m = _matches[i];
                        bw.Write(m.IsSaved);
                        bw.Write(m.MapId);
                        bw.Write(m.MatchType);
                        bw.Write(m.Score);
                        bw.Write(m.WinCamp);
                        bw.Write(m.EndReason);
                        bw.Write(m.DurationSec);
                        bw.Write(m.PvpType);
                        bw.Write(m.EndTime);
                        bw.Write(m.ReplayFileName ?? string.Empty);

                        bw.Write(m.Camps.Count);
                        for (int c = 0; c < m.Camps.Count; c++)
                        {
                            StoredCamp camp = m.Camps[c];
                            bw.Write(camp.CampId);
                            bw.Write(camp.KillTowerNum);
                            bw.Write(camp.Players.Count);
                            for (int p = 0; p < camp.Players.Count; p++)
                            {
                                StoredPlayer pl = camp.Players[p];
                                bw.Write(pl.RoleId);
                                bw.Write(pl.TeamId);
                                bw.Write(pl.HeroId);
                                bw.Write(pl.Money);
                                bw.Write(pl.PlayerLevel);
                                bw.Write(pl.HeroLevel);
                                bw.Write(pl.IsPassivePlay);
                                bw.Write(pl.RoleName ?? string.Empty);

                                bw.Write(pl.Stat1Count);
                                for (int k = 0; k < pl.Stat1Count; k++)
                                {
                                    bw.Write(pl.Stat1[k]);
                                }

                                bw.Write(pl.Stat2Count);
                                for (int k = 0; k < pl.Stat2Count; k++)
                                {
                                    bw.Write(pl.Stat2[k]);
                                }

                                bw.Write(pl.ArmCount);
                                for (int k = 0; k < (int)pl.ArmCount; k++)
                                {
                                    bw.Write(pl.Arms[k]);
                                }

                                bw.Write(pl.RoleSkillCnt);
                                for (int k = 0; k < pl.RoleSkillCnt; k++)
                                {
                                    bw.Write(pl.RoleSkills[k]);
                                }
                            }
                        }
                    }

                    bw.Write(_heroStats.Count);
                    for (int i = 0; i < _heroStats.Count; i++)
                    {
                        StoredHeroStat hs = _heroStats[i];
                        bw.Write(hs.HeroId);
                        bw.Write(hs.Wins);
                        bw.Write(hs.Losses);
                        bw.Write(hs.Kills);
                        bw.Write(hs.Deaths);
                        bw.Write(hs.Assists);
                    }
                }

                File.Copy(tmpPath, path, true);
                File.Delete(tmpPath);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                }
            }
        }

        private static PvpBattleStatisticOneCS BuildProtocolMatchRecord(StoredMatch m)
        {
            PvpBattleStatisticOneCS dst = new PvpBattleStatisticOneCS();
            dst.bIsSaved = m.IsSaved;
            dst.iMatchType = m.MatchType;
            dst.iScore = m.Score;
            dst.iMainlandID = m.MapId;
            dst.stBattleStatistic.iWinCamp = m.WinCamp;
            dst.stBattleStatistic.iEndReason = m.EndReason;
            dst.stBattleStatistic.iTime = m.DurationSec;
            dst.stBattleStatistic.iPvpType = m.PvpType;
            dst.stBattleStatistic.iEndTime = m.EndTime;
            dst.stBattleStatistic.iMatchType = m.MatchType;

            int campCount = m.Camps.Count > 2 ? 2 : m.Camps.Count;
            dst.stBattleStatistic.iCampNum = campCount;

            for (int c = 0; c < campCount; c++)
            {
                StoredCamp sc = m.Camps[c];
                PvpCampStatistic dc = dst.stBattleStatistic.astCampStatistic[c];
                dc.iCampID = sc.CampId;
                dc.iKillTowerNum = sc.KillTowerNum;

                int pCount = sc.Players.Count > 5 ? 5 : sc.Players.Count;
                dc.iPlayerNum = pCount;
                dc.iNameNum = pCount;

                for (int p = 0; p < pCount; p++)
                {
                    StoredPlayer sp = sc.Players[p];
                    PvpPlayerStatistic dp = dc.astPlayerStatistic[p];
                    dp.ullRoleID = sp.RoleId;
                    dp.iTeamID = sp.TeamId;
                    dp.iHeroID = sp.HeroId;
                    dp.iMoney = sp.Money;
                    dp.wPlayerLevel = sp.PlayerLevel;
                    dp.wHeroLevel = sp.HeroLevel;
                    dp.bIsPassivePlay = sp.IsPassivePlay;

                    dp.iStatisticNum = sp.Stat1Count;
                    for (int k = 0; k < sp.Stat1Count; k++)
                    {
                        dp.StatisticData[k] = sp.Stat1[k];
                    }

                    dp.bStaticsNum2 = sp.Stat2Count;
                    for (int k = 0; k < sp.Stat2Count; k++)
                    {
                        dp.StatisticData2[k] = sp.Stat2[k];
                    }

                    dp.dwArmNum = sp.ArmCount;
                    for (int k = 0; k < (int)sp.ArmCount; k++)
                    {
                        dp.ArmList[k] = sp.Arms[k];
                    }

                    if (dp.stRoleSkill != null)
                    {
                        dp.stRoleSkill.iSkillCnt = sp.RoleSkillCnt;
                        if (dp.stRoleSkill.SkillList != null)
                        {
                            for (int k = 0; k < sp.RoleSkillCnt && k < dp.stRoleSkill.SkillList.Length; k++)
                            {
                                dp.stRoleSkill.SkillList[k] = sp.RoleSkills[k];
                            }
                        }
                    }

                    WriteUtf8Fixed(dc.aszRoleName[p], sp.RoleName);
                }
            }

            return dst;
        }

        private static void FillHeroPerformance(PVPHeroPerformanceOne dst, StoredHeroStat src)
        {
            dst.wHeroID = src.HeroId;
            dst.dwSucceedNum = src.Wins;
            dst.dwFailNum = src.Losses;
            uint total = src.Wins + src.Losses;
            dst.wCurUse = total > 65535u ? (ushort)65535 : (ushort)total;
            dst.wLastUse = dst.wCurUse;
        }

        private static void UpdateHeroStat(ushort heroId, bool isWin, uint kills, uint deaths, uint assists)
        {
            StoredHeroStat target = null;
            for (int i = 0; i < _heroStats.Count; i++)
            {
                if (_heroStats[i].HeroId == heroId)
                {
                    target = _heroStats[i];
                    break;
                }
            }
            if (target == null)
            {
                target = new StoredHeroStat();
                target.HeroId = heroId;
                _heroStats.Add(target);
            }

            if (isWin) target.Wins++;
            else target.Losses++;

            target.Kills += kills;
            target.Deaths += deaths;
            target.Assists += assists;

            SortHeroStatsDescending();
        }

        private static void SortMatchesDescending()
        {
            for (int i = 1; i < _matches.Count; i++)
            {
                StoredMatch key = _matches[i];
                int j = i - 1;
                while (j >= 0 && _matches[j].EndTime < key.EndTime)
                {
                    _matches[j + 1] = _matches[j];
                    j--;
                }
                _matches[j + 1] = key;
            }
        }

        private static void SortHeroStatsDescending()
        {
            for (int i = 1; i < _heroStats.Count; i++)
            {
                StoredHeroStat key = _heroStats[i];
                uint keyTotal = key.Wins + key.Losses;
                int j = i - 1;
                while (j >= 0 && (_heroStats[j].Wins + _heroStats[j].Losses) < keyTotal)
                {
                    _heroStats[j + 1] = _heroStats[j];
                    j--;
                }
                _heroStats[j + 1] = key;
            }
        }

        private static int CountSavedMatches()
        {
            int count = 0;
            for (int i = 0; i < _matches.Count; i++)
            {
                if (_matches[i].IsSaved != 0)
                {
                    count++;
                }
            }
            return count;
        }

        private static void PruneMatches()
        {
            int unsaved = 0;
            int saved = 0;
            for (int i = 0; i < _matches.Count; i++)
            {
                if (_matches[i].IsSaved != 0)
                {
                    saved++;
                    if (saved > MAX_SAVED_MATCHES)
                    {
                        _matches.RemoveAt(i);
                        i--;
                    }
                }
                else
                {
                    unsaved++;
                    if (unsaved > MAX_UNSAVED_MATCHES)
                    {
                        _matches.RemoveAt(i);
                        i--;
                    }
                }
            }
        }

        private static ulong GetLocalRoleId()
        {
            try
            {
                return RoleInfoCache.playerID;
            }
            catch
            {
                return 0ul;
            }
        }

        private static int GetUnixTimestampSeconds()
        {
            TimeSpan span = DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return (int)span.TotalSeconds;
        }

        private static string DecodeUtf8NullTerminated(byte[] raw)
        {
            if (raw == null || raw.Length == 0)
            {
                return string.Empty;
            }
            int len = 0;
            while (len < raw.Length && raw[len] != 0)
            {
                len++;
            }
            if (len == 0)
            {
                return string.Empty;
            }
            return Encoding.UTF8.GetString(raw, 0, len);
        }

        private static void WriteUtf8Fixed(byte[] dst, string text)
        {
            if (dst == null || dst.Length == 0)
            {
                return;
            }
            Array.Clear(dst, 0, dst.Length);
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            byte[] src = Encoding.UTF8.GetBytes(text);
            int copyLen = src.Length;
            if (copyLen >= dst.Length)
            {
                copyLen = dst.Length - 1;
            }
            if (copyLen > 0)
            {
                Buffer.BlockCopy(src, 0, dst, 0, copyLen);
            }
        }

        private static int[] CopyIntArray(int[] src)
        {
            if (src == null || src.Length == 0)
            {
                return new int[0];
            }
            int[] dst = new int[src.Length];
            for (int i = 0; i < src.Length; i++)
            {
                dst[i] = src[i];
            }
            return dst;
        }

        private static ulong ReadUInt64Pref(string keyLo, string keyHi)
        {
            uint lo = (uint)PlayerPrefs.GetInt(keyLo, 0);
            uint hi = (uint)PlayerPrefs.GetInt(keyHi, 0);
            return ((ulong)hi << 32) | (ulong)lo;
        }

        private static void WriteUInt64Pref(string keyLo, string keyHi, ulong val)
        {
            PlayerPrefs.SetInt(keyLo, (int)(val & 0xFFFFFFFFul));
            PlayerPrefs.SetInt(keyHi, (int)((val >> 32) & 0xFFFFFFFFul));
        }

        private static uint ReadUInt32Pref(string key)
        {
            int v = PlayerPrefs.GetInt(key, 0);
            return v > 0 ? (uint)v : 0u;
        }

        private static void AddIntPref(string key, int delta)
        {
            int cur = PlayerPrefs.GetInt(key, 0);
            PlayerPrefs.SetInt(key, cur + delta);
        }
    }
}
