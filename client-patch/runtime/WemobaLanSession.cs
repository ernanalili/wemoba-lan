using System;
using System.Collections.Generic;
using System.Text;
using System.Reflection;
using LitJson;
using MAMI;
using MAMI_Logic;
using Moba;
using MOBAProtocol;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    public static class WemobaLanSession
    {
        public const string CLIENT_HOTFIX_VERSION = "v27-hf19";
        public const string DEFAULT_SERVER_HOST = "42.194.211.103";
        public const int DEFAULT_SERVER_PORT = 19100;
        private const string LEGACY_SERVER_HOST = "moba.920xingke.com";
        private const int MAX_FRAME_BUFFER_AHEAD = 2700;
        private const int REPLAY_BATCH_FRAMES = 900;
        private const int REPLAY_PREFETCH_LOW_WATERMARK = 450;
        private static readonly int[] SafeFallbackHeroes = new int[] { 22, 23, 28, 29, 30, 33, 34, 35, 36, 37 };

        internal static bool DoNotDisturb
        {
            get { return PlayerPrefs.GetInt("Wemoba_Dnd_" + WemobaAccountAuth.CurrentAccount, 0) != 0; }
            set
            {
                PlayerPrefs.SetInt("Wemoba_Dnd_" + WemobaAccountAuth.CurrentAccount, value ? 1 : 0);
                PlayerPrefs.Save();
            }
        }

        public static readonly WemobaLanSocket Socket = new WemobaLanSocket();

        public static bool IsOnlineRoom = false;
        public static bool IsOnlineGame = false;
        public static bool IsBattleStarted = false;
        public static bool IsExecutingFrameCmd = false;
        public static bool ForceImmediateLobbyAbort = false;

        public static string ServerHost = DEFAULT_SERVER_HOST;
        public static int ServerPort = DEFAULT_SERVER_PORT;
        public static string CreateRoomSecret = "";
        private static string _activePlayerId;
        public static string PlayerId { get { return _activePlayerId ?? WemobaAccountAuth.CurrentAccount; } }
        public static string Nickname = "PLAYER";

        public static string SelectedMode = "5v5";
        public static int SelectedMapId = 1902;
        public static bool UseBig5v5Map = true;
        public static bool FillAiBots = true;
        public static int SelectedHeroId = 0;
        public static int SelectedSkinId = 0;
        public static int SelectedSummonerSkillId = 101; // Packed [24000000, 24000001]
        public static bool PickingHeroViaNativeUI = false;
        public static int RoomHeroSelectSignal = 0; // 0 = Room Lobby (PVPTeamPanelCtrl), 1 = 3D Hero Select (PVPHeroSelectCtrl)
        public static bool HostWaitingAutoStart = false;

        public static string RoomCode = "";
        public static int MySlot = 0;
        public static int MyTeam = 1; // 1 = Blue, 2 = Red
        public static RoomSnapshotData CurrentRoom = null;
        public static MatchInitData CurrentMatchInit = null;
        public static ReplayControlData ActiveReplayCtrl = null;
        public static string PendingAutoRejoinRoomCode = "";
        private static string _pendingActiveRoom;
        private static float _pendingLobbyDeadline;
        private static string _unrecoverableMatchId;
        private static bool _activeRoomLobby;
        private static long _activeRoomDeadline;

        internal static bool RoomEntryPending
        {
            get
            {
                return _pendingActiveRoom != null || _activeRoomDeadline != 0 ||
                    !string.IsNullOrEmpty(PendingAutoRejoinRoomCode) ||
                    !string.IsNullOrEmpty(_pendingActionAfterConnect) || _awaitingRoomJoinResp;
            }
        }
        private static float _pendingAutoRejoinReadyAt = 0f;
        private static float _pendingAutoRejoinDeadline;

        public static bool IsReplayMode
        {
            get { return ActiveReplayCtrl != null && ActiveReplayCtrl.IsReplay; }
        }

        // Self-managed online slot roster (replaces base.apk.1 GodxBotRoster completely)
        public static int OnlineTeamSize = 5;
        public static string[] OnlineSlotNames = null;
        public static int[] OnlineSlotHeroes = null;
        public static int[] OnlineSlotSkins = null;
        public static int[] OnlineBlueSlots = new int[0];
        public static int[] OnlineRedSlots = new int[0];

        public static uint LastExecutedFrame = 0;
        public static uint HighestReceivedFrame = 0;
        public static bool BattleLoadedSent = false;
        public static bool MatchEndReported = false;
        public static int LastMatchWinningTeam = 0;
        public static string LastMatchEndReason = "";
        public static string StatusMessage = "OFFLINE (READY)";

        private static bool _prefsLoaded = false;
        private static readonly List<RawWirePacket> _drainScratch = new List<RawWirePacket>(64);
        private static readonly Dictionary<uint, ServerFrameBroadcast> _frameBuffer = new Dictionary<uint, ServerFrameBroadcast>();
        private static readonly Queue<comm_sync_struct> _pendingExtCmds = new Queue<comm_sync_struct>();
        private static readonly List<comm_sync_struct> _unackedCriticalExtCmds = new List<comm_sync_struct>(16);
        private static uint _reconnectAckBarrierFrame = 0u;
        internal static uint ReconnectViewFrame;
        private const int MAX_UNACKED_CRITICAL_EXT_CMDS = 16;
        private static readonly Dictionary<int, int> _actorIdToSlot = new Dictionary<int, int>();
        public static readonly Dictionary<ulong, bool> OnlineChatMaskedRoleIds = new Dictionary<ulong, bool>();

        private const int MAX_AUTO_RECONNECT_ATTEMPTS = 15;
        private const float MAX_AUTO_RECONNECT_DURATION_SEC = 35f;
        private const float MAX_LOBBY_RECONNECT_DURATION_SEC = 45f;
        private const float LOBBY_RECONNECT_INTERVAL_SEC = 1.5f;
        private const float LOW_FREQ_RECONNECT_INTERVAL_SEC = 9.0f;
        private static float _nextAutoReconnectTime = 0f;
        private static int _autoReconnectAttempts = 0;
        private static float _autoReconnectStartTime = 0f;
        private static bool _autoReconnectAbandoned = false;
        private static bool _autoReconnectLowFreqMode = false;
        private static float _lastReplayReqTime = 0f;
        private static readonly Dictionary<uint, float> _pendingReplayRequests = new Dictionary<uint, float>();
        private static float _pendingIdleDisconnectAt = 0f;
        private static string _lastValidRoomCode = "";

        private const int MAX_REPLAY_NO_PROGRESS_RETRIES = 3;
        private static uint _lastReplayReqFromFrame = 0u;
        private static int _replayNoProgressCount = 0;
        private static bool _replayAbortedClipped = false;
        private static uint _maxBufferedFrame = 0u;
        private static uint _contiguousBufferedFrame = 0u;
        private static uint _pendingPrefetchFromFrame = 0u;
        private static float _pendingPrefetchSetTime = 0f;

        private static bool _hasPendingEndMatch = false;
        private static string _pendingEndMatchId = "";
        private static string _pendingEndMatchRoomCode = "";
        private static int _pendingEndMatchWinningTeam = 0;
        private static string _pendingEndMatchReason = "";
        private static float _pendingEndMatchDeadline = 0f;

        public delegate string DesyncDiagProvider(uint frameNo);
        public static DesyncDiagProvider OnDesyncDiagRequested = null;

        private static bool _showingReconnectNetDelay = false;
        private static bool _reconnectBlockedByVersionMismatch = false;
        private static bool _desyncDiagSentThisMatch = false;
        private static string _ignoringRoomCode = "";
        private static string _lastJoinAttemptRoomCode = "";
        private static float _lastJoinRequestTime = -10f;
        private static string _lastNotFoundRoomCode = "";
        private static float _lastNotFoundRoomTime = -10f;
        private static bool _triedJoinFallbackReconnect = false;
        private static bool _awaitingRoomJoinResp = false;
        private static bool _offlineMode;

        private static string _pendingActionAfterConnect = "";
        private static string _pendingJoinCode = "";
        private static string _pendingCreateMode = "5v5";
        private static int _pendingCreateMapId = 1902;
        private static bool _pendingCreateRanked;

        internal static bool IsOfficialRankedMatch()
        {
            // Settlement can clear the room before the driver releases the battle.
            if (IsOnlineGame) return CurrentMatchInit.Ranked;
            if (IsOnlineRoom) return CurrentRoom != null && CurrentRoom.Ranked;
            return GodxRankedLocal.ranked;
        }

        public static string MakeDefaultAsciiNick()
        {
            string pid = PlayerId ?? "";
            string suffix = pid.Length >= 4 ? pid.Substring(pid.Length - 4).ToUpperInvariant() : "0001";
            return "P_" + suffix;
        }

        public static string ResolveInGamePlayerNickname()
        {
            try
            {
                RoleBaseCS rb = RoleInfoCache.playerBase;
                if (rb != null && rb.szName != null)
                {
                    string roleName = GameDataMgr.GetDBString(rb.szName);
                    if (!string.IsNullOrEmpty(roleName))
                    {
                        string trimmed = roleName.Trim();
                        if (trimmed.Length > 0 && !WemobaWordFilter.IsPlaceholderNickname(trimmed))
                        {
                            return trimmed;
                        }
                    }
                }
            }
            catch
            {
            }
            string authNick = WemobaAccountAuth.CurrentNickname;
            if (!string.IsNullOrEmpty(authNick) && !WemobaWordFilter.IsPlaceholderNickname(authNick))
            {
                return authNick.Trim();
            }
            string authAcc = WemobaAccountAuth.CurrentAccount;
            if (!string.IsNullOrEmpty(authAcc))
            {
                return authAcc.Trim();
            }
            return null;
        }

        public static void RefreshNicknameFromRoleIfAvailable()
        {
            string inGameName = ResolveInGamePlayerNickname();
            if (!string.IsNullOrEmpty(inGameName))
            {
                Nickname = inGameName;
            }
            else if (string.IsNullOrEmpty(Nickname) || WemobaWordFilter.IsPlaceholderNickname(Nickname))
            {
                Nickname = MakeDefaultAsciiNick();
            }
        }

        public static void LoadPrefsIfNeeded()
        {
            if (_prefsLoaded) return;
            _prefsLoaded = true;

            try
            {
                bool migrated = false;
                string savedHost = PlayerPrefs.GetString("wemoba_lan_host", DEFAULT_SERVER_HOST);
                if (string.IsNullOrEmpty(savedHost))
                {
                    ServerHost = DEFAULT_SERVER_HOST;
                }
                else
                {
                    string trimmedHost = savedHost.Trim();
                    if (string.Equals(trimmedHost, LEGACY_SERVER_HOST, StringComparison.OrdinalIgnoreCase))
                    {
                        ServerHost = DEFAULT_SERVER_HOST;
                        PlayerPrefs.SetString("wemoba_lan_host", DEFAULT_SERVER_HOST);
                        migrated = true;
                    }
                    else
                    {
                        ServerHost = trimmedHost;
                    }
                }

                string saved = PlayerPrefs.GetString("Wemoba_Auth_Server_v1", "");
                if (saved.StartsWith(LEGACY_SERVER_HOST + ":", StringComparison.OrdinalIgnoreCase))
                {
                    PlayerPrefs.SetString("Wemoba_Auth_Server_v1", DEFAULT_SERVER_HOST + saved.Substring(LEGACY_SERVER_HOST.Length));
                    migrated = true;
                }
                if (migrated) PlayerPrefs.Save();

                int savedPort = PlayerPrefs.GetInt("wemoba_lan_port", DEFAULT_SERVER_PORT);
                if (savedPort > 0 && savedPort <= 65535) ServerPort = savedPort;

                CreateRoomSecret = PlayerPrefs.GetString("wemoba_lan_create_secret", "") ?? "";

                string savedNick = PlayerPrefs.GetString("wemoba_lan_nick", "");
                if (!string.IsNullOrEmpty(savedNick) && !WemobaWordFilter.IsPlaceholderNickname(savedNick))
                {
                    Nickname = savedNick;
                }
                else
                {
                    Nickname = ResolveInGamePlayerNickname() ?? MakeDefaultAsciiNick();
                }

                SelectedHeroId = PlayerPrefs.GetInt("wemoba_lan_hero", 0);
                SelectedSkinId = PlayerPrefs.GetInt("wemoba_lan_skin", 0);
                if (WemobaLanDetRandom.IsBlacklistedSkinId(SelectedSkinId))
                {
                    SelectedSkinId = 0;
                }
                int savedSum = PlayerPrefs.GetInt("wemoba_lan_sum_skill", 101);
                if (savedSum > 0)
                {
                    SelectedSummonerSkillId = savedSum;
                }
                _lastValidRoomCode = PlayerPrefs.GetString("wemoba_lan_last_room_code", "");
            }
            catch
            {
            }
        }

        public static void SavePrefs()
        {
            try
            {
                PlayerPrefs.SetString("wemoba_lan_host", string.IsNullOrEmpty(ServerHost) ? DEFAULT_SERVER_HOST : ServerHost);
                PlayerPrefs.SetInt("wemoba_lan_port", ServerPort);
                PlayerPrefs.SetString("wemoba_lan_create_secret", CreateRoomSecret ?? "");
                PlayerPrefs.SetString("wemoba_lan_nick", string.IsNullOrEmpty(Nickname) ? MakeDefaultAsciiNick() : Nickname);
                PlayerPrefs.SetInt("wemoba_lan_hero", SelectedHeroId);
                PlayerPrefs.SetInt("wemoba_lan_skin", SelectedSkinId);
                PlayerPrefs.SetInt("wemoba_lan_sum_skill", SelectedSummonerSkillId);
                PlayerPrefs.SetString("wemoba_lan_last_room_code", _lastValidRoomCode ?? "");
                PlayerPrefs.Save();
            }
            catch
            {
            }
        }

        private static void RecordLastValidRoomCode(string code)
        {
            string clean = (code ?? "").Trim();
            if (_lastValidRoomCode == clean) return;
            _lastValidRoomCode = clean;
            try
            {
                PlayerPrefs.SetString("wemoba_lan_last_room_code", _lastValidRoomCode);
                PlayerPrefs.Save();
            }
            catch
            {
            }
        }

        private static void ScheduleIdleDisconnect(float delaySec)
        {
            if (!Socket.IsConnected && !Socket.IsConnecting)
            {
                _pendingIdleDisconnectAt = 0f;
                return;
            }
            float target = Time.realtimeSinceStartup + (delaySec > 0f ? delaySec : 0.25f);
            if (_pendingIdleDisconnectAt <= 0f || target < _pendingIdleDisconnectAt)
            {
                _pendingIdleDisconnectAt = target;
            }
        }

        private static int NormalizeHeroSkinId(int heroId, int skinId)
        {
            if (heroId <= 0)
            {
                return 0;
            }
            if (skinId > 0 && !WemobaLanDetRandom.IsBlacklistedSkinId(skinId))
            {
                return skinId;
            }
            int defSkin = WemobaLanDetRandom.GetDefaultSkinIdForHero(heroId);
            if (defSkin > 0 && !WemobaLanDetRandom.IsBlacklistedSkinId(defSkin))
            {
                return defSkin;
            }
            int fallback = (heroId == 101) ? 1036 : (1000 + heroId);
            return WemobaLanDetRandom.IsBlacklistedSkinId(fallback) ? 0 : fallback;
        }

        // ---------------- Summoner Skill Deterministic Pack/Unpack & Cold-Start HeroCache wID Guard ----------------

        public static bool IsValidSummonerSkillRoleId(int roleId)
        {
            return roleId >= 24000000 && roleId <= 24000009;
        }

        public static int PackSummonerSkills(int s0, int s1)
        {
            int idx0 = IsValidSummonerSkillRoleId(s0) ? (s0 - 24000000) : 0;
            int idx1 = IsValidSummonerSkillRoleId(s1) ? (s1 - 24000000) : 1;
            if (idx1 == idx0)
            {
                idx1 = (idx0 == 0) ? 1 : 0;
            }
            return 100 + idx0 * 10 + idx1;
        }

        public static void UnpackSummonerSkills(int packed, out int s0, out int s1)
        {
            if (packed >= 100 && packed <= 199)
            {
                int idx0 = (packed - 100) / 10;
                int idx1 = (packed - 100) % 10;
                if (idx0 < 0 || idx0 > 9) idx0 = 0;
                if (idx1 < 0 || idx1 > 9 || idx1 == idx0)
                {
                    idx1 = (idx0 == 0) ? 1 : 0;
                }
                s0 = 24000000 + idx0;
                s1 = 24000000 + idx1;
                return;
            }
            if (IsValidSummonerSkillRoleId(packed))
            {
                s0 = packed;
                s1 = (packed == 24000000) ? 24000001 : 24000000;
                return;
            }
            if (packed >= 1 && packed <= 10)
            {
                int idx0 = (packed - 1) % 10;
                int idx1 = (idx0 == 1) ? 0 : 1;
                s0 = 24000000 + idx0;
                s1 = 24000000 + idx1;
                return;
            }
            s0 = 24000000;
            s1 = 24000001;
        }

        public static bool SyncLocalSummonerSkillFromTalentMgr(int heroId)
        {
            if (heroId <= 0 || CoreEntry.gameContext == null || CoreEntry.gameContext.TalentSkillMgr == null) return false;
            List<uint> list = CoreEntry.gameContext.TalentSkillMgr.GetHeroLastChooseSkill(heroId);
            if (list == null || list.Count < 2 || !IsValidSummonerSkillRoleId((int)list[0])) return false;
            int packed = PackSummonerSkills((int)list[0], (int)list[1]);
            if (packed == SelectedSummonerSkillId) return false;
            SelectedSummonerSkillId = packed;
            return true;
        }

        public static void EnsureHeroCacheServerIdsInitialized()
        {
            try
            {
                Growth35.Prepare();
            }
            catch
            {
            }
            try
            {
                List<MBHeroData> list = HeroCache.heroList;
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        MBHeroData hd = list[i];
                        if (hd != null && hd.heroID > 0)
                        {
                            if (hd.heroSeverData == null)
                            {
                                hd.heroSeverData = new HeroDataCS();
                            }
                            hd.heroSeverData.wID = (ushort)hd.heroID;
                        }
                    }
                }
                for (int hid = 1; hid <= 150; hid++)
                {
                    MBHeroData hd = HeroCache.GetHeroDataByID(hid, false);
                    if (hd != null && hd.heroID > 0 && hd.heroSeverData != null)
                    {
                        hd.heroSeverData.wID = (ushort)hd.heroID;
                    }
                }
            }
            catch
            {
            }
        }

        public static void EnsureNonZeroPvp5v5CountForTalentUI()
        {
            try
            {
                if (RoleInfoCache.PvpAchievementInfo != null &&
                    (RoleInfoCache.PvpAchievementInfo.dw5V5Count == 0u || RoleInfoCache.PvpAchievementInfo.dw5V5Count > 1000u))
                {
                    RoleInfoCache.PvpAchievementInfo.dw5V5Count = 1u;
                }
            }
            catch
            {
            }
        }

        public static bool IsHeroPickedByTeammate(RoomSnapshotData snap, int heroId)
        {
            if (snap == null || heroId <= 0 || snap.Players == null)
            {
                return false;
            }
            int canonicalMapId = WemobaLanDetRandom.ResolveCanonicalMapId(snap.Mode, snap.MapId);
            if (canonicalMapId == 1914)
            {
                return false;
            }
            for (int i = 0; i < snap.Players.Count; i++)
            {
                RoomPlayerView p = snap.Players[i];
                if (p == null) continue;
                if (!string.IsNullOrEmpty(PlayerId) && p.PlayerId == PlayerId) continue;
                if (p.Slot == MySlot) continue;
                if (p.Team == MyTeam && p.HeroId == heroId)
                {
                    return true;
                }
            }
            return false;
        }

        public static void EnsureDefaultHeroSelected()
        {
            if (SelectedHeroId > 0 && WemobaLanDetRandom.IsValidPlayableHero(SelectedHeroId))
            {
                if (SelectedSkinId != 0 &&
                    (WemobaLanDetRandom.IsBlacklistedSkinId(SelectedSkinId) ||
                     !WemobaLanDetRandom.IsValidSkinForHero(SelectedHeroId, SelectedSkinId)))
                {
                    SelectedSkinId = 0;
                }
                return;
            }
            List<HeroChoiceInfo> catalog = WemobaLanDetRandom.GetValidHeroCatalog();
            if (catalog != null && catalog.Count > 0)
            {
                SelectedHeroId = catalog[0].HeroId;
                SelectedSkinId = (catalog[0].Skins.Count > 1) ? catalog[0].Skins[1].SkinId : 0;
            }
        }

        public static void EnsureDefaultHeroSelectedForRoom(RoomSnapshotData snap)
        {
            EnsureDefaultHeroSelected();
            if (snap == null || SelectedHeroId <= 0 || !IsHeroPickedByTeammate(snap, SelectedHeroId))
            {
                return;
            }
            List<HeroChoiceInfo> catalog = WemobaLanDetRandom.GetValidHeroCatalog();
            if (catalog == null) return;
            for (int i = 0; i < catalog.Count; i++)
            {
                HeroChoiceInfo item = catalog[i];
                if (item != null && item.HeroId > 0 && !IsHeroPickedByTeammate(snap, item.HeroId))
                {
                    SelectedHeroId = item.HeroId;
                    int savedSkin = 0;
                    try
                    {
                        savedSkin = HeroSkinMgr.GetUseSkinId(item.HeroId);
                    }
                    catch
                    {
                        savedSkin = 0;
                    }
                    if (savedSkin > 0 && WemobaLanDetRandom.IsValidSkinForHero(item.HeroId, savedSkin))
                    {
                        SelectedSkinId = savedSkin;
                    }
                    else
                    {
                        SelectedSkinId = (item.Skins != null && item.Skins.Count > 1) ? item.Skins[1].SkinId : 0;
                    }
                    return;
                }
            }
        }

        public static int GetPreferredMapIdForMode(string mode)
        {
            if (mode == "1v1") return 1;
            if (mode == "3v3") return WemobaLanDetRandom.ResolveCanonicalMapId("3v3", 1);
            if (SelectedMapId == 1901 || SelectedMapId == 1902 || WemobaSurrenderAndModeRules.IsAramMap(SelectedMapId) || SelectedMapId == 1913 || SelectedMapId == 1914)
            {
                return SelectedMapId;
            }
            return UseBig5v5Map ? 1902 : 1901;
        }

        public static bool IsHost()
        {
            if (CurrentRoom == null || string.IsNullOrEmpty(PlayerId)) return false;
            return CurrentRoom.HostPlayerId == PlayerId;
        }

        public static bool IsLocalPlayerReadyInSnapshot()
        {
            if (CurrentRoom == null || CurrentRoom.Players == null) return false;
            for (int i = 0; i < CurrentRoom.Players.Count; i++)
            {
                RoomPlayerView p = CurrentRoom.Players[i];
                if (!p.IsAi && p.PlayerId == PlayerId)
                {
                    return p.Ready;
                }
            }
            return false;
        }

        public static bool AreAllOtherConnectedHumansReady()
        {
            if (CurrentRoom == null || CurrentRoom.Players == null) return true;
            for (int i = 0; i < CurrentRoom.Players.Count; i++)
            {
                RoomPlayerView p = CurrentRoom.Players[i];
                if (p != null && !p.IsAi && p.PlayerId != PlayerId && (!p.Connected || !p.Ready))
                {
                    return false;
                }
            }
            return true;
        }

        public static bool AreAllConnectedHumansReady(RoomSnapshotData snap)
        {
            if (snap == null || snap.Players == null || snap.Players.Count == 0) return false;
            int humanCount = 0;
            for (int i = 0; i < snap.Players.Count; i++)
            {
                RoomPlayerView p = snap.Players[i];
                if (p != null && !p.IsAi)
                {
                    humanCount++;
                    if (!p.Connected || !WemobaLanNativeRoomUI.StageReady(snap, p)) return false;
                }
            }
            return humanCount > 0;
        }

        // ---------------- Cross-Match Offline Godx State Isolation ----------------

        public static void ClearOfflineGodxStateForOnline()
        {
            try
            {
                GodxBotRoster.names = null;
                GodxBotRoster.skins = null;
                GodxBotRoster.borders = null;
                GodxBotRoster.players = null;
                GodxBotRoster.heroes = null;
                GodxBotRoster.logged = null;
                GodxBotRoster.card = 0;
                GodxBotRoster.LocalGemHero = 0;
                GodxRankedLocal.Clear();
                LoadingArtwork.EndOfflineAdventure();
                GodxModesLocal.Reset();
                WemobaPracticeSandbox.ResetOnBattleExit();
                if (CoreEntry.instance != null)
                {
                    CoreEntry.instance.gameType = EGameType.PvpType;
                    CoreEntry.instance.battleBlessWare = 0u;
                }
                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.blueHeroSeekPath = null;
                    CoreEntry.gameContext.redHeroSeekPath = null;
                }
            }
            catch
            {
            }
        }

        // ---------------- Network Actions (C2S) ----------------

        public static void ConnectOnly()
        {
            LoadPrefsIfNeeded();
            RefreshNicknameFromRoleIfAvailable();
            SavePrefs();
            _pendingActionAfterConnect = "";
            StatusMessage = "CONNECTING TO SERVER...";
            Socket.ConnectAsync(ServerHost, ServerPort);
        }

        private static bool RequireAccount()
        {
            if (WemobaAccountAuth.IsLoggedIn) return true;
            StatusMessage = "请先登录账号";
            WemobaLanNativeRoomUI.ShowToast(StatusMessage, 3f);
            return false;
        }

        private static bool AttachAccount(JsonData request)
        {
            if (!WemobaAccountAuth.IsLoggedIn)
            {
                RejectAccount("登录已过期");
                return false;
            }
            request["player_id"] = PlayerId;
            request["auth_token"] = WemobaAccountAuth.CurrentToken;
            WemobaClientSecurity.Attach(request);
            return true;
        }

        private static void RejectAccount(string reason)
        {
            bool inRoom = IsOnlineRoom;
            bool inBattle = IsOnlineGame;
            WemobaAccountAuth.Logout();
            if (inBattle) RequestAbortOnlineBattleToLobby(reason);
            else
            {
                ResetOnlineState(reason);
                if (inRoom) WemobaLanNativeRoomUI.ExitRoomToOriginLobby();
            }
            // Logout disconnects the socket, but ResetOnlineState resets the retry flag.
            _autoReconnectAbandoned = true;
            SetBattleReconnectSpinner(false, null);
            WemobaLanNativeRoomUI.ShowToast(reason + "，请返回登录页重新登录账号", 5f);
        }

        internal static void DisconnectAccount()
        {
            ClearActiveRoom();
            WemobaVoiceClient.ClearSession(true);
            ClearPendingEndMatch();
            _pendingActionAfterConnect = "";
            _pendingJoinCode = "";
            _awaitingRoomJoinResp = false;
            _autoReconnectAbandoned = true;
            _nextAutoReconnectTime = 0f;
            Socket.Disconnect();
            _drainScratch.Clear();
            PendingAutoRejoinRoomCode = "";
            _pendingAutoRejoinReadyAt = 0f;
        }

        public static void RequestCreateRoom(string mode, int mapId, bool ranked)
        {
            if (WemobaLanNativeRoomUI.BlockRoomSwitch()) return;
            if (WemobaLanNativeRoomUI.HandleHeroSelectBackOut() || _activeRoomDeadline != 0 || _pendingActiveRoom != null) return;
            if (ranked && WemobaDataOverlay.HasExternalTdr)
            {
                WemobaLanNativeRoomUI.ShowToast("排位需要原版数据，请移除 wemoba_overlay/tdr 替换表并重启");
                return;
            }
            if (!RequireAccount()) return;
            _offlineMode = false;
            _pendingIdleDisconnectAt = 0f;
            _reconnectBlockedByVersionMismatch = false;
            _ignoringRoomCode = "";
            ClearPendingEndMatch();
            ClearOfflineGodxStateForOnline();
            LoadPrefsIfNeeded();
            RefreshNicknameFromRoleIfAvailable();
            EnsureDefaultHeroSelected();

            if (IsOnlineRoom && Socket.IsConnected)
            {
                JsonData leaveReq = new JsonData();
                leaveReq.SetJsonType(JsonType.Object);
                Socket.SendJson(MsgType.LEAVE_ROOM_REQ, leaveReq);
                ResetOnlineState("SWITCHING ROOM");
            }

            SelectedMode = string.IsNullOrEmpty(mode) ? "5v5" : mode;
            SelectedMapId = mapId;
            _pendingCreateMode = SelectedMode;
            _pendingCreateMapId = mapId;
            _pendingCreateRanked = ranked;
            if (SelectedMode == "5v5")
            {
                UseBig5v5Map = (mapId != 1901);
            }
            HostWaitingAutoStart = false;
            RoomHeroSelectSignal = 0;
            SavePrefs();

            if (!Socket.IsConnected)
            {
                _pendingActionAfterConnect = "CREATE";
                StatusMessage = "CONNECTING & CREATING " + SelectedMode.ToUpperInvariant() + " ROOM...";
                WemobaLanNativeRoomUI.ShowToast("正在连接服务器创建 " + SelectedMode.ToUpperInvariant() + " 房间...", 1.6f);
                Socket.ConnectAsync(ServerHost, ServerPort);
                return;
            }
            SendCreateRoomNow();
        }

        public static void RetryPendingCreateWithSecret(string secret)
        {
            LoadPrefsIfNeeded();
            CreateRoomSecret = (secret ?? "").Trim();
            SavePrefs();

            string mode = string.IsNullOrEmpty(_pendingCreateMode) ? SelectedMode : _pendingCreateMode;
            int mapId = (_pendingCreateMapId > 0) ? _pendingCreateMapId : GetPreferredMapIdForMode(mode);
            RequestCreateRoom(mode, mapId, _pendingCreateRanked);
        }

        private static void AddGeometry(JsonData req, int mapId)
        {
            req["logic_engine_ver"] = 2;
            // Joining by code (including reconnect) gives us no room snapshot yet.
            // Send all map commitments so the server can select the actual map.
            if (mapId == 0)
            {
                mapId = GetPreferredMapIdForMode(SelectedMode);
                JsonData hashes = new JsonData();
                int[] ids = { 1, 1901, 1902, 1908, 1913, 1914, 1915 };
                for (int i = 0; i < ids.Length; ++i)
                    hashes[ids[i].ToString()] = WemobaAuthNavData.GetGeometryHashHex(ids[i]);
                req["nav_geom_hashes"] = hashes;
            }
            req["map_id"] = mapId;
            req["nav_geom_hash"] = WemobaAuthNavData.GetGeometryHashHex(mapId);
        }

        private static void SendCreateRoomNow()
        {
            int targetMap = GetPreferredMapIdForMode(SelectedMode);
            JsonData req = new JsonData();
            req["mode"] = SelectedMode;
            req["ranked"] = _pendingCreateRanked;
            req["nickname"] = Nickname;
            if (!AttachAccount(req)) return;
            if (!WemobaSurrenderAndModeRules.IsAramMap(targetMap))
            {
                EnsureDefaultHeroSelected();
                SelectedSkinId = NormalizeHeroSkinId(SelectedHeroId, SelectedSkinId);
                req["hero_id"] = SelectedHeroId;
                req["skin_id"] = SelectedSkinId;
            }
            req["summoner_skill_id"] = SelectedSummonerSkillId;
            req["stone_ids"] = BuildJsonIntArray(GetLocalClampedStoneIds());
            AddGeometry(req, targetMap);
            req["client_build"] = LanBuildInfo.CLIENT_BUILD_VERSION;
            req["hotfix_version"] = CLIENT_HOTFIX_VERSION;
            req["data_hash"] = WemobaDataOverlay.CompatibilityHash;
            req["capabilities"] = BuildCapabilitiesArray();
            if (!string.IsNullOrEmpty(CreateRoomSecret))
            {
                req["create_secret"] = CreateRoomSecret.Trim();
            }
            _awaitingRoomJoinResp = true;
            Socket.SendJson(MsgType.CREATE_ROOM_REQ, req);
            StatusMessage = "CREATING ROOM (" + SelectedMode.ToUpperInvariant() + ")...";
        }

        private static string joinInvite;
        public static void RequestJoinRoom(string code)
        {
            JoinWithInvite(code, null);
        }

        internal static void JoinWithInvite(string code, string token)
        {
            if (WemobaLanNativeRoomUI.BlockRoomSwitch()) return;
            if (WemobaLanNativeRoomUI.HandleHeroSelectBackOut() || _activeRoomDeadline != 0 || _pendingActiveRoom != null) return;
            if (!RequireAccount()) return;
            _pendingIdleDisconnectAt = 0f;
            _reconnectBlockedByVersionMismatch = false;
            _ignoringRoomCode = "";
            _triedJoinFallbackReconnect = false;
            ClearPendingEndMatch();
            ClearOfflineGodxStateForOnline();
            LoadPrefsIfNeeded();
            RefreshNicknameFromRoleIfAvailable();
            EnsureDefaultHeroSelected();
            string trimmed = (code ?? "").Trim();
            if (trimmed.Length != 6)
            {
                StatusMessage = "ENTER 6-DIGIT ROOM CODE";
                WemobaLanNativeRoomUI.ShowToast("请输入6位数字房间号");
                return;
            }

            float nowJoin = Time.realtimeSinceStartup;
            if (trimmed == _lastNotFoundRoomCode &&
                nowJoin - _lastNotFoundRoomTime >= 0f &&
                nowJoin - _lastNotFoundRoomTime < 3.0f)
            {
                StatusMessage = "ROOM NOT FOUND [" + trimmed + "]";
                WemobaLanNativeRoomUI.ShowToast("房间 " + trimmed + " 不存在或已解散，请核对6位房号", 2.2f);
                return;
            }
            if (nowJoin - _lastJoinRequestTime >= 0f &&
                nowJoin - _lastJoinRequestTime < 1.0f &&
                (_awaitingRoomJoinResp || _pendingActionAfterConnect == "JOIN" || trimmed == _lastJoinAttemptRoomCode))
            {
                WemobaLanNativeRoomUI.ShowToast("操作太快，请稍候 1 秒再试", 1.2f);
                return;
            }
            _offlineMode = false;
            joinInvite = token;
            _lastJoinRequestTime = nowJoin;
            _lastJoinAttemptRoomCode = trimmed;

            if (token == null && IsOnlineRoom && Socket.IsConnected && RoomCode != trimmed)
            {
                JsonData leaveReq = new JsonData();
                leaveReq.SetJsonType(JsonType.Object);
                Socket.SendJson(MsgType.LEAVE_ROOM_REQ, leaveReq);
                ResetOnlineState("SWITCHING ROOM");
            }

            HostWaitingAutoStart = false;
            RoomHeroSelectSignal = 0;
            SavePrefs();

            if (!Socket.IsConnected)
            {
                _pendingJoinCode = trimmed;
                _pendingActionAfterConnect = "JOIN";
                StatusMessage = "CONNECTING & JOINING [" + trimmed + "]...";
                WemobaLanNativeRoomUI.ShowToast("正在连接服务器并加入房间 " + trimmed + " ...", 1.6f);
                Socket.ConnectAsync(ServerHost, ServerPort);
                return;
            }
            WemobaLanNativeRoomUI.ShowToast("正在加入房间 " + trimmed + " ...", 1.4f);
            SendJoinRoomNow(trimmed);
        }

        private static void SendJoinRoomNow(string code)
        {
            _lastJoinAttemptRoomCode = code ?? "";
            _triedJoinFallbackReconnect = false;
            EnsureDefaultHeroSelected();
            SelectedSkinId = NormalizeHeroSkinId(SelectedHeroId, SelectedSkinId);
            JsonData req = new JsonData();
            if (joinInvite != null) req["invite_token"] = joinInvite;
            joinInvite = null;
            req["room_code"] = code;
            req["nickname"] = Nickname;
            if (!AttachAccount(req)) return;
            req["hero_id"] = SelectedHeroId;
            req["skin_id"] = SelectedSkinId;
            req["summoner_skill_id"] = SelectedSummonerSkillId;
            req["stone_ids"] = BuildJsonIntArray(GetLocalClampedStoneIds());
            req["client_build"] = LanBuildInfo.CLIENT_BUILD_VERSION;
            req["hotfix_version"] = CLIENT_HOTFIX_VERSION;
            req["data_hash"] = WemobaDataOverlay.CompatibilityHash;
            req["capabilities"] = BuildCapabilitiesArray();
            _awaitingRoomJoinResp = true;
            AddGeometry(req, 0);
            Socket.SendJson(MsgType.JOIN_ROOM_REQ, req);
            StatusMessage = "JOINING ROOM [" + code + "]...";
        }

        private static JsonData BuildCapabilitiesArray()
        {
            JsonData arr = new JsonData();
            arr.SetJsonType(JsonType.Array);
            arr.Add("bp_v1");
            if (!WemobaDataOverlay.HasExternalTdr) arr.Add("ranked_v1");
            return arr;
        }

        public static void RequestBpToggleDraft(bool enabled)
        {
            if (!Socket.IsConnected || !IsOnlineRoom) return;
            JsonData req = new JsonData();
            req["action"] = "toggle_draft";
            req["enabled"] = enabled;
            Socket.SendJson(MsgType.BP_ACTION_REQ, req);
        }

        public static void RequestBpStart(bool fillAi)
        {
            if (!Socket.IsConnected || !IsOnlineRoom) return;
            JsonData req = new JsonData();
            req["action"] = "start_bp";
            req["fill_ai"] = fillAi;
            req["bans_per_team"] = 2;
            Socket.SendJson(MsgType.BP_ACTION_REQ, req);
        }

        public static void RequestBpHover(int heroId)
        {
            if (!Socket.IsConnected || !IsOnlineRoom) return;
            JsonData req = new JsonData();
            req["action"] = "hover";
            req["hero_id"] = heroId;
            Socket.SendJson(MsgType.BP_ACTION_REQ, req);
        }

        public static void RequestBpLock(int heroId, int skinId)
        {
            if (!Socket.IsConnected || !IsOnlineRoom) return;
            JsonData req = new JsonData();
            req["action"] = "lock";
            req["hero_id"] = heroId;
            if (skinId > 0) req["skin_id"] = skinId;
            Socket.SendJson(MsgType.BP_ACTION_REQ, req);
        }

        public static void RequestBpSwapRequest(int targetSlot)
        {
            if (!Socket.IsConnected || !IsOnlineRoom) return;
            JsonData req = new JsonData();
            req["action"] = "swap_request";
            req["target_slot"] = targetSlot;
            Socket.SendJson(MsgType.BP_ACTION_REQ, req);
        }

        public static void RequestBpSwapAccept(int fromSlot)
        {
            if (!Socket.IsConnected || !IsOnlineRoom) return;
            JsonData req = new JsonData();
            req["action"] = "swap_accept";
            req["from_slot"] = fromSlot;
            Socket.SendJson(MsgType.BP_ACTION_REQ, req);
        }

        public static void ClearPendingEndMatch()
        {
            _hasPendingEndMatch = false;
            _pendingEndMatchId = "";
            _pendingEndMatchRoomCode = "";
            _pendingEndMatchWinningTeam = 0;
            _pendingEndMatchReason = "";
            _pendingEndMatchDeadline = 0f;
        }

        private static bool _waitingForPlayers;

        private static void ShowBattleLoadWait()
        {
            StatusMessage = "已加载完成，等待其他玩家进入战场...";
            try
            {
                // NetDelayInfo.Update calls QuitReconnect after ~20s. A slow peer is not a disconnect.
                FieldInfo timer = typeof(NetDelayInfo).GetField("pvpTime",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (timer != null)
                {
                    SetBattleReconnectSpinner(true, StatusMessage);
                    if (_showingReconnectNetDelay)
                    {
                        timer.SetValue(null, 0L);
                        _waitingForPlayers = true;
                        return;
                    }
                }
            }
            catch
            {
                SetBattleReconnectSpinner(false, null);
            }
            WemobaLanNativeRoomUI.ShowToast(StatusMessage, 5f);
        }

        private static void SetBattleReconnectSpinner(bool show, string text)
        {
            try
            {
                if (_waitingForPlayers)
                {
                    _waitingForPlayers = false;
                    // A real reconnect needs a fresh native timeout.
                    if (show) NetDelayInfo.HidePanel(true);
                }
                if (show)
                {
                    _showingReconnectNetDelay = true;
                    NetDelayInfo.ShowPanel(true, string.IsNullOrEmpty(text) ? "网络已断开，正在重连..." : text);
                }
                else if (_showingReconnectNetDelay)
                {
                    _showingReconnectNetDelay = false;
                    NetDelayInfo.HidePanel(true);
                }
            }
            catch
            {
                _showingReconnectNetDelay = false;
            }
        }

        public static void SendFrameStateHash(
            uint frameNo,
            ulong totalHash,
            ulong posHash,
            ulong hpHash,
            ulong goldHash,
            ulong rngHash)
        {
            if (!Socket.IsConnected || !IsOnlineGame || MatchEndReported) return;
            byte[] wire = LanProtocol.EncodeFrameStateHashWireFrame(frameNo, totalHash, posHash, hpHash, goldHash, rngHash);
            Socket.SendRawFrame(wire);
        }

        private static void ResetReplayTracking()
        {
            ReconnectViewFrame = 0u;
            _pendingReplayRequests.Clear();
            _lastReplayReqTime = 0f;
            _lastReplayReqFromFrame = 0u;
            _replayNoProgressCount = 0;
            _replayAbortedClipped = false;
            _pendingPrefetchFromFrame = 0u;
            _pendingPrefetchSetTime = 0f;
        }

        private static void SendEndMatch(string matchId, int winningTeam, string reason)
        {
            if (!Socket.IsConnected) return;
            JsonData req = new JsonData();
            req["match_id"] = matchId ?? "";
            req["winning_team"] = winningTeam;
            req["reason"] = string.IsNullOrEmpty(reason) ? "MATCH_SETTLED" : reason;
            WemobaSocial.AttachResult(req, matchId);
            Socket.SendJson(MsgType.END_MATCH_REQ, req);
        }

        private static bool _settledRoom, _returnAfterResult;
        internal static bool ResultLeavePending { get; private set; }
        private static string _resultMatchId = "";
        private static MatchInitData _nextMatch;
        private static bool _nextBattleStarted;
        private static uint _nextBattleFrame;

        private static void ClearNextMatch()
        {
            _nextMatch = null;
            _nextBattleStarted = false;
            _nextBattleFrame = 0u;
        }

        private static void ClearResultContext()
        {
            _settledRoom = _returnAfterResult = ResultLeavePending = false;
            _resultMatchId = "";
            ClearNextMatch();
        }

        internal static bool HasResultRoom
        {
            get { return _settledRoom && IsOnlineRoom && Socket.IsConnected && !IsReplayMode &&
                CurrentRoom != null && CurrentRoom.RoomCode == RoomCode && !string.IsNullOrEmpty(RoomCode); }
        }

        private static void DropResultRoom()
        {
            _ignoringRoomCode = RoomCode;
            ClearResultContext();
            IsOnlineRoom = false;
            CurrentRoom = null;
            WemobaBalanceTables.SyncMode();
            RoomCode = "";
            RecordLastValidRoomCode("");
            WemobaVoiceClient.ClearSession(true);
        }

        internal static void ChooseResultExit(bool returnToRoom)
        {
            if (ResultLeavePending) return;
            if (returnToRoom && HasResultRoom)
            {
                _returnAfterResult = true;
                return;
            }
            if (!IsOnlineRoom || (!MatchEndReported && !_settledRoom)) return;
            if (_hasPendingEndMatch) return;
            if (!Socket.IsConnected) { EndRoomSession("DISCONNECTED"); return; }
            // The host can lock selection between the last snapshot and this click.
            // Keep the room and its updates alive until the server decides.
            if (CurrentMatchInit != null) _resultMatchId = CurrentMatchInit.MatchId;
            ResultLeavePending = true;
            _returnAfterResult = false;
            SendLeavePacket();
        }

        private static void SendLeavePacket()
        {
            JsonData req = new JsonData();
            req.SetJsonType(JsonType.Object);
            Socket.SendJson(MsgType.LEAVE_ROOM_REQ, req);
        }

        internal static void RestoreResultRoom()
        {
            if (ResultLeavePending || !HasResultRoom || (!_returnAfterResult && _nextMatch == null) ||
                LanHooks.IsPostBattleExitArmed() || Application.isLoadingLevel ||
                !string.Equals(Application.loadedLevelName, "mainmenu", StringComparison.OrdinalIgnoreCase) ||
                WemobaLanLockstepDriver.HasActiveDriver || CoreEntry.gameContext == null ||
                CoreEntry.transActionMgr == null || !WemobaLanNativeRoomUI.RoomUiReady()) return;
            if (IsOnlineGame) ResetBattleState(false);
            if (CurrentRoom.MapId > 0) SelectedMapId = CurrentRoom.MapId;
            SyncMySlotFromSnapshot(CurrentRoom);
            if (_nextMatch != null)
            {
                MatchInitData init = _nextMatch;
                bool started = _nextBattleStarted;
                uint frame = _nextBattleFrame;
                HandleMatchInit(init);
                if (CurrentMatchInit != init)
                {
                    ClearResultContext();
                    RequestLeaveRoom();
                    WemobaLanNativeRoomUI.ShowToast("地图资源不可用，已退出房间");
                    return;
                }
                ClearResultContext();
                if (started)
                {
                    IsBattleStarted = true;
                    HighestReceivedFrame = frame;
                    ReconnectViewFrame = frame > 0u ? frame : 1u;
                    _reconnectAckBarrierFrame = frame;
                    _pendingReplayAfterSceneReady = true;
                }
                return;
            }
            _returnAfterResult = _settledRoom = false;
            WemobaVoiceClient.UpdatePhase(false, MySlot);
            WemobaLanNativeRoomUI.OnEnteredRoom(CurrentRoom);
        }

        internal static void EnterOfflineMode()
        {
            if (WemobaLanNativeRoomUI.BlockRoomSwitch()) return;
            WemobaLanNativeRoomUI.CancelPostExitVerification();
            // A mode switch must disarm the selection guard before RequestLeaveRoom.
            bool wasPicking = PickingHeroViaNativeUI;
            PickingHeroViaNativeUI = false;
            ClearActiveRoom();
            _offlineMode = true;
            PendingAutoRejoinRoomCode = "";
            _pendingAutoRejoinReadyAt = 0f;
            if (_hasPendingEndMatch)
            {
                // ResetOnlineState preserves the outstanding settlement and its reconnect deadline.
                ResetOnlineState("MATCH SETTLED (PENDING SYNC)");
                return;
            }
            if (wasPicking || IsOnlineRoom || IsOnlineGame || MatchEndReported || LastMatchWinningTeam != 0 ||
                _awaitingRoomJoinResp || !string.IsNullOrEmpty(_pendingActionAfterConnect) ||
                Socket.IsConnecting || (Socket.IsConnected && _pendingIdleDisconnectAt <= 0f))
                RequestLeaveRoom();
        }

        public static void RequestLeaveRoom()
        {
            if (ResultLeavePending) return;
            if (_settledRoom) { ChooseResultExit(false); return; }
            if (WemobaLanNativeRoomUI.HandleHeroSelectBackOut()) return;
            _pendingActionAfterConnect = "";
            ClearPendingEndMatch();
            RecordLastValidRoomCode("");
            bool sentLeave = false;
            if (Socket.IsConnected && IsOnlineRoom)
            {
                SendLeavePacket();
                sentLeave = true;
            }
            ResetOnlineState("LEFT ROOM");
            if (sentLeave)
            {
                // Flush LEAVE_ROOM_REQ onto the wire before closing TCP (eliminates post-leave zombie connections)
                ScheduleIdleDisconnect(0.25f);
            }
            else if (Socket.IsConnected || Socket.IsConnecting)
            {
                Socket.Disconnect();
            }
        }

        public static void RequestSwitchTeam(int targetTeam)
        {
            RequestSwitchSlot(targetTeam, -1);
        }

        public static void RequestSwitchSlot(int targetTeam, int targetSlot)
        {
            if (!Socket.IsConnected || !IsOnlineRoom) return;
            JsonData req = new JsonData();
            req["target_team"] = targetTeam;
            if (targetSlot >= 0)
            {
                req["target_slot"] = targetSlot;
            }
            Socket.SendJson(MsgType.SWITCH_TEAM_REQ, req);
        }

        public static void RequestKickPlayer(int targetSlot, string targetPlayerId)
        {
            if (!Socket.IsConnected || !IsOnlineRoom || IsOnlineGame || !IsHost()) return;
            if (targetSlot < 0 && string.IsNullOrEmpty(targetPlayerId)) return;
            if (!string.IsNullOrEmpty(targetPlayerId) && targetPlayerId == PlayerId) return;
            JsonData req = new JsonData();
            req.SetJsonType(JsonType.Object);
            if (targetSlot >= 0)
            {
                req["target_slot"] = targetSlot;
            }
            if (!string.IsNullOrEmpty(targetPlayerId))
            {
                req["target_player_id"] = targetPlayerId;
            }
            Socket.SendJson(MsgType.KICK_PLAYER_REQ, req);
        }

        public static void RequestAramAction(int benchHero)
        {
            if (!Socket.IsConnected || !IsOnlineRoom || !PickingHeroViaNativeUI ||
                CurrentRoom == null || !CurrentRoom.Aram.Active || CurrentRoom.State != "LOBBY") return;
            JsonData req = new JsonData();
            req["action"] = benchHero == 0 ? "reroll" : "pick_bench";
            if (benchHero > 0) req["hero_id"] = benchHero;
            HostWaitingAutoStart = false;
            Socket.SendJson(MsgType.ARAM_ACTION_REQ, req);
        }

        public static void RequestSelectHero(int heroId, int skinId, bool ready, int phaseSignal = -1)
        {
            if (heroId > 0)
            {
                skinId = NormalizeHeroSkinId(heroId, skinId);
                SelectedHeroId = heroId;
                SelectedSkinId = skinId;
                if (!PickingHeroViaNativeUI && RoomHeroSelectSignal == 0) SyncLocalSummonerSkillFromTalentMgr(heroId);
            }
            if (phaseSignal >= 0)
            {
                RoomHeroSelectSignal = phaseSignal;
            }
            SavePrefs();

            if (!Socket.IsConnected || !IsOnlineRoom) return;
            JsonData req = new JsonData();
            req["hero_id"] = heroId;
            req["skin_id"] = skinId;
            req["summoner_skill_id"] = SelectedSummonerSkillId;
            req["summoner_skill_2"] = RoomHeroSelectSignal;
            req["stone_ids"] = BuildJsonIntArray(GetLocalClampedStoneIds());
            req["nickname"] = Nickname;
            req["ready"] = ready;
            if (CurrentRoom != null && CurrentRoom.MapId == 1914 && !IsOfficialRankedMatch())
            {
                req["clone_phase"] = CurrentRoom.ClonePhase == 2 ? 2 : 1;
                if (IsHost()) req["fill_ai"] = FillAiBots;
            }
            Socket.SendJson(MsgType.SELECT_HERO_REQ, req);
        }

        // ---------------- M2: Online Custom Lv5 Stone Page Sync ----------------

        public static int[][] OnlineSlotStoneIds;
        public static bool[] OnlineSlotIsAi;

        public static int ClampSinglePlayerStoneIdToLv5(int rawId)
        {
            if (rawId < 2011 || rawId > 2109) return 0;
            int rem = rawId % 10;
            if (rem == 0) return 0;
            if (rem > 5) return (rawId / 10) * 10 + 5;
            return rawId;
        }

        public static int[] GetLocalClampedStoneIds()
        {
            int[] outIds = new int[6];
            try
            {
                LoadingArtwork.EnsureGemPages();
                WemobaShopAndGems.ClampPlayerGemPagesToMaxLv5();
                byte curPage = PVPStoneCache.GetCurUseScheme();
                StoneScheme scheme = PVPStoneCache.GetStoneScheme(curPage);
                if (scheme != null && scheme.StoneSlotList != null)
                {
                    int n = Math.Min(6, scheme.StoneSlotList.Length);
                    for (int i = 0; i < n; i++)
                    {
                        outIds[i] = ClampSinglePlayerStoneIdToLv5(scheme.StoneSlotList[i]);
                    }
                }
            }
            catch
            {
            }
            return outIds;
        }

        private static JsonData BuildJsonIntArray(int[] arr)
        {
            JsonData ja = new JsonData();
            ja.SetJsonType(JsonType.Array);
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    ja.Add(arr[i]);
                }
            }
            return ja;
        }

        public static void NotifyLocalStoneSchemeChanged()
        {
            if (!IsOnlineRoom || !Socket.IsConnected || IsBattleStarted)
            {
                return;
            }
            WemobaLanNativeRoomUI.SendStoneSelection();
        }

        private static int[] CloneAndClampStoneIds(int[] src)
        {
            int[] dst = new int[6];
            if (src == null) return dst;
            int n = Math.Min(6, src.Length);
            for (int i = 0; i < n; i++)
            {
                dst[i] = ClampSinglePlayerStoneIdToLv5(src[i]);
            }
            return dst;
        }

        public static bool IsOnlineSlotAi(int slot)
        {
            if (OnlineSlotIsAi == null || slot < 0 || slot >= OnlineSlotIsAi.Length)
            {
                return false;
            }
            return OnlineSlotIsAi[slot];
        }

        public static int[] GetOnlineSlotStoneIds(int slot)
        {
            if (OnlineSlotStoneIds == null || slot < 0 || slot >= OnlineSlotStoneIds.Length)
            {
                return null;
            }
            return OnlineSlotStoneIds[slot];
        }

        public static bool TryResolveOnlineActorSlot(ActorInfo info, out int slotIndex)
        {
            slotIndex = -1;
            if (!IsOnlineGame || info == null || info.battleActor == null || info.battleActor.Team == null)
            {
                return false;
            }
            BattleTeam team = info.battleActor.Team;
            int idx = team.QueryHeroIndex(info.battleActor.ActorId);
            if (idx < 0)
            {
                return false;
            }
            int[] arr = (team.m_TeamType == BattleTeamType.TeamType_Blue) ? OnlineBlueSlots : OnlineRedSlots;
            if (arr == null || idx >= arr.Length)
            {
                return false;
            }
            slotIndex = arr[idx];
            return slotIndex >= 0;
        }

        public static ulong GetOnlineSlotRoleId(int slotIndex)
        {
            if (slotIndex < 0) slotIndex = 0;
            return 910001UL + (ulong)slotIndex;
        }

        public static int ResolveLocalBattleHeroId()
        {
            try
            {
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (owner != null && !owner.IsInvalid && owner.roleID > 0)
                {
                    return owner.roleID;
                }
                if (CurrentMatchInit != null)
                {
                    int ts = (CurrentMatchInit.Mode == "1v1") ? 1 : ((CurrentMatchInit.Mode == "3v3") ? 3 : 5);
                    MatchRosterSlot rs = FindRosterSlot(CurrentMatchInit, MySlot, ts);
                    if (rs != null && rs.ResolvedHeroId > 0)
                    {
                        return rs.ResolvedHeroId;
                    }
                }
            }
            catch
            {
            }
            return SelectedHeroId;
        }

        internal static string LimitChatText(string cleaned)
        {
            if (cleaned.Length > 120)
            {
                cleaned = cleaned.Substring(0, 120);
                if (cleaned.Length > 0 && cleaned[cleaned.Length - 1] >= '\uD800' && cleaned[cleaned.Length - 1] <= '\uDBFF')
                {
                    cleaned = cleaned.Substring(0, cleaned.Length - 1);
                }
                cleaned = cleaned.TrimEnd();
            }
            while (cleaned.Length > 0 && Encoding.UTF8.GetByteCount(cleaned) > 360)
            {
                cleaned = cleaned.Substring(0, cleaned.Length - 1);
                if (cleaned.Length > 0 && cleaned[cleaned.Length - 1] >= '\uD800' && cleaned[cleaned.Length - 1] <= '\uDBFF')
                {
                    cleaned = cleaned.Substring(0, cleaned.Length - 1);
                }
                cleaned = cleaned.TrimEnd();
            }
            return cleaned;
        }

        public static void RequestSendRoomChat(string text)
        {
            RequestSendRoomChat(text, "room", 0, 0);
        }

        public static void RequestSendRoomChat(string text, string scope, int quickId, int heroId)
        {
            if (!Socket.IsConnected || (!IsOnlineRoom && !IsOnlineGame) || string.IsNullOrEmpty(text)) return;
            StringBuilder sb = new StringBuilder(text.Length);
            bool lastWasSpace = true;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch < ' ' || ch == '\u007f')
                {
                    if (!lastWasSpace)
                    {
                        sb.Append(' ');
                        lastWasSpace = true;
                    }
                }
                else
                {
                    sb.Append(ch);
                    lastWasSpace = (ch == ' ');
                }
            }
            string cleaned = sb.ToString().Trim();
            if (cleaned.Length == 0) return;
            cleaned = LimitChatText(cleaned);
            if (cleaned.Length == 0) return;

            string normScope = (scope == "battle_team" || scope == "battle_all" || scope == "room")
                ? scope
                : "room";

            JsonData req = new JsonData();
            req["text"] = cleaned;
            req["scope"] = normScope;
            if (quickId > 0)
            {
                req["quick_id"] = quickId;
            }
            if (heroId > 0)
            {
                req["hero_id"] = heroId;
            }
            Socket.SendJson(MsgType.ROOM_CHAT_REQ, req);
        }

        public static void RequestStartMatch()
        {
            if (!Socket.IsConnected || !IsOnlineRoom || CurrentRoom == null) return;
            int targetMap = WemobaLanDetRandom.ResolveCanonicalMapId(CurrentRoom.Mode, CurrentRoom.MapId > 0 ? CurrentRoom.MapId : GetPreferredMapIdForMode(CurrentRoom.Mode));
            if (WemobaLanNativeRoomUI.IsStandardSelection(CurrentRoom))
            {
                RoomPlayerView me = WemobaLanNativeRoomUI.FindLocalPlayerInSnapshot(CurrentRoom);
                PVPHeroSelectCtrl ctrl = WemobaLanNativeRoomUI.ActiveHeroSelectPanel;
                if (!WemobaLanNativeRoomUI.StageReady(CurrentRoom, me) || ctrl == null || ctrl.heroModel == null ||
                    ctrl.heroModel.heroId != me.HeroId || !WemobaGraphicsQuality.EnsureOnlineHdMapReady(targetMap)) return;
            }
            JsonData req = new JsonData();
            req["fill_ai"] = FillAiBots;
            req["map_id"] = targetMap;
            Socket.SendJson(MsgType.START_MATCH_REQ, req);
            StatusMessage = "STARTING MATCH (BOTS: " + (FillAiBots ? "ON" : "OFF") + ")...";
            WemobaLanNativeRoomUI.ShowToast("全员就绪，正在同步开局加载战场...", 1.5f);
        }

        private static bool _pendingReplayAfterSceneReady = false;

        public static void SendBattleLoaded()
        {
            if (!IsOnlineGame || MatchEndReported || CurrentMatchInit == null) return;
            if (!Socket.IsConnected) return;
            if (_pendingReplayAfterSceneReady && IsBattleStarted)
            {
                _pendingReplayAfterSceneReady = false;
                if (HighestReceivedFrame > LastExecutedFrame)
                {
                    uint fromF = (_contiguousBufferedFrame >= LastExecutedFrame ? _contiguousBufferedFrame : LastExecutedFrame) + 1u;
                    SendReplayReq(fromF, LastExecutedFrame + (uint)MAX_FRAME_BUFFER_AHEAD);
                }
            }
            if (BattleLoadedSent) return;
            BattleLoadedSent = true;
            JsonData req = new JsonData();
            req["match_id"] = CurrentMatchInit.MatchId;
            req["progress"] = 100;
            Socket.SendJson(MsgType.BATTLE_LOADED, req);
            // Both driver Start and a LOADING reconnect report through this path.
            if (!IsBattleStarted) ShowBattleLoadWait();
        }

        public static void SendReplayReq(uint fromFrame, uint toFrame)
        {
            if (_replayAbortedClipped || !Socket.IsConnected || !IsOnlineGame || MatchEndReported) return;
            uint baseContig = (_contiguousBufferedFrame >= LastExecutedFrame) ? _contiguousBufferedFrame : LastExecutedFrame;
            uint reqFrom = fromFrame > baseContig ? fromFrame : baseContig + 1u;
            uint reqTo = (toFrame > 0u) ? toFrame : (LastExecutedFrame + (uint)MAX_FRAME_BUFFER_AHEAD);
            if (reqFrom > reqTo || reqFrom > HighestReceivedFrame) return;
            float now = Time.realtimeSinceStartup;
            float sentAt;
            // Backpressure can drop a request without a response. Allow a bounded retry.
            if (_pendingReplayRequests.TryGetValue(reqFrom, out sentAt) && now - sentAt < 2.5f) return;
            if (reqFrom <= _lastReplayReqFromFrame && now - _lastReplayReqTime < 0.8f) return;
            _pendingReplayRequests[reqFrom] = now;
            _lastReplayReqTime = now;
            _lastReplayReqFromFrame = reqFrom;
            byte[] wire = LanProtocol.EncodeReplayReqWireFrame(reqFrom, reqTo);
            Socket.SendRawFrame(wire);
        }

        public static void ClearCachedResultDataLists()
        {
            try
            {
                if (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null && CoreEntry.uiMgr.DataRoot.ResultData != null)
                {
                    ResultData rd = CoreEntry.uiMgr.DataRoot.ResultData;
                    if (rd.RedTeamStatisticSortedList != null) rd.RedTeamStatisticSortedList.Clear();
                    if (rd.BlueTeamStatisticSortedList != null) rd.BlueTeamStatisticSortedList.Clear();
                    if (rd.teamLineIndices != null) rd.teamLineIndices.Clear();
                }
            }
            catch
            {
            }
        }

        private static bool IsTeamBaseDestroyed(BattleTeam team)
        {
            if (team == null) return false;
            try
            {
                if (team.mTypeMembers != null && team.mTypeMembers.Length > 6)
                {
                    List<BattleActor> bases = team.mTypeMembers[6];
                    if (bases != null && bases.Count > 0)
                    {
                        for (int i = 0; i < bases.Count; i++)
                        {
                            BattleActor b = bases[i];
                            if (b == null || b.ActorType != 6) continue;
                            if (b.IsInvalid) return true;
                            if (b.actorInfo != null)
                            {
                                if (b.actorInfo.IsDead()) return true;
                                if (b.actorInfo.attrib != null && b.actorInfo.attrib.GetAttrValue((AttrType)1) <= 0)
                                {
                                    return true;
                                }
                            }
                        }
                        return false;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static void ResolveAuthoritativeBattleOutcome(
            int fallbackWinningTeam,
            string fallbackReason,
            out int resolvedWinningTeam,
            out string resolvedReason)
        {
            resolvedWinningTeam = (fallbackWinningTeam == 1 || fallbackWinningTeam == 2) ? fallbackWinningTeam : 0;
            resolvedReason = string.IsNullOrEmpty(fallbackReason) ? "MATCH_SETTLED" : fallbackReason;

            try
            {
                Battle battle = (BattleDriver.Instance != null) ? BattleDriver.Instance.CurrentBattle : null;
                if (battle == null)
                {
                    battle = BattleUitls.CurrentBattle;
                }

                BattleResult res = (battle != null) ? battle.GetBattleResult() : null;
                if (res == null && CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
                {
                    res = CoreEntry.gameContext.battleInfo.BattleResult;
                }

                // Moba.BattleResultType is an absolute team outcome (NOT relative to local MyTeam):
                //   BattleResultType.RedWin  = 1 -> Red team won  (protocol winning_team = 2)
                //   BattleResultType.BlueWin = 2 -> Blue team won (protocol winning_team = 1)
                bool resolvedFromResult = false;
                if (res != null)
                {
                    BattleResultType rt = res.ResultType;
                    if (rt == BattleResultType.BlueWin)
                    {
                        resolvedWinningTeam = 1;
                        resolvedFromResult = true;
                    }
                    else if (rt == BattleResultType.RedWin)
                    {
                        resolvedWinningTeam = 2;
                        resolvedFromResult = true;
                    }

                    BattleWinType wt = res.BattleWinType;
                    if (wt == BattleWinType.SURRENDER)
                    {
                        resolvedReason = "SURRENDER";
                    }
                    else if (wt == BattleWinType.KILL_BASE)
                    {
                        resolvedReason = "BASE_DESTROYED";
                    }
                    else if (wt == BattleWinType.KILL_HEROCNT || wt == BattleWinType.FIRST_BLOOD)
                    {
                        resolvedReason = "KILL_HEROCNT";
                    }
                    else if (wt == BattleWinType.TIME_OVER ||
                             wt == BattleWinType.TIMEOUT_BUILDING ||
                             wt == BattleWinType.TIMEOUT_MONEY ||
                             wt == BattleWinType.TIMEOUT_KILL_HEROCNT ||
                             wt == BattleWinType.TIMEOUT_NONE)
                    {
                        resolvedReason = "TIME_OVER";
                    }
                }

                if (!resolvedFromResult && battle != null)
                {
                    bool blueDestroyed = IsTeamBaseDestroyed(battle.BlueTeam);
                    bool redDestroyed = IsTeamBaseDestroyed(battle.RedTeam);
                    if (blueDestroyed && !redDestroyed)
                    {
                        resolvedWinningTeam = 2;
                        if (resolvedReason != "SURRENDER")
                        {
                            resolvedReason = "BASE_DESTROYED";
                        }
                    }
                    else if (redDestroyed && !blueDestroyed)
                    {
                        resolvedWinningTeam = 1;
                        if (resolvedReason != "SURRENDER")
                        {
                            resolvedReason = "BASE_DESTROYED";
                        }
                    }
                }
            }
            catch
            {
            }
        }

        public static void ReportEndMatch(int winningTeam, string reason)
        {
            if (MatchEndReported || !IsOnlineGame || CurrentMatchInit == null) return;

            int resolvedWinTeam;
            string resolvedReason;
            ResolveAuthoritativeBattleOutcome(winningTeam, reason, out resolvedWinTeam, out resolvedReason);
            MatchEndReported = true;
            SetBattleReconnectSpinner(false, null);
            LastMatchWinningTeam = resolvedWinTeam;
            LastMatchEndReason = resolvedReason;

            if (resolvedReason == "SURRENDER")
            {
                // PvcMobaPhase_Complete opens ResultFrame directly on SURRENDER without BattleResultEfx::ShowBattleResultFrame.
                ClearCachedResultDataLists();
            }

            if (Socket.IsConnected)
            {
                ClearPendingEndMatch();
                _nextAutoReconnectTime = 0f;
                SendEndMatch(CurrentMatchInit.MatchId, resolvedWinTeam, resolvedReason);
                IsBattleStarted = false;
                StatusMessage = "MATCH SETTLED";
            }
            else
            {
                // Connection dropped right when local surrender/settlement fired:
                // cache pending END_MATCH_REQ (with roomCode & 15s deadline) so it survives OnDeInit -> Lobby.
                _hasPendingEndMatch = true;
                _pendingEndMatchId = CurrentMatchInit.MatchId ?? "";
                _pendingEndMatchRoomCode = RoomCode ?? "";
                _pendingEndMatchWinningTeam = resolvedWinTeam;
                _pendingEndMatchReason = resolvedReason;
                _pendingEndMatchDeadline = Time.realtimeSinceStartup + 15.0f;
                if (!Socket.IsConnecting && !string.IsNullOrEmpty(_pendingEndMatchRoomCode))
                {
                    _nextAutoReconnectTime = Time.realtimeSinceStartup + 0.5f;
                }
                IsBattleStarted = false;
                StatusMessage = "MATCH SETTLED (PENDING SYNC)";
            }
        }

        public static void RequestAbortOnlineBattleToLobby(string statusReason)
        {
            if (!IsOnlineGame) return;
            WemobaSuperCreepSystem.CancelClassicPool();
            WemobaVoiceClient.ClearSession(true);
            SetBattleReconnectSpinner(false, null);
            _pendingReplayAfterSceneReady = false;
            Socket.Disconnect();
            StatusMessage = statusReason ?? "";
            MatchEndReported = true;
            LastMatchWinningTeam = 0;
            IsOnlineRoom = false;
            IsBattleStarted = false;
            ForceImmediateLobbyAbort = true;
        }

        public static void ResetOnlineState(string msg)
        {
            ClearActiveRoom();
            WemobaVoiceClient.ClearSession(true);
            bool keepPendingEnd = _hasPendingEndMatch &&
                                  !string.IsNullOrEmpty(_pendingEndMatchRoomCode) &&
                                  Time.realtimeSinceStartup < _pendingEndMatchDeadline;
            if (!keepPendingEnd)
            {
                ClearPendingEndMatch();
                _pendingActionAfterConnect = "";
                _pendingJoinCode = "";
                _awaitingRoomJoinResp = false;
                if (Socket.IsConnecting)
                {
                    Socket.Disconnect();
                }
                else if (Socket.IsConnected)
                {
                    ScheduleIdleDisconnect(0.25f);
                }
            }
            ClearResultContext();
            IsOnlineRoom = false;
            RoomCode = "";
            CurrentRoom = null;
            ResetBattleState(keepPendingEnd);
            ClearTeamChat();
            WemobaLanNativeRoomUI.OnLeftRoom();
            if (!string.IsNullOrEmpty(msg)) StatusMessage = msg;
        }

        internal static void ResetBattleState(bool keepPendingEnd)
        {
            WemobaLanBpDraft.ResetSessionState();
            LanHooks.ClearHoldNormalAttackState();
            Socket.SetFastBattleWatchdog(false);
            SetBattleReconnectSpinner(false, null);
            ResetReplayTracking();
            _desyncDiagSentThisMatch = false;
            ActiveReplayCtrl = null;
            IsOnlineGame = false;
            IsBattleStarted = false;
            IsExecutingFrameCmd = false;
            ForceImmediateLobbyAbort = false;
            PickingHeroViaNativeUI = false;
            RoomHeroSelectSignal = 0;
            HostWaitingAutoStart = false;
            CurrentMatchInit = null;
            WemobaBalanceTables.SyncMode();
            OnlineSlotNames = null;
            OnlineSlotHeroes = null;
            OnlineSlotSkins = null;
            OnlineSlotStoneIds = null;
            OnlineSlotIsAi = null;
            ReconnectViewFrame = 0u;
            OnlineBlueSlots = new int[0];
            OnlineRedSlots = new int[0];
            LastExecutedFrame = 0;
            HighestReceivedFrame = 0;
            _maxBufferedFrame = 0u;
            _contiguousBufferedFrame = 0u;
            BattleLoadedSent = false;
            MatchEndReported = false;
            LastMatchWinningTeam = 0;
            LastMatchEndReason = "";
            _autoReconnectAttempts = 0;
            _autoReconnectStartTime = 0f;
            _autoReconnectAbandoned = false;
            _autoReconnectLowFreqMode = false;
            _nextAutoReconnectTime = keepPendingEnd ? (Time.realtimeSinceStartup + 0.5f) : 0f;
            _frameBuffer.Clear();
            _pendingExtCmds.Clear();
            _unackedCriticalExtCmds.Clear();
            _reconnectAckBarrierFrame = 0u;
            _actorIdToSlot.Clear();
            OnlineChatMaskedRoleIds.Clear();
            BattleServerLogicCtrl.matchType = (MATCH_TYPE)0;
            BattleServerLogicCtrl.iMapID = 0;
            WemobaOfflineCustomRoom.CacheMatchType(0);
            try
            {
                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.OwnerPlayerObjID = 0;
                    CoreEntry.gameContext.battleTeamType = BattleTeamType.TeamType_Blue;
                }
            }
            catch
            {
            }
        }

        private static void ClearTeamChat()
        {
            try
            {
                FChatMgr mgr = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.chatMgr : null;
                if (mgr != null && mgr.dicChatRecord != null)
                {
                    FChatRecord teamRec;
                    if (mgr.dicChatRecord.TryGetValue(EChatChn.Team, out teamRec) && teamRec != null && teamRec.chats != null)
                    {
                        teamRec.chats.Clear();
                        teamRec.overCnt = 0;
                        teamRec.unreadCnt = 0;
                        teamRec.countWhenBind = 0;
                    }
                    if (!mgr.isOpenChatPanel && mgr.curShowChn == EChatChn.Team)
                    {
                        mgr.curShowChn = EChatChn.All;
                    }
                }
            }
            catch
            {
            }
        }

        // ---------------- Polling & Packet Dispatch (Main Unity Thread) ----------------

        public static void TriggerForegroundReconnect()
        {
            if (_reconnectBlockedByVersionMismatch || Socket.IsConnected)
            {
                return;
            }
            string activeRecRoom = !string.IsNullOrEmpty(RoomCode) ? RoomCode : _pendingEndMatchRoomCode;
            bool inActiveBattle = IsOnlineGame && !MatchEndReported;
            bool inActiveLobby = IsOnlineRoom && !IsOnlineGame;
            if ((!inActiveBattle && !inActiveLobby) || string.IsNullOrEmpty(activeRecRoom))
            {
                return;
            }
            float now = Time.realtimeSinceStartup;
            _autoReconnectAbandoned = false;
            _autoReconnectLowFreqMode = false;
            _autoReconnectAttempts = 0;
            if (!inActiveLobby || _autoReconnectStartTime <= 0f)
            {
                _autoReconnectStartTime = now;
            }
            _nextAutoReconnectTime = now + 0.1f;
            if (inActiveBattle)
            {
                SetBattleReconnectSpinner(true, IsBattleStarted ? "网络已断开，正在重连..." : "加载期连接中断，正在重连...");
            }
            else
            {
                WemobaLanNativeRoomUI.ShowToast("网络恢复中，正在重连房间...", 1.5f);
            }
        }

        private static void ClearActiveRoom()
        {
            _pendingActiveRoom = null;
            _pendingLobbyDeadline = 0f;
            _activePlayerId = null;
            _activeRoomDeadline = 0;
            _activeRoomLobby = false;
        }

        internal static void QueueActiveRoom(JsonData data)
        {
            if (IsOnlineRoom || IsOnlineGame || _activeRoomDeadline != 0) return;
            ClearActiveRoom();
            string code, state, id;
            if (!LanProtocol.TryReadActiveRoom(data, out code, out state, out id)) return;
            if (!string.IsNullOrEmpty(_unrecoverableMatchId) &&
                LanProtocol.GetString(data, "active_match_id", "") == _unrecoverableMatchId) return;
            _pendingActiveRoom = code;
            _activeRoomLobby = state == "LOBBY";
            if (id.Length > 0) _activePlayerId = id;
            PendingAutoRejoinRoomCode = "";
        }

        private static readonly FieldInfo UiShowQueue = typeof(UIShowMgr).GetField(
            "queueInfo", BindingFlags.Instance | BindingFlags.NonPublic);

        internal static System.Collections.ICollection PendingUiTransitions
        {
            get { return (System.Collections.ICollection)UiShowQueue.GetValue(UIShowMgr.Instance); }
        }

        private static bool IsLobbyUiReadyForRoomTransition()
        {
            if (!string.Equals(Application.loadedLevelName, "mainmenu", StringComparison.OrdinalIgnoreCase) ||
                UICamera.ProhibitUI || WemobaBalanceOverlay.WaitingForLoginFetch || LanHooks.IsPostBattleExitArmed() ||
                IsOnlineRoom || IsOnlineGame || _hasPendingEndMatch || _awaitingRoomJoinResp ||
                !string.IsNullOrEmpty(_pendingActionAfterConnect) || !WemobaAccountAuth.IsLoggedIn ||
                RoleInfoCache.playerID == 0 || BattleUitls.CurrentBattle != null) return false;
            UIEntryLogic entry = UIEntryMgr.Instance != null ? UIEntryMgr.Instance.CurrentEntryLogic : null;
            if (entry == null || entry.IsHide) return false;
            // MenuGotoPVP returns completed accounts directly to the mode picker.
            if (!string.IsNullOrEmpty(PendingAutoRejoinRoomCode) &&
                (entry.EntryFun == UIEntryFun.PVP_BATTLE_ENTRY || entry.EntryFun == UIEntryFun.FUNMODE_ENTRY ||
                 entry.EntryFun == UIEntryFun.QUALIFYING_ENTRY))
                return WemobaLanNativeRoomUI.RoomUiReady();
            if (entry.EntryFun != UIEntryFun.START_ENTRY) return false;
            GameObject main = UIManager.Instance != null ? UIManager.Instance.GetInterface("MainUI") : null;
            if (main == null || !main.activeInHierarchy) return false;
            UITweenPosAnimation tween = main.GetComponent(typeof(UITweenPosAnimation)) as UITweenPosAnimation;
            if (tween != null && !tween.IsPlayFinish) return false;
            // UIEntryLogic.OnShow can unlock input before UIShowMgr.GotoNext drains the queue.
            return PendingUiTransitions.Count == 0;
        }

        private static void ResumeActiveRoom()
        {
            if (_pendingActiveRoom == null) return;
            bool inMenu = string.Equals(Application.loadedLevelName, "mainmenu", StringComparison.OrdinalIgnoreCase);
            // Saved login can finish long before the player presses Enter. Bound the wait from menu arrival.
            if (_pendingLobbyDeadline == 0f && inMenu) _pendingLobbyDeadline = Time.realtimeSinceStartup + 15f;
            if (_pendingLobbyDeadline != 0f && Time.realtimeSinceStartup >= _pendingLobbyDeadline)
            {
                string code = _pendingActiveRoom;
                ClearActiveRoom();
                WemobaLanNativeRoomUI.ShowToast("等待大厅就绪超时，请手动重连房间 " + code, 4f);
                return;
            }
            if (!IsLobbyUiReadyForRoomTransition()) return;

            // Consume before connecting. A failed request must not enqueue itself via IN_ACTIVE_MATCH.
            _pendingJoinCode = _pendingActiveRoom;
            _pendingActiveRoom = null;
            _pendingLobbyDeadline = 0f;
            _activeRoomDeadline = LanProtocol.NowUnixMs() + 15000L;
            _pendingActionAfterConnect = _activeRoomLobby ? "JOIN" : "RESUME";
            _offlineMode = false;
            _pendingIdleDisconnectAt = 0f;
            _reconnectBlockedByVersionMismatch = false;
            _ignoringRoomCode = "";
            _triedJoinFallbackReconnect = false;
            joinInvite = null;
            ClearOfflineGodxStateForOnline();
            RefreshNicknameFromRoleIfAvailable();
            WemobaLanNativeRoomUI.ShowToast("检测到未结束对局，正在自动重连房间 " + _pendingJoinCode + "...");
            if (!Socket.IsConnected && !Socket.IsConnecting) Socket.ConnectAsync(ServerHost, ServerPort);
        }

        private static void SendReconnectNow(string code, uint lastFrame)
        {
            JsonData rec = LanProtocol.ReconnectRequest(code, lastFrame, CLIENT_HOTFIX_VERSION);
            if (!AttachAccount(rec)) return;
            rec["client_build"] = LanBuildInfo.CLIENT_BUILD_VERSION;
            rec["data_hash"] = WemobaDataOverlay.CompatibilityHash;
            rec["capabilities"] = BuildCapabilitiesArray();
            AddGeometry(rec, 0);
            Socket.SendJson(MsgType.RECONNECT_REQ, rec);
            StatusMessage = "RECONNECTING (F:" + lastFrame + ")...";
        }

        public static void PollNetwork()
        {
            LoadPrefsIfNeeded();
            if (_activeRoomDeadline == 0 &&
                !_awaitingRoomJoinResp && string.IsNullOrEmpty(_pendingActionAfterConnect)) WemobaBalanceOverlay.Tick();
            ResumeActiveRoom();
            if (_activeRoomDeadline != 0 && (LanProtocol.NowUnixMs() >= _activeRoomDeadline ||
                (!Socket.IsConnecting && !Socket.IsConnected)))
            {
                ResetOnlineState("RECONNECT FAILED");
                Socket.Disconnect();
                WemobaLanNativeRoomUI.ShowToast("自动重连失败，请重新加入房间");
            }
            Socket.SetFastBattleWatchdog(IsOnlineGame && IsBattleStarted && !MatchEndReported);

            if (!IsOnlineGame && !IsOnlineRoom && !string.IsNullOrEmpty(PendingAutoRejoinRoomCode) &&
                Time.realtimeSinceStartup >= _pendingAutoRejoinReadyAt)
            {
                if (_pendingAutoRejoinDeadline == 0f) _pendingAutoRejoinDeadline = Time.realtimeSinceStartup + 15f;
                bool expired = Time.realtimeSinceStartup >= _pendingAutoRejoinDeadline;
                if (expired || IsLobbyUiReadyForRoomTransition())
                {
                    string rejoinCode = PendingAutoRejoinRoomCode;
                    PendingAutoRejoinRoomCode = "";
                    _pendingAutoRejoinReadyAt = 0f;
                    _pendingAutoRejoinDeadline = 0f;
                    if (expired)
                        WemobaLanNativeRoomUI.ShowToast("等待大厅就绪超时，请手动重连房间 " + rejoinCode, 4f);
                    else
                        RequestJoinRoom(rejoinCode);
                }
            }

            if (_hasPendingEndMatch && Time.realtimeSinceStartup >= _pendingEndMatchDeadline)
            {
                ClearPendingEndMatch();
                _nextAutoReconnectTime = 0f;
            }

            if (Socket.IsConnected)
            {
                if (_pendingIdleDisconnectAt > 0f && Time.realtimeSinceStartup >= _pendingIdleDisconnectAt)
                {
                    _pendingIdleDisconnectAt = 0f;
                    if (!IsOnlineRoom && !IsOnlineGame && !_hasPendingEndMatch &&
                        !_awaitingRoomJoinResp && string.IsNullOrEmpty(_pendingActionAfterConnect))
                    {
                        Socket.Disconnect();
                        return;
                    }
                }
                if (!string.IsNullOrEmpty(_pendingActionAfterConnect))
                {
                    string act = _pendingActionAfterConnect;
                    _pendingActionAfterConnect = "";
                    string targetRecRoom = !string.IsNullOrEmpty(RoomCode) ? RoomCode : _pendingEndMatchRoomCode;
                    if (act == "CREATE")
                    {
                        SendCreateRoomNow();
                    }
                    else if (act == "JOIN")
                    {
                        SendJoinRoomNow(_pendingJoinCode);
                    }
                    else if (act == "RESUME")
                    {
                        SendReconnectNow(_pendingJoinCode, 0);
                    }
                    else if (act == "RECONNECT" && !string.IsNullOrEmpty(targetRecRoom) && !string.IsNullOrEmpty(PlayerId))
                    {
                        SendReconnectNow(targetRecRoom, LastExecutedFrame);
                    }
                    else
                    {
                        StatusMessage = "CONNECTED";
                    }
                }
                else if (StatusMessage != null && StatusMessage.StartsWith("CONNECTING"))
                {
                    StatusMessage = "CONNECTED";
                }

                if (_showingReconnectNetDelay &&
                    (MatchEndReported || _replayAbortedClipped || !IsOnlineGame ||
                     (IsBattleStarted && HighestReceivedFrame <= LastExecutedFrame + 15u)))
                {
                    SetBattleReconnectSpinner(false, null);
                }

                Socket.TickHeartbeat();
            }
            else
            {
                string activeRecRoom = !string.IsNullOrEmpty(RoomCode) ? RoomCode : _pendingEndMatchRoomCode;
                bool shouldAutoReconnectInBattle =
                    !_autoReconnectAbandoned &&
                    ((IsOnlineGame && !MatchEndReported) || _hasPendingEndMatch) &&
                    !string.IsNullOrEmpty(activeRecRoom);
                bool shouldAutoReconnectInLobby =
                    !_autoReconnectAbandoned &&
                    IsOnlineRoom &&
                    !IsOnlineGame &&
                    !_hasPendingEndMatch &&
                    !string.IsNullOrEmpty(RoomCode);
                bool shouldAutoReconnect = shouldAutoReconnectInBattle || shouldAutoReconnectInLobby;

                if (Socket.ConsumeUnexpectedDisconnectFlag())
                {
                    WemobaVoiceClient.SuspendTransportOnly();
                    StatusMessage = "DISCONNECTED";
                    WemobaLanNativeRoomUI.CancelPostExitVerification();
                    if (_settledRoom || ResultLeavePending || (MatchEndReported && !_hasPendingEndMatch))
                    {
                        EndRoomSession("DISCONNECTED");
                        WemobaLanNativeRoomUI.ShowToast("与房间连接已断开");
                        return;
                    }
                    if (shouldAutoReconnectInBattle)
                    {
                        if (_autoReconnectStartTime <= 0f)
                        {
                            _autoReconnectStartTime = Time.realtimeSinceStartup;
                        }
                        if (_autoReconnectLowFreqMode)
                        {
                            _nextAutoReconnectTime = Time.realtimeSinceStartup + LOW_FREQ_RECONNECT_INTERVAL_SEC;
                        }
                        else
                        {
                            _nextAutoReconnectTime = Time.realtimeSinceStartup + 1.0f;
                            if (IsOnlineGame && !MatchEndReported)
                            {
                                SetBattleReconnectSpinner(true, IsBattleStarted ? "网络已断开，正在重连..." : "加载期连接中断，正在重连...");
                            }
                        }
                    }
                    else if (shouldAutoReconnectInLobby)
                    {
                        float nowDisc = Time.realtimeSinceStartup;
                        if (_autoReconnectStartTime <= 0f)
                        {
                            _autoReconnectStartTime = nowDisc;
                            WemobaLanNativeRoomUI.ShowToast("网络闪断，正在自动恢复房间连接...", 1.8f);
                        }
                        _nextAutoReconnectTime = nowDisc + 0.5f;
                    }
                    else if (IsOnlineRoom)
                    {
                        string deadRoom = RoomCode;
                        ResetOnlineState("DISCONNECTED");
                        WemobaLanNativeRoomUI.ExitRoomToOriginLobby();
                        WemobaLanNativeRoomUI.ShowToast("与服务器连接已断开（原房间 " + deadRoom + "），请重新进入", 2.8f);
                    }
                }

                if (shouldAutoReconnect && !Socket.IsConnecting && Time.realtimeSinceStartup >= _nextAutoReconnectTime && _nextAutoReconnectTime > 0f)
                {
                    float nowRec = Time.realtimeSinceStartup;
                    if (_autoReconnectStartTime <= 0f)
                    {
                        _autoReconnectStartTime = nowRec;
                    }
                    if (shouldAutoReconnectInLobby)
                    {
                        if ((nowRec - _autoReconnectStartTime) >= MAX_LOBBY_RECONNECT_DURATION_SEC)
                        {
                            string expiredRoom = RoomCode;
                            EndRoomSession("DISCONNECTED");
                            WemobaLanNativeRoomUI.ShowToast("与服务器连接中断超过45秒（原房间 " + expiredRoom + "），已退回大厅", 2.8f);
                        }
                        else
                        {
                            _autoReconnectAttempts++;
                            _nextAutoReconnectTime = nowRec + LOBBY_RECONNECT_INTERVAL_SEC;
                            _pendingActionAfterConnect = "RECONNECT";
                            StatusMessage = "RECONNECTING ROOM [" + RoomCode + "]...";
                            Socket.ConnectAsync(ServerHost, ServerPort);
                        }
                    }
                    else
                    {
                        bool highFreqBudgetExhausted =
                            _autoReconnectAttempts >= MAX_AUTO_RECONNECT_ATTEMPTS ||
                            (nowRec - _autoReconnectStartTime) >= MAX_AUTO_RECONNECT_DURATION_SEC;
                        if (highFreqBudgetExhausted)
                        {
                            if (IsOnlineGame && !MatchEndReported)
                            {
                                if (!_autoReconnectLowFreqMode)
                                {
                                    _autoReconnectLowFreqMode = true;
                                    SetBattleReconnectSpinner(false, null);
                                    StatusMessage = "RECONNECTING (LOW FREQ)...";
                                    WemobaLanNativeRoomUI.ShowToast("网络中断重连超时，您可退出当前对局（后台将持续尝试恢复）", 3.5f);
                                }
                                _nextAutoReconnectTime = nowRec + LOW_FREQ_RECONNECT_INTERVAL_SEC;
                                _pendingActionAfterConnect = "RECONNECT";
                                Socket.ConnectAsync(ServerHost, ServerPort);
                            }
                            else
                            {
                                _autoReconnectAbandoned = true;
                                _autoReconnectLowFreqMode = false;
                                _nextAutoReconnectTime = 0f;
                                _pendingActionAfterConnect = "";
                                SetBattleReconnectSpinner(false, null);
                                StatusMessage = "RECONNECT FAILED";
                            }
                        }
                        else
                        {
                            _autoReconnectAttempts++;
                            _nextAutoReconnectTime = nowRec + 2.0f;
                            _pendingActionAfterConnect = "RECONNECT";
                            if (IsOnlineGame && !MatchEndReported && !_showingReconnectNetDelay && !_autoReconnectLowFreqMode)
                            {
                                SetBattleReconnectSpinner(true, IsBattleStarted ? "网络已断开，正在重连..." : "加载期连接中断，正在重连...");
                            }
                            Socket.ConnectAsync(ServerHost, ServerPort);
                        }
                    }
                }

                if (!Socket.IsConnecting && !string.IsNullOrEmpty(_pendingActionAfterConnect) && !IsOnlineGame && !_hasPendingEndMatch && !shouldAutoReconnectInLobby)
                {
                    string err = Socket.GetLastError();
                    if (!string.IsNullOrEmpty(err))
                    {
                        _pendingActionAfterConnect = "";
                        StatusMessage = "CONNECT FAILED";
                        WemobaLanNativeRoomUI.ShowToast("连接联机服务器失败，请检查网络后重试", 2.5f);
                    }
                }
            }

            _drainScratch.Clear();
            int batchLimit = (Socket.InboxCount > 512) ? 1024 : 128;
            Socket.DrainPackets(_drainScratch, batchLimit);
            for (int i = 0; i < _drainScratch.Count; i++)
            {
                DispatchPacket(_drainScratch[i]);
            }
        }

        private static void AdvanceContiguousBufferedFrame()
        {
            if (_contiguousBufferedFrame < LastExecutedFrame)
            {
                _contiguousBufferedFrame = LastExecutedFrame;
            }
            while (_frameBuffer.ContainsKey(_contiguousBufferedFrame + 1u))
            {
                _contiguousBufferedFrame++;
            }
        }

        private static bool IsCriticalExtCmd(int cmdId)
        {
            return cmdId == ExtCmdId.BUY_ARM ||
                   cmdId == ExtCmdId.SELL_ARM ||
                   cmdId == ExtCmdId.BUY_ATTR_ARM ||
                   cmdId == ExtCmdId.UPGRADE_SKILL ||
                   cmdId == ExtCmdId.SET_AUTO_AI ||
                   cmdId == ExtCmdId.SURRENDER_VOTE;
        }

        private static bool IsTransientExtCmd(int cmdId)
        {
            return cmdId == ExtCmdId.MINIMAP_SIGNAL ||
                   cmdId == ExtCmdId.CAST_JIAXUE ||
                   cmdId == ExtCmdId.ADJUST_SKILL_DIR;
        }

        private static void AckAuthoritativeCriticalExtCmds(ServerFrameBroadcast fb)
        {
            if (fb == null || fb.Commands == null || _unackedCriticalExtCmds.Count == 0)
            {
                return;
            }
            for (int i = 0; i < fb.Commands.Length; i++)
            {
                SlotSyncCommand sc = fb.Commands[i];
                if (!sc.HasValidStruct || (int)sc.PlayerSlot != MySlot) continue;
                int cid = sc.Cmd.cmd_id;
                if (!IsCriticalExtCmd(cid)) continue;
                for (int k = 0; k < _unackedCriticalExtCmds.Count; k++)
                {
                    comm_sync_struct u = _unackedCriticalExtCmds[k];
                    if (u.cmd_id == cid && u.t1 == sc.Cmd.t1 && u.t2 == sc.Cmd.t2 && u.t3 == sc.Cmd.t3)
                    {
                        _unackedCriticalExtCmds.RemoveAt(k);
                        break;
                    }
                }
            }
        }

        private static bool BufferServerFrame(ServerFrameBroadcast fb)
        {
            if (fb == null || fb.FrameNo <= LastExecutedFrame)
            {
                return false;
            }
            if (fb.FrameNo > LastExecutedFrame + (uint)MAX_FRAME_BUFFER_AHEAD)
            {
                if (fb.FrameNo > HighestReceivedFrame)
                {
                    HighestReceivedFrame = fb.FrameNo;
                }
                return false;
            }
            // Live and replay batches overlap. A broadcast can acknowledge
            // only one occurrence of each command, even before consumption.
            if (_frameBuffer.ContainsKey(fb.FrameNo)) return false;
            _frameBuffer.Add(fb.FrameNo, fb);
            if (fb.FrameNo > _maxBufferedFrame)
            {
                _maxBufferedFrame = fb.FrameNo;
            }
            if (fb.FrameNo > HighestReceivedFrame)
            {
                HighestReceivedFrame = fb.FrameNo;
            }
            AckAuthoritativeCriticalExtCmds(fb);
            AdvanceContiguousBufferedFrame();
            if (_reconnectAckBarrierFrame > 0u) ReleaseConfirmedReplayBarrier();
            return true;
        }

        private static void ReleaseConfirmedReplayBarrier()
        {
            if (_contiguousBufferedFrame < _reconnectAckBarrierFrame) return;
            _reconnectAckBarrierFrame = 0u;
            if (_unackedCriticalExtCmds.Count == 0) return;
            // Retry outstanding inputs before those created during replay.
            int newer = _pendingExtCmds.Count;
            for (int i = 0; i < _unackedCriticalExtCmds.Count; ++i)
                _pendingExtCmds.Enqueue(_unackedCriticalExtCmds[i]);
            _unackedCriticalExtCmds.Clear();
            for (int i = 0; i < newer; ++i)
                _pendingExtCmds.Enqueue(_pendingExtCmds.Dequeue());
        }

        private static void EndRoomSession(string reason)
        {
            ClearPendingEndMatch();
            RecordLastValidRoomCode("");
            WemobaLanNativeRoomUI.CancelPostExitVerification();
            _ignoringRoomCode = RoomCode;
            _pendingActionAfterConnect = "";
            _awaitingRoomJoinResp = false;
            if (_settledRoom || ResultLeavePending || (IsOnlineGame && MatchEndReported))
            {
                DropResultRoom();
                if (!IsOnlineGame)
                {
                    ClearTeamChat();
                    WemobaLanNativeRoomUI.OnLeftRoom();
                    WemobaBalanceTables.SyncMode();
                }
                ScheduleIdleDisconnect(.35f);
                return;
            }
            if (IsOnlineGame) RequestAbortOnlineBattleToLobby(reason);
            else
            {
                bool exitPanel = !WemobaLanNativeRoomUI.RoomHidden && (IsOnlineRoom || PickingHeroViaNativeUI);
                ResetOnlineState(reason);
                Socket.Disconnect();
                if (exitPanel)
                {
                    WemobaLanNativeRoomUI.ExitRoomToOriginLobby();
                    WemobaLanNativeRoomUI.CancelPostExitVerification();
                }
            }
        }

        private static void DispatchPacket(RawWirePacket pkt)
        {
            // Leave is asynchronous. A late LEAVE_ROOM_RESP would clear the new local
            // owner, and MATCH_INIT / RECONNECT_RESP would switch drivers mid-load.
            if (_offlineMode && pkt.MsgType != MsgType.PONG &&
                !(_hasPendingEndMatch && (pkt.MsgType == MsgType.RECONNECT_RESP || pkt.MsgType == MsgType.ERROR)))
                return;
            try
            {
                switch (pkt.MsgType)
                {
                    case MsgType.PONG:
                    {
                        JsonData jd = LanProtocol.ParseJson(pkt.Payload);
                        long cts = LanProtocol.GetLong(jd, "client_ts", 0L);
                        Socket.RecordPong(cts);
                        break;
                    }
                    case MsgType.ERROR:
                    {
                        JsonData jd = LanProtocol.ParseJson(pkt.Payload);
                        string code = LanProtocol.GetString(jd, "code", "ERR");
                        string msg = LanProtocol.GetString(jd, "message", "");
                        StatusMessage = "[" + code + "]";
                        int reqType = LanProtocol.GetInt(jd, "req_msg_type", 0);
                        if (reqType == MsgType.CREATE_ROOM_REQ || reqType == MsgType.JOIN_ROOM_REQ || code == "IN_ACTIVE_MATCH")
                            _awaitingRoomJoinResp = false;
                        if (_activeRoomDeadline != 0 &&
                            (reqType == MsgType.JOIN_ROOM_REQ || reqType == MsgType.RECONNECT_REQ || code == "IN_ACTIVE_MATCH"))
                        {
                            ClearActiveRoom();
                        }
                        else if (code == "IN_ACTIVE_MATCH" && !IsOnlineGame && !IsOnlineRoom)
                        {
                            QueueActiveRoom(jd);
                            if (_pendingActiveRoom != null)
                            {
                                ResumeActiveRoom();
                                if (_pendingActiveRoom != null)
                                    WemobaLanNativeRoomUI.ShowToast("存在未结束的对局，请返回大厅自动重连房间 " + _pendingActiveRoom, 4f);
                                return;
                            }
                        }

                        if (code == "AUTH_REQUIRED" || code == "AUTH_INVALID_TOKEN" || code == "ACCOUNT_DISABLED"
                            || code == "ACCOUNT_KICKED" || code == "DEVICE_LIMIT_EXCEEDED"
                            || code == "CLIENT_TAMPERED" || code == "DEVICE_ID_REQUIRED")
                        {
                            RejectAccount(string.IsNullOrEmpty(msg) ? code : msg);
                            return;
                        }
                        if (code == "HOTFIX_MISMATCH" || code == "RECONNECT_HISTORY_EXPIRED")
                        {
                            string failedRoom = LanProtocol.GetString(jd, "room_code", "");
                            if (!string.IsNullOrEmpty(RoomCode) && failedRoom.Length > 0 && failedRoom != RoomCode) return;
                            string matchId = LanProtocol.GetString(jd, "match_id", "");
                            if (!string.IsNullOrEmpty(matchId)) _unrecoverableMatchId = matchId;
                            if (_hasPendingEndMatch && !IsOnlineRoom)
                            {
                                ClearPendingEndMatch();
                                Socket.Disconnect();
                            }
                            else EndRoomSession(code);
                            WemobaLanNativeRoomUI.ShowToast(msg, 4f);
                            return;
                        }
                        if (code == "VERSION_MISMATCH" || code == "DATA_HASH_MISMATCH")
                        {
                            SetBattleReconnectSpinner(false, null);
                            ClearPendingEndMatch();
                            _reconnectBlockedByVersionMismatch = true;
                            _autoReconnectAbandoned = true;
                            _autoReconnectLowFreqMode = false;
                            _autoReconnectAttempts = 0;
                            _autoReconnectStartTime = 0f;
                            _nextAutoReconnectTime = 0f;
                            _pendingActionAfterConnect = "";
                            _awaitingRoomJoinResp = false;
                            Socket.Disconnect();
                            if (IsOnlineGame)
                            {
                                RequestAbortOnlineBattleToLobby("VERSION MISMATCH");
                            }
                            else if (IsOnlineRoom)
                            {
                                ResetOnlineState("VERSION MISMATCH");
                                WemobaLanNativeRoomUI.ExitRoomToOriginLobby();
                            }
                            WemobaLanNativeRoomUI.ShowToast(
                                string.IsNullOrEmpty(msg) ? "安装包版本不一致，请更新到最新版本后再联机" : msg,
                                4.0f);
                            return;
                        }
                        if (code == "INVALID_CREATE_SECRET")
                        {
                            bool hadSaved = !string.IsNullOrEmpty(CreateRoomSecret);
                            CreateRoomSecret = "";
                            SavePrefs();
                            _pendingActionAfterConnect = "";
                            _awaitingRoomJoinResp = false;
                            Socket.Disconnect();
                            WemobaLanNativeRoomUI.OpenCreateSecretDialog(hadSaved);
                            return;
                        }
                        if (code == "RATE_LIMITED")
                        {
                            WemobaLanNativeRoomUI.ShowToast("操作过于频繁，请1分钟后再试", 2.4f);
                            return;
                        }
                        if (code == "SERVER_FULL")
                        {
                            WemobaLanNativeRoomUI.ShowToast("当前服务器房间已满，请稍后再试", 2.4f);
                            return;
                        }
                        if (code == "CHAT_RATE_LIMITED")
                        {
                            WemobaLanNativeRoomUI.ShowToast("发言过于频繁，请稍后再试", 2.0f);
                            return;
                        }
                        if (code == "EMPTY_CHAT")
                        {
                            WemobaLanNativeRoomUI.ShowToast("聊天内容不能为空", 1.8f);
                            return;
                        }
                        if (code == "HERO_ALREADY_PICKED")
                        {
                            WemobaLanNativeRoomUI.ShowToast("队友已选择该英雄，请更换其他英雄", 2.2f);
                            WemobaLanNativeRoomUI.ResolveLocalStageHeroConflict();
                            return;
                        }
                        if (code == "KICKED_BY_HOST")
                        {
                            if (string.IsNullOrEmpty(RoomCode) || LanProtocol.GetString(jd, "room_code", "") != RoomCode) return;
                            EndRoomSession("KICKED BY HOST");
                            WemobaLanNativeRoomUI.ShowToast(
                                string.IsNullOrEmpty(msg) ? "您已被房主移出房间" : msg,
                                2.6f);
                            return;
                        }
                        if (code == "PLAYER_RECONNECTING")
                        {
                            if (IsOnlineRoom && !IsOnlineGame && IsHost() && IsLocalPlayerReadyInSnapshot())
                            {
                                HostWaitingAutoStart = true;
                            }
                            WemobaLanNativeRoomUI.ShowToast(
                                string.IsNullOrEmpty(msg) ? "队友网络闪断重连中，请稍候或手动移出后再开局" : msg,
                                2.4f);
                            return;
                        }
                        if (reqType == (int)MsgType.JOIN_ROOM_REQ && code == "MATCH_ALREADY_STARTED")
                        {
                            bool hasServerFlag = LanProtocol.HasKey(jd, "can_reconnect");
                            bool canReconnect = hasServerFlag
                                ? LanProtocol.GetBool(jd, "can_reconnect", false)
                                : (!string.IsNullOrEmpty(_lastValidRoomCode) && _lastValidRoomCode == _lastJoinAttemptRoomCode);
                            if (canReconnect &&
                                !_triedJoinFallbackReconnect &&
                                !string.IsNullOrEmpty(_lastJoinAttemptRoomCode) &&
                                !string.IsNullOrEmpty(PlayerId) &&
                                Socket.IsConnected)
                            {
                                _triedJoinFallbackReconnect = true;
                                SendReconnectNow(_lastJoinAttemptRoomCode, 0);
                                StatusMessage = "REJOINING ACTIVE MATCH [" + _lastJoinAttemptRoomCode + "]...";
                                WemobaLanNativeRoomUI.ShowToast("对局进行中，正在尝试重连回原战局...", 2.2f);
                                return;
                            }
                            if (!IsOnlineRoom && !IsOnlineGame)
                            {
                                Socket.Disconnect();
                            }
                            string startedMsg = (!string.IsNullOrEmpty(msg) && !msg.StartsWith("Room ")) ? msg : "该房间对局已开始，无法加入";
                            WemobaLanNativeRoomUI.ShowToast(startedMsg, 2.4f);
                            return;
                        }
                        if (reqType == MsgType.LEAVE_ROOM_REQ && ResultLeavePending)
                        {
                            if (LanProtocol.GetString(jd, "room_code", RoomCode) != RoomCode) return;
                            if (code == "ROOM_NOT_FOUND" || code == "NOT_IN_ROOM")
                            {
                                EndRoomSession("LEFT ROOM");
                                return;
                            }
                            ResultLeavePending = false;
                            _settledRoom = _returnAfterResult = true;
                            WemobaLanNativeRoomUI.ShowToast(code == "HERO_SELECT_LOCKED"
                                ? "房主已开始选人，无法离房" : msg, 2.6f);
                            return;
                        }
                        if ((reqType == (int)MsgType.END_MATCH_REQ || reqType == (int)MsgType.LEAVE_ROOM_REQ) &&
                            (code == "ROOM_NOT_FOUND" || code == "NOT_IN_ROOM" || code == "INVALID_ROOM_STATE"))
                        {
                            ClearPendingEndMatch();
                            _nextAutoReconnectTime = 0f;
                            if (!IsOnlineRoom && !IsOnlineGame)
                            {
                                Socket.Disconnect();
                            }
                            return;
                        }
                        if (reqType == (int)MsgType.RECONNECT_REQ)
                        {
                            SetBattleReconnectSpinner(false, null);
                            if (code == "ROOM_NOT_FOUND" || code == "PLAYER_NOT_FOUND")
                            {
                                ClearPendingEndMatch();
                                RecordLastValidRoomCode("");
                                _autoReconnectAbandoned = true;
                                _autoReconnectLowFreqMode = false;
                                _autoReconnectAttempts = 0;
                                _autoReconnectStartTime = 0f;
                                _nextAutoReconnectTime = 0f;
                                if (IsOnlineGame)
                                {
                                    WemobaLanNativeRoomUI.ShowToast("对局已结束或房间已失效", 2.4f);
                                    MatchEndReported = true;
                                    IsOnlineRoom = false;
                                    IsBattleStarted = false;
                                    Socket.Disconnect();
                                }
                                else if (_triedJoinFallbackReconnect)
                                {
                                    _triedJoinFallbackReconnect = false;
                                    Socket.Disconnect();
                                    WemobaLanNativeRoomUI.ShowToast("该房间对局已开始，且您不在该对局中", 2.6f);
                                }
                                else if (IsOnlineRoom)
                                {
                                    EndRoomSession("RECONNECT EXPIRED");
                                    WemobaLanNativeRoomUI.ShowToast("重连超时或已被移出房间，已退回大厅", 2.6f);
                                }
                                else
                                {
                                    Socket.Disconnect();
                                }
                                return;
                            }
                            if (WemobaLanNativeRoomUI.RoomHidden && IsOnlineRoom && !IsOnlineGame)
                            {
                                Socket.Disconnect();
                                _nextAutoReconnectTime = Time.realtimeSinceStartup + LOBBY_RECONNECT_INTERVAL_SEC;
                                return;
                            }
                            if (code != "RATE_LIMITED" && code != "SERVER_BUSY")
                            {
                                _autoReconnectAbandoned = true;
                                _autoReconnectLowFreqMode = false;
                                _autoReconnectAttempts = 0;
                                _autoReconnectStartTime = 0f;
                                _nextAutoReconnectTime = 0f;
                                _pendingActionAfterConnect = "";
                                if (IsOnlineRoom && !IsOnlineGame)
                                {
                                    ResetOnlineState("RECONNECT FAILED");
                                    Socket.Disconnect();
                                    WemobaLanNativeRoomUI.ExitRoomToOriginLobby();
                                }
                                else if (!IsOnlineRoom && !IsOnlineGame)
                                {
                                    Socket.Disconnect();
                                }
                            }
                        }
                        if ((reqType == (int)MsgType.JOIN_ROOM_REQ || reqType == (int)MsgType.CREATE_ROOM_REQ) &&
                            !IsOnlineRoom && !IsOnlineGame)
                        {
                            _awaitingRoomJoinResp = false;
                            Socket.Disconnect();
                        }

                        if (code == "HOTFIX_OUTDATED")
                        {
                            WemobaLanNativeRoomUI.ShowHotfixOutdated();
                            break;
                        }
                        if (reqType == (int)MsgType.JOIN_ROOM_REQ && code == "ROOM_NOT_FOUND")
                        {
                            _lastNotFoundRoomCode = _lastJoinAttemptRoomCode;
                            _lastNotFoundRoomTime = Time.realtimeSinceStartup;
                            string nfCode = string.IsNullOrEmpty(_lastJoinAttemptRoomCode) ? "" : (" " + _lastJoinAttemptRoomCode);
                            WemobaLanNativeRoomUI.ShowToast("房间" + nfCode + " 不存在或已解散，请核对6位房号", 2.6f);
                            break;
                        }

                        string safeMsg = (msg ?? "").Replace(LEGACY_SERVER_HOST, "").Replace(DEFAULT_SERVER_HOST, "");
                        if (!string.IsNullOrEmpty(ServerHost)) safeMsg = safeMsg.Replace(ServerHost, "");
                        if (!string.IsNullOrEmpty(CreateRoomSecret)) safeMsg = safeMsg.Replace(CreateRoomSecret, "***");
                        safeMsg = safeMsg.Trim();
                        WemobaLanNativeRoomUI.ShowToast(string.IsNullOrEmpty(safeMsg) ? ("联机提示 [" + code + "]") : safeMsg, 2.2f);
                        break;
                    }
                    case MsgType.CREATE_ROOM_RESP:
                    case MsgType.JOIN_ROOM_RESP:
                    {
                        _pendingIdleDisconnectAt = 0f;
                        _awaitingRoomJoinResp = false;
                        ClearOfflineGodxStateForOnline();
                        JsonData jd = LanProtocol.ParseJson(pkt.Payload);
                        RoomCode = LanProtocol.GetString(jd, "room_code", RoomCode);
                        if (LanProtocol.GetString(jd, "player_id", "") != PlayerId)
                        {
                            RejectAccount("房间身份与登录账号不符");
                            return;
                        }
                        _activeRoomDeadline = 0;
                        _autoReconnectAbandoned = false;
                        RecordLastValidRoomCode(RoomCode);
                        MySlot = LanProtocol.GetInt(jd, "slot", MySlot);
                        MyTeam = LanProtocol.GetInt(jd, "team", MyTeam);
                        IsOnlineRoom = true;
                        PickingHeroViaNativeUI = false;
                        HostWaitingAutoStart = false;
                        RoomHeroSelectSignal = 0;

                        if (LanProtocol.HasKey(jd, "room"))
                        {
                            CurrentRoom = LanProtocol.ParseRoomSnapshot(jd["room"]);
                            if (CurrentRoom != null && CurrentRoom.MapId > 0)
                            {
                                SelectedMapId = CurrentRoom.MapId;
                            }
                        }

                        if (pkt.MsgType == MsgType.CREATE_ROOM_RESP && _pendingCreateRanked && (CurrentRoom == null || !CurrentRoom.Ranked))
                        {
                            RequestLeaveRoom();
                            WemobaLanNativeRoomUI.ShowToast("服务器未启用排位房间，请更新服务端");
                            break;
                        }
                        WemobaBalanceTables.SyncMode();
                        RefreshNicknameFromRoleIfAvailable();
                        if (!WemobaLanNativeRoomUI.IsSelecting(CurrentRoom))
                        {
                            if (WemobaSurrenderAndModeRules.IsAramMap(SelectedMapId))
                                SyncMySlotFromSnapshot(CurrentRoom);
                            else
                                EnsureDefaultHeroSelectedForRoom(CurrentRoom);
                            RequestSelectHero(SelectedHeroId, SelectedSkinId, false, 0);
                        }
                        StatusMessage = "IN ROOM [" + RoomCode + "] SLOT #" + (MySlot + 1) + " (" + (MyTeam == 1 ? "BLUE" : "RED") + ")";

                        ConfigureVoice(jd, false);
                        WemobaLanNativeRoomUI.OnEnteredRoom(CurrentRoom);
                        WemobaLanNativeRoomUI.ShowToast("已进入房间 " + RoomCode + "（将6位房间号发给好友即可加入）", 2.4f);
                        break;
                    }
                    case MsgType.LEAVE_ROOM_RESP:
                    {
                        string left = LanProtocol.GetString(LanProtocol.ParseJson(pkt.Payload), "room_code", "");
                        if (left.Length == 0 || left != RoomCode) break;
                        if (WemobaLanNativeRoomUI.RoomHidden || _settledRoom)
                            WemobaLanNativeRoomUI.ShowToast("原房间已关闭或已退出");
                        EndRoomSession("LEFT ROOM");
                        break;
                    }
                    case MsgType.ROOM_CHAT_BROADCAST:
                    {
                        if (!IsOnlineRoom && !IsOnlineGame) break;
                        JsonData jd = LanProtocol.ParseJson(pkt.Payload);
                        RoomChatBroadcastData chat = LanProtocol.ParseRoomChatBroadcast(jd);
                        if (chat != null)
                        {
                            if (!string.IsNullOrEmpty(chat.RoomCode) && !string.IsNullOrEmpty(RoomCode) && chat.RoomCode != RoomCode)
                            {
                                break;
                            }
                            LanHooks.OnRoomChatBroadcast(chat);
                        }
                        break;
                    }
                    case MsgType.ROOM_STATE:
                    {
                        if (MatchEndReported && !_settledRoom && !ResultLeavePending) break;
                        JsonData jd = LanProtocol.ParseJson(pkt.Payload);
                        RoomSnapshotData snap = LanProtocol.ParseRoomSnapshot(jd);
                        if (snap != null)
                        {
                            if (!string.IsNullOrEmpty(_ignoringRoomCode) && snap.RoomCode == _ignoringRoomCode)
                            {
                                break;
                            }
                            if (!IsOnlineRoom && !IsOnlineGame && !_awaitingRoomJoinResp && string.IsNullOrEmpty(_pendingActionAfterConnect))
                            {
                                break;
                            }
                            if (!string.IsNullOrEmpty(RoomCode) && !string.IsNullOrEmpty(snap.RoomCode) && snap.RoomCode != RoomCode)
                            {
                                break;
                            }
                            if (_settledRoom || ResultLeavePending || WemobaLanNativeRoomUI.RoomHidden)
                            {
                                if (snap.RoomCode != RoomCode) break;
                                RoomPlayerView self = WemobaLanNativeRoomUI.FindLocalPlayerInSnapshot(snap);
                                if (self == null || snap.State == "ENDED")
                                {
                                    EndRoomSession("ROOM CLOSED");
                                    WemobaLanNativeRoomUI.ShowToast("已离开原房间");
                                    break;
                                }
                                if (!self.Connected && WemobaLanNativeRoomUI.RoomHidden) break;
                                if (_settledRoom || ResultLeavePending)
                                {
                                    CurrentRoom = snap;
                                    break;
                                }
                            }
                            CurrentRoom = snap;
                            if (!string.IsNullOrEmpty(snap.RoomCode)) RoomCode = snap.RoomCode;
                            if (snap.MapId > 0) SelectedMapId = snap.MapId;
                            IsOnlineRoom = true;
                            WemobaBalanceTables.SyncMode();
                            SyncMySlotFromSnapshot(snap);
                            WemobaVoiceClient.UpdatePhase(IsOnlineGame, MySlot);
                            WemobaLanNativeRoomUI.OnRoomStateUpdated(snap);

                            if (IsHost() && HostWaitingAutoStart && snap.ClonePhase == 0 && snap.State == "LOBBY" && AreAllConnectedHumansReady(snap))
                            {
                                HostWaitingAutoStart = false;
                                RequestStartMatch();
                            }
                        }
                        break;
                    }
                    case MsgType.MATCH_INIT:
                    {
                        JsonData jd = LanProtocol.ParseJson(pkt.Payload);
                        MatchInitData init = LanProtocol.ParseMatchInit(jd);
                        if (init != null)
                        {
                            if (!IsOnlineRoom || init.RoomCode != RoomCode || string.IsNullOrEmpty(init.MatchId) ||
                                init.MatchId == _resultMatchId) break;
                            if (_settledRoom || ResultLeavePending || MatchEndReported)
                            {
                                if (CurrentMatchInit != null)
                                {
                                    if (init.MatchId == CurrentMatchInit.MatchId) break;
                                    _resultMatchId = CurrentMatchInit.MatchId;
                                }
                                _settledRoom = true;
                                if (_nextMatch == null || _nextMatch.MatchId != init.MatchId)
                                {
                                    ClearNextMatch();
                                    _nextMatch = init;
                                }
                                break;
                            }
                            if (WemobaLanNativeRoomUI.RoomHidden) WemobaLanNativeRoomUI.ResumeFromLobby(true);
                            HandleMatchInit(init);
                        }
                        break;
                    }
                    case MsgType.BATTLE_START:
                    {
                        JsonData start = LanProtocol.ParseJson(pkt.Payload);
                        if (LanProtocol.GetString(start, "room_code", "") != RoomCode) break;
                        string id = LanProtocol.GetString(start, "match_id", "");
                        if (_nextMatch != null && id == _nextMatch.MatchId)
                        {
                            _nextBattleStarted = true;
                            break;
                        }
                        if (MatchEndReported || CurrentMatchInit == null || id != CurrentMatchInit.MatchId) break;
                        IsBattleStarted = true;
                        SetBattleReconnectSpinner(false, null);
                        StatusMessage = "BATTLE STARTED!";
                        break;
                    }
                    case MsgType.RECONNECT_RESP:
                    {
                        _pendingIdleDisconnectAt = 0f;
                        _autoReconnectAttempts = 0;
                        _autoReconnectStartTime = 0f;
                        _autoReconnectAbandoned = false;
                        _autoReconnectLowFreqMode = false;
                        if (MatchEndReported && !_hasPendingEndMatch) break;
                        JsonData jd = LanProtocol.ParseJson(pkt.Payload);
                        string st = LanProtocol.GetString(jd, "state", "LOBBY");

                        // Audit #3 [P1-2]: Handle pending END_MATCH_REQ FIRST before mutating global RoomCode/CurrentRoom
                        // so a background lobby delivery can never re-pollute already-cleared lobby state!
                        if (_hasPendingEndMatch)
                        {
                            string srvMatchId = "";
                            if (LanProtocol.HasKey(jd, "room") && jd["room"] != null && jd["room"].IsObject)
                            {
                                srvMatchId = LanProtocol.GetString(jd["room"], "match_id", "");
                            }
                            if (string.IsNullOrEmpty(srvMatchId) &&
                                LanProtocol.HasKey(jd, "match_init") && jd["match_init"] != null && jd["match_init"].IsObject)
                            {
                                srvMatchId = LanProtocol.GetString(jd["match_init"], "match_id", "");
                            }
                            string pendingId = _pendingEndMatchId;
                            string pendingRoom = _pendingEndMatchRoomCode;
                            int pendingWinTeam = _pendingEndMatchWinningTeam;
                            string pendingReason = _pendingEndMatchReason;
                            ClearPendingEndMatch();
                            _nextAutoReconnectTime = 0f;
                            _ignoringRoomCode = !string.IsNullOrEmpty(pendingRoom) ? pendingRoom : LanProtocol.GetString(jd, "room_code", "");
                            // A background settlement can complete after OnDeInit has reset the driver.
                            MatchEndReported = IsOnlineGame;

                            bool sameMatch = !string.IsNullOrEmpty(pendingId) &&
                                             (string.IsNullOrEmpty(srvMatchId) || srvMatchId == pendingId);
                            if (st == "IN_BATTLE" && sameMatch)
                            {
                                SendEndMatch(pendingId, pendingWinTeam, pendingReason);
                                if (IsOnlineGame && RoomCode == pendingRoom)
                                {
                                    _ignoringRoomCode = "";
                                    break;
                                }
                                SendLeavePacket();
                                ScheduleIdleDisconnect(.35f);
                            }
                            else if (Socket.IsConnected)
                            {
                                JsonData leaveReq = new JsonData();
                                leaveReq.SetJsonType(JsonType.Object);
                                Socket.SendJson(MsgType.LEAVE_ROOM_REQ, leaveReq);
                            }
                            IsOnlineRoom = false;
                            IsBattleStarted = false;
                            RoomCode = "";
                            CurrentRoom = null;
                            WemobaBalanceTables.SyncMode();
                            StatusMessage = "MATCH SETTLED";
                            break;
                        }

                        string recRoomCode = LanProtocol.GetString(jd, "room_code", RoomCode);
                        if (WemobaLanNativeRoomUI.RoomHidden && recRoomCode != RoomCode) break;
                        bool enteringRoom = !IsOnlineRoom && !IsOnlineGame;
                        if (enteringRoom)
                        {
                            if (LanProtocol.GetString(jd, "player_id", "") != PlayerId)
                            {
                                RejectAccount("房间身份与登录账号不符");
                                return;
                            }
                            _activeRoomDeadline = 0;
                            _awaitingRoomJoinResp = false;
                            RecordLastValidRoomCode(recRoomCode);
                        }
                        if (!string.IsNullOrEmpty(recRoomCode)) RoomCode = recRoomCode;
                        MySlot = LanProtocol.GetInt(jd, "slot", MySlot);
                        MyTeam = LanProtocol.GetInt(jd, "team", MyTeam);
                        uint srvFrame = LanProtocol.GetUInt(jd, "current_frame", 0);
                        if (LanProtocol.HasKey(jd, "room"))
                        {
                            CurrentRoom = LanProtocol.ParseRoomSnapshot(jd["room"]);
                            if (CurrentRoom != null)
                            {
                                SyncMySlotFromSnapshot(CurrentRoom);
                            }
                        }

                        if (WemobaLanNativeRoomUI.RoomHidden)
                        {
                            if (st == "ENDED" || CurrentRoom == null || CurrentRoom.RoomCode != RoomCode ||
                                WemobaLanNativeRoomUI.FindLocalPlayerInSnapshot(CurrentRoom) == null)
                            {
                                EndRoomSession("ROOM CLOSED");
                                WemobaLanNativeRoomUI.ShowToast("原房间已关闭或已退出");
                                break;
                            }
                            if (st == "LOADING" || st == "IN_BATTLE" || WemobaLanNativeRoomUI.IsSelecting(CurrentRoom))
                                WemobaLanNativeRoomUI.ResumeFromLobby(true);
                        }

                        if (st != "ENDED" && !(IsOnlineGame && st == "LOBBY"))
                        {
                            IsOnlineRoom = true;
                            WemobaBalanceTables.SyncMode();
                            ConfigureVoice(jd, st == "LOADING" || st == "IN_BATTLE");
                        }
                        else WemobaVoiceClient.ClearSession(true);
                        _nextAutoReconnectTime = 0f;
                        if ((st == "LOADING" || st == "IN_BATTLE") &&
                            LanProtocol.HasKey(jd, "match_init") && jd["match_init"] != null && jd["match_init"].IsObject)
                        {
                            MatchInitData recInit = LanProtocol.ParseMatchInit(jd["match_init"]);
                            if (recInit != null &&
                                (!IsOnlineGame || CurrentMatchInit == null || CurrentMatchInit.MatchId != recInit.MatchId))
                            {
                                HandleMatchInit(recInit);
                            }
                        }
                        if (st == "IN_BATTLE")
                        {
                            IsBattleStarted = true;
                            if (srvFrame > HighestReceivedFrame)
                            {
                                HighestReceivedFrame = srvFrame;
                            }
                            ResetReplayTracking();
                            ReconnectViewFrame = srvFrame > 0u ? srvFrame : 1u;
                            _reconnectAckBarrierFrame = srvFrame;
                            ReleaseConfirmedReplayBarrier();
                            bool driverReady = WemobaLanLockstepDriver.IsActiveDriverSceneReady;
                            if (srvFrame > LastExecutedFrame)
                            {
                                if (driverReady)
                                {
                                    _pendingReplayAfterSceneReady = false;
                                    uint fromF = (_contiguousBufferedFrame >= LastExecutedFrame ? _contiguousBufferedFrame : LastExecutedFrame) + 1u;
                                    SendReplayReq(fromF, LastExecutedFrame + (uint)MAX_FRAME_BUFFER_AHEAD);
                                }
                                else
                                {
                                    _pendingReplayAfterSceneReady = true;
                                }
                                if (srvFrame > LastExecutedFrame + 30u)
                                {
                                    SetBattleReconnectSpinner(true, "重连成功，正在同步对局进度...");
                                }
                                else
                                {
                                    SetBattleReconnectSpinner(false, null);
                                }
                            }
                            else
                            {
                                _pendingReplayAfterSceneReady = false;
                                SetBattleReconnectSpinner(false, null);
                            }
                            StatusMessage = "RECONNECTED - REPLAY F:" + LastExecutedFrame + " -> F:" + srvFrame;
                        }
                        else if (st == "LOADING")
                        {
                            SetBattleReconnectSpinner(false, null);
                            bool driverReady = WemobaLanLockstepDriver.IsActiveDriverSceneReady;
                            if ((BattleLoadedSent || driverReady) && CurrentMatchInit != null)
                            {
                                BattleLoadedSent = false;
                                SendBattleLoaded();
                            }
                            WemobaLanNativeRoomUI.ShowToast("重连成功，等待全员加载完成", 2.0f);
                        }
                        else
                        {
                            SetBattleReconnectSpinner(false, null);
                            if (IsOnlineGame)
                            {
                                WemobaLanNativeRoomUI.ShowToast("该对局已结束", 2.4f);
                                MatchEndReported = true;
                                IsOnlineRoom = false;
                                IsBattleStarted = false;
                                Socket.SetFastBattleWatchdog(false);
                                if (Socket.IsConnected)
                                {
                                    JsonData leaveReq = new JsonData();
                                    leaveReq.SetJsonType(JsonType.Object);
                                    Socket.SendJson(MsgType.LEAVE_ROOM_REQ, leaveReq);
                                }
                            }
                            else if (CurrentRoom != null && (st == "LOBBY" || st == "BP_DRAFT") &&
                                (enteringRoom || (!PickingHeroViaNativeUI && WemobaLanNativeRoomUI.IsSelecting(CurrentRoom))))
                            {
                                SelectedMapId = CurrentRoom.MapId;
                                WemobaLanNativeRoomUI.OnEnteredRoom(CurrentRoom);
                            }
                            else if (WemobaLanNativeRoomUI.IsSelecting(CurrentRoom))
                            {
                                WemobaLanNativeRoomUI.RestoreSelection(CurrentRoom, true);
                                WemobaLanNativeRoomUI.OnRoomStateUpdated(CurrentRoom);
                            }
                            else if (st == "LOBBY" && CurrentRoom != null)
                            {
                                if (CurrentRoom.MapId > 0)
                                {
                                    SelectedMapId = CurrentRoom.MapId;
                                }
                                RoomPlayerView me = null;
                                if (CurrentRoom.Players != null)
                                {
                                    for (int i = 0; i < CurrentRoom.Players.Count; i++)
                                    {
                                        RoomPlayerView pv = CurrentRoom.Players[i];
                                        if (pv != null && !pv.IsAi && pv.PlayerId == PlayerId)
                                        {
                                            me = pv;
                                            break;
                                        }
                                    }
                                }
                                WemobaLanNativeRoomUI.OnRoomStateUpdated(CurrentRoom);
                                if (me != null)
                                {
                                    int localPhase = PickingHeroViaNativeUI ? 1 : 0;
                                    int roomMap = WemobaLanDetRandom.ResolveCanonicalMapId(CurrentRoom.Mode, CurrentRoom.MapId);
                                    int wantHero = SelectedHeroId;
                                    int wantSkin = (wantHero > 0) ? SelectedSkinId : 0;
                                    if (wantHero > 0 && roomMap != 1914 && IsHeroPickedByTeammate(CurrentRoom, wantHero))
                                    {
                                        if (PickingHeroViaNativeUI)
                                        {
                                            WemobaLanNativeRoomUI.ResolveLocalStageHeroConflict();
                                        }
                                        else
                                        {
                                            EnsureDefaultHeroSelectedForRoom(CurrentRoom);
                                            RequestSelectHero(SelectedHeroId, SelectedSkinId, false, 0);
                                        }
                                    }
                                    else if (wantHero != me.HeroId || wantSkin != me.SkinId || localPhase != me.SummonerSkill2 || !AreStoneArraysEqual(GetLocalClampedStoneIds(), me.StoneIds))
                                    {
                                        bool keepReady = localPhase == 1 && WemobaLanNativeRoomUI.DesiredLocalReady(wantHero);
                                        RequestSelectHero(wantHero, wantSkin, keepReady, localPhase);
                                    }
                                }
                                if (IsHost() && HostWaitingAutoStart && CurrentRoom.ClonePhase == 0 && AreAllConnectedHumansReady(CurrentRoom))
                                {
                                    HostWaitingAutoStart = false;
                                    RequestStartMatch();
                                }
                                StatusMessage = "IN ROOM [" + RoomCode + "] SLOT #" + (MySlot + 1) + " (" + (MyTeam == 1 ? "BLUE" : "RED") + ")";
                                WemobaLanNativeRoomUI.ShowToast("已无感恢复房间连接", 1.4f);
                            }
                        }
                        break;
                    }
                    case MsgType.MATCH_ENDED:
                    {
                        JsonData jd = LanProtocol.ParseJson(pkt.Payload);
                        string id = LanProtocol.GetString(jd, "match_id", "");
                        if (string.IsNullOrEmpty(RoomCode) || LanProtocol.GetString(jd, "room_code", "") != RoomCode ||
                            string.IsNullOrEmpty(id)) break;
                        if (_nextMatch != null && _nextMatch.MatchId == id)
                        {
                            ClearNextMatch();
                            _resultMatchId = id;
                            RoomSnapshotData latest = LanProtocol.HasKey(jd, "room") ? LanProtocol.ParseRoomSnapshot(jd["room"]) : null;
                            if (latest != null && latest.RoomCode == RoomCode &&
                                WemobaLanNativeRoomUI.FindLocalPlayerInSnapshot(latest) != null)
                                CurrentRoom = latest;
                            else EndRoomSession("ROOM CLOSED");
                            break;
                        }
                        if (!IsOnlineGame || CurrentMatchInit == null || _settledRoom ||
                            id != CurrentMatchInit.MatchId) break;
                        SetBattleReconnectSpinner(false, null);
                        ClearPendingEndMatch();
                        MatchEndReported = true;
                        LastMatchWinningTeam = LanProtocol.GetInt(jd, "winning_team", 0);
                        LastMatchEndReason = LanProtocol.GetString(jd, "reason", "");
                        RoomSnapshotData room = LanProtocol.HasKey(jd, "room") ? LanProtocol.ParseRoomSnapshot(jd["room"]) : null;
                        RoomPlayerView self = WemobaLanNativeRoomUI.FindLocalPlayerInSnapshot(room);
                        if (IsReplayMode)
                        {
                            // The replay runner has already detached this virtual seat.
                            string next = LanProtocol.GetString(jd, "auto_rejoin_room_code", "");
                            DropResultRoom();
                            PendingAutoRejoinRoomCode = next;
                            _pendingAutoRejoinReadyAt = next.Length == 0 ? 0f : Time.realtimeSinceStartup + 1.5f;
                            _pendingAutoRejoinDeadline = 0f;
                            if (next.Length != 0 && !LanHooks.IsPostBattleExitArmed())
                                LanHooks.ArmPostBattleExitWatchdog(false);
                        }
                        else if (room != null && room.RoomCode == RoomCode &&
                            room.State == "LOBBY" && self != null && self.Connected)
                        {
                            CurrentRoom = room;
                            _resultMatchId = id;
                            _settledRoom = IsOnlineRoom = true;
                            RecordLastValidRoomCode(RoomCode);
                            WemobaVoiceClient.UpdatePhase(false, MySlot);
                        }
                        else
                        {
                            if (!ResultLeavePending && Socket.IsConnected && IsOnlineRoom) SendLeavePacket();
                            DropResultRoom();
                        }
                        ShowOnlineSettlementSyncToast(jd);
                        WemobaSocial.ForceSync();
                        _nextAutoReconnectTime = 0f;
                        IsBattleStarted = false;
                        StatusMessage = "MATCH ENDED";
                        break;
                    }
                    case MsgType.FRAME_BROADCAST:
                    {
                        int readBytes;
                        ServerFrameBroadcast fb = LanProtocol.DecodeFrameBroadcastPayload(pkt.Payload, 0, out readBytes);
                        if (_nextMatch != null)
                        {
                            if (_nextBattleStarted && fb != null && fb.FrameNo > _nextBattleFrame)
                                _nextBattleFrame = fb.FrameNo;
                            break;
                        }
                        BufferServerFrame(fb);
                        break;
                    }
                    case MsgType.FRAME_DESYNC_DIAG:
                    {
                        if (!IsOnlineGame || MatchEndReported || (!IsReplayMode && _desyncDiagSentThisMatch) || !Socket.IsConnected)
                        {
                            break;
                        }
                        _desyncDiagSentThisMatch = true;
                        uint reqFrame = LastExecutedFrame;
                        try
                        {
                            JsonData jd = LanProtocol.ParseJson(pkt.Payload);
                            uint parsedFrame = LanProtocol.GetUInt(jd, "frame", reqFrame);
                            if (parsedFrame > 0u) reqFrame = parsedFrame;
                        }
                        catch
                        {
                        }
                        if (OnDesyncDiagRequested != null)
                        {
                            string diagJson = null;
                            try
                            {
                                diagJson = OnDesyncDiagRequested(reqFrame);
                            }
                            catch
                            {
                                diagJson = null;
                            }
                            if (!string.IsNullOrEmpty(diagJson))
                            {
                                byte[] raw = Encoding.UTF8.GetBytes(diagJson);
                                if (raw.Length <= 15360)
                                {
                                    Socket.SendRawFrame(LanProtocol.EncodeWireFrame(MsgType.FRAME_DESYNC_DIAG, raw));
                                }
                            }
                        }
                        break;
                    }
                    case MsgType.REPLAY_RESP:
                    {
                        uint respFromFrame;
                        uint latest;
                        bool hasMore;
                        List<ServerFrameBroadcast> list = LanProtocol.DecodeReplayRespPayload(pkt.Payload, out respFromFrame, out latest, out hasMore);
                        _pendingReplayRequests.Remove(respFromFrame);
                        if (latest > HighestReceivedFrame)
                        {
                            HighestReceivedFrame = latest;
                        }
                        if (respFromFrame == 0u && list.Count == 0 && latest > LastExecutedFrame)
                        {
                            if (!_replayAbortedClipped)
                            {
                                _replayAbortedClipped = true;
                                Debug.LogWarning("[WemobaLan] REPLAY_RESP history clipped (respFrom=0, count=0, lastExec=" + LastExecutedFrame + ", srvLatest=" + latest + ").");
                                if (CurrentMatchInit != null) _unrecoverableMatchId = CurrentMatchInit.MatchId;
                                EndRoomSession("SYNC LOST (HISTORY CLIPPED)");
                                WemobaLanNativeRoomUI.ShowToast("离线过久，历史帧已裁剪无法继续同步，已安全退回大厅", 3.5f);
                            }
                            break;
                        }
                        if (respFromFrame > 0u && list.Count == 0 && respFromFrame > LastExecutedFrame + 1u)
                        {
                            _lastReplayReqFromFrame = respFromFrame;
                        }
                        uint baseContig = (_contiguousBufferedFrame >= LastExecutedFrame) ? _contiguousBufferedFrame : LastExecutedFrame;
                        uint reqCursor = (_lastReplayReqFromFrame > baseContig)
                            ? _lastReplayReqFromFrame
                            : (baseContig + 1u);
                        uint minGot = uint.MaxValue;
                        uint maxGot = 0u;
                        uint rawMaxInResp = 0u;
                        int bufferedCount = 0;
                        for (int i = 0; i < list.Count; i++)
                        {
                            ServerFrameBroadcast fb = list[i];
                            if (fb == null) continue;
                            if (fb.FrameNo > rawMaxInResp) rawMaxInResp = fb.FrameNo;
                            if (BufferServerFrame(fb))
                            {
                                bufferedCount++;
                                if (fb.FrameNo < minGot) minGot = fb.FrameNo;
                                if (fb.FrameNo > maxGot) maxGot = fb.FrameNo;
                            }
                        }

                        if (LastExecutedFrame >= latest)
                        {
                            _replayNoProgressCount = 0;
                            break;
                        }

                        // Stage A-5 [BUG-P1-03]: Ignore stale duplicate REPLAY_RESP packets whose frames
                        // are strictly behind the current reqCursor (weak-network retransmits arriving in the same drain batch)
                        // so they never falsely increment _replayNoProgressCount and abort healthy catch-up!
                        if (list.Count > 0 && rawMaxInResp < reqCursor)
                        {
                            break;
                        }

                        bool madeCursorProgress = (bufferedCount > 0 && minGot <= reqCursor && maxGot >= reqCursor);
                        if (madeCursorProgress)
                        {
                            _replayNoProgressCount = 0;
                            // Reserve full 900-frame batch headroom matching server maxReplayFramesPerResp=900
                            uint safeBufferCapFrame = LastExecutedFrame + (uint)(MAX_FRAME_BUFFER_AHEAD - REPLAY_BATCH_FRAMES);
                            uint nextFrom = (_contiguousBufferedFrame >= LastExecutedFrame ? _contiguousBufferedFrame : LastExecutedFrame) + 1u;
                            if (hasMore && nextFrom <= latest)
                            {
                                if (nextFrom <= safeBufferCapFrame)
                                {
                                    _pendingPrefetchFromFrame = 0u;
                                    _pendingPrefetchSetTime = 0f;
                                    SendReplayReq(nextFrom, LastExecutedFrame + (uint)MAX_FRAME_BUFFER_AHEAD);
                                }
                                else
                                {
                                    _pendingPrefetchFromFrame = nextFrom;
                                    _pendingPrefetchSetTime = Time.realtimeSinceStartup;
                                }
                            }
                            else
                            {
                                _pendingPrefetchFromFrame = 0u;
                                _pendingPrefetchSetTime = 0f;
                            }
                        }
                        else
                        {
                            _replayNoProgressCount++;
                            if (_replayNoProgressCount >= MAX_REPLAY_NO_PROGRESS_RETRIES && !_replayAbortedClipped)
                            {
                                _replayAbortedClipped = true;
                                Debug.LogWarning("[WemobaLan] Stopping REPLAY_REQ loop after " + _replayNoProgressCount +
                                    " consecutive no-progress responses (reqFrame=" + reqCursor +
                                    ", lastExec=" + LastExecutedFrame +
                                    ", srvLatest=" + latest +
                                    ", gotCount=" + list.Count + "). Server frame history clipped.");
                                if (CurrentMatchInit != null) _unrecoverableMatchId = CurrentMatchInit.MatchId;
                                EndRoomSession("SYNC LOST (HISTORY CLIPPED)");
                                WemobaLanNativeRoomUI.ShowToast("离线过久，历史帧已裁剪无法继续同步，已安全退回大厅", 3.5f);
                            }
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] DispatchPacket error (msg=0x" + pkt.MsgType.ToString("X2") + "): " + ex);
            }
        }

        // Main thread only. UDP receive reads a single published mask.
        internal static int VoiceTeamMask(bool inBattle)
        {
            int mask = 0;
            if (inBattle && CurrentMatchInit != null && CurrentMatchInit.Roster != null)
            {
                for (int i = 0; i < CurrentMatchInit.Roster.Count; i++)
                {
                    MatchRosterSlot p = CurrentMatchInit.Roster[i];
                    if (p != null && p.Team == MyTeam && p.Slot >= 0 && p.Slot < 10) mask |= 1 << p.Slot;
                }
            }
            else if (CurrentRoom != null)
            {
                for (int i = 0; i < CurrentRoom.Players.Count; i++)
                {
                    RoomPlayerView p = CurrentRoom.Players[i];
                    if (p.Team == MyTeam && p.Slot >= 0 && p.Slot < 10) mask |= 1 << p.Slot;
                }
            }
            return mask;
        }

        private static void ConfigureVoice(JsonData jd, bool inBattle)
        {
            WemobaVoiceClient.ConfigureSession(ServerHost, LanProtocol.GetInt(jd, "voice_udp_port", 0),
                LanProtocol.GetString(jd, "voice_token", ""), RoomCode);
            WemobaVoiceClient.UpdatePhase(inBattle, MySlot);
        }

        private static void SyncMySlotFromSnapshot(RoomSnapshotData snap)
        {
            for (int i = 0; i < snap.Players.Count; i++)
            {
                RoomPlayerView p = snap.Players[i];
                if (!p.IsAi && p.PlayerId == PlayerId)
                {
                    MySlot = p.Slot;
                    MyTeam = p.Team;
                    if (WemobaSurrenderAndModeRules.IsAramMap(snap.MapId))
                    {
                        SelectedHeroId = p.HeroId;
                        SelectedSkinId = p.SkinId;
                    }
                    return;
                }
            }
        }

        // ---------------- Authoritative Match Launch (MSG_MATCH_INIT 0x21) ----------------

        private static CSTeamRoleSkill CreateInitializedTeamRoleSkill(int playerCount)
        {
            CSTeamRoleSkill skill = new CSTeamRoleSkill();
            skill.bPlayerNum = (byte)playerCount;
            int cap = (playerCount > 5) ? playerCount : 5;
            if (skill.astRoleSkillList == null || skill.astRoleSkillList.Length < cap)
            {
                skill.astRoleSkillList = new CSPlayerRoleSkill[cap];
            }
            for (int i = 0; i < cap; i++)
            {
                if (skill.astRoleSkillList[i] == null)
                {
                    skill.astRoleSkillList[i] = new CSPlayerRoleSkill();
                }
                if (skill.astRoleSkillList[i].stRoleSkill == null)
                {
                    skill.astRoleSkillList[i].stRoleSkill = new RoleSkillUsed();
                }
            }
            return skill;
        }

        private static void InsertSortedUniqueRosterSlot(List<MatchRosterSlot> list, MatchRosterSlot candidate, int maxCount)
        {
            if (list == null || candidate == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Slot == candidate.Slot)
                {
                    return;
                }
            }
            int insertIdx = list.Count;
            for (int i = 0; i < list.Count; i++)
            {
                if (candidate.Slot < list[i].Slot)
                {
                    insertIdx = i;
                    break;
                }
            }
            list.Insert(insertIdx, candidate);
            while (list.Count > maxCount)
            {
                list.RemoveAt(list.Count - 1);
            }
        }

        private static MBHeroData CreateAndPopulateBattleSlotHero(
            MatchRosterSlot slotEntry,
            int totalSlots,
            int skillCntForMap,
            CSTeamRoleSkill teamSkill,
            int compactIdx)
        {
            int heroId = slotEntry.ResolvedHeroId;
            int skinId = slotEntry.ResolvedSkinId;

            MBHeroData cachedHd = HeroCache.GetHeroDataByID(heroId, false);
            if (cachedHd != null && cachedHd.heroSeverData != null)
            {
                cachedHd.heroSeverData.wID = (ushort)heroId;
            }

            HeroDataCS hcs = new HeroDataCS();
            hcs.wID = (ushort)heroId;
            hcs.dwUsingSkin = (uint)skinId;
            MBHeroData mbHero = MBHeroData.CreateHeroDataBySeverData(hcs);
            if (mbHero != null && mbHero.heroSeverData != null)
            {
                mbHero.heroSeverData.wID = (ushort)heroId;
            }

            int sumSkill0;
            int sumSkill1;
            UnpackSummonerSkills(slotEntry.SummonerSkillId, out sumSkill0, out sumSkill1);

            int logicalSlot = slotEntry.Slot;
            if (logicalSlot >= 0 && logicalSlot < totalSlots)
            {
                OnlineSlotNames[logicalSlot] = slotEntry.Nickname;
                OnlineSlotHeroes[logicalSlot] = heroId;
                OnlineSlotSkins[logicalSlot] = skinId;
            }

            if (teamSkill != null &&
                teamSkill.astRoleSkillList != null &&
                compactIdx >= 0 &&
                compactIdx < teamSkill.astRoleSkillList.Length &&
                teamSkill.astRoleSkillList[compactIdx] != null)
            {
                teamSkill.astRoleSkillList[compactIdx].ullRoleID = (ulong)(logicalSlot + 1);
                RoleSkillUsed rsu = teamSkill.astRoleSkillList[compactIdx].stRoleSkill;
                if (rsu != null)
                {
                    rsu.iSkillCnt = skillCntForMap;
                    if (rsu.SkillList == null || rsu.SkillList.Length < 2)
                    {
                        rsu.SkillList = new int[2];
                    }
                    rsu.SkillList[0] = sumSkill0;
                    rsu.SkillList[1] = (skillCntForMap >= 2) ? sumSkill1 : 0;
                }
            }
            return mbHero;
        }

        private static void HandleMatchInit(MatchInitData init)
        {
            if (init == null || CoreEntry.gameContext == null || CoreEntry.transActionMgr == null)
            {
                return;
            }
            if (IsOnlineGame && !MatchEndReported && CurrentMatchInit != null &&
                !string.IsNullOrEmpty(init.MatchId) && CurrentMatchInit.MatchId == init.MatchId)
            {
                return;
            }

            try
            {
                if (init.Roster == null)
                {
                    init.Roster = new List<MatchRosterSlot>();
                }

                // Rejoins and replays can bypass the room UI's HD package check.
                int canonicalMapId = WemobaLanDetRandom.ResolveCanonicalMapId(init.Mode, init.MapId);
                if (!WemobaGraphicsQuality.EnsureOnlineHdMapReady(canonicalMapId))
                {
                    StatusMessage = "HD map unavailable: " + canonicalMapId;
                    return;
                }
                ClearOfflineGodxStateForOnline();
                EnsureHeroCacheServerIdsInitialized();
                ClearPendingEndMatch();
                ResetReplayTracking();
                _contiguousBufferedFrame = 0u;
                _unackedCriticalExtCmds.Clear();
                _reconnectAckBarrierFrame = 0u;
                Socket.SetFastBattleWatchdog(false);

                try
                {
                    if (RoleInfoCache.PvpAchievementInfo != null)
                    {
                        // Keep dw5V5Count = 1u (<= 1000u preserves deterministic spawn in BattleCreator::UpdateHeroPos
                        // while avoiding the dw5V5Count == 0u novice-hide branch on HerosTalentSkillCtrl & loading cards).
                        RoleInfoCache.PvpAchievementInfo.dw5V5Count = 1u;
                    }
                }
                catch
                {
                }

                int teamSize = (init.Mode == "1v1") ? 1 : ((init.Mode == "3v3") ? 3 : 5);
                int totalSlots = teamSize * 2;
                init.MapId = canonicalMapId;

                int rawBlueCount = 0;
                int rawRedCount = 0;
                for (int i = 0; i < init.Roster.Count; i++)
                {
                    MatchRosterSlot rs = init.Roster[i];
                    if (rs == null) continue;
                    if (rs.Team != 1 && rs.Team != 2)
                    {
                        rs.Team = (rs.Slot < teamSize) ? 1 : 2;
                    }
                    if (rs.Slot < 0)
                    {
                        rs.Slot = (rs.Team == 1) ? 0 : teamSize;
                    }
                    else if (rs.Slot >= totalSlots)
                    {
                        rs.Slot = (rs.Team == 1) ? (teamSize - 1) : (totalSlots - 1);
                    }
                    if (rs.Team == 1) rawBlueCount++;
                    else if (rs.Team == 2) rawRedCount++;
                }

                // If FillAiBots is OFF and one side has 0 players, add 1 deterministic guard AI written into init.Roster
                // so ResolveMatchRosterDeterministically deduplicates/clone-aligns it identically across all clients.
                if (rawBlueCount == 0)
                {
                    MatchRosterSlot guardBlue = new MatchRosterSlot();
                    guardBlue.Slot = 0;
                    guardBlue.Team = 1;
                    guardBlue.PlayerId = "ai_guard_0";
                    guardBlue.Nickname = "BOT_1";
                    guardBlue.IsAi = true;
                    guardBlue.AutoAiEnabled = true;
                    guardBlue.HeroId = 0;
                    guardBlue.SkinId = 0;
                    guardBlue.SummonerSkillId = 101;
                    init.Roster.Add(guardBlue);
                }
                if (rawRedCount == 0)
                {
                    MatchRosterSlot guardRed = new MatchRosterSlot();
                    guardRed.Slot = teamSize;
                    guardRed.Team = 2;
                    guardRed.PlayerId = "ai_guard_" + teamSize;
                    guardRed.Nickname = "BOT_" + (teamSize + 1);
                    guardRed.IsAi = true;
                    guardRed.AutoAiEnabled = true;
                    guardRed.HeroId = 0;
                    guardRed.SkinId = 0;
                    guardRed.SummonerSkillId = 101;
                    init.Roster.Add(guardRed);
                }

                WemobaLanDetRandom.ResolveMatchRosterDeterministically(init);

                if (!string.IsNullOrEmpty(init.RoomCode))
                {
                    RoomCode = init.RoomCode;
                }
                CurrentMatchInit = init;
                ActiveReplayCtrl = init.ReplayCtrl;
                LanHooks.ApplyFrameRateAndVSync();
                IsOnlineRoom = true;
                IsOnlineGame = true;
                WemobaBalanceTables.SyncMode();
                IsBattleStarted = false;
                IsExecutingFrameCmd = false;
                PickingHeroViaNativeUI = false;
                HostWaitingAutoStart = false;
                RoomHeroSelectSignal = 0;
                BattleLoadedSent = false;
                MatchEndReported = false;
                LastMatchWinningTeam = 0;
                LastMatchEndReason = "";
                LastExecutedFrame = 0;
                HighestReceivedFrame = 0;
                _maxBufferedFrame = 0u;
                _desyncDiagSentThisMatch = false;
                _autoReconnectAttempts = 0;
                _autoReconnectStartTime = 0f;
                _autoReconnectAbandoned = false;
                _autoReconnectLowFreqMode = false;
                _nextAutoReconnectTime = 0f;
                _frameBuffer.Clear();
                _pendingExtCmds.Clear();
                _actorIdToSlot.Clear();
                OnlineChatMaskedRoleIds.Clear();

                WemobaLanNativeRoomUI.CloseJoinDialogsIfOpen();

                OnlineTeamSize = teamSize;
                OnlineSlotNames = new string[totalSlots];
                OnlineSlotHeroes = new int[totalSlots];
                OnlineSlotSkins = new int[totalSlots];

                List<MatchRosterSlot> blueRoster = new List<MatchRosterSlot>(teamSize);
                List<MatchRosterSlot> redRoster = new List<MatchRosterSlot>(teamSize);
                for (int i = 0; i < init.Roster.Count; i++)
                {
                    MatchRosterSlot rs = init.Roster[i];
                    if (rs == null) continue;
                    if (!rs.IsAi && rs.PlayerId == PlayerId)
                    {
                        MySlot = rs.Slot;
                        MyTeam = rs.Team;
                    }
                    if (rs.Team == 1)
                    {
                        InsertSortedUniqueRosterSlot(blueRoster, rs, teamSize);
                    }
                    else
                    {
                        InsertSortedUniqueRosterSlot(redRoster, rs, teamSize);
                    }
                }

                WemobaVoiceClient.UpdatePhase(true, MySlot);
                if (blueRoster.Count == 0)
                {
                    blueRoster.Add(FindRosterSlot(init, 0, teamSize));
                }
                if (redRoster.Count == 0)
                {
                    redRoster.Add(FindRosterSlot(init, teamSize, teamSize));
                }

                WemobaLanDetRandom.SeedAll(init.RandomSeed);

                int defaultPlayType = (teamSize == 1) ? 5 : ((teamSize == 3) ? 7 : 11);
                int resolvedPlayType = (init.MainlandPlayType > 0) ? init.MainlandPlayType : defaultPlayType;
                MobaGameType.mainLandType = (MainlandPlayType)resolvedPlayType;
                MobaGameType.gameType = (GameType)0;
                BattleServerLogicCtrl.Default = false;
                // MapSpec, the minimap texture and both zoom scales must use the
                // same physical stage. Keep the clone ID for mode rules and the wire.
                int stageId = canonicalMapId == 1914 && !IsOfficialRankedMatch()
                    ? 1902 : WemobaSurrenderAndModeRules.StageId(canonicalMapId);
                if (WemobaSurrenderAndModeRules.IsAramMap(canonicalMapId))
                {
                    BattleServerLogicCtrl.matchType = (MATCH_TYPE)7;
                    BattleServerLogicCtrl.iMapID = canonicalMapId;
                    ChapterDataCache.CurEnterMainlandID = 1908;
                }
                else if (canonicalMapId == 1914)
                {
                    BattleServerLogicCtrl.matchType = (MATCH_TYPE)8;
                    BattleServerLogicCtrl.iMapID = 1914;
                    ChapterDataCache.CurEnterMainlandID = stageId;
                }
                else if (canonicalMapId == 1913)
                {
                    BattleServerLogicCtrl.matchType = (MATCH_TYPE)9;
                    BattleServerLogicCtrl.iMapID = 1913;
                    ChapterDataCache.CurEnterMainlandID = 1913;
                }
                else
                {
                    BattleServerLogicCtrl.matchType = (MATCH_TYPE)0;
                    BattleServerLogicCtrl.iMapID = canonicalMapId;
                    ChapterDataCache.CurEnterMainlandID = (teamSize == 1) ? 1 : ((teamSize == 3) ? 3 : ((canonicalMapId == 1901) ? 1903 : 1902));
                }

                int blueCount = blueRoster.Count;
                int redCount = redRoster.Count;
                OnlineBlueSlots = new int[blueCount];
                OnlineRedSlots = new int[redCount];
                OnlineSlotStoneIds = new int[Math.Max(10, totalSlots)][];
                OnlineSlotIsAi = new bool[Math.Max(10, totalSlots)];
                WemobaShopAndGems.ResetInBattlePreOrder();
                int localResolvedHeroId = SelectedHeroId;
                BattleServerLogicCtrl.myTeam = new int[blueCount];
                BattleServerLogicCtrl.enemyTeam = new int[redCount];

                CSTeamRoleSkill teamASkill = CreateInitializedTeamRoleSkill(blueCount);
                CSTeamRoleSkill teamBSkill = CreateInitializedTeamRoleSkill(redCount);
                int skillCntForMap = (canonicalMapId == 1901) ? 1 : 2;

                MBHeroData[] blueHeroes = new MBHeroData[blueCount];
                MBHeroData[] redHeroes = new MBHeroData[redCount];

                for (int i = 0; i < blueCount; i++)
                {
                    MatchRosterSlot slotEntry = blueRoster[i];
                    OnlineBlueSlots[i] = slotEntry.Slot;
                    if (slotEntry.Slot >= 0 && slotEntry.Slot < OnlineSlotIsAi.Length)
                    {
                        OnlineSlotIsAi[slotEntry.Slot] = slotEntry.IsAi;
                        OnlineSlotStoneIds[slotEntry.Slot] = slotEntry.IsAi ? null : CloneAndClampStoneIds(slotEntry.StoneIds);
                    }
                    if (slotEntry.Slot == MySlot && slotEntry.ResolvedHeroId > 0)
                    {
                        localResolvedHeroId = slotEntry.ResolvedHeroId;
                    }
                    BattleServerLogicCtrl.myTeam[i] = slotEntry.ResolvedHeroId;
                    blueHeroes[i] = CreateAndPopulateBattleSlotHero(slotEntry, totalSlots, skillCntForMap, teamASkill, i);
                }

                for (int i = 0; i < redCount; i++)
                {
                    MatchRosterSlot slotEntry = redRoster[i];
                    OnlineRedSlots[i] = slotEntry.Slot;
                    if (slotEntry.Slot >= 0 && slotEntry.Slot < OnlineSlotIsAi.Length)
                    {
                        OnlineSlotIsAi[slotEntry.Slot] = slotEntry.IsAi;
                        OnlineSlotStoneIds[slotEntry.Slot] = slotEntry.IsAi ? null : CloneAndClampStoneIds(slotEntry.StoneIds);
                    }
                    if (slotEntry.Slot == MySlot && slotEntry.ResolvedHeroId > 0)
                    {
                        localResolvedHeroId = slotEntry.ResolvedHeroId;
                    }
                    BattleServerLogicCtrl.enemyTeam[i] = slotEntry.ResolvedHeroId;
                    redHeroes[i] = CreateAndPopulateBattleSlotHero(slotEntry, totalSlots, skillCntForMap, teamBSkill, i);
                }

                BattleServerLogicCtrl.stTeamASkill = teamASkill;
                BattleServerLogicCtrl.stTeamBSkill = teamBSkill;

                GameContext ctx = CoreEntry.gameContext;
                ctx._HalveFramInit = true;
                ctx._HalveFram = false;
                ctx.OwnerPlayerObjID = 0;
                ctx.blueHeroSeekPath = null;
                ctx.redHeroSeekPath = null;
                if (localResolvedHeroId > 0)
                {
                    ctx.OwnerPlayerID = localResolvedHeroId;
                }
                ctx.battleTeamType = (MyTeam == 1) ? BattleTeamType.TeamType_Blue : BattleTeamType.TeamType_Red;
                ctx.InitLocalTeam(blueHeroes, redHeroes);
                if (localResolvedHeroId > 0)
                {
                    ctx.OwnerPlayerID = localResolvedHeroId;
                }
                // InitMap writes iMapID as well as stageID.
                ctx.InitMap(stageId);
                BattleServerLogicCtrl.iMapID = SelectedMapId = canonicalMapId;
                RoleInfoCache.PlayerBattleInfo.stPVPInfo.iMatchType = (int)BattleServerLogicCtrl.matchType;
                ctx.bcparams.randSeed = (int)init.RandomSeed;
                ctx.bcparams.framePerSecond = 15;
                DecimalMath.iFramesPerSecond = 15;

                // Official fair full-IQ AI difficulty (BevAI_MODE_LVL3 = 2):
                // - Saves hero skills/ultimates strictly for heroes (never wastes skills on minions)
                // - 3000ms hit aggro teamfocus call
                // - 100% full gold income & 0% stat cheat
                AIBattleSetting.SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL3);

                StatusMessage = "LOADING MAP #" + canonicalMapId + " (" + init.Mode.ToUpperInvariant() + ")...";

                if (UIEntryMgr.Instance != null)
                {
                    try { UIEntryMgr.Instance.Hide(); } catch { }
                }
                CoreEntry.transActionMgr.ChangeScene((SceneType)5, "MobaEntry", false, true, null, null, null);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] HandleMatchInit launch error, rolling back state: " + ex);
                ResetOnlineState("LAUNCH FAILED");
                WemobaLanNativeRoomUI.ExitRoomToOriginLobby();
                WemobaLanNativeRoomUI.ShowToast("开局初始化异常，已安全退回大厅", 2.8f);
            }
        }

        private static bool IsHeroUsedInRosterScope(MatchInitData init, int heroId, int targetTeam, bool globalScope)
        {
            if (heroId <= 0 || init == null || init.Roster == null) return false;
            for (int i = 0; i < init.Roster.Count; i++)
            {
                MatchRosterSlot rs = init.Roster[i];
                if (rs == null) continue;
                if (!globalScope && rs.Team != targetTeam) continue;
                if (rs.ResolvedHeroId == heroId || rs.HeroId == heroId)
                {
                    return true;
                }
            }
            return false;
        }

        public static MatchRosterSlot FindRosterSlot(MatchInitData init, int slotIndex, int teamSize)
        {
            if (init != null && init.Roster != null)
            {
                for (int i = 0; i < init.Roster.Count; i++)
                {
                    MatchRosterSlot existing = init.Roster[i];
                    if (existing != null && existing.Slot == slotIndex)
                    {
                        return existing;
                    }
                }
            }

            int targetTeam = (slotIndex < teamSize) ? 1 : 2;
            int canonicalMapId = (init != null)
                ? WemobaLanDetRandom.ResolveCanonicalMapId(init.Mode, init.MapId)
                : 1902;
            uint seed = (init != null && init.RandomSeed != 0u) ? init.RandomSeed : 1u;

            int chosenHeroId = 0;
            if (canonicalMapId == 1914 && init != null && init.Roster != null)
            {
                for (int i = 0; i < init.Roster.Count; i++)
                {
                    MatchRosterSlot rs = init.Roster[i];
                    if (rs != null && rs.Team == targetTeam)
                    {
                        if (rs.ResolvedHeroId > 0)
                        {
                            chosenHeroId = rs.ResolvedHeroId;
                            break;
                        }
                        if (rs.HeroId > 0 && WemobaLanDetRandom.IsValidPlayableHero(rs.HeroId))
                        {
                            chosenHeroId = rs.HeroId;
                            break;
                        }
                    }
                }
            }

            if (chosenHeroId <= 0)
            {
                bool globalDedupe = (WemobaSurrenderAndModeRules.IsAramMap(canonicalMapId) || canonicalMapId == 1914);
                List<HeroChoiceInfo> catalog = WemobaLanDetRandom.GetValidHeroCatalog();
                int catalogCount = (catalog != null) ? catalog.Count : 0;
                uint mix = WemobaLanDetRandom.Mix32(seed ^ ((uint)(slotIndex + 1) * 0x9E3779B9u) ^ ((uint)targetTeam * 0x85EBCA6Bu));

                if (catalogCount > 0)
                {
                    int startIdx = (int)(mix % (uint)catalogCount);
                    for (int step = 0; step < catalogCount; step++)
                    {
                        HeroChoiceInfo info = catalog[(startIdx + step) % catalogCount];
                        if (info != null && info.HeroId > 0 && !IsHeroUsedInRosterScope(init, info.HeroId, targetTeam, globalDedupe))
                        {
                            chosenHeroId = info.HeroId;
                            break;
                        }
                    }
                    if (chosenHeroId <= 0 && catalog[startIdx] != null)
                    {
                        chosenHeroId = catalog[startIdx].HeroId;
                    }
                }

                if (chosenHeroId <= 0)
                {
                    int fbLen = SafeFallbackHeroes.Length;
                    int startIdx = (int)(mix % (uint)fbLen);
                    for (int step = 0; step < fbLen; step++)
                    {
                        int cand = SafeFallbackHeroes[(startIdx + step) % fbLen];
                        if (!IsHeroUsedInRosterScope(init, cand, targetTeam, globalDedupe))
                        {
                            chosenHeroId = cand;
                            break;
                        }
                    }
                    if (chosenHeroId <= 0)
                    {
                        chosenHeroId = SafeFallbackHeroes[slotIndex >= 0 ? (slotIndex % fbLen) : 0];
                    }
                }
            }

            MatchRosterSlot fallback = new MatchRosterSlot();
            fallback.Slot = slotIndex;
            fallback.Team = targetTeam;
            fallback.PlayerId = "ai_fallback_" + slotIndex;
            fallback.Nickname = "BOT_" + (slotIndex + 1);
            fallback.IsAi = true;
            fallback.AutoAiEnabled = true;
            fallback.HeroId = chosenHeroId;
            fallback.ResolvedHeroId = chosenHeroId;
            fallback.SkinId = 0;
            fallback.ResolvedSkinId = 0;
            fallback.SummonerSkillId = 101;

            if (init != null)
            {
                if (init.Roster == null)
                {
                    init.Roster = new List<MatchRosterSlot>();
                }
                init.Roster.Add(fallback);
            }
            return fallback;
        }

        // ---------------- Frame Buffer & Actor Slot Mapping ----------------

        public static void RegisterActorSlot(int actorId, int slotIndex)
        {
            _actorIdToSlot[actorId] = slotIndex;
        }

        public static MatchRosterSlot GetSlotForActor(BattleActor actor)
        {
            if (actor == null || CurrentMatchInit == null) return null;
            int slotIdx;
            if (_actorIdToSlot.TryGetValue(actor.ActorId, out slotIdx))
            {
                int ts = (CurrentMatchInit.Mode == "1v1") ? 1 : ((CurrentMatchInit.Mode == "3v3") ? 3 : 5);
                return FindRosterSlot(CurrentMatchInit, slotIdx, ts);
            }
            BattleTeam team = actor.Team;
            if (team != null)
            {
                int idx = team.QueryHeroIndex(actor.ActorId);
                if (idx >= 0)
                {
                    int ts = (CurrentMatchInit.Mode == "1v1") ? 1 : ((CurrentMatchInit.Mode == "3v3") ? 3 : 5);
                    int computedSlot;
                    if (team.m_TeamType == BattleTeamType.TeamType_Blue)
                    {
                        computedSlot = (OnlineBlueSlots != null && idx < OnlineBlueSlots.Length)
                            ? OnlineBlueSlots[idx]
                            : idx;
                    }
                    else
                    {
                        computedSlot = (OnlineRedSlots != null && idx < OnlineRedSlots.Length)
                            ? OnlineRedSlots[idx]
                            : (ts + idx);
                    }
                    _actorIdToSlot[actor.ActorId] = computedSlot;
                    return FindRosterSlot(CurrentMatchInit, computedSlot, ts);
                }
            }
            return null;
        }

        public static bool ShouldActorUseAutoAI(BattleActor actor)
        {
            if (actor == null) return false;
            if (actor.ActorType != 0) return true;
            MatchRosterSlot slot = GetSlotForActor(actor);
            if (slot == null) return true;
            return slot.IsAi || slot.AutoAiEnabled;
        }

        public static bool TryConsumeServerFrame(uint expectedFrameNo, out ServerFrameBroadcast frame)
        {
            if (_frameBuffer.TryGetValue(expectedFrameNo, out frame))
            {
                _frameBuffer.Remove(expectedFrameNo);
                _replayNoProgressCount = 0;
                if (_contiguousBufferedFrame < expectedFrameNo)
                {
                    _contiguousBufferedFrame = expectedFrameNo;
                }
                AdvanceContiguousBufferedFrame();

                if (!MatchEndReported && !_replayAbortedClipped && Socket.IsConnected)
                {
                    uint safeBufferCapFrame = expectedFrameNo + (uint)(MAX_FRAME_BUFFER_AHEAD - REPLAY_BATCH_FRAMES);
                    uint maxWindowTo = expectedFrameNo + (uint)MAX_FRAME_BUFFER_AHEAD;
                    uint nextContig = _contiguousBufferedFrame + 1u;
                    bool prefetchTimedOut = (_pendingPrefetchFromFrame > 0u &&
                                             _pendingPrefetchSetTime > 0f &&
                                             (Time.realtimeSinceStartup - _pendingPrefetchSetTime) > 2.5f);
                    if (_pendingPrefetchFromFrame > expectedFrameNo &&
                        _pendingPrefetchFromFrame <= HighestReceivedFrame &&
                        (_pendingPrefetchFromFrame <= safeBufferCapFrame || prefetchTimedOut))
                    {
                        uint nextFrom = (_pendingPrefetchFromFrame < nextContig) ? _pendingPrefetchFromFrame : nextContig;
                        _pendingPrefetchFromFrame = 0u;
                        _pendingPrefetchSetTime = 0f;
                        SendReplayReq(nextFrom, maxWindowTo);
                    }
                    else if ((int)(_contiguousBufferedFrame - expectedFrameNo) < REPLAY_PREFETCH_LOW_WATERMARK &&
                             HighestReceivedFrame > _contiguousBufferedFrame &&
                             nextContig <= safeBufferCapFrame)
                    {
                        SendReplayReq(nextContig, maxWindowTo);
                    }
                }
                return true;
            }
            frame = null;
            return false;
        }

        public static void QueueExtCommand(int extCmdId, int t1, int t2, int t3)
        {
            if (!IsOnlineGame) return;
            if (!Socket.IsConnected && IsTransientExtCmd(extCmdId))
            {
                return;
            }
            comm_sync_struct cmd = new comm_sync_struct();
            cmd.cmd_id = extCmdId;
            cmd.player_id = MySlot + 1;
            cmd.frame_cnt = (int)LastExecutedFrame;
            cmd.t1 = t1;
            cmd.t2 = t2;
            cmd.t3 = t3;
            _pendingExtCmds.Enqueue(cmd);
        }

        public static int DrainPendingExtCommands(List<comm_sync_struct> dest)
        {
            return DrainPendingExtCommands(dest, int.MaxValue);
        }

        public static int DrainPendingExtCommands(List<comm_sync_struct> dest, int maxCount)
        {
            if (_reconnectAckBarrierFrame != 0u) return 0;
            int c = 0;
            while (_pendingExtCmds.Count > 0 && c < maxCount)
            {
                dest.Add(_pendingExtCmds.Dequeue());
                c++;
            }
            return c;
        }

        internal static void TrackOutgoingCommand(comm_sync_struct cmd, bool queued)
        {
            if (!IsCriticalExtCmd(cmd.cmd_id)) return;
            if (!queued)
            {
                _pendingExtCmds.Enqueue(cmd);
                return;
            }
            if (cmd.cmd_id == ExtCmdId.SET_AUTO_AI || cmd.cmd_id == ExtCmdId.SURRENDER_VOTE)
            {
                for (int k = _unackedCriticalExtCmds.Count - 1; k >= 0; k--)
                    if (_unackedCriticalExtCmds[k].cmd_id == cmd.cmd_id)
                        _unackedCriticalExtCmds.RemoveAt(k);
            }
            if (_unackedCriticalExtCmds.Count >= MAX_UNACKED_CRITICAL_EXT_CMDS)
                _unackedCriticalExtCmds.RemoveAt(0);
            _unackedCriticalExtCmds.Add(cmd);
        }

        public static void SetOnlineSlotVoteExcluded(int normalizedSlot, bool excluded)
        {
            if (!IsOnlineGame || CurrentMatchInit == null || normalizedSlot < 0) return;
            int ts = (CurrentMatchInit.Mode == "1v1") ? 1 : ((CurrentMatchInit.Mode == "3v3") ? 3 : 5);
            MatchRosterSlot s = FindRosterSlot(CurrentMatchInit, normalizedSlot, ts);
            if (s != null)
            {
                s.VoteExcluded = excluded;
            }
        }

        public static bool IsOnlineSlotHumanActiveForVote(int normalizedSlot)
        {
            if (!IsOnlineGame || CurrentMatchInit == null || normalizedSlot < 0) return false;
            int ts = (CurrentMatchInit.Mode == "1v1") ? 1 : ((CurrentMatchInit.Mode == "3v3") ? 3 : 5);
            MatchRosterSlot s = FindRosterSlot(CurrentMatchInit, normalizedSlot, ts);
            return s != null && !s.IsAi && !s.AutoAiEnabled && !s.VoteExcluded;
        }

        internal static bool AreStoneArraysEqual(int[] a, int[] b)
        {
            for (int i = 0; i < 6; i++)
            {
                int va = (a != null && i < a.Length) ? a[i] : 0;
                int vb = (b != null && i < b.Length) ? b[i] : 0;
                if (va != vb) return false;
            }
            return true;
        }

        public static bool IsMyAutoAiEnabled()
        {
            if (CurrentMatchInit == null) return false;
            int ts = (CurrentMatchInit.Mode == "1v1") ? 1 : ((CurrentMatchInit.Mode == "3v3") ? 3 : 5);
            MatchRosterSlot s = FindRosterSlot(CurrentMatchInit, MySlot, ts);
            return s != null && s.AutoAiEnabled;
        }

        public static void ToggleMyAutoAi()
        {
            if (!IsOnlineGame || CurrentMatchInit == null) return;
            bool next = !IsMyAutoAiEnabled();
            QueueExtCommand(ExtCmdId.SET_AUTO_AI, next ? 1 : 0, 0, 0);
        }

        private static void ShowOnlineSettlementSyncToast(JsonData jd)
        {
            try
            {
                if (jd == null || !LanProtocol.HasKey(jd, "settlement")) return;
                JsonData map = jd["settlement"];
                string acc = WemobaAccountAuth.CurrentAccount;
                if (map == null || !map.IsObject || string.IsNullOrEmpty(acc) || !LanProtocol.HasKey(map, acc)) return;
                JsonData mine = map[acc];
                if (mine == null || !mine.IsObject) return;
                bool rated = LanProtocol.GetBool(mine, "rated", false);
                int delta = LanProtocol.GetInt(mine, "delta", 0);
                int points = LanProtocol.GetInt(mine, "points", 0);
                if (rated)
                {
                    string sign = (delta >= 0) ? ("+" + delta.ToString()) : delta.ToString();
                    WemobaLanNativeRoomUI.ShowToast("结算已同步云端 · 排位积分 " + sign + "（当前 " + points + "）", 3.2f);
                }
                else
                {
                    WemobaLanNativeRoomUI.ShowToast("本局战绩已同步至云端", 2.4f);
                }
            }
            catch
            {
            }
        }
    }
}
