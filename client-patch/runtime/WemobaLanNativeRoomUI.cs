using System;
using System.Collections.Generic;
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
    /// v2 Native NGUI Room Driver:
    /// Drives the game's original custom room panel (PVPTeamPanelCtrl / PVPType01),
    /// original join-room / create-secret input popup (PVPRoomTipsCtrl / PVPRoomTips),
    /// and original 3D hero & skin selection stage (PVPHeroSelectCtrl).
    /// Zero custom floating lobby windows, zero GUI.matrix, zero server IP/domain exposure.
    /// </summary>
    public static class WemobaLanNativeRoomUI
    {
        public static PVPTeamPanelCtrl ActiveTeamPanel = null;
        public static PVPHeroSelectCtrl ActiveHeroSelectPanel = null;
        public static bool WaitingForCreateSecret = false;

        private static PVPRoomTipsCtrl _activeRoomTips = null;

        // Saved return destination so exiting PVPTeamPanelCtrl restores the exact PVPSystemCtrl page & card
        private static UIEntryFun _originEntryFun = (UIEntryFun)6; // UIEntryFun.PVP_BATTLE_ENTRY = 6
        private static int _originPvpModeInt = 3;                  // PVPMODE_TYPE_big5v5 = 3
        private static bool _hasCapturedOriginForSession = false;
        private static float _postExitVerifyDeadline = 0f;

        private static readonly Dictionary<GameObject, int> _emptySlotUiPosMap = new Dictionary<GameObject, int>();
        private static readonly Dictionary<GameObject, int> _kickBtnServerSlotMap = new Dictionary<GameObject, int>();
        private static readonly Dictionary<int, ulong> _slotHeadSignatureMap = new Dictionary<int, ulong>();
        private static readonly Dictionary<int, Vector3> _roomOrigLocalPosMap = new Dictionary<int, Vector3>();
        private static readonly Dictionary<int, int> _roomOrigWidgetWidthMap = new Dictionary<int, int>();
        private static int _lastTeamLayoutPanelId = 0;
        private static int _lastTeamLayoutScreenW = 0;
        private static int _lastTeamLayoutScreenH = 0;
        private static int _teamLayoutReassertFrames = 0;
        private static float _nextPingRefreshTime = 0f;
        private static int _lastObserved3DHeroId = 0;
        private static int _lastObserved3DSkinId = -1;
        private static float _next3DPickBroadcastTime = 0f;
        private static float _nextHeroForbidRefreshTime = 0f;
        private static int _lockedHeroId;
        private static int _roomStateSeq;
        private static int _lockRequestedSeq;
        private static bool _awaitingUnlockEcho;
        private static int _unlockFromHeroId;
        private static string _lastObservedHostPlayerId = "";
        private static float _lastConflictAutoSelectTime = -10f;

        private static readonly Dictionary<int, bool> _teammateGrayedIconIds = new Dictionary<int, bool>();
        private static readonly UIEventListener.VoidDelegate _onlineHeroIconClickDelegate = new UIEventListener.VoidDelegate(OnOnlineHeroIconClicked);

        // Zero-MethodSpec reflection bridge for Messenger.Broadcast<T>(...)
        private static bool _regBackMethodProbed = false;
        private static MethodInfo _closedRegBackBroadcast = null;
        private static MethodInfo _closedBoolBroadcast = null;
        private static readonly EventDelegate.Callback _roomBackCallback = new EventDelegate.Callback(OnNativeRoomBackClicked);
        private static readonly EventDelegate.Callback _heroSelectBackCallback = new EventDelegate.Callback(OnNativeHeroSelectBackClicked);

        // ---------------- Native System Toast & Top-Left BackCtrl Registration ----------------

        internal static bool HotfixOutdated;
        internal const string HotfixHint = "发现新热更新，请完全退出并重启游戏自动更新后再联机";

        internal static void ShowHotfixOutdated()
        {
            HotfixOutdated = true;
            WemobaLanSession.StatusMessage = HotfixHint;
            ShowToast(HotfixHint, 5f);
            LanHooks.EnsureCleanLobbyWorldChatNotice(null);
        }

        public static void ShowToast(string msg, float duration = 1.8f)
        {
            if (string.IsNullOrEmpty(msg)) return;
            try
            {
                TipsMgr.ShowSysTips(msg, null, string.Empty, duration);
            }
            catch
            {
                Debug.Log("[WemobaLan] " + msg);
            }
        }

        internal static void BroadcastRegBackImpPublic(EventDelegate.Callback cb)
        {
            BroadcastRegBackImp(cb);
        }

        internal static void EnsureNonNullCurrentEntryLogicPublic(UIEntryFun fallbackFun)
        {
            EnsureNonNullCurrentEntryLogic(fallbackFun);
        }

        internal static void HideUnderlyingLobbyPanelsBeforeRoomPublic()
        {
            HideUnderlyingLobbyPanelsBeforeRoom();
        }

        internal static void EnsureUiBgBackdropHostAlivePublic()
        {
            EnsureUiBgBackdropHostAlive();
        }

        internal static void EnsureRoomBackdropAndCleanForegroundPublic(PVPTeamPanelCtrl panel)
        {
            EnsureRoomBackdropAndCleanForeground(panel);
        }

        internal static void ClearTeamPanelDragStatePublic(PVPTeamPanelCtrl panel)
        {
            ClearTeamPanelDragState(panel);
        }

        internal static void UnbindItemDragGhostPublic(GameObject dragGo)
        {
            UnbindItemDragGhost(dragGo);
        }

        internal static void SyncPvpSystemPanelToOriginPublic(UIEntryFun entryFun, int pvpModeInt)
        {
            _originEntryFun = entryFun;
            _originPvpModeInt = pvpModeInt;
            SyncPvpSystemPanelToOrigin();
        }

        private static void BroadcastRegBackImp(EventDelegate.Callback cb)
        {
            try
            {
                if (!_regBackMethodProbed)
                {
                    _regBackMethodProbed = true;
                    MethodInfo[] methods = typeof(Messenger).GetMethods(BindingFlags.Public | BindingFlags.Static);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo mi = methods[i];
                        if (mi.Name == "Broadcast" && mi.IsGenericMethodDefinition &&
                            mi.GetGenericArguments().Length == 1 && mi.GetParameters().Length == 2)
                        {
                            _closedRegBackBroadcast = mi.MakeGenericMethod(new Type[] { typeof(EventDelegate.Callback) });
                            _closedBoolBroadcast = mi.MakeGenericMethod(new Type[] { typeof(bool) });
                            break;
                        }
                    }
                }
                if (_closedRegBackBroadcast != null)
                {
                    _closedRegBackBroadcast.Invoke(null, new object[] { "UI_RegBackImp", cb });
                }
            }
            catch
            {
            }
        }

        internal static void BroadcastDisableBack(bool disabled)
        {
            try
            {
                if (!_regBackMethodProbed)
                {
                    BroadcastRegBackImp(null);
                }
                if (_closedBoolBroadcast != null)
                {
                    _closedBoolBroadcast.Invoke(null, new object[] { "UI_DisableBack", disabled });
                }
            }
            catch
            {
            }
        }

        private static void EnsureNonNullCurrentEntryLogic(UIEntryFun fallbackFun)
        {
            try
            {
                if (UIEntryMgr.Instance != null && UIEntryMgr.Instance.CurrentEntryLogic == null)
                {
                    UIEntryLogic fallback = UIEntryMgr.Instance.GetEntryLogic(fallbackFun);
                    if (fallback != null)
                    {
                        UIEntryMgr.Instance.CurrentEntryLogic = fallback;
                    }
                }
            }
            catch
            {
            }
        }

        private static void OnNativeRoomBackClicked()
        {
            if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame)
            {
                BroadcastRegBackImp(null);
                return;
            }
            if (HandleHeroSelectBackOut()) return;
            WemobaLanSession.RequestLeaveRoom();
            ExitRoomToOriginLobby();
        }

        private static void OnNativeHeroSelectBackClicked()
        {
            if (HandleHeroSelectBackOut()) return;
            BroadcastRegBackImp(null);
            BackCtrl.Back();
        }

        private static bool SelectionLocked
        {
            get
            {
                return WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame &&
                    WemobaLanSession.PickingHeroViaNativeUI && !WemobaOfflineCustomRoom.IsActive;
            }
        }

        internal static bool HandleHeroSelectBackOut()
        {
            if (!SelectionLocked) return false;
            ShowToast("联机选人阶段不可退出");
            return true;
        }

        private static GameObject _hiddenSelectBack;
        private static bool _reopenHeroSelect;

        private static void HideSelectionExitControls(PVPHeroSelectCtrl ctrl)
        {
            if (!SelectionLocked) return;
            if (ctrl != null && ctrl.backBtn != null && ctrl.backBtn.activeSelf)
            {
                _hiddenSelectBack = ctrl.backBtn;
                ctrl.backBtn.SetActive(false);
            }
        }

        private static void RestoreSelectionBar()
        {
            Messenger.RemoveListener("Event_NotifyRefreshTalentSkillFromData", OnTalentSkillConfirmed);
            if (_hiddenSelectBack != null) _hiddenSelectBack.SetActive(true);
            _hiddenSelectBack = null;
            _reopenHeroSelect = false;
        }

        // ---------------- 1. PVPSystemCtrl Entry Takeover & Exact Origin Tracking ----------------

        public static void ResolveModeFromSystemCtrl(PVPSystemCtrl ctrl, out string mode, out int mapId)
        {
            mode = "5v5";
            mapId = 1902;
            if (ctrl == null) return;
            try
            {
                int cur = (int)ctrl.GetCurPVPMode();
                switch (cur)
                {
                    case 0: // PVPMODE_TYPE_1v1
                        mode = "1v1";
                        mapId = 1;
                        break;
                    case 1: // PVPMODE_TYPE_3v3
                        mode = "3v3";
                        mapId = WemobaLanDetRandom.ResolveCanonicalMapId("3v3", 1);
                        break;
                    case 2: // PVPMODE_TYPE_5v5 (Classic Small 5v5)
                        mode = "5v5";
                        mapId = 1901;
                        break;
                    case 5: // PVPMODE_TYPE_RANDOM_PVP (1908 ARAM)
                        mode = "5v5";
                        mapId = 1908;
                        break;
                    case 6: // PVPMODE_TYPE_CLONE (1914 Clone)
                        mode = "5v5";
                        mapId = 1914;
                        break;
                    case 7: // PVPMODE_TYPE_UNLIMITED (1913 URF)
                        mode = "5v5";
                        mapId = 1913;
                        break;
                    default: // PVPMODE_TYPE_big5v5 (3)
                        mode = "5v5";
                        mapId = 1902;
                        break;
                }
            }
            catch
            {
            }
        }

        private static bool CaptureVisibleLobbyOrigin()
        {
            bool captured = false;
            try
            {
                if (UIEntryMgr.Instance != null && UIEntryMgr.Instance.CurrentEntryLogic != null)
                {
                    UIEntryFun curFun = UIEntryMgr.Instance.CurrentEntryLogic.EntryFun;
                    if ((int)curFun == 6 || (int)curFun == 84)
                    {
                        _originEntryFun = curFun;
                        captured = true;
                    }
                }

                if (UIManager.Instance != null)
                {
                    GameObject pvpGo = UIManager.Instance.GetInterface("PVPSelectPanel");
                    if (pvpGo != null && pvpGo.activeInHierarchy)
                    {
                        PVPSystemCtrl pvpSys = pvpGo.GetComponent(typeof(PVPSystemCtrl)) as PVPSystemCtrl;
                        if (pvpSys != null)
                        {
                            pvpSys.sendflag = false;
                            int curMode = (int)pvpSys.GetCurPVPMode();
                            if (curMode >= 0 && curMode <= 7)
                            {
                                _originPvpModeInt = curMode;
                                _originEntryFun = (curMode >= 5) ? (UIEntryFun)84 : (UIEntryFun)6;
                                captured = true;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            if (captured)
            {
                _hasCapturedOriginForSession = true;
            }
            return captured;
        }

        private static void RecordCurrentLobbyOrigin(string mode, int mapId)
        {
            try
            {
                if (UIEntryMgr.Instance != null && UIEntryMgr.Instance.CurrentEntryLogic != null)
                {
                    UIEntryFun curFun = UIEntryMgr.Instance.CurrentEntryLogic.EntryFun;
                    // PVP_BATTLE_ENTRY = 6, FUNMODE_ENTRY = 84
                    if ((int)curFun == 6 || (int)curFun == 84)
                    {
                        _originEntryFun = curFun;
                    }
                }

                if (UIManager.Instance != null)
                {
                    GameObject pvpGo = UIManager.Instance.GetInterface("PVPSelectPanel");
                    if (pvpGo != null)
                    {
                        PVPSystemCtrl pvpSys = pvpGo.GetComponent(typeof(PVPSystemCtrl)) as PVPSystemCtrl;
                        if (pvpSys != null)
                        {
                            pvpSys.sendflag = false;
                        }
                    }
                }
            }
            catch
            {
            }

            if (mode == "1v1")
            {
                _originEntryFun = (UIEntryFun)6;
                _originPvpModeInt = 0;
            }
            else if (mode == "3v3")
            {
                _originEntryFun = (UIEntryFun)6;
                _originPvpModeInt = 1;
            }
            else if (mapId == 1901)
            {
                _originEntryFun = (UIEntryFun)6;
                _originPvpModeInt = 2;
            }
            else if (WemobaSurrenderAndModeRules.IsAramMap(mapId))
            {
                _originEntryFun = (UIEntryFun)84;
                _originPvpModeInt = 5;
            }
            else if (mapId == 1914)
            {
                _originEntryFun = (UIEntryFun)84;
                _originPvpModeInt = 6;
            }
            else if (mapId == 1913)
            {
                _originEntryFun = (UIEntryFun)84;
                _originPvpModeInt = 7;
            }
            else
            {
                _originEntryFun = (UIEntryFun)6;
                _originPvpModeInt = 3;
            }
            _hasCapturedOriginForSession = true;
        }

        internal static void EnsureInfiniteBrawlButton(GameObject template)
        {
            Transform parent = template.transform.parent;
            if (parent.Find("WemobaInfiniteBrawl") != null) return;
            GameObject button = NGUITools.AddChild(parent.gameObject, template);
            button.name = "WemobaInfiniteBrawl";
            button.transform.localScale = template.transform.localScale;
            button.transform.localPosition = new Vector3(160f, 0f, 0f);
            button.SetActive(true);
            UIButton native = button.GetComponent(typeof(UIButton)) as UIButton;
            if (native != null) native.onClick.Clear();
            UILabel label = (UILabel)button.GetComponentInChildren(typeof(UILabel));
            label.fontSize = 20;
            label.text = "5v5无限乱斗";
            UIEventListener.Get(button).onClick = CreateInfiniteBrawl;
        }

        private static void CreateInfiniteBrawl(GameObject button)
        {
            LanHooks.EnsureBootstrap();
            StartCreateRoomFlow("5v5", 1915);
        }

        internal static void ConfigureRankedRoom(QualifyingSystemCtrl ctrl)
        {
            // OnShow has already wired the native map toggles and both single buttons.
            ctrl.qualifyInfoCtrl.dateTimeDesc.text = "联机排位 · 5V5 官方规则";
            BindRankedCreate(ctrl.singleSmallBtn, CreateSmallRanked);
            BindRankedCreate(ctrl.singleBigBtn, CreateBigRanked);
        }

        private static void BindRankedCreate(GameObject button, UIEventListener.VoidDelegate create)
        {
            Component[] labels = button.GetComponentsInChildren(typeof(UILabel), true);
            for (int i = 0; i < labels.Length; ++i)
            {
                UILabel label = (UILabel)labels[i];
                if (label.text == "单人匹配") label.text = "创建房间";
            }
            UIEventListener.Get(button).onClick = create;
        }

        private static void CreateSmallRanked(GameObject button)
        {
            LanHooks.EnsureBootstrap();
            StartCreateRoomFlow("5v5", 1901, true);
        }

        private static void CreateBigRanked(GameObject button)
        {
            LanHooks.EnsureBootstrap();
            StartCreateRoomFlow("5v5", 1902, true);
        }

        public static void StartCreateRoomFlow(string mode, int mapId, bool ranked = false)
        {
            if (BlockRoomSwitch()) return;
            WemobaOfflineCustomRoom.ResetAllState(true);
            WaitingForCreateSecret = false;
            _postExitVerifyDeadline = 0f;
            RecordCurrentLobbyOrigin(mode, mapId);
            if (ranked) _originEntryFun = UIEntryFun.QUALIFYING_ENTRY;
            WemobaLanSession.RequestCreateRoom(mode, mapId, ranked);
        }

        public static void OpenNativeJoinRoomDialog()
        {
            if (BlockRoomSwitch()) return;
            WemobaOfflineCustomRoom.ResetAllState(true);
            WaitingForCreateSecret = false;
            _postExitVerifyDeadline = 0f;
            // Preserve the exact card & mode page the player actually clicked "Join Room" from!
            CaptureVisibleLobbyOrigin();
            OpenRoomTipsPanel();
            WaitingForCreateSecret = false;
            if (_activeRoomTips != null && _activeRoomTips.gameObject != null && _activeRoomTips.gameObject.activeInHierarchy)
            {
                ConfigureRoomTipsDialog(_activeRoomTips);
            }
        }

        public static void OpenCreateSecretDialog(bool hadSavedSecret)
        {
            WaitingForCreateSecret = true;
            OpenRoomTipsPanel();
            // Re-assert in case an earlier hide transition synchronously fired OnRoomTipsHide()
            WaitingForCreateSecret = true;
            if (_activeRoomTips != null && _activeRoomTips.gameObject != null && _activeRoomTips.gameObject.activeInHierarchy)
            {
                ConfigureRoomTipsDialog(_activeRoomTips);
            }
            if (hadSavedSecret)
            {
                ShowToast("开房口令错误，请重新输入", 2.4f);
            }
            else
            {
                ShowToast("首次建房请输入开房口令（仅需输入一次）", 2.4f);
            }
        }

        private static void OpenRoomTipsPanel()
        {
            try
            {
                if (UIManager.Instance == null) return;
                PVPRoomTipsCtrl.PVPReqData req = new PVPRoomTipsCtrl.PVPReqData();
                req.type = PVPRoomTipsCtrl.PVPMobaTeamData.pvp_req;
                req.iMapID = 1902;
                req.iMatchType = (MATCH_TYPE)0;
                req.iType = (MainlandPlayType)9;
                UIManager.Instance.EnableInterface("PVPRoomTips", null, req, false);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] OpenRoomTipsPanel failed: " + ex);
            }
        }

        private static void ResetRoomTipsInputField(UIInput input, string placeholder, int charLimit)
        {
            if (input == null) return;
            try
            {
                input.RemoveFocus();
                input.inputType = UIInput.InputType.Standard;
                input.keyboardType = UIInput.KeyboardType.Default;
                input.validation = UIInput.Validation.None;
                input.characterLimitType = UIInput.CharacterLimitType.None;
                input.onValidate = null;
                input.characterLimit = charLimit;
                input.savedAs = string.Empty;
                input.defaultText = placeholder;
                input.value = string.Empty;
                if (input.label != null)
                {
                    input.label.text = placeholder;
                }
                input.UpdateLabel();
            }
            catch
            {
            }
        }

        public static void CloseJoinDialogsIfOpen()
        {
            WaitingForCreateSecret = false;
            try
            {
                if (_activeRoomTips != null && _activeRoomTips.idTxt != null)
                {
                    _activeRoomTips.idTxt.RemoveFocus();
                    _activeRoomTips.idTxt.value = string.Empty;
                    _activeRoomTips.idTxt.UpdateLabel();
                }
                _activeRoomTips = null;
                if (UIManager.Instance != null)
                {
                    GameObject tipsGo = UIManager.Instance.GetInterface("PVPRoomTips");
                    if (tipsGo != null && tipsGo.activeSelf)
                    {
                        UIManager.Instance.DisableInterface("PVPRoomTips", null, false);
                    }
                    GameObject waitGo = UIManager.Instance.GetInterface("PVPRoomWait");
                    if (waitGo != null && waitGo.activeSelf)
                    {
                        UIManager.Instance.DisableInterface("PVPRoomWait", null, false);
                    }
                }

                // When HandleMatchInit launches the battle scene (IsOnlineGame == true),
                // PVPHeroSelectEntryLogic (0x29) does NOT override UIEntryLogic::Hide(), so explicitly clean room/stage UI here.
                if (WemobaLanSession.IsOnlineGame)
                {
                    if (!_hasCapturedOriginForSession && WemobaLanSession.CurrentMatchInit != null)
                    {
                        RecordCurrentLobbyOrigin(
                            WemobaLanSession.CurrentMatchInit.Mode,
                            WemobaLanSession.CurrentMatchInit.MapId);
                        _hasCapturedOriginForSession = true;
                        BattleServerLogicCtrl.pvpModeTypeForJumpEntry = (PVPSystemCtrl.PVPMODE_TYPE)_originPvpModeInt;
                    }
                    RestoreSelectionBar();
                    _postExitVerifyDeadline = 0f;
                    _lockedHeroId = 0;
                    _awaitingUnlockEcho = false;
                    _unlockFromHeroId = 0;
                    _lastObservedHostPlayerId = "";
                    RestoreHeroSelectVisuals(ActiveHeroSelectPanel);
                    ClearTeamPanelDragState(ActiveTeamPanel);
                    _emptySlotUiPosMap.Clear();
                    _slotHeadSignatureMap.Clear();
                    _roomOrigLocalPosMap.Clear();
                    _roomOrigWidgetWidthMap.Clear();
                    _lastTeamLayoutPanelId = 0;
                    BroadcastRegBackImp(null);
                    ActiveTeamPanel = null;
                    ActiveHeroSelectPanel = null;
                    HideInterfaceIfActiveOnly("PVPSelectPanel");
                    HideInterfaceIfActiveOnly("PVPMapIntroduce");
                    HideInterfaceIfActiveOnly("BattleChat");
                    HideInterfaceIfActiveOnly("UI_PVPTeamPanel");
                    HideInterfaceIfActiveOnly("UI_PVPHeroSelect");
                }
            }
            catch
            {
            }
        }

        // ---------------- 2. PVPRoomTipsCtrl (Native Join Room & Create Secret Input) ----------------

        public static void ConfigureRoomTipsDialog(PVPRoomTipsCtrl ctrl)
        {
            if (ctrl == null) return;
            _activeRoomTips = ctrl;
            UIEventListener confirm = UIEventListener.Get(ctrl.enterBtn);
            confirm.onPress -= OnRoomConfirmPress;
            confirm.onPress += OnRoomConfirmPress;
            try
            {
                if (WaitingForCreateSecret)
                {
                    if (ctrl.title != null)
                    {
                        ctrl.title.text = "输入开房口令";
                    }
                    if (ctrl.enterTxt != null)
                    {
                        ctrl.enterTxt.text = "确认建房";
                    }
                    ResetRoomTipsInputField(ctrl.idTxt, "请输入开房口令（自动记住）", 64);
                }
                else
                {
                    if (ctrl.title != null)
                    {
                        ctrl.title.text = "加入联机房间";
                    }
                    if (ctrl.enterTxt != null)
                    {
                        ctrl.enterTxt.text = "加入";
                    }
                    ResetRoomTipsInputField(ctrl.idTxt, "输入6位数字房间号", 32);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] ConfigureRoomTipsDialog error: " + ex);
            }
        }

        private static void OnRoomConfirmPress(GameObject button, bool pressed)
        {
            // UICamera deselects at the end of the press frame, before OnClick on release.
            if (pressed && _activeRoomTips != null && button == _activeRoomTips.enterBtn)
                WemobaBattleChatGuard.SyncSelectedInput(_activeRoomTips.idTxt);
        }

        public static bool HandleRoomTipsConfirm(PVPRoomTipsCtrl ctrl)
        {
            if (ctrl == null) return false;
            _activeRoomTips = ctrl;
            WemobaBattleChatGuard.SyncSelectedInput(ctrl.idTxt);
            string raw = ctrl.idTxt.value.Trim();
            ctrl.idTxt.RemoveFocus();

            if (WaitingForCreateSecret)
            {
                if (string.IsNullOrEmpty(raw))
                {
                    ResetRoomTipsInputField(ctrl.idTxt, "请输入开房口令（自动记住）", 64);
                    ShowToast("请输入开房口令");
                    return true;
                }
                WaitingForCreateSecret = false;
                CloseJoinDialogsIfOpen();
                WemobaLanSession.RetryPendingCreateWithSecret(raw);
                return true;
            }

            if (string.IsNullOrEmpty(raw))
            {
                ResetRoomTipsInputField(ctrl.idTxt, "输入6位数字房间号", 32);
                ShowToast("请输入6位数字房间号");
                return true;
            }

            string lower = raw.ToLowerInvariant();
            if (lower == "default" || lower == "cloud")
            {
                ApplyServerSwitch(ctrl, WemobaLanSession.DEFAULT_SERVER_HOST, WemobaLanSession.DEFAULT_SERVER_PORT);
                return true;
            }
            if (raw.Contains(":") || raw.Contains("."))
            {
                string hostPart = raw;
                int portPart = WemobaLanSession.DEFAULT_SERVER_PORT;
                int colon = raw.LastIndexOf(':');
                if (colon > 0 && colon < raw.Length - 1)
                {
                    hostPart = raw.Substring(0, colon).Trim();
                    int parsedPort;
                    if (!int.TryParse(raw.Substring(colon + 1).Trim(), out parsedPort) || parsedPort <= 0 || parsedPort > 65535)
                    {
                        ResetRoomTipsInputField(ctrl.idTxt, "输入6位数字房间号", 32);
                        ShowToast("端口格式不正确，请输入 1~65535 的数字");
                        return true;
                    }
                    portPart = parsedPort;
                }
                if (string.IsNullOrEmpty(hostPart))
                {
                    ResetRoomTipsInputField(ctrl.idTxt, "输入6位数字房间号", 32);
                    ShowToast("服务器地址不能为空");
                    return true;
                }
                ApplyServerSwitch(ctrl, hostPart, portPart);
                return true;
            }

            if (raw.Length == 6 && IsAllDigits(raw))
            {
                WemobaLanSession.RequestJoinRoom(raw);
                return true;
            }

            ResetRoomTipsInputField(ctrl.idTxt, "输入6位数字房间号", 32);
            ShowToast("房号格式有误，请输入6位纯数字房间号");
            return true;
        }

        private static void ApplyServerSwitch(PVPRoomTipsCtrl ctrl, string newHost, int newPort)
        {
            WemobaLanSession.ClearPendingEndMatch();
            WemobaLanSession.Socket.Disconnect();
            WemobaLanSession.ResetOnlineState("SERVER SWITCHED");
            WemobaLanSession.ServerHost = newHost;
            WemobaLanSession.ServerPort = newPort;
            WemobaLanSession.SavePrefs();
            if (ctrl != null && ctrl.idTxt != null)
            {
                ResetRoomTipsInputField(ctrl.idTxt, "服务器已更新，请输入6位房号", 32);
            }
            ShowToast("已切换联机服务器", 2.2f);
        }

        private static bool IsAllDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < '0' || c > '9') return false;
            }
            return true;
        }

        // ---------------- 3. Native Custom Room Panel (PVPTeamPanelCtrl) ----------------

        private static void HideInterfaceIfActiveOnly(string name)
        {
            if (UIManager.Instance == null || string.IsNullOrEmpty(name)) return;
            try
            {
                GameObject go = UIManager.Instance.GetInterface(name);
                if (go != null && go.activeSelf)
                {
                    UIManager.Instance.DisableInterface(name, null, true);
                }
            }
            catch
            {
            }
        }

        private static void HideUnderlyingLobbyPanelsBeforeRoom()
        {
            try
            {
                bool exitedPvpLobbyViaMgr = false;
                bool hidMainEntry = false;
                if (UIEntryMgr.Instance != null)
                {
                    UIEntryLogic cur = UIEntryMgr.Instance.CurrentEntryLogic;
                    if (cur != null)
                    {
                        int curFun = (int)cur.EntryFun;
                        if ((curFun == 6 || curFun == 84) && !_hasCapturedOriginForSession)
                        {
                            _originEntryFun = cur.EntryFun;
                        }

                        // START_ENTRY (MainEntryLogic) = 0: use Hide() instead of Exit(true) so the stack root is never popped!
                        if (curFun == 0)
                        {
                            UIEntryMgr.Instance.Hide();
                            hidMainEntry = true;
                        }
                        else if (curFun != 0x1d)
                        {
                            if (curFun == 6 || curFun == 84)
                            {
                                exitedPvpLobbyViaMgr = true;
                            }
                            UIEntryMgr.Instance.Exit(true);
                        }
                    }
                }

                // Only disable PVPSelectPanel directly if it was NOT already queued for hide/destroy by PVPEntryLogic/FunModeEntryLogic::Exit()
                // (prevents overlapping OnHide tweens from stalling UIShowMgr.queueInfo and UICamera.ProhibitUI).
                if (!exitedPvpLobbyViaMgr)
                {
                    HideInterfaceIfActiveOnly("PVPSelectPanel");
                }
                HideInterfaceIfActiveOnly("MainMenu");
                HideInterfaceIfActiveOnly("ConsoleMenu");
                // MainEntryLogic.Hide already queued Money, RankUI and MainUI together.
                if (!hidMainEntry)
                {
                    HideInterfaceIfActiveOnly("RankUI");
                    HideInterfaceIfActiveOnly("MainUI");
                }

                EnsureUiBgBackdropHostAlive();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] HideUnderlyingLobbyPanelsBeforeRoom warning: " + ex);
            }
        }

        private static void AdaptUiBg21x9(GameObject uiBgGo)
        {
            if (uiBgGo == null || Screen.height <= 0 || Screen.width <= 0)
            {
                return;
            }
            try
            {
                float aspect = (float)Screen.width / (float)Screen.height;
                if (aspect <= 1.79f)
                {
                    return;
                }
                UIRoot root = FindParentUIRoot(uiBgGo.transform);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;

                Component[] textures = uiBgGo.GetComponentsInChildren(typeof(UITexture), true);
                if (textures != null)
                {
                    for (int i = 0; i < textures.Length; i++)
                    {
                        UITexture tex = textures[i] as UITexture;
                        if (tex != null && tex.width >= 960 && tex.height >= 500 && !HasAncestorControlContainer(tex.transform))
                        {
                            EnsureHeroSelectTextureFullBleed(tex, activeH);
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static void EnsureUiBgBackdropHostAlive()
        {
            try
            {
                if (UIManager.Instance == null) return;
                if (UIManager.Instance._interface != null)
                {
                    UIInterface uiBgIf;
                    if (UIManager.Instance._interface.TryGetValue("UIBG", out uiBgIf) && uiBgIf != null)
                    {
                        uiBgIf.Destroyed = false;
                        if (uiBgIf.gameObj != null)
                        {
                            if (!uiBgIf.gameObj.activeSelf)
                            {
                                uiBgIf.gameObj.SetActive(true);
                            }
                            if (uiBgIf.gameObj.activeInHierarchy)
                            {
                                AdaptUiBg21x9(uiBgIf.gameObj);
                                return;
                            }
                        }
                    }
                }
                UIManager.Instance.EnableInterface("UIBG", null, null, false);
                GameObject enabledUiBg = UIManager.Instance.GetInterface("UIBG");
                if (enabledUiBg != null)
                {
                    AdaptUiBg21x9(enabledUiBg);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] EnsureUiBgBackdropHostAlive warning: " + ex);
            }
        }

        private static void SyncPvpSystemPanelToOrigin()
        {
            try
            {
                if (UIManager.Instance == null) return;
                GameObject pvpGo = UIManager.Instance.GetInterface("PVPSelectPanel");
                if (pvpGo == null) return;
                PVPSystemCtrl pvpSys = pvpGo.GetComponent(typeof(PVPSystemCtrl)) as PVPSystemCtrl;
                if (pvpSys == null) return;

                pvpSys.sendflag = false;

                int targetModeGroup = ((int)_originEntryFun == 84 || _originPvpModeInt >= 5) ? 1 : 0;
                PVPSystemCtrl.PKMode pkMode = (PVPSystemCtrl.PKMode)targetModeGroup;
                PVPSystemCtrl.PVPMODE_TYPE cardType = (PVPSystemCtrl.PVPMODE_TYPE)_originPvpModeInt;

                bool needModeRebuild = (pvpSys.showParam == null || pvpSys.showParam.mode != targetModeGroup);
                if (pvpSys.showParam == null)
                {
                    pvpSys.showParam = new PVPSystemCtrl.ShowParam();
                }
                pvpSys.showParam.mode = targetModeGroup;
                pvpSys.showParam.type = _originPvpModeInt;

                if (needModeRebuild)
                {
                    pvpSys.InitPVPModeList(pkMode);
                    pvpSys.ShowModeList(pkMode);
                }

                if ((int)pvpSys.GetCurPVPMode() != _originPvpModeInt || needModeRebuild)
                {
                    pvpSys.CenterSelectMode(pkMode, cardType);
                    pvpSys.CenterOn(PVPSystemCtrl.selectIndex);
                }
            }
            catch
            {
            }
        }

        private static void ClearTeamPanelDragState(PVPTeamPanelCtrl panel)
        {
            try
            {
                BattleServerLogicCtrl.Dargplayer = null;
            }
            catch
            {
            }
            if (panel == null) return;
            try
            {
                panel.strtDarg = false;
                panel.tweenData = null;
                if (panel.dargItem != null && panel.dargItem.gameObject != null && panel.dargItem.gameObject.activeSelf)
                {
                    panel.dargItem.gameObject.SetActive(false);
                }
                if (panel.headTip != null && panel.headTip.gameObject != null && panel.headTip.gameObject.activeSelf)
                {
                    panel.headTip.gameObject.SetActive(false);
                }
            }
            catch
            {
            }
        }

        public static void ExitRoomToOriginLobby()
        {
            RestoreSelectionBar();
            try
            {
                // Disarm PickingHeroViaNativeUI BEFORE closing 0x29 so OnHeroSelectHidden never bounces back to 0x1d!
                WemobaLanSession.PickingHeroViaNativeUI = false;
                WemobaLanSession.RoomHeroSelectSignal = 0;
                WemobaLanSession.HostWaitingAutoStart = false;
                _hasCapturedOriginForSession = false;

                CloseJoinDialogsIfOpen();
                RestoreHeroSelectVisuals(ActiveHeroSelectPanel);
                ClearTeamPanelDragState(ActiveTeamPanel);
                BroadcastRegBackImp(null);
                ActiveTeamPanel = null;
                ActiveHeroSelectPanel = null;
                _emptySlotUiPosMap.Clear();
                _slotHeadSignatureMap.Clear();

                if (UIEntryMgr.Instance != null)
                {
                    // Close 3D Hero Select (0x29), Friends Detail (31), and Room Panel (29) cleanly without leftover overlap
                    UIEntryMgr.Instance.Exit((UIEntryFun)0x29);
                    UIEntryMgr.Instance.Exit((UIEntryFun)31);
                    UIEntryMgr.Instance.Exit((UIEntryFun)29);
                    HideInterfaceIfActiveOnly("PVPMapIntroduce");

                    UIEntryMgr.Instance.CurrentEntryLogic = null;
                    BattleServerLogicCtrl.teamInfoData = null;

                    EnsureUiBgBackdropHostAlive();

                    if (_originEntryFun == UIEntryFun.QUALIFYING_ENTRY)
                    {
                        UIEntryMgr.Instance.Entry(_originEntryFun, null);
                        EnsureNonNullCurrentEntryLogic(_originEntryFun);
                        BroadcastRegBackImp(null);
                        return;
                    }
                    if ((int)_originEntryFun == 0)
                    {
                        UIEntryMgr.Instance.Entry((UIEntryFun)0, null);
                        EnsureNonNullCurrentEntryLogic((UIEntryFun)0);
                        BroadcastRegBackImp(null);
                    }
                    else
                    {
                        HideInterfaceIfActiveOnly("MainUI");
                        HideInterfaceIfActiveOnly("RankUI");

                        if (_originPvpModeInt >= 5)
                        {
                            _originEntryFun = (UIEntryFun)84;
                        }
                        else if ((int)_originEntryFun != 6 && (int)_originEntryFun != 84)
                        {
                            _originEntryFun = (UIEntryFun)6;
                        }

                        GameObject preExistingPvp = (UIManager.Instance != null)
                            ? UIManager.Instance.GetInterface("PVPSelectPanel")
                            : null;

                        PVPSystemCtrl.PVPMODE_TYPE targetCard = (PVPSystemCtrl.PVPMODE_TYPE)_originPvpModeInt;
                        BattleServerLogicCtrl.pvpModeTypeForJumpEntry = targetCard;
                        UIEntryMgr.Instance.Entry(_originEntryFun, targetCard);
                        EnsureNonNullCurrentEntryLogic(_originEntryFun);
                        BroadcastRegBackImp(null);

                        if (preExistingPvp != null)
                        {
                            SyncPvpSystemPanelToOrigin();
                        }
                    }
                    _postExitVerifyDeadline = Time.realtimeSinceStartup + 0.85f;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] ExitRoomToOriginLobby warning: " + ex);
            }
        }

        internal static void RestoreSelection(RoomSnapshotData snap, bool reconnect = false)
        {
            RoomPlayerView me = FindLocalPlayerInSnapshot(snap);
            WemobaLanSession.RoomHeroSelectSignal = 1;
            if (me == null) return;
            WemobaLanSession.SelectedHeroId = me.HeroId;
            WemobaLanSession.SelectedSkinId = me.SkinId;
            WemobaLanSession.SelectedSummonerSkillId = me.SummonerSkillId;
            PVPHeroSelectCtrl ctrl = ActiveHeroSelectPanel;
            bool standardStage = IsStandardSelection(snap) && ctrl != null && ctrl.heroModel != null &&
                ctrl.heroModel.heroId > 0;
            bool pendingHero = standardStage && snap.ClonePhase != 2 && ctrl.heroModel.heroId != me.HeroId;
            if (reconnect && snap.ClonePhase == 2) _cloneBoundDeadline = 0;
            _lockedHeroId = me.Ready && !pendingHero ? me.HeroId : 0;
            _lockRequestedSeq = _roomStateSeq - 1;
            _awaitingUnlockEcho = false;
            _unlockFromHeroId = 0;
            if (standardStage || snap.ClonePhase == 2)
            {
                // Reset to the server baseline even for a click made during disconnection.
                // The observer resends the visible choice only while the hero is editable.
                _lastObserved3DHeroId = me.HeroId;
                _lastObserved3DSkinId = me.SkinId;
                if (_lockedHeroId == 0) WemobaLanSession.HostWaitingAutoStart = false;
            }
            if (me.HeroId > 0)
            {
                int first, second;
                WemobaLanSession.UnpackSummonerSkills(me.SummonerSkillId, out first, out second);
                GameContext context = CoreEntry.gameContext;
                TalentSkillMgr mgr = context != null ? context.TalentSkillMgr : null;
                List<uint> skills = new List<uint>(2);
                skills.Add((uint)first);
                skills.Add((uint)second);
                if (mgr != null) mgr.SaveHeroLastChooseSkillToFile(me.HeroId, skills);
                // Keep the server selection even when the native preferences cannot be read.
                List<uint> cached = mgr != null ? mgr.GetHeroLastChooseSkill(me.HeroId) : null;
                if (cached == null)
                    Debug.LogError("[WemobaLan] RestoreSelection: " + (mgr == null ? "missing TalentSkillMgr" : "invalid skill cache") + " hero=" + me.HeroId);
                else
                {
                    cached.Clear();
                    cached.AddRange(skills);
                }
                if (!pendingHero && ctrl != null && ctrl.TalentSkillChooseCtrl != null)
                    ctrl.TalentSkillChooseCtrl.ShowTalentSkills(me.HeroId, skills);
            }
            WemobaLanSession.SavePrefs();
            if (!pendingHero && snap.State == "LOBBY" && me.SummonerSkill2 != 1)
                WemobaLanSession.RequestSelectHero(me.HeroId, me.SkinId, me.Ready, 1);
            else if (reconnect && snap.ClonePhase != 2 && !pendingHero && IsStandardSelection(snap) &&
                !WemobaLanSession.AreStoneArraysEqual(WemobaLanSession.GetLocalClampedStoneIds(), me.StoneIds))
                SendStoneSelection();
        }

        internal static void SendStoneSelection()
        {
            if (_bindingClone) return;
            int hero = WemobaLanSession.SelectedHeroId;
            int skin = WemobaLanSession.SelectedSkinId;
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            PVPHeroSelectCtrl ctrl = ActiveHeroSelectPanel;
            if (IsStandardSelection(snap) && ctrl != null && ctrl.heroModel != null && ctrl.heroModel.heroId > 0)
            {
                // A switch request already includes the latest stone page.
                if (SyncStageHeroChange(ctrl, snap, Time.realtimeSinceStartup)) return;
                hero = ctrl.heroModel.heroId;
                skin = (int)ctrl.heroModel.heroSkin;
            }
            WemobaLanSession.RequestSelectHero(hero, skin, DesiredLocalReady(hero), WemobaLanSession.RoomHeroSelectSignal);
        }

        private static void OnTalentSkillConfirmed()
        {
            PVPHeroSelectCtrl ctrl = ActiveHeroSelectPanel;
            if (_bindingClone || !SelectionLocked ||
                ctrl == null || ctrl.heroModel == null || !ctrl.gameObject.activeInHierarchy) return;
            int hero = ctrl.heroModel.heroId;
            if (hero <= 0 || !WemobaLanSession.SyncLocalSummonerSkillFromTalentMgr(hero)) return;
            WemobaLanSession.RequestSelectHero(hero, (int)ctrl.heroModel.heroSkin, DesiredLocalReady(hero), 1);
            RefreshHeroSelectStage(ctrl);
        }

        private enum RoomTransition { None, Enter, Select, Back, ShowTeam, ShowSelect }
        private static RoomTransition _queuedTransition;

        internal static bool RoomUiReady()
        {
            return UIEntryMgr.Instance != null && UIShowMgr.Instance != null && !UICamera.ProhibitUI &&
                WemobaLanSession.PendingUiTransitions.Count == 0;
        }

        private static bool DeferTransition(RoomTransition target)
        {
            if (RoomUiReady())
            {
                _queuedTransition = RoomTransition.None;
                return false;
            }
            _queuedTransition = target;
            return true;
        }

        private static bool _roomHiddenInLobby;
        private static GameObject _lobbyReturn;
        internal static bool RoomHidden { get { return _roomHiddenInLobby; } }

        internal static bool BlockRoomSwitch()
        {
            if (WemobaLanSession.ResultLeavePending || WemobaLanSession.HasResultRoom)
            {
                ShowToast("正在处理结算后的房间状态，请稍候");
                return true;
            }
            if (!_roomHiddenInLobby) return false;
            ShowToast("当前仍在联机房间中，请先返回或退出房间");
            return true;
        }

        private static readonly Dictionary<UIEventListener, UIEventListener.VoidDelegate> _modeClicks =
            new Dictionary<UIEventListener, UIEventListener.VoidDelegate>();

        private static readonly UIEventListener.VoidDelegate _blockMode = BlockModeClick;
        private static void BlockModeClick(GameObject go) { BlockRoomSwitch(); }

        internal static void GuardModeButtons(params GameObject[] buttons)
        {
            if (!_roomHiddenInLobby) return;
            for (int i = 0; i < buttons.Length; i++)
            {
                if (buttons[i] == null) continue;
                UIEventListener listener = UIEventListener.Get(buttons[i]);
                if (object.ReferenceEquals(listener.onClick, _blockMode)) continue;
                _modeClicks[listener] = listener.onClick;
                listener.onClick = _blockMode;
            }
        }

        internal static GameObject ActionButton(GameObject parent, string key, string text, int width,
            int height, int size, UIEventListener.VoidDelegate click, int depth = 150)
        {
            Transform existing = parent.transform.Find(key);
            if (existing != null) return existing.gameObject;
            WemobaHomeThemeDrawer.HarvestFont(parent);
            UIWidget bg;
            UILabel label;
            WemobaHomeThemeDrawer.CreateDrawerButton(parent, key, 0, 0, width, height,
                new Color(.12f, .32f, .53f, .98f), text, size, depth, parent.layer, click, out bg, out label);
            label.color = Color.white;
            return label.transform.parent.gameObject;
        }

        private static bool CanHideRoom(RoomSnapshotData snap)
        {
            return snap != null && snap.State == "LOBBY" && !IsSelecting(snap) && !SelectionLocked &&
                WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame &&
                !WemobaLanSession.HostWaitingAutoStart && !WemobaLanSession.HasResultRoom;
        }

        private static void HideRoom(GameObject go)
        {
            if (!CanHideRoom(WemobaLanSession.CurrentRoom)) return;
            _roomHiddenInLobby = true;
            _originEntryFun = UIEntryFun.START_ENTRY;
            ExitRoomToOriginLobby();
            CancelPostExitVerification();
        }

        private static void ClearLobbyReturn()
        {
            _roomHiddenInLobby = false;
            foreach (KeyValuePair<UIEventListener, UIEventListener.VoidDelegate> pair in _modeClicks)
                if (pair.Key != null && object.ReferenceEquals(pair.Key.onClick, _blockMode)) pair.Key.onClick = pair.Value;
            _modeClicks.Clear();
            if (_lobbyReturn != null)
            {
                _lobbyReturn.SetActive(false);
                UnityEngine.Object.Destroy(_lobbyReturn);
                _lobbyReturn = null;
            }
        }

        private static void ShowLobbyReturn()
        {
            GameObject main = UIManager.Instance.GetInterface("MainUI");
            if (main == null || !main.activeInHierarchy || Screen.height <= 0) return;
            if (_lobbyReturn == null)
            {
                Component[] entries = main.GetComponentsInChildren(typeof(EntryUI), true);
                for (int i = 0; i < entries.Length; i++)
                {
                    EntryUI entry = (EntryUI)entries[i];
                    if (entry.MainEntry == UIEntryFun.PVE_ENTRY || entry.MainEntry == UIEntryFun.PVE_CHAPTER_ENTRY ||
                        entry.MainEntry == UIEntryFun.CHALLENGE_MODE_ENTRY || entry.MainEntry == UIEntryFun.OffLineArena)
                        GuardModeButtons(entry.gameObject);
                }
                _lobbyReturn = ActionButton(main, "WemobaReturnRoom", "返回房间 (" + WemobaLanSession.RoomCode + ")",
                    192, 46, 20, ReturnToRoom);
            }
            UIRoot root = FindParentUIRoot(main.transform);
            if (root == null) return;
            float h = root.activeHeight;
            float edge = h * Screen.width / Screen.height * (.5f - WidescreenSafe55.GetSafeInsetRatio());
            _lobbyReturn.transform.position = root.transform.TransformPoint(new Vector3(edge - 230f, h * .5f - 104f, 0));
        }

        private static void ReturnToRoom(GameObject go)
        {
            if (!_roomHiddenInLobby || WemobaLanSession.CurrentRoom == null || !WemobaLanSession.Socket.IsConnected) return;
            ResumeFromLobby(false);
            OnEnteredRoom(WemobaLanSession.CurrentRoom);
        }

        internal static void ResumeFromLobby(bool autoStart)
        {
            if (!_roomHiddenInLobby) return;
            ClearLobbyReturn();
            if (autoStart) HideUnderlyingLobbyPanelsBeforeRoom();
            int hero = WemobaLanSession.SelectedHeroId;
            if (hero <= 0) return;
            WemobaLanSession.SelectedSkinId = HeroSkinMgr.GetUseSkinId(hero);
            WemobaLanSession.SyncLocalSummonerSkillFromTalentMgr(hero);
            ArmDataBase.GetCustomRecommendDescList(hero, WemobaLanSession.CurrentRoom.MapId);
            if (!autoStart && !WemobaLanSession.CurrentRoom.DraftMode && !WemobaLanSession.CurrentRoom.Aram.Active)
                WemobaLanSession.RequestSelectHero(hero, WemobaLanSession.SelectedSkinId,
                    WemobaLanSession.IsLocalPlayerReadyInSnapshot(), 0);
        }

        public static void OnEnteredRoom(RoomSnapshotData snap)
        {
            CancelPostExitVerification();
            if (snap == null || DeferTransition(RoomTransition.Enter)) return;
            WemobaLanSession.ClearOfflineGodxStateForOnline();
            CloseJoinDialogsIfOpen();

            int resolvedMapId = ResolveRoomDisplayMapId(snap);
            if (!_hasCapturedOriginForSession)
            {
                RecordCurrentLobbyOrigin(snap.Mode, resolvedMapId);
            }

            BattleServerLogicCtrl.teamInfoData = BuildNativeTeamInfo(snap);
            BattleServerLogicCtrl.iMapID = resolvedMapId;

            // Restore the original selection directly, including a returning host or BP participant.
            if (IsSelecting(snap))
            {
                HideUnderlyingLobbyPanelsBeforeRoom();
                RestoreSelection(snap);
                EnterNative3DHeroSelect();
                return;
            }

            if (ActiveTeamPanel != null && ActiveTeamPanel.gameObject != null && ActiveTeamPanel.gameObject.activeInHierarchy)
            {
                HideUnderlyingLobbyPanelsBeforeRoom();
                RefreshTeamPanel(ActiveTeamPanel);
                BroadcastRegBackImp(_roomBackCallback);
                return;
            }

            HideUnderlyingLobbyPanelsBeforeRoom();
            ShowTeamPanel();
        }

        private static void ShowTeamPanel()
        {
            // Hiding the previous entry may itself have queued a native tween.
            if (DeferTransition(RoomTransition.ShowTeam)) return;
            try
            {
                UIEntryMgr.Instance.Entry(UIEntryFun.PVPTEAM_ENTRY, null);
                EnsureNonNullCurrentEntryLogic(UIEntryFun.PVPTEAM_ENTRY);
                BroadcastRegBackImp(_roomBackCallback);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] Failed to open UI_PVPTeamPanel: " + ex);
            }
        }

        public static void OnRoomStateUpdated(RoomSnapshotData snap)
        {
            if (snap == null || !WemobaLanSession.IsOnlineRoom) return;
            ++_roomStateSeq;
            if (snap.ClonePhase == 0 || (snap.ClonePhase == 1 && _cloneListHidden)) ResetCloneSelection();
            if (_awaitingUnlockEcho)
            {
                RoomPlayerView localEcho = FindLocalPlayerInSnapshot(snap);
                if (localEcho == null || !localEcho.Ready || localEcho.HeroId != _unlockFromHeroId)
                {
                    _awaitingUnlockEcho = false;
                    _unlockFromHeroId = 0;
                }
            }
            if (_roomHiddenInLobby)
            {
                if (snap.State == "LOADING" || snap.State == "IN_BATTLE")
                {
                    ResumeFromLobby(true);
                    return;
                }
                if (!IsSelecting(snap)) return;
                ResumeFromLobby(true);
            }
            if (_queuedTransition == RoomTransition.Enter) return;

            int resolvedMapId = ResolveRoomDisplayMapId(snap);
            BattleServerLogicCtrl.teamInfoData = BuildNativeTeamInfo(snap);
            BattleServerLogicCtrl.iMapID = resolvedMapId;

            RoomPlayerView hostView = FindHostPlayer(snap);
            bool hostInHeroSelect = (hostView != null && hostView.SummonerSkill2 == 1);

            if (WemobaLanBpDraft.IsActiveBpRoom(snap) && !WemobaLanSession.PickingHeroViaNativeUI && !WemobaLanSession.IsOnlineGame)
            {
                WemobaLanSession.RoomHeroSelectSignal = 1;
                EnterNative3DHeroSelect();
                return;
            }

            if (hostInHeroSelect && !WemobaLanSession.PickingHeroViaNativeUI && !WemobaLanSession.IsOnlineGame && snap.State == "LOBBY")
            {
                if (snap.ClonePhase == 2)
                {
                    RestoreSelection(snap);
                    EnterNative3DHeroSelect();
                    return;
                }
                WemobaLanSession.RoomHeroSelectSignal = 1;
                if (!WemobaSurrenderAndModeRules.IsAramMap(resolvedMapId))
                    WemobaLanSession.EnsureDefaultHeroSelectedForRoom(snap);
                WemobaLanSession.RequestSelectHero(WemobaLanSession.SelectedHeroId, WemobaLanSession.SelectedSkinId, false, 1);
                EnterNative3DHeroSelect();
                return;
            }

            if (!hostInHeroSelect && !WemobaLanSession.IsHost() && !WemobaLanSession.IsOnlineGame && snap.State == "LOBBY")
            {
                int backHeroId = WemobaLanSession.SelectedHeroId;
                int backSkinId = WemobaLanSession.SelectedSkinId;
                if (!WemobaSurrenderAndModeRules.IsAramMap(resolvedMapId) &&
                    resolvedMapId != 1914 &&
                    (backHeroId <= 0 || WemobaLanSession.IsHeroPickedByTeammate(snap, backHeroId)))
                {
                    WemobaLanSession.EnsureDefaultHeroSelectedForRoom(snap);
                    backHeroId = WemobaLanSession.SelectedHeroId;
                    backSkinId = WemobaLanSession.SelectedSkinId;
                }
                RoomPlayerView me = FindLocalPlayerInSnapshot(snap);

                if (WemobaLanSession.PickingHeroViaNativeUI)
                {
                    // Host returned from 3D Hero Select back to room lobby -> clear guest's Ready & stage signal on server too!
                    WemobaLanSession.PickingHeroViaNativeUI = false;
                    WemobaLanSession.RoomHeroSelectSignal = 0;
                    WemobaLanSession.RequestSelectHero(backHeroId, backSkinId, false, 0);
                    ReturnFromHeroSelectToRoomPanel();
                }
                else if (me != null && (me.Ready || me.SummonerSkill2 != 0))
                {
                    WemobaLanSession.RoomHeroSelectSignal = 0;
                    WemobaLanSession.RequestSelectHero(backHeroId, backSkinId, false, 0);
                }
            }

            if (!WemobaLanSession.IsOnlineGame && snap.State == "LOBBY" && !WemobaSurrenderAndModeRules.IsAramMap(resolvedMapId))
            {
                RoomPlayerView localPv = FindLocalPlayerInSnapshot(snap);
                bool hover;
                if (localPv != null && localPv.HeroId <= 0 && SideHeadHero(snap, localPv, true, out hover) <= 0)
                {
                    float nowAuto = Time.realtimeSinceStartup;
                    if (nowAuto - _lastConflictAutoSelectTime >= 0.5f)
                    {
                        _lastConflictAutoSelectTime = nowAuto;
                        _lockedHeroId = 0;
                        _awaitingUnlockEcho = false;
                        _unlockFromHeroId = 0;
                        WemobaLanSession.EnsureDefaultHeroSelectedForRoom(snap);
                        if (WemobaLanSession.SelectedHeroId > 0)
                        {
                            if (WemobaLanSession.PickingHeroViaNativeUI && ActiveHeroSelectPanel != null)
                            {
                                ResolveLocalStageHeroConflict();
                            }
                            else
                            {
                                WemobaLanSession.RequestSelectHero(
                                    WemobaLanSession.SelectedHeroId,
                                    WemobaLanSession.SelectedSkinId,
                                    false,
                                    WemobaLanSession.PickingHeroViaNativeUI ? 1 : 0);
                            }
                            ShowToast("原选英雄与当前阵营队友冲突，已自动切换可用英雄", 2.0f);
                        }
                    }
                }
            }

            if (WemobaLanSession.PickingHeroViaNativeUI)
            {
                HideInterfaceIfActiveOnly("UI_PVPTeamPanel");
                if (ActiveTeamPanel != null && ActiveTeamPanel.gameObject != null && ActiveTeamPanel.gameObject.activeSelf)
                {
                    ActiveTeamPanel.gameObject.SetActive(false);
                }
            }
            else if (ActiveTeamPanel != null && ActiveTeamPanel.gameObject != null && ActiveTeamPanel.gameObject.activeInHierarchy)
            {
                RefreshTeamPanel(ActiveTeamPanel);
            }

            if (ActiveHeroSelectPanel != null && ActiveHeroSelectPanel.gameObject != null && ActiveHeroSelectPanel.gameObject.activeInHierarchy)
            {
                RefreshHeroSelectStage(ActiveHeroSelectPanel);
            }
        }

        private static void ReturnFromHeroSelectToRoomPanel()
        {
            if (DeferTransition(RoomTransition.Back)) return;
            RestoreSelectionBar();
            try
            {
                if (UIEntryMgr.Instance != null)
                {
                    UIEntryMgr.Instance.Exit((UIEntryFun)0x29); // Exit PVT_HEROSELECT (41)
                    HideInterfaceIfActiveOnly("PVPSelectPanel");
                    HideInterfaceIfActiveOnly("MainMenu");
                    HideInterfaceIfActiveOnly("ConsoleMenu");
                    HideInterfaceIfActiveOnly("RankUI");
                    HideInterfaceIfActiveOnly("MainUI");
                    EnsureUiBgBackdropHostAlive();
                    UIEntryMgr.Instance.CurrentEntryLogic = null;
                    ShowTeamPanel();
                }
            }
            catch
            {
            }
        }

        public static void OnLeftRoom()
        {
            CancelPostExitVerification();
            _queuedTransition = RoomTransition.None;
            ClearLobbyReturn();
            RestoreSelectionBar();
            BroadcastRegBackImp(null);
            ResetCloneSelection();
            RestoreHeroSelectVisuals(ActiveHeroSelectPanel);
            ClearTeamPanelDragState(ActiveTeamPanel);
            _emptySlotUiPosMap.Clear();
            _kickBtnServerSlotMap.Clear();
            _slotHeadSignatureMap.Clear();
            _roomOrigLocalPosMap.Clear();
            _roomOrigWidgetWidthMap.Clear();
            _lastTeamLayoutPanelId = 0;
            _lockedHeroId = 0;
            _awaitingUnlockEcho = false;
            _unlockFromHeroId = 0;
            _lastObservedHostPlayerId = "";
            _lastConflictAutoSelectTime = -10f;
            WaitingForCreateSecret = false;
            _activeRoomTips = null;
            ActiveTeamPanel = null;
            ActiveHeroSelectPanel = null;
            try
            {
                BattleServerLogicCtrl.teamInfoData = null;
            }
            catch
            {
            }
        }

        internal static bool IsSelecting(RoomSnapshotData snap)
        {
            if (WemobaLanBpDraft.IsActiveBpRoom(snap)) return true;
            RoomPlayerView host = FindHostPlayer(snap);
            return host != null && snap.State == "LOBBY" && host.SummonerSkill2 == 1;
        }

        private static RoomPlayerView FindHostPlayer(RoomSnapshotData snap)
        {
            if (snap == null || snap.Players == null) return null;
            for (int i = 0; i < snap.Players.Count; i++)
            {
                if (snap.Players[i] != null && snap.Players[i].PlayerId == snap.HostPlayerId)
                {
                    return snap.Players[i];
                }
            }
            return null;
        }

        private static int ResolveRoomDisplayMapId(RoomSnapshotData snap)
        {
            if (snap == null) return 1902;
            return WemobaLanDetRandom.ResolveCanonicalMapId(snap.Mode, snap.MapId);
        }

        public static ulong GetLocalRoleId()
        {
            try
            {
                ulong pid = RoleInfoCache.playerID;
                if (pid != 0UL) return pid;
            }
            catch
            {
            }
            return 900001UL;
        }

        public static int ServerSlotToUiPosition(int serverSlot, int teamSize)
        {
            if (teamSize <= 0) teamSize = 5;
            if (serverSlot < teamSize)
            {
                return Mathf.Clamp(serverSlot, 0, 4);
            }
            return Mathf.Clamp(5 + (serverSlot - teamSize), 5, 9);
        }

        public static void UiPositionToServerTarget(int uiPos, int teamSize, out int targetTeam, out int targetSlot)
        {
            if (teamSize <= 0) teamSize = 5;
            if (uiPos < 5)
            {
                targetTeam = 1;
                int idx = Mathf.Clamp(uiPos, 0, teamSize - 1);
                targetSlot = idx;
            }
            else
            {
                targetTeam = 2;
                int idx = Mathf.Clamp(uiPos - 5, 0, teamSize - 1);
                targetSlot = teamSize + idx;
            }
        }

        private static int ResolveMatchTypeIntForMap(int mapId)
        {
            if (WemobaSurrenderAndModeRules.IsAramMap(mapId)) return 7;
            if (mapId == 1914) return 8;
            if (mapId == 1913) return 9;
            return 0;
        }

        public static CSTeamInfoNotify BuildNativeTeamInfo(RoomSnapshotData snap)
        {
            CSTeamInfoNotify info = new CSTeamInfoNotify();
            ulong parsedRoomId = 100000UL;
            if (snap != null && !string.IsNullOrEmpty(snap.RoomCode))
            {
                ulong.TryParse(snap.RoomCode, out parsedRoomId);
            }

            int mapId = ResolveRoomDisplayMapId(snap);
            int teamSize = (snap != null && snap.Mode == "1v1") ? 1 : ((snap != null && snap.Mode == "3v3") ? 3 : 5);

            info.ullTeamID = parsedRoomId;
            info.iMapID = mapId;
            info.iType = 9;
            info.bIsRoom = 1;
            info.iMatchType = ResolveMatchTypeIntForMap(mapId);

            if (info.astMember == null || info.astMember.Length < 10)
            {
                info.astMember = new TeamMember[10];
            }

            ulong myRoleId = GetLocalRoleId();
            short myLevel = 30;
            try
            {
                ulong rlv = RoleInfoCache.PlayerRoleLevel;
                if (rlv > 0UL && rlv <= 999UL) myLevel = (short)rlv;
            }
            catch { }

            int count = 0;
            if (snap != null && snap.Players != null)
            {
                for (int i = 0; i < snap.Players.Count && count < 10; i++)
                {
                    RoomPlayerView p = snap.Players[i];
                    if (p == null) continue;

                    TeamMember tm = new TeamMember();
                    bool isMe = (!p.IsAi && p.PlayerId == WemobaLanSession.PlayerId);
                    ulong roleId = isMe ? myRoleId : (910000UL + (ulong)(p.Slot + 1));
                    if (!isMe && roleId == myRoleId) roleId += 100UL;

                    tm.ullRoleID = roleId;
                    tm.dwMemberID = (uint)(p.Slot + 1);
                    tm.nLevel = isMe ? myLevel : (short)30;
                    tm.bIsLeader = (byte)((p.PlayerId == snap.HostPlayerId) ? 1 : 0);
                    tm.bPosition = (byte)ServerSlotToUiPosition(p.Slot, teamSize);
                    tm.szName = EncodeFixedUtf8(p.Nickname, 64);

                    info.astMember[count] = tm;
                    count++;
                }
            }
            info.bMemberNum = (byte)count;
            return info;
        }

        private static byte[] EncodeFixedUtf8(string text, int maxLen)
        {
            byte[] buf = new byte[maxLen];
            if (string.IsNullOrEmpty(text) || maxLen <= 1) return buf;
            byte[] raw = Encoding.UTF8.GetBytes(text);
            int copyLen = Mathf.Min(raw.Length, maxLen - 1);
            if (copyLen < raw.Length)
            {
                while (copyLen > 0 && (raw[copyLen] & 0xC0) == 0x80)
                {
                    copyLen--;
                }
            }
            if (copyLen > 0)
            {
                Buffer.BlockCopy(raw, 0, buf, 0, copyLen);
            }
            return buf;
        }

        private static Vector3 GetOrCacheRoomOrigLocalPos(Transform tr, bool hasKnownBaseline, Vector3 knownBaseline)
        {
            int id = tr.GetInstanceID();
            Vector3 orig;
            if (!_roomOrigLocalPosMap.TryGetValue(id, out orig))
            {
                orig = hasKnownBaseline ? knownBaseline : tr.localPosition;
                _roomOrigLocalPosMap[id] = orig;
            }
            return orig;
        }

        private static void DisableAnchorIfPresent(GameObject go)
        {
            if (go == null) return;
            UIAnchor anc = go.GetComponent(typeof(UIAnchor)) as UIAnchor;
            if (anc != null && anc.enabled)
            {
                anc.enabled = false;
            }
        }

        private static void SetRoomLocalPosXY(Transform tr, float targetX, float targetY, float targetZ)
        {
            if (tr == null) return;
            Vector3 cur = tr.localPosition;
            if (Mathf.Abs(cur.x - targetX) > 0.01f || Mathf.Abs(cur.y - targetY) > 0.01f)
            {
                tr.localPosition = new Vector3(targetX, targetY, targetZ);
            }
        }

        internal static bool FriendsCollapsed { get; private set; }

        private static void ToggleRoomFriends(GameObject button)
        {
            if (button == null || button.transform.parent == null) return;
            PVPTeamPanelCtrl panel = button.transform.parent.GetComponent(typeof(PVPTeamPanelCtrl)) as PVPTeamPanelCtrl;
            if (panel == null) return;
            FriendsCollapsed = !FriendsCollapsed;
            if (WemobaOfflineCustomRoom.IsActive) WemobaOfflineCustomRoom.RefreshTeamPanel(panel);
            else ApplyTeamPanelLayoutAndTypography(panel);
            if (!FriendsCollapsed) RefreshRoomFriends(button);
        }

        private static void RefreshRoomFriends(GameObject button)
        {
            WemobaSocial.ForceSync();
            Messenger.Broadcast("UI_PlayerOnlineStateRes");
            WemobaSocialNative.BindNative();
        }

        private static void ToggleRoomPresence(GameObject button)
        {
            WemobaSocial.TogglePresence();
        }

        internal static void RefreshPresence()
        {
            PVPTeamPanelCtrl panel = WemobaOfflineCustomRoom.IsActive ? WemobaOfflineCustomRoom.ActiveTeamPanel : ActiveTeamPanel;
            if (panel == null) return;
            Transform caption = panel.transform.Find("WemobaPresence/Label");
            if (caption != null)
                ((UILabel)caption.GetComponent(typeof(UILabel))).text = WemobaLanSession.DoNotDisturb ? "勿扰" : "在线";
        }

        private static void StyleFriendTab(UILabel title)
        {
            if (title == null) return;
            title.rawPivot = UIWidget.Pivot.Center;
            title.alignment = NGUIText.Alignment.Center;
            title.transform.localScale = Vector3.one;
            title.transform.localPosition = Vector3.zero;
            title.overflowMethod = UILabel.Overflow.ShrinkContent;
            title.SetDimensions(116, 34);
            title.maxLineCount = 1;
            title.fontSize = 22;
            title.text = title.text.TrimStart();
            title.MarkAsChanged();
        }

        private static void RoomTab(PVPTeamPanelCtrl panel, string name, float x, string text,
            UIEventListener.VoidDelegate click)
        {
            Transform tab = panel.transform.Find(name);
            if (tab == null)
            {
                GameObject go = NGUITools.AddChild(panel.gameObject, panel.acvBtn);
                if (go == null) return;
                go.name = name;
                tab = go.transform;
                DisableAnchorIfPresent(go);
                tab.localScale = Vector3.one;
                UIButton native = go.GetComponent(typeof(UIButton)) as UIButton;
                if (native != null && native.onClick != null) native.onClick.Clear();
                UIEventListener.Get(go).onClick = click;
                UISprite bg = go.GetComponent(typeof(UISprite)) as UISprite;
                if (bg != null)
                {
                    bg.SetDimensions(60, 38);
                    bg.depth = 40;
                    NGUITools.UpdateWidgetCollider(go);
                }
                Collider col = go.GetComponent(typeof(Collider)) as Collider;
                if (col != null) col.enabled = true;
                go.SetActive(true);
            }
            if (!tab.gameObject.activeSelf) tab.gameObject.SetActive(true);
            tab.localPosition = new Vector3(x, 252f, 0f);
            UILabel label = tab.GetComponentInChildren(typeof(UILabel)) as UILabel;
            if (label == null) return;
            label.rawPivot = UIWidget.Pivot.Center;
            label.transform.localScale = Vector3.one;
            label.transform.localPosition = Vector3.zero;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.SetDimensions(54, 30);
            label.fontSize = 19;
            label.depth = 41;
            label.alignment = NGUIText.Alignment.Center;
            label.text = text;
        }

        public static void ApplyTeamPanelLayoutAndTypography(PVPTeamPanelCtrl panel)
        {
            if (panel == null || panel.transform == null)
            {
                return;
            }
            try
            {
                UIRoot root = FindParentUIRoot(panel.transform);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
                float aspect = (Screen.height > 0 && Screen.width > 0)
                    ? ((float)Screen.width / (float)Screen.height)
                    : (16f / 9f);
                bool isWidescreen = (aspect > 1.85f);
                float inset = isWidescreen ? WidescreenSafe55.GetSafeInsetRatio() : 0f;
                float fullW = (float)activeH * aspect;
                float halfSafeW = fullW * (0.5f - inset);
                float baseHalfW = (float)activeH * (568f / 640f);
                float extraHalfW = isWidescreen ? Mathf.Max(0f, halfSafeW - baseHalfW) : 0f;

                // Smoothly remove the legacy +25f 16:9 center bias on widescreen (0f shift on 16:9, -25f -> exact x=0 center on 21:9)
                float centerShiftLeft = isWidescreen ? Mathf.Min(25f, extraHalfW * 0.5f) : 0f;
                float centerRatio = (25f > 0f) ? (centerShiftLeft / 25f) : 0f;
                // Expand left chat column & right friend column symmetrically toward 21:9 safe edges (0f on 16:9)
                float sideExpand = isWidescreen ? Mathf.Max(0f, extraHalfW - 14f) : 0f;
                float rightChildCompensateX = 2f * sideExpand;

                bool custom = WemobaLanSession.IsOnlineRoom || WemobaOfflineCustomRoom.IsActive;
                bool collapsed = custom && FriendsCollapsed;
                if (custom)
                {
                    if (panel.gildBtn != null) panel.gildBtn.SetActive(false);
                    StyleFriendTab(panel.myFriendTxt);
                    StyleFriendTab(panel.myFriendTxt2);
                }

                // 1. Left_logic (contains BOTH left map/chat AND right '我的好友' children at hardcoded +760/+766/+790!)
                Transform leftLogicTr = panel.transform.Find("Left_logic");
                if (leftLogicTr != null)
                {
                    DisableAnchorIfPresent(leftLogicTr.gameObject);
                    Vector3 rawLp = leftLogicTr.localPosition;
                    bool anchorAlreadyShifted = (rawLp.x < -326f || rawLp.x > -310f);
                    Vector3 leftOrig = GetOrCacheRoomOrigLocalPos(
                        leftLogicTr,
                        anchorAlreadyShifted,
                        new Vector3(-318.5f, 223.8f, rawLp.z));
                    SetRoomLocalPosXY(leftLogicTr, leftOrig.x - sideExpand, leftOrig.y, leftOrig.z);

                    // Compensate + expand right-side '我的好友' tabs, list/gildBtn/noFriendObj, and bg02 frame symmetrically right
                    Transform checkboxTr = leftLogicTr.Find("checkbox");
                    if (checkboxTr != null)
                    {
                        Vector3 cbOrig = GetOrCacheRoomOrigLocalPos(checkboxTr, false, Vector3.zero);
                        // Reserve the outer 70 units for the fold tab without distorting the native text.
                        checkboxTr.localScale = custom ? new Vector3(.72f, .72f, 1f) : Vector3.one;
                        SetRoomLocalPosXY(checkboxTr, cbOrig.x + rightChildCompensateX - (custom ? 36f : 0f), cbOrig.y, cbOrig.z);
                        checkboxTr.gameObject.SetActive(!collapsed);
                    }
                    Transform myFriendTr = leftLogicTr.Find("info/myfriend");
                    if (myFriendTr != null)
                    {
                        myFriendTr.gameObject.SetActive(!collapsed);
                        Vector3 mfOrig = GetOrCacheRoomOrigLocalPos(myFriendTr, false, Vector3.zero);
                        SetRoomLocalPosXY(myFriendTr, mfOrig.x + rightChildCompensateX, mfOrig.y, mfOrig.z);
                    }
                    Transform bg02Tr = leftLogicTr.Find("bg/bg02");
                    if (bg02Tr != null)
                    {
                        bg02Tr.gameObject.SetActive(!collapsed || WemobaOfflineCustomRoom.IsActive);
                        Vector3 b2Orig = GetOrCacheRoomOrigLocalPos(bg02Tr, false, Vector3.zero);
                        SetRoomLocalPosXY(bg02Tr, b2Orig.x + rightChildCompensateX, b2Orig.y, b2Orig.z);
                    }
                }

                // 2. Right_logic (the center 10-slot + VS + '开始选人' column) -> strictly centered at x = 0 on 21:9, 0 delta on 16:9
                Transform rightLogicTr = panel.transform.Find("Right_logic");
                if (rightLogicTr != null)
                {
                    string[] centerGroupNames = new string[] { "moba5v5", "1v1", "2v2", "3v3", "5v5", "tital", "ID" };
                    for (int i = 0; i < centerGroupNames.Length; i++)
                    {
                        Transform subTr = rightLogicTr.Find(centerGroupNames[i]);
                        if (subTr != null)
                        {
                            Vector3 subOrig = GetOrCacheRoomOrigLocalPos(subTr, false, Vector3.zero);
                            SetRoomLocalPosXY(subTr, subOrig.x - centerShiftLeft, subOrig.y, subOrig.z);
                        }
                    }
                }

                if (panel.fBtn != null && panel.fBtn.transform != null)
                {
                    DisableAnchorIfPresent(panel.fBtn);
                    Vector3 rawF = panel.fBtn.transform.localPosition;
                    bool fShifted = (Mathf.Abs(rawF.x - 26f) > 3f);
                    Vector3 fOrig = GetOrCacheRoomOrigLocalPos(
                        panel.fBtn.transform,
                        fShifted,
                        new Vector3(26f, -274.9f, rawF.z));
                    float targetFX = fOrig.x - (26f * centerRatio);
                    SetRoomLocalPosXY(panel.fBtn.transform, targetFX, fOrig.y, fOrig.z);
                }

                // 3. BG full-bleed backdrop + center magic circle / glow aligned with VS center
                Transform bgRootTr = panel.transform.Find("BG");
                if (bgRootTr != null)
                {
                    int bgChildren = bgRootTr.childCount;
                    for (int i = 0; i < bgChildren; i++)
                    {
                        Transform c = bgRootTr.GetChild(i);
                        if (c == null) continue;
                        UITexture bgTex = c.GetComponent(typeof(UITexture)) as UITexture;
                        if (c.name == "bg" && bgTex != null)
                        {
                            LanHooks.AdaptNonBattleFullScreenWidget(bgTex);
                        }
                        else
                        {
                            Vector3 cOrig = GetOrCacheRoomOrigLocalPos(c, false, Vector3.zero);
                            if (Mathf.Abs(cOrig.x - 25f) < 2f)
                            {
                                SetRoomLocalPosXY(c, cOrig.x - centerShiftLeft, cOrig.y, cOrig.z);
                            }
                        }
                    }
                }

                // 4. Typography Polish A: Top header '房间 436974 · 无限火力 · 24ms' centered directly above center tip bar
                if (panel.playerId != null && panel.playerId.transform != null)
                {
                    Vector3 pidOrig = GetOrCacheRoomOrigLocalPos(panel.playerId.transform, false, new Vector3(0f, 260f, 0f));
                    panel.playerId.pivot = UIWidget.Pivot.Center;
                    panel.playerId.alignment = NGUIText.Alignment.Center;
                    panel.playerId.maxLineCount = 1;
                    panel.playerId.overflowMethod = UILabel.Overflow.ShrinkContent;
                    panel.playerId.fontSize = 25;
                    panel.playerId.width = 460;
                    if (panel.playerId.height < 30)
                    {
                        panel.playerId.height = 30;
                    }
                    SetRoomLocalPosXY(panel.playerId.transform, 0f, pidOrig.y + 4f, pidOrig.z);
                    panel.playerId.MarkAsChanged();
                }

                // 5. Typography Polish B: Blue '补人机:开' button (acvBtn) generous inner padding & clean placement
                if (panel.acvBtn != null && panel.acvBtn.transform != null)
                {
                    DisableAnchorIfPresent(panel.acvBtn);
                    Vector3 rawAcv = panel.acvBtn.transform.localPosition;
                    bool acvShifted = (Mathf.Abs(rawAcv.x - 225.3f) > 4f);
                    Vector3 acvOrig = GetOrCacheRoomOrigLocalPos(
                        panel.acvBtn.transform,
                        acvShifted,
                        new Vector3(225.3f, -275.5f, rawAcv.z));
                    float targetAcvX = acvOrig.x + (14.7f * centerRatio);
                    SetRoomLocalPosXY(panel.acvBtn.transform, targetAcvX, acvOrig.y, acvOrig.z);

                    UISprite acvSp = panel.acvBtn.GetComponent(typeof(UISprite)) as UISprite;
                    if (acvSp != null)
                    {
                        int spId = acvSp.GetInstanceID();
                        int origW;
                        if (!_roomOrigWidgetWidthMap.TryGetValue(spId, out origW))
                        {
                            origW = acvSp.width;
                            _roomOrigWidgetWidthMap[spId] = origW;
                        }
                        int targetBtnW = Mathf.Max(origW, 140);
                        if (acvSp.width != targetBtnW)
                        {
                            acvSp.width = targetBtnW;
                            NGUITools.UpdateWidgetCollider(panel.acvBtn);
                        }
                    }

                    UILabel acvLbl = panel.acvBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                    if (acvLbl != null && acvLbl.transform != null)
                    {
                        Vector3 lblOrig = GetOrCacheRoomOrigLocalPos(acvLbl.transform, false, Vector3.zero);
                        acvLbl.pivot = UIWidget.Pivot.Center;
                        acvLbl.alignment = NGUIText.Alignment.Center;
                        acvLbl.maxLineCount = 1;
                        acvLbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                        acvLbl.fontSize = 22;
                        acvLbl.width = 112;
                        if (acvLbl.height < 28)
                        {
                            acvLbl.height = 28;
                        }
                        SetRoomLocalPosXY(acvLbl.transform, 0f, lblOrig.y, lblOrig.z);
                        acvLbl.MarkAsChanged();
                    }
                }

                // 6. Typography Polish C: Left map title '超神峡谷(无限火力) [补人机:开]' clamped to mapIcon width with ShrinkContent
                if (panel.mapTxt != null && panel.mapTxt.transform != null)
                {
                    Vector3 mapTxtOrig = GetOrCacheRoomOrigLocalPos(panel.mapTxt.transform, false, new Vector3(-95f, 195f, 0f));
                    int mapFrameW = (panel.mapIcon != null && panel.mapIcon.width > 100) ? panel.mapIcon.width : 300;
                    float mapCenterX = (panel.mapIcon != null && panel.mapIcon.transform != null)
                        ? panel.mapIcon.transform.localPosition.x
                        : -98f;
                    panel.mapTxt.pivot = UIWidget.Pivot.Center;
                    panel.mapTxt.alignment = NGUIText.Alignment.Center;
                    panel.mapTxt.maxLineCount = 1;
                    panel.mapTxt.overflowMethod = UILabel.Overflow.ShrinkContent;
                    panel.mapTxt.width = mapFrameW - 8;
                    if (panel.mapTxt.height < 26)
                    {
                        panel.mapTxt.height = 26;
                    }
                    SetRoomLocalPosXY(panel.mapTxt.transform, mapCenterX, mapTxtOrig.y, mapTxtOrig.z);
                    panel.mapTxt.MarkAsChanged();
                }

                if (panel.PlayerStateBtn != null)
                {
                    UIEventListener refresh = UIEventListener.Get(panel.PlayerStateBtn);
                    refresh.onClick -= RefreshRoomFriends;
                    if (custom) refresh.onClick += RefreshRoomFriends;
                }
                if (custom && panel.acvBtn != null)
                {
                    float edge = Mathf.Min(halfSafeW, 568f + sideExpand);
                    RoomTab(panel, "WemobaPresence", 278f,
                        WemobaLanSession.DoNotDisturb ? "勿扰" : "在线", ToggleRoomPresence);
                    RoomTab(panel, "WemobaFriends", edge - 38f,
                        FriendsCollapsed ? "展开" : "收纳", ToggleRoomFriends);
                }
                else
                {
                    Transform presence = panel.transform.Find("WemobaPresence");
                    Transform friends = panel.transform.Find("WemobaFriends");
                    if (presence != null) presence.gameObject.SetActive(false);
                    if (friends != null) friends.gameObject.SetActive(false);
                }

                // 7. Ensure top Money bar '<' back button & currency strip also snap to 21:9 safe edges immediately
                if (UIManager.Instance != null)
                {
                    GameObject moneyGo = UIManager.Instance.GetInterface("Money");
                    if (moneyGo != null && moneyGo.activeInHierarchy)
                    {
                        MoneyBarCtrl mb = moneyGo.GetComponent(typeof(MoneyBarCtrl)) as MoneyBarCtrl;
                        if (mb != null)
                        {
                            LanHooks.FixMoneyBarOverflow(mb);
                        }
                    }
                }

                _lastTeamLayoutPanelId = panel.GetInstanceID();
                _lastTeamLayoutScreenW = Screen.width;
                _lastTeamLayoutScreenH = Screen.height;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] ApplyTeamPanelLayoutAndTypography warning: " + ex.Message);
            }
        }

        private static void EnsureRoomBackdropAndCleanForeground(PVPTeamPanelCtrl panel)
        {
            if (panel == null || panel.gameObject == null) return;
            try
            {
                // Hide lobby/home overlays (including MainUI with bottom bar & winter snow) and keep official native UIBG alive
                HideInterfaceIfActiveOnly("PVPSelectPanel");
                HideInterfaceIfActiveOnly("MainMenu");
                HideInterfaceIfActiveOnly("ConsoleMenu");
                HideInterfaceIfActiveOnly("RankUI");
                HideInterfaceIfActiveOnly("MainUI");
                EnsureUiBgBackdropHostAlive();

                Transform legacyBg = panel.transform.Find("__WemobaOpaqueRoomBg__");
                if (legacyBg != null && legacyBg.gameObject.activeSelf)
                {
                    legacyBg.gameObject.SetActive(false);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] EnsureRoomBackdropAndCleanForeground warning: " + ex);
            }
        }

        private static string FormatRoomHeaderText(RoomSnapshotData snap)
        {
            if (snap == null) return string.Empty;
            int teamSize = (snap.Mode == "1v1") ? 1 : ((snap.Mode == "3v3") ? 3 : 5);
            int mapId = ResolveRoomDisplayMapId(snap);
            string modeShort;
            if (mapId == 1913)
            {
                modeShort = snap.DraftMode ? "无限火力·BP征召" : "无限火力";
            }
            else if (mapId == 1914)
            {
                modeShort = "克隆模式";
            }
            else if (WemobaSurrenderAndModeRules.IsAramMap(mapId))
            {
                modeShort = mapId == 1915 ? "5v5无限乱斗" : "大乱斗";
            }
            else
            {
                modeShort = (teamSize == 1) ? "1v1单挑" : ((teamSize == 3) ? "3v3乱斗" : "5v5开黑");
            }
            string pingPart = WemobaLanSession.Socket.IsConnected
                ? (WemobaLanSession.Socket.RttMs + "ms")
                : "连接中";
            return "房间 " + snap.RoomCode + " · " + modeShort + " · " + pingPart;
        }

        private static int PickDeterministicAvatarHeroId(RoomPlayerView occupant, int serverSlot)
        {
            if (occupant != null && occupant.HeroId > 0 && WemobaLanDetRandom.IsValidPlayableHero(occupant.HeroId))
            {
                return occupant.HeroId;
            }
            List<HeroChoiceInfo> catalog = WemobaLanDetRandom.GetValidHeroCatalog();
            if (catalog != null && catalog.Count > 0)
            {
                uint hash = (uint)(serverSlot + 7);
                if (occupant != null && !string.IsNullOrEmpty(occupant.PlayerId))
                {
                    for (int i = 0; i < occupant.PlayerId.Length; i++)
                    {
                        hash = hash * 31u + (uint)occupant.PlayerId[i];
                    }
                }
                int idx = (int)(hash % (uint)catalog.Count);
                if (catalog[idx] != null && catalog[idx].HeroId > 0)
                {
                    return catalog[idx].HeroId;
                }
            }
            return 22;
        }

        private static void SyncRoomSlotPlayerHead(PlayerHeadCtrl headCtrl, RoomPlayerView occupant, int serverSlot, bool isMe, ulong myRoleId, uint localLvUint, string localLvStr)
        {
            if (headCtrl == null) return;
            try
            {
                int headKey = headCtrl.GetInstanceID();
                if (occupant == null)
                {
                    _slotHeadSignatureMap.Remove(headKey);
                    if (headCtrl.playerIcon != null)
                    {
                        headCtrl.playerIcon.material = null;
                        headCtrl.playerIcon.mainTexture = null;
                    }
                    if (headCtrl.qqPrivilege != null)
                    {
                        headCtrl.qqPrivilege.gameObject.SetActive(false);
                    }
                    if (headCtrl.vipLv != null)
                    {
                        headCtrl.vipLv.text = string.Empty;
                        headCtrl.vipLv.gameObject.SetActive(false);
                    }
                    return;
                }

                ulong slotRoleId = isMe ? myRoleId : (910000UL + (ulong)(serverSlot + 1));
                if (!isMe && slotRoleId == myRoleId) slotRoleId += 100UL;
                int avatarHeroId = isMe ? 0 : PickDeterministicAvatarHeroId(occupant, serverSlot);

                ulong sig = (slotRoleId << 16) ^ (ulong)(uint)avatarHeroId ^ (isMe ? (ulong)localLvUint : 30UL);
                ulong prevSig;
                bool needReload = !_slotHeadSignatureMap.TryGetValue(headKey, out prevSig) ||
                                  prevSig != sig ||
                                  (!isMe && headCtrl.playerIcon != null && headCtrl.playerIcon.mainTexture == null);

                if (needReload)
                {
                    _slotHeadSignatureMap[headKey] = sig;
                    if (isMe)
                    {
                        headCtrl.UpdatePlayerHeadByOpenID(myRoleId);
                    }
                    else
                    {
                        PlayerHeadCtrl.PlayerHead ph = new PlayerHeadCtrl.PlayerHead();
                        ph.roleID = slotRoleId;
                        ph.name = string.IsNullOrEmpty(occupant.Nickname) ? ("玩家#" + (serverSlot + 1)) : occupant.Nickname;
                        ph.vipLevel = 0u;
                        ph.level = 30u;
                        ph.logoFrameID = 0;
                        ph.headUrl = string.Empty;
                        IdTypeItem logo = new IdTypeItem();
                        logo.bType = 2; // PLAYER_LOGO_TYPE HeroHead -> HeroResMgr.LoadHeroHead
                        logo.wID = (ushort)avatarHeroId;
                        ph.stLogoID = logo;
                        headCtrl.UpdatePlayerHead(ph);

                        if (headCtrl.qqPrivilege != null)
                        {
                            headCtrl.qqPrivilege.gameObject.SetActive(false);
                        }
                        if (headCtrl.vipLv != null)
                        {
                            headCtrl.vipLv.text = string.Empty;
                            headCtrl.vipLv.gameObject.SetActive(false);
                        }
                    }
                }

                // Keep LVTxt strictly numeric level (never Ping!) so it never overlaps the native "Lv" badge
                if (headCtrl.LVTxt != null)
                {
                    headCtrl.LVTxt.text = isMe ? localLvStr : "30";
                }
            }
            catch
            {
            }
        }

        private static void UnbindItemDragGhost(GameObject dragGo)
        {
            if (dragGo == null) return;
            try
            {
                UIEventListener listener = dragGo.GetComponent(typeof(UIEventListener)) as UIEventListener;
                if (listener != null)
                {
                    listener.onPress = null;
                }
                Collider col = dragGo.GetComponent(typeof(Collider)) as Collider;
                if (col != null)
                {
                    col.enabled = false;
                }
            }
            catch
            {
            }
        }

        public static void RefreshTeamPanel(PVPTeamPanelCtrl panel)
        {
            if (_roomHiddenInLobby || panel == null || !WemobaLanSession.IsOnlineRoom || WemobaLanSession.CurrentRoom == null)
            {
                return;
            }
            ActiveTeamPanel = panel;
            if (!WemobaLanSession.PickingHeroViaNativeUI && !WemobaLanSession.IsOnlineGame)
            {
                BroadcastRegBackImp(_roomBackCallback);
            }
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            int teamSize = (snap.Mode == "1v1") ? 1 : ((snap.Mode == "3v3") ? 3 : 5);
            int mapId = ResolveRoomDisplayMapId(snap);
            bool isHost = WemobaLanSession.IsHost();
            RoomPlayerView hostView = FindHostPlayer(snap);
            bool hostInHeroSelect = (hostView != null && hostView.SummonerSkill2 == 1);

            try
            {
                // 1. Keep official native UIBG backdrop alive, hide MainUI/lobby foregrounds, clear drag ghosts, and apply 21:9 3-column layout
                EnsureRoomBackdropAndCleanForeground(panel);
                ClearTeamPanelDragState(panel);
                ApplyTeamPanelLayoutAndTypography(panel);
                if (panel.chatSender != null)
                {
                    Transform field = panel.chatSender.transform.Find("InputField");
                    if (field != null) WemobaSpeechToText.AttachRoom(field.GetComponent(typeof(UIInput)) as UIInput, true);
                }
                GameObject lobby = ActionButton(panel.gameObject, "WemobaHideRoom", "返回大厅", 112, 38, 20, HideRoom);
                lobby.transform.localPosition = new Vector3(-304f, 252f, 0f);
                lobby.SetActive(CanHideRoom(snap));
                _teamLayoutReassertFrames = 2;

                // 2. Single non-overlapping centered top header: clear/hide titleTxt and render unified Room Code + Mode + Ping in playerId
                if (panel.titleTxt != null)
                {
                    panel.titleTxt.text = string.Empty;
                    panel.titleTxt.gameObject.SetActive(false);
                }

                if (panel.playerId != null)
                {
                    panel.playerId.gameObject.SetActive(true);
                    panel.playerId.text = FormatRoomHeaderText(snap);
                }

                if (panel.mapIcon != null)
                {
                    panel.mapIcon.spriteName = (teamSize < 5) ? "1v1-3v3"
                        : ((WemobaSurrenderAndModeRules.IsAramMap(mapId)) ? "5v5daluandou"
                        : ((mapId == 1901) ? "5v5" : "5v5daditu"));
                }

                if (panel.mapTxt != null)
                {
                    string mapLabel = (teamSize == 1) ? "单挑峡谷"
                        : ((teamSize == 3) ? "乱斗峡谷"
                        : ((WemobaSurrenderAndModeRules.IsAramMap(mapId)) ? (mapId == 1915 ? "试炼深渊(5v5无限乱斗)" : "试炼深渊(大乱斗)")
                        : ((mapId == 1914) ? "超神峡谷(克隆模式)"
                        : ((mapId == 1913) ? (snap.DraftMode ? "超神峡谷(无限火力·BP)" : "超神峡谷(无限火力)")
                        : ((mapId == 1901) ? "超神峡谷(小)" : "超神峡谷(大·HD)")))));
                    string botLabel = isHost
                        ? (WemobaLanSession.FillAiBots ? " [补人机:开]" : " [补人机:关]")
                        : "";
                    panel.mapTxt.text = (snap.Ranked ? "排位 · " : "") + mapLabel + botLabel;
                }

                if (panel.enterTxt != null)
                {
                    if (snap.DraftMode && mapId == 1913)
                    {
                        panel.enterTxt.text = isHost
                            ? "开始BP征召"
                            : (WemobaLanBpDraft.IsActiveBpRoom(snap) ? "返回BP征召" : "等待房主开BP");
                    }
                    else
                    {
                        panel.enterTxt.text = isHost
                            ? "开始选人"
                            : (hostInHeroSelect ? "进入选人" : "等待房主开始");
                    }
                }

                if (panel.acvBtn != null)
                {
                    panel.acvBtn.SetActive(true);
                    Collider acvCol = panel.acvBtn.GetComponent(typeof(Collider)) as Collider;
                    if (acvCol != null) acvCol.enabled = true;
                    UILabel acvLbl = panel.acvBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                    if (acvLbl != null)
                    {
                        acvLbl.text = isHost
                            ? (WemobaLanSession.FillAiBots ? "补人机:开" : "补人机:关")
                            : "一键换边";
                    }
                }
                WemobaLanBpDraft.RefreshRoomPanelBpToggle(panel, snap, mapId, isHost);

                // Always lock onto the 10-slot custom room container (playerList[3]) across all modes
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

                ulong myRoleId = GetLocalRoleId();
                uint localLvUint = 30u;
                string localLvStr = "30";
                try
                {
                    ulong rlv = RoleInfoCache.PlayerRoleLevel;
                    if (rlv > 0UL && rlv <= 999UL)
                    {
                        localLvUint = (uint)rlv;
                        localLvStr = rlv.ToString();
                    }
                }
                catch { }

                for (int uiPos = 0; uiPos < roomTeam.playerList.Count && uiPos < 10; uiPos++)
                {
                    PVPPlayerItem item = roomTeam.playerList[uiPos];
                    if (item == null) continue;

                    item.postion = (byte)uiPos;
                    UnbindItemDragGhost(item.darg);

                    if (item.callingTag != null)
                    {
                        item.callingTag.SetActive(false);
                    }

                    int localIdxInSide = (uiPos < 5) ? uiPos : (uiPos - 5);
                    bool slotActiveForMode = (localIdxInSide < teamSize);

                    if (roomTeam.palyerContain != null && uiPos < roomTeam.palyerContain.Count && roomTeam.palyerContain[uiPos] != null)
                    {
                        roomTeam.palyerContain[uiPos].SetActive(slotActiveForMode);
                    }
                    item.gameObject.SetActive(slotActiveForMode);
                    if (!slotActiveForMode)
                    {
                        item.astMember = null;
                        item.simRole = null;
                        UnbindEmptySlotClick(item.noPlayerObj);
                        if (item.closeBtn != null)
                        {
                            UnbindKickSlotClick(item.closeBtn);
                            item.closeBtn.SetActive(false);
                        }
                        continue;
                    }

                    int serverSlot = (uiPos < 5) ? uiPos : (teamSize + (uiPos - 5));
                    RoomPlayerView occupant = FindPlayerByServerSlot(snap, serverSlot);

                    if (occupant != null)
                    {
                        item.astMember = null;
                        if (item.noPlayerObj != null)
                        {
                            UnbindEmptySlotClick(item.noPlayerObj);
                            item.noPlayerObj.SetActive(false);
                        }
                        if (item.playerObj != null) item.playerObj.SetActive(true);

                        bool isSlotHost = (occupant.PlayerId == snap.HostPlayerId);
                        bool isMe = (!occupant.IsAi && occupant.PlayerId == WemobaLanSession.PlayerId);

                        if (item.closeBtn != null)
                        {
                            if (isHost && !isMe && !occupant.IsAi)
                            {
                                item.closeBtn.SetActive(true);
                                BindKickSlotClick(item.closeBtn, serverSlot);
                            }
                            else
                            {
                                UnbindKickSlotClick(item.closeBtn);
                                item.closeBtn.SetActive(false);
                            }
                        }

                        if (item.hostTxt != null)
                        {
                            item.hostTxt.gameObject.SetActive(isSlotHost);
                        }

                        if (item.nameTxt != null)
                        {
                            string dispName = string.IsNullOrEmpty(occupant.Nickname) ? ("玩家#" + (serverSlot + 1)) : occupant.Nickname;
                            string statusSuffix = !occupant.Connected
                                ? " [重连中]"
                                : (occupant.Ready
                                    ? " [已就绪]"
                                    : ((occupant.SummonerSkill2 == 1) ? " [选人中]" : string.Empty));
                            item.nameTxt.text = isMe
                                ? ("[fbc932]" + dispName + statusSuffix + "[-]")
                                : (dispName + statusSuffix);
                        }

                        SyncRoomSlotPlayerHead(item.playerHead, occupant, serverSlot, isMe, myRoleId, localLvUint, localLvStr);
                    }
                    else
                    {
                        item.astMember = null;
                        item.simRole = null;
                        if (item.closeBtn != null)
                        {
                            UnbindKickSlotClick(item.closeBtn);
                            item.closeBtn.SetActive(false);
                        }
                        SyncRoomSlotPlayerHead(item.playerHead, null, serverSlot, false, myRoleId, localLvUint, localLvStr);

                        if (item.noPlayerObj != null)
                        {
                            item.noPlayerObj.SetActive(true);
                            BindEmptySlotClick(item.noPlayerObj, uiPos);
                        }
                        if (item.playerObj != null) item.playerObj.SetActive(false);
                        if (item.hostTxt != null) item.hostTxt.gameObject.SetActive(false);

                        if (item.nameTxt != null)
                        {
                            item.nameTxt.text = "空位 · 点此换位";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] RefreshTeamPanel error: " + ex);
            }
        }

        private static RoomPlayerView FindPlayerByServerSlot(RoomSnapshotData snap, int serverSlot)
        {
            if (snap == null || snap.Players == null) return null;
            for (int i = 0; i < snap.Players.Count; i++)
            {
                if (snap.Players[i] != null && snap.Players[i].Slot == serverSlot)
                {
                    return snap.Players[i];
                }
            }
            return null;
        }

        private static void BindEmptySlotClick(GameObject noPlayerGo, int uiPos)
        {
            if (noPlayerGo == null) return;
            _emptySlotUiPosMap[noPlayerGo] = uiPos;
            try
            {
                Collider col = noPlayerGo.GetComponent(typeof(Collider)) as Collider;
                if (col == null)
                {
                    NGUITools.AddWidgetCollider(noPlayerGo);
                }
                else if (!col.enabled)
                {
                    col.enabled = true;
                }
                UIEventListener listener = UIEventListener.Get(noPlayerGo);
                if (listener != null)
                {
                    listener.onClick = OnEmptySlotClicked;
                }
            }
            catch
            {
            }
        }

        private static void UnbindEmptySlotClick(GameObject noPlayerGo)
        {
            if (noPlayerGo == null) return;
            _emptySlotUiPosMap.Remove(noPlayerGo);
            try
            {
                UIEventListener listener = noPlayerGo.GetComponent(typeof(UIEventListener)) as UIEventListener;
                if (listener != null)
                {
                    listener.onClick = null;
                }
            }
            catch
            {
            }
        }

        private static void OnEmptySlotClicked(GameObject go)
        {
            if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.CurrentRoom == null || go == null)
            {
                return;
            }
            int uiPos;
            if (!_emptySlotUiPosMap.TryGetValue(go, out uiPos))
            {
                return;
            }
            int teamSize = (WemobaLanSession.CurrentRoom.Mode == "1v1") ? 1
                : ((WemobaLanSession.CurrentRoom.Mode == "3v3") ? 3 : 5);
            int targetTeam;
            int targetSlot;
            UiPositionToServerTarget(uiPos, teamSize, out targetTeam, out targetSlot);
            WemobaLanSession.RequestSwitchSlot(targetTeam, targetSlot);
        }

        private static void BindKickSlotClick(GameObject kickGo, int serverSlot)
        {
            if (kickGo == null) return;
            _kickBtnServerSlotMap[kickGo] = serverSlot;
            try
            {
                Collider col = kickGo.GetComponent(typeof(Collider)) as Collider;
                if (col == null)
                {
                    NGUITools.AddWidgetCollider(kickGo);
                }
                else if (!col.enabled)
                {
                    col.enabled = true;
                }
                UIEventListener listener = UIEventListener.Get(kickGo);
                if (listener != null)
                {
                    listener.onClick = OnKickSlotClicked;
                }
            }
            catch
            {
            }
        }

        private static void UnbindKickSlotClick(GameObject kickGo)
        {
            if (kickGo == null) return;
            bool hadBinding = _kickBtnServerSlotMap.Remove(kickGo);
            if (!hadBinding) return;
            try
            {
                UIEventListener listener = kickGo.GetComponent(typeof(UIEventListener)) as UIEventListener;
                if (listener != null)
                {
                    listener.onClick = null;
                }
            }
            catch
            {
            }
        }

        private static void OnKickSlotClicked(GameObject go)
        {
            if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame || !WemobaLanSession.IsHost() ||
                WemobaLanSession.CurrentRoom == null || go == null)
            {
                return;
            }
            int serverSlot;
            if (!_kickBtnServerSlotMap.TryGetValue(go, out serverSlot))
            {
                return;
            }
            RoomPlayerView target = FindPlayerByServerSlot(WemobaLanSession.CurrentRoom, serverSlot);
            if (target == null || target.IsAi || target.PlayerId == WemobaLanSession.PlayerId)
            {
                return;
            }
            string targetName = string.IsNullOrEmpty(target.Nickname) ? ("槽位#" + (serverSlot + 1)) : target.Nickname;
            WemobaLanSession.RequestKickPlayer(serverSlot, target.PlayerId);
            ShowToast("已移出玩家 " + targetName, 1.5f);
        }

        public static bool HandleTeamPanelAuxiliaryBtn()
        {
            if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.CurrentRoom == null)
            {
                return false;
            }
            if (WemobaLanSession.IsHost())
            {
                WemobaLanSession.FillAiBots = !WemobaLanSession.FillAiBots;
                ShowToast("空位自动补人机: " + (WemobaLanSession.FillAiBots ? "已开启" : "已关闭") + "  (房间号 " + WemobaLanSession.RoomCode + ")");
                if (ActiveTeamPanel != null) RefreshTeamPanel(ActiveTeamPanel);
            }
            else
            {
                int nextTeam = (WemobaLanSession.MyTeam == 1) ? 2 : 1;
                WemobaLanSession.RequestSwitchSlot(nextTeam, -1);
                ShowToast("正在切换至" + (nextTeam == 1 ? "蓝方" : "红方") + "阵营...");
            }
            return true;
        }

        public static bool HandleTeamPanelStartMatch(PVPTeamPanelCtrl panel)
        {
            if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.CurrentRoom == null)
            {
                return false;
            }
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            int roomMapId = ResolveRoomDisplayMapId(snap);

            if (roomMapId == 1914 && !WemobaLanSession.IsOfficialRankedMatch() &&
                !WemobaGraphicsQuality.EnsureOnlineHdMapReady(roomMapId)) return true;
            if (snap.DraftMode && roomMapId == 1913)
            {
                if (WemobaLanBpDraft.IsActiveBpRoom(snap))
                {
                    WemobaLanSession.RoomHeroSelectSignal = 1;
                    EnterNative3DHeroSelect();
                    return true;
                }
                if (!WemobaLanSession.IsHost())
                {
                    ShowToast("等待房主开启无限火力 BP 征召");
                    return true;
                }
                if (!WemobaGraphicsQuality.EnsureOnlineHdMapReady(1913))
                {
                    return true;
                }
                WemobaLanBpDraft.ResetSessionState();
                WemobaLanSession.HostWaitingAutoStart = false;
                WemobaLanSession.RequestBpStart(WemobaLanSession.FillAiBots);
                ShowToast("正在开启无限火力 BP 征召...");
                return true;
            }

            if (!WemobaLanSession.IsHost())
            {
                RoomPlayerView hostView = FindHostPlayer(snap);
                bool hostInHeroSelect = (hostView != null && hostView.SummonerSkill2 == 1);
                if (hostInHeroSelect && !WemobaLanSession.IsOnlineGame && snap.State == "LOBBY")
                {
                    WemobaLanSession.RoomHeroSelectSignal = 1;
                    if (!WemobaSurrenderAndModeRules.IsAramMap(roomMapId))
                        WemobaLanSession.EnsureDefaultHeroSelectedForRoom(snap);
                    WemobaLanSession.RequestSelectHero(WemobaLanSession.SelectedHeroId, WemobaLanSession.SelectedSkinId, false, 1);
                    EnterNative3DHeroSelect();
                    return true;
                }

                ShowToast("等待房主点击开始选人");
                return true;
            }

            WemobaLanSession.RoomHeroSelectSignal = 1;
            WemobaLanSession.HostWaitingAutoStart = false;
            if (!WemobaSurrenderAndModeRules.IsAramMap(roomMapId))
                WemobaLanSession.EnsureDefaultHeroSelectedForRoom(snap);
            WemobaLanSession.RequestSelectHero(WemobaLanSession.SelectedHeroId, WemobaLanSession.SelectedSkinId, false, 1);
            EnterNative3DHeroSelect();
            return true;
        }

        // ---------------- 4. Native 3D Hero & Skin Select (PVPHeroSelectCtrl) ----------------

        internal static CSTeamRoleSkill CreateSafeTeamRoleSkill(int teamSize)
        {
            CSTeamRoleSkill skill = new CSTeamRoleSkill();
            skill.bPlayerNum = (byte)teamSize;
            int cap = Mathf.Max(teamSize, 5);
            if (skill.astRoleSkillList == null || skill.astRoleSkillList.Length < cap)
            {
                skill.astRoleSkillList = new CSPlayerRoleSkill[cap];
            }
            for (int i = 0; i < skill.astRoleSkillList.Length; i++)
            {
                if (skill.astRoleSkillList[i] == null)
                {
                    skill.astRoleSkillList[i] = new CSPlayerRoleSkill();
                }
                if (skill.astRoleSkillList[i].stRoleSkill == null)
                {
                    skill.astRoleSkillList[i].stRoleSkill = new RoleSkillUsed();
                }
                if (skill.astRoleSkillList[i].stRoleSkill.SkillList == null ||
                    skill.astRoleSkillList[i].stRoleSkill.SkillList.Length < 2)
                {
                    skill.astRoleSkillList[i].stRoleSkill.SkillList = new int[2];
                }
            }
            return skill;
        }

        internal static UIRoot FindParentUIRoot(Transform tr)
        {
            while (tr != null)
            {
                UIRoot r = tr.GetComponent(typeof(UIRoot)) as UIRoot;
                if (r != null)
                {
                    return r;
                }
                tr = tr.parent;
            }
            return null;
        }

        private static bool HasAncestorControlContainer(Transform tr)
        {
            Transform cur = (tr != null) ? tr.parent : null;
            while (cur != null)
            {
                if (cur.GetComponent(typeof(UIScrollView)) != null ||
                    cur.GetComponent(typeof(UIGrid)) != null ||
                    cur.GetComponent(typeof(UITable)) != null ||
                    cur.GetComponent(typeof(PVPHeroHeadCtrl)) != null ||
                    cur.GetComponent(typeof(HeroSkinItem)) != null)
                {
                    return true;
                }
                cur = cur.parent;
            }
            return false;
        }

        private static void EnsureHeroSelectTextureFullBleed(UITexture tex, int activeHeight)
        {
            if (tex == null || tex.transform == null || tex.width <= 0 || tex.height <= 0)
            {
                return;
            }
            if (Screen.height <= 0 || Screen.width <= 0 || activeHeight <= 0)
            {
                return;
            }
            float aspect = (float)Screen.width / (float)Screen.height;
            if (aspect <= 1.79f)
            {
                return;
            }
            float fullW = (float)activeHeight * aspect + 12f;
            float fullH = (float)activeHeight + 12f;
            float cover = Mathf.Clamp(Mathf.Max(fullW / (float)tex.width, fullH / (float)tex.height), 1.0f, 1.85f);
            Vector3 ls = tex.transform.localScale;
            if (Mathf.Abs(ls.x - cover) > 0.005f || Mathf.Abs(ls.y - cover) > 0.005f)
            {
                tex.transform.localScale = new Vector3(cover, cover, 1.0f);
            }
        }

        private static void AdaptHeroSelect21x9(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null || ctrl.gameObject == null || Screen.height <= 0 || Screen.width <= 0)
            {
                return;
            }
            try
            {
                float aspect = (float)Screen.width / (float)Screen.height;
                if (aspect <= 1.79f)
                {
                    return;
                }
                UIRoot root = FindParentUIRoot(ctrl.transform);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;

                if (ctrl.heroModel != null && ctrl.heroModel.modeBg != null)
                {
                    EnsureHeroSelectTextureFullBleed(ctrl.heroModel.modeBg, activeH);
                }

                Component[] textures = ctrl.gameObject.GetComponentsInChildren(typeof(UITexture), true);
                if (textures != null)
                {
                    for (int i = 0; i < textures.Length; i++)
                    {
                        UITexture tex = textures[i] as UITexture;
                        if (tex != null && tex.width >= 960 && tex.height >= 500 && !HasAncestorControlContainer(tex.transform))
                        {
                            EnsureHeroSelectTextureFullBleed(tex, activeH);
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static PVPHeroSelectCtrl FindParentHeroSelectCtrl(Transform tr)
        {
            while (tr != null)
            {
                PVPHeroSelectCtrl c = tr.GetComponent(typeof(PVPHeroSelectCtrl)) as PVPHeroSelectCtrl;
                if (c != null)
                {
                    return c;
                }
                tr = tr.parent;
            }
            return null;
        }

        private static void OnOnlineHeroIconClicked(GameObject go)
        {
            if (go == null) return;
            PVPHeroSelectCtrl ctrl = ActiveHeroSelectPanel;
            if (ctrl == null || ctrl.gameObject == null || !ctrl.gameObject.activeInHierarchy)
            {
                ctrl = FindParentHeroSelectCtrl(go.transform);
            }

            if (SelectionLocked && WemobaLanSession.CurrentRoom != null)
            {
                if (WemobaLanSession.CurrentRoom.ClonePhase == 2) return;
                int clickedHeroId = 0;
                PVPHeroIconCtrl iconCtrl = go.GetComponent(typeof(PVPHeroIconCtrl)) as PVPHeroIconCtrl;
                if (iconCtrl != null && iconCtrl.heroID > 0)
                {
                    clickedHeroId = iconCtrl.heroID;
                }
                else if (!string.IsNullOrEmpty(go.name))
                {
                    int.TryParse(go.name, out clickedHeroId);
                }

                if (WemobaLanBpDraft.HandleHeroIconClick(ctrl, go, clickedHeroId))
                {
                    LayoutHeroListButton(ctrl);
                    return;
                }

                if (clickedHeroId > 0 && WemobaLanSession.IsHeroPickedByTeammate(WemobaLanSession.CurrentRoom, clickedHeroId))
                {
                    ShowToast("队友已选择该英雄，请更换其他英雄");
                    return;
                }
            }

            if (ctrl != null)
            {
                ctrl.SelectHeroFuc(go);
                LayoutHeroListButton(ctrl);
                if (WemobaLanSession.PickingHeroViaNativeUI && ctrl.heroModel != null)
                {
                    if (!IsStandardSelection(WemobaLanSession.CurrentRoom))
                        WemobaLanSession.SyncLocalSummonerSkillFromTalentMgr(ctrl.heroModel.heroId);
                    if (SyncStageHeroChange(ctrl, WemobaLanSession.CurrentRoom, Time.realtimeSinceStartup))
                        AdaptHeroSelect21x9(ctrl);
                }
            }
        }

        internal static bool IsStandardSelection(RoomSnapshotData snap)
        {
            return SelectionLocked && snap != null && snap.State == "LOBBY" && !snap.Aram.Active &&
                !WemobaLanBpDraft.IsActiveBpRoom(snap) &&
                !WemobaSurrenderAndModeRules.IsAramMap(ResolveRoomDisplayMapId(snap));
        }

        // Cosmetic and loadout updates can overtake the acknowledgement of a lock or a switch.
        internal static bool DesiredLocalReady(int heroId)
        {
            if (!IsStandardSelection(WemobaLanSession.CurrentRoom))
                return WemobaLanSession.IsLocalPlayerReadyInSnapshot();
            return heroId > 0 && heroId == _lockedHeroId;
        }

        // A Ready echo for the previous hero must not turn the host's next lock into Start.
        internal static bool StageReady(RoomSnapshotData snap, RoomPlayerView p)
        {
            return p != null && p.Ready && (p.IsAi || p.PlayerId != WemobaLanSession.PlayerId ||
                !IsStandardSelection(snap) || (!_awaitingUnlockEcho && _roomStateSeq > _lockRequestedSeq &&
                    p.HeroId > 0 && p.HeroId == _lockedHeroId && p.HeroId == _lastObserved3DHeroId));
        }

        // Both the click path and the observer see the accepted model, never the requested icon.
        private static bool SyncStageHeroChange(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, float now)
        {
            int hero = ctrl.heroModel.heroId;
            if (hero <= 0 || hero == _lastObserved3DHeroId || !IsStandardSelection(snap)) return false;
            if (!WemobaLanSession.Socket.IsConnected || snap.ClonePhase == 2) return true;
            if (!WemobaLanDetRandom.IsValidPlayableHero(hero)) return false;
            RoomPlayerView localBefore = FindLocalPlayerInSnapshot(snap);
            if (localBefore != null && localBefore.Ready)
            {
                _awaitingUnlockEcho = true;
                _unlockFromHeroId = localBefore.HeroId;
            }
            _lockedHeroId = 0;
            WemobaLanSession.HostWaitingAutoStart = false;
            if (WemobaLanSession.IsHeroPickedByTeammate(snap, hero))
            {
                ShowToast("队友已选择该英雄，请更换其他英雄");
                RefreshHeroSelectStage(ctrl);
                return true;
            }
            _lastObserved3DHeroId = hero;
            _lastObserved3DSkinId = (int)ctrl.heroModel.heroSkin;
            _next3DPickBroadcastTime = now + 0.25f;
            WemobaLanSession.SyncLocalSummonerSkillFromTalentMgr(hero);
            WemobaLanSession.RequestSelectHero(hero, _lastObserved3DSkinId, false, 1);
            RefreshHeroSelectStage(ctrl);
            return true;
        }

        private static void RestoreHeroSelectVisuals(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl != null && ctrl == ActiveHeroSelectPanel)
            {
                SidePortraits.Clear();
                ResetCloneSelection();
                WemobaLanBpDraft.ClosePanel(ctrl);
            }
            if (ctrl != null && ctrl.heroList != null)
            {
                int count = ctrl.heroList.Count;
                for (int i = 0; i < count; i++)
                {
                    PVPHeroIconCtrl ic = ctrl.heroList[i];
                    if (ic == null) continue;
                    int icKey = ic.GetInstanceID();
                    if (_teammateGrayedIconIds.Remove(icKey))
                    {
                        try
                        {
                            ic.BeOtherSelected(false);
                            if (ic.selectedObj != null)
                            {
                                ic.selectedObj.SetActive(false);
                            }
                            bool nativelyLockedOrBanned =
                                (ic.lockObj != null && ic.lockObj.activeSelf) ||
                                (ic.banObj != null && ic.banObj.activeSelf);
                            if (!nativelyLockedOrBanned)
                            {
                                ic.SetHeadEnable(false);
                                // Stage A-5 [BUG-P2-01]: Direct MakeGray(false) bypasses matchType==8 (1914 Clone) ret-guard in SetHeadEnable
                                if (ic.icon != null && ic.icon.gameObject != null)
                                {
                                    PauseEffect.MakeGray(ic.icon.gameObject, false);
                                }
                            }
                            if (ic.icon != null)
                            {
                                ic.icon.alpha = 1.0f;
                            }
                            if (ic.border != null)
                            {
                                ic.border.alpha = 1.0f;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            _teammateGrayedIconIds.Clear();
        }

        private static int _boundHeroIconCount;

        internal static void EnsureOnlineHeroIconsClickBound(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null || ctrl.heroList == null) return;
            for (int i = 0; i < ctrl.heroList.Count; i++)
            {
                PVPHeroIconCtrl ic = ctrl.heroList[i];
                if (ic == null) continue;
                UIEventListener listener = UIEventListener.Get(ic.gameObject);
                if (listener != null && !object.ReferenceEquals(listener.onClick, _onlineHeroIconClickDelegate))
                    listener.onClick = _onlineHeroIconClickDelegate;
            }
            _boundHeroIconCount = ctrl.heroList.Count;
        }

        private static void HideOnlineDifficulty(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl.boxRJ != null && ctrl.boxRJ.activeSelf) ctrl.boxRJ.SetActive(false);
            if (ctrl.ToggleNormal != null && ctrl.ToggleNormal.gameObject.activeSelf) ctrl.ToggleNormal.gameObject.SetActive(false);
            if (ctrl.ToggleDiffic != null && ctrl.ToggleDiffic.gameObject.activeSelf) ctrl.ToggleDiffic.gameObject.SetActive(false);
        }

        private static void SyncHeroSelectTeammateForbidVisuals(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, int roomMapId)
        {
            if (ctrl == null || ctrl.heroList == null)
            {
                return;
            }
            bool allowTeamDuplicate = (roomMapId == 1914);
            int count = ctrl.heroList.Count;
            for (int i = 0; i < count; i++)
            {
                PVPHeroIconCtrl ic = ctrl.heroList[i];
                if (ic == null || ic.gameObject == null) continue;

                int icKey = ic.GetInstanceID();
                bool pickedByTeammate = (!allowTeamDuplicate &&
                                         snap != null &&
                                         ic.heroID > 0 &&
                                         WemobaLanSession.IsHeroPickedByTeammate(snap, ic.heroID));
                try
                {
                    ic.BeOtherSelected(pickedByTeammate);
                    if (pickedByTeammate)
                    {
                        _teammateGrayedIconIds[icKey] = true;
                        ic.SetHeadEnable(true);
                        if (ic.icon != null)
                        {
                            ic.icon.alpha = 0.45f;
                        }
                        if (ic.border != null)
                        {
                            ic.border.alpha = 0.6f;
                        }
                    }
                    else if (_teammateGrayedIconIds.Remove(icKey))
                    {
                        if (ic.selectedObj != null)
                        {
                            ic.selectedObj.SetActive(false);
                        }
                        bool nativelyLockedOrBanned =
                            (ic.lockObj != null && ic.lockObj.activeSelf) ||
                            (ic.banObj != null && ic.banObj.activeSelf);
                        if (!nativelyLockedOrBanned)
                        {
                            ic.SetHeadEnable(false);
                            if (ic.icon != null && ic.icon.gameObject != null)
                            {
                                PauseEffect.MakeGray(ic.icon.gameObject, false);
                            }
                        }
                        if (ic.icon != null)
                        {
                            ic.icon.alpha = 1.0f;
                        }
                        if (ic.border != null)
                        {
                            ic.border.alpha = 1.0f;
                        }
                    }
                }
                catch
                {
                }
            }
        }

        internal static GameObject SelectionContainer(PVPHeroSelectCtrl ctrl)
        {
            // LAN drafts render the ban bar and expanded grid inside UI_Select.
            if (ctrl.UI_Select != null && ctrl.UI_Select.activeInHierarchy) return ctrl.UI_Select;
            return WemobaLanBpDraft.IsActiveBpRoom(WemobaLanSession.CurrentRoom) ? ctrl.UI_Ban : null;
        }

        internal static BattleChatView SelectionChatView(PVPHeroSelectCtrl ctrl)
        {
            return SelectionContainer(ctrl) == ctrl.UI_Select ? ctrl.chatView : ctrl.banChatView;
        }

        private static void EnsureOnlineHeroSelectChatControls(PVPHeroSelectCtrl ctrl, int teamSize, int roomMapId)
        {
            if (ctrl == null || !SelectionLocked)
            {
                return;
            }
            GameObject container = SelectionContainer(ctrl);
            if (container == null || !container.activeInHierarchy) return;
            bool draft = WemobaLanBpDraft.IsActiveBpRoom(WemobaLanSession.CurrentRoom);
            BattleChatSwitcher button = container == ctrl.UI_Select ? ctrl.chatBtn : ctrl.banChatBtn;
            if (button != null)
            {
                button.inRoom = true;
                button.Show();
            }
            BattleChatView view = SelectionChatView(ctrl);
            if (view != null)
            {
                UIRoot root = FindParentUIRoot(ctrl.transform);
                float height = root != null && root.activeHeight > 0 ? root.activeHeight : 640f;
                float halfWidth = height * Screen.width / (2f * Mathf.Max(1, Screen.height));
                // UI_R occupies the last 246 units. The clip center is 14 units right of ChatView.
                float safeRight = halfWidth * (1f - 2f * WidescreenSafe55.GetSafeInsetRatio());
                float x = draft ? Mathf.Min(400f, safeRight - 152f) : Mathf.Min(232f, safeRight - 402f);
                // One row above the ban strip. The two native scroll origins differ by 42 units.
                float y = draft ? (container == ctrl.UI_Select ? 238f : 280f) : -118f;
                view.transform.localPosition = new Vector3(x, y, 0f);
                BattleChatText chat = view.chatText;
                if (chat != null && chat.panel != null)
                {
                    // Rows are left-aligned. The 234-wide bubble starts 6 units into
                    // the row. Hide the unused avatar column and fit two full 80-unit rows.
                    chat.maxItemCountVis = draft ? 1 : 2;
                    chat.panel.baseClipRegion = new Vector4(18f, 0f, 252f, draft ? 84f : 168f);
                }
                view.Show();
                WemobaBattleChatGuard.HideSelectChatHeads(view);
            }
            if (ctrl.fastChat != null)
            {
                if (!draft && teamSize >= 3 && !WemobaSurrenderAndModeRules.IsAramMap(roomMapId))
                    ctrl.fastChat.Show();
                else ctrl.fastChat.Hide();
            }
        }

        private static void SyncLocalTalentSkillChooseSlots(PVPHeroSelectCtrl ctrl, int teamSize, int roomMapId)
        {
            if (ctrl == null || ctrl.TalentSkillChooseCtrl == null)
            {
                return;
            }
            try
            {
                PVPHeroTalentSkillChooseCtrl choose = ctrl.TalentSkillChooseCtrl;
                if (teamSize < 5)
                {
                    if (choose.TalentSkillObj != null)
                    {
                        choose.TalentSkillObj.SetActive(false);
                    }
                    return;
                }
                choose.ShowTalentSkillBaseOnIDIP();
                if (choose.ItemCtrlList != null && choose.ItemCtrlList.Count > 1 &&
                    choose.ItemCtrlList[1] != null && choose.ItemCtrlList[1].gameObject != null)
                {
                    // Stage A-5 [BUG-P1-05]: Dynamically sync 2nd summoner skill slot across 1901 <-> 1902/1913/1914/1908 switches
                    bool showSecondSlot = (roomMapId != 1901);
                    if (choose.ItemCtrlList[1].gameObject.activeSelf != showSecondSlot)
                    {
                        choose.ItemCtrlList[1].gameObject.SetActive(showSecondSlot);
                    }
                }
            }
            catch
            {
            }
        }

        private static void SyncOnlineHeroSelectSummonerSkills(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, int teamSize, int roomMapId)
        {
            if (WemobaLanBpDraft.IsActiveBpRoom(snap) && snap.Bp.Stage == "BAN") return;
            SyncLocalTalentSkillChooseSlots(ctrl, teamSize, roomMapId);
            if (ctrl == null || ctrl.HerosTalentSkillCtrl == null || snap == null)
            {
                return;
            }
            try
            {
                if (teamSize < 5)
                {
                    ctrl.HerosTalentSkillCtrl.HideTalentSkill();
                    return;
                }

                WemobaLanSession.EnsureNonZeroPvp5v5CountForTalentUI();
                if (BattleServerLogicCtrl.stTeamASkill == null ||
                    BattleServerLogicCtrl.stTeamASkill.astRoleSkillList == null ||
                    BattleServerLogicCtrl.stTeamASkill.astRoleSkillList.Length < 5)
                {
                    BattleServerLogicCtrl.stTeamASkill = CreateSafeTeamRoleSkill(teamSize);
                }
                if (BattleServerLogicCtrl.stTeamBSkill == null ||
                    BattleServerLogicCtrl.stTeamBSkill.astRoleSkillList == null ||
                    BattleServerLogicCtrl.stTeamBSkill.astRoleSkillList.Length < 5)
                {
                    BattleServerLogicCtrl.stTeamBSkill = CreateSafeTeamRoleSkill(teamSize);
                }

                int myServerTeam = (WemobaLanSession.MyTeam == 1) ? 1 : 2;
                int skillCntForMap = (roomMapId == 1901) ? 1 : 2;
                int localStageHero = (ctrl.heroModel != null) ? ctrl.heroModel.heroId : 0;
                bool[] slotHasSkills = new bool[5];

                for (int idx = 0; idx < 5; idx++)
                {
                    CSPlayerRoleSkill slotEntryA = BattleServerLogicCtrl.stTeamASkill.astRoleSkillList[idx];
                    if (slotEntryA == null)
                    {
                        slotEntryA = new CSPlayerRoleSkill();
                        BattleServerLogicCtrl.stTeamASkill.astRoleSkillList[idx] = slotEntryA;
                    }
                    if (slotEntryA.stRoleSkill == null)
                    {
                        slotEntryA.stRoleSkill = new RoleSkillUsed();
                    }
                    if (slotEntryA.stRoleSkill.SkillList == null || slotEntryA.stRoleSkill.SkillList.Length < 2)
                    {
                        slotEntryA.stRoleSkill.SkillList = new int[2];
                    }

                    CSPlayerRoleSkill slotEntryB = BattleServerLogicCtrl.stTeamBSkill.astRoleSkillList[idx];
                    if (slotEntryB != null && slotEntryB.stRoleSkill != null)
                    {
                        slotEntryB.stRoleSkill.iSkillCnt = 0;
                        if (slotEntryB.stRoleSkill.SkillList != null && slotEntryB.stRoleSkill.SkillList.Length >= 2)
                        {
                            slotEntryB.stRoleSkill.SkillList[0] = 0;
                            slotEntryB.stRoleSkill.SkillList[1] = 0;
                        }
                    }

                    if (idx >= teamSize)
                    {
                        slotEntryA.stRoleSkill.iSkillCnt = 0;
                        slotEntryA.stRoleSkill.SkillList[0] = 0;
                        slotEntryA.stRoleSkill.SkillList[1] = 0;
                        slotHasSkills[idx] = false;
                        continue;
                    }

                    int serverSlot = (myServerTeam == 1) ? idx : (teamSize + idx);
                    RoomPlayerView pv = FindPlayerByServerSlot(snap, serverSlot);
                    bool isMe = (pv != null && !pv.IsAi && pv.PlayerId == WemobaLanSession.PlayerId);
                    bool showSlot = false;
                    if (isMe)
                    {
                        showSlot = (localStageHero > 0 || pv.HeroId > 0 || WemobaSurrenderAndModeRules.IsAramMap(roomMapId));
                    }
                    else if (pv != null)
                    {
                        showSlot = (pv.HeroId > 0 || (WemobaSurrenderAndModeRules.IsAramMap(roomMapId) && (pv.Ready || pv.SummonerSkill2 == 1)));
                    }

                    slotHasSkills[idx] = showSlot;
                    if (showSlot)
                    {
                        int packedSum = isMe
                            ? WemobaLanSession.SelectedSummonerSkillId
                            : ((pv != null) ? pv.SummonerSkillId : 101);
                        int s0;
                        int s1;
                        WemobaLanSession.UnpackSummonerSkills(packedSum, out s0, out s1);
                        slotEntryA.ullRoleID = (ulong)(serverSlot + 1);
                        slotEntryA.stRoleSkill.iSkillCnt = skillCntForMap;
                        slotEntryA.stRoleSkill.SkillList[0] = s0;
                        slotEntryA.stRoleSkill.SkillList[1] = (skillCntForMap >= 2) ? s1 : 0;
                    }
                    else
                    {
                        slotEntryA.stRoleSkill.iSkillCnt = 0;
                        slotEntryA.stRoleSkill.SkillList[0] = 0;
                        slotEntryA.stRoleSkill.SkillList[1] = 0;
                    }
                }

                List<TalentSkillItemCtrl> mList = ctrl.HerosTalentSkillCtrl.mTeamSkillList;
                if (mList != null)
                {
                    for (int idx = 0; idx < 5; idx++)
                    {
                        int k0 = idx * 2;
                        int k1 = k0 + 1;
                        bool show0 = slotHasSkills[idx];
                        bool show1 = slotHasSkills[idx] && (skillCntForMap >= 2);
                        if (k0 < mList.Count && mList[k0] != null && mList[k0].gameObject != null)
                        {
                            mList[k0].gameObject.SetActive(show0);
                        }
                        if (k1 < mList.Count && mList[k1] != null && mList[k1].gameObject != null)
                        {
                            mList[k1].gameObject.SetActive(show1);
                        }
                    }
                }

                ctrl.HerosTalentSkillCtrl.UpdateContent(BattleServerLogicCtrl.stTeamASkill, BattleServerLogicCtrl.stTeamBSkill);

                if (mList != null)
                {
                    for (int idx = 0; idx < 5; idx++)
                    {
                        int k0 = idx * 2;
                        int k1 = k0 + 1;
                        bool show0 = slotHasSkills[idx];
                        bool show1 = slotHasSkills[idx] && (skillCntForMap >= 2);
                        if (k0 < mList.Count && mList[k0] != null && mList[k0].gameObject != null && mList[k0].gameObject.activeSelf != show0)
                        {
                            mList[k0].gameObject.SetActive(show0);
                        }
                        if (k1 < mList.Count && mList[k1] != null && mList[k1].gameObject != null && mList[k1].gameObject.activeSelf != show1)
                        {
                            mList[k1].gameObject.SetActive(show1);
                        }
                    }
                }

                List<TalentSkillItemCtrl> eList = ctrl.HerosTalentSkillCtrl.eTeamSkillList;
                if (eList != null)
                {
                    for (int k = 0; k < eList.Count; k++)
                    {
                        if (eList[k] != null && eList[k].gameObject != null && eList[k].gameObject.activeSelf)
                        {
                            eList[k].gameObject.SetActive(false);
                        }
                    }
                }
            }
            catch
            {
            }
        }

        public static void EnterNative3DHeroSelect()
        {
            OpenHeroSelect(false);
        }

        private static void OpenHeroSelect(bool panelsHidden)
        {
            if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.CurrentRoom == null)
            {
                return;
            }
            if (DeferTransition(RoomTransition.Select)) return;
            UIEntryMgr entries = UIEntryMgr.Instance;
            if (entries == null || entries.GetEntryLogic(UIEntryFun.PVT_HEROSELECT) == null ||
                entries.GetEntryLogic(UIEntryFun.PVPTEAM_ENTRY) == null)
            {
                ShowToast("选人界面尚未就绪");
                return;
            }
            bool switching = false;
            bool synchronousSelect = false;
            try
            {
                RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
                int teamSize = (snap.Mode == "1v1") ? 1 : ((snap.Mode == "3v3") ? 3 : 5);
                int mapId = ResolveRoomDisplayMapId(snap);

                WemobaLanSession.EnsureNonZeroPvp5v5CountForTalentUI();
                MainlandPlayType pt = (MainlandPlayType)((teamSize == 1) ? 5 : ((teamSize == 3) ? 7 : 11));
                MobaGameType.mainLandType = pt;
                MobaGameType.gameType = (GameType)0;
                BattleServerLogicCtrl.Default = false;
                BattleServerLogicCtrl.matchType = (MATCH_TYPE)ResolveMatchTypeIntForMap(mapId);
                BattleServerLogicCtrl.iMapID = mapId;
                BattleServerLogicCtrl.myTeam = new int[teamSize];
                BattleServerLogicCtrl.enemyTeam = new int[teamSize];
                BattleServerLogicCtrl.stTeamASkill = CreateSafeTeamRoleSkill(teamSize);
                BattleServerLogicCtrl.stTeamBSkill = CreateSafeTeamRoleSkill(teamSize);

                WemobaLanSession.PickingHeroViaNativeUI = true;
                _reopenHeroSelect = false;
                RoomPlayerView local = FindLocalPlayerInSnapshot(snap);
                _lockedHeroId = local != null && local.SummonerSkill2 == 1 && local.Ready ? local.HeroId : 0;
                _lockRequestedSeq = _roomStateSeq - 1;
                _awaitingUnlockEcho = false;
                _unlockFromHeroId = 0;
                _lastObservedHostPlayerId = snap.HostPlayerId ?? "";
                _lastObserved3DHeroId = 0;
                _lastObserved3DSkinId = -1;
                _nextHeroForbidRefreshTime = 0f;

                switching = true;
                if (!panelsHidden)
                {
                    // Explicitly hide PVPTEAM_ENTRY (0x1d) and UI_PVPTeamPanel even if CurrentEntryLogic changed
                    // (e.g. after viewing FriendDetailNewCtrl inside the room), preventing room/hero-select overlap.
                    UIEntryLogic team = entries.GetEntryLogic(UIEntryFun.PVPTEAM_ENTRY);
                    UIEntryLogic current = entries.CurrentEntryLogic;
                    if (team != null && team != current && team.IsEntryed) team.Hide();
                    if (current != null && current.IsEntryed) current.Hide();
                    HideInterfaceIfActiveOnly("UI_PVPTeamPanel");
                    HideInterfaceIfActiveOnly("FriendDetailNew");
                    HideInterfaceIfActiveOnly("FriendDetail");
                    if (ActiveTeamPanel != null && ActiveTeamPanel.gameObject != null && ActiveTeamPanel.gameObject.activeSelf)
                    {
                        ActiveTeamPanel.gameObject.SetActive(false);
                    }
                    if (DeferTransition(RoomTransition.ShowSelect)) return;
                }
                // Only an empty queue executes the new MultyShow synchronously inside Entry.
                synchronousSelect = WemobaLanSession.PendingUiTransitions.Count == 0;
                entries.Entry(UIEntryFun.PVT_HEROSELECT, null);
                synchronousSelect = false;
                EnsureNonNullCurrentEntryLogic(UIEntryFun.PVT_HEROSELECT);
                BroadcastRegBackImp(_heroSelectBackCallback);
                HideSelectionExitControls(ActiveHeroSelectPanel);
            }
            catch (Exception ex)
            {
                WemobaLanSession.PickingHeroViaNativeUI = false;
                BroadcastRegBackImp(null);
                RestoreSelectionBar();
                Debug.LogWarning("[WemobaLan] EnterNative3DHeroSelect error: " + ex);
                if (switching && WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame &&
                    !WemobaOfflineCustomRoom.IsActive && entries == UIEntryMgr.Instance)
                {
                    if (synchronousSelect) FinishFailedSelectionShow();
                    // Entry sets CurrentEntryLogic before calling the panel and only pushes it afterwards.
                    if (entries.CurrentEntryLogic == entries.GetEntryLogic(UIEntryFun.PVT_HEROSELECT) ||
                        entries.IsStackContainLogic(UIEntryFun.PVT_HEROSELECT))
                        entries.Exit(UIEntryFun.PVT_HEROSELECT);
                    // Pop can expose the hidden team entry. Entry would skip it if still current.
                    entries.CurrentEntryLogic = null;
                    entries.Entry(UIEntryFun.PVPTEAM_ENTRY, null);
                    BroadcastRegBackImp(_roomBackCallback);
                }
                ShowToast("打开选人界面失败");
            }
        }

        private static void FinishFailedSelectionShow()
        {
            object head = null;
            foreach (object item in WemobaLanSession.PendingUiTransitions) { head = item; break; }
            if (head == null) return;
            // Only MultyUIShowInfo enters queueInfo. Match PVTHeroSelectEntryLogic.Entry,
            // never a pending hide or a different panel. Keep live LoadNotify flags intact.
            Type type = head.GetType();
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            if (type.GetField("Status", fields).GetValue(head) != null) return;
            System.Collections.IList panels = (System.Collections.IList)type.GetField("UIs", fields).GetValue(head);
            if (panels.Count != 2 || panels[0] != UIManager.Instance._interface["Money"] ||
                panels[1] != UIManager.Instance._interface["UI_PVPHeroSelect"]) return;
            // A late Money tween must not dequeue the recovery transition a second time.
            type.GetField("ShowFinishCallBack").SetValue(head, null);
            UIShowMgr.Instance.GotoNext();
        }

        internal static RoomPlayerView FindLocalPlayerInSnapshot(RoomSnapshotData snap)
        {
            if (snap == null || snap.Players == null) return null;
            for (int i = 0; i < snap.Players.Count; i++)
            {
                RoomPlayerView p = snap.Players[i];
                if (p != null && !p.IsAi && p.PlayerId == WemobaLanSession.PlayerId)
                {
                    return p;
                }
            }
            return null;
        }

        private static PVPHeroSelectCtrl _layoutOwner;
        private static UIPanel _buttonPanel, _skinClip;
        private static Vector3 _buttonOrigin;
        private static int _buttonDepth;
        private static bool _buttonRaised;
        private static BoxCollider _buttonHit;
        private static Vector3 _hitSize;

        private static void OnHeroListToggled(GameObject button)
        {
            LayoutHeroListButton(_layoutOwner);
        }

        internal static void TrackHeroListButton(PVPHeroSelectCtrl ctrl)
        {
            UntrackHeroListButton(_layoutOwner);
            _layoutOwner = ctrl;
            if (ctrl != null && ctrl.heroListBtn != null)
                UIEventListener.Get(ctrl.heroListBtn).onClick += OnHeroListToggled;
            LayoutHeroListButton(ctrl);
        }

        internal static void UntrackHeroListButton(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl != _layoutOwner) return;
            if (ctrl != null)
            {
                if (ctrl.heroListBtn != null) UIEventListener.Get(ctrl.heroListBtn).onClick -= OnHeroListToggled;
                ClearHeadNicknames(ctrl.myTeam);
                ClearHeadNicknames(ctrl.enemyTeam);
            }
            RestoreHeroListButton();
            _layoutOwner = null;
            _skinClip = null;
        }

        private static void RestoreHeroListButton()
        {
            if (!_buttonRaised) return;
            if (_buttonPanel != null)
            {
                _buttonPanel.transform.localPosition = _buttonOrigin;
                _buttonPanel.depth = _buttonDepth;
            }
            if (_buttonHit != null) _buttonHit.size = _hitSize;
            _buttonHit = null;
            _buttonRaised = false;
            _buttonPanel = null;
        }

        internal static void LayoutHeroListButton(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null || ctrl != _layoutOwner) return;
            GameObject button = ctrl.heroListBtn;
            if (button == null || ctrl.heroListisShow || ctrl.skinList == null ||
                !ctrl.skinList.gameObject.activeInHierarchy || ctrl.skinList.scrollView == null)
            {
                RestoreHeroListButton();
                return;
            }
            if (_skinClip == null) _skinClip = ctrl.skinList.scrollView.GetComponent(typeof(UIPanel)) as UIPanel;
            if (_skinClip == null) return;
            Transform parent = button.transform.parent;
            Vector4 clip = _skinClip.finalClipRegion;
            if (clip.z <= 0f) return;
            if (!_buttonRaised)
            {
                _buttonOrigin = button.transform.localPosition;
                _buttonPanel = button.GetComponent(typeof(UIPanel)) as UIPanel;
                UIWidget widget = button.GetComponentInChildren(typeof(UIWidget)) as UIWidget;
                if (_buttonPanel == null && (widget == null || widget.panel == null)) return;
                _buttonDepth = _buttonPanel != null ? _buttonPanel.depth : widget.panel.depth;
                _buttonHit = button.GetComponent(typeof(BoxCollider)) as BoxCollider;
                if (_buttonHit != null)
                {
                    _hitSize = _buttonHit.size;
                    _buttonHit.size = new Vector3(48f, 110f, _hitSize.z);
                }
                if (_buttonPanel == null)
                {
                    _buttonPanel = button.AddComponent(typeof(UIPanel)) as UIPanel;
                    Component[] widgets = button.GetComponentsInChildren(typeof(UIWidget), true);
                    for (int i = 0; i < widgets.Length; i++) ((UIWidget)widgets[i]).ParentHasChanged();
                }
                _buttonPanel.depth = Math.Min(2999, Math.Max(2450, _skinClip.depth + 1));
                _buttonRaised = true;
            }
            // PanelRight moves during the native tween, so compare in its current space.
            float right = parent.InverseTransformPoint(_skinClip.transform.TransformPoint(
                new Vector3(clip.x + clip.z * .5f, clip.y, 0f))).x;
            Vector3 target = _buttonOrigin;
            target.x = right + 34f;
            if (button.transform.localPosition != target) button.transform.localPosition = target;
        }

        public static void EnsureHeroSelectBackBtnAboveSkinList(PVPHeroSelectCtrl ctrl)
        {
            LayoutHeroListButton(ctrl);
            if (ctrl == null)
            {
                return;
            }
            try
            {
                if (SelectionLocked)
                {
                    HideSelectionExitControls(ctrl);
                }
                else if (ctrl.backBtn != null)
                {
                    // UI_PVPHeroSelect lives on UILayer.Interface2 (base depth 2000; Black=2200, HeroList=2006, skin=2002, pvpStone=4002).
                    // Place backBtn's UIPanel above all non-popup panels (< 3000) so it renders and raycasts above skin/HeroList/Black,
                    // while staying below pvpStone (4002) and modal dialogs (5000+).
                    int maxContentPanelDepth = 2200;
                    Component[] panels = ctrl.gameObject.GetComponentsInChildren(typeof(UIPanel), true);
                    if (panels != null)
                    {
                        for (int i = 0; i < panels.Length; i++)
                        {
                            UIPanel p = panels[i] as UIPanel;
                            if (p != null && p.gameObject != ctrl.backBtn && p.depth < 3000 && p.depth > maxContentPanelDepth)
                            {
                                maxContentPanelDepth = p.depth;
                            }
                        }
                    }

                    UIPanel bp = ctrl.backBtn.GetComponent(typeof(UIPanel)) as UIPanel;
                    if (bp == null)
                    {
                        bp = ctrl.backBtn.AddComponent(typeof(UIPanel)) as UIPanel;
                    }
                    if (bp != null)
                    {
                        bp.depth = Math.Max(2500, maxContentPanelDepth + 50);
                        bp.clipping = UIDrawCall.Clipping.None;
                    }

                    Component[] widgets = ctrl.backBtn.GetComponentsInChildren(typeof(UIWidget), true);
                    if (widgets != null && widgets.Length > 0)
                    {
                        int minDepth = int.MaxValue;
                        for (int i = 0; i < widgets.Length; i++)
                        {
                            UIWidget w = widgets[i] as UIWidget;
                            if (w != null && w.depth < minDepth)
                            {
                                minDepth = w.depth;
                            }
                        }
                        int delta = (minDepth < 300) ? (300 - minDepth) : 0;
                        if (delta > 0)
                        {
                            for (int i = 0; i < widgets.Length; i++)
                            {
                                UIWidget w = widgets[i] as UIWidget;
                                if (w != null)
                                {
                                    w.depth += delta;
                                }
                            }
                        }
                    }

                    BoxCollider bc = ctrl.backBtn.GetComponent(typeof(BoxCollider)) as BoxCollider;
                    if (bc != null)
                    {
                        bc.enabled = true;
                        if (bc.size.x < 120f || bc.size.y < 48f)
                        {
                            bc.size = new Vector3(166f, 60f, 0f);
                        }
                    }

                    // Restore native prefab localPosition (279, -285, 0) clear of the left hero portrait column.
                    ctrl.backBtn.transform.localPosition = ctrl.backBtn.transform.parent == ctrl.UI_Select.transform
                        ? new Vector3(-290f, -285f, 0f) : new Vector3(279f, -285f, 0f);
                }

                if (ctrl.skinList != null)
                {
                    ctrl.skinList.transform.localPosition = new Vector3(-295f, -34f, 0f);
                    ctrl.skinList.transform.localScale = new Vector3(0.84f, 0.84f, 1f);
                }
            }
            catch
            {
            }
        }

        public static void OnHeroSelectShown(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null)
            {
                return;
            }
            if (!SelectionLocked)
            {
                // Stage A-5 [BUG-P1-05]: Clean up cached online chat controls and refresh 2nd summoner skill slot
                // when UI_PVPHeroSelect is reused in offline single-player mode after leaving an online room.
                try
                {
                    RestoreHeroSelectVisuals(ctrl);
                    if (!WemobaOfflineCustomRoom.IsActive)
                    {
                        BroadcastRegBackImp(null);
                        BroadcastDisableBack(false);
                        if (ctrl.backBtn != null)
                        {
                            ctrl.backBtn.SetActive(true);
                        }
                    }
                    if (ctrl.chatBtn != null)
                    {
                        ctrl.chatBtn.inRoom = false;
                        ctrl.chatBtn.Hide();
                    }
                    if (ctrl.chatView != null)
                    {
                        ctrl.chatView.Hide();
                    }
                    if (ctrl.banChatBtn != null)
                    {
                        ctrl.banChatBtn.inRoom = false;
                        ctrl.banChatBtn.Hide();
                    }
                    if (ctrl.banChatView != null) ctrl.banChatView.Hide();
                    if (ctrl.fastChat != null)
                    {
                        ctrl.fastChat.Hide();
                    }
                    if (ctrl.TalentSkillChooseCtrl != null &&
                        ctrl.TalentSkillChooseCtrl.ItemCtrlList != null &&
                        ctrl.TalentSkillChooseCtrl.ItemCtrlList.Count > 1 &&
                        ctrl.TalentSkillChooseCtrl.ItemCtrlList[1] != null &&
                        ctrl.TalentSkillChooseCtrl.ItemCtrlList[1].gameObject != null)
                    {
                        ctrl.TalentSkillChooseCtrl.ItemCtrlList[1].gameObject.SetActive(BattleServerLogicCtrl.iMapID != 1901);
                    }
                    EnsureHeroSelectBackBtnAboveSkinList(ctrl);
                }
                catch
                {
                }
                return;
            }
            ActiveHeroSelectPanel = ctrl;
            _reopenHeroSelect = false;
            HideInterfaceIfActiveOnly("UI_PVPTeamPanel");
            if (ActiveTeamPanel != null && ActiveTeamPanel.gameObject != null && ActiveTeamPanel.gameObject.activeSelf)
            {
                ActiveTeamPanel.gameObject.SetActive(false);
            }
            Messenger.RemoveListener("Event_NotifyRefreshTalentSkillFromData", OnTalentSkillConfirmed);
            BroadcastRegBackImp(_heroSelectBackCallback);
            try
            {
                // Disable offline difficulty toggles and legacy server controls.
                HideOnlineDifficulty(ctrl);
                EnsureOnlineHeroIconsClickBound(ctrl);
                if (ctrl.centerBtn != null) ctrl.centerBtn.SetActive(false);
                if (ctrl.centerTxt != null) ctrl.centerTxt.SetActive(false);
                if (!WemobaSurrenderAndModeRules.IsAramMap(WemobaLanSession.CurrentRoom.MapId))
                {
                    ctrl.dldPanel.SetActive(false);
                    ctrl.dldBtn.SetActive(false);
                }
                if (ctrl.cloneSelectBtn != null) ctrl.cloneSelectBtn.SetActive(false);
                if (ctrl.cloneCancelBtn != null) ctrl.cloneCancelBtn.SetActive(false);
                if (ctrl.UI_Ban != null) ctrl.UI_Ban.SetActive(false);
                if (ctrl.BanInfo != null) ctrl.BanInfo.SetActive(false);
                if (ctrl.UI_Select != null) ctrl.UI_Select.SetActive(true);
                HideSelectionExitControls(ctrl);
                if (ctrl.startBtn != null) ctrl.startBtn.SetActive(true);

                // Cancel any native timer that could call BattleServerLogicCtrl.QuitPvc()
                ctrl.CancelInvoke("showCountDown");
                ctrl.CancelInvoke("showTime");
                if (ctrl.timeClip != null) ctrl.timeClip.SetActive(false);
                if (ctrl.timeClip2 != null) ctrl.timeClip2.SetActive(false);
                if (ctrl.timeTxt != null) ctrl.timeTxt.text = "vs";

                RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
                int teamSize = (snap != null && snap.Mode == "1v1") ? 1 : ((snap != null && snap.Mode == "3v3") ? 3 : 5);
                int roomMapId = (snap != null)
                    ? ResolveRoomDisplayMapId(snap)
                    : 1902;
                EnsureOnlineHeroSelectChatControls(ctrl, teamSize, roomMapId);
                RoomPlayerView me = FindLocalPlayerInSnapshot(snap);

                if (WemobaLanBpDraft.IsActiveBpRoom(snap))
                {
                    if (ctrl.heroModel != null && ctrl.heroModel.heroId != 0)
                    {
                        ctrl.heroModel.RemoveHero();
                    }
                    if (ctrl.heroInfoObj != null) ctrl.heroInfoObj.SetActive(false);
                    _lastObserved3DHeroId = 0;
                    _lastObserved3DSkinId = -1;
                }
                else if (WemobaSurrenderAndModeRules.IsAramMap(roomMapId))
                {
                    RefreshAram(ctrl, snap);
                }
                else if (snap != null && snap.ClonePhase == 2)
                {
                    BindCloneHero(ctrl, snap);
                }
                else if (me != null && me.HeroId > 0 && ctrl.heroModel != null && (me.SummonerSkill2 == 1 || IsSelecting(snap)))
                {
                    if (ctrl.heroModel.heroId != me.HeroId && ctrl.heroList != null)
                    {
                        for (int i = 0; i < ctrl.heroList.Count; i++)
                        {
                            PVPHeroIconCtrl icon = ctrl.heroList[i];
                            if (icon == null || icon.heroID != me.HeroId) continue;
                            ctrl.SelectHeroFuc(icon.gameObject);
                            break;
                        }
                    }
                    if (ctrl.heroModel.heroId == me.HeroId && me.SkinId > 0 && ctrl.heroModel.heroSkin != (uint)me.SkinId)
                        ctrl.heroModel.SetHeroModel(HeroSkinMgr.GetSkinDesc(me.SkinId));
                    _lastObserved3DHeroId = ctrl.heroModel.heroId;
                    _lastObserved3DSkinId = (int)ctrl.heroModel.heroSkin;
                }
                else if (ctrl.heroModel != null && ctrl.heroModel.heroId > 0)
                {
                    // In non-Clone modes, if native singleInit() defaulted onto a hero already held by a same-team teammate,
                    // automatically switch the local unready preview to the first available hero in heroList.
                    if (roomMapId != 1914 &&
                        (me == null || !me.Ready) &&
                        WemobaLanSession.IsHeroPickedByTeammate(snap, ctrl.heroModel.heroId) &&
                        ctrl.heroList != null)
                    {
                        for (int i = 0; i < ctrl.heroList.Count; i++)
                        {
                            PVPHeroIconCtrl candidate = ctrl.heroList[i];
                            if (candidate != null &&
                                candidate.heroID > 0 &&
                                candidate.gameObject != null &&
                                (candidate.lockObj == null || !candidate.lockObj.activeSelf) &&
                                (candidate.banObj == null || !candidate.banObj.activeSelf) &&
                                WemobaLanDetRandom.IsValidPlayableHero(candidate.heroID) &&
                                !WemobaLanSession.IsHeroPickedByTeammate(snap, candidate.heroID))
                            {
                                ctrl.SelectHeroFuc(candidate.gameObject);
                                break;
                            }
                        }
                    }

                    _lastObserved3DHeroId = ctrl.heroModel.heroId;
                    _lastObserved3DSkinId = (int)ctrl.heroModel.heroSkin;
                    if (!WemobaLanSession.IsHeroPickedByTeammate(snap, _lastObserved3DHeroId) &&
                        (me == null || me.HeroId != _lastObserved3DHeroId || me.SkinId != _lastObserved3DSkinId))
                    {
                        WemobaLanSession.RequestSelectHero(_lastObserved3DHeroId, _lastObserved3DSkinId, false, 1);
                    }
                }

                AdaptHeroSelect21x9(ctrl);
                EnsureHeroSelectBackBtnAboveSkinList(ctrl);
                EnsureOnlineHeroSelectGem(ctrl);
                RefreshHeroSelectStage(ctrl);
                Messenger.AddListener("Event_NotifyRefreshTalentSkillFromData", OnTalentSkillConfirmed);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] OnHeroSelectShown error: " + ex);
            }
        }

        private static void EnsureOnlineHeroSelectGem(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null) return;
            try
            {
                // Keep native stoneCtrl visible and synced to selected hero's clamped Lv5 gem page.
                WemobaShopAndGems.ClampPlayerGemPagesToMaxLv5();
                if (ctrl.stoneCtrl != null && ctrl.stoneCtrl.gameObject != null)
                {
                    ctrl.stoneCtrl.gameObject.SetActive(true);
                    int curHero = (ctrl.heroModel != null && ctrl.heroModel.heroId > 0) ? ctrl.heroModel.heroId : WemobaLanSession.SelectedHeroId;
                    if (curHero > 0)
                    {
                        ctrl.stoneCtrl.ChangeHeroUseShceme(curHero);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] EnsureOnlineHeroSelectGem error: " + ex.Message);
            }
        }

        public static void OnHeroSelectHidden(PVPHeroSelectCtrl ctrl)
        {
            RestoreHeroSelectVisuals(ctrl);
            if (ActiveHeroSelectPanel == ctrl)
            {
                Messenger.RemoveListener("Event_NotifyRefreshTalentSkillFromData", OnTalentSkillConfirmed);
                ActiveHeroSelectPanel = null;
            }
            if (SelectionLocked)
            {
                // Native Exit can hide the panel synchronously. Restore it after the stack unwinds.
                _reopenHeroSelect = true;
                HandleHeroSelectBackOut();
            }
        }

        public static void ResolveLocalStageHeroConflict()
        {
            PVPHeroSelectCtrl ctrl = ActiveHeroSelectPanel;
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            if (WemobaLanBpDraft.IsActiveBpRoom(snap)) return;
            if (ctrl == null || snap == null || !SelectionLocked)
            {
                return;
            }
            int roomMapId = ResolveRoomDisplayMapId(snap);
            if (roomMapId == 1914 || WemobaSurrenderAndModeRules.IsAramMap(roomMapId))
            {
                return;
            }
            RoomPlayerView me = FindLocalPlayerInSnapshot(snap);
            int stageHeroId = (ctrl.heroModel != null) ? ctrl.heroModel.heroId : 0;
            // A delayed rejection carries no hero ID. Only roll back a conflict still on stage.
            if (stageHeroId > 0 && !WemobaLanSession.IsHeroPickedByTeammate(snap, stageHeroId))
            {
                return;
            }

            // Prefer rolling back to server snapshot's own hero if valid and uncontested; otherwise first free icon in heroList
            _lockedHeroId = 0;
            WemobaLanSession.HostWaitingAutoStart = false;
            int fallbackHeroId = (me != null && me.HeroId > 0 && !WemobaLanSession.IsHeroPickedByTeammate(snap, me.HeroId))
                ? me.HeroId
                : 0;

            PVPHeroIconCtrl chosen = null;
            if (ctrl.heroList != null)
            {
                if (fallbackHeroId > 0)
                {
                    for (int i = 0; i < ctrl.heroList.Count; i++)
                    {
                        PVPHeroIconCtrl ic = ctrl.heroList[i];
                        if (ic != null && ic.heroID == fallbackHeroId && ic.gameObject != null)
                        {
                            chosen = ic;
                            break;
                        }
                    }
                }
                if (chosen == null)
                {
                    for (int i = 0; i < ctrl.heroList.Count; i++)
                    {
                        PVPHeroIconCtrl ic = ctrl.heroList[i];
                        if (ic != null && ic.heroID > 0 && ic.gameObject != null &&
                            (ic.lockObj == null || !ic.lockObj.activeSelf) &&
                            (ic.banObj == null || !ic.banObj.activeSelf) &&
                            WemobaLanDetRandom.IsValidPlayableHero(ic.heroID) &&
                            !WemobaLanSession.IsHeroPickedByTeammate(snap, ic.heroID))
                        {
                            chosen = ic;
                            break;
                        }
                    }
                }
            }

            int rolledHero = fallbackHeroId;
            int rolledSkin = rolledHero > 0 && me.SkinId > 0 && WemobaLanDetRandom.IsValidSkinForHero(rolledHero, me.SkinId)
                ? me.SkinId : 0;
            if (chosen != null)
            {
                ctrl.SelectHeroFuc(chosen.gameObject);
                rolledHero = chosen.heroID;
                rolledSkin = ctrl.heroModel != null && ctrl.heroModel.heroId == rolledHero ? (int)ctrl.heroModel.heroSkin : 0;
            }
            else
            {
                Debug.LogWarning("[WemobaLan] ResolveLocalStageHeroConflict: no free hero icon available, stageHero=" + stageHeroId + " fallback=" + fallbackHeroId);
            }

            // SelectHeroFuc can reject the icon. Use the same recovery for an absent icon.
            if (ctrl.heroModel != null && (chosen == null || ctrl.heroModel.heroId != rolledHero))
            {
                ctrl.heroModel.RemoveHero();
                if (rolledHero > 0)
                {
                    HeroSkinDesc desc = rolledSkin > 0 ? HeroSkinMgr.GetSkinDesc(rolledSkin) : null;
                    if (desc == null)
                    {
                        HeroDescCompress cfg = HeroCache.GetHeroConfigByID(rolledHero);
                        if (cfg != null && cfg.stDefaultSkin != null && cfg.stDefaultSkin.iSkinID > 0)
                            desc = HeroSkinMgr.GetSkinDesc(cfg.stDefaultSkin.iSkinID);
                    }
                    if (desc != null) ctrl.heroModel.SetHeroModel(desc);
                }
                else
                {
                    if (ctrl.heroInfoObj != null) ctrl.heroInfoObj.SetActive(false);
                    if (ctrl.nameTxt != null) ctrl.nameTxt.text = "";
                }
                ctrl.heroModel.heroId = rolledHero;
                ctrl.heroModel.heroSkin = (uint)rolledSkin;
            }
            _lastObserved3DHeroId = rolledHero;
            _lastObserved3DSkinId = rolledSkin;
            WemobaLanSession.SelectedHeroId = rolledHero;
            WemobaLanSession.SelectedSkinId = rolledSkin;
            if (rolledHero > 0) WemobaLanSession.SyncLocalSummonerSkillFromTalentMgr(rolledHero);
            if (rolledHero > 0 || (me != null && me.HeroId != 0))
                WemobaLanSession.RequestSelectHero(rolledHero, rolledSkin, false, 1);
        }

        private static void RefreshStandardHeroSelectButton(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, bool isHost)
        {
            int readyHumans = 0;
            int totalHumans = 0;
            int reconnectingHumans = 0;
            RoomPlayerView me = FindLocalPlayerInSnapshot(snap);
            bool amIReady = StageReady(snap, me);
            if (snap.Players != null)
            {
                for (int i = 0; i < snap.Players.Count; i++)
                {
                    RoomPlayerView p = snap.Players[i];
                    if (p != null && !p.IsAi)
                    {
                        totalHumans++;
                        if (!p.Connected)
                        {
                            reconnectingHumans++;
                        }
                        else if (StageReady(snap, p))
                        {
                            readyHumans++;
                        }
                    }
                }
            }

            if (snap.ClonePhase != 0)
            {
                WemobaLanSession.HostWaitingAutoStart = false;
                string caption = snap.ClonePhase == 2 ? "锁定出战" : "确认投票";
                if (amIReady) caption = "已就绪(" + readyHumans + "/" + totalHumans + ")";
                WemobaLanBpDraft.SetStartButtonText(ctrl.startBtn, caption, !amIReady);
                return;
            }

            // Stage A-5 [BUG-P1-02]: If simultaneous click lost the race to a teammate, roll back 3D stage model automatically
            if (!amIReady &&
                ResolveRoomDisplayMapId(snap) != 1914 &&
                ctrl.heroModel != null &&
                ctrl.heroModel.heroId > 0 &&
                WemobaLanSession.IsHeroPickedByTeammate(snap, ctrl.heroModel.heroId))
            {
                ResolveLocalStageHeroConflict();
            }

            // Guard against host transfer mid-hero-select auto-setting new host Ready=true before explicit lock
            bool hostChanged = !string.IsNullOrEmpty(_lastObservedHostPlayerId) &&
                               !string.IsNullOrEmpty(snap.HostPlayerId) &&
                               _lastObservedHostPlayerId != snap.HostPlayerId;
            if (!string.IsNullOrEmpty(snap.HostPlayerId))
            {
                _lastObservedHostPlayerId = snap.HostPlayerId;
            }
            if (hostChanged && isHost && me != null && me.Ready && _lockedHeroId == 0 && WemobaLanSession.PickingHeroViaNativeUI)
            {
                int curStageHero = (ctrl.heroModel != null && ctrl.heroModel.heroId > 0) ? ctrl.heroModel.heroId : WemobaLanSession.SelectedHeroId;
                int curStageSkin = (ctrl.heroModel != null && ctrl.heroModel.heroId > 0) ? (int)ctrl.heroModel.heroSkin : WemobaLanSession.SelectedSkinId;
                WemobaLanSession.HostWaitingAutoStart = false;
                WemobaLanSession.RequestSelectHero(curStageHero, curStageSkin, false, 1);
                amIReady = false;
            }

            // Keep HostWaitingAutoStart synced even if host transferred mid-hero-select after the new host had already locked!
            if (isHost && amIReady && _lockedHeroId > 0 && readyHumans < totalHumans)
            {
                WemobaLanSession.HostWaitingAutoStart = true;
            }

            string count = "(" + readyHumans + "/" + totalHumans + ")";
            string text = !amIReady ? "锁定出战" :
                !isHost ? "已就绪" + count :
                reconnectingHumans > 0 ? "等待重连" + count :
                readyHumans < totalHumans ? "强制开局" + count : "立即开局" + count;
            WemobaLanBpDraft.SetStartButtonText(ctrl.startBtn, text, true);
        }

        private static PVPHeroSelectCtrl _clonePanel;

        private static void ResetCloneSelection()
        {
            if (_cloneHint != null) UnityEngine.Object.Destroy(_cloneHint.gameObject);
            if (_cloneListHidden && _clonePanel != null)
            {
                if (_clonePanel.heroListObj != null) _clonePanel.heroListObj.SetActive(_cloneListVisible);
                if (_clonePanel.heroListBtn != null) _clonePanel.heroListBtn.SetActive(_cloneButtonVisible);
            }
            _clonePanel = null;
            _cloneHint = null;
            _cloneHintPhase = 0;
            _cloneBoundDeadline = 0;
            _cloneListHidden = false;
        }

        private static long _cloneBoundDeadline;
        private static bool _bindingClone, _cloneListHidden, _cloneListVisible, _cloneButtonVisible;
        private static UILabel _cloneHint;
        private static int _cloneSeconds, _cloneHintPhase;

        private static void BindCloneHero(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap)
        {
            if (_bindingClone || ctrl.heroModel == null) return;
            RoomPlayerView me = FindLocalPlayerInSnapshot(snap);
            if (me == null || me.HeroId <= 0) return;
            if (_cloneBoundDeadline == snap.CloneDeadlineMs && ctrl.heroModel.heroId == me.HeroId) return;
            if (!_cloneListHidden)
            {
                _cloneListHidden = true;
                _cloneListVisible = ctrl.heroListObj != null && ctrl.heroListObj.activeSelf;
                _cloneButtonVisible = ctrl.heroListBtn != null && ctrl.heroListBtn.activeSelf;
            }
            _bindingClone = true;
            try
            {
                _lockedHeroId = 0;
                WemobaLanSession.HostWaitingAutoStart = false;
                if (ctrl.heroListisShow) ctrl.changeHeroListFuc(null);
                HeroDataCS data = new HeroDataCS();
                data.wID = (ushort)me.HeroId;
                data.dwUsingSkin = (uint)me.SkinId;
                MBHeroData hero = MBHeroData.CreateHeroDataBySeverData(data);
                ctrl.heroModel.gameObject.SetActive(true);
                ctrl.HeroSelected(hero);
                if (me.SkinId > 0 && ctrl.heroModel.heroSkin != (uint)me.SkinId)
                    ctrl.heroModel.SetHeroModel(HeroSkinMgr.GetSkinDesc(me.SkinId));
                if (ctrl.skinList != null)
                {
                    ctrl.skinList.gameObject.SetActive(true);
                    ctrl.skinList.ShowSkinList(hero, ctrl.heroModel, me.SkinId, ShowSkinFrom.PvpSelect);
                }
                EnsureOnlineHeroSelectGem(ctrl);
                RestoreSelection(snap);
                _cloneBoundDeadline = snap.CloneDeadlineMs;
            }
            finally { _bindingClone = false; }
            if (!WemobaLanSession.AreStoneArraysEqual(WemobaLanSession.GetLocalClampedStoneIds(), me.StoneIds))
                SendStoneSelection();
        }

        private static void TickCloneSelection(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap)
        {
            if (_clonePanel != ctrl)
            {
                ResetCloneSelection();
                _clonePanel = ctrl;
            }
            if (snap.ClonePhase == 2)
            {
                BindCloneHero(ctrl, snap);
                if (ctrl.heroListObj != null && ctrl.heroListObj.activeSelf) ctrl.heroListObj.SetActive(false);
                if (ctrl.heroListBtn != null && ctrl.heroListBtn.activeSelf) ctrl.heroListBtn.SetActive(false);
            }
            int seconds = (int)Math.Max(0L, (snap.CloneDeadlineMs - snap.CloneServerOffsetMs - LanProtocol.NowUnixMs() + 999L) / 1000L);
            if (_cloneHint != null && _cloneSeconds == seconds && _cloneHintPhase == snap.ClonePhase) return;
            if (_cloneHint == null)
            {
                _cloneHint = WemobaHomeThemeDrawer.CreateLabel(ctrl.UI_Select, "CloneCountdown", 0, 184, 440, 32, 21,
                    "", new Color(1f, .88f, .56f), NGUIText.Alignment.Center, 90, ctrl.UI_Select.layer);
                if (_cloneHint.trueTypeFont == null && _cloneHint.bitmapFont == null && ctrl.dldBtnTxt != null)
                {
                    if (ctrl.dldBtnTxt.trueTypeFont != null) _cloneHint.trueTypeFont = ctrl.dldBtnTxt.trueTypeFont;
                    else _cloneHint.bitmapFont = ctrl.dldBtnTxt.bitmapFont;
                }
            }
            _cloneHintPhase = snap.ClonePhase;
            _cloneSeconds = seconds;
            _cloneHint.text = (snap.ClonePhase == 2 ? "克隆英雄已锁定，可更换召唤师技能" : "选择英雄并确认投票") + " (" + seconds + "s)";
        }

        private static void RefreshAram(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap)
        {
            if (!snap.Aram.Active) return;
            RoomPlayerView me = FindLocalPlayerInSnapshot(snap);
            if (me == null || me.HeroId <= 0) return;
            if (_lastObserved3DHeroId != me.HeroId && !me.Ready)
            {
                _lockedHeroId = 0;
                WemobaLanSession.HostWaitingAutoStart = false;
            }
            WemobaLanAramBenchUI.Show(ctrl, false, me.HeroId, me.SkinId,
                snap.Aram.RerollsLeftBySlot[me.Slot], snap.Aram.RerollsGrantedBySlot[me.Slot],
                me.Team == 1 ? snap.Aram.BlueBench : snap.Aram.RedBench);
            _lastObserved3DHeroId = me.HeroId;
            _lastObserved3DSkinId = (int)ctrl.heroModel.heroSkin;
        }

        public static void RefreshHeroSelectStage(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null || !WemobaLanSession.IsOnlineRoom || WemobaLanSession.CurrentRoom == null)
            {
                return;
            }
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            if (snap.ClonePhase != 0) TickCloneSelection(ctrl, snap);
            if (snap.Aram.Active) RefreshAram(ctrl, snap);
            int teamSize = (snap.Mode == "1v1") ? 1 : ((snap.Mode == "3v3") ? 3 : 5);
            bool myTeamIsBlue = (WemobaLanSession.MyTeam == 1);
            bool isHost = WemobaLanSession.IsHost();

            try
            {
                HideOnlineDifficulty(ctrl);
                EnsureOnlineHeroIconsClickBound(ctrl);
                if (!WemobaLanBpDraft.IsActiveBpRoom(snap))
                {
                    RefreshStandardHeroSelectButton(ctrl, snap, isHost);
                }
                else
                {
                    WemobaLanBpDraft.RefreshHeroSelectBp(ctrl, snap);
                }

                // Align "my slot" highlight frame (myIconBg) to local player's actual team slot instead of offline hardcoded index 0
                int myLocalIdxInSide = myTeamIsBlue ? WemobaLanSession.MySlot : (WemobaLanSession.MySlot - teamSize);
                if (ctrl.myIconBg != null && ctrl.myTeam != null)
                {
                    if (myLocalIdxInSide >= 0 && myLocalIdxInSide < teamSize && myLocalIdxInSide < ctrl.myTeam.Length &&
                        ctrl.myTeam[myLocalIdxInSide] != null && ctrl.myTeam[myLocalIdxInSide].transform != null &&
                        ctrl.myTeam[myLocalIdxInSide].transform.parent != null)
                    {
                        ctrl.myIconBg.SetActive(true);
                        ctrl.myIconBg.transform.localPosition = ctrl.myTeam[myLocalIdxInSide].transform.parent.localPosition;
                    }
                }

                int roomMapId = ResolveRoomDisplayMapId(snap);
                EnsureOnlineHeroSelectChatControls(ctrl, teamSize, roomMapId);
                UpdateHeroSelectSideHeads(ctrl.myTeam, snap, myTeamIsBlue ? 1 : 2, teamSize);
                UpdateHeroSelectSideHeads(ctrl.enemyTeam, snap, myTeamIsBlue ? 2 : 1, teamSize);
                SyncOnlineHeroSelectSummonerSkills(ctrl, snap, teamSize, roomMapId);
                if (WemobaLanBpDraft.IsActiveBpRoom(snap))
                {
                    WemobaLanBpDraft.RefreshSwapButtons(ctrl, snap);
                }
                else
                {
                    SyncHeroSelectTeammateForbidVisuals(ctrl, snap, roomMapId);
                }
            }
            catch
            {
            }
        }

        private static void ClearHeroHeadSlotVisuals(PVPHeroHeadCtrl head, bool readyFlag)
        {
            if (head == null) return;
            head.HeroID = 0;
            head.memberData = null;
            if (head.icon != null)
            {
                head.icon.alpha = 1.0f;
                head.icon.material = null;
                head.icon.mainTexture = null;
            }
            if (head.cancelIcon != null)
            {
                UnbindKickSlotClick(head.cancelIcon);
                head.cancelIcon.SetActive(false);
            }
            if (head.callingTag != null)
            {
                head.callingTag.SetActive(false);
            }
            if (head.vStateClip != null)
            {
                head.vStateClip.SetActive(false);
            }
            head.ReadyHero(readyFlag);
        }

        private static void ClearHeadNicknames(PVPHeroHeadCtrl[] heads)
        {
            if (heads == null) return;
            for (int i = 0; i < heads.Length; i++)
                if (heads[i] != null) RefreshHeadNickname(heads[i], null);
        }

        private static void RefreshHeadNickname(PVPHeroHeadCtrl head, RoomPlayerView player)
        {
            const string key = "WemobaNickname";
            Transform child = head.transform.Find(key);
            string name = player == null ? "" : player.Nickname;
            if (string.IsNullOrEmpty(name))
            {
                if (child != null) ((UILabel)child.GetComponent(typeof(UILabel))).text = "";
                return;
            }
            UILabel label;
            if (child != null) label = (UILabel)child.GetComponent(typeof(UILabel));
            else
            {
                WemobaHomeThemeDrawer.HarvestFont(head.transform.root.gameObject);
                label = WemobaHomeThemeDrawer.CreateLabel(head.gameObject, key, 0, -94, 86, 20, 16,
                    "", Color.white, NGUIText.Alignment.Center, 90, head.gameObject.layer);
                label.supportEncoding = false;
                label.maxLineCount = 1;
            }
            if (name.Length > 8) name = name.Substring(0, name[6] >= 0xd800 && name[6] <= 0xdbff ? 6 : 7) + "…";
            label.text = name;
        }

        private static int SideHeadHero(RoomSnapshotData snap, RoomPlayerView pv, bool mySide, out bool hover)
        {
            PVPHeroSelectCtrl ctrl = ActiveHeroSelectPanel;
            if (mySide && pv != null && !pv.IsAi && !StageReady(snap, pv) && pv.Slot == WemobaLanSession.MySlot &&
                pv.PlayerId == WemobaLanSession.PlayerId && snap.ClonePhase != 2 && IsStandardSelection(snap) &&
                ctrl != null && ctrl.heroModel != null)
            {
                int hero = ctrl.heroModel.heroId;
                if (hero > 0 && WemobaLanDetRandom.IsValidPlayableHero(hero) &&
                    !WemobaLanSession.IsHeroPickedByTeammate(snap, hero))
                {
                    hover = false;
                    return hero;
                }
            }
            return WemobaLanBpDraft.ResolveSideHeadDisplayHero(snap, pv, mySide, out hover);
        }

        // Native HeroSelected also loads random portraits into these widgets. Keep the
        // expected assets per binding so a late native callback cannot win indefinitely.
        private sealed class SidePortrait
        {
            internal readonly int Hero;
            private Texture texture;
            private Material material;

            internal SidePortrait(int hero)
            {
                Hero = hero;
                HeroResMgr.LoadHeroHead(hero, OnTexture, OnMaterial);
            }

            private void OnTexture(Texture value) { texture = value; }
            private void OnMaterial(Material value) { material = value; }

            internal void Apply(UITexture icon)
            {
                if (icon == null) return;
                if (icon.mainTexture != texture) icon.mainTexture = texture;
                if (icon.material != material) icon.material = material;
            }
        }

        private static readonly Dictionary<int, SidePortrait> SidePortraits = new Dictionary<int, SidePortrait>();

        private static void UpdateHeroSelectSideHeads(PVPHeroHeadCtrl[] heads, RoomSnapshotData snap, int serverTeam, int teamSize)
        {
            if (heads == null) return;
            bool isHost = WemobaLanSession.IsHost();
            for (int idx = 0; idx < heads.Length; idx++)
            {
                PVPHeroHeadCtrl head = heads[idx];
                if (head == null || head.gameObject == null) continue;

                int serverSlot = (serverTeam == 1) ? idx : (teamSize + idx);
                RoomPlayerView pv = FindPlayerByServerSlot(snap, serverSlot);
                RefreshHeadNickname(head, idx < teamSize && serverTeam == WemobaLanSession.MyTeam ? pv : null);
                if (idx >= teamSize || (pv == null && WemobaLanBpDraft.IsActiveBpRoom(snap)))
                {
                    if (head.cancelIcon != null) UnbindKickSlotClick(head.cancelIcon);
                    if (head.gameObject.activeSelf)
                    {
                        head.gameObject.SetActive(false);
                    }
                    continue;
                }

                if (!head.gameObject.activeSelf)
                {
                    head.gameObject.SetActive(true);
                }

                bool isDisconnectedHuman = (pv != null && !pv.IsAi && !pv.Connected);
                bool canHostKickDisconnected = (isHost && snap.ClonePhase != 2 && isDisconnectedHuman && pv.PlayerId != WemobaLanSession.PlayerId);

                bool isMySide = (serverTeam == ((WemobaLanSession.MyTeam == 1) ? 1 : 2));
                bool isBpHoverOnly = false;
                int displayHeroId = SideHeadHero(snap, pv, isMySide, out isBpHoverOnly);
                if (pv != null && displayHeroId > 0)
                {
                    MBHeroData hd = HeroCache.GetHeroDataByID(displayHeroId, false);
                    if (hd == null) hd = MBHeroData.CreateHeroDataById(displayHeroId);
                    if (hd != null)
                    {
                        head.HeroID = displayHeroId;
                        head.UpdateHead(hd, idx, false);
                        SidePortrait portrait;
                        if (!SidePortraits.TryGetValue(serverSlot, out portrait) || portrait.Hero != displayHeroId)
                            SidePortraits[serverSlot] = portrait = new SidePortrait(displayHeroId);
                        portrait.Apply(head.icon);
                        if (head.icon != null)
                        {
                            head.icon.alpha = isDisconnectedHuman ? 0.45f : (isBpHoverOnly ? 0.62f : 1.0f);
                        }
                        head.ReadyHero(!isDisconnectedHuman && !isBpHoverOnly && StageReady(snap, pv));
                        if (head.cancelIcon != null)
                        {
                            if (canHostKickDisconnected)
                            {
                                head.cancelIcon.SetActive(true);
                                BindKickSlotClick(head.cancelIcon, serverSlot);
                            }
                            else
                            {
                                UnbindKickSlotClick(head.cancelIcon);
                                head.cancelIcon.SetActive(false);
                            }
                        }
                        if (head.vStateClip != null) head.vStateClip.SetActive(false);
                        if (head.callingTag != null) head.callingTag.SetActive(false);
                        continue;
                    }
                }

                // Vacated slot, unpicked slot, or 1908 ARAM random-pick player (HeroId == 0):
                // Wipe any stale portrait or native RandomSelectHero fake AI portrait while preserving Ready checkmark for ARAM!
                SidePortraits.Remove(serverSlot);
                ClearHeroHeadSlotVisuals(head, (pv != null && !isDisconnectedHuman && pv.Ready));
                if (canHostKickDisconnected && head.cancelIcon != null)
                {
                    head.cancelIcon.SetActive(true);
                    BindKickSlotClick(head.cancelIcon, serverSlot);
                }
            }
        }

        private static bool NeedsSideHeadsSanitization(PVPHeroHeadCtrl[] heads, RoomSnapshotData snap, int serverTeam, int teamSize)
        {
            if (heads == null) return false;
            bool isHost = WemobaLanSession.IsHost();
            for (int idx = 0; idx < heads.Length && idx < teamSize; idx++)
            {
                PVPHeroHeadCtrl head = heads[idx];
                if (head == null) continue;
                int serverSlot = (serverTeam == 1) ? idx : (teamSize + idx);
                RoomPlayerView pv = FindPlayerByServerSlot(snap, serverSlot);
                if (WemobaLanBpDraft.IsActiveBpRoom(snap))
                {
                    if (head.gameObject.activeSelf != (pv != null)) return true;
                    if (pv == null) continue;
                }
                bool isMySide = (serverTeam == ((WemobaLanSession.MyTeam == 1) ? 1 : 2));
                bool isHoverOnly;
                int expectedHero = SideHeadHero(snap, pv, isMySide, out isHoverOnly);
                if (expectedHero == 0)
                {
                    if (head.HeroID != 0 || (head.icon != null && (head.icon.mainTexture != null || head.icon.material != null)))
                    {
                        return true;
                    }
                }
                else if (head.HeroID != expectedHero)
                {
                    return true;
                }
                bool isDisconnectedHuman = (pv != null && !pv.IsAi && !pv.Connected);
                if (expectedHero > 0 && head.icon != null)
                {
                    SidePortrait portrait;
                    if (!SidePortraits.TryGetValue(serverSlot, out portrait) || portrait.Hero != expectedHero) return true;
                    portrait.Apply(head.icon);
                    float wantAlpha = isDisconnectedHuman ? 0.45f : (isHoverOnly ? 0.62f : 1.0f);
                    if (Mathf.Abs(head.icon.alpha - wantAlpha) > 0.05f)
                    {
                        return true;
                    }
                }
                bool wantCancelActive = (isHost && isDisconnectedHuman && pv.PlayerId != WemobaLanSession.PlayerId);
                if (head.cancelIcon != null && head.cancelIcon.activeSelf != wantCancelActive)
                {
                    return true;
                }
            }
            return false;
        }

        public static bool HandleHeroSelectConfirm(PVPHeroSelectCtrl ctrl)
        {
            if (!SelectionLocked)
            {
                return false;
            }
            if (WemobaLanBpDraft.HandleConfirmClick(ctrl))
            {
                return true;
            }
            int roomMapId = (WemobaLanSession.CurrentRoom != null) ? ResolveRoomDisplayMapId(WemobaLanSession.CurrentRoom) : 1902;
            if (ctrl == null || ctrl.heroModel == null || ctrl.heroModel.heroId == 0)
            {
                ShowToast("请先选择一名出战英雄");
                return true;
            }

            int heroId = ctrl.heroModel.heroId;
            int skinId = (int)ctrl.heroModel.heroSkin;
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            if (snap == null || !WemobaLanSession.Socket.IsConnected) return true;
            bool standard = IsStandardSelection(snap);
            RoomPlayerView me = FindLocalPlayerInSnapshot(snap);
            bool alreadyReady = StageReady(snap, me);

            if (roomMapId == 1914 && !WemobaLanSession.IsOfficialRankedMatch() && snap.ClonePhase == 0) return true;
            if (snap.ClonePhase != 0)
            {
                if (me == null || alreadyReady || _bindingClone || (snap.ClonePhase == 2 &&
                    (_cloneBoundDeadline != snap.CloneDeadlineMs || heroId != me.HeroId))) return true;
                WemobaLanSession.SyncLocalSummonerSkillFromTalentMgr(heroId);
            }

            // Waiting is not an acknowledgement. Only a confirmed stage hero can force-start.
            if (snap.ClonePhase == 0 && WemobaLanSession.IsHost() && (standard ? alreadyReady && me.HeroId == heroId :
                WemobaLanSession.HostWaitingAutoStart || alreadyReady))
            {
                if (!standard && !WemobaGraphicsQuality.EnsureOnlineHdMapReady(roomMapId))
                {
                    return true;
                }
                WemobaLanSession.HostWaitingAutoStart = false;
                WemobaLanSession.RequestStartMatch();
                return true;
            }

            if (heroId > 0 && WemobaLanSession.IsHeroPickedByTeammate(WemobaLanSession.CurrentRoom, heroId))
            {
                ShowToast("队友已选择该英雄，请更换其他英雄");
                RefreshHeroSelectStage(ctrl);
                return true;
            }

            _lockedHeroId = heroId;
            _lockRequestedSeq = _roomStateSeq;
            _lastObserved3DHeroId = heroId;
            _lastObserved3DSkinId = skinId;
            WemobaLanSession.RequestSelectHero(heroId, skinId, true, 1);
            if (snap.ClonePhase != 0) return true;

            if (WemobaLanSession.IsHost())
            {
                WemobaLanSession.HostWaitingAutoStart = true;
                if (!WemobaLanSession.AreAllOtherConnectedHumansReady())
                {
                    ShowToast("已锁定英雄！等待队友确认后自动开局（再点一次可立即开局）", 2.2f);
                }
                else if (!standard)
                {
                    if (!WemobaGraphicsQuality.EnsureOnlineHdMapReady(roomMapId))
                    {
                        WemobaLanSession.HostWaitingAutoStart = false;
                        return true;
                    }
                    WemobaLanSession.HostWaitingAutoStart = false;
                    WemobaLanSession.RequestStartMatch();
                }
            }
            else
            {
                ShowToast("已锁定英雄与皮肤，等待全员就绪开局...");
            }

            RefreshHeroSelectStage(ctrl);
            return true;
        }

        public static bool HandleHeroSkinItemUse(HeroSkinItem item)
        {
            RoomSnapshotData current = WemobaLanSession.CurrentRoom;
            if (WemobaLanSession.PickingHeroViaNativeUI && WemobaLanBpDraft.IsActiveBpRoom(current) &&
                current.Bp.Stage == "BAN") return true;
            if (item == null || !item.isTop || item.heroId <= 0 || item.skinId <= 0)
            {
                return false;
            }
            if (SelectionLocked && current != null && current.ClonePhase == 2 &&
                (_bindingClone || item.heroId != WemobaLanSession.SelectedHeroId)) return true;
            if (WemobaLanDetRandom.IsBlacklistedSkinId(item.skinId) ||
                !WemobaLanDetRandom.IsValidSkinForHero(item.heroId, item.skinId))
            {
                Debug.LogWarning("[WemobaLan] Blocked invalid or blacklisted skin: hero=" + item.heroId + " skin=" + item.skinId);
                return false;
            }
            try
            {
                if (!WemobaLanSession.IsOnlineRoom && !HeroSkinMgr.HasSkinById(item.heroId, item.skinId))
                {
                    return false;
                }

                // 1. Update local persistent skin preference & HeroCache.dwUsingSkin FIRST
                //    so HeroSkinMgr.GetUseSkinId(heroId) immediately returns item.skinId when UpdateCtrls() runs!
                HeroSkinMgr.UseHeroSkin(item.heroId, item.skinId);
                MBHeroData hd = HeroCache.GetHeroDataByID(item.heroId, false);
                if (hd != null && hd.heroSeverData != null)
                {
                    hd.heroSeverData.dwUsingSkin = (uint)item.skinId;
                }

                // 2. Keep offline PVE 3D Hero Select (BattleServerLogicCtrl.Default == true) stTeamA slot synced
                if ((int)item.fromType == 2 &&
                    BattleServerLogicCtrl.Default &&
                    BattleServerLogicCtrl.stTeamA != null &&
                    BattleServerLogicCtrl.stTeamA.astPlayerList != null &&
                    BattleServerLogicCtrl.stTeamA.astPlayerList.Length > 0 &&
                    BattleServerLogicCtrl.stTeamA.astPlayerList[0] != null &&
                    BattleServerLogicCtrl.stTeamA.astPlayerList[0].SkinList != null &&
                    BattleServerLogicCtrl.stTeamA.astPlayerList[0].SkinList.Length > 0)
                {
                    BattleServerLogicCtrl.stTeamA.astPlayerList[0].SkinList[0] = item.skinId;
                }

                // 3. Sync 3D stage hero model
                if (item.heroModel != null)
                {
                    if (item.skinDesc != null)
                    {
                        item.heroModel.SetHeroModel(item.skinDesc);
                    }
                    item.heroModel.heroSkin = (uint)item.skinId;
                }

                // 4. Refresh all visible skin cards so the chosen card flips to「使用中」(useLb=true, useSp=false)
                bool refreshedSelf = false;
                if (HeroSkinMgr.skinItemList != null)
                {
                    for (int i = 0; i < HeroSkinMgr.skinItemList.Count; i++)
                    {
                        HeroSkinItem card = HeroSkinMgr.skinItemList[i];
                        if (card != null)
                        {
                            card.SetUseInCombat(item.skinId);
                            if (card == item)
                            {
                                refreshedSelf = true;
                            }
                        }
                    }
                }
                if (!refreshedSelf)
                {
                    item.SetUseInCombat(item.skinId);
                }

                if (ActiveHeroSelectPanel != null)
                {
                    AdaptHeroSelect21x9(ActiveHeroSelectPanel);
                }

                // 5. Sync online room selection state & notify room if inside an active online room
                if (!_roomHiddenInLobby && WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame)
                {
                    bool standard = IsStandardSelection(current);
                    if (standard && !WemobaLanSession.Socket.IsConnected) return true;
                    if (standard && item.heroId != _lastObserved3DHeroId)
                    {
                        RoomPlayerView localBefore = FindLocalPlayerInSnapshot(current);
                        if (localBefore != null && localBefore.Ready)
                        {
                            _awaitingUnlockEcho = true;
                            _unlockFromHeroId = localBefore.HeroId;
                        }
                        _lockedHeroId = 0;
                        WemobaLanSession.HostWaitingAutoStart = false;
                        WemobaLanSession.SyncLocalSummonerSkillFromTalentMgr(item.heroId);
                    }
                    _lastObserved3DHeroId = item.heroId;
                    _lastObserved3DSkinId = item.skinId;
                    bool preserveReady = DesiredLocalReady(item.heroId);
                    if (!standard && WemobaLanSession.PickingHeroViaNativeUI && _lockedHeroId == 0)
                        preserveReady = false;
                    WemobaLanSession.RequestSelectHero(
                        item.heroId,
                        item.skinId,
                        preserveReady,
                        WemobaLanSession.PickingHeroViaNativeUI ? 1 : 0);
                }
                else if (item.heroId > 0 && !WemobaLanDetRandom.IsBlacklistedSkinId(item.skinId))
                {
                    if (WemobaLanSession.SelectedHeroId == item.heroId)
                    {
                        WemobaLanSession.SelectedSkinId = item.skinId;
                        WemobaLanSession.SavePrefs();
                    }
                }

                ShowToast("皮肤使用成功", 1.5f);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] HandleHeroSkinItemUse error: " + ex);
                return false;
            }
        }

        // ---------------- Per-Frame Lightweight UI Sync & Post-Exit Recovery Watchdog ----------------

        internal static void CancelPostExitVerification()
        {
            // Offline rooms and PVC reuse both panels targeted by the 0.85 s exit watchdog.
            _postExitVerifyDeadline = 0f;
        }

        public static void Tick()
        {
            LayoutHeroListButton(_layoutOwner);
            if (BattleUitls.CurrentBattle == null) WemobaShopAndGems.TrackNativeBuildSaves();
            WemobaBattleChatGuard.Tick();
            LanHooks.RefreshResultRoomButton();
            if (WemobaLanSession.ResultLeavePending) return;
            if (WemobaLanSession.HasResultRoom)
            {
                WemobaLanSession.RestoreResultRoom();
                return;
            }
            if (_queuedTransition != RoomTransition.None)
            {
                if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame)
                    _queuedTransition = RoomTransition.None;
                else if (RoomUiReady() && WemobaLanSession.Socket.IsConnected)
                {
                    RoomTransition target = _queuedTransition;
                    _queuedTransition = RoomTransition.None;
                    if (target == RoomTransition.Select) EnterNative3DHeroSelect();
                    else if (target == RoomTransition.Back) ReturnFromHeroSelectToRoomPanel();
                    else if (target == RoomTransition.ShowSelect) OpenHeroSelect(true);
                    else if (target == RoomTransition.ShowTeam) ShowTeamPanel();
                    else OnEnteredRoom(WemobaLanSession.CurrentRoom);
                }
                return;
            }
            if (_roomHiddenInLobby)
            {
                if (UIManager.Instance != null) ShowLobbyReturn();
                return;
            }
            if (WemobaOfflineCustomRoom.IsActive) return;
            float now = Time.realtimeSinceStartup;

            if (!WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame && _postExitVerifyDeadline > 0f)
            {
                try
                {
                    EnsureUiBgBackdropHostAlive();
                    if ((int)_originEntryFun != 0)
                    {
                        HideInterfaceIfActiveOnly("MainUI");
                        HideInterfaceIfActiveOnly("RankUI");
                        SyncPvpSystemPanelToOrigin();
                    }
                    if (UIManager.Instance != null)
                    {
                        GameObject staleTeamGo = UIManager.Instance.GetInterface("UI_PVPTeamPanel");
                        if (staleTeamGo != null && staleTeamGo.activeSelf)
                        {
                            staleTeamGo.SetActive(false);
                        }
                        GameObject staleHeroGo = UIManager.Instance.GetInterface("UI_PVPHeroSelect");
                        if (staleHeroGo != null && staleHeroGo.activeSelf)
                        {
                            staleHeroGo.SetActive(false);
                        }
                    }
                    if (now >= _postExitVerifyDeadline)
                    {
                        _postExitVerifyDeadline = 0f;
                        if (UICamera.ProhibitUI)
                        {
                            UICamera.ProhibitUI = false;
                        }
                    }
                }
                catch
                {
                    _postExitVerifyDeadline = 0f;
                }
                return;
            }

            if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame)
            {
                return;
            }

            // Mutual-exclusion watchdog: UI_PVPTeamPanel and UI_PVPHeroSelect must never overlap.
            if (SelectionLocked)
            {
                if (Input.GetKeyDown(KeyCode.Escape)) HandleHeroSelectBackOut();
                if (_reopenHeroSelect && RoomUiReady())
                {
                    _reopenHeroSelect = false;
                    UIEntryLogic current = UIEntryMgr.Instance.CurrentEntryLogic;
                    if (current != null && current.EntryFun == (UIEntryFun)0x29)
                        UIManager.Instance.EnableInterface("UI_PVPHeroSelect", null, null, false);
                    else
                        EnterNative3DHeroSelect();
                    return;
                }
                HideSelectionExitControls(ActiveHeroSelectPanel);
                if (ActiveTeamPanel != null && ActiveTeamPanel.gameObject != null && ActiveTeamPanel.gameObject.activeSelf)
                {
                    ActiveTeamPanel.gameObject.SetActive(false);
                }
                if (UIManager.Instance != null)
                {
                    GameObject teamGo = UIManager.Instance.GetInterface("UI_PVPTeamPanel");
                    if (teamGo != null && teamGo.activeSelf) teamGo.SetActive(false);
                }
            }
            else if (ActiveTeamPanel != null && ActiveTeamPanel.gameObject != null && ActiveTeamPanel.gameObject.activeInHierarchy)
            {
                if (UIManager.Instance != null)
                {
                    GameObject heroGo = UIManager.Instance.GetInterface("UI_PVPHeroSelect");
                    if (heroGo != null && heroGo.activeSelf) heroGo.SetActive(false);
                }
            }

            if (ActiveTeamPanel != null && ActiveTeamPanel.gameObject != null && ActiveTeamPanel.gameObject.activeInHierarchy)
            {
                if (_teamLayoutReassertFrames > 0 ||
                    ActiveTeamPanel.GetInstanceID() != _lastTeamLayoutPanelId ||
                    Screen.width != _lastTeamLayoutScreenW ||
                    Screen.height != _lastTeamLayoutScreenH)
                {
                    if (_teamLayoutReassertFrames > 0)
                    {
                        _teamLayoutReassertFrames--;
                    }
                    ApplyTeamPanelLayoutAndTypography(ActiveTeamPanel);
                }
                if (now >= _nextPingRefreshTime)
                {
                    _nextPingRefreshTime = now + 2.0f;
                    if (ActiveTeamPanel.playerId != null && WemobaLanSession.CurrentRoom != null)
                    {
                        ActiveTeamPanel.playerId.text = FormatRoomHeaderText(WemobaLanSession.CurrentRoom);
                    }
                }
            }

            if (SelectionLocked &&
                ActiveHeroSelectPanel != null &&
                ActiveHeroSelectPanel.gameObject != null &&
                ActiveHeroSelectPanel.gameObject.activeInHierarchy)
            {
                RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
                HideOnlineDifficulty(ActiveHeroSelectPanel);
                if (snap != null && snap.ClonePhase != 0) TickCloneSelection(ActiveHeroSelectPanel, snap);
                WemobaLanAramBenchUI.KeepLayout(ActiveHeroSelectPanel);
                if (snap != null && snap.Aram.Active && ActiveHeroSelectPanel.heroModel.heroId != WemobaLanSession.SelectedHeroId)
                    RefreshAram(ActiveHeroSelectPanel, snap);
                bool bpRoom = WemobaLanBpDraft.IsActiveBpRoom(snap);
                if (bpRoom && snap.Bp.Stage == "BAN") WemobaLanBpDraft.HideBanDetails(ActiveHeroSelectPanel);
                int curHero = ActiveHeroSelectPanel.heroModel != null ? ActiveHeroSelectPanel.heroModel.heroId : 0;
                int curSkin = ActiveHeroSelectPanel.heroModel != null ? (int)ActiveHeroSelectPanel.heroModel.heroSkin : 0;
                bool heroChanged = (curHero > 0 && curHero != _lastObserved3DHeroId);
                bool skinChanged = (curHero > 0 && curSkin != _lastObserved3DSkinId);

                if (heroChanged || skinChanged)
                {
                    // UIHeroModelCtrl::SetModeBg may load a new stage background texture on hero/skin swap -> keep 21:9 full-bleed
                    AdaptHeroSelect21x9(ActiveHeroSelectPanel);
                    if (heroChanged && SyncStageHeroChange(ActiveHeroSelectPanel, snap, now)) return;
                }

                if (snap != null)
                {
                    int teamSize = (snap.Mode == "1v1") ? 1 : ((snap.Mode == "3v3") ? 3 : 5);
                    int roomMapId = ResolveRoomDisplayMapId(snap);
                    bool myTeamIsBlue = (WemobaLanSession.MyTeam == 1);
                    // Native single-player PVPHeroSelectCtrl::HeroSelected populates random fake AI bot heads into myTeam/enemyTeam
                    // and writes ShowTalentSkills onto slot 0; sanitize & re-align on the exact same frame!
                    if (heroChanged ||
                        NeedsSideHeadsSanitization(ActiveHeroSelectPanel.myTeam, snap, myTeamIsBlue ? 1 : 2, teamSize) ||
                        NeedsSideHeadsSanitization(ActiveHeroSelectPanel.enemyTeam, snap, myTeamIsBlue ? 2 : 1, teamSize))
                    {
                        RefreshHeroSelectStage(ActiveHeroSelectPanel);
                    }
                    // InitHeroList can append a fresh set of native listeners between snapshots.
                    bool gridChanged = ActiveHeroSelectPanel.heroList != null &&
                                       ActiveHeroSelectPanel.heroList.Count != _boundHeroIconCount;
                    if (gridChanged || now >= _nextHeroForbidRefreshTime)
                    {
                        _nextHeroForbidRefreshTime = now + 0.25f;
                        EnsureOnlineHeroSelectChatControls(ActiveHeroSelectPanel, teamSize, roomMapId);
                        EnsureOnlineHeroIconsClickBound(ActiveHeroSelectPanel);
                        if (!bpRoom) SyncHeroSelectTeammateForbidVisuals(ActiveHeroSelectPanel, snap, roomMapId);
                        else if (gridChanged) RefreshHeroSelectStage(ActiveHeroSelectPanel);
                    }
                }

                if (bpRoom)
                {
                    _lastObserved3DHeroId = curHero;
                    WemobaLanBpDraft.TickCountdown(ActiveHeroSelectPanel);
                    // In BP_DRAFT, never auto-send hero changes via SELECT_HERO_REQ; only sync skin (in ADJUST) & summoner skill.
                    if (curHero > 0 && skinChanged && now >= _next3DPickBroadcastTime)
                    {
                        _lastObserved3DSkinId = curSkin;
                        _next3DPickBroadcastTime = now + 0.25f;
                        if (snap.Bp != null && snap.Bp.Stage == "ADJUST")
                        {
                            WemobaLanSession.RequestSelectHero(curHero, curSkin, true, 1);
                        }
                    }
                    return;
                }

                if (WemobaLanSession.Socket.IsConnected && curHero > 0 && !heroChanged && skinChanged && now >= _next3DPickBroadcastTime)
                {
                    _lastObserved3DHeroId = curHero;
                    _lastObserved3DSkinId = curSkin;
                    _next3DPickBroadcastTime = now + 0.25f;

                    if (!WemobaLanSession.IsHeroPickedByTeammate(snap, curHero))
                    {
                        WemobaLanSession.RequestSelectHero(curHero, curSkin, DesiredLocalReady(curHero), 1);
                    }
                }
            }
        }
    }
}
