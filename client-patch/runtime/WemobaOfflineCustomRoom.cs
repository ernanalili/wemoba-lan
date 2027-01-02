using System;
using System.Collections.Generic;
using System.Text;
using MAMI;
using MAMI_Logic;
using MOBAProtocol;
using Moba;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Stage B [Offline Custom Room - Plan B]:
    /// Custom LocalBattleDriver subclass that supports Red-team local player control
    /// (RedTeam.Members[0]) in offline custom rooms and guarantees clean teardown of
    /// IsInBattle and dynamic lane paths on battle exit.
    /// </summary>
    public sealed class WemobaOfflineCustomDriver : LocalBattleDriver
    {
        public override void Start()
        {
            if (WemobaOfflineCustomRoom.IsInBattle &&
                WemobaOfflineCustomRoom.PlayerTeam == 2 &&
                mBattle != null &&
                mBattle.RedTeam != null &&
                mBattle.RedTeam.Members != null &&
                mBattle.RedTeam.Members.Count > 0)
            {
                BattleActor battleActor = mBattle.RedTeam.Members[0];
                Moba.BattlePlayer battlePlayer = mBattle.PlayerManager.CreatePlayer(battleActor.ActorId, "Player1");
                battlePlayer.AddBattleActor(battleActor.actorInfo.iRole, battleActor);
                mBattle.PlayerManager.SetControlPlayerId(battlePlayer.GetControlledActor().ActorId);
                mBattle.PlayerManager.SetControlTeamType(BattleTeamType.TeamType_Red);
                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.OwnerPlayerObjID = battlePlayer.GetControlledActor().ActorId;
                }
                battleActor.EnableAutoAI(false);
                LanHooks.BroadcastTyped1("PlayerPostInit", battleActor.actorInfo);
                if (battleActor.actorInfo != null && battleActor.actorInfo.headInfo != null)
                {
                    battleActor.actorInfo.headInfo.ChangePVCBloodDisp(true);
                }
                BattleEquipSystem battleEquipSystem = battleActor.OwnerBattle.GetBattleEquipSystem();
                if (battleEquipSystem != null)
                {
                    battleEquipSystem.InitPlayerArmShop(battleActor.actorInfo);
                }
                mBattle.ReadyStartBattle();
                m_bBattleRuning = true;
                BattleUtils.InitResultFlag();
                return;
            }
            base.Start();
        }

        public override void OnDeInit()
        {
            WemobaOfflineCustomRoom.OnBattleDriverDeInit();
            base.OnDeInit();
        }
    }

    /// <summary>
    /// Stage B [Offline Custom Room - Plan B]:
    /// 100% Native NGUI offline custom bot room strictly isolated from WemobaLanSession.
    /// Supports 1..5 vs 1..5 / 1..3 vs 1..3 / 1v1, Blue/Red side switching, 3 AI difficulties,
    /// one-click presets, and in-room map/mode cycling.
    /// Zero OnGUI, zero generic MethodSpec, zero network dependencies.
    /// </summary>
    public static class WemobaOfflineCustomRoom
    {
        // Strict session isolation flags
        public static bool IsActive = false;
        public static bool IsPickingHero = false;
        public static bool IsInBattle = false;

        // Current room configuration (remembered across matches in the same app session)
        private static int _mapId = 1902;
        private static int _teamSize = 5;           // 1, 3, or 5
        private static int _playerUiSlot = 0;       // 0..4 (Blue) or 5..9 (Red)
        private static int _difficultyLvl = 1;      // 0=Normal(LVL1), 1=Hard(LVL2), 2=Nightmare(LVL3)
        private static int _presetIdx = 0;
        private static bool _moveSelfMode = false;
        private static bool _initializedDefaults = false;

        // 0 = empty, 1 = human player, 2 = AI bot
        private static readonly int[] _slotState = new int[10];
        private static readonly int[] _slotBotAvatarHero = new int[10];
        private static readonly int[] _avatarPool = new int[]
        {
            22, 23, 27, 28, 29, 30, 33, 34, 35, 36,
            37, 38, 39, 40, 41, 42, 43, 44, 45, 46,
            47, 48, 49, 50, 51, 52, 53, 54, 55, 56,
            57, 58, 59, 60, 62, 63, 64, 65, 66, 67
        };

        // Return destination tracking
        private static UIEntryFun _originEntryFun = (UIEntryFun)6;
        private static int _originPvpModeInt = 3;
        private static bool _pendingHeroSelectExit = false;
        private static float _postExitVerifyDeadline = 0f;

        // Active panel references & UI caches
        private static PVPTeamPanelCtrl _activeTeamPanel = null;
        internal static PVPTeamPanelCtrl ActiveTeamPanel { get { return _activeTeamPanel; } }
        private static PVPHeroSelectCtrl _activeHeroSelectPanel = null;
        private static GameObject _deckRoot = null;
        private static PVPTeamPanelCtrl _deckOwnerPanel = null;
        private static UILabel _deckHeaderLabel = null;
        private static UILabel _deckPresetLabel = null;
        private static UILabel _deckDiffLabel = null;
        private static UILabel _deckSideLabel = null;
        private static UILabel _deckModeLabel = null;
        private static UILabel _deckBossLabel = null;
        private static UILabel _deckSandboxLabel = null;
        private static UILabel _deckHintLabel = null;

        private static readonly Dictionary<GameObject, bool> _savedRightSidebarStates = new Dictionary<GameObject, bool>();
        private static readonly Dictionary<GameObject, int> _slotClickMap = new Dictionary<GameObject, int>();
        private static readonly Dictionary<int, ulong> _slotHeadSigMap = new Dictionary<int, ulong>();

        private static readonly EventDelegate.Callback _roomBackCallback = new EventDelegate.Callback(OnRoomBackClicked);
        private static readonly EventDelegate.Callback _heroSelectBackCallback = new EventDelegate.Callback(OnHeroSelectBackClicked);
        private static readonly UIEventListener.VoidDelegate _slotClickDelegate = new UIEventListener.VoidDelegate(OnSlotClicked);

        public static bool IsLaunchingOrInBattle
        {
            get { return IsInBattle || IsPickingHero; }
        }

        /// <summary>1 = Blue (slots 0..4), 2 = Red (slots 5..9)</summary>
        public static int PlayerTeam
        {
            get { return (_playerUiSlot < 5) ? 1 : 2; }
        }

        public static int SelectedDifficultyLevel
        {
            get { return _difficultyLvl; }
        }

        public static BevAI_LVL GetSelectedBevAiLvl()
        {
            if (_difficultyLvl <= 0) return BevAI_LVL.BevAI_MODE_LVL1;
            if (_difficultyLvl == 1) return BevAI_LVL.BevAI_MODE_LVL2;
            return BevAI_LVL.BevAI_MODE_LVL3;
        }

        // ---------------- Lifecycle & Strict State Isolation ----------------

        public static void ResetAllState(bool restoreUi)
        {
            IsActive = false;
            IsPickingHero = false;
            IsInBattle = false;
            _moveSelfMode = false;
            _pendingHeroSelectExit = false;
            _postExitVerifyDeadline = 0f;
            _slotClickMap.Clear();
            _slotHeadSigMap.Clear();

            try
            {
                BattleServerLogicCtrl.matchType = (MATCH_TYPE)0;
                BattleServerLogicCtrl.iMapID = 0;
                CacheMatchType(0);
                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.blueHeroSeekPath = null;
                    CoreEntry.gameContext.redHeroSeekPath = null;
                    CoreEntry.gameContext.battleTeamType = BattleTeamType.TeamType_Blue;
                }
            }
            catch
            {
            }

            if (restoreUi)
            {
                RestoreRightSidebarAndHideDeck();
            }
            _activeTeamPanel = null;
            _activeHeroSelectPanel = null;
        }

        public static void OnBattleDriverDeInit()
        {
            if (IsInBattle)
            {
                IsInBattle = false;
                IsPickingHero = false;
                try
                {
                    BattleServerLogicCtrl.matchType = (MATCH_TYPE)0;
                    BattleServerLogicCtrl.iMapID = 0;
                    CacheMatchType(0);
                    if (CoreEntry.gameContext != null)
                    {
                        CoreEntry.gameContext.blueHeroSeekPath = null;
                        CoreEntry.gameContext.redHeroSeekPath = null;
                        // CleanBattle may precede ResultData.RefreshResult. Leave the saved
                        // result's side intact until ResetAllState returns us to the lobby.
                        if (CoreEntry.gameContext.battleInfo == null ||
                            CoreEntry.gameContext.battleInfo.GetPVCBattleStatistic() == null)
                            CoreEntry.gameContext.battleTeamType = BattleTeamType.TeamType_Blue;
                    }
                }
                catch
                {
                }
            }
        }

        public static void Tick()
        {
            if (IsActive && !IsPickingHero && !IsInBattle && _activeTeamPanel != null &&
                _activeTeamPanel.gameObject.activeInHierarchy &&
                (_deckScreenW != Screen.width || _deckScreenH != Screen.height))
                RefreshTeamPanel(_activeTeamPanel);
            if (IsPickingHero) WemobaLanAramBenchUI.KeepLayout(_activeHeroSelectPanel);
            if (_pendingHeroSelectExit && IsActive && !IsPickingHero && !IsInBattle)
            {
                ExitRoomToOriginLobby();
            }
            if (_postExitVerifyDeadline > 0f && Time.realtimeSinceStartup > _postExitVerifyDeadline)
            {
                _postExitVerifyDeadline = 0f;
                if (!IsActive && !WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame)
                {
                    RestoreRightSidebarAndHideDeck();
                }
            }
        }

        // ---------------- Lobby Entry Buttons (PVPSystemCtrl) ----------------

        public static void OnPvpSystemRefresh(PVPSystemCtrl ctrl)
        {
            if (ctrl == null) return;
            WemobaLanNativeRoomUI.GuardModeButtons(ctrl.pvEBtn_1, ctrl.pvEBtn_3, ctrl.PvcBtn_5, ctrl.BigPvcBtn_5,
                ctrl.dld_t, ctrl.unlimt_t, ctrl.clone_t, ctrl.QualifyingBtn_moba, ctrl.QualifyingBtn_JJC);
            SetBtnPosAndLabel(ctrl.dld_t, -320f, "人机对战");
            SetBtnPosAndLabel(ctrl.dld_p, -160f, "离线自定义");
            SetBtnPosAndLabel(ctrl.dld_createTeam, 0f, "创建房间");
            SetBtnPosAndLabel(ctrl.dld_reqTeam, 320f, "加入房间");
            WemobaLanNativeRoomUI.EnsureInfiniteBrawlButton(ctrl.dld_createTeam);
            try
            {
                // 5v5 Big Map (1902): hide dead System Match, align 4 buttons at (-270, -90, +90, +270)
                if (ctrl.BigpvpBtn_moba != null) ctrl.BigpvpBtn_moba.SetActive(false);
                SetBtnPosAndLabel(ctrl.BigPvcBtn_5, -270f, "人机对战");
                SetBtnPosAndLabel(ctrl.BigTeamBtn_moba, -90f, "离线自定义");
                SetBtnPosAndLabel(ctrl.BigpvpBtn_createTeam, 90f, "创建房间");
                SetBtnPosAndLabel(ctrl.BigpvpBtn_reqTeam, 270f, "加入房间");

                // 5v5 Small Map (1901): hide dead System Match, align 4 buttons at (-270, -90, +90, +270)
                if (ctrl.pvpBtn_moba != null) ctrl.pvpBtn_moba.SetActive(false);
                SetBtnPosAndLabel(ctrl.PvcBtn_5, -270f, "人机对战");
                SetBtnPosAndLabel(ctrl.TeamBtn_moba, -90f, "离线自定义");
                SetBtnPosAndLabel(ctrl.pvpBtn_createTeam, 90f, "创建房间");
                SetBtnPosAndLabel(ctrl.pvpBtn_reqTeam, 270f, "加入房间");

                SetBtnLabelOnly(ctrl.clone_t, "人机对战");
                SetBtnLabelOnly(ctrl.clone_p, "离线自定义");
                SetBtnLabelOnly(ctrl.clone_createTeam, "创建房间");
                SetBtnLabelOnly(ctrl.clone_reqTeam, "加入房间");

                SetBtnLabelOnly(ctrl.unlimt_t, "人机对战");
                SetBtnLabelOnly(ctrl.unlimt_p, "离线自定义");
                SetBtnLabelOnly(ctrl.unlimt_createTeam, "创建房间");
                SetBtnLabelOnly(ctrl.unlimt_reqTeam, "加入房间");

                // 3v3 & 1v1: align 4 buttons at (-270, -90, +90, +270) and add 4th "加入房间" button
                SetBtnPosAndLabel(ctrl.pvEBtn_3, -270f, "人机对战");
                SetBtnPosAndLabel(ctrl.pvpBtn_3, -90f, "离线自定义");
                SetBtnPosAndLabel(ctrl.TeamBtn_3, 90f, "创建房间");
                EnsureJoinRoomLobbyButton(ctrl.TeamBtn_3, "WemobaJoinRoomBtn_3v3", 270f);

                SetBtnPosAndLabel(ctrl.pvEBtn_1, -270f, "人机对战");
                SetBtnPosAndLabel(ctrl.pvpBtn_1, -90f, "离线自定义");
                SetBtnPosAndLabel(ctrl.TeamBtn_1, 90f, "创建房间");
                EnsureJoinRoomLobbyButton(ctrl.TeamBtn_1, "WemobaJoinRoomBtn_1v1", 270f);
            }
            catch
            {
            }
        }

        private static void EnsureJoinRoomLobbyButton(GameObject templateBtn, string cloneName, float targetX)
        {
            if (templateBtn == null || templateBtn.transform == null || templateBtn.transform.parent == null) return;
            Transform parent = templateBtn.transform.parent;
            Transform existing = parent.Find(cloneName);
            GameObject btnGo = (existing != null) ? existing.gameObject : null;
            if (btnGo == null)
            {
                // Use NGUITools.AddChild so NGUI panel/layer/local transform inherit cleanly without +179px world-Y drift!
                btnGo = NGUITools.AddChild(parent.gameObject, templateBtn);
                if (btnGo == null) return;
                btnGo.name = cloneName;
                UIButton uiBtn = btnGo.GetComponent(typeof(UIButton)) as UIButton;
                if (uiBtn != null && uiBtn.onClick != null) uiBtn.onClick.Clear();
            }
            btnGo.SetActive(true);
            Vector3 tp = templateBtn.transform.localPosition;
            btnGo.transform.localScale = templateBtn.transform.localScale;
            btnGo.transform.localPosition = new Vector3(targetX, tp.y, tp.z);
            SetBtnLabelOnly(btnGo, "加入房间");
            UIEventListener.Get(btnGo).onClick = new UIEventListener.VoidDelegate(OnLobbyJoinRoomClicked);
            btnGo.BroadcastMessage("ParentHasChanged", SendMessageOptions.DontRequireReceiver);
        }

        private static void OnLobbyJoinRoomClicked(GameObject go)
        {
            WemobaLanNativeRoomUI.OpenNativeJoinRoomDialog();
        }

        private static void SetBtnPosAndLabel(GameObject btn, float targetX, string label)
        {
            if (btn == null) return;
            Vector3 p = btn.transform.localPosition;
            btn.transform.localPosition = new Vector3(targetX, p.y, p.z);
            SetBtnLabelOnly(btn, label);
        }

        private static void SetBtnLabelOnly(GameObject btn, string label)
        {
            if (btn == null) return;
            UILabel lbl = btn.GetComponentInChildren(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                lbl.text = label;
            }
        }

        public static bool EnterFromLobby(int mapId, int pvpModeInt)
        {
            if (WemobaLanNativeRoomUI.BlockRoomSwitch()) return true;
            try
            {
                // Enforce strict 3-state mutual exclusion before opening offline custom room
                LanHooks.EnsureOfflineModeClean();
                try
                {
                    GodxRankedLocal.ranked = false;
                }
                catch
                {
                }

                _originPvpModeInt = pvpModeInt;
                _originEntryFun = (pvpModeInt >= 5) ? (UIEntryFun)84 : (UIEntryFun)6;

                int newTeamSize = ResolveTeamSizeForMap(mapId);
                bool sizeChanged = (!_initializedDefaults || newTeamSize != _teamSize);
                _mapId = mapId;
                _teamSize = newTeamSize;

                if (sizeChanged)
                {
                    ApplyDefaultSoloChallengeSlots();
                    _initializedDefaults = true;
                }
                else
                {
                    NormalizeSlotsForTeamSize();
                }

                IsActive = true;
                IsPickingHero = false;
                IsInBattle = false;
                _moveSelfMode = false;
                _slotHeadSigMap.Clear();

                ConfigureBattleGlobalsForRoom();
                OpenTeamPanelUI();
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaOfflineCustom] EnterFromLobby error: " + ex);
                ResetAllState(true);
                return false;
            }
        }

        private static int ResolveTeamSizeForMap(int mapId)
        {
            if (mapId == 1) return 1;
            if (mapId == 3) return 3;
            return 5;
        }

        internal static void CacheMatchType(int mapId)
        {
            if (RoleInfoCache.PlayerBattleInfo != null && RoleInfoCache.PlayerBattleInfo.stPVPInfo != null)
                RoleInfoCache.PlayerBattleInfo.stPVPInfo.iMatchType = ResolveMatchTypeIntForMap(mapId);
        }

        private static int ResolveMatchTypeIntForMap(int mapId)
        {
            if (WemobaSurrenderAndModeRules.IsAramMap(mapId)) return 7;
            if (mapId == 1914) return 8;
            if (mapId == 1913) return 9;
            return 0;
        }

        private static int ResolveRealMapIdForBattle(int uiMapId)
        {
            return (uiMapId == 3) ? 1 : uiMapId;
        }

        private static void ConfigureBattleGlobalsForRoom()
        {
            WemobaLanSession.EnsureNonZeroPvp5v5CountForTalentUI();
            MainlandPlayType pt = (MainlandPlayType)((_teamSize == 1) ? 5 : ((_teamSize == 3) ? 7 : 11));
            int realMapId = ResolveRealMapIdForBattle(_mapId);
            int matchTypeInt = ResolveMatchTypeIntForMap(_mapId);
            MobaGameType.mainLandType = pt;
            MobaGameType.gameType = (GameType)0;
            BattleServerLogicCtrl.Default = true;
            BattleServerLogicCtrl.iMapID = realMapId;
            BattleServerLogicCtrl.matchType = (MATCH_TYPE)matchTypeInt;
            CacheMatchType(_mapId);
            ChapterDataCache.CurEnterMainlandID = WemobaSurrenderAndModeRules.StageId(_mapId);

            // Populate safe teamInfoData so PVPTeamPanelCtrl.InitPanel() initializes mapIcon/curTeam without null guards failing
            CSTeamInfoNotify info = new CSTeamInfoNotify();
            info.ullTeamID = 999999UL;
            info.iMapID = realMapId;
            info.iType = 9;
            info.bIsRoom = 1;
            info.iMatchType = matchTypeInt;
            info.astMember = new TeamMember[10];
            BattleServerLogicCtrl.teamInfoData = info;
        }

        private static void OpenTeamPanelUI()
        {
            WemobaLanNativeRoomUI.HideUnderlyingLobbyPanelsBeforeRoomPublic();
            if (UIEntryMgr.Instance != null)
            {
                // UIEntryFun.PVPTEAM_ENTRY = 0x1d (29), NOT 0x28 (HEROADDEXP_ENTRY)!
                UIEntryMgr.Instance.Entry((UIEntryFun)0x1d, null);
                WemobaLanNativeRoomUI.EnsureNonNullCurrentEntryLogicPublic((UIEntryFun)0x1d);
            }
            WemobaLanNativeRoomUI.BroadcastRegBackImpPublic(_roomBackCallback);
            if (_activeTeamPanel != null)
            {
                RefreshTeamPanel(_activeTeamPanel);
            }
        }

        public static void RefreshActiveTeamPanelIfOpen()
        {
            if (IsActive && _activeTeamPanel != null)
            {
                RefreshTeamPanel(_activeTeamPanel);
            }
        }

        private static void ApplyDefaultSoloChallengeSlots()
        {
            for (int i = 0; i < 10; i++)
            {
                _slotState[i] = 0;
                _slotBotAvatarHero[i] = 0;
            }
            _playerUiSlot = 0;
            _slotState[0] = 1;
            for (int i = 0; i < _teamSize; i++)
            {
                _slotState[5 + i] = 2;
                _slotBotAvatarHero[5 + i] = PickDistinctAvatarHero(5 + i);
            }
            _presetIdx = 0;
        }

        private static void NormalizeSlotsForTeamSize()
        {
            // Keep player in bounds
            int sideBase = (_playerUiSlot < 5) ? 0 : 5;
            int localIdx = _playerUiSlot - sideBase;
            if (localIdx >= _teamSize)
            {
                _slotState[_playerUiSlot] = 0;
                _playerUiSlot = sideBase;
            }
            for (int s = 0; s < 10; s++)
            {
                int idx = (s < 5) ? s : (s - 5);
                if (idx >= _teamSize)
                {
                    _slotState[s] = 0;
                    _slotBotAvatarHero[s] = 0;
                }
                else if (_slotState[s] == 1 && s != _playerUiSlot)
                {
                    _slotState[s] = 0;
                }
            }
            _slotState[_playerUiSlot] = 1;
            _slotBotAvatarHero[_playerUiSlot] = 0;

            // Ensure at least 1 enemy bot exists
            if (CountEnemyBots() == 0)
            {
                int oppBase = (PlayerTeam == 1) ? 5 : 0;
                _slotState[oppBase] = 2;
                _slotBotAvatarHero[oppBase] = PickDistinctAvatarHero(oppBase);
            }
        }

        private static int PickDistinctAvatarHero(int targetSlot)
        {
            int seed = (targetSlot * 7 + _mapId + Environment.TickCount) & 0x7FFFFFFF;
            for (int attempt = 0; attempt < _avatarPool.Length; attempt++)
            {
                int cand = _avatarPool[(seed + attempt) % _avatarPool.Length];
                bool used = false;
                for (int s = 0; s < 10; s++)
                {
                    if (s != targetSlot && _slotState[s] == 2 && _slotBotAvatarHero[s] == cand)
                    {
                        used = true;
                        break;
                    }
                }
                if (!used) return cand;
            }
            return _avatarPool[targetSlot % _avatarPool.Length];
        }

        private static int CountSideTotal(int team)
        {
            int b = (team == 1) ? 0 : 5;
            int count = 0;
            for (int i = 0; i < _teamSize; i++)
            {
                if (_slotState[b + i] != 0) count++;
            }
            return count;
        }

        private static int CountEnemyBots()
        {
            int oppTeam = (PlayerTeam == 1) ? 2 : 1;
            return CountSideTotal(oppTeam);
        }

        // ---------------- Room Panel Rendering & Native Right Deck ----------------

        public static void RefreshTeamPanel(PVPTeamPanelCtrl panel)
        {
            if (panel == null || !IsActive)
            {
                return;
            }
            _activeTeamPanel = panel;
            if (panel.chatSender != null)
            {
                Transform field = panel.chatSender.transform.Find("InputField");
                if (field != null) WemobaSpeechToText.AttachRoom(field.GetComponent(typeof(UIInput)) as UIInput, false);
            }
            Transform lobby = panel.transform.Find("WemobaHideRoom");
            if (lobby != null) lobby.gameObject.SetActive(false);
            if (!IsPickingHero && !IsInBattle)
            {
                WemobaLanNativeRoomUI.BroadcastRegBackImpPublic(_roomBackCallback);
            }

            try
            {
                WemobaLanNativeRoomUI.EnsureRoomBackdropAndCleanForegroundPublic(panel);
                WemobaLanNativeRoomUI.ClearTeamPanelDragStatePublic(panel);
                WemobaLanNativeRoomUI.ApplyTeamPanelLayoutAndTypography(panel);

                if (panel.titleTxt != null)
                {
                    panel.titleTxt.text = string.Empty;
                    panel.titleTxt.gameObject.SetActive(false);
                }

                int blueCnt = CountSideTotal(1);
                int redCnt = CountSideTotal(2);

                if (panel.playerId != null)
                {
                    panel.playerId.gameObject.SetActive(true);
                    panel.playerId.text = "[fbc932]离线自定义房间[-]  " + GetModeShortName(_mapId) +
                        "  (" + blueCnt + "v" + redCnt + " · " + GetDifficultyShortName() + ")";
                }

                if (panel.mapTxt != null)
                {
                    panel.mapTxt.text = GetModeShortName(_mapId) + " [" + GetDifficultyShortName() + "]";
                }

                if (panel.enterTxt != null)
                {
                    panel.enterTxt.text = "开始选人";
                }

                EnsureOfflineCustomDeck(panel);
                RefreshOfflineCustomDeckLabels(blueCnt, redCnt);

                PVPTeamCtrl roomTeam = panel.curTeam;
                if (panel.playerList != null && panel.playerList.Count > 3 && panel.playerList[3] != null)
                {
                    for (int k = 0; k < panel.playerList.Count; k++)
                    {
                        if (panel.playerList[k] != null && panel.playerList[k].gameObject != null)
                        {
                            bool wantActive = (k == 3);
                            if (panel.playerList[k].gameObject.activeSelf != wantActive)
                            {
                                panel.playerList[k].gameObject.SetActive(wantActive);
                            }
                        }
                    }
                    roomTeam = panel.playerList[3];
                    panel.curTeam = roomTeam;
                }
                if (roomTeam == null || roomTeam.playerList == null)
                {
                    return;
                }

                _slotClickMap.Clear();
                string localPlayerName = GetLocalPlayerDisplayName();
                string localLvStr = GetLocalLevelString();
                string diffTag = GetDifficultyShortName();

                for (int uiPos = 0; uiPos < roomTeam.playerList.Count && uiPos < 10; uiPos++)
                {
                    PVPPlayerItem item = roomTeam.playerList[uiPos];
                    if (item == null) continue;

                    item.postion = (byte)uiPos;
                    item.astMember = null;
                    item.simRole = null;
                    WemobaLanNativeRoomUI.UnbindItemDragGhostPublic(item.darg);
                    if (item.callingTag != null) item.callingTag.SetActive(false);

                    int localIdxInSide = (uiPos < 5) ? uiPos : (uiPos - 5);
                    bool slotActiveForMode = (localIdxInSide < _teamSize);
                    if (roomTeam.palyerContain != null && uiPos < roomTeam.palyerContain.Count && roomTeam.palyerContain[uiPos] != null)
                    {
                        roomTeam.palyerContain[uiPos].SetActive(slotActiveForMode);
                    }
                    item.gameObject.SetActive(slotActiveForMode);
                    if (!slotActiveForMode) continue;

                    int st = _slotState[uiPos];
                    bool isBlueSlot = (uiPos < 5);

                    if (st == 1)
                    {
                        // Human player slot
                        if (item.noPlayerObj != null) item.noPlayerObj.SetActive(false);
                        if (item.playerObj != null)
                        {
                            item.playerObj.SetActive(true);
                            BindSlotClick(item.playerObj, uiPos);
                        }
                        if (item.closeBtn != null) item.closeBtn.SetActive(false);
                        if (item.hostTxt != null) item.hostTxt.gameObject.SetActive(true);
                        if (item.nameTxt != null)
                        {
                            item.nameTxt.text = _moveSelfMode
                                ? ("[00ff99]" + localPlayerName + " [点目标格移位][-]")
                                : ("[fbc932]" + localPlayerName + (isBlueSlot ? " (蓝方)" : " (红方)") + "[-]");
                        }
                        ApplySlotHead(item.playerHead, uiPos, true, 0, localLvStr);
                    }
                    else if (st == 2)
                    {
                        // AI bot slot
                        if (item.noPlayerObj != null) item.noPlayerObj.SetActive(false);
                        if (item.playerObj != null)
                        {
                            item.playerObj.SetActive(true);
                            BindSlotClick(item.playerObj, uiPos);
                        }
                        if (item.closeBtn != null)
                        {
                            item.closeBtn.SetActive(true);
                            UIEventListener closeEv = UIEventListener.Get(item.closeBtn);
                            if (closeEv != null)
                            {
                                closeEv.onClick = _slotClickDelegate;
                            }
                            _slotClickMap[item.closeBtn] = uiPos;
                        }
                        if (item.hostTxt != null) item.hostTxt.gameObject.SetActive(false);
                        int botNum = localIdxInSide + 1;
                        if (item.nameTxt != null)
                        {
                            string prefix = isBlueSlot ? "蓝方人机#" : "红方人机#";
                            item.nameTxt.text = _moveSelfMode
                                ? (prefix + botNum + " [00ff99](点此换位)[-]")
                                : (prefix + botNum + " [" + diffTag + "]");
                        }
                        int avatarHero = _slotBotAvatarHero[uiPos];
                        if (avatarHero <= 0)
                        {
                            avatarHero = PickDistinctAvatarHero(uiPos);
                            _slotBotAvatarHero[uiPos] = avatarHero;
                        }
                        ApplySlotHead(item.playerHead, uiPos, false, avatarHero, "30");
                    }
                    else
                    {
                        // Empty slot
                        if (item.playerObj != null) item.playerObj.SetActive(false);
                        if (item.closeBtn != null) item.closeBtn.SetActive(false);
                        if (item.hostTxt != null) item.hostTxt.gameObject.SetActive(false);
                        if (item.noPlayerObj != null)
                        {
                            item.noPlayerObj.SetActive(true);
                            BindSlotClick(item.noPlayerObj, uiPos);
                        }
                        if (item.nameTxt != null)
                        {
                            item.nameTxt.text = _moveSelfMode
                                ? "[00ff99]空位 · 点此移自己[-]"
                                : "空位 · 点击+人机";
                        }
                        _slotHeadSigMap.Remove(uiPos);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaOfflineCustom] RefreshTeamPanel warning: " + ex);
            }
        }

        private static void BindSlotClick(GameObject targetGo, int uiPos)
        {
            if (targetGo == null) return;
            Collider col = targetGo.GetComponent(typeof(Collider)) as Collider;
            if (col == null)
            {
                BoxCollider bc = targetGo.AddComponent(typeof(BoxCollider)) as BoxCollider;
                if (bc != null)
                {
                    bc.size = new Vector3(110f, 150f, 2f);
                }
            }
            else
            {
                col.enabled = true;
            }
            UIEventListener ev = UIEventListener.Get(targetGo);
            if (ev != null)
            {
                ev.onClick = _slotClickDelegate;
            }
            _slotClickMap[targetGo] = uiPos;
        }

        private static void ApplySlotHead(PlayerHeadCtrl headCtrl, int uiPos, bool isHuman, int avatarHeroId, string lvStr)
        {
            if (headCtrl == null) return;
            try
            {
                ulong sig = isHuman ? 0xAABB0001UL : (0xCCDD0000UL | (ulong)(uint)avatarHeroId);
                ulong prev;
                if (!_slotHeadSigMap.TryGetValue(uiPos, out prev) || prev != sig)
                {
                    _slotHeadSigMap[uiPos] = sig;
                    if (isHuman)
                    {
                        headCtrl.UpdatePlayerHeadByOpenID(RoleInfoCache.playerID);
                    }
                    else
                    {
                        PlayerHeadCtrl.PlayerHead ph = new PlayerHeadCtrl.PlayerHead();
                        ph.roleID = 900000UL + (ulong)(uint)uiPos;
                        ph.name = "人机#" + (uiPos + 1);
                        ph.vipLevel = 0u;
                        ph.level = 30u;
                        ph.logoFrameID = 0;
                        ph.headUrl = string.Empty;
                        IdTypeItem logo = new IdTypeItem();
                        logo.bType = 2; // HeroHead
                        logo.wID = (ushort)avatarHeroId;
                        ph.stLogoID = logo;
                        headCtrl.UpdatePlayerHead(ph);
                        if (headCtrl.qqPrivilege != null) headCtrl.qqPrivilege.gameObject.SetActive(false);
                        if (headCtrl.vipLv != null)
                        {
                            headCtrl.vipLv.text = string.Empty;
                            headCtrl.vipLv.gameObject.SetActive(false);
                        }
                    }
                }
                if (headCtrl.LVTxt != null)
                {
                    headCtrl.LVTxt.text = lvStr;
                }
            }
            catch
            {
            }
        }

        private static int _deckScreenW, _deckScreenH;

        private static void EnsureOfflineCustomDeck(PVPTeamPanelCtrl panel)
        {
            if (panel == null) return;
            _deckScreenW = Screen.width;
            _deckScreenH = Screen.height;
            Transform sidebar = panel.transform.Find("Left_logic/info/myfriend");
            if (sidebar == null) return;
            // The friend roots are toggled as a unit. Leave child visibility to native roster refreshes.
            SaveAndHideRightWidget(panel.acvBtn);
            if (!WemobaLanNativeRoomUI.FriendsCollapsed)
            {
                if (_deckRoot != null) _deckRoot.SetActive(false);
                return;
            }

            if (_deckRoot != null && _deckOwnerPanel == panel)
            {
                _deckRoot.transform.localPosition = sidebar.localPosition;
                if (!_deckRoot.activeSelf) _deckRoot.SetActive(true);
                return;
            }

            if (_deckRoot != null)
            {
                UnityEngine.Object.Destroy(_deckRoot);
                _deckRoot = null;
            }
            _deckOwnerPanel = panel;

            _deckRoot = new GameObject("__WemobaOfflineCustomDeck__");
            _deckRoot.layer = sidebar.gameObject.layer;
            _deckRoot.transform.parent = sidebar.parent;
            _deckRoot.transform.localPosition = sidebar.localPosition;
            _deckRoot.transform.localRotation = Quaternion.identity;
            _deckRoot.transform.localScale = Vector3.one;

            _deckHeaderLabel = CloneDeckLabel(panel, "HeaderLabel", new Vector3(0f, 212f, 0f), 20, 236);
            _deckModeLabel = CloneDeckButton(panel, "BtnCycleMode", new Vector3(0f, 148f, 0f), OnDeckCycleMode);
            _deckPresetLabel = CloneDeckButton(panel, "BtnPreset", new Vector3(0f, 84f, 0f), OnDeckCyclePreset);
            _deckSideLabel = CloneDeckButton(panel, "BtnSwitchSide", new Vector3(0f, 20f, 0f), OnDeckSwitchSide);

            _deckDiffLabel = CloneDeckButton(panel, "BtnDifficulty", new Vector3(0f, -64f, 0f), OnDeckCycleDifficulty);
            _deckBossLabel = CloneDeckButton(panel, "BtnBossMult", new Vector3(0f, -128f, 0f), OnDeckCycleBossMult);
            _deckSandboxLabel = CloneDeckButton(panel, "BtnSandboxToggle", new Vector3(0f, -192f, 0f), OnDeckToggleSandbox);
            _deckHintLabel = CloneDeckLabel(panel, "HintLabel", new Vector3(0f, -258f, 0f), 16, 240);
        }

        private static void SaveAndHideRightWidget(GameObject go)
        {
            if (go == null) return;
            if (!_savedRightSidebarStates.ContainsKey(go))
            {
                _savedRightSidebarStates[go] = go.activeSelf;
            }
            if (go.activeSelf)
            {
                go.SetActive(false);
            }
        }

        private static void RestoreRightSidebarAndHideDeck()
        {
            try
            {
                if (_deckRoot != null)
                {
                    _deckRoot.SetActive(false);
                }
                foreach (KeyValuePair<GameObject, bool> kv in _savedRightSidebarStates)
                {
                    if (kv.Key != null)
                    {
                        kv.Key.SetActive(kv.Value);
                    }
                }
                _savedRightSidebarStates.Clear();
            }
            catch
            {
            }
        }

        private static UILabel CloneDeckLabel(PVPTeamPanelCtrl panel, string name, Vector3 pos, int fontSize, int width)
        {
            if (panel.mapTxt == null || _deckRoot == null) return null;
            GameObject go = NGUITools.AddChild(_deckRoot, panel.mapTxt.gameObject);
            if (go == null) return null;
            go.name = name;
            go.transform.localPosition = pos;
            go.transform.localScale = Vector3.one;
            UILabel lbl = go.GetComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                lbl.maxLineCount = 0;
                lbl.color = Color.white;
                lbl.fontSize = fontSize;
                lbl.width = width;
                lbl.height = 56;
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                lbl.alignment = NGUIText.Alignment.Center;
                lbl.depth = 30;
            }
            return lbl;
        }

        private static UILabel CloneDeckButton(PVPTeamPanelCtrl panel, string name, Vector3 pos, UIEventListener.VoidDelegate onClick)
        {
            if (panel.acvBtn == null || _deckRoot == null) return null;
            GameObject go = NGUITools.AddChild(_deckRoot, panel.acvBtn);
            if (go == null) return null;
            go.name = name;
            go.SetActive(true);
            go.transform.localPosition = pos;
            go.transform.localScale = Vector3.one;
            UISprite background = go.GetComponent(typeof(UISprite)) as UISprite;
            if (background != null)
            {
                background.width = 184;
                NGUITools.UpdateWidgetCollider(go);
            }

            Collider col = go.GetComponent(typeof(Collider)) as Collider;
            if (col != null) col.enabled = true;
            UIButton uiBtn = go.GetComponent(typeof(UIButton)) as UIButton;
            if (uiBtn != null && uiBtn.onClick != null) uiBtn.onClick.Clear();
            UIEventListener ev = UIEventListener.Get(go);
            if (ev != null) ev.onClick = onClick;

            UILabel lbl = go.GetComponentInChildren(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                lbl.fontSize = 20;
                lbl.width = 156;
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
            }
            go.BroadcastMessage("ParentHasChanged", SendMessageOptions.DontRequireReceiver);
            return lbl;
        }

        private static void RefreshOfflineCustomDeckLabels(int blueCnt, int redCnt)
        {
            if (_deckHeaderLabel != null)
            {
                _deckHeaderLabel.text = "[fbc932]离线自定义[-]\n蓝方 " + blueCnt + " 人  VS  红方 " + redCnt + " 人";
            }
            if (_deckPresetLabel != null)
            {
                _deckPresetLabel.text = "阵容  " + GetCurrentPresetLabel();
            }
            if (_deckDiffLabel != null)
            {
                _deckDiffLabel.text = "AI 难度  " + (_difficultyLvl <= 0 ? "普通" : (_difficultyLvl == 1 ? "困难" : "噩梦"));
            }
            if (_deckSideLabel != null)
            {
                _deckSideLabel.text = (PlayerTeam == 1) ? "换到红方" : "换到蓝方";
            }
            if (_deckModeLabel != null)
            {
                _deckModeLabel.text = GetModeShortName(_mapId);
            }
            if (_deckBossLabel != null)
            {
                _deckBossLabel.text = "敌方强度 " + EnemyBossMultiplierPct + "%";
            }
            if (_deckSandboxLabel != null)
            {
                _deckSandboxLabel.text = WemobaPracticeSandbox.IsSandboxSession ? "[66ff88]沙盒模式  开[-]" : "沙盒模式  关";
            }
            if (_deckHintLabel != null)
            {
                _deckHintLabel.text = _moveSelfMode
                    ? "[00ff99]点目标位置换位[-]\n再点自己取消"
                    : "点空位加人机，点×移除\n点自己卡片可自由换位";
            }
        }

        // ---------------- Room Interactive Actions ----------------

        private static void OnSlotClicked(GameObject go)
        {
            if (!IsActive || go == null) return;
            int uiPos;
            if (!_slotClickMap.TryGetValue(go, out uiPos))
            {
                return;
            }
            HandleSlotInteraction(uiPos, false);
        }

        public static bool InterceptPlayerItemClose(PVPPlayerItem item)
        {
            if (!IsActive || item == null) return false;
            int uiPos = (int)item.postion;
            if (uiPos >= 0 && uiPos < 10 && _slotState[uiPos] == 2)
            {
                _slotState[uiPos] = 0;
                _slotBotAvatarHero[uiPos] = 0;
                _slotHeadSigMap.Remove(uiPos);
                if (_activeTeamPanel != null) RefreshTeamPanel(_activeTeamPanel);
            }
            return true;
        }

        private static void HandleSlotInteraction(int uiPos, bool forceRemoveOnly)
        {
            if (uiPos < 0 || uiPos >= 10) return;
            int localIdx = (uiPos < 5) ? uiPos : (uiPos - 5);
            if (localIdx >= _teamSize) return;

            int st = _slotState[uiPos];
            if (forceRemoveOnly)
            {
                if (st == 2)
                {
                    _slotState[uiPos] = 0;
                    _slotBotAvatarHero[uiPos] = 0;
                    _slotHeadSigMap.Remove(uiPos);
                }
            }
            else if (_moveSelfMode)
            {
                if (uiPos == _playerUiSlot)
                {
                    _moveSelfMode = false;
                }
                else if (st == 0)
                {
                    _slotState[_playerUiSlot] = 0;
                    _slotState[uiPos] = 1;
                    _slotHeadSigMap.Remove(_playerUiSlot);
                    _slotHeadSigMap.Remove(uiPos);
                    _playerUiSlot = uiPos;
                    _moveSelfMode = false;
                }
                else if (st == 2)
                {
                    int swappedAvatar = _slotBotAvatarHero[uiPos];
                    _slotState[_playerUiSlot] = 2;
                    _slotBotAvatarHero[_playerUiSlot] = (swappedAvatar > 0) ? swappedAvatar : PickDistinctAvatarHero(_playerUiSlot);
                    _slotState[uiPos] = 1;
                    _slotBotAvatarHero[uiPos] = 0;
                    _slotHeadSigMap.Remove(_playerUiSlot);
                    _slotHeadSigMap.Remove(uiPos);
                    _playerUiSlot = uiPos;
                    _moveSelfMode = false;
                }
            }
            else
            {
                if (st == 1)
                {
                    _moveSelfMode = true;
                }
                else if (st == 0)
                {
                    _slotState[uiPos] = 2;
                    _slotBotAvatarHero[uiPos] = PickDistinctAvatarHero(uiPos);
                    _slotHeadSigMap.Remove(uiPos);
                }
                else if (st == 2)
                {
                    _slotState[uiPos] = 0;
                    _slotBotAvatarHero[uiPos] = 0;
                    _slotHeadSigMap.Remove(uiPos);
                }
            }

            if (_activeTeamPanel != null) RefreshTeamPanel(_activeTeamPanel);
        }

        public static bool HandleTeamPanelAuxBtn()
        {
            if (!IsActive) return false;
            OnDeckCycleMode(null);
            return true;
        }

        private static void OnDeckCyclePreset(GameObject go)
        {
            if (!IsActive) return;
            _moveSelfMode = false;
            int mySideBase = (PlayerTeam == 1) ? 0 : 5;
            int oppSideBase = (PlayerTeam == 1) ? 5 : 0;

            int myTarget = 1;
            int oppTarget = _teamSize;
            if (_teamSize == 5)
            {
                _presetIdx = (_presetIdx + 1) % 5;
                if (_presetIdx == 0) { myTarget = 1; oppTarget = 5; }
                else if (_presetIdx == 1) { myTarget = 2; oppTarget = 5; }
                else if (_presetIdx == 2) { myTarget = 3; oppTarget = 5; }
                else if (_presetIdx == 3) { myTarget = 5; oppTarget = 5; }
                else { myTarget = 1; oppTarget = 1; }
            }
            else if (_teamSize == 3)
            {
                _presetIdx = (_presetIdx + 1) % 3;
                if (_presetIdx == 0) { myTarget = 1; oppTarget = 3; }
                else if (_presetIdx == 1) { myTarget = 2; oppTarget = 3; }
                else { myTarget = 3; oppTarget = 3; }
            }
            else
            {
                _presetIdx = 0;
                myTarget = 1;
                oppTarget = 1;
            }

            for (int i = 0; i < 10; i++)
            {
                _slotState[i] = 0;
                _slotBotAvatarHero[i] = 0;
            }
            _playerUiSlot = mySideBase;
            _slotState[_playerUiSlot] = 1;
            for (int i = 1; i < myTarget && i < _teamSize; i++)
            {
                _slotState[mySideBase + i] = 2;
                _slotBotAvatarHero[mySideBase + i] = PickDistinctAvatarHero(mySideBase + i);
            }
            for (int j = 0; j < oppTarget && j < _teamSize; j++)
            {
                _slotState[oppSideBase + j] = 2;
                _slotBotAvatarHero[oppSideBase + j] = PickDistinctAvatarHero(oppSideBase + j);
            }
            _slotHeadSigMap.Clear();
            if (_activeTeamPanel != null) RefreshTeamPanel(_activeTeamPanel);
        }

        private static void OnDeckCycleDifficulty(GameObject go)
        {
            if (!IsActive) return;
            _difficultyLvl = (_difficultyLvl + 1) % 3;
            if (_activeTeamPanel != null) RefreshTeamPanel(_activeTeamPanel);
        }

        private static void OnDeckSwitchSide(GameObject go)
        {
            if (!IsActive) return;
            _moveSelfMode = false;
            int oldBase = (PlayerTeam == 1) ? 0 : 5;
            int newBase = (PlayerTeam == 1) ? 5 : 0;

            // Find an empty slot on target side, else swap with newBase
            int targetSlot = -1;
            for (int i = 0; i < _teamSize; i++)
            {
                if (_slotState[newBase + i] == 0)
                {
                    targetSlot = newBase + i;
                    break;
                }
            }
            if (targetSlot < 0) targetSlot = newBase;

            int displaced = _slotState[targetSlot];
            int displacedAvatar = _slotBotAvatarHero[targetSlot];

            _slotState[_playerUiSlot] = (displaced == 2) ? 2 : 0;
            _slotBotAvatarHero[_playerUiSlot] = (displaced == 2) ? displacedAvatar : 0;
            _slotState[targetSlot] = 1;
            _slotBotAvatarHero[targetSlot] = 0;
            _playerUiSlot = targetSlot;

            // Guarantee old side has at least 1 enemy bot
            int oldSideCnt = 0;
            for (int i = 0; i < _teamSize; i++)
            {
                if (_slotState[oldBase + i] != 0) oldSideCnt++;
            }
            if (oldSideCnt == 0)
            {
                _slotState[oldBase] = 2;
                _slotBotAvatarHero[oldBase] = PickDistinctAvatarHero(oldBase);
            }

            _slotHeadSigMap.Clear();
            if (_activeTeamPanel != null) RefreshTeamPanel(_activeTeamPanel);
        }

        private static void OnDeckCycleMode(GameObject go)
        {
            if (!IsActive) return;
            int[] cycle = new int[] { 1902, 1901, 3, 1, 1908, 1915, 1913, 1914 };
            int idx = 0;
            for (int i = 0; i < cycle.Length; i++)
            {
                if (cycle[i] == _mapId)
                {
                    idx = (i + 1) % cycle.Length;
                    break;
                }
            }
            _mapId = cycle[idx];
            _teamSize = ResolveTeamSizeForMap(_mapId);
            NormalizeSlotsForTeamSize();
            ConfigureBattleGlobalsForRoom();
            _slotHeadSigMap.Clear();
            if (_activeTeamPanel != null) RefreshTeamPanel(_activeTeamPanel);
        }

        private static void OnDeckCycleBossMult(GameObject go)
        {
            if (!IsActive) return;
            CycleBossMultiplier();
            if (_activeTeamPanel != null) RefreshTeamPanel(_activeTeamPanel);
        }

        private static void OnDeckToggleSandbox(GameObject go)
        {
            if (!IsActive) return;
            WemobaPracticeSandbox.IsSandboxSession = !WemobaPracticeSandbox.IsSandboxSession;
            if (_activeTeamPanel != null) RefreshTeamPanel(_activeTeamPanel);
        }

        // ---------------- Room Exit & Start 3D Hero Select ----------------

        private static void OnRoomBackClicked()
        {
            if (!IsActive) return;
            ExitRoomToOriginLobby();
        }

        public static bool InterceptSendTeamQuit()
        {
            if (!IsActive) return false;
            ExitRoomToOriginLobby();
            return true;
        }

        public static bool InterceptSendTeamChgPos(byte newPos1)
        {
            if (!IsActive) return false;
            int uiPos = (int)newPos1 - 1;
            if (uiPos >= 0 && uiPos < 10)
            {
                HandleSlotInteraction(uiPos, false);
            }
            return true;
        }

        public static void ExitRoomToOriginLobby()
        {
            UIEntryFun targetEntry = _originEntryFun;
            int targetMode = _originPvpModeInt;
            WemobaLanNativeRoomUI.ClearTeamPanelDragStatePublic(_activeTeamPanel);
            ResetAllState(true);
            _postExitVerifyDeadline = Time.realtimeSinceStartup + 0.5f;
            WemobaLanNativeRoomUI.BroadcastRegBackImpPublic(null);
            WemobaLanNativeRoomUI.BroadcastDisableBack(false);
            UIEntryMgr entries = UIEntryMgr.Instance;
            // PVTHeroSelectEntryLogic inherits the flag-only Hide(). Exit
            // closes UI_PVPHeroSelect and Money, and pops the selection entry.
            if (entries.IsStackContainLogic(UIEntryFun.PVT_HEROSELECT)) entries.Exit(UIEntryFun.PVT_HEROSELECT);
            entries.Exit(UIEntryFun.PVPTEAM_ENTRY);
            BattleServerLogicCtrl.Default = false;
            BattleServerLogicCtrl.teamInfoData = null;
            entries.CurrentEntryLogic = null;
            WemobaLanNativeRoomUI.EnsureUiBgBackdropHostAlivePublic();
            PVPSystemCtrl.PVPMODE_TYPE mode = (PVPSystemCtrl.PVPMODE_TYPE)targetMode;
            BattleServerLogicCtrl.pvpModeTypeForJumpEntry = mode;
            entries.Entry(targetEntry, mode);
            WemobaLanNativeRoomUI.EnsureNonNullCurrentEntryLogicPublic(targetEntry);
            WemobaLanNativeRoomUI.SyncPvpSystemPanelToOriginPublic(targetEntry, targetMode);
        }

        public static bool HandleTeamPanelStartMatch(PVPTeamPanelCtrl panel)
        {
            if (!IsActive) return false;
            if (CountEnemyBots() < 1)
            {
                WemobaLanNativeRoomUI.ShowToast("敌方至少需要 1 名人机才能开局！请点击对面空位添加人机", 2.4f);
                return true;
            }

            try
            {
                int myCount = CountSideTotal(PlayerTeam);
                int enemyCount = CountEnemyBots();
                if (myCount < 1) myCount = 1;

                ConfigureBattleGlobalsForRoom();
                BattleServerLogicCtrl.myTeam = new int[myCount];
                BattleServerLogicCtrl.enemyTeam = new int[enemyCount];

                int skillCap = (myCount > 5) ? myCount : 5;
                int enSkillCap = (enemyCount > 5) ? enemyCount : 5;
                BattleServerLogicCtrl.stTeamASkill = WemobaLanNativeRoomUI.CreateSafeTeamRoleSkill(skillCap);
                BattleServerLogicCtrl.stTeamBSkill = WemobaLanNativeRoomUI.CreateSafeTeamRoleSkill(enSkillCap);

                if (WemobaSurrenderAndModeRules.IsAramMap(_mapId)) InitAram();
                IsPickingHero = true;
                RestoreRightSidebarAndHideDeck();

                if (UIEntryMgr.Instance != null)
                {
                    UIEntryMgr.Instance.Hide();
                    UIEntryMgr.Instance.Entry((UIEntryFun)0x29, null);
                    WemobaLanNativeRoomUI.EnsureNonNullCurrentEntryLogicPublic((UIEntryFun)0x29);
                    WemobaLanNativeRoomUI.BroadcastRegBackImpPublic(_heroSelectBackCallback);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaOfflineCustom] HandleTeamPanelStartMatch error: " + ex);
                IsPickingHero = false;
                WemobaLanNativeRoomUI.ShowToast("进入选人失败");
            }
            return true;
        }

        // ---------------- Native 3D Hero Select -> Launch Battle ----------------

        private static void OnHeroSelectBackClicked()
        {
            if (!IsActive || !IsPickingHero) return;
            IsPickingHero = false;
            _activeHeroSelectPanel = null;
            // Let BackCtrl finish reading CurrentEntryLogic before popping it.
            _pendingHeroSelectExit = true;
        }

        private static int _aramHero, _diceLeft, _diceGranted;
        private static readonly List<int> _aramDraw = new List<int>();
        private static readonly List<RoomSnapshotData.BenchHero> _bench = new List<RoomSnapshotData.BenchHero>();

        private static void InitAram()
        {
            _bench.Clear();
            _aramDraw.Clear();
            List<HeroChoiceInfo> catalog = WemobaLanDetRandom.GetValidHeroCatalog();
            for (int i = 0; i < catalog.Count; i++)
            {
                int hero = catalog[i].HeroId;
                bool pinned = false;
                for (int j = 0; j < _slotState.Length; j++)
                    if (_slotState[j] == 2 && _slotBotAvatarHero[j] == hero) pinned = true;
                if (!pinned) _aramDraw.Add(hero);
            }
            // Only draw in the offline lobby, before creating the battle.
            System.Random random = new System.Random();
            _diceLeft = _diceGranted = random.Next(1, 3);
            for (int i = 0; i <= _diceGranted; i++)
            {
                int j = random.Next(i, _aramDraw.Count);
                int temp = _aramDraw[i];
                _aramDraw[i] = _aramDraw[j];
                _aramDraw[j] = temp;
            }
            _aramHero = _aramDraw[0];
        }

        private static void ShowAram()
        {
            WemobaLanAramBenchUI.Show(_activeHeroSelectPanel, true, _aramHero, 0,
                _diceLeft, _diceGranted, _bench.ToArray());
        }

        internal static void ChangeAramHero(int hero)
        {
            if (!IsActive || !IsPickingHero || !WemobaSurrenderAndModeRules.IsAramMap(_mapId)) return;
            if (hero == 0)
            {
                if (_diceLeft == 0) return;
                _diceLeft--;
                hero = _aramDraw[_diceGranted - _diceLeft];
            }
            else
            {
                int i = 0;
                while (i < _bench.Count && _bench[i].HeroId != hero) i++;
                if (i == _bench.Count) return;
                _bench.RemoveAt(i);
            }
            RoomSnapshotData.BenchHero old = new RoomSnapshotData.BenchHero();
            old.HeroId = _aramHero;
            _bench.Add(old);
            _aramHero = hero;
            ShowAram();
        }

        public static void OnHeroSelectShown(PVPHeroSelectCtrl ctrl)
        {
            if (!IsActive || !IsPickingHero || ctrl == null) return;
            _activeHeroSelectPanel = ctrl;
            if (ctrl.backBtn != null) ctrl.backBtn.SetActive(true);
            if (WemobaSurrenderAndModeRules.IsAramMap(_mapId)) ShowAram();
            WemobaLanNativeRoomUI.BroadcastDisableBack(false);
            WemobaLanNativeRoomUI.BroadcastRegBackImpPublic(_heroSelectBackCallback);
            try
            {
                // Hide vanilla 2-level difficulty toggles so room's 3-level difficulty is never overwritten
                if (ctrl.boxRJ != null) ctrl.boxRJ.SetActive(false);
                if (ctrl.ToggleNormal != null) ctrl.ToggleNormal.gameObject.SetActive(false);
                if (ctrl.ToggleDiffic != null) ctrl.ToggleDiffic.gameObject.SetActive(false);
                if (ctrl.timeTxt != null)
                {
                    int myCount = CountSideTotal(PlayerTeam);
                    int enemyCount = CountEnemyBots();
                    ctrl.timeTxt.text = myCount + "v" + enemyCount;
                }
                WemobaLanNativeRoomUI.EnsureHeroSelectBackBtnAboveSkinList(ctrl);
            }
            catch
            {
            }
        }

        public static void OnHeroSelectHidden(PVPHeroSelectCtrl ctrl)
        {
            if (IsActive && IsPickingHero && _activeHeroSelectPanel == ctrl)
            {
                _activeHeroSelectPanel = null;
                // Native Back() can pop the entry without invoking our callback.
                UIEntryLogic current = UIEntryMgr.Instance.CurrentEntryLogic;
                if (current != null && current.EntryFun == UIEntryFun.PVT_HEROSELECT)
                    OnHeroSelectBackClicked();
                else
                {
                    IsPickingHero = false;
                    _pendingHeroSelectExit = false;
                    WemobaLanNativeRoomUI.BroadcastRegBackImpPublic(
                        current != null && current.EntryFun == UIEntryFun.PVPTEAM_ENTRY ? _roomBackCallback : null);
                }
            }
        }

        public static bool HandleHeroSelectConfirm(PVPHeroSelectCtrl ctrl)
        {
            if (!IsActive || !IsPickingHero || ctrl == null) return false;
            if (ctrl.heroModel == null || ctrl.heroModel.heroId == 0)
            {
                return true;
            }

            try
            {
                int playerHeroId = ctrl.heroModel.heroId;
                uint playerSkinId = ctrl.heroModel.heroSkin;
                int myCount = CountSideTotal(PlayerTeam);
                int enemyCount = CountEnemyBots();
                if (myCount < 1) myCount = 1;
                if (enemyCount < 1) enemyCount = 1;

                int[] myIds = new int[myCount];
                int[] enIds = new int[enemyCount];
                PopulateFinalMatchHeroIds(playerHeroId, myIds, enIds);

                BattleServerLogicCtrl.myTeam = myIds;
                BattleServerLogicCtrl.enemyTeam = enIds;

                MBHeroData[] myLineup = new MBHeroData[myIds.Length];
                for (int i = 0; i < myIds.Length; i++)
                {
                    HeroDataCS hd = new HeroDataCS();
                    hd.wID = (ushort)myIds[i];
                    hd.dwUsingSkin = (i == 0) ? playerSkinId : 0u;
                    myLineup[i] = MBHeroData.CreateHeroDataBySeverData(hd);
                }

                MBHeroData[] enemyLineup = new MBHeroData[enIds.Length];
                for (int j = 0; j < enIds.Length; j++)
                {
                    HeroDataCS hd = new HeroDataCS();
                    hd.wID = (ushort)enIds[j];
                    hd.dwUsingSkin = 0u;
                    enemyLineup[j] = MBHeroData.CreateHeroDataBySeverData(hd);
                }

                // Always call GodxBotRoster.Begin(myLineup, enemyLineup) so index 0 is human player
                // and loading screen cards (SelectCard(i, false) / SelectCard(j, true)) align 1:1.
                GodxBotRoster.Begin(myLineup, enemyLineup);

                // Pass physical (Blue, Red) order to InitLocalTeam
                MBHeroData[] blueLineup = (PlayerTeam == 1) ? myLineup : enemyLineup;
                MBHeroData[] redLineup = (PlayerTeam == 1) ? enemyLineup : myLineup;

                GameContext gc = CoreEntry.gameContext;
                gc.InitLocalTeam(blueLineup, redLineup);
                if (PlayerTeam == 2)
                {
                    gc.SetOwnerPlayerID(playerHeroId);
                    gc.battleTeamType = BattleTeamType.TeamType_Red;
                }
                else
                {
                    gc.battleTeamType = BattleTeamType.TeamType_Blue;
                }

                // Dynamic 3-lane seek paths when either side has < 5 heroes on 3-lane 5v5 maps
                if (_teamSize == 5 && !WemobaSurrenderAndModeRules.IsAramMap(_mapId))
                {
                    gc.blueHeroSeekPath = (blueLineup.Length < 5) ? new int[] { 7, 6, 1, 7, 6 } : null;
                    gc.redHeroSeekPath = (redLineup.Length < 5) ? new int[] { 8, 3, 4, 8, 3 } : null;
                }
                else
                {
                    gc.blueHeroSeekPath = null;
                    gc.redHeroSeekPath = null;
                }

                if (ctrl.stoneCtrl != null)
                {
                    ctrl.stoneCtrl.SaveHeroUseShceme(playerHeroId);
                    LoadingArtwork.FlushGemPreferences();
                }

                gc.InitMap(WemobaSurrenderAndModeRules.StageId(ResolveRealMapIdForBattle(_mapId)));
                BattleServerLogicCtrl.iMapID = ResolveRealMapIdForBattle(_mapId);
                AIBattleSetting.SetBevAI_LVL(GetSelectedBevAiLvl());
                // P0 FIX: must reset Default=false before battle so BattlePvcMobaResultEvaluator never indexes empty defaultPlayers or mutates GameType.PVP
                BattleServerLogicCtrl.Default = false;
                GodxRankedLocal.ranked = false;
                CacheMatchType(_mapId);
                GodxRankedLocal.StartBattle();

                // Transition state: Active -> InBattle
                IsActive = false;
                IsPickingHero = false;
                IsInBattle = true;
                _activeHeroSelectPanel = null;
                _activeTeamPanel = null;

                CoreEntry.transActionMgr.ChangeScene(SceneType.MobaEntry, "MobaEntry", false);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaOfflineCustom] HandleHeroSelectConfirm error: " + ex);
                WemobaLanNativeRoomUI.ShowToast("启动离线自定义对局失败");
                return true;
            }
        }

        private static void PopulateFinalMatchHeroIds(int playerHeroId, int[] myIds, int[] enIds)
        {
            // Clone mode (1914): entire side shares one hero
            if (_mapId == 1914)
            {
                for (int i = 0; i < myIds.Length; i++) myIds[i] = playerHeroId;
                int enemyCloneHero = PickRandomPlayableHero(playerHeroId, null, 0);
                for (int j = 0; j < enIds.Length; j++) enIds[j] = enemyCloneHero;
                return;
            }

            // Honor pinned room slot hero avatars so what the host sees in-room spawns in battle
            myIds[0] = playerHeroId;
            int myStart = (PlayerTeam == 1) ? 0 : 5;
            int enStart = (PlayerTeam == 1) ? 5 : 0;
            int myWrite = 1;
            for (int s = 0; s < _teamSize && myWrite < myIds.Length; s++)
            {
                int slot = myStart + s;
                if (_slotState[slot] == 2)
                {
                    int pinned = _slotBotAvatarHero[slot];
                    bool dup = false;
                    for (int k = 0; k < myWrite; k++) { if (myIds[k] == pinned) { dup = true; break; } }
                    myIds[myWrite] = (pinned > 0 && !dup) ? pinned : PickRandomPlayableHero(0, myIds, myWrite);
                    myWrite++;
                }
            }
            for (; myWrite < myIds.Length; myWrite++)
            {
                myIds[myWrite] = PickRandomPlayableHero(0, myIds, myWrite);
            }

            int enWrite = 0;
            for (int s = 0; s < _teamSize && enWrite < enIds.Length; s++)
            {
                int slot = enStart + s;
                if (_slotState[slot] == 2)
                {
                    int pinned = _slotBotAvatarHero[slot];
                    bool dup = false;
                    for (int k = 0; k < enWrite; k++) { if (enIds[k] == pinned) { dup = true; break; } }
                    enIds[enWrite] = (pinned > 0 && !dup) ? pinned : PickRandomPlayableHero(0, enIds, enWrite);
                    enWrite++;
                }
            }
            for (; enWrite < enIds.Length; enWrite++)
            {
                enIds[enWrite] = PickRandomPlayableHero(0, enIds, enWrite);
            }
        }

        private static int PickRandomPlayableHero(int avoidHero, int[] usedArr, int usedCount)
        {
            List<HeroChoiceInfo> catalog = WemobaLanDetRandom.GetValidHeroCatalog();
            int poolCount = (catalog != null && catalog.Count > 0) ? catalog.Count : _avatarPool.Length;
            int seed = (Environment.TickCount ^ (usedCount * 131)) & 0x7FFFFFFF;
            for (int attempt = 0; attempt < poolCount; attempt++)
            {
                int idx = (seed + attempt * 7) % poolCount;
                int cand = (catalog != null && catalog.Count > 0) ? catalog[idx].HeroId : _avatarPool[idx];
                if (cand == avoidHero) continue;
                bool dup = false;
                if (usedArr != null)
                {
                    for (int k = 0; k < usedCount; k++)
                    {
                        if (usedArr[k] == cand) { dup = true; break; }
                    }
                }
                if (!dup) return cand;
            }
            return 22;
        }

        // ---------------- Loading Screen, Red-Team GodxBotRoster & In-Battle Overrides ----------------

        public static void OnPvcLoadingInit(PVCLoadingCtrl ctrl)
        {
            if (!IsInBattle || ctrl == null) return;
            try
            {
                int myLen = (BattleServerLogicCtrl.myTeam != null) ? BattleServerLogicCtrl.myTeam.Length : 1;
                int enLen = (BattleServerLogicCtrl.enemyTeam != null) ? BattleServerLogicCtrl.enemyTeam.Length : 1;
                if (myLen > 1 || enLen > 1)
                {
                    if (ctrl.pvc1 != null) ctrl.pvc1.SetActive(false);
                    if (ctrl.pvc3 != null) ctrl.pvc3.SetActive(true);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Sentinel -2 means fall through to vanilla GodxBotRoster.ActorSlot.
        /// When playing on Red team in Offline Custom Room, remap Red[0] -> -1 (human),
        /// Red[1..R-1] -> 1..R-1, Blue[0..B-1] -> R..R+B-1.
        /// </summary>
        public static int OverrideGodxBotActorSlot(BattleActor actor)
        {
            if (!IsInBattle || PlayerTeam != 2)
            {
                return -2;
            }
            if (GodxBotRoster.names == null || actor == null || actor.ActorType != 0 || actor.Team == null)
            {
                return -1;
            }
            int idx = actor.Team.QueryHeroIndex(actor.ActorId);
            if (idx < 0) return -1;
            int slot;
            if (actor.Team.m_TeamType == BattleTeamType.TeamType_Red)
            {
                if (idx == 0) return -1; // Human player on Red team
                slot = idx;
            }
            else
            {
                slot = GodxBotRoster.allies + idx;
            }
            return (slot > 0 && slot < GodxBotRoster.names.Length) ? slot : -1;
        }

        public static void FillFullStatistics(PvpPlayerStatistic row, int money, int damage, int taken, int heroDamage, int heroTaken)
        {
            if (row.bStaticsNum2 < 23) row.bStaticsNum2 = 23;
            row.iMoney = row.StatisticData2[5] = money;
            row.StatisticData[5] = (ushort)Math.Min(65535, money);
            row.StatisticData[11] = (ushort)Math.Min(65535, damage);
            row.StatisticData[12] = (ushort)Math.Min(65535, taken);
            row.StatisticData2[11] = damage;
            row.StatisticData2[12] = taken;
            row.StatisticData2[21] = heroDamage;
            row.StatisticData2[22] = heroTaken;
        }

        public static bool OverrideGodxBotResult(PvpBattleStatistic stats)
        {
            if (!IsInBattle || PlayerTeam != 2)
            {
                return false;
            }
            if (GodxBotRoster.names == null || stats == null || stats.astCampStatistic == null)
            {
                return true;
            }
            for (int i = 0; i < stats.iCampNum; i++)
            {
                PvpCampStatistic camp = stats.astCampStatistic[i];
                if (camp == null || camp.aszRoleName == null) continue;
                bool isBlueEnemyCamp = (camp.iCampID == 1);
                int startJ = isBlueEnemyCamp ? 0 : 1; // Skip Red[0] (human player)
                for (int j = startJ; j < camp.iNameNum; j++)
                {
                    int slot = isBlueEnemyCamp ? (GodxBotRoster.allies + j) : j;
                    if (slot > 0 && slot < GodxBotRoster.names.Length)
                    {
                        if (GodxBotRoster.players != null && camp.astPlayerStatistic != null && j < camp.astPlayerStatistic.Length)
                        {
                            GodxBotRoster.players[slot] = camp.astPlayerStatistic[j];
                        }
                        byte[] bytes = Encoding.UTF8.GetBytes(GodxBotRoster.names[slot]);
                        byte[] dst = camp.aszRoleName[j];
                        if (dst != null && bytes.Length <= dst.Length)
                        {
                            Array.Clear(dst, 0, dst.Length);
                            Array.Copy(bytes, dst, bytes.Length);
                        }
                    }
                }
            }
            // P1 FIX: astCampStatistic[0] is Red (iCampID==2) and [1] is Blue (iCampID==1) in BattlePvcMobaResultEvaluator!
            // Match strictly by iCampID so Red-side human player gets RoleInfoCache.playerID & real name.
            if (PlayerTeam == 2 && stats.astCampStatistic != null)
            {
                for (int ci = 0; ci < stats.iCampNum && ci < stats.astCampStatistic.Length; ci++)
                {
                    PvpCampStatistic c = stats.astCampStatistic[ci];
                    if (c == null || c.astPlayerStatistic == null || c.astPlayerStatistic.Length == 0) continue;
                    if (c.iCampID == 1)
                    {
                        c.astPlayerStatistic[0].ullRoleID = 0UL;
                    }
                    else if (c.iCampID == 2)
                    {
                        c.astPlayerStatistic[0].ullRoleID = RoleInfoCache.playerID;
                        if (c.aszRoleName != null && c.aszRoleName.Length > 0 && c.aszRoleName[0] != null &&
                            RoleInfoCache.playerBase != null && RoleInfoCache.playerBase.szName != null)
                        {
                            byte[] srcName = RoleInfoCache.playerBase.szName;
                            int copyLen = (srcName.Length < c.aszRoleName[0].Length) ? srcName.Length : c.aszRoleName[0].Length;
                            Array.Clear(c.aszRoleName[0], 0, c.aszRoleName[0].Length);
                            Array.Copy(srcName, c.aszRoleName[0], copyLen);
                        }
                    }
                }
            }
            return true;
        }

        // Choice 1A: Optional Boss Raid stat multiplier (100% fair by default; 150/200% only when user explicitly enables)
        public static int EnemyBossMultiplierPct = 100;

        public static void CycleBossMultiplier()
        {
            if (EnemyBossMultiplierPct < 150) EnemyBossMultiplierPct = 150;
            else if (EnemyBossMultiplierPct < 200) EnemyBossMultiplierPct = 200;
            else EnemyBossMultiplierPct = 100;
        }

        public static void ApplyBossRaidMultiplierIfEnabled(BattleHero hero)
        {
            if (!IsInBattle || WemobaLanSession.IsOnlineGame || EnemyBossMultiplierPct <= 100) return;
            if (hero == null || hero.actorInfo == null || hero.actorInfo.attrib == null || hero.Team == null) return;
            int enemyTeamType = (PlayerTeam == 1) ? 2 : 1;
            if ((int)hero.Team.m_TeamType != enemyTeamType) return;
            int mult = EnemyBossMultiplierPct;
            int maxHp = hero.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
            int atk = hero.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_ATK);
            int mag = hero.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC);
            if (maxHp > 0)
            {
                int newMaxHp = (int)(((long)maxHp * (long)mult) / 100L);
                hero.actorInfo.attrib.SetAttrValue(AttrType.EN_ATTR_MAX_HP, newMaxHp);
                hero.actorInfo.attrib.SetAttrValue(AttrType.EN_ATTR_HP, newMaxHp);
            }
            if (atk > 0) hero.actorInfo.attrib.SetAttrValue(AttrType.EN_ATTR_ATK, (int)(((long)atk * (long)mult) / 100L));
            if (mag > 0) hero.actorInfo.attrib.SetAttrValue(AttrType.EN_ATTR_MAGIC, (int)(((long)mag * (long)mult) / 100L));
        }

        // ---------------- Formatting Helpers ----------------

        private static string GetModeShortName(int mapId)
        {
            if (mapId == 1) return "1v1单挑峡谷";
            if (mapId == 3) return "3v3乱斗峡谷";
            if (mapId == 1901) return "5v5标准小图";
            if (mapId == 1915) return "5v5无限乱斗";
            if (mapId == 1908) return "5v5大乱斗";
            if (mapId == 1913) return "5v5无限火力";
            if (mapId == 1914) return "5v5克隆作战";
            return "5v5超神大图";
        }

        private static string GetDifficultyShortName()
        {
            if (_difficultyLvl <= 0) return "普通AI";
            if (_difficultyLvl == 1) return "困难SmartAI";
            if (EnemyBossMultiplierPct >= 200) return "噩梦200%绝境";
            if (EnemyBossMultiplierPct >= 150) return "噩梦150%魔王";
            return "噩梦零作弊";
        }

        private static string GetCurrentPresetLabel()
        {
            if (_teamSize == 1) return "1v1";
            if (_teamSize == 3)
            {
                if (_presetIdx == 0) return "1v3";
                if (_presetIdx == 1) return "2v3";
                return "3v3";
            }
            if (_presetIdx == 0) return "1v5";
            if (_presetIdx == 1) return "2v5";
            if (_presetIdx == 2) return "3v5";
            if (_presetIdx == 3) return "5v5";
            return "1v1";
        }

        private static string GetLocalPlayerDisplayName()
        {
            try
            {
                if (!string.IsNullOrEmpty(WemobaLanSession.Nickname))
                {
                    return WemobaLanSession.Nickname;
                }
            }
            catch
            {
            }
            return "我";
        }

        private static string GetLocalLevelString()
        {
            try
            {
                ulong lv = RoleInfoCache.PlayerRoleLevel;
                if (lv > 0UL && lv <= 999UL) return lv.ToString();
            }
            catch
            {
            }
            return "30";
        }
    }
}
