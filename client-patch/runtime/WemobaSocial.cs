using System;
using System.Collections.Generic;
using LitJson;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaSocial
    {
        // This socket never joins a match. The gameplay socket can go idle or reconnect independently.
        private static readonly WemobaLanSocket wire = new WemobaLanSocket();
        private static readonly List<RawWirePacket> packets = new List<RawWirePacket>();
        private static readonly List<FChatInfo> accepted = new List<FChatInfo>();
        private static string ticket = "";
        private static bool opened, denied, paused, suspended;
        private static float retry, nextDirectory, nextQuery;
        private static string key = "state", profile = "";
        private static int page;
        private static JsonData pending;
        private static string pendingMatch;
        internal static JsonData Self;
        internal static bool Ready;
        internal static string Account { get { return WemobaAccountAuth.CurrentAccount; } }

        internal static void Pause(bool value)
        {
            paused = value;
            if (value) Close();
        }

        private static void Close()
        {
            if (opened || wire.IsConnected || wire.IsConnecting) wire.Disconnect();
            opened = Ready = false;
            packets.Clear();
        }

        internal static void Logout()
        {
            Close();
            ticket = profile = "";
            denied = false;
            pending = Self = null;
            accepted.Clear();
            WemobaSocialPanel.Reset();
            WemobaSocialNative.Clear();
        }

        private static JsonData Request(string op)
        {
            JsonData data = new JsonData();
            data["op"] = op;
            return data;
        }

        private static void Drain()
        {
            wire.DrainPackets(packets, 16);
            for (int i = 0; i < packets.Count; i++)
            {
                RawWirePacket p = packets[i];
                if (p.MsgType == MsgType.SOCIAL_EVENT || p.MsgType == MsgType.ERROR)
                    Receive(LanProtocol.ParseJson(p.Payload));
            }
            packets.Clear();
        }

        internal static void Tick()
        {
            if (suspended && WemobaLanSession.IsOnlineGame) return;
            if (!WemobaAccountAuth.IsLoggedIn)
            {
                if (ticket.Length != 0) Logout();
                return;
            }
            if (ticket != WemobaAccountAuth.CurrentToken)
            {
                Logout();
                ticket = WemobaAccountAuth.CurrentToken;
            }
            if (paused || WemobaLanSession.IsOnlineGame || BattleUitls.CurrentBattle != null || RoleInfoCache.playerID == 0 ||
                !string.Equals(Application.loadedLevelName, "mainmenu", StringComparison.OrdinalIgnoreCase))
            {
                if (!suspended)
                {
                    Close();
                    WemobaSocialPanel.Suspend();
                    suspended = true;
                }
                return;
            }
            suspended = false;
            float now = Time.realtimeSinceStartup;
            WemobaSocialPanel.Tick(now);
            if (opened) Drain();
            if (denied) return;
            if (!wire.IsConnected)
            {
                if (opened)
                {
                    Close();
                    WemobaSocialPanel.Disconnected();
                }
                if (!wire.IsConnecting && now >= retry)
                {
                    retry = now + 4f;
                    wire.ConnectAsync(WemobaLanSession.ServerHost, WemobaLanSession.ServerPort);
                }
                return;
            }
            if (!opened)
            {
                JsonData req = Request("open");
                req["token"] = ticket;
                req["name"] = WemobaLanSession.ResolveInGamePlayerNickname() ?? "";
                WemobaClientSecurity.Attach(req);
                wire.SendJson(MsgType.SOCIAL_REQ, req);
                opened = true;
                nextDirectory = now + 20f;
                nextQuery = now + .3f;
            }
            wire.TickHeartbeat();
            if (!Ready) return;
            if (now >= nextDirectory && (!WemobaSocialPanel.Visible || now < nextQuery))
            {
                JsonData sync = Request("sync");
                sync["games"] = (int)Self["row"]["games"];
                wire.SendJson(MsgType.SOCIAL_REQ, sync);
                nextDirectory = now + 20f;
                nextQuery = now + .35f;
            }
            if (WemobaSocialPanel.Visible && now >= nextQuery)
            {
                JsonData req = Request(profile.Length == 0 ? "list" : "profile");
                req["account"] = profile;
                req["key"] = key;
                req["page"] = page;
                wire.SendJson(MsgType.SOCIAL_REQ, req);
                nextQuery = now + 3f;
            }
        }

        internal static void Query(string sort, int index, string id)
        {
            key = sort;
            page = index;
            profile = id;
            nextQuery = 0;
        }

        internal static bool CanInvite(JsonData row)
        {
            return Ready && WemobaLanSession.IsOnlineRoom && WemobaLanSession.RoomHeroSelectSignal == 0 &&
                (bool)row["available"] && (string)row["account"] != Account &&
                (string)row["room"] != WemobaLanSession.RoomCode;
        }

        internal static void Invite(string id)
        {
            if (!Ready || !WemobaLanSession.IsOnlineRoom)
            {
                WemobaLanNativeRoomUI.ShowToast("请先进入联机房间并连接社交服务");
                return;
            }
            JsonData req = Request("invite");
            req["room"] = WemobaLanSession.RoomCode;
            req["account"] = id;
            wire.SendJson(MsgType.SOCIAL_REQ, req);
        }

        internal static void Decline(string token)
        {
            if (!Ready) return;
            JsonData req = Request("decline");
            req["token"] = token;
            wire.SendJson(MsgType.SOCIAL_REQ, req);
        }

        internal static bool SendChat(string text)
        {
            if (!Ready) { WemobaLanNativeRoomUI.ShowToast("世界频道连接中，请稍后重试"); return false; }
            JsonData req = Request("chat");
            req["text"] = text;
            wire.SendJson(MsgType.SOCIAL_REQ, req);
            return true;
        }

        internal static bool Verified(FChatInfo info) { return accepted.Contains(info); }

        private static void Receive(JsonData d)
        {
            string op = LanProtocol.GetString(d, "op", "");
            if (op == "expired")
            {
                denied = true;
                Close();
                WemobaSocialPanel.Disconnected();
            }
            if (op == "expired" || op == "notice" || op == "")
            {
                WemobaLanNativeRoomUI.ShowToast(LanProtocol.GetString(d, "message", "社交请求失败"));
                return;
            }
            if (op == "changed")
            {
                nextDirectory = Math.Min(nextDirectory,Time.realtimeSinceStartup + .3f);
                return;
            }
            if (op == "wait")
            {
                if (LanProtocol.GetString(d,"request","") == "sync") nextDirectory = Time.realtimeSinceStartup + .4f;
                else nextQuery = Time.realtimeSinceStartup + .3f;
                return;
            }
            if (op == "directory") { WemobaSocialNative.Directory(d); return; }
            if (op == "invite") { WemobaSocialPanel.Invitation(d); return; }
            if (op == "profile")
            {
                string id = (string)d["row"]["account"];
                if (id == Account)
                {
                    Ready = true;
                    Self = d;
                    WemobaSocialNative.ApplySelf();
                }
                if (profile == id && WemobaSocialPanel.Visible) WemobaSocialPanel.Profile(d);
                return;
            }
            if (op == "list" && profile.Length == 0 && key == (string)d["key"] && WemobaSocialPanel.Visible)
            {
                WemobaSocialPanel.List(d);
                return;
            }
            if (op == "chat")
            {
                FChatMgr mgr = CoreEntry.gameContext.chatMgr;
                if (mgr == null) return;
                string id = (string)d["account"];
                ulong uid = WemobaSocialNative.Uid(id);
                string name = (string)d["nickname"];
                FChatInfo info = new FChatInfo();
                info.chn = EChatChn.World;
                info.sender = new FChatPlayer(uid, name);
                info.text = (string)d["text"];
                if (accepted.Count == 160) accepted.RemoveAt(0);
                accepted.Add(info);
                mgr.dicChatPlayer[uid] = name;
                mgr.addChatInfo(info, id != Account);
            }
        }

        // Capture before deinit. END_MATCH_REQ may be resent after reconnect.
        internal static void Capture(MatchInitData init, Battle battle)
        {
            pending = null;
            if (init == null || WemobaLanSession.IsReplayMode || battle == null) return;
            BattlePvcMobaResultEvaluator evaluator = battle.mResultEvaluator as BattlePvcMobaResultEvaluator;
            if (evaluator != null && battle.GetBattleResult() != null)
            {
                BattleActor soul = null;
                evaluator.CalcKDA();
                evaluator.SetMVP(ref soul);
            }
            pendingMatch = init.MatchId;
            pending = new JsonData();
            pending.SetJsonType(JsonType.Array);
            List<int> slots = new List<int>();
            AddTeam(battle.BlueTeam,slots);
            AddTeam(battle.RedTeam,slots);
        }

        private static void AddTeam(BattleTeam team, List<int> slots)
        {
            for (int i = 0; i < team.Members.Count; i++)
            {
                BattleActor actor = team.Members[i];
                if (actor == null || actor.ActorType != 0 || actor.actorInfo == null || actor.actorInfo.RoleData == null) continue;
                MatchRosterSlot slot = WemobaLanSession.GetSlotForActor(actor);
                if (slot == null || slot.IsAi || slots.Contains(slot.Slot)) continue;
                slots.Add(slot.Slot);
                JsonData row = new JsonData();
                row["slot"] = slot.Slot;
                row["kills"] = (int)actor.actorInfo.RoleData.KillHeroNum;
                row["deaths"] = (int)actor.actorInfo.RoleData.DeathNum;
                row["assists"] = (int)actor.actorInfo.RoleData.AssistNum;
                row["mvp"] = actor.actorInfo.MVP;
                pending.Add(row);
            }
        }

        internal static void AttachResult(JsonData data, string match)
        {
            if (pending != null && pendingMatch == match) data["scoreboard"] = pending;
        }
    }
}
