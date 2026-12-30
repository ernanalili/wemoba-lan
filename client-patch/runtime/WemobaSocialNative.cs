using System;
using System.Collections.Generic;
using System.Text;
using LitJson;
using MAMI;
using Moba;
using MOBAProtocol;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaSocialNative
    {
        private static readonly List<JsonData> directory = new List<JsonData>();
        private static readonly List<ulong> installed = new List<ulong>();
        private static readonly int[] kinds = { 1, 11, 12, 13, 14, 15 };
        private static readonly Dictionary<ulong,JsonData> byUid = new Dictionary<ulong,JsonData>();
        private static FChatPanel chat;
        private static int sortKind;

        // Native widgets require a numeric key. Server identity is always the account string.
        internal static ulong Uid(string account)
        {
            if (account == WemobaSocial.Account) return RoleInfoCache.playerID;
            ulong n = 14695981039346656037UL;
            for (int i = 0; i < account.Length; i++) n = unchecked((n ^ account[i]) * 1099511628211UL);
            return (n & 0x0fffffffffffffffUL) | 0x2000000000000000UL;
        }

        private static void Name(byte[] dst, string name)
        {
            int end = name.Length;
            while (end > 0 && Encoding.UTF8.GetByteCount(name.Substring(0, end)) >= dst.Length) end--;
            if (end > 0 && name[end - 1] >= 0xd800 && name[end - 1] <= 0xdbff) end--;
            Array.Clear(dst, 0, dst.Length);
            if (end > 0) GameDataMgr.StringToDBBytes(dst, name.Substring(0, end));
        }

        internal static void Clear()
        {
            // Ensure() is also called by RequestTop and RefreshFriends, which reset checkedAt.
            // Its busy check precedes all bot generation, PlayerPrefs imports and guild seeding.
            GodxLeaderboards.busy = true;
            for (int i = 0; i < GodxLeaderboards.bots.Count; i++)
                OtherPlayersInfoMgr.s_playerRoleInfoDict.Remove(GodxLeaderboards.bots[i].ullRoleID);
            GodxLeaderboards.bots.Clear();
            byUid.Clear();
            SNGFriendDataCache.GetSortedSNGFriendInfoList().Clear();
            GodxLeaderboards.accounts.Clear();
            GodxLeaderboards.boards.Clear();
            GodxLeaderboards.friends.Clear();
            RankDataCache.s_topRankDataMap.Clear();
            RankDataCache.s_topPreveRankDataMap.Clear();
            RankDataCache.s_friendRankDataMap.Clear();
            RankDataCache.s_topAsynOfflineRank.Clear();
            RankDataCache.myTopRank.Clear();
            FriendDataCache.GetSortedGameFriendInfoList().Clear();
            FriendDataCache.GetSortedAddFriSimInfoList().Clear();
            FriendDataCache.GetGameFriendRecommendList().Clear();
            FriendDataCache.GetAllApplyFriAllInfo().Clear();
            FriendDataCache.GetAllApplyOtherFriendList().Clear();
            for (int i = 0; i < installed.Count; i++) OtherPlayersInfoMgr.s_playerRoleInfoDict.Remove(installed[i]);
            installed.Clear();
            directory.Clear();
            Records(null);
        }

        private static void ClickNative(GameObject go)
        {
            for (Transform t = go.transform; t != null; t = t.parent)
            {
                PVPTeamFriendItemCtrl item = t.GetComponent(typeof(PVPTeamFriendItemCtrl)) as PVPTeamFriendItemCtrl;
                FriendItemCtrl friend = t.GetComponent(typeof(FriendItemCtrl)) as FriendItemCtrl;
                if (item == null && friend == null) continue;
                if (item != null && (item.itemData == null || item.itemData.info == null)) return;
                ulong uid = item == null ? friend.UllRoleID : item.itemData.info.ullRoleID;
                JsonData row;
                if (!byUid.TryGetValue(uid,out row)) return;
                if (item != null && item.sendBtn == go) WemobaSocial.Invite((string)row["account"]);
                else WemobaSocialPanel.OpenProfile((string)row["account"]);
                return;
            }
        }

        internal static void BindNative()
        {
            FriendSystemCtrl friends = FriendSystemCtrl.Instance;
            if (friends != null && friends.gameObject.activeInHierarchy)
            {
                GameFriends view = friends.GameFriendsCtrl;
                if (view != null && view.gameObject.activeInHierarchy && view.LabelFriendCount != null)
                    view.LabelFriendCount.text = "全服好友 " + installed.Count;
                Component[] items = friends.gameObject.GetComponentsInChildren(typeof(FriendItemCtrl),false);
                for (int i = 0; i < items.Length; i++)
                {
                    FriendItemCtrl friend = (FriendItemCtrl)items[i];
                    JsonData row;
                    if (!byUid.TryGetValue(friend.UllRoleID,out row)) continue;
                    UIEventListener.Get(friend.gameObject).onClick = ClickNative;
                    friend.m_NameLabel.text = (string)row["nickname"]+" · "+(string)row["account"];
                    friend.m_ScoreLabel.text = WemobaSocialPanel.Status(row);
                }
            }
            PVPTeamPanelCtrl panel = WemobaLanNativeRoomUI.ActiveTeamPanel;
            if (WemobaLanSession.IsOnlineRoom && panel != null && panel.gameObject.activeInHierarchy)
            {
                Component[] items = panel.gameObject.GetComponentsInChildren(typeof(PVPTeamFriendItemCtrl),false);
                for (int i = 0; i < items.Length; i++)
                {
                    PVPTeamFriendItemCtrl item = (PVPTeamFriendItemCtrl)items[i];
                    JsonData row;
                    if (item.itemData == null || item.itemData.info == null ||
                        !byUid.TryGetValue(item.itemData.info.ullRoleID,out row)) continue;
                    UIEventListener.Get(item.sendBtn).onClick = ClickNative;
                    UIEventListener.Get(item.playHead.gameObject).onClick = ClickNative;
                    item.sendBtn.SetActive(WemobaSocial.CanInvite(row));
                    item.hadSendObj.SetActive(false);
                    item.timeTxt.text = "";
                    item.onLineTxt.text = WemobaSocialPanel.Status(row);
                }
            }
            if (chat == null || !chat.gameObject.activeInHierarchy)
                chat = UnityEngine.Object.FindObjectOfType(typeof(FChatPanel)) as FChatPanel;
            if (chat != null && chat.btnSendCost != null && chat.chatSender != null)
                UIEventListener.Get(chat.btnSendCost).onClick = chat.chatSender.OnBtnSendClick;
        }

        private static int Compare(CSSimRole a, CSSimRole b)
        {
            int diff = GodxLeaderboards.Score(b, sortKind).CompareTo(GodxLeaderboards.Score(a, sortKind));
            if (diff != 0) return diff;
            return string.CompareOrdinal((string)byUid[a.ullRoleID]["account"], (string)byUid[b.ullRoleID]["account"]);
        }

        internal static void Directory(JsonData message)
        {
            if ((bool)message["first"]) directory.Clear();
            JsonData rows = message["rows"];
            for (int i = 0; i < rows.Count; i++) directory.Add(rows[i]);
            if (!(bool)message["last"]) return;
            List<CSSimRole> friends = FriendDataCache.GetSortedGameFriendInfoList();
            friends.Clear();
            List<CSSimRole> all = new List<CSSimRole>();
            List<ulong> old = new List<ulong>(installed);
            installed.Clear();
            byUid.Clear();
            GodxLeaderboards.accounts.Clear();
            for (int i = 0; i < directory.Count; i++)
            {
                JsonData row = directory[i];
                string id = (string)row["account"];
                ulong uid = Uid(id);
                bool mine = id == WemobaSocial.Account;
                CSSimRole role;
                if (!OtherPlayersInfoMgr.s_playerRoleInfoDict.TryGetValue(uid, out role) || role == null)
                    role = new CSSimRole();
                role.ullRoleID = uid;
                byUid[uid] = row;
                if (!mine)
                {
                    Name(role.stSimBaseInfo.szName, (string)row["nickname"]);
                    Name(role.stSimSnsInfo.szNickName, id);
                    role.stSimEx.bPvpFlag = 1;
                    CSRoleState state = new CSRoleState();
                    state.ullRoleID = uid;
                    int online = (int)row["state"];
                    state.bOnlineState = (byte)(online == 0 ? 3 : online == 1 ? 1 : 2);
                    PlayerDataManager.Instance.SetPlayerOnlineState(uid,state);
                    friends.Add(role);
                    installed.Add(uid);
                }
                PvpSimpleInfoCS stats = role.stSimEx.stPvpSimpleInfo;
                stats.dwPVPWinNum = U(row,"wins");
                stats.dwPVPFailNum = U(row,"losses");
                stats.dwKillNum = U(row,"kills");
                stats.dwDeathNum = U(row,"deaths");
                stats.dwAssistTime = U(row,"assists");
                stats.dwMvpNum = U(row,"mvp");
                stats.iRankExp = (int)row["points"];
                stats.stPersonalRankInfo.dwFailNum = stats.stPersonalRankInfo.dwWinNum = stats.stPersonalRankInfo.dwKillNum = 0;
                stats.stPersonalRankInfo.dwDeathNum = stats.stPersonalRankInfo.dwAssistTime = stats.stPersonalRankInfo.dwMvpNum = 0;
                role.stSimEx.dwCombatScore = (uint)stats.iRankExp;
                role.stSimEx.dwLastLoginTime = (uint)(LanProtocol.GetLong(row,"last",0)/1000);
                OtherPlayersInfoMgr.AddPlayerRoleInfo(role, false);
                GodxLeaderboards.accounts[uid] = role;
                all.Add(role);
            }
            // IsFriend uses the separate search cache in this client.
            List<CSSimRole> query = FriendDataCache.GetSortedAddFriSimInfoList();
            query.Clear();
            query.AddRange(friends);
            FriendSystemCtrl system = FriendSystemCtrl.Instance;
            if (system != null && system.GameFriendsCtrl != null && system.GameFriendsCtrl.gameObject.activeInHierarchy &&
                system.GameFriendsCtrl.DynamicScrollView != null && system.GameFriendsCtrl.DynamicScrollView.DataList != null &&
                system.GameFriendsCtrl.DynamicScrollView.DataList.Count != friends.Count)
                system.GameFriendsCtrl.OnShow(null);
            for (int i = 0; i < old.Count; i++)
                if (!GodxLeaderboards.accounts.ContainsKey(old[i])) OtherPlayersInfoMgr.s_playerRoleInfoDict.Remove(old[i]);
            for (int k = 0; k < kinds.Length; k++)
            {
                sortKind = kinds[k];
                AplRankTypeId type = (AplRankTypeId)sortKind;
                all.Sort(Compare);
                int count = Math.Min(all.Count, Math.Max(50, RankDataCache.MAX_TOP_RANK_NUM));
                List<CSSimRole> ranked = new List<CSSimRole>(count);
                List<RankDataCache.TopRankData> top = new List<RankDataCache.TopRankData>(count);
                for (int j = 0; j < count; j++)
                {
                    CSSimRole role = all[j];
                    ranked.Add(role);
                    top.Add(new RankDataCache.TopRankData(role.ullRoleID, GodxLeaderboards.Score(role,sortKind), (uint)(j+1)));
                }
                GodxLeaderboards.boards[type] = RankDataCache.s_topRankDataMap[type] = top;
                GodxLeaderboards.friends[type] = RankDataCache.s_friendRankDataMap[type] = ranked;
            }
            directory.Clear();
            RankMainUICtrl rank = RankMainUICtrl.Instance;
            if (rank != null && rank.curShowObj != null && rank.gameObject.activeInHierarchy) rank.RefreshRank();
            Messenger.Broadcast("UI_FriendRefreshGameList");
            Messenger.Broadcast("UI_PlayerOnlineStateRes");
            BindNative();
        }

        private static uint U(JsonData row, string key) { return row == null ? 0u : (uint)(int)row[key]; }

        internal static void Achievement(PvpAchievementInfoCS a)
        {
            if (a == null) return;
            JsonData row = WemobaSocial.Self == null ? null : WemobaSocial.Self["row"];
            a.iRankExp = (int)U(row,"points");
            a.dw1V1Count = U(row,"duels");
            a.dw3V3Count = U(row,"threes");
            a.dw5V5Count = U(row,"fives");
            a.dwWinCount = U(row,"wins");
            a.dwFailCount = U(row,"losses");
            a.dwKillNum = U(row,"kills");
            a.dwAssistNum = U(row,"assists");
            a.dwDeathNum = U(row,"deaths");
            a.dwMvpNum = U(row,"mvp");
            a.dwContinueWinNum = U(row,"streak");
            a.dwMaxContinueWinNum = U(row,"best");
            a.dwMaxKillNum = U(row,"maxKills");
            a.dwDoubleKill = a.dwTripleKill = a.dwFourKill = a.dwFiveKill = a.dwGodLikeNum = 0;
        }

        internal static void ApplySelf()
        {
            Achievement(RoleInfoCache.PvpAchievementInfo);
            if (RoleInfoCache.PlayerBattleInfo != null && RoleInfoCache.PlayerBattleInfo.stPeraonalRankInfo != null)
                Achievement(RoleInfoCache.PlayerBattleInfo.stPeraonalRankInfo.stAchievementInfo);
            if (RoleInfoCache.PlayerBattleInfo != null && RoleInfoCache.PlayerBattleInfo.stPersonalRankBigInfo != null)
                Achievement(RoleInfoCache.PlayerBattleInfo.stPersonalRankBigInfo.stAchievementInfo);
            Records(WemobaSocial.Self);
        }

        internal static void Records(JsonData data)
        {
            PVPMatchRecordMgr.MatchRecordData.Clear();
            PVPMatchRecordMgr.HeroRecordData.Clear();
            CSGetPvpResultRecordRes res = new CSGetPvpResultRecordRes();
            if (data != null)
            {
                JsonData heroes = data["heroes"], history = data["history"];
                int count = Math.Min(heroes.Count, res.astHeroPerformance.Length);
                res.wHeroNum = res.stPersonalRankHeroInfo.wHeroNum = res.stPersonalRankBigInfo.wHeroNum = (ushort)count;
                for (int i = 0; i < count; i++)
                {
                    JsonData h = heroes[i];
                    PVPHeroPerformanceOne hero = res.astHeroPerformance[i];
                    res.stPersonalRankHeroInfo.astHeroPerformance[i] = hero;
                    res.stPersonalRankBigInfo.astHeroPerformance[i] = hero;
                    hero.wHeroID = (ushort)(int)h["hero"];
                    hero.dwSucceedNum = U(h,"wins");
                    hero.dwFailNum = U(h,"losses");
                    hero.wCurUse = (ushort)Math.Min(65535,(int)h["games"]);
                }
                for (int i = 0; i < history.Count; i++)
                    PVPMatchRecordMgr.MatchRecordData.MatchRecordList.Add(Match(history[i]));
            }
            PVPMatchRecordMgr.HeroRecordData.Init(res);
            PVPMatchRecordMgr.personalRankHeroInfo = res.stPersonalRankHeroInfo;
            PVPMatchRecordMgr.personalRankBigHeroInfo = res.stPersonalRankBigInfo;
            PVPMatchRecordMgr.SendGetMsgDataFlag = data != null;
        }

        private static PvpBattleStatisticOneCS Match(JsonData row)
        {
            PvpBattleStatisticOneCS record = new PvpBattleStatisticOneCS();
            record.iMainlandID = (int)row["map"];
            PvpBattleStatistic stat = record.stBattleStatistic;
            string mode = (string)row["mode"];
            stat.iPvpType = mode.StartsWith("1v1") ? 5 : mode.StartsWith("3v3") ? 7 : 11;
            record.iScore = (int)row["delta"];
            stat.iEndTime = (int)(LanProtocol.GetLong(row,"at",0)/1000);
            stat.iTime = (int)row["seconds"];
            int team = (int)row["team"];
            stat.iWinCamp = (bool)row["win"] ? team : 3-team;
            stat.iCampNum = 2;
            stat.astCampStatistic[0].iCampID = 2;
            stat.astCampStatistic[1].iCampID = 1;
            JsonData players = row["players"];
            for (int i = 0; i < players.Count; i++)
            {
                JsonData p = players[i];
                PvpCampStatistic camp = stat.astCampStatistic[2-(int)p["team"]];
                int slot = camp.iPlayerNum++;
                camp.iNameNum = camp.iPlayerNum;
                Name(camp.aszRoleName[slot],(string)p["name"]);
                PvpPlayerStatistic a = camp.astPlayerStatistic[slot];
                a.ullRoleID = Uid((string)p["account"]);
                a.iTeamID = camp.iCampID;
                a.iHeroID = (int)p["hero"];
                a.iStatisticNum = 18;
                a.StatisticData[17] = (ushort)((bool)p["mvp"] ? 1 : 0);
                a.StatisticData[1] = (ushort)(int)p["kills"];
                a.StatisticData[2] = (ushort)(int)p["assists"];
                a.StatisticData[4] = (ushort)(int)p["deaths"];
            }
            return record;
        }
    }
}
