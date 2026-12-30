using System;
using System.Collections.Generic;
using System.Reflection;
using LitJson;
using MAMI;
using Moba;
using MOBAProtocol;
using UnityEngine;

namespace WemobaLan
{
    // Pure native social coordinator: ZERO custom floating overlays or dark modal panels.
    // Drives native FriendSystemCtrl / RankMainUICtrl / FriendDetailNewCtrl / PVPTeamPanelCtrl / PVPInviteTipsCtrl.
    internal static class WemobaSocialPanel
    {
        private static readonly Queue<JsonData> inbox = new Queue<JsonData>();
        private static readonly FieldInfo MaxWaitField = typeof(PVPInviteTipsCtrl).GetField(
            "MAX_WAIT_TIME", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo DetailRoleField = typeof(FriendDetailNewCtrl).GetField(
            "m_roleID", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static float nextBind, nextDetailQuery;
        private static ulong lastDetailUid;

        // Retained only as compatibility stub for callers — no floating overlay is ever created.
        internal static bool Visible { get { return false; } }
        internal static void Attach(Component anchor) { }

        internal static void Reset()
        {
            Suspend();
            lastDetailUid = 0UL;
        }

        internal static void Suspend()
        {
            inbox.Clear();
            lastDetailUid = 0UL;
        }

        internal static void Disconnected() { }

        internal static void OpenProfile(string account)
        {
            if (string.IsNullOrEmpty(account)) return;
            try
            {
                ulong uid = WemobaSocialNative.Uid(account);
                WemobaSocial.RequestProfile(account);
                FriendSystemCtrl.FriendDetailParam param = new FriendSystemCtrl.FriendDetailParam();
                param.roleID = uid;
                param.eType = FriendSystemCtrl.PageType.PAGE_P1;
                param.eFriendDetailType = FriendSystemCtrl.FriendDetailType.eFriendDetailType_Common;
                param.infoType = FriendDetailIndividualPage.INFO_TYPE.INFO_TYPE_PVP;
                if (UIEntryMgr.Instance != null)
                    UIEntryMgr.Instance.Entry(UIEntryFun.FRIENDS_DETAIL, param);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaSocial] OpenProfile failed: " + ex.Message);
            }
        }

        internal static void ClearInvitations()
        {
            inbox.Clear();
            PVPInviteTipsCtrl.InviteTipShow.Instance.Clear();
            if (UIManager.Instance == null) return;
            GameObject tip = UIManager.Instance.GetInterface("PVPInviteTips");
            if (tip != null && tip.activeInHierarchy)
                UIManager.Instance.DisableInterface("PVPInviteTips", PVPInviteTipsCtrl.InviteTipShow.Instance);
        }

        internal static void Invitation(JsonData d)
        {
            if (d == null || WemobaLanSession.DoNotDisturb) return;
            if (inbox.Count >= 5)
            {
                WemobaSocial.Decline(LanProtocol.GetString(d, "token", ""));
                return;
            }
            inbox.Enqueue(d);
        }

        internal static void Tick(float now)
        {
            if (now >= nextBind)
            {
                nextBind = now + 0.35f;
                WemobaSocialNative.BindNative();
                PollNativeFriendDetail(now);
                WemobaAvatarPickerHelper.Tick();
            }
            if (inbox.Count > 0)
            {
                if (WemobaLanSession.DoNotDisturb) { inbox.Clear(); return; }
                JsonData d = inbox.Dequeue();
                ShowNativeInvitePopup(d);
            }
        }

        private static void PollNativeFriendDetail(float now)
        {
            try
            {
                if (DetailRoleField == null) return;
                FriendDetailNewCtrl detail = UnityEngine.Object.FindObjectOfType(typeof(FriendDetailNewCtrl)) as FriendDetailNewCtrl;
                if (detail == null || !detail.gameObject.activeInHierarchy)
                {
                    lastDetailUid = 0UL;
                    return;
                }
                ulong uid = (ulong)DetailRoleField.GetValue(detail);
                if (uid == 0UL) return;
                if (uid != lastDetailUid || now >= nextDetailQuery)
                {
                    lastDetailUid = uid;
                    nextDetailQuery = now + 6f;
                    string acc = WemobaSocialNative.AccountForUid(uid);
                    if (!string.IsNullOrEmpty(acc)) WemobaSocial.RequestProfile(acc);
                }
            }
            catch { }
        }

        private static void ShowNativeInvitePopup(JsonData d)
        {
            try
            {
                string account = LanProtocol.GetString(d, "account", "");
                string nick = LanProtocol.GetString(d, "nickname", account);
                string room = LanProtocol.GetString(d, "room", "");
                string token = LanProtocol.GetString(d, "token", "");
                int mapId = LanProtocol.GetInt(d, "map_id", 1902);
                int matchType = LanProtocol.GetInt(d, "match_type", 0);
                int teamType = LanProtocol.GetInt(d, "team_type", 9);
                int ttl = LanProtocol.GetInt(d, "ttl", 30);
                if (room.Length == 0 || token.Length == 0) return;

                if (MaxWaitField != null)
                {
                    try { MaxWaitField.SetValue(null, ttl > 0 ? ttl : 30); } catch { }
                }

                // Clear stale invite queue if PVPInviteTips is not currently visible on screen.
                if (UIManager.Instance != null)
                {
                    GameObject existingTip = UIManager.Instance.GetInterface("PVPInviteTips");
                    if (existingTip == null || !existingTip.activeInHierarchy)
                        PVPInviteTipsCtrl.InviteTipShow.Instance.Clear();
                }

                CSTeamInviteNotify cs = new CSTeamInviteNotify();
                cs.ullInviterID = WemobaSocialNative.Uid(account);
                cs.szInviterName = GodxLocalProfile.NameBytes(nick);
                cs.iType = teamType;
                cs.iMapID = mapId;
                cs.iMatchType = matchType;

                PVPInviteTipsCtrl.ShowInviteTip(
                    cs,
                    delegate
                    {
                        WemobaLanSession.JoinWithInvite(room, token);
                    },
                    delegate
                    {
                        WemobaSocial.Decline(token);
                    },
                    delegate
                    {
                        WemobaSocial.Decline(token);
                    });

                // Ensure invite popup renders above PVPTeamPanelCtrl when invited while in another room.
                if (UIManager.Instance != null)
                {
                    GameObject tipGo = UIManager.Instance.GetInterface("PVPInviteTips");
                    if (tipGo != null)
                    {
                        UIPanel tipPanel = tipGo.GetComponent(typeof(UIPanel)) as UIPanel;
                        if (tipPanel != null && tipPanel.depth < 60) tipPanel.depth = 60;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaSocial] ShowNativeInvitePopup failed: " + ex.Message);
            }
        }

        private static string Date(JsonData row, string field)
        {
            long ms = LanProtocol.GetLong(row, field, 0);
            if (ms == 0) return "暂无记录";
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime().ToString("MM-dd HH:mm");
        }

        private static string ShortMode(JsonData row)
        {
            string mode = LanProtocol.GetString(row, "mode", "");
            int dot = mode.IndexOf('·');
            if (dot > 0) mode = mode.Substring(0, dot).Trim();
            return mode;
        }

        internal static string Status(JsonData row)
        {
            if (row == null) return "";
            int state = LanProtocol.GetInt(row, "state", 0);
            if (LanProtocol.GetBool(row, LanProtocol.Dnd, false)) return "勿扰";
            if (state == 0) return "离线 · " + Date(row, "last");
            if (state == 1) return "在线 · 大厅";
            string mode = ShortMode(row);
            if (state == 3) return string.IsNullOrEmpty(mode) ? "对局中" : ("对局中 · " + mode);
            string room = LanProtocol.GetString(row, "room", "");
            if (WemobaLanSession.IsOnlineRoom && room.Length > 0 && room == WemobaLanSession.RoomCode)
                return "已在本房间";
            if (!LanProtocol.GetBool(row, "available", false))
                return "选人中 · 房间 " + room;
            int count = LanProtocol.GetInt(row, "count", 0);
            int cap = LanProtocol.GetInt(row, "capacity", 0);
            string suffix = string.IsNullOrEmpty(mode) ? (count + "/" + cap) : (mode + " " + count + "/" + cap);
            return "房间 " + room + " · " + suffix;
        }

        internal static string RoomFriendStatus(JsonData row)
        {
            if (row == null) return "";
            int state = LanProtocol.GetInt(row, "state", 0);
            if (LanProtocol.GetBool(row, LanProtocol.Dnd, false)) return "[bbbbbb]勿扰[-]";
            if (state == 0) return "[999999]离线 · " + Date(row, "last") + "[-]";
            if (state == 1) return "[97ff33]在线 · 大厅[-]";
            string mode = ShortMode(row);
            if (state == 3) return string.IsNullOrEmpty(mode) ? "[ff9f43]对局中[-]" : ("[ff9f43]对局中 · " + mode + "[-]");
            string room = LanProtocol.GetString(row, "room", "");
            if (WemobaLanSession.IsOnlineRoom && room.Length > 0 && room == WemobaLanSession.RoomCode)
                return "[97ff33]已在本房间[-]";
            if (!LanProtocol.GetBool(row, "available", false))
                return "[ff9f43]选人中 · " + room + "[-]";
            return "[38d6ff]房间 " + room + "[-]";
        }
    }
}
