using System;
using System.Collections.Generic;
using System.Reflection;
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
        private static readonly Dictionary<ulong, JsonData> byUid = new Dictionary<ulong, JsonData>();
        private static readonly Dictionary<string, JsonData> byAccount = new Dictionary<string, JsonData>(StringComparer.OrdinalIgnoreCase);
        private static string inviteOwner;
        private static readonly Dictionary<string, float> inviteSentUntil = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private static readonly FieldInfo DetailRoleField = typeof(FriendDetailNewCtrl).GetField(
            "m_roleID", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static FChatPanel chat;
        private static int sortKind;

        internal static ulong Uid(string account)
        {
            if (string.IsNullOrEmpty(account)) return 0UL;
            if (account == WemobaSocial.Account && RoleInfoCache.playerID != 0UL) return RoleInfoCache.playerID;
            ulong n = 14695981039346656037UL;
            for (int i = 0; i < account.Length; i++) n = unchecked((n ^ account[i]) * 1099511628211UL);
            return (n & 0x0fffffffffffffffUL) | 0x2000000000000000UL;
        }

        internal static string AccountForUid(ulong uid)
        {
            if (uid == 0UL) return null;
            if (uid == RoleInfoCache.playerID && !string.IsNullOrEmpty(WemobaSocial.Account)) return WemobaSocial.Account;
            JsonData row;
            if (byUid.TryGetValue(uid, out row) && row != null)
                return LanProtocol.GetString(row, "account", "");
            return null;
        }

        internal static JsonData GetRowForAccount(string account)
        {
            if (string.IsNullOrEmpty(account)) return null;
            JsonData row;
            return byAccount.TryGetValue(account, out row) ? row : null;
        }

        internal static void Name(byte[] dst, string name)
        {
            if (dst == null) return;
            if (name == null) name = "";
            int end = name.Length;
            while (end > 0 && Encoding.UTF8.GetByteCount(name.Substring(0, end)) >= dst.Length) end--;
            if (end > 0 && name[end - 1] >= 0xd800 && name[end - 1] <= 0xdbff) end--;
            Array.Clear(dst, 0, dst.Length);
            if (end > 0) GameDataMgr.StringToDBBytes(dst, name.Substring(0, end));
        }

        internal static void Clear()
        {
            GodxLeaderboards.busy = true;
            for (int i = 0; i < GodxLeaderboards.bots.Count; i++)
                OtherPlayersInfoMgr.s_playerRoleInfoDict.Remove(GodxLeaderboards.bots[i].ullRoleID);
            GodxLeaderboards.bots.Clear();
            byUid.Clear();
            byAccount.Clear();
            if (!WemobaAccountAuth.IsLoggedIn || inviteOwner != WemobaSocial.Account)
            {
                inviteSentUntil.Clear();
                inviteOwner = null;
            }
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
            for (int i = 0; i < installed.Count; i++)
                OtherPlayersInfoMgr.s_playerRoleInfoDict.Remove(installed[i]);
            installed.Clear();
            directory.Clear();
            Records(null);
        }

        private static void ClickNative(GameObject go)
        {
            if (go == null) return;
            for (Transform t = go.transform; t != null; t = t.parent)
            {
                PVPTeamFriendItemCtrl item = t.GetComponent(typeof(PVPTeamFriendItemCtrl)) as PVPTeamFriendItemCtrl;
                FriendItemCtrl friend = t.GetComponent(typeof(FriendItemCtrl)) as FriendItemCtrl;
                if (item == null && friend == null) continue;
                if (item != null && (item.itemData == null || item.itemData.info == null)) return;
                ulong uid = item == null ? friend.UllRoleID : item.itemData.info.ullRoleID;
                JsonData row;
                if (!byUid.TryGetValue(uid, out row) || row == null) return;
                string account = LanProtocol.GetString(row, "account", "");
                if (item != null && item.sendBtn == go)
                {
                    if (!WemobaSocial.CanInvite(row)) return;
                    float now = Time.realtimeSinceStartup;
                    if (IsInvitePending(account, now)) return;
                    inviteOwner = WemobaSocial.Account;
                    inviteSentUntil[account] = now + 30f;
                    WemobaSocial.Invite(account);
                    try { item.ResetBtn(true); } catch { }
                }
                else
                {
                    WemobaSocialPanel.OpenProfile(account);
                }
                return;
            }
        }

        internal static void BindNative()
        {
            try
            {
                FriendSystemCtrl friends = FriendSystemCtrl.Instance;
                if (friends != null && friends.gameObject != null && friends.gameObject.activeInHierarchy)
                {
                    GameFriends view = friends.GameFriendsCtrl;
                    if (view != null && view.gameObject != null && view.gameObject.activeInHierarchy && view.LabelFriendCount != null)
                        view.LabelFriendCount.text = "全服好友 " + installed.Count;
                    Component[] items = friends.gameObject.GetComponentsInChildren(typeof(FriendItemCtrl), false);
                    if (items != null)
                    {
                        for (int i = 0; i < items.Length; i++)
                        {
                            FriendItemCtrl friend = items[i] as FriendItemCtrl;
                            if (friend == null) continue;
                            JsonData row;
                            if (!byUid.TryGetValue(friend.UllRoleID, out row) || row == null) continue;
                            UIEventListener.Get(friend.gameObject).onClick = ClickNative;
                            if (friend.m_NameLabel != null)
                                friend.m_NameLabel.text = LanProtocol.GetString(row, "nickname", "");
                            if (friend.m_ScoreLabel != null)
                                friend.m_ScoreLabel.text = WemobaSocialPanel.Status(row);
                        }
                    }
                }
            }
            catch { }

            try
            {
                PVPTeamPanelCtrl panel = WemobaOfflineCustomRoom.IsActive
                    ? WemobaOfflineCustomRoom.ActiveTeamPanel : WemobaLanNativeRoomUI.ActiveTeamPanel;
                if ((WemobaLanSession.IsOnlineRoom || WemobaOfflineCustomRoom.IsActive) && panel != null && panel.gameObject != null && panel.gameObject.activeInHierarchy)
                {
                    float now = Time.realtimeSinceStartup;
                    Component[] items = panel.gameObject.GetComponentsInChildren(typeof(PVPTeamFriendItemCtrl), false);
                    if (items != null)
                    {
                        for (int i = 0; i < items.Length; i++)
                        {
                            PVPTeamFriendItemCtrl item = items[i] as PVPTeamFriendItemCtrl;
                            if (item == null || item.itemData == null || item.itemData.info == null) continue;
                            JsonData row;
                            if (!byUid.TryGetValue(item.itemData.info.ullRoleID, out row) || row == null) continue;
                            string account = LanProtocol.GetString(row, "account", "");
                            bool canInvite = WemobaSocial.CanInvite(row);
                            bool recentlySent = canInvite && IsInvitePending(account, now);

                            if (item.sendBtn != null)
                            {
                                UIEventListener.Get(item.sendBtn).onClick = ClickNative;
                                bool showBtn = canInvite && !recentlySent;
                                if (item.sendBtn.activeSelf != showBtn) item.sendBtn.SetActive(showBtn);
                                if (showBtn) EnsureNotGray(item.sendBtn);
                            }
                            if (item.playHead != null && item.playHead.gameObject != null)
                                UIEventListener.Get(item.playHead.gameObject).onClick = ClickNative;
                            if (item.hadSendObj != null && item.hadSendObj.activeSelf != recentlySent)
                                item.hadSendObj.SetActive(recentlySent);
                            if (item.timeTxt != null) item.timeTxt.text = "";

                            bool rightOccupied = canInvite || recentlySent;
                            int labelW = rightOccupied ? 84 : 168;
                            if (item.onLineTxt != null)
                            {
                                FitLabelWidth(item.onLineTxt, labelW, 18);
                                item.onLineTxt.text = WemobaSocialPanel.RoomFriendStatus(row);
                            }
                            if (item.rankTxt != null) FitLabelWidth(item.rankTxt, labelW, 18);
                            if (item.playHead != null && item.playHead.nameTxt != null)
                                FitLabelWidth(item.playHead.nameTxt, 168, 18);
                        }
                    }
                }
            }
            catch { }

            try
            {
                if (chat == null || !chat.gameObject.activeInHierarchy)
                    chat = UnityEngine.Object.FindObjectOfType(typeof(FChatPanel)) as FChatPanel;
                if (chat != null && chat.btnSendCost != null && chat.chatSender != null)
                    UIEventListener.Get(chat.btnSendCost).onClick = chat.chatSender.OnBtnSendClick;
            }
            catch { }
        }

        private static bool IsInvitePending(string account, float now)
        {
            if (string.IsNullOrEmpty(account)) return false;
            float until;
            if (!inviteSentUntil.TryGetValue(account, out until)) return false;
            if (now >= until)
            {
                inviteSentUntil.Remove(account);
                return false;
            }
            return true;
        }

        private static void EnsureNotGray(GameObject go)
        {
            if (go == null) return;
            Component[] widgets = go.GetComponentsInChildren(typeof(UIWidget), true);
            if (widgets == null) return;
            for (int i = 0; i < widgets.Length; i++)
            {
                UIWidget w = widgets[i] as UIWidget;
                if (w != null && w.Gray)
                {
                    PauseEffect.MakeGray(go, false);
                    return;
                }
            }
        }

        private static void FitLabelWidth(UILabel lbl, int width, int height)
        {
            if (lbl == null) return;
            if (lbl.overflowMethod != UILabel.Overflow.ShrinkContent)
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
            if (lbl.maxLineCount != 1) lbl.maxLineCount = 1;
            if (lbl.width != width) lbl.width = width;
            if (lbl.height != height) lbl.height = height;
        }

        private static int Compare(CSSimRole a, CSSimRole b)
        {
            int diff = GodxLeaderboards.Score(b, sortKind).CompareTo(GodxLeaderboards.Score(a, sortKind));
            if (diff != 0) return diff;
            JsonData ra, rb;
            string ka = byUid.TryGetValue(a.ullRoleID, out ra) ? LanProtocol.GetString(ra, "account", "") : "";
            string kb = byUid.TryGetValue(b.ullRoleID, out rb) ? LanProtocol.GetString(rb, "account", "") : "";
            return string.CompareOrdinal(ka, kb);
        }

        private static void PopulateStats(CSSimRole role, JsonData row)
        {
            if (role == null || role.stSimEx == null || row == null) return;
            PvpSimpleInfoCS stats = role.stSimEx.stPvpSimpleInfo;
            if (stats == null) return;
            uint wins = U(row, "wins"), losses = U(row, "losses"), kills = U(row, "kills"),
                 deaths = U(row, "deaths"), assists = U(row, "assists"), mvp = U(row, "mvp"),
                 maxKills = U(row, "maxKills");
            int points = LanProtocol.GetInt(row, "points", 0);
            stats.dwPVPWinNum = wins;
            stats.dwPVPFailNum = losses;
            stats.dwKillNum = kills;
            stats.dwDeathNum = deaths;
            stats.dwAssistTime = assists;
            stats.dwMvpNum = mvp;
            stats.dwMaxKillNum = maxKills;
            stats.iRankExp = points;
            if (points > stats.iMaxRankExp) stats.iMaxRankExp = points;
            FillPersonalRank(stats.stPersonalRankInfo, wins, losses, kills, deaths, assists, mvp, maxKills, points);
            FillPersonalRank(stats.stPersonalRankBigInfo, wins, losses, kills, deaths, assists, mvp, maxKills, points);
            role.stSimEx.dwCombatScore = (uint)Math.Max(0, points);
            role.stSimEx.dwLastLoginTime = (uint)(LanProtocol.GetLong(row, "last", 0) / 1000);
        }

        private static void FillPersonalRank(PvpPersonalRankSimpleInfoCS dst, uint wins, uint losses, uint kills,
            uint deaths, uint assists, uint mvp, uint maxKills, int points)
        {
            if (dst == null) return;
            dst.dwWinNum = wins;
            dst.dwFailNum = losses;
            dst.dwKillNum = kills;
            dst.dwDeathNum = deaths;
            dst.dwAssistTime = assists;
            dst.dwMvpNum = mvp;
            dst.dwMaxKillNum = maxKills;
            dst.iRankExp = points;
        }

        private static void PopulateAvatarAndName(CSSimRole role, JsonData row, string id)
        {
            if (role == null || role.stSimBaseInfo == null || row == null) return;
            string nick = LanProtocol.GetString(row, "nickname", id);
            if (WemobaWordFilter.IsPlaceholderNickname(nick)) nick = id;
            Name(role.stSimBaseInfo.szName, nick);
            if (role.stSimSnsInfo != null) Name(role.stSimSnsInfo.szNickName, nick);
            role.stSimBaseInfo.wLevel = (ushort)Math.Max(1, LanProtocol.GetInt(row, "level", 30));
            if (role.stSimBaseInfo.stLogoID == null) role.stSimBaseInfo.stLogoID = new IdTypeItem();
            role.stSimBaseInfo.stLogoID.wID = (ushort)LanProtocol.GetInt(row, "avatar_id", 15);
            role.stSimBaseInfo.stLogoID.bType = (byte)LanProtocol.GetInt(row, "avatar_type", 0);
            role.stSimBaseInfo.wLogoFrameID = (ushort)LanProtocol.GetInt(row, "frame_id", 1);
        }

        internal static void Directory(JsonData message)
        {
            if (message == null) return;
            if (LanProtocol.GetBool(message, "first", false)) directory.Clear();
            JsonData rows = LanProtocol.HasKey(message, "rows") ? message["rows"] : null;
            if (rows != null && rows.IsArray)
                for (int i = 0; i < rows.Count; i++) directory.Add(rows[i]);
            if (!LanProtocol.GetBool(message, "last", false)) return;

            List<CSSimRole> friends = FriendDataCache.GetSortedGameFriendInfoList();
            friends.Clear();
            List<CSSimRole> all = new List<CSSimRole>();
            List<ulong> old = new List<ulong>(installed);
            installed.Clear();
            byUid.Clear();
            byAccount.Clear();
            float now = Time.realtimeSinceStartup;
            List<string> invited = new List<string>(inviteSentUntil.Keys);
            for (int i = 0; i < invited.Count; ++i)
                IsInvitePending(invited[i], now);
            GodxLeaderboards.accounts.Clear();

            for (int i = 0; i < directory.Count; i++)
            {
                JsonData row = directory[i];
                if (row == null) continue;
                string id = LanProtocol.GetString(row, "account", "");
                if (id.Length == 0) continue;
                ulong uid = Uid(id);
                bool mine = id == WemobaSocial.Account;
                CSSimRole role;
                OtherPlayersInfoMgr.s_playerRoleInfoDict.TryGetValue(uid, out role);
                if (mine)
                {
                    role = GodxLocalProfile.SelfRole(uid, role) ?? role ?? new CSSimRole();
                }
                else
                {
                    if (role == null) role = new CSSimRole();
                    role.ullRoleID = uid;
                    PopulateAvatarAndName(role, row, id);
                    role.stSimEx.bPvpFlag = 1;
                    CSRoleState state = new CSRoleState();
                    state.ullRoleID = uid;
                    int online = LanProtocol.GetInt(row, "state", 0);
                    bool avail = LanProtocol.GetBool(row, "available", false);
                    // Friends waiting in another room (state==2 && available) are invitable -> treat as online (1)
                    // so native PVPTeamPanelCtrl sorts them at top and never greys out the 邀请 button.
                    state.bOnlineState = (byte)(online == 0 ? 3 : (online == 1 || (online == 2 && avail)) ? 1 : 2);
                    PlayerDataManager.Instance.SetPlayerOnlineState(uid, state);
                    friends.Add(role);
                    installed.Add(uid);
                }
                byUid[uid] = row;
                byAccount[id] = row;
                PopulateStats(role, row);
                OtherPlayersInfoMgr.AddPlayerRoleInfo(role, false);
                GodxLeaderboards.accounts[uid] = role;
                all.Add(role);
            }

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
                    CSSimRole r = all[j];
                    ranked.Add(r);
                    top.Add(new RankDataCache.TopRankData(r.ullRoleID, GodxLeaderboards.Score(r, sortKind), (uint)(j + 1)));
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

        internal static void ApplyOtherProfile(JsonData data)
        {
            if (data == null || !LanProtocol.HasKey(data, "row")) return;
            JsonData row = data["row"];
            string id = LanProtocol.GetString(row, "account", "");
            if (id.Length == 0) return;
            ulong uid = Uid(id);
            CSSimRole role;
            if (!OtherPlayersInfoMgr.s_playerRoleInfoDict.TryGetValue(uid, out role) || role == null)
                role = new CSSimRole();
            role.ullRoleID = uid;
            PopulateAvatarAndName(role, row, id);
            PopulateStats(role, row);

            JsonData heroes = LanProtocol.HasKey(data, "heroes") ? data["heroes"] : null;
            if (heroes != null && heroes.IsArray && role.stSimEx != null)
            {
                FillHeroPerf(role.stSimEx.stHeroPvpPerformance, heroes);
                FillHeroPerf(role.stSimEx.stHeroPersonalPerformance, heroes);
                FillHeroPerf(role.stSimEx.stHeroPersonalBigPerformance, heroes);
            }
            byUid[uid] = row;
            byAccount[id] = row;
            OtherPlayersInfoMgr.AddPlayerRoleInfo(role, false);

            List<ulong> list = new List<ulong>(1);
            list.Add(uid);
            LanHooks.BroadcastTyped1("UI_QueryPlayerRoleInfoListRes", list);

            try
            {
                FriendDetailNewCtrl detail = UnityEngine.Object.FindObjectOfType(typeof(FriendDetailNewCtrl)) as FriendDetailNewCtrl;
                if (detail != null && detail.gameObject.activeInHierarchy && DetailRoleField != null)
                {
                    ulong openUid = (ulong)DetailRoleField.GetValue(detail);
                    if (openUid == uid && detail.m_MainHeroPage != null && detail.m_MainHeroPage.gameObject.activeInHierarchy)
                        detail.m_MainHeroPage.UpdateMainHero(uid);
                }
            }
            catch { }
        }

        private static void FillHeroPerf(PVPHeroPerformanceCS dst, JsonData heroes)
        {
            if (dst == null || dst.astPerformance == null || heroes == null) return;
            int count = Math.Min(heroes.Count, dst.astPerformance.Length);
            dst.iNum = count;
            for (int i = 0; i < count; i++)
            {
                JsonData h = heroes[i];
                PVPHeroPerformanceOne one = dst.astPerformance[i];
                if (one == null) continue;
                one.wHeroID = (ushort)LanProtocol.GetInt(h, "hero", 0);
                one.dwSucceedNum = U(h, "wins");
                one.dwFailNum = U(h, "losses");
                one.wCurUse = (ushort)Math.Min(65535, LanProtocol.GetInt(h, "games", 0));
            }
        }

        private static uint U(JsonData row, string key)
        {
            return row == null ? 0u : (uint)Math.Max(0, LanProtocol.GetInt(row, key, 0));
        }

        internal static void Achievement(PvpAchievementInfoCS a)
        {
            if (a == null) return;
            JsonData row = WemobaSocial.Self == null || !LanProtocol.HasKey(WemobaSocial.Self, "row") ? null : WemobaSocial.Self["row"];
            a.iRankExp = (int)U(row, "points");
            a.dw1V1Count = U(row, "duels");
            a.dw3V3Count = U(row, "threes");
            uint fives = U(row, "fives");
            // Never clobber dw5V5Count to 0 during 3D Hero Select / Battle (would hide talent/summoner skills!).
            if (fives == 0u && (WemobaLanSession.PickingHeroViaNativeUI || WemobaLanSession.IsOnlineGame))
                fives = 1u;
            a.dw5V5Count = fives;
            a.dwWinCount = U(row, "wins");
            a.dwFailCount = U(row, "losses");
            a.dwKillNum = U(row, "kills");
            a.dwAssistNum = U(row, "assists");
            a.dwDeathNum = U(row, "deaths");
            a.dwMvpNum = U(row, "mvp");
            a.dwContinueWinNum = U(row, "streak");
            a.dwMaxContinueWinNum = U(row, "best");
            a.dwMaxKillNum = U(row, "maxKills");
            a.dwDoubleKill = a.dwTripleKill = a.dwFourKill = a.dwFiveKill = a.dwGodLikeNum = 0;
        }

        internal static void ApplySelf()
        {
            if (WemobaSocial.Self != null && LanProtocol.HasKey(WemobaSocial.Self, "row"))
            {
                JsonData row = WemobaSocial.Self["row"];
                string nick = LanProtocol.GetString(row, "nickname", "");
                int avId = LanProtocol.GetInt(row, "avatar_id", 15);
                int avType = LanProtocol.GetInt(row, "avatar_type", 0);
                int frameId = LanProtocol.GetInt(row, "frame_id", 1);
                if (WemobaSocial.HasPendingLocalNickname)
                {
                    string pending = PlayerPrefs.GetString("Wemoba_PendingNickSync_v1", "").Trim();
                    if (pending.Length > 0 && pending != nick)
                    {
                        WemobaAccountAuth.HydrateLocalProfile(pending, avId, avType, frameId);
                        WemobaSocial.MarkProfileSynced("", avId, avType, frameId);
                    }
                    else
                    {
                        WemobaAccountAuth.HydrateLocalProfile(nick, avId, avType, frameId);
                        WemobaSocial.MarkProfileSynced(nick, avId, avType, frameId);
                    }
                }
                else
                {
                    WemobaAccountAuth.HydrateLocalProfile(nick, avId, avType, frameId);
                    WemobaSocial.MarkProfileSynced(nick, avId, avType, frameId);
                }
            }
            Achievement(RoleInfoCache.PvpAchievementInfo);
            if (RoleInfoCache.PlayerBattleInfo != null && RoleInfoCache.PlayerBattleInfo.stPeraonalRankInfo != null)
                Achievement(RoleInfoCache.PlayerBattleInfo.stPeraonalRankInfo.stAchievementInfo);
            if (RoleInfoCache.PlayerBattleInfo != null && RoleInfoCache.PlayerBattleInfo.stPersonalRankBigInfo != null)
                Achievement(RoleInfoCache.PlayerBattleInfo.stPersonalRankBigInfo.stAchievementInfo);
            Records(WemobaSocial.Self);
            try
            {
                Messenger.Broadcast("UI_GetPVPRecordData");
                Messenger.Broadcast("UI_UpdatePVPRecordData");
                RankMainUICtrl rank = RankMainUICtrl.Instance;
                if (rank != null && rank.curShowObj != null && rank.gameObject.activeInHierarchy) rank.RefreshRank();
            }
            catch { }
        }

        internal static void Records(JsonData data)
        {
            PVPMatchRecordMgr.MatchRecordData.Clear();
            PVPMatchRecordMgr.HeroRecordData.Clear();
            CSGetPvpResultRecordRes res = new CSGetPvpResultRecordRes();
            if (data != null && LanProtocol.HasKey(data, "heroes") && LanProtocol.HasKey(data, "history"))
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
                    hero.wHeroID = (ushort)LanProtocol.GetInt(h, "hero", 0);
                    hero.dwSucceedNum = U(h, "wins");
                    hero.dwFailNum = U(h, "losses");
                    hero.wCurUse = (ushort)Math.Min(65535, LanProtocol.GetInt(h, "games", 0));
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
            record.iMainlandID = LanProtocol.GetInt(row, "map", 1902);
            PvpBattleStatistic stat = record.stBattleStatistic;
            string mode = LanProtocol.GetString(row, "mode", "5v5");
            stat.iPvpType = mode.StartsWith("1v1") ? 5 : mode.StartsWith("3v3") ? 7 : 11;
            record.iScore = LanProtocol.GetInt(row, "delta", 0);
            stat.iEndTime = (int)(LanProtocol.GetLong(row, "at", 0) / 1000);
            stat.iTime = LanProtocol.GetInt(row, "seconds", 0);
            int team = LanProtocol.GetInt(row, "team", 1);
            stat.iWinCamp = LanProtocol.GetBool(row, "win", false) ? team : 3 - team;
            stat.iCampNum = 2;
            stat.astCampStatistic[0].iCampID = 2;
            stat.astCampStatistic[1].iCampID = 1;
            JsonData players = LanProtocol.HasKey(row, "players") ? row["players"] : null;
            if (players != null && players.IsArray)
            {
                for (int i = 0; i < players.Count; i++)
                {
                    JsonData p = players[i];
                    int pTeam = LanProtocol.GetInt(p, "team", 1);
                    int campIdx = (pTeam == 2) ? 0 : 1;
                    PvpCampStatistic camp = stat.astCampStatistic[campIdx];
                    if (camp.iPlayerNum >= camp.astPlayerStatistic.Length) continue;
                    int slot = camp.iPlayerNum++;
                    camp.iNameNum = camp.iPlayerNum;
                    Name(camp.aszRoleName[slot], LanProtocol.GetString(p, "name", ""));
                    PvpPlayerStatistic a = camp.astPlayerStatistic[slot];
                    string acc = LanProtocol.GetString(p, "account", "");
                    a.ullRoleID = acc.Length > 0 ? Uid(acc) : (910001UL + (ulong)i);
                    a.iTeamID = camp.iCampID;
                    a.iHeroID = LanProtocol.GetInt(p, "hero", 0);
                    a.iStatisticNum = 20;
                    a.StatisticData[17] = (ushort)(LanProtocol.GetBool(p, "mvp", false) ? 1 : 0);
                    a.StatisticData[1] = (ushort)LanProtocol.GetInt(p, "kills", 0);
                    a.StatisticData[2] = (ushort)LanProtocol.GetInt(p, "assists", 0);
                    a.StatisticData[4] = (ushort)LanProtocol.GetInt(p, "deaths", 0);
                    for (int k = 0; k < 20; k++) a.StatisticData2[k] = a.StatisticData[k];
                    LanProtocol.ReadScoreDetails(p, a);
                }
            }
            return record;
        }
    }
}
