using System;
using System.Collections.Generic;
using LitJson;
using MAMI;
using Moba;
using MOBAProtocol;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaSocial
    {
        private static readonly WemobaLanSocket wire = new WemobaLanSocket();
        private static readonly List<RawWirePacket> packets = new List<RawWirePacket>();
        private static readonly List<FChatInfo> accepted = new List<FChatInfo>();
        private static string ticket = "";
        private static bool opened, denied, paused, suspended, profileInitialized;
        private static float retry, nextDirectory, nextProfileCheck;
        private const string PendingNickKey = "Wemoba_PendingNickSync_v1";
        private static string syncedNick = "";
        private static int syncedAvatarId = 15, syncedAvatarType = 0, syncedFrameId = 1;
        private static float localNickProtectUntil;
        private static string pendingProfileAccount = "";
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

        internal static void ForceSync()
        {
            retry = 0f;
            nextDirectory = 0f;
        }

        internal static bool HasPendingLocalNickname { get { return Time.realtimeSinceStartup < localNickProtectUntil || PlayerPrefs.GetString(PendingNickKey, "").Length > 0; } }

        internal static void NotifyLocalNicknameChanged(string newNick)
        {
            if (string.IsNullOrEmpty(newNick)) return;
            syncedNick = newNick;
            localNickProtectUntil = Time.realtimeSinceStartup + 8f;
            PlayerPrefs.SetString(PendingNickKey, newNick);
            PlayerPrefs.Save();
            if (Ready && wire.IsConnected)
            {
                JsonData req = Request("update_profile");
                req["nickname"] = newNick;
                wire.SendJson(MsgType.SOCIAL_REQ, req);
            }
        }

        internal static void MarkProfileSynced(string nick, int avatarId, int avatarType, int frameId)
        {
            if (!string.IsNullOrEmpty(nick))
            {
                syncedNick = nick;
                if (PlayerPrefs.GetString(PendingNickKey, "") == nick)
                {
                    PlayerPrefs.DeleteKey(PendingNickKey);
                    PlayerPrefs.Save();
                    localNickProtectUntil = 0f;
                }
            }
            if (avatarId > 0) syncedAvatarId = avatarId;
            syncedAvatarType = avatarType;
            if (frameId > 0) syncedFrameId = frameId;
            profileInitialized = true;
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
            ticket = pendingProfileAccount = "";
            denied = profileInitialized = false;
            syncedNick = "";
            syncedAvatarId = 15; syncedAvatarType = 0; syncedFrameId = 1;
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
            try
            {
                TickInner();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaSocial] Tick error: " + ex.Message);
            }
        }

        private static void TickInner()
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
            if (suspended)
            {
                suspended = false;
                retry = 0f; // Reconnect immediately on returning from battle!
                nextDirectory = 0f;
            }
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
                req[LanProtocol.Dnd] = WemobaLanSession.DoNotDisturb;
                string localNick = WemobaLanSession.ResolveInGamePlayerNickname() ?? "";
                req["name"] = WemobaWordFilter.IsPlaceholderNickname(localNick) ? "" : localNick;
                WemobaClientSecurity.Attach(req);
                wire.SendJson(MsgType.SOCIAL_REQ, req);
                opened = true;
                nextDirectory = now + 20f;
            }
            wire.TickHeartbeat();
            if (!Ready) return;
            if (now >= nextProfileCheck)
            {
                nextProfileCheck = now + 0.25f;
                CheckLocalProfileEdits();
            }
            if (pendingProfileAccount.Length != 0)
            {
                JsonData pReq = Request("profile");
                pReq["account"] = pendingProfileAccount;
                pendingProfileAccount = "";
                wire.SendJson(MsgType.SOCIAL_REQ, pReq);
            }
            if (now >= nextDirectory)
            {
                JsonData sync = Request("sync");
                sync["games"] = Self != null && LanProtocol.HasKey(Self, "row") ? LanProtocol.GetInt(Self["row"], "games", 0) : 0;
                sync["nickname"] = syncedNick;
                sync["avatar_id"] = syncedAvatarId;
                wire.SendJson(MsgType.SOCIAL_REQ, sync);
                nextDirectory = now + 20f;
            }
        }

        private static void CheckLocalProfileEdits()
        {
            if (!profileInitialized || RoleInfoCache.playerBase == null) return;
            string pendingNick = PlayerPrefs.GetString(PendingNickKey, "").Trim();
            string curName = pendingNick.Length > 0 ? pendingNick : PlayerPrefs.GetString("godx.local.profile.name", "").Trim();
            int curLogo = PlayerPrefs.HasKey("godx.local.profile.logo") ? PlayerPrefs.GetInt("godx.local.profile.logo", 15) : syncedAvatarId;
            int curType = PlayerPrefs.HasKey("godx.local.profile.logo.type") ? PlayerPrefs.GetInt("godx.local.profile.logo.type", 0) : syncedAvatarType;
            int curFrame = PlayerPrefs.HasKey("godx.local.profile.frame") ? PlayerPrefs.GetInt("godx.local.profile.frame", 1) : syncedFrameId;

            bool nameChanged = curName.Length > 0 && (curName != syncedNick || pendingNick.Length > 0);
            bool avatarChanged = curLogo != syncedAvatarId || curType != syncedAvatarType || curFrame != syncedFrameId;
            if (!nameChanged && !avatarChanged) return;

            if (nameChanged && (WemobaWordFilter.IsPlaceholderNickname(curName) || WemobaWordFilter.ContainsSensitive(curName)))
            {
                PlayerPrefs.DeleteKey(PendingNickKey);
                PlayerPrefs.Save();
                localNickProtectUntil = 0f;
                WemobaAccountAuth.HydrateLocalProfile(syncedNick, syncedAvatarId, syncedAvatarType, syncedFrameId);
                WemobaLanNativeRoomUI.ShowToast("昵称包含敏感词或无效，已恢复原昵称");
                return;
            }

            JsonData req = Request("update_profile");
            if (nameChanged)
            {
                req["nickname"] = curName;
                localNickProtectUntil = Time.realtimeSinceStartup + 8f;
            }
            if (avatarChanged)
            {
                req["avatar_id"] = curLogo > 0 ? curLogo : 15;
                req["avatar_type"] = curType >= 0 && curType <= 3 ? curType : 0;
                req["frame_id"] = curFrame > 0 ? curFrame : 1;
            }
            if (nameChanged)
            {
                syncedNick = curName;
                WemobaLanSession.Nickname = curName;
                WemobaAccountAuth.UpdateCachedProfile(curName, curLogo, curType, curFrame);
            }
            if (avatarChanged)
            {
                syncedAvatarId = curLogo;
                syncedAvatarType = curType;
                syncedFrameId = curFrame;
                WemobaAccountAuth.UpdateCachedProfile(syncedNick, curLogo, curType, curFrame);
                try
                {
                    WemobaAvatarPickerHelper.RefreshOwnAvatarVisuals();
                    Messenger.Broadcast("UI_RoleBorderChange");
                }
                catch { }
            }
            wire.SendJson(MsgType.SOCIAL_REQ, req);
        }

        internal static void RequestProfile(string account)
        {
            if (!string.IsNullOrEmpty(account)) pendingProfileAccount = account;
        }

        internal static void TogglePresence()
        {
            bool dnd = !WemobaLanSession.DoNotDisturb;
            WemobaLanSession.DoNotDisturb = dnd;
            WemobaHomeBgSettingsUi.RefreshPresence();
            WemobaLanNativeRoomUI.RefreshPresence();
            WemobaHomeBgSettingsUi.ShowSettingsToast(dnd ? "已开启勿扰模式（不再接收房间邀请）" : "已切换为在线状态");
            if (dnd) WemobaSocialPanel.ClearInvitations();
            if (!opened || !wire.IsConnected || ticket != WemobaAccountAuth.CurrentToken) return;
            JsonData req = Request(LanProtocol.SocialPresence);
            req[LanProtocol.Dnd] = dnd;
            wire.SendJson(MsgType.SOCIAL_REQ, req);
        }

        internal static bool CanInvite(JsonData row)
        {
            return Ready && row != null && WemobaLanSession.IsOnlineRoom && WemobaLanSession.RoomHeroSelectSignal == 0 &&
                !LanProtocol.GetBool(row, LanProtocol.Dnd, false) &&
                LanProtocol.GetBool(row, "available", false) &&
                LanProtocol.GetString(row, "account", "") != Account &&
                LanProtocol.GetString(row, "room", "") != WemobaLanSession.RoomCode;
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
            if (!Ready || string.IsNullOrEmpty(token)) return;
            JsonData req = Request("decline");
            req["token"] = token;
            wire.SendJson(MsgType.SOCIAL_REQ, req);
        }

        internal static bool SendChat(string text)
        {
            if (!Ready) { WemobaLanNativeRoomUI.ShowToast("世界频道连接中，请稍后重试"); return false; }
            string clean = WemobaWordFilter.Mask((text ?? "").Trim());
            if (clean.Length == 0) { WemobaLanNativeRoomUI.ShowToast("发言不能为空"); return false; }
            JsonData req = Request("chat");
            req["text"] = clean;
            wire.SendJson(MsgType.SOCIAL_REQ, req);
            return true;
        }

        internal static bool Verified(FChatInfo info) { return accepted.Contains(info); }

        private static void Receive(JsonData d)
        {
            if (d == null) return;
            string op = LanProtocol.GetString(d, "op", "");
            if (op == "expired")
            {
                denied = true;
                Close();
                WemobaSocialPanel.Disconnected();
            }
            if (op == "profile_rejected")
            {
                PlayerPrefs.DeleteKey(PendingNickKey);
                PlayerPrefs.Save();
                localNickProtectUntil = 0f;
                string nick = LanProtocol.GetString(d, "nickname", syncedNick);
                int avId = LanProtocol.GetInt(d, "avatar_id", syncedAvatarId);
                int avType = LanProtocol.GetInt(d, "avatar_type", syncedAvatarType);
                int frameId = LanProtocol.GetInt(d, "frame_id", syncedFrameId);
                WemobaAccountAuth.HydrateLocalProfile(nick, avId, avType, frameId);
                MarkProfileSynced(nick, avId, avType, frameId);
                WemobaLanNativeRoomUI.ShowToast(LanProtocol.GetString(d, "message", "资料修改失败"));
                return;
            }
            if (op == "expired" || op == "notice" || op == "")
            {
                WemobaLanNativeRoomUI.ShowToast(LanProtocol.GetString(d, "message", "社交请求失败"));
                return;
            }
            if (op == "changed")
            {
                nextDirectory = Math.Min(nextDirectory, Time.realtimeSinceStartup + .3f);
                return;
            }
            if (op == "wait")
            {
                nextDirectory = Time.realtimeSinceStartup + .4f;
                return;
            }
            if (op == "directory") { WemobaSocialNative.Directory(d); return; }
            if (op == "invite") { WemobaSocialPanel.Invitation(d); return; }
            if (op == "profile")
            {
                string id = LanProtocol.HasKey(d, "row") ? LanProtocol.GetString(d["row"], "account", "") : "";
                if (id == Account)
                {
                    Ready = true;
                    Self = d;
                    WemobaSocialNative.ApplySelf();
                }
                else if (id.Length > 0)
                {
                    WemobaSocialNative.ApplyOtherProfile(d);
                }
                return;
            }
            if (op == "chat")
            {
                FChatMgr mgr = CoreEntry.gameContext != null ? CoreEntry.gameContext.chatMgr : null;
                if (mgr == null) return;
                string id = LanProtocol.GetString(d, "account", "");
                ulong uid = WemobaSocialNative.Uid(id);
                string name = LanProtocol.GetString(d, "nickname", id);
                FChatInfo info = new FChatInfo();
                info.chn = EChatChn.World;
                info.sender = new FChatPlayer(uid, name);
                info.text = WemobaWordFilter.Mask(LanProtocol.GetString(d, "text", ""));
                if (accepted.Count == 160) accepted.RemoveAt(0);
                accepted.Add(info);
                mgr.dicChatPlayer[uid] = name;
                mgr.addChatInfo(info, id != Account);
            }
        }

        // Capture ALL roster slots (human + AI) before deinit so server saves full match history.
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
            AddTeam(battle.BlueTeam, slots);
            AddTeam(battle.RedTeam, slots);
        }

        private static void AddTeam(BattleTeam team, List<int> slots)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; i++)
            {
                BattleActor actor = team.Members[i];
                if (actor == null || actor.ActorType != 0 || actor.actorInfo == null || actor.actorInfo.RoleData == null) continue;
                MatchRosterSlot slot = WemobaLanSession.GetSlotForActor(actor);
                if (slot == null || slots.Contains(slot.Slot)) continue;
                slots.Add(slot.Slot);
                JsonData row = new JsonData();
                row["slot"] = slot.Slot;
                row["kills"] = (int)actor.actorInfo.RoleData.KillHeroNum;
                row["deaths"] = (int)actor.actorInfo.RoleData.DeathNum;
                row["assists"] = (int)actor.actorInfo.RoleData.AssistNum;
                row["mvp"] = actor.actorInfo.MVP;
                MAMI_Logic.ActorInfo info = actor.actorInfo;
                List<CSArmDataOne> items = CoreEntry.gameContext.battleInfo.GetArmDataByObjectID(actor.ActorId);
                JsonData arms = new JsonData();
                arms.SetJsonType(JsonType.Array);
                for (int j = 0; items != null && j < items.Count && j < 6; ++j)
                    arms.Add((int)items[j].dwArmID);
                row["arms"] = arms;
                row["money"] = info.AllMoney;
                row["level"] = (int)info.RoleData.Level;
                row["damage"] = (int)info.Damage;
                row["taken"] = (int)info.BeDamaged;
                row["hero_damage"] = (int)info.DamageToHero;
                row["hero_taken"] = (int)info.BeDamagedToHero;
                if (slot.IsAi) row["is_ai"] = true;
                pending.Add(row);
            }
        }

        internal static void AttachResult(JsonData data, string match)
        {
            if (pending != null && pendingMatch == match) data["scoreboard"] = pending;
        }
    }
}
