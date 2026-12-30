using System;
using System.Collections.Generic;
using System.Text;
using LitJson;
using MAMI;
using MAMI_Logic;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    public sealed class WemobaLanLockstepDriver : BattleDriver
    {
        public static int ExecutedAuthoritativeFrames = 0;
        public static bool IsActiveDriverSceneReady { get; private set; }

        private static int _authoritativeLogicFrameDepth = 0;
        private static WemobaLanLockstepDriver _activeInstance = null;

        public static bool IsInAuthoritativeLogicFrame
        {
            get { return _authoritativeLogicFrameDepth > 0; }
        }

        public static void EnterAuthoritativeLogicFrame()
        {
            if (_authoritativeLogicFrameDepth < 0)
            {
                _authoritativeLogicFrameDepth = 0;
            }
            _authoritativeLogicFrameDepth++;
        }

        public static void ExitAuthoritativeLogicFrame()
        {
            if (_authoritativeLogicFrameDepth > 0)
            {
                _authoritativeLogicFrameDepth--;
            }
            else
            {
                _authoritativeLogicFrameDepth = 0;
            }
        }

        public static bool HasInFlightExplicitPick(int actorId)
        {
            WemobaLanLockstepDriver inst = _activeInstance;
            if (inst == null || actorId <= 0 || inst._pendingExplicitPickActorId != actorId)
            {
                return false;
            }
            float elapsed = Time.realtimeSinceStartup - inst._pendingExplicitPickSentTime;
            if (elapsed > 1.5f || elapsed < -0.5f)
            {
                LanHooks.RejectLocalPick(inst.GetLocalControlledActor(), actorId);
                return false;
            }
            return true;
        }

        private void ExpireStalePendingExplicitPick(float now)
        {
            if (_pendingUnlock || _pendingExplicitPickActorId > 0)
            {
                float elapsed = now - _pendingExplicitPickSentTime;
                if (elapsed > 1.5f || elapsed < -0.5f)
                {
                    _pendingUnlock = false;
                    LanHooks.RejectLocalPick(GetLocalControlledActor(), _pendingExplicitPickActorId);
                }
            }
        }

        private static readonly SlotSyncCommand[] EmptyCommands = new SlotSyncCommand[0];

        private long _currFrame = 0L;
        private long _currFrameInterval = 666L;
        private readonly SyncCmdProxy _syncCmd = new SyncCmdProxy();
        private readonly List<comm_sync_struct> _outgoingBatch = new List<comm_sync_struct>(16);
        private readonly BattleInputCollection _dummyLogicInputCollection = new BattleInputCollection();
        private readonly int[] _lastSkillIdxBySlot = new int[16];
        private readonly BattleActor[] _resumeAttacker = new BattleActor[16];
        private readonly int[] _lastNormalIdxBySlot = new int[16];
        private readonly bool[] _acceptedCast = new bool[16];
        private readonly bool[] _moved = new bool[16];
        private readonly BattleActor[] _selected = new BattleActor[16];

        public static void NoteAcceptedInput(BattleActor owner, bool move)
        {
            WemobaLanLockstepDriver d = _activeInstance;
            if (!IsInAuthoritativeLogicFrame || d == null || owner == null || owner.ActorType != 0) return;
            for (int i = 0; i < d._resumeAttacker.Length; i++)
            {
                if (!object.ReferenceEquals(d._resumeAttacker[i], owner)) continue;
                if (move) d._moved[i] = true;
                else d._acceptedCast[i] = true;
                return;
            }
        }

        private bool _pendingUnlock;
        private readonly Dictionary<int, int> _lifeBoundaryFrame = new Dictionary<int, int>();

        public static bool UnlockInFlight
        {
            get { return _activeInstance != null && _activeInstance._pendingUnlock; }
        }

        internal static void MarkLifeBoundary(int actorId)
        {
            WemobaLanLockstepDriver driver = _activeInstance;
            if (driver == null || !IsInAuthoritativeLogicFrame || actorId <= 0)
            {
                return;
            }
            driver._lifeBoundaryFrame[actorId] = (int)driver._currFrame;
        }

        private bool IsBeforeLifeBoundary(int actorId, int sourceFrame)
        {
            if (actorId <= 0) return false;
            int boundary;
            if (!_lifeBoundaryFrame.TryGetValue(actorId, out boundary))
            {
                return false;
            }
            return sourceFrame < boundary;
        }

        internal static bool IsAliveForTargeting(BattleActor actor)
        {
            if (actor == null || actor.IsInvalid) return false;
            ActorInfo info = actor.actorInfo;
            // IsAlive covers HP <= 0 before bIsDead, rebirth and death skills.
            if (info.IsCleanUP || info.Transform == null || !info.attrib.IsAlive()) return false;
            if (info.behavior != null &&
                info.behavior.logicMovement != null &&
                info.behavior.logicMovement.state != null &&
                info.behavior.logicMovement.state.stateId == ActorStateId.Dead)
            {
                return false;
            }
            return true;
        }

        public static bool CanUnlock(BattleActor owner)
        {
            return IsAliveForTargeting(owner) &&
                (owner.mTomatoMgr == null || owner.mTomatoMgr.CanAISwitchTarget());
        }

        internal static bool IsRetainableAim(BattleActor owner, BattleActor target)
        {
            if (!IsValidEnemyAimTarget(owner, target)) return false;
            int distance = (target.actorInfo.Transform.position - owner.actorInfo.Transform.position).magnitudeD4;
            return distance < BattleActorPicker.outViewRange;
        }

        private float _pendingExplicitPickSentTime = -10f;

        private float _lastMoveForwardSendTime = 0f;
        private float _lastLocalNonNormalSkillSendTime = -10f;
        private long _lastLocalNonNormalSkillFrame = -1L;
        private int _lastMoveForwardDirX = 0;
        private int _lastMoveForwardDirZ = 0;
        private bool _hasPendingMoveForward = false;
        private comm_sync_struct _pendingMoveForward;
        private int _lastSyncedAimActorId = 0;

        // Per-render-frame catch-up quota & wall-clock budget to eliminate Unity FixedUpdate death-spiral / ANR
        private const int MAX_CATCHUP_STEPS_PER_RENDER_FRAME = 10;
        private const int MAX_NORMAL_STEPS_PER_RENDER_FRAME = 1;
        private const float MAX_STEP_BUDGET_PER_RENDER_FRAME_SEC = 0.012f;
        private int _lastStepRenderFrame = -1;
        private int _stepsThisRenderFrame = 0;
        private float _renderFrameStepElapsedSec = 0f;
        private double _nextStepDeadline;
        internal static int VisualStepHz = 15;
        internal static float VisualFrameSec;
        private int _lastPollRenderFrame = -1;

        // Local 15Hz tick accumulator used once MatchEndReported == true so PvcMobaPhase_Complete
        // smoothly plays the crystal explosion timeline and opens the native Victory/Defeat settlement screen!
        private bool _postMatchLocalTickInit = false;
        private bool _postMatchResidualDrained = false;
        private float _lastPostMatchLocalTickTime = 0f;
        private float _postMatchUnfinishedElapsed = 0f;
        private float _lastPostMatchWallTime = 0f;
        private float _postMatchTotalElapsed = 0f;
        private bool _forcedResultFrame = false;
        private bool _forcedLobbyExit = false;
        private long _catchUpTarget;
        private bool _remoteSettlementApplied = false;
        private int _pendingExplicitPickActorId = 0;
        private string _boundMatchId = "";
        private uint _lastSentHintFrame = 0u;
        private float _lastSentHintWindowStart = -10f;
        private int _sentCmdsInHintWindow = 0;

        public WemobaLanLockstepDriver()
            : base()
        {
            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            _currFrameInterval = 10000L / (long)fps;
            m_bBattleRuning = false;
        }

        public override int GetCurrentFrame()
        {
            return (int)_currFrame;
        }

        public override long GetCurrFrameInterval()
        {
            return _currFrameInterval;
        }

        public override void OnInit(Battle battle)
        {
            base.OnInit(battle);
            _activeInstance = this;
            _syncCmd.InitSync(false);
            ForceDisableHalveFrame();

            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            _currFrame = 0L;
            _catchUpTarget = 0L;
            ExecutedAuthoritativeFrames = 0;
            IsActiveDriverSceneReady = false;
            _authoritativeLogicFrameDepth = 0;
            _currFrameInterval = 10000L / (long)fps;
            m_bBattleRuning = false;

            _lastStepRenderFrame = -1;
            _stepsThisRenderFrame = 0;
            _renderFrameStepElapsedSec = 0f;
            _nextStepDeadline = 0.0;
            _lastPollRenderFrame = -1;

            _lastMoveForwardSendTime = 0f;
            _lastLocalNonNormalSkillSendTime = -10f;
            _lastLocalNonNormalSkillFrame = -1L;
            _lastMoveForwardDirX = 0;
            _lastMoveForwardDirZ = 0;
            _lastSentHintFrame = 0u;
            _lastSentHintWindowStart = -10f;
            _sentCmdsInHintWindow = 0;
            _hasPendingMoveForward = false;
            _pendingMoveForward = new comm_sync_struct();
            _lastSyncedAimActorId = 0;
            _pendingUnlock = false;
            _pendingExplicitPickActorId = 0;
            _lifeBoundaryFrame.Clear();
            _outgoingBatch.Clear();

            _postMatchLocalTickInit = false;
            _postMatchResidualDrained = false;
            _lastPostMatchLocalTickTime = 0f;
            _postMatchUnfinishedElapsed = 0f;
            _lastPostMatchWallTime = 0f;
            _postMatchTotalElapsed = 0f;
            _forcedResultFrame = false;
            _forcedLobbyExit = false;
            _remoteSettlementApplied = false;
            _boundMatchId = (WemobaLanSession.CurrentMatchInit != null && !string.IsNullOrEmpty(WemobaLanSession.CurrentMatchInit.MatchId))
                ? WemobaLanSession.CurrentMatchInit.MatchId
                : "";

            LanHooks.ResetOnlineBattleHooksState();
            WemobaLanDesyncBlackbox.Reset();
            WemobaSuperCreepSystem.ResetWaves();
            WemobaLanDeterministicMoveAgent.FilterLogicMovePos = LanHooks.ClampOnlineFountainDoorMove;
            WemobaLanSession.OnDesyncDiagRequested = WemobaLanLockstepDriver.BuildHeroDesyncDiagJson;

            ClearAndRecycleInputCollection(mCurrentInputCollection);
            ClearAndRecycleInputCollection(mLastInputCollection);
            ClearAndRecycleInputCollection(_dummyLogicInputCollection);
        }

        public override void OnDeInit()
        {
            ClearAndRecycleInputCollection(mCurrentInputCollection);
            ClearAndRecycleInputCollection(mLastInputCollection);
            ClearAndRecycleInputCollection(_dummyLogicInputCollection);

            bool superseded = _activeInstance != null && _activeInstance != this;
            if (_activeInstance == this)
            {
                _activeInstance = null;
                ExecutedAuthoritativeFrames = 0;
                IsActiveDriverSceneReady = false;
                _authoritativeLogicFrameDepth = 0;
            }
            _lastStepRenderFrame = -1;
            _stepsThisRenderFrame = 0;
            _renderFrameStepElapsedSec = 0f;
            _nextStepDeadline = 0.0;
            _lastPollRenderFrame = -1;
            _lastMoveForwardSendTime = 0f;
            _lastLocalNonNormalSkillSendTime = -10f;
            _lastLocalNonNormalSkillFrame = -1L;
            _lastMoveForwardDirX = 0;
            _lastMoveForwardDirZ = 0;
            _lastSentHintFrame = 0u;
            _lastSentHintWindowStart = -10f;
            _sentCmdsInHintWindow = 0;
            _hasPendingMoveForward = false;
            _pendingMoveForward = new comm_sync_struct();
            _lastSyncedAimActorId = 0;
            _pendingUnlock = false;
            _pendingExplicitPickActorId = 0;
            _pendingExplicitPickSentTime = -10f;
            _lifeBoundaryFrame.Clear();
            _outgoingBatch.Clear();
            _postMatchLocalTickInit = false;
            _postMatchResidualDrained = false;
            _lastPostMatchLocalTickTime = 0f;
            _postMatchUnfinishedElapsed = 0f;
            _lastPostMatchWallTime = 0f;
            _postMatchTotalElapsed = 0f;
            _forcedResultFrame = false;
            _forcedLobbyExit = false;
            _remoteSettlementApplied = false;

            try
            {
                if (Mathf.Abs(Time.timeScale - 1.0f) > 0.001f)
                {
                    Time.timeScale = 1.0f;
                }
            }
            catch
            {
            }

            bool isStaleMatchDriver = superseded ||
                WemobaLanSession.CurrentMatchInit != null &&
                !string.IsNullOrEmpty(_boundMatchId) &&
                WemobaLanSession.CurrentMatchInit.MatchId != _boundMatchId;

            if (!isStaleMatchDriver)
            {
                WemobaSmartAiV2.ResetMatchState();
                try { WemobaGraphicsQuality.EndBattleVisuals(); }
                catch (Exception ex) { Debug.LogWarning("[WemobaGraphics] exit " + ex.Message); }
                LanHooks.ResetOnlineBattleHooksState();
                WemobaLanDesyncBlackbox.Reset();
                WemobaSuperCreepSystem.Reset();
                WemobaLanDeterministicMoveAgent.FilterLogicMovePos = null;
                WemobaLanSession.OnDesyncDiagRequested = null;
                LanHooks.ResetBattleCameraToSelf(null);
                WemobaLanDeterministicMoveAgent.ClearRegistry();
                WemobaLanDetRandom.ResetBattleState();
                LanHooks.ApplyFrameRateAndVSync();
            }

            base.OnDeInit();
            _syncCmd.CleanSync();

            if (!isStaleMatchDriver && (WemobaLanSession.IsOnlineGame || WemobaLanSession.MatchEndReported))
            {
                // A reconnect can finish between ReportEndMatch and OnDestroy.
                // RequestLeaveRoom clears the queued settlement before RECONNECT_RESP.
                if (!WemobaLanSession.MatchEndReported && WemobaLanSession.IsOnlineRoom && WemobaLanSession.Socket.IsConnected)
                    WemobaLanSession.RequestLeaveRoom();
                else
                    WemobaLanSession.ResetOnlineState("OFFLINE (READY)");
            }
            _boundMatchId = "";
        }

        // CRITICAL LOCKSTEP OVERRIDE:
        // v55-merged's base BattleDriver::ControllerFramTick() executes local inputs immediately out-of-band,
        // clears mCurrentInputCollection, and runs an extra local owner.FrameTick(0). Overriding it prevents
        // local-only execution/desync and dispatches discrete inputs immediately through the lockstep wire queue.
        public override void ControllerFramTick()
        {
            if (!m_bBattleRuning || m_bBattleIsFinished || _forcedResultFrame || WemobaLanSession.MatchEndReported)
            {
                if (m_bBattleIsFinished || _forcedResultFrame || WemobaLanSession.MatchEndReported)
                {
                    ClearAndRecycleInputCollection(mCurrentInputCollection);
                    _hasPendingMoveForward = false;
                }
                return;
            }
            CaptureAndSendLocalInputs(true);
        }

        private static void ClearAndRecycleInputCollection(BattleInputCollection col)
        {
            if (col == null) return;
            try
            {
                int count = col.GetCount();
                if (count > 0)
                {
                    // BattleInputCollection::Clear() only removes and recycles items with isCopied == true!
                    for (int i = 0; i < count; i++)
                    {
                        BattleInput bi = col.GetAt(i);
                        if (bi != null)
                        {
                            bi.isCopied = true;
                        }
                    }
                    col.Clear();
                }
                if (col.GetCount() > 0)
                {
                    col.ClearRaw();
                }
            }
            catch
            {
                try { col.ClearRaw(); } catch { }
            }
        }

        private static void ForceDisableHalveFrame()
        {
            if (CoreEntry.gameContext != null)
            {
                CoreEntry.gameContext._HalveFramInit = true;
                CoreEntry.gameContext._HalveFram = false;
            }
        }

        public override void Start()
        {
            MatchInitData init = WemobaLanSession.CurrentMatchInit;
            if (mBattle == null || init == null)
            {
                base.Start();
                WemobaSurrenderAndModeRules.ApplyAramInitialGoldIfNeeded(mBattle);
                return;
            }
            if (string.IsNullOrEmpty(_boundMatchId) && !string.IsNullOrEmpty(init.MatchId))
            {
                _boundMatchId = init.MatchId;
            }

            try
            {
                if (BattleServerLogicCtrl.matchNameDict != null)
                {
                    BattleServerLogicCtrl.matchNameDict.Clear();
                }
                if (CoreEntry.gameContext != null && CoreEntry.gameContext.BattleChatChannel != null)
                {
                    CoreEntry.gameContext.BattleChatChannel.Init();
                    CoreEntry.gameContext.BattleChatChannel.Cleanup();
                }
                WemobaLanSession.OnlineChatMaskedRoleIds.Clear();
            }
            catch
            {
            }

            int teamSize = (init.Mode == "1v1") ? 1 : ((init.Mode == "3v3") ? 3 : 5);
            int myPlayerId = WemobaLanSession.MySlot + 1;
            BattleActor myControlledActor = null;
            BattlePlayer myBattlePlayer = null;

            if (mBattle.BlueTeam != null && mBattle.BlueTeam.Members != null)
            {
                List<BattleActor> blueMembers = mBattle.BlueTeam.Members;
                for (int i = 0; i < blueMembers.Count && i < teamSize; i++)
                {
                    int slot = (WemobaLanSession.OnlineBlueSlots != null && i < WemobaLanSession.OnlineBlueSlots.Length)
                        ? WemobaLanSession.OnlineBlueSlots[i]
                        : i;
                    int pid = slot + 1;
                    BattleActor actor = blueMembers[i];
                    MatchRosterSlot rs = WemobaLanSession.FindRosterSlot(init, slot, teamSize);
                    WemobaLanSession.RegisterActorSlot(actor.ActorId, slot);

                    BattlePlayer bp = mBattle.PlayerManager.CreatePlayer(pid, rs.Nickname);
                    bp.AddBattleActor(actor.actorInfo.iRole, actor);
                    ApplyInitialActorNameAndAI(actor, rs, slot);

                    if (pid == myPlayerId)
                    {
                        myControlledActor = actor;
                        myBattlePlayer = bp;
                    }
                }
            }

            if (mBattle.RedTeam != null && mBattle.RedTeam.Members != null)
            {
                List<BattleActor> redMembers = mBattle.RedTeam.Members;
                for (int i = 0; i < redMembers.Count && i < teamSize; i++)
                {
                    int slot = (WemobaLanSession.OnlineRedSlots != null && i < WemobaLanSession.OnlineRedSlots.Length)
                        ? WemobaLanSession.OnlineRedSlots[i]
                        : (teamSize + i);
                    int pid = slot + 1;
                    BattleActor actor = redMembers[i];
                    MatchRosterSlot rs = WemobaLanSession.FindRosterSlot(init, slot, teamSize);
                    WemobaLanSession.RegisterActorSlot(actor.ActorId, slot);

                    BattlePlayer bp = mBattle.PlayerManager.CreatePlayer(pid, rs.Nickname);
                    bp.AddBattleActor(actor.actorInfo.iRole, actor);
                    ApplyInitialActorNameAndAI(actor, rs, slot);

                    if (pid == myPlayerId)
                    {
                        myControlledActor = actor;
                        myBattlePlayer = bp;
                    }
                }
            }

            if (myControlledActor == null && mBattle.BlueTeam != null && mBattle.BlueTeam.Members.Count > 0)
            {
                int fallbackSlot = (WemobaLanSession.OnlineBlueSlots != null && WemobaLanSession.OnlineBlueSlots.Length > 0)
                    ? WemobaLanSession.OnlineBlueSlots[0]
                    : 0;
                myControlledActor = mBattle.BlueTeam.Members[0];
                myPlayerId = fallbackSlot + 1;
                WemobaLanSession.MySlot = fallbackSlot;
                WemobaLanSession.MyTeam = 1;
                myBattlePlayer = mBattle.PlayerManager.GetPlayerById(myPlayerId);
            }

            if (myControlledActor != null && myBattlePlayer != null)
            {
                BattleTeamType myTeamType = (WemobaLanSession.MyTeam == 1)
                    ? BattleTeamType.TeamType_Blue
                    : BattleTeamType.TeamType_Red;

                mBattle.PlayerManager.SetControlPlayerId(myPlayerId);
                mBattle.PlayerManager.SetControlTeamType(myTeamType);

                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.battleTeamType = myTeamType;
                    CoreEntry.gameContext.OwnerPlayerObjID = myControlledActor.ActorId;
                    ForceDisableHalveFrame();
                }

                LanHooks.BroadcastTyped1("PlayerPostInit", myControlledActor.actorInfo);

                // Ensure local hero displays green HP bar and same-team allies display blue HP bars
                BattleTeam myAllyTeam = (myTeamType == BattleTeamType.TeamType_Blue) ? mBattle.BlueTeam : mBattle.RedTeam;
                if (myAllyTeam != null && myAllyTeam.Members != null)
                {
                    for (int i = 0; i < myAllyTeam.Members.Count; i++)
                    {
                        BattleActor ally = myAllyTeam.Members[i];
                        if (ally != null && ally.actorInfo != null && ally.actorInfo.headInfo != null)
                        {
                            ally.actorInfo.headInfo.ChangePVCBloodDisp(ally == myControlledActor);
                        }
                    }
                }

                BattleEquipSystem equipSys = mBattle.GetBattleEquipSystem();
                if (equipSys != null && myControlledActor.actorInfo != null)
                {
                    equipSys.InitPlayerArmShop(myControlledActor.actorInfo);
                    LanHooks.FilterEquipArmAI(equipSys);
                }

                if (BattleCamera.Instance != null)
                {
                    try
                    {
                        BattleCamera.Instance.Reset();
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[WemobaLan] BattleCamera.Reset failed: " + ex);
                    }
                }
            }

            base.Start();
            WemobaSurrenderAndModeRules.ApplyAramInitialGoldIfNeeded(mBattle);
            try
            {
                if (CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
                {
                    CoreEntry.gameContext.battleInfo.showPlayerName = true;
                }
                if (BattleServerLogicCtrl.matchNameDict != null && RoleInfoCache.playerID != 0UL)
                {
                    string myNick = WemobaLanSession.ResolveInGamePlayerNickname() ?? WemobaLanSession.Nickname;
                    if (!string.IsNullOrEmpty(myNick))
                    {
                        BattleServerLogicCtrl.matchNameDict[RoleInfoCache.playerID] = myNick;
                    }
                }
                RefreshTeamOverheadNames(mBattle.BlueTeam);
                RefreshTeamOverheadNames(mBattle.RedTeam);
            }
            catch
            {
            }

            // Re-align deterministic RNG barrier right after all scene singletons, BattleActors,
            // and EliteSkillMgr nodes finish initializing so cold-start & warm-second-match start Frame 1 identically.
            uint alignSeed = (init.RandomSeed == 0u) ? 1u : init.RandomSeed;
            if (mBattle.m_BattleRand != null)
            {
                mBattle.m_BattleRand.BeginRandom((long)alignSeed);
            }
            WemobaLanDetRandom.SeedAll(alignSeed);

            m_bBattleRuning = WemobaLanSession.IsBattleStarted;
            IsActiveDriverSceneReady = true;
            WemobaLanSession.SendBattleLoaded();
        }

        private static void RefreshTeamOverheadNames(BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; i++)
            {
                BattleActor ba = team.Members[i];
                if (ba != null && ba.actorInfo != null && ba.actorInfo.headInfo != null)
                {
                    ba.actorInfo.headInfo.UpdateName();
                }
            }
        }

        private static void ApplyInitialActorNameAndAI(BattleActor actor, MatchRosterSlot rs, int slot)
        {
            if (actor == null || rs == null) return;
            bool useAuto = rs.IsAi || rs.AutoAiEnabled;
            actor.SetPVPMobaHostAI(useAuto);
            actor.EnableAutoAI(useAuto);
            if (!useAuto && actor.m_AISystem != null)
            {
                actor.m_AISystem.SetAIAutoHostMode((Bev_AIAutoHostMode)0);
            }

            ulong roleId = WemobaLanSession.GetOnlineSlotRoleId(slot);
            actor.playerRoleID = roleId;
            string displayName = !string.IsNullOrEmpty(rs.Nickname)
                ? rs.Nickname
                : (rs.IsAi ? ("AI#" + (slot + 1)) : ("玩家#" + (slot + 1)));

            if (BattleServerLogicCtrl.matchNameDict != null)
            {
                BattleServerLogicCtrl.matchNameDict[roleId] = displayName;
            }

            try
            {
                MOBAProtocol.CSSimRole sim = null;
                if (OtherPlayersInfoMgr.s_playerRoleInfoDict != null)
                {
                    OtherPlayersInfoMgr.s_playerRoleInfoDict.TryGetValue(roleId, out sim);
                }
                if (sim == null) sim = new MOBAProtocol.CSSimRole();
                sim.ullRoleID = roleId;
                if (sim.stSimBaseInfo != null)
                {
                    if (sim.stSimBaseInfo.stLogoID == null) sim.stSimBaseInfo.stLogoID = new MOBAProtocol.IdTypeItem();
                    WemobaSocialNative.Name(sim.stSimBaseInfo.szName, displayName);
                    int avId = 15, avType = 0, frId = 1;
                    if (!rs.IsAi && slot == WemobaLanSession.MySlot)
                    {
                        avId = WemobaAccountAuth.CurrentAvatarId;
                        avType = WemobaAccountAuth.CurrentAvatarType;
                        frId = WemobaAccountAuth.CurrentFrameId;
                    }
                    else if (!rs.IsAi && !string.IsNullOrEmpty(rs.PlayerId))
                    {
                        JsonData socialRow = WemobaSocialNative.GetRowForAccount(rs.PlayerId);
                        if (socialRow != null)
                        {
                            avId = LanProtocol.GetInt(socialRow, "avatar_id", 15);
                            avType = LanProtocol.GetInt(socialRow, "avatar_type", 0);
                            frId = LanProtocol.GetInt(socialRow, "frame_id", 1);
                        }
                    }
                    sim.stSimBaseInfo.stLogoID.wID = (ushort)(avId > 0 ? avId : 15);
                    sim.stSimBaseInfo.stLogoID.bType = (byte)(avType >= 0 && avType <= 3 ? avType : 0);
                    sim.stSimBaseInfo.wLogoFrameID = (ushort)(frId > 0 ? frId : 1);
                }
                if (sim.stSimSnsInfo != null)
                {
                    WemobaSocialNative.Name(sim.stSimSnsInfo.szNickName, displayName);
                }
                OtherPlayersInfoMgr.AddPlayerRoleInfo(sim, false);
            }
            catch
            {
            }

            try
            {
                if (actor.actorInfo != null && actor.actorInfo.headInfo != null)
                {
                    LanHooks.EnsureOnlineFastChatBubbleInitialized(actor.actorInfo.headInfo);
                    if (actor.actorInfo.headInfo.levelInfo != null)
                    {
                        actor.actorInfo.headInfo.levelInfo.SetPlayerName(displayName);
                        actor.actorInfo.headInfo.levelInfo.EnablePlayerName();
                    }
                }
            }
            catch
            {
            }
        }

        public override void OnUpdate()
        {
            base.OnUpdate();
            if (_activeInstance != this) return;
            if (_lastPollRenderFrame != Time.frameCount)
            {
                _lastPollRenderFrame = Time.frameCount;
                WemobaLanSession.PollNetwork();
            }

            if (WemobaLanSession.ForceImmediateLobbyAbort)
            {
                ForceExitBattleToLobby();
                return;
            }

            // RECONNECT_RESP can precede scene creation. Never consume a
            // frame before Start has bound the players and seeded the RNG.
            if (_activeInstance != this || !IsActiveDriverSceneReady ||
                (!string.IsNullOrEmpty(_boundMatchId) && WemobaLanSession.CurrentMatchInit != null &&
                 WemobaLanSession.CurrentMatchInit.MatchId != _boundMatchId)) return;
            if ((WemobaLanSession.IsBattleStarted || WemobaLanSession.MatchEndReported) &&
                !m_bBattleRuning &&
                !m_bBattleIsFinished &&
                !_forcedResultFrame &&
                !_forcedLobbyExit)
            {
                m_bBattleRuning = true;
            }

            if (m_bBattleRuning && !m_bBattleIsFinished && !_forcedResultFrame)
            {
                if (!WemobaLanSession.MatchEndReported)
                {
                    CaptureAndSendLocalInputs(false);
                }
                else
                {
                    ClearAndRecycleInputCollection(mCurrentInputCollection);
                    _hasPendingMoveForward = false;
                }
                // Immediately consume arrived server frames on the current render frame (idempotent, 0 desync)
                // before visual CurrentBattle.OnUpdate advances animations and VFX.
                StepLockstepFrames();
            }
            else if (WemobaLanSession.MatchEndReported && _forcedResultFrame && !_forcedLobbyExit && !m_bBattleIsFinished)
            {
                // Stage A-5 [Review 1 P1-2]: Keep 14.0s fallback lobby exit watchdog alive even after
                // ForceShowSettlementOrFallbackExit() stopped lockstep ticks, in case ResultFrame fails to open.
                if (!LanHooks.IsResultFrameOpenOrLoading())
                {
                    float nowPost = Time.realtimeSinceStartup;
                    if (_lastPostMatchWallTime > 0f)
                    {
                        float dtPost = nowPost - _lastPostMatchWallTime;
                        if (dtPost > 0f)
                        {
                            _postMatchTotalElapsed += (dtPost > 0.5f ? 0.5f : dtPost);
                        }
                    }
                    _lastPostMatchWallTime = nowPost;
                    if (_postMatchTotalElapsed >= 14.0f)
                    {
                        ForceExitBattleToLobby();
                    }
                }
            }

            if (CurrentBattle != null && !_forcedResultFrame && !m_bBattleIsFinished)
            {
                WemobaLanDetRandom.BeginVisualOnlyScope();
                try
                {
                    CurrentBattle.OnUpdate(Time.deltaTime);
                    // Check after the batch, including zero backlog and short
                    // reconnects which never crossed the ten-frame threshold.
                    // At low render rates the live stream may never reach zero backlog.
                    long target = Math.Max(_catchUpTarget, WemobaLanSession.ReconnectViewFrame);
                    if (target > 0L && _currFrame >= target &&
                        !WemobaLanSession.MatchEndReported && WemobaLanSession.IsBattleStarted &&
                        _currFrame + 2L >= WemobaLanSession.HighestReceivedFrame)
                    {
                        RefreshCaughtUpView();
                    }
                }
                finally
                {
                    WemobaLanDetRandom.EndVisualOnlyScope();
                }
            }
        }

        private static int TeamKills(BattleTeam team)
        {
            int kills = 0;
            for (int i = 0; i < team.Members.Count; ++i)
                kills += (int)team.Members[i].actorInfo.RoleData.KillHeroNum;
            return kills;
        }

        private static void RestoreRespawnedModel(BattleActor a, ActorEffectCtrl eff)
        {
            // A delayed death fade can disable the whole model after respawn.
            // Never override a skill, style change or a partially hidden mesh.
            if (a.ActorType != 0 || a.actorInfo.RoleData.DeathNum == 0 ||
                eff.hideAlways || eff.SubComponent == null || a.mSkillState.bInSkillMove ||
                a.behavior.logicMovement.state == null || a.behavior.actorMovement.state == null) return;
            ActorStateId state = a.behavior.logicMovement.state.stateId;
            if (state != a.behavior.actorMovement.state.stateId ||
                (state != ActorStateId.Standing && state != ActorStateId.Running && state != ActorStateId.Attacking)) return;
            for (int i = 0; i < eff.SubComponent.skins.Length; ++i)
                if (eff.SubComponent.skins[i].enabled) return;
            for (int i = 0; i < eff.SubComponent.meshes.Length; ++i)
                if (eff.SubComponent.meshes[i].enabled) return;
            List<Moba.Skill.SkillFlow> flows = BattleDriver.Instance.skillFlowMgr.playingFlow;
            for (int i = 0; i < flows.Count; ++i)
            {
                Moba.Skill.SkillFlow flow = flows[i];
                for (int j = 0; j < flow.runningNode.Count; ++j)
                {
                    Moba.Skill.SkillNode node = flow.runningNode[j];
                    Moba.Skill.HideModel hide = node as Moba.Skill.HideModel;
                    Moba.Skill.HideModelRealTime instant = node as Moba.Skill.HideModelRealTime;
                    string target = hide != null ? hide.targetName :
                        instant != null && instant.hide ? instant.targetName :
                        node is Moba.Skill.InvincibleCutNode ? "Attacker" : null;
                    if (target == null) continue;
                    Moba.Skill.SkillVar variable = node.GetVar(target);
                    if (variable != null && variable.GetActor() == a) return;
                }
            }
            eff.ShowModel();
        }

        private void RefreshCaughtUpView()
        {
            BattleActor me = GetLocalControlledActor();
            if (me == null || me.IsInvalid || CoreEntry.uiMgr == null || CoreEntry.uiMgr.DataRoot == null) return;
            MobaGamePlayData hud = CoreEntry.uiMgr.DataRoot.gamePlayData;
            if (hud == null) return;
            BattleTeam team = CurrentBattle.GetActorTeam(me.actorInfo);
            if (team == null) return;
            WemobaLanDeterministicMoveAgent.RefreshCaughtUpPositions();
            foreach (BattleActor a in CurrentBattle.ActorManager.Actors.Values)
            {
                if (a == null || a.actorInfo == null) continue;
                ActorInfo info = a.actorInfo;
                if (!IsAliveForTargeting(a) || info.behavior == null ||
                    info.behavior.actorMovement == null || info.sceneObjTransform == null) continue;
                // Re-evaluate native visibility without ticking grass timers or AI.
                HideController view = a.m_HideController;
                ActorEffectCtrl eff = info.behavior.actorMovement.ActorEff;
                if (view != null && view.enable && !view.isFading && eff != null)
                {
                    view.state = view.GetHideStateWithOutGrassDelay(me);
                    if (view.state == HiddinState.Displayed) RestoreRespawnedModel(a, eff);
                    view.FreshView();
                }
                info.IsCameraVisable = BattleCamera.IsCameraVisiable(info.sceneObjTransform.position);
                if (info.headInfo != null && info.headInfo.progressBar != null && info.headInfo.uiCamera != null)
                {
                    info.headInfo.progressBar.UpdateImmediate();
                    WemobaBattlePerf.HeadPosition(info.headInfo);
                }
            }
            // Read final RoleData, not the transient HeroKillEvent payload
            // (the native record system increments KillHeroNum afterwards).
            hud.LastMyScore = hud.MyScore = TeamKills(team);
            hud.LastEnemyScore = hud.EnemyScore = TeamKills(CurrentBattle.GetOppositeTeam(team));
            hud.PlayerKillNum = (int)me.actorInfo.RoleData.KillHeroNum;
            hud.PlayerDeathNum = (int)me.actorInfo.RoleData.DeathNum;
            hud.MyAssistsScore = hud.PlayerAssistNum = (int)me.actorInfo.RoleData.AssistNum;
            hud.PlayerKillDogNum = me.actorInfo.RoleData.KillDogNum + me.actorInfo.RoleData.KillMonsterNum;
            WemobaSurrenderAndModeRules.ReconcileLocalUiAfterCatchUp((uint)_currFrame);
            WemobaBattleRenderGuard.RequestCheck("caught-up");
            _catchUpTarget = 0L;
            WemobaLanSession.ReconnectViewFrame = 0u;
        }

        public override void OnFixedUpdate()
        {
            base.OnFixedUpdate();
            // Online lockstep frames are stepped exclusively in OnUpdate() right before CurrentBattle.OnUpdate()
            // so Unity FixedUpdate(50Hz) and Update(60Hz) never interleave out-of-phase or contend 3x on PollNetwork().
        }

        private BattleActor GetLocalControlledActor()
        {
            if (CurrentBattle == null || CurrentBattle.PlayerManager == null)
            {
                return null;
            }
            int myPid = WemobaLanSession.MySlot + 1;
            BattlePlayer bp = CurrentBattle.PlayerManager.GetPlayerById(myPid);
            return (bp != null) ? bp.GetControlledActor() : null;
        }

        private BattleActor FindHeroActorById(int actorId)
        {
            BattleActor a = actorId > 0 && CurrentBattle != null && CurrentBattle.ActorManager != null
                ? CurrentBattle.ActorManager.GetActorById(actorId) : null;
            return a != null && !a.IsInvalid && a.ActorType == 0 ? a : null;
        }

        public static void CancelLocalPick(int id)
        {
            WemobaLanLockstepDriver d = _activeInstance;
            if (d == null) return;
            if (id == 0) d._pendingUnlock = false;
            if (id == 0 || d._pendingExplicitPickActorId == id) d._pendingExplicitPickActorId = 0;
            if (id == 0 || d._lastSyncedAimActorId == id) d._lastSyncedAimActorId = 0;
        }

        public static bool CanPick(BattleActor owner, BattleActor target)
        {
            return IsRetainableAim(owner, target) &&
                (owner.mTomatoMgr == null || owner.mTomatoMgr.CanAISwitchTarget());
        }

        public static bool IsValidEnemyAimTarget(BattleActor self, BattleActor target)
        {
            if (!IsAliveForTargeting(self) || !IsAliveForTargeting(target) ||
                target.ActorId <= 0 || target.ActorId == self.ActorId ||
                self.Team == null || target.Team == null || self.Team.m_TeamType == target.Team.m_TeamType ||
                self.m_HideController == null || target.m_HideController == null)
                return false;

            Battle battle = self.OwnerBattle;
            if (battle == null || battle.ActorManager == null ||
                !object.ReferenceEquals(target.OwnerBattle, battle) ||
                !object.ReferenceEquals(battle.ActorManager.GetActorById(target.ActorId), target) ||
                (target.BuffCtrl != null && target.BuffCtrl.IsInStory()) || !target.CanBeSelect(self))
                return false;

            // Online CanBeSelect already ignores the client-side grass fade (patch B.9).
            return WemobaLanSession.IsOnlineGame || !target.m_HideController.isFading ||
                target.m_HideController.GetHideStateWithOutGrassDelay(self) != HiddinState.Hiddin;
        }

        private bool IsActorInRunAttackState(BattleActor actor)
        {
            return actor != null && actor.behavior != null && actor.behavior.logicMovement != null &&
                actor.behavior.logicMovement.state != null &&
                actor.behavior.logicMovement.state.stateId == ActorStateId.RunAttack;
        }

        private bool ShouldDeferPendingMoveForwardForSkillDebounce(float now, BattleActor myActor)
        {
            if (!_hasPendingMoveForward)
            {
                return false;
            }
            // Keep the cast frame free of movement, then steer RunAttack immediately.
            if (_currFrame == _lastLocalNonNormalSkillFrame) return true;
            if (IsActorInRunAttackState(myActor))
            {
                return false;
            }
            float sinceSkill = now - _lastLocalNonNormalSkillSendTime;
            if (sinceSkill >= 0f && sinceSkill < 0.095f)
            {
                return !HasSignificantMoveForwardTurn(_pendingMoveForward.t5, _pendingMoveForward.t6);
            }
            return false;
        }

        private void FlushPendingMoveForwardToBatch(float now, BattleActor myActor)
        {
            if (!_hasPendingMoveForward) return;
            if (ShouldDeferPendingMoveForwardForSkillDebounce(now, myActor)) return;
            _pendingMoveForward.frame_cnt = (int)_currFrame;
            _outgoingBatch.Add(_pendingMoveForward);
            _lastMoveForwardDirX = _pendingMoveForward.t5;
            _lastMoveForwardDirZ = _pendingMoveForward.t6;
            _hasPendingMoveForward = false;
            _lastMoveForwardSendTime = now;
        }

        private bool HasSignificantMoveForwardTurn(int dirX, int dirZ)
        {
            long prevX = (long)_lastMoveForwardDirX;
            long prevZ = (long)_lastMoveForwardDirZ;
            long curX = (long)dirX;
            long curZ = (long)dirZ;
            long prevSq = prevX * prevX + prevZ * prevZ;
            long curSq = curX * curX + curZ * curZ;
            if (prevSq <= 0L || curSq <= 0L)
            {
                return curSq > 0L;
            }
            long dot = prevX * curX + prevZ * curZ;
            if (dot <= 0L)
            {
                return true;
            }
            double denom = Math.Sqrt((double)prevSq * (double)curSq);
            return (denom <= 1.0) || ((double)dot < 0.82 * denom);
        }

        private void TryAppendUnsyncedLocalAimPick(BattleActor myActor, int myPid, float now, bool forceSendEvenIfSame)
        {
            if (myActor == null || myActor.IsInvalid || WemobaLanSession.ShouldActorUseAutoAI(myActor))
            {
                return;
            }
            ExpireStalePendingExplicitPick(now);
            if (myActor.actorInfo != null && myActor.actorInfo.IsDead())
            {
                _lastSyncedAimActorId = 0;
                _pendingUnlock = false;
                _pendingExplicitPickActorId = 0;
                return;
            }
            if (_pendingUnlock) return;
            BattleActor aim = myActor.curAim;
            if (!CanPick(myActor, aim))
            {
                if (_pendingExplicitPickActorId == 0)
                {
                    _lastSyncedAimActorId = 0;
                }
                return;
            }
            int aimId = aim.ActorId;
            if (_pendingExplicitPickActorId > 0)
            {
                // Never let an incidental auto-selection replace an outstanding explicit click.
                return;
            }
            else if (!forceSendEvenIfSame && aimId == _lastSyncedAimActorId)
            {
                return;
            }

            // Avoid emitting duplicate Pick for the exact same target within the same outgoing frame batch
            for (int i = _outgoingBatch.Count - 1; i >= 0; i--)
            {
                if (_outgoingBatch[i].cmd_id == 7)
                {
                    if (_outgoingBatch[i].t1 == aimId)
                    {
                        _lastSyncedAimActorId = aimId;
                        return;
                    }
                    break;
                }
            }

            FlushPendingMoveForwardToBatch(now, myActor);
            comm_sync_struct pickSync = new comm_sync_struct();
            pickSync.cmd_id = 7;
            pickSync.player_id = myPid;
            pickSync.frame_cnt = (int)_currFrame;
            pickSync.t1 = aimId;
            _outgoingBatch.Add(pickSync);
        }

        private void CaptureAndSendLocalInputs(bool fromUiControllerTick)
        {
            if (WemobaLanSession.IsReplayMode)
            {
                ClearAndRecycleInputCollection(mCurrentInputCollection);
                _hasPendingMoveForward = false;
                return;
            }
            _outgoingBatch.Clear();
            int myPid = WemobaLanSession.MySlot + 1;
            float now = Time.realtimeSinceStartup;
            ExpireStalePendingExplicitPick(now);
            bool isConnected = WemobaLanSession.Socket.IsConnected;
            BattleActor myActor = GetLocalControlledActor();

            if (myActor != null && !myActor.IsInvalid)
            {
                if (myActor.actorInfo != null && myActor.actorInfo.IsDead())
                {
                    _lastSyncedAimActorId = 0;
                    _pendingUnlock = false;
                    _pendingExplicitPickActorId = 0;
                }
                else if (myActor.curAim == null || !IsValidEnemyAimTarget(myActor, myActor.curAim))
                {
                    // Never mutate myActor.curAim locally on render frames; deterministic clearing runs in ExecuteSingleAuthoritativeFrame.
                    if (_pendingExplicitPickActorId == 0)
                    {
                        _lastSyncedAimActorId = 0;
                    }
                }
            }

            bool rejectedPick = false;
            bool batchHasExplicitPick = false;
            if (mCurrentInputCollection != null)
            {
                try
                {
                    int count = mCurrentInputCollection.GetCount();
                    // Scan for later intent without marking the request as queued. [PlaySkill(4), Pick(7)] never
                    // injects a stale pre-echo myActor.curAim Pick!
                    bool hasLaterPick = false;
                    for (int k = 0; k < count; k++)
                    {
                        BattleInput queued = mCurrentInputCollection.GetAt(k);
                        if (queued != null && queued.cmdId == 7 && queued.args != null) { hasLaterPick = true; break; }
                    }
                    for (int i = 0; i < count; i++)
                    {
                        BattleInput bi = mCurrentInputCollection.GetAt(i);
                        // Guard against Battle::AddUIInput() (cmdId == 9, args == null) and any unsupported cmdId
                        if (bi == null || bi.args == null || bi.cmdId < 1 || bi.cmdId > 7)
                        {
                            continue;
                        }
                        bi.playerID = myPid;
                        bi.frame = (int)_currFrame;

                        comm_sync_struct encoded = new comm_sync_struct();
                        bi.EnCode(ref encoded);
                        BattleInputArgs_MoveForward mfOut = bi.args as BattleInputArgs_MoveForward;
                        if (mfOut != null)
                        {
                            encoded.t5 = mfOut.screenDir.x;
                            encoded.t6 = mfOut.screenDir.z;
                            encoded.t7 = mfOut.mode;
                        }
                        else
                        {
                            BattleInputArgs_PlaySkill psOut = bi.args as BattleInputArgs_PlaySkill;
                            if (psOut != null)
                            {
                                encoded.t7 = psOut.dir.z;
                                int friendActorId = (bi.mExtFriendActor != null && !bi.mExtFriendActor.IsInvalid &&
                                                     bi.mExtFriendActor.ActorId > 0 && bi.mExtFriendActor.ActorId <= 0x3FFFFFFF)
                                    ? bi.mExtFriendActor.ActorId
                                    : 0;
                                encoded.t2 = (friendActorId << 1) | (psOut.bManual ? 1 : 0);
                                if (isConnected && bi.cmdId == 4) WemobaInputBuffer.ObserveOutgoingPlaySkill(psOut, bi.mExtFriendActor);
                            }
                        }
                        encoded.player_id = myPid;
                        encoded.frame_cnt = (int)_currFrame;

                        if (encoded.cmd_id == 2)
                        {
                            if (isConnected)
                            {
                                // Always record the latest joystick vector even inside the 95ms post-skill debounce window;
                                // defer emission until the 95ms window expires (unless a sharp turn occurs or MoveEnd clears it).
                                _pendingMoveForward = encoded;
                                _hasPendingMoveForward = true;
                            }
                            else
                            {
                                _hasPendingMoveForward = false;
                            }
                        }
                        else
                        {
                            if (isConnected)
                            {
                                if (encoded.cmd_id == 7)
                                {
                                    FlushPendingMoveForwardToBatch(now, myActor);
                                    BattleActor picked = (encoded.t1 > 0 && CurrentBattle != null && CurrentBattle.ActorManager != null)
                                        ? CurrentBattle.ActorManager.GetActorById(encoded.t1)
                                        : null;
                                    if (encoded.t1 == 0 ? !CanUnlock(myActor) : !CanPick(myActor, picked))
                                    {
                                        rejectedPick = true;
                                        LanHooks.RejectLocalPick(myActor, encoded.t1);
                                        continue;
                                    }
                                    rejectedPick = false;
                                }
                                else if (encoded.cmd_id == 4)
                                {
                                    int normalSkillId = (myActor != null && myActor.behavior != null)
                                        ? myActor.behavior.GetNormalSkillID()
                                        : 0;
                                    bool isNonNormalSkill = (encoded.t1 > 0 && encoded.t1 != normalSkillId);
                                    if (!isNonNormalSkill && rejectedPick) continue;
                                    if (isNonNormalSkill)
                                    {
                                        // v9.3: NEVER flush _pendingMoveForward into the same lockstep frame as a non-normal PlaySkill!
                                        // Putting [MoveForward(2), PlaySkill(4)] in the same frame sets BEVCMD_MOVEPOS on the cast tick,
                                        // causing BevActionSkill::_DoExecute (invoked in the same BevNodeTerminal::_DoTick right after _DoEnter)
                                        // to immediately abort and cancel HeroTimeMove dash skills (e.g. #54 灵狐公主 Skill 2) before they move.
                                        // W3 [P0]: Discard stale pre-cast _pendingMoveForward instead of flushing it 95ms later
                                        // right into SNSpell's 0~0.3s ActorStateNode lock window (Longnv R / Fengbao / Panshen).
                                        // If the player keeps holding the joystick after casting, subsequent frames emit fresh MoveForward.
                                        if (_hasPendingMoveForward)
                                        {
                                            _lastMoveForwardDirX = _pendingMoveForward.t5;
                                            _lastMoveForwardDirZ = _pendingMoveForward.t6;
                                            _hasPendingMoveForward = false;
                                        }
                                        _lastLocalNonNormalSkillSendTime = now;
                                        _lastLocalNonNormalSkillFrame = _currFrame;
                                    }
                                    else
                                    {
                                        FlushPendingMoveForwardToBatch(now, myActor);
                                    }
                                    // Only prepend unsynced myActor.curAim Pick when curAim actually differs from
                                    // _lastSyncedAimActorId, this batch carries no explicit Pick(7), and none is in flight.
                                    if (!batchHasExplicitPick && !hasLaterPick && !rejectedPick)
                                    {
                                        TryAppendUnsyncedLocalAimPick(myActor, myPid, now, false);
                                    }
                                }
                                else if (encoded.cmd_id == 3)
                                {
                                    _hasPendingMoveForward = false;
                                    _lastMoveForwardDirX = 0;
                                    _lastMoveForwardDirZ = 0;
                                }
                                else
                                {
                                    FlushPendingMoveForwardToBatch(now, myActor);
                                }
                                _outgoingBatch.Add(encoded);
                                if (encoded.cmd_id == 7)
                                {
                                    batchHasExplicitPick = true;
                                }
                            }
                            else if (encoded.cmd_id == 7)
                            {
                                LanHooks.RejectLocalPick(myActor, encoded.t1);
                            }
                            else if (encoded.cmd_id == 3)
                            {
                                _hasPendingMoveForward = false;
                                _lastMoveForwardDirX = 0;
                                _lastMoveForwardDirZ = 0;
                            }
                        }
                    }
                }
                finally
                {
                    ClearAndRecycleInputCollection(mCurrentInputCollection);
                }
            }

            // When local target-lock UI updates curAim and invokes ControllerFramTick()
            // without appending to mCurrentInputCollection, immediately broadcast the authoritative Pick target.
            if (fromUiControllerTick && isConnected && !rejectedPick && _outgoingBatch.Count == 0)
            {
                TryAppendUnsyncedLocalAimPick(myActor, myPid, now, false);
            }

            if (!isConnected)
            {
                _hasPendingMoveForward = false;
                _pendingUnlock = false;
                LanHooks.RejectLocalPick(myActor, _pendingExplicitPickActorId);
                // Preserve queued extended commands (shop buy/sell, skill upgrade, auto-AI toggle)
                // in WemobaLanSession until auto-reconnect restores the socket.
                return;
            }

            if (_hasPendingMoveForward &&
                _currFrame > 0L &&
                !ShouldDeferPendingMoveForwardForSkillDebounce(now, myActor) &&
                ((_lastMoveForwardDirX == 0 && _lastMoveForwardDirZ == 0) ||
                 now - _lastMoveForwardSendTime >= 0.025f ||
                 (now - _lastMoveForwardSendTime >= 0.015f &&
                  HasSignificantMoveForwardTurn(_pendingMoveForward.t5, _pendingMoveForward.t6))))
            {
                FlushPendingMoveForwardToBatch(now, myActor);
            }

            int extStartIdx = _outgoingBatch.Count;
            WemobaLanSession.DrainPendingExtCommands(_outgoingBatch, 16);
            DeduplicateDrainedExtCommands(_outgoingBatch, extStartIdx);
            CoalesceAndThrottleOutgoingBatch(_outgoingBatch, (uint)_currFrame, now);

            bool queuedToSocket = false;
            int batchCount = _outgoingBatch.Count;
            if (batchCount == 1)
            {
                uint hint = (uint)_currFrame;
                byte[] wire = LanProtocol.EncodeFrameInputWireFrame(hint, _outgoingBatch[0]);
                queuedToSocket = WemobaLanSession.Socket.TrySendRawFrame(wire);
            }
            else if (batchCount > 1)
            {
                uint hint = (uint)_currFrame;
                byte[][] encodedFrames = new byte[batchCount][];
                int totalBytes = 0;
                for (int i = 0; i < batchCount; i++)
                {
                    byte[] part = LanProtocol.EncodeFrameInputWireFrame(hint, _outgoingBatch[i]);
                    encodedFrames[i] = part;
                    if (part != null)
                    {
                        totalBytes += part.Length;
                    }
                }
                if (totalBytes > 0)
                {
                    byte[] combined = new byte[totalBytes];
                    int offset = 0;
                    for (int i = 0; i < batchCount; i++)
                    {
                        byte[] part = encodedFrames[i];
                        if (part != null && part.Length > 0)
                        {
                            Buffer.BlockCopy(part, 0, combined, offset, part.Length);
                            offset += part.Length;
                        }
                    }
                    queuedToSocket = WemobaLanSession.Socket.TrySendRawFrame(combined);
                }
            }
            // Pending means the request survived throttling AND entered the socket queue.
            for (int k = 0; k < batchCount; k++)
            {
                // Never replay a purchase or upgrade discarded by batch deduplication.
                WemobaLanSession.TrackOutgoingCommand(_outgoingBatch[k], queuedToSocket);
                if (_outgoingBatch[k].cmd_id != 7) continue;
                int id = _outgoingBatch[k].t1;
                if (!queuedToSocket)
                {
                    LanHooks.RejectLocalPick(myActor, id);
                    continue;
                }
                _lastSyncedAimActorId = id;
                if (!batchHasExplicitPick) continue;
                _pendingUnlock = id == 0;
                _pendingExplicitPickActorId = id;
                _pendingExplicitPickSentTime = now;
            }
        }

        private void CoalesceAndThrottleOutgoingBatch(List<comm_sync_struct> batch, uint hintFrame, float now)
        {
            if (batch == null || batch.Count == 0)
            {
                return;
            }
            // Collapse consecutive MoveForward(2) commands inside the same outgoing batch, keeping the latest vector.
            if (batch.Count > 1)
            {
                for (int i = batch.Count - 1; i > 0; i--)
                {
                    if (batch[i].cmd_id == 2 && batch[i - 1].cmd_id == 2)
                    {
                        batch.RemoveAt(i - 1);
                    }
                }
            }
            // Guard against server MAX_CMDS_PER_PLAYER_PER_TICK (64), especially during frame=0..2 startup burst:
            // reset budget whenever the authoritative frame advances or a 66ms tick window elapses.
            if (hintFrame != _lastSentHintFrame ||
                now - _lastSentHintWindowStart < 0f ||
                now - _lastSentHintWindowStart >= 0.066f)
            {
                _lastSentHintFrame = hintFrame;
                _lastSentHintWindowStart = now;
                _sentCmdsInHintWindow = 0;
            }
            // Before server frame 1 starts ticking, drop raw MoveForward(2) bursts so loading-finish swipes
            // never pile up into server frame=1; joystick re-emits immediately once _currFrame >= 1.
            for (int i = batch.Count - 1; i >= 0; i--)
            {
                bool isMove = (batch[i].cmd_id == 2);
                if (isMove && (hintFrame == 0u || _sentCmdsInHintWindow >= 24))
                {
                    batch.RemoveAt(i);
                }
            }
            // Hard ceiling below server's 64/tick cap: drop oldest MoveForward first, then excess tail if still >48.
            int allowed = 48 - _sentCmdsInHintWindow;
            if (allowed < 0) allowed = 0;
            while (batch.Count > allowed)
            {
                int dropIdx = -1;
                for (int i = 0; i < batch.Count; i++)
                {
                    if (batch[i].cmd_id == 2)
                    {
                        dropIdx = i;
                        break;
                    }
                }
                if (dropIdx >= 0)
                {
                    batch.RemoveAt(dropIdx);
                }
                else
                {
                    comm_sync_struct dropped = batch[batch.Count - 1];
                    if (dropped.cmd_id == 7) LanHooks.RejectLocalPick(GetLocalControlledActor(), dropped.t1);
                    batch.RemoveAt(batch.Count - 1);
                }
            }
            _sentCmdsInHintWindow += batch.Count;
        }

        private void ApplyRemoteAuthoritativeSettlement(int winningTeam, bool isSurrender)
        {
            if (_remoteSettlementApplied || CurrentBattle == null || (winningTeam != 1 && winningTeam != 2))
            {
                return;
            }
            _remoteSettlementApplied = true;
            WemobaLanSession.ClearCachedResultDataLists();

            bool isMyWin = (winningTeam == WemobaLanSession.MyTeam);
            try
            {
                string tipMsg = isSurrender
                    ? (isMyWin ? "敌方已投降，我方获胜！" : "我方已投降，对局结束")
                    : (isMyWin ? "对局已结束：胜利！" : "对局已结束：失败");
                TipsMgr.ShowSysTips(tipMsg, null, string.Empty, 3.5f);
                if (FmodMgr.Instance != null)
                {
                    FmodMgr.Instance.PlayOneShot(isMyWin ? "AudioEvent/General/jipo_shengli" : "AudioEvent/General/jipo_shibai");
                }
            }
            catch
            {
            }

            try
            {
                // Battle::OnSurrenderResult(teamID, result=1) expects surrendering teamID:
                //   teamID == 1 (Blue surrendered) -> ResultType = RedWin  (winning_team = 2)
                //   teamID == 2 (Red surrendered)  -> ResultType = BlueWin (winning_team = 1)
                int surrenderingTeamId = (winningTeam == 2) ? 1 : 2;
                CurrentBattle.OnSurrenderResult(surrenderingTeamId, 1);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] ApplyRemoteAuthoritativeSettlement warning: " + ex.Message);
            }
        }

        private void StepLockstepFrames()
        {
            if (WemobaLanSession.ForceImmediateLobbyAbort)
            {
                ForceExitBattleToLobby();
                return;
            }
            if (CurrentBattle == null) return;
            ForceDisableHalveFrame();

            int renderFrame = Time.frameCount;
            if (renderFrame != _lastStepRenderFrame)
            {
                _lastStepRenderFrame = renderFrame;
                _stepsThisRenderFrame = 0;
                _renderFrameStepElapsedSec = 0f;
            }

            // Post-settlement local tick continuation:
            // Once base crystal is destroyed (MatchEndReported == true), server has received END_MATCH_REQ and stopped
            // sending frames. Drain the continuous prefix of buffered server frames and step
            // empty authoritative frames locally every 0.066s so PvcMobaPhase_Complete finishes the crystal explosion
            // animation and opens the native Victory/Defeat settlement panel!
            if (WemobaLanSession.MatchEndReported)
            {
                VisualStepHz = 15;
                VisualFrameSec = 1f / WemobaGraphicsQuality.ResolveTargetFps();
                if (_currFrame == 0L && WemobaLanSession.LastMatchWinningTeam == 0)
                {
                    ForceExitBattleToLobby();
                    m_bBattleRuning = false;
                    return;
                }
                if (_forcedResultFrame || LanHooks.IsResultFrameOpenOrLoading())
                {
                    _forcedResultFrame = true;
                    m_bBattleRuning = false;
                    return;
                }

                try
                {
                    if (Time.timeScale < 1.0f)
                    {
                        Time.timeScale = 1.0f;
                    }
                }
                catch
                {
                }

                float now = Time.realtimeSinceStartup;
                if (!_postMatchLocalTickInit)
                {
                    _postMatchLocalTickInit = true;
                    _lastPostMatchLocalTickTime = now - 0.066f;
                    _lastPostMatchWallTime = now;
                    _postMatchUnfinishedElapsed = 0f;
                    _postMatchTotalElapsed = 0f;
                }

                float wallDt = now - _lastPostMatchWallTime;
                _lastPostMatchWallTime = now;
                if (wallDt < 0f) wallDt = 0f;
                if (wallDt > 0.5f) wallDt = 0.5f;
                _postMatchTotalElapsed += wallDt;

                if (!_postMatchResidualDrained)
                {
                    uint highestBuffered = WemobaLanSession.HighestReceivedFrame;
                    if (highestBuffered <= (uint)_currFrame)
                    {
                        _postMatchResidualDrained = true;
                    }
                    else
                    {
                        int drainedResidual = 0;
                        while (!m_bWillEndBattle &&
                               !m_bBattleIsFinished &&
                               drainedResidual < MAX_CATCHUP_STEPS_PER_RENDER_FRAME &&
                               _stepsThisRenderFrame < MAX_CATCHUP_STEPS_PER_RENDER_FRAME &&
                               (_stepsThisRenderFrame < 1 || _renderFrameStepElapsedSec < MAX_STEP_BUDGET_PER_RENDER_FRAME_SEC) &&
                               (uint)_currFrame < highestBuffered)
                        {
                            uint pendingNext = (uint)(_currFrame + 1L);
                            ServerFrameBroadcast residualFb;
                            if (!WemobaLanSession.TryConsumeServerFrame(pendingNext, out residualFb))
                            {
                                // History is closed at match end. Stop at the
                                // first gap rather than inventing command frames.
                                _postMatchResidualDrained = true;
                                break;
                            }
                            float resT0 = Time.realtimeSinceStartup;
                            ExecuteSingleAuthoritativeFrame(residualFb, (highestBuffered - (uint)_currFrame) > 2u);
                            float resDt = Time.realtimeSinceStartup - resT0;
                            if (resDt > 0f)
                            {
                                _renderFrameStepElapsedSec += resDt;
                            }
                            drainedResidual++;
                            _stepsThisRenderFrame++;
                            if (CheckAndFinishBattleIfNeeded())
                            {
                                return;
                            }
                        }
                        if ((uint)_currFrame >= highestBuffered)
                        {
                            _postMatchResidualDrained = true;
                        }
                    }
                }

                if (m_bWillEndBattle || m_bBattleIsFinished)
                {
                    CheckAndFinishBattleIfNeeded();
                    return;
                }

                if (!_postMatchResidualDrained)
                {
                    return;
                }

                // Remote Surrender immediate native settlement:
                // SurrenderAI runs locally on the surrendering phone without emitting lockstep commands.
                // Once all buffered authoritative frames have drained, drive CurrentBattle.OnSurrenderResult
                // on remote clients so the surrendering team's crystal explodes and native Victory/Defeat UI opens!
                if (!_remoteSettlementApplied &&
                    CurrentBattle != null &&
                    !CurrentBattle.CheckRunningComplete() &&
                    WemobaLanSession.LastMatchEndReason == "SURRENDER" &&
                    (WemobaLanSession.LastMatchWinningTeam == 1 || WemobaLanSession.LastMatchWinningTeam == 2))
                {
                    ApplyRemoteAuthoritativeSettlement(WemobaLanSession.LastMatchWinningTeam, true);
                }

                int localStepped = 0;
                while (now - _lastPostMatchLocalTickTime >= 0.066f &&
                       localStepped < MAX_NORMAL_STEPS_PER_RENDER_FRAME &&
                       _stepsThisRenderFrame < MAX_NORMAL_STEPS_PER_RENDER_FRAME &&
                       (_stepsThisRenderFrame < 1 || _renderFrameStepElapsedSec < MAX_STEP_BUDGET_PER_RENDER_FRAME_SEC) &&
                       !m_bWillEndBattle &&
                       !m_bBattleIsFinished)
                {
                    _lastPostMatchLocalTickTime += 0.066f;
                    if (now - _lastPostMatchLocalTickTime > 0.264f)
                    {
                        _lastPostMatchLocalTickTime = now;
                    }

                    ServerFrameBroadcast localFb = new ServerFrameBroadcast();
                    localFb.FrameNo = (uint)(_currFrame + 1L);
                    localFb.Commands = EmptyCommands;
                    float locT0 = Time.realtimeSinceStartup;
                    ExecuteSingleAuthoritativeFrame(localFb);
                    float locDt = Time.realtimeSinceStartup - locT0;
                    if (locDt > 0f)
                    {
                        _renderFrameStepElapsedSec += locDt;
                    }
                    localStepped++;
                    _stepsThisRenderFrame++;

                    if (LanHooks.IsResultFrameOpenOrLoading())
                    {
                        _forcedResultFrame = true;
                        m_bBattleRuning = false;
                        return;
                    }

                    if (CheckAndFinishBattleIfNeeded())
                    {
                        return;
                    }

                    if (CurrentBattle != null && CurrentBattle.CheckRunningComplete())
                    {
                        _postMatchUnfinishedElapsed = 0f;
                    }
                    else
                    {
                        _postMatchUnfinishedElapsed += 0.066f;
                        int wt = WemobaLanSession.LastMatchWinningTeam;
                        if (!_remoteSettlementApplied &&
                            _postMatchUnfinishedElapsed >= 1.5f &&
                            CurrentBattle != null &&
                            (wt == 1 || wt == 2))
                        {
                            ApplyRemoteAuthoritativeSettlement(wt, WemobaLanSession.LastMatchEndReason == "SURRENDER");
                            if (CurrentBattle.CheckRunningComplete())
                            {
                                _postMatchUnfinishedElapsed = 0f;
                                continue;
                            }
                        }

                        if (_postMatchUnfinishedElapsed >= 8.5f)
                        {
                            ForceShowSettlementOrFallbackExit();
                            return;
                        }
                    }
                }

                // Absolute wall-clock watchdog (thresholds set safely above native 8.0s showResultTime):
                // 9.5s opens ResultFrame with synthesized non-null BattleResult & full 10-player stats;
                // 14.0s falls back to lobby ONLY if ResultFrame failed to open.
                if (_postMatchTotalElapsed >= 9.5f && !_forcedResultFrame && !m_bWillEndBattle && !m_bBattleIsFinished)
                {
                    ForceShowSettlementOrFallbackExit();
                    return;
                }
                if ((WemobaLanSession.IsReplayMode && _postMatchTotalElapsed >= 1.0f) ||
                    (_postMatchTotalElapsed >= 14.0f && !_forcedLobbyExit))
                {
                    ForceExitBattleToLobby();
                    return;
                }
                return;
            }

            long backlog = (long)WemobaLanSession.HighestReceivedFrame - _currFrame;
            if (backlog <= 0L)
            {
                return;
            }
            ReplayControlData rCtrl = WemobaLanSession.ActiveReplayCtrl;
            bool replayFast = (rCtrl != null && rCtrl.IsReplay && rCtrl.SpeedMult > 1);
            if (replayFast)
            {
                try
                {
                    float wantScale = (float)rCtrl.SpeedMult;
                    if (Mathf.Abs(Time.timeScale - wantScale) > 0.01f)
                    {
                        Time.timeScale = wantScale;
                    }
                }
                catch
                {
                }
            }
            // Reserve burst processing for reconnect history or a multi-second stall.
            // Once recovery begins, finish the original batch even as the queue shrinks.
            bool isCatchingUp = replayFast ? backlog > 90L :
                (backlog > 45L || _currFrame < _catchUpTarget ||
                 (backlog >= 10L && _currFrame < WemobaLanSession.ReconnectViewFrame));
            if (isCatchingUp && _currFrame >= _catchUpTarget)
                _catchUpTarget = WemobaLanSession.HighestReceivedFrame;

            bool paced = !isCatchingUp && !replayFast;
            int stepHz = paced ? 15 + (int)Math.Min(15L, backlog - 1L) : 15;
            double batchStart = Time.realtimeSinceStartup;
            if (paced && batchStart < _nextStepDeadline) return;

            int quota = isCatchingUp ? MAX_CATCHUP_STEPS_PER_RENDER_FRAME :
                (replayFast ? Math.Min(MAX_CATCHUP_STEPS_PER_RENDER_FRAME, Math.Max(4, rCtrl.SpeedMult + 1))
                            : MAX_NORMAL_STEPS_PER_RENDER_FRAME);
            int maxSteps = quota - _stepsThisRenderFrame;
            VisualFrameSec = 1f / WemobaGraphicsQuality.ResolveTargetFps();
            float frameStepBudgetSec = isCatchingUp ? MAX_STEP_BUDGET_PER_RENDER_FRAME_SEC :
                Mathf.Min(MAX_STEP_BUDGET_PER_RENDER_FRAME_SEC, 0.6f * VisualFrameSec);
            // Stop between steps even when a single expensive step exhausts the budget.
            int stepped = 0;
            while (stepped < maxSteps && !m_bWillEndBattle && !m_bBattleIsFinished)
            {
                if (_renderFrameStepElapsedSec >= frameStepBudgetSec)
                {
                    break;
                }

                uint nextFrameNo = (uint)(_currFrame + 1L);
                ServerFrameBroadcast fb;
                if (!WemobaLanSession.TryConsumeServerFrame(nextFrameNo, out fb))
                {
                    if (WemobaLanSession.HighestReceivedFrame >= nextFrameNo)
                    {
                        WemobaLanSession.SendReplayReq(nextFrameNo, 0);
                    }
                    break;
                }

                float stepT0 = Time.realtimeSinceStartup;
                // Carry render quantization forward, but never bank a burst during a
                // network gap. Advance only after acquiring the next contiguous frame.
                double period = 1.0 / stepHz;
                if (!paced || batchStart - _nextStepDeadline > period * 0.5)
                    _nextStepDeadline = batchStart;
                _nextStepDeadline += period;
                VisualStepHz = stepHz;
                ExecuteSingleAuthoritativeFrame(fb, isCatchingUp);
                float stepEnd = Time.realtimeSinceStartup;
                float stepDt = stepEnd - stepT0;
                if (stepDt > 0f)
                {
                    _renderFrameStepElapsedSec += stepDt;
                }
                stepped++;
                _stepsThisRenderFrame++;

                if (CheckAndFinishBattleIfNeeded())
                {
                    break;
                }
            }
        }

        private bool CheckAndFinishBattleIfNeeded()
        {
            if (m_bWillEndBattle && !m_bBattleIsFinished)
            {
                m_bBattleIsFinished = true;
                if (CoreEntry.transActionMgr != null)
                {
                    CoreEntry.transActionMgr.CleanBattle();
                }
                return true;
            }
            return m_bBattleIsFinished;
        }

        private void ForceShowSettlementOrFallbackExit()
        {
            if (_forcedResultFrame)
            {
                return;
            }
            if (LanHooks.IsResultFrameOpenOrLoading())
            {
                _forcedResultFrame = true;
                m_bBattleRuning = false;
                return;
            }
            _forcedResultFrame = true;
            int wt = WemobaLanSession.LastMatchWinningTeam;
            bool isSurrender = (WemobaLanSession.LastMatchEndReason == "SURRENDER");
            try
            {
                if (CurrentBattle != null)
                {
                    if (!_remoteSettlementApplied && (wt == 1 || wt == 2))
                    {
                        ApplyRemoteAuthoritativeSettlement(wt, isSurrender);
                    }

                    BattleResult res = LanHooks.PrepareAuthoritativeBattleResultAndStats(CurrentBattle, wt, isSurrender);
                    WemobaLanSession.ClearCachedResultDataLists();

                    CurrentBattle.OnCleanBattleUI(true);
                    if (UIManager.Instance != null)
                    {
                        UIManager.Instance.DisableInterface("BattleResultEfxWin", null, false);
                        UIManager.Instance.DisableInterface("BattleResultEfxLose", null, false);
                        UIManager.Instance.DisableInterface("ShopingamePanel", null, false);
                        UIManager.Instance.DisableInterface("CombatInterface", null, false);
                        UIManager.Instance.DisableInterface("CombatInterface5v5", null, false);
                        UIManager.Instance.DisableInterface("HUDContainer", null, false);
                        UIManager.Instance.DisableInterface("MiniMap", null, false);
                        UIManager.Instance.EnableInterface("ResultFrame", null, res, false);
                    }

                    // Stop lockstep ticks without destroying CurrentBattle / session state prematurely;
                    // ResultFrameCtrl::OnShow reads PVCMobaBattle & BattleInfo statistics, and ClickContinue
                    // cleanly transitions to mainmenu and runs OnDeInit.
                    m_bBattleRuning = false;
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] ForceShowSettlementOrFallbackExit failed: " + ex.Message);
            }
            ForceExitBattleToLobby();
        }

        private void ForceExitBattleToLobby()
        {
            if (_forcedLobbyExit)
            {
                return;
            }
            if (LanHooks.IsPostBattleExitArmed() || LanHooks.IsResultFrameOpenOrLoading())
            {
                _forcedLobbyExit = true;
                m_bBattleRuning = false;
                return;
            }
            _forcedLobbyExit = true;
            int wt = WemobaLanSession.LastMatchWinningTeam;
            try
            {
                string tipMsg = (wt == 1 || wt == 2)
                    ? ((wt == WemobaLanSession.MyTeam) ? "对局已结束：胜利！" : "对局已结束：失败")
                    : "对局已结束，正在返回大厅";
                TipsMgr.ShowSysTips(tipMsg, null, string.Empty, 3.0f);
            }
            catch
            {
            }
            try
            {
                DoWillFinishBattle();
                CheckAndFinishBattleIfNeeded();
            }
            catch
            {
            }
            LanHooks.ArmPostBattleExitWatchdog(false);
        }

        private void EnforceHumanHeroesNoAutoAI()
        {
            if (CurrentBattle == null) return;
            EnforceTeamHumanHeroesNoAutoAI(CurrentBattle.BlueTeam);
            EnforceTeamHumanHeroesNoAutoAI(CurrentBattle.RedTeam);
        }

        private static void EnforceTeamHumanHeroesNoAutoAI(BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> members = null;
            team.GetMembersByType(BattleActorType.BattleActorTypeHero, ref members);
            if (members == null) return;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor actor = members[i];
                if (actor != null && !actor.IsInvalid && actor.ActorType == 0 && !WemobaLanSession.ShouldActorUseAutoAI(actor))
                {
                    if (actor.GetPVPMobaHostAI())
                    {
                        actor.SetPVPMobaHostAI(false);
                    }
                    // Preserve official press-once-to-auto-attack flags:
                    // BEV_AUTO_NORMALSKILL (1), BEV_AUTO_SEEKTARGET (3), and BEV_SEMI_AUTO (1).
                    if (actor.m_AISystem != null)
                    {
                        for (int t = 0; t < 15; t++)
                        {
                            if (t == 1 || t == 3) continue;
                            actor.m_AISystem.SetAutoFlag((Bev_AIAutoControlType)t, false);
                        }
                    }
                }
            }
        }

        private bool IsAuthoritativeSlotNonNormalSkill(int slotIndex, int skillId)
        {
            if (skillId <= 0)
            {
                return false;
            }
            if (CurrentBattle != null && CurrentBattle.PlayerManager != null)
            {
                BattlePlayer bp = CurrentBattle.PlayerManager.GetPlayerById(slotIndex + 1);
                BattleActor actor = (bp != null) ? bp.GetControlledActor() : null;
                if (actor != null && actor.behavior != null)
                {
                    int normalSkillId = actor.behavior.GetNormalSkillID();
                    if (skillId == normalSkillId) return false;
                    Moba.Skill.MobaSkill skill = actor.behavior.FindSkillById(skillId);
                    if (skill != null && skill.skillData != null) return !skill.IsNormalSkill();
                }
            }
            return true;
        }

        private void ExecuteSingleAuthoritativeFrame(ServerFrameBroadcast fb)
        {
            ExecuteSingleAuthoritativeFrame(fb, false);
        }

        private void ExecuteSingleAuthoritativeFrame(ServerFrameBroadcast fb, bool isCatchingUp)
        {
            long prevFrame = _currFrame;
            _currFrame = (long)fb.FrameNo;
            ExecutedAuthoritativeFrames = (int)_currFrame;
            WemobaLanSession.LastExecutedFrame = fb.FrameNo;

            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            long prevTime100us = (prevFrame * 10000L) / (long)fps;
            long currTime100us = (_currFrame * 10000L) / (long)fps;
            _currFrameInterval = currTime100us - prevTime100us;
            if (_currFrameInterval <= 0L)
            {
                _currFrameInterval = 10000L / (long)fps;
            }

            if (mLastInputCollection == null)
            {
                mLastInputCollection = new BattleInputCollection();
            }
            ClearAndRecycleInputCollection(mLastInputCollection);

            // Isolate mCurrentInputCollection, mark authoritative logic frame & RNG scope,
            // snap all visuals to logic, and deterministically sanitize invalid curAim across all heroes.
            BattleInputCollection savedLocalInputs = mCurrentInputCollection;
            ClearAndRecycleInputCollection(_dummyLogicInputCollection);
            mCurrentInputCollection = _dummyLogicInputCollection;
            EnterAuthoritativeLogicFrame();
            WemobaLanDetRandom.BeginAuthoritativeLogicScope();
            try
            {
                WemobaLanDesyncBlackbox.SampleSubPhaseCrc(CurrentBattle, fb.FrameNo, 0);
                WemobaLanDeterministicMoveAgent.SnapAllVisualsToLogicBeforeTick();
                SanitizeAllHeroesInvalidAims(true);

                for (int s = 0; s < 16; s++)
                {
                    _lastSkillIdxBySlot[s] = -1;
                    _resumeAttacker[s] = null;
                    _lastNormalIdxBySlot[s] = -1;
                    _acceptedCast[s] = _moved[s] = false;
                    _selected[s] = null;
                }

                if (fb.Commands != null && fb.Commands.Length > 0)
                {
                    for (int i = 0; i < fb.Commands.Length; i++)
                    {
                        SlotSyncCommand scPre = fb.Commands[i];
                        if (!scPre.HasValidStruct) continue;
                        int slotPre = (int)scPre.PlayerSlot;
                        if (slotPre >= 0 && slotPre < 16 && scPre.Cmd.cmd_id == 4)
                        {
                            if (IsAuthoritativeSlotNonNormalSkill(slotPre, scPre.Cmd.t1))
                            {
                                _lastSkillIdxBySlot[slotPre] = i;
                            }
                            else
                            {
                                BattlePlayer bpPre = CurrentBattle.PlayerManager.GetPlayerById(slotPre + 1);
                                BattleActor actPre = (bpPre != null) ? bpPre.GetControlledActor() : null;
                                if (actPre != null && scPre.Cmd.frame_cnt >= 0 &&
                                    !IsBeforeLifeBoundary(actPre.ActorId, scPre.Cmd.frame_cnt))
                                {
                                    _lastNormalIdxBySlot[slotPre] = i;
                                }
                            }
                        }
                    }

                    for (int i = 0; i < fb.Commands.Length; i++)
                    {
                        SlotSyncCommand sc = fb.Commands[i];
                        if (!sc.HasValidStruct) continue;

                        int slotIdx = (int)sc.PlayerSlot;
                        comm_sync_struct cs = sc.Cmd;
                        if (cs.cmd_id >= 1 && cs.cmd_id <= 7 && (slotIdx < 0 || slotIdx >= 16)) continue;

                        bool isNormalSkillCmd = (cs.cmd_id == 4 && !IsAuthoritativeSlotNonNormalSkill(slotIdx, cs.t1));
                        if (cs.cmd_id == 7 || isNormalSkillCmd)
                        {
                            int sourceFrame = cs.frame_cnt;
                            BattlePlayer bpLife = CurrentBattle.PlayerManager.GetPlayerById(slotIdx + 1);
                            BattleActor actLife = (bpLife != null) ? bpLife.GetControlledActor() : null;
                            bool stale = (actLife == null) || (sourceFrame < 0) || IsBeforeLifeBoundary(actLife.ActorId, sourceFrame);
                            if (!stale && cs.cmd_id == 7 && cs.t1 > 0)
                            {
                                stale = IsBeforeLifeBoundary(cs.t1, sourceFrame);
                            }
                            if (stale)
                            {
                                if (cs.cmd_id == 7)
                                {
                                    _lastNormalIdxBySlot[slotIdx] = -1;
                                    if (slotIdx == WemobaLanSession.MySlot)
                                    {
                                        if (cs.t1 == 0) _pendingUnlock = false;
                                        else LanHooks.RejectLocalPick(actLife, cs.t1);
                                    }
                                }
                                continue;
                            }
                        }

                        // All clients arbitrate exclusively from the ordered authoritative batch.
                        if (isNormalSkillCmd &&
                            (_lastSkillIdxBySlot[slotIdx] >= 0 || i != _lastNormalIdxBySlot[slotIdx])) continue;
                        // Drop only trailing MoveForward(2) after a non-normal skill in the same frame;
                        // NEVER drop MoveEnd(3) or MoveTo(1) (fixes walk-attack / joystick-release tower-slide bug).
                        if (cs.cmd_id == 2 && _lastSkillIdxBySlot[slotIdx] >= 0 && i > _lastSkillIdxBySlot[slotIdx])
                        {
                            continue;
                        }

                        cs.player_id = slotIdx + 1;
                        cs.frame_cnt = (int)fb.FrameNo;

                        if (cs.cmd_id >= 1 && cs.cmd_id <= 7)
                        {
                            if (cs.cmd_id == 7)
                            {
                                BattlePlayer bpPick = CurrentBattle.PlayerManager.GetPlayerById(slotIdx + 1);
                                BattleActor actPick = bpPick != null ? bpPick.GetControlledActor() : null;
                                bool unlock = cs.t1 == 0;
                                BattleActor requested = unlock ? null : CurrentBattle.ActorManager.GetActorById(cs.t1);
                                if (unlock && slotIdx == WemobaLanSession.MySlot) _pendingUnlock = false;
                                if (unlock ? !CanUnlock(actPick) : !CanPick(actPick, requested))
                                {
                                    _lastNormalIdxBySlot[slotIdx] = -1;
                                    if (slotIdx == WemobaLanSession.MySlot) LanHooks.RejectLocalPick(actPick, cs.t1);
                                    continue;
                                }
                                _selected[slotIdx] = requested;
                                _resumeAttacker[slotIdx] = !unlock && actPick.m_AISystem != null &&
                                    actPick.m_AISystem.GetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_NORMALSKILL) ? actPick : null;
                                if ((int)sc.PlayerSlot == WemobaLanSession.MySlot)
                                {
                                    if (_pendingExplicitPickActorId == cs.t1) _pendingExplicitPickActorId = 0;
                                    _lastSyncedAimActorId = cs.t1;
                                }
                            }
                            if (cs.cmd_id == 1) _moved[slotIdx] = true;
                            BattleInput bi = BattleInput.CreateBySyncData(ref cs);
                            if (bi != null)
                            {
                                if (cs.cmd_id == 2)
                                {
                                    BattleInputArgs_MoveForward mfIn = bi.args as BattleInputArgs_MoveForward;
                                    if (mfIn != null)
                                    {
                                        mfIn.screenDir = new LogicVector3(cs.t5, 0, cs.t6);
                                        mfIn.mode = (cs.t7 != 0) ? cs.t7 : 1;
                                    }
                                }
                                else if (cs.cmd_id == 4)
                                {
                                    BattleInputArgs_PlaySkill psIn = bi.args as BattleInputArgs_PlaySkill;
                                    if (psIn != null)
                                    {
                                        psIn.dir.z = cs.t7;
                                        psIn.bManual = ((cs.t2 & 1) != 0);
                                        int friendActorId = (int)((uint)cs.t2 >> 1);
                                        if (friendActorId > 0)
                                        {
                                            bi.mExtFriendActor = FindHeroActorById(friendActorId);
                                        }
                                    }
                                }
                                bi.playerID = cs.player_id;
                                bi.frame = cs.frame_cnt;
                                mLastInputCollection.Append(bi);
                            }
                        }
                        else if (cs.cmd_id >= 16 && cs.cmd_id <= ExtCmdId.SET_SLOT_VOTE_ACTIVE)
                        {
                            ExecuteExtendedFrameCommand((int)sc.PlayerSlot, cs, isCatchingUp);
                        }
                    }
                }

                WemobaLanDesyncBlackbox.SampleSubPhaseCrc(CurrentBattle, fb.FrameNo, 1);
                _syncCmd.mSyncCmd.BeforeLogicUpdate();
                LanHooks.PreSyncOnlineBattleTimerElapsedSec(CurrentBattle, (int)fb.FrameNo);
                CurrentBattle.OnFixedUpdate((int)_currFrameInterval, 1, mLastInputCollection);
                // Movement, grass and skills can invalidate a Pick within this same tick.
                SanitizeAllHeroesInvalidAims(false);
                // v9.6: Immediately disable async C++ NavMeshObstacle carving on any BattleObstruct (LvBu 2000 / Frostwolf 2001)
                // spawned during this tick BEFORE Unity's render Update() can carve, and refresh pure-D4 deterministic wall colliders.
                LanHooks.ScanAndSanitizeActiveBattleObstructs(CurrentBattle);

                // Target-Switch D6 symmetric post-pick auto-attack preservation
                if (CurrentBattle != null && CurrentBattle.PlayerManager != null)
                {
                    for (int s = 0; s < 16; s++)
                    {
                        if (_resumeAttacker[s] == null || _acceptedCast[s] || _moved[s]) continue;
                        BattlePlayer bpPost = CurrentBattle.PlayerManager.GetPlayerById(s + 1);
                        BattleActor actPost = (bpPost != null) ? bpPost.GetControlledActor() : null;
                        if (object.ReferenceEquals(actPost, _resumeAttacker[s]) && !actPost.IsInvalid && actPost.actorInfo != null &&
                            !actPost.actorInfo.IsDead() && actPost.m_AISystem != null &&
                            object.ReferenceEquals(actPost.curAim, _selected[s]) &&
                            LanHooks.CanBasicAttackNow(actPost, actPost.curAim) &&
                            (actPost.m_BuffCtrlEffect == null || !actPost.m_BuffCtrlEffect.IsNoNormalAttInDebuff()))
                        {
                            actPost.m_AISystem.SetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_NORMALSKILL, true);
                            actPost.m_AISystem.SetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_SEEKTARGET, true);
                        }
                    }
                }

                WemobaLanDesyncBlackbox.SampleSubPhaseCrc(CurrentBattle, fb.FrameNo, 2);
                _syncCmd.mSyncCmd.AfterLogicUpdate();
                WemobaLanDesyncBlackbox.SampleSubPhaseCrc(CurrentBattle, fb.FrameNo, 3);
                LanHooks.TickAuthoritativeBattleTimer(CurrentBattle, (int)fb.FrameNo);
                WemobaSuperCreepSystem.RetryWaves(CurrentBattle);
                WemobaSurrenderAndModeRules.TickAuthoritativeFrame(fb.FrameNo, isCatchingUp);
                WemobaLanDesyncBlackbox.SampleSubPhaseCrc(CurrentBattle, fb.FrameNo, 4);
                EnforceHumanHeroesNoAutoAI();
                WemobaLanDeterministicMoveAgent.CommitLogicPositionsAfterTick(isCatchingUp);
                WemobaLanDesyncBlackbox.SampleSubPhaseCrc(CurrentBattle, fb.FrameNo, 5);
                WemobaLanDesyncBlackbox.DiffHeroesAndRecordEvents(CurrentBattle, fb.FrameNo);
            }
            finally
            {
                WemobaLanDetRandom.EndAuthoritativeLogicScope();
                ExitAuthoritativeLogicFrame();
                ClearAndRecycleInputCollection(_dummyLogicInputCollection);
                mCurrentInputCollection = savedLocalInputs;
            }

            // Stage A-3: Report lightweight 64-bit FrameStateHash once per second (every 15 logic frames)
            if (fb.FrameNo > 0u && (fb.FrameNo % WemobaLanDesyncBlackbox.HashInterval == 0u) && !WemobaLanSession.MatchEndReported && WemobaLanSession.Socket.IsConnected)
            {
                ComputeAndSendFrameStateHash(fb.FrameNo);
            }
        }

        private const ulong FNV_OFFSET_BASIS_64 = 14695981039346656037UL;
        private const ulong FNV_PRIME_64 = 1099511628211UL;

        private static ulong FnvMixInt32(ulong h, int v)
        {
            uint u = (uint)v;
            h ^= (u & 0xFFu); h *= FNV_PRIME_64;
            h ^= ((u >> 8) & 0xFFu); h *= FNV_PRIME_64;
            h ^= ((u >> 16) & 0xFFu); h *= FNV_PRIME_64;
            h ^= ((u >> 24) & 0xFFu); h *= FNV_PRIME_64;
            return h;
        }

        private static ulong FnvMixUInt64(ulong h, ulong v)
        {
            h = FnvMixInt32(h, (int)(v & 0xFFFFFFFFUL));
            h = FnvMixInt32(h, (int)(v >> 32));
            return h;
        }

        private void HashTeamHeroesForSyncProbe(BattleTeam team, ref ulong posH, ref ulong hpH, ref ulong goldH)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null) continue;
                int at = a.ActorType;
                // v9: Include lane minions (1) & magic fields / summons (10,11,12,13) alongside heroes (0) and buildings (4,5,6)
                if (at != 0 && at != 1 && at != 4 && at != 5 && at != 6 && at != 10 && at != 11 && at != 12 && at != 13) continue;
                int aid = a.ActorId;
                ActorInfo ai = a.actorInfo;
                if (ai == null) continue;
                if (at != 0 && (a.IsInvalid || ai.IsDead())) continue;

                if (at == 0 || at == 1 || at == 10 || at == 11 || at == 12 || at == 13)
                {
                    posH = FnvMixInt32(posH, aid);
                    if (ai.Transform != null)
                    {
                        posH = FnvMixInt32(posH, ai.Transform.position.x);
                        posH = FnvMixInt32(posH, ai.Transform.position.z);
                        if (at == 0)
                        {
                            posH = FnvMixInt32(posH, ai.Transform.faceToD4.x);
                            posH = FnvMixInt32(posH, ai.Transform.faceToD4.z);
                        }
                    }
                }

                hpH = FnvMixInt32(hpH, aid);
                int curHp = (ai.attrib != null) ? ai.attrib.GetAttrValue((MobaResDBMeta.AttrType)1) : 0;
                int maxHp = (ai.attrib != null) ? ai.attrib.GetAttrValue((MobaResDBMeta.AttrType)0) : 0;
                int isDead = ai.IsDead() ? 1 : 0;
                hpH = FnvMixInt32(hpH, curHp);
                hpH = FnvMixInt32(hpH, maxHp);
                hpH = FnvMixInt32(hpH, isDead);

                if (at == 0)
                {
                    int curMp = (ai.attrib != null) ? ai.attrib.GetAttrValue(MobaResDBMeta.AttrType.EN_ATTR_MP) : 0;
                    int skillPts = (ai.RoleData != null) ? (int)ai.RoleData.SpellPoint : 0;
                    int equipCount = 0;
                    if (CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
                    {
                        int objId = (ai.behavior != null) ? ai.behavior.objID : aid;
                        List<MOBAProtocol.CSArmDataOne> armList = CoreEntry.gameContext.battleInfo.GetArmList(objId);
                        if (armList != null) equipCount = armList.Count;
                    }
                    ActorBehavior beh = (a.behavior != null) ? a.behavior : ai.behavior;
                    int buffCount = (beh != null && beh.lstBuff != null) ? beh.lstBuff.Count : 0;

                    hpH = FnvMixInt32(hpH, curMp);
                    hpH = FnvMixInt32(hpH, buffCount);

                    goldH = FnvMixInt32(goldH, aid);
                    goldH = FnvMixInt32(goldH, ai.Money);
                    int lvl = (ai.RoleData != null) ? (int)ai.RoleData.Level : 0;
                    goldH = FnvMixInt32(goldH, lvl);
                    goldH = FnvMixInt32(goldH, ai.AllMoney);
                    goldH = FnvMixInt32(goldH, ai.ConsumeMoney);
                    goldH = FnvMixInt32(goldH, skillPts);
                    goldH = FnvMixInt32(goldH, equipCount);
                }
            }
        }

        private void SanitizeAllHeroesInvalidAims(bool restoreLock)
        {
            if (CurrentBattle == null) return;
            SanitizeTeamHeroesInvalidAims(CurrentBattle.BlueTeam, restoreLock);
            SanitizeTeamHeroesInvalidAims(CurrentBattle.RedTeam, restoreLock);
        }

        private static void SanitizeTeamHeroesInvalidAims(BattleTeam team, bool restoreLock)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; i++)
            {
                BattleActor hero = team.Members[i];
                if (hero == null || hero.IsInvalid || hero.ActorType != 0) continue;
                SanitizeHeroAim(hero);
                if (!restoreLock) continue;
                BattleActor aim = hero.curAim;
                ActorAIVisual visual = hero.AIActorAIVisual;
                // Keep semi-auto vision on the authoritative human selection unless taunted.
                if (aim != null && visual != null && !WemobaLanSession.ShouldActorUseAutoAI(hero) &&
                    (hero.mTomatoMgr == null || hero.mTomatoMgr.CanAISwitchTarget()) &&
                    (visual.GetTarget() != aim || visual.m_LockTargetType != AILockTargetType.LOCK_OUTVISUAL))
                {
                    visual.LockTarget(aim, AILockTargetType.LOCK_OUTVISUAL, AITargetInputType.TARGET_INTPUT_NONE);
                    visual.m_LastCmdTarget = aim;
                    visual.m_bTrigLockCmdTarget = false;
                }
            }
        }

        // Called only from the symmetric logic tick online, or for the offline player.
        internal static void SanitizeHeroAim(BattleActor hero)
        {
            ActorAIVisual visual = hero.AIActorAIVisual;
            BattleActor aim = hero.curAim;
            if (!IsAliveForTargeting(hero))
            {
                if (hero.m_HideController != null && hero.m_HideController.flashHide)
                    hero.m_HideController.flashHide = false;
                if (aim != null || hero.LastSelAim != null || (visual != null &&
                    (visual.GetTarget() != null || visual.IsLockTarget() || visual.m_LastCmdTarget != null)))
                    LanHooks.ClearActorAim(hero, true, true);
                return;
            }
            if (aim != null && !IsRetainableAim(hero, aim))
            {
                LanHooks.ClearActorAim(hero, false, true);
                return;
            }
            if (aim != null && hero.LastSelAim != null && hero.LastSelAim != aim &&
                !IsRetainableAim(hero, hero.LastSelAim))
                hero.LastSelAim = aim;
            if (visual != null && visual.m_LastCmdTarget != null && visual.m_LastCmdTarget != aim &&
                !IsRetainableAim(hero, visual.m_LastCmdTarget))
            {
                visual.m_LastCmdTarget = null;
                visual.m_bTrigLockCmdTarget = false;
            }
            bool staleLock = visual != null && visual.IsLockTarget() &&
                (aim == null || visual.GetTarget() != aim) && !IsRetainableAim(hero, visual.GetTarget());
            if (aim == null && (hero.LastSelAim != null || staleLock))
                LanHooks.ClearActorAim(hero, false, false);
            else if (staleLock)
                // A new valid Pick can coexist with a previous, now invalid AI lock.
                visual.UnLockTarget();
        }

        public static string BuildHeroDesyncDiagJson(uint frameNo)
        {
            const int MAX_DIAG_JSON_LEN = 14800;
            StringBuilder sb = new StringBuilder(4096);
            sb.Append("{\"frame\":");
            sb.Append(frameNo);
            sb.Append(",\"actualFrame\":");
            sb.Append(ExecutedAuthoritativeFrames);
            sb.Append(",\"rngCnt\":");
            sb.Append(WemobaLanDetRandom.DetRandomCounter);
            sb.Append(",\"heroes\":[");
            try
            {
                Battle battle = (_activeInstance != null && _activeInstance.CurrentBattle != null)
                    ? _activeInstance.CurrentBattle
                    : BattleUitls.CurrentBattle;
                if (battle != null)
                {
                    bool first = true;
                    AppendTeamHeroDesyncDiagJson(battle.BlueTeam, sb, ref first, MAX_DIAG_JSON_LEN - 4800);
                    AppendTeamHeroDesyncDiagJson(battle.RedTeam, sb, ref first, MAX_DIAG_JSON_LEN - 4800);
                }
            }
            catch
            {
            }
            sb.Append("]");
            try
            {
                WemobaLanDesyncBlackbox.AppendTailJson(sb, MAX_DIAG_JSON_LEN);
            }
            catch
            {
            }
            sb.Append("}");
            return sb.ToString();
        }

        private static void AppendTeamHeroDesyncDiagJson(BattleTeam team, StringBuilder sb, ref bool first, int maxHeroSectionLen)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                if (sb.Length >= maxHeroSectionLen)
                {
                    return;
                }
                BattleActor a = members[i];
                if (a == null || a.IsInvalid || a.ActorType != 0) continue;
                int actorId = 0;
                int posX = 0;
                int posZ = 0;
                int curHp = 0;
                int stateId = -1;
                int aimId = 0;
                int isDead = 0;
                int money = 0;
                int consumeMoney = 0;
                int lvl = 0;
                bool evaluatedOk = false;
                try
                {
                    actorId = a.ActorId;
                    ActorInfo ai = a.actorInfo;
                    posX = (ai != null && ai.Transform != null) ? ai.Transform.position.x : 0;
                    posZ = (ai != null && ai.Transform != null) ? ai.Transform.position.z : 0;
                    curHp = (ai != null && ai.attrib != null) ? ai.attrib.GetAttrValue((MobaResDBMeta.AttrType)1) : 0;
                    ActorBehavior beh = (a.behavior != null) ? a.behavior : ((ai != null) ? ai.behavior : null);
                    if (beh != null && beh.logicMovement != null && beh.logicMovement.state != null)
                    {
                        stateId = (int)beh.logicMovement.state.stateId;
                    }
                    aimId = (a.curAim != null && !a.curAim.IsInvalid) ? a.curAim.ActorId : 0;
                    isDead = (ai != null && ai.IsDead()) ? 1 : 0;
                    money = (ai != null) ? ai.Money : 0;
                    consumeMoney = (ai != null) ? ai.ConsumeMoney : 0;
                    lvl = (ai != null && ai.RoleData != null) ? (int)ai.RoleData.Level : 0;
                    evaluatedOk = true;
                }
                catch
                {
                    evaluatedOk = false;
                }
                if (!evaluatedOk)
                {
                    continue;
                }
                if (!first)
                {
                    sb.Append(',');
                }
                first = false;
                sb.Append("{\"id\":");
                sb.Append(actorId);
                sb.Append(",\"x\":");
                sb.Append(posX);
                sb.Append(",\"z\":");
                sb.Append(posZ);
                sb.Append(",\"hp\":");
                sb.Append(curHp);
                sb.Append(",\"st\":");
                sb.Append(stateId);
                sb.Append(",\"aim\":");
                sb.Append(aimId);
                sb.Append(",\"d\":");
                sb.Append(isDead);
                sb.Append(",\"m\":");
                sb.Append(money);
                sb.Append(",\"cm\":");
                sb.Append(consumeMoney);
                sb.Append(",\"lv\":");
                sb.Append(lvl);
                try
                {
                    WemobaLanDesyncBlackbox.AppendHeroExtraJson(a, sb, maxHeroSectionLen);
                }
                catch
                {
                }
                sb.Append('}');
            }
        }

        private void HashWhiteTeamMonstersForSyncProbe(BattleTeam whiteTeam, ref ulong posH, ref ulong hpH)
        {
            if (whiteTeam == null || whiteTeam.Members == null) return;
            List<BattleActor> members = whiteTeam.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || a.IsInvalid) continue;
                int at = a.ActorType;
                if (at != 2 && at != 3) continue;
                ActorInfo ai = a.actorInfo;
                if (ai == null || ai.IsDead()) continue;
                if (ai.attrib != null && ai.attrib.bIsDead) continue;
                int curHp = (ai.attrib != null) ? ai.attrib.GetAttrValue((MobaResDBMeta.AttrType)1) : 0;
                if (curHp <= 0) continue;

                int aid = a.ActorId;
                posH = FnvMixInt32(posH, aid);
                if (ai.Transform != null)
                {
                    posH = FnvMixInt32(posH, ai.Transform.position.x);
                    posH = FnvMixInt32(posH, ai.Transform.position.z);
                }
                hpH = FnvMixInt32(hpH, aid);
                int maxHp = (ai.attrib != null) ? ai.attrib.GetAttrValue((MobaResDBMeta.AttrType)0) : 0;
                hpH = FnvMixInt32(hpH, curHp);
                hpH = FnvMixInt32(hpH, maxHp);
            }
        }

        private void ComputeAndSendFrameStateHash(uint frameNo)
        {
            try
            {
                if (CurrentBattle == null) return;
                ulong posH = FNV_OFFSET_BASIS_64;
                ulong hpH = FNV_OFFSET_BASIS_64;
                ulong goldH = FNV_OFFSET_BASIS_64;
                ulong rngH = FNV_OFFSET_BASIS_64;

                HashTeamHeroesForSyncProbe(CurrentBattle.BlueTeam, ref posH, ref hpH, ref goldH);
                HashTeamHeroesForSyncProbe(CurrentBattle.RedTeam, ref posH, ref hpH, ref goldH);
                HashWhiteTeamMonstersForSyncProbe(CurrentBattle.WhiteTeam, ref posH, ref hpH);
                rngH = FnvMixInt32(rngH, (int)WemobaLanDetRandom.DetRandomCounter);
                rngH = FnvMixUInt64(rngH, WemobaLanDetRandom.LogicRngDigest);

                ulong totalH = FNV_OFFSET_BASIS_64;
                totalH = FnvMixUInt64(totalH, posH);
                totalH = FnvMixUInt64(totalH, hpH);
                totalH = FnvMixUInt64(totalH, goldH);
                totalH = FnvMixUInt64(totalH, rngH);
                totalH = FnvMixInt32(totalH, (int)WemobaLanDesyncBlackbox.GetLatestCompositeSubCrc());

                WemobaLanSession.SendFrameStateHash(frameNo, totalH, posH, hpH, goldH, rngH);
            }
            catch
            {
            }
        }

        private void ExecuteExtendedFrameCommand(int slotIndex, comm_sync_struct cs, bool isCatchingUp)
        {
            if (cs.cmd_id == ExtCmdId.SURRENDER_VOTE)
            {
                WemobaLanDesyncBlackbox.RecordDirectEvent((uint)_currFrame, slotIndex + 1, 1, 8, cs.cmd_id, cs.t1, cs.t2);
                WemobaSurrenderAndModeRules.HandleSurrenderVoteExtCmd(slotIndex, cs.t1, (uint)_currFrame, isCatchingUp);
                return;
            }
            if (cs.cmd_id == ExtCmdId.SET_SLOT_VOTE_ACTIVE)
            {
                WemobaLanDesyncBlackbox.RecordDirectEvent((uint)_currFrame, slotIndex + 1, 1, 8, cs.cmd_id, cs.t1, cs.t2);
                bool excluded = (cs.t1 != 0);
                WemobaLanSession.SetOnlineSlotVoteExcluded(slotIndex, excluded);
                WemobaSurrenderAndModeRules.OnSlotVoteEligibilityChanged(slotIndex, !excluded, (uint)_currFrame, isCatchingUp);
                return;
            }
            if (CurrentBattle == null || CurrentBattle.PlayerManager == null) return;
            int playerId = slotIndex + 1;
            BattlePlayer bp = CurrentBattle.PlayerManager.GetPlayerById(playerId);
            if (bp == null) return;
            BattleActor actor = bp.GetControlledActor();
            if (actor == null || actor.actorInfo == null) return;

            bool isLocalSlot = (slotIndex == WemobaLanSession.MySlot);
            ActorInfo aInfo = actor.actorInfo;

            WemobaLanSession.IsExecutingFrameCmd = true;
            WemobaLanDesyncBlackbox.RecordDirectEvent((uint)_currFrame, actor.ActorId, 1, 8, cs.cmd_id, cs.t1, cs.t2);
            try
            {
                switch (cs.cmd_id)
                {
                    case ExtCmdId.BUY_ARM:
                    {
                        if (!WemobaSurrenderAndModeRules.CanHeroTradeInAram(actor))
                        {
                            break;
                        }
                        uint armId = (uint)cs.t1;
                        uint money = (uint)Math.Max(0, aInfo.Money);
                        BattleInfo bInfo = CoreEntry.gameContext != null ? CoreEntry.gameContext.battleInfo : null;
                        if (bInfo != null)
                        {
                            int objId = (aInfo.behavior != null) ? aInfo.behavior.objID : actor.ActorId;
                            uint realPrice = bInfo.GetItemRealPrice(objId, armId);
                            if (realPrice <= money)
                            {
                                int modMoney = 0;
                                if (WemobaShopAndGems.BuyArm(bInfo, armId, aInfo, money, ref modMoney))
                                {
                                    aInfo.ConsumeMoney += modMoney;
                                    if (isLocalSlot)
                                    {
                                        RefreshLocalShopAndQuickItems(armId, true, false);
                                    }
                                }
                            }
                        }
                        break;
                    }
                    case ExtCmdId.SELL_ARM:
                    {
                        if (!WemobaSurrenderAndModeRules.CanHeroTradeInAram(actor))
                        {
                            break;
                        }
                        uint armId = (uint)cs.t1;
                        uint money = (uint)Math.Max(0, aInfo.Money);
                        BattleInfo bInfo = CoreEntry.gameContext != null ? CoreEntry.gameContext.battleInfo : null;
                        if (bInfo != null)
                        {
                            int objId = (aInfo.behavior != null) ? aInfo.behavior.objID : actor.ActorId;
                            uint realPrice = bInfo.GetItemRealPrice(objId, armId);
                            int modMoney = 0;
                            if (bInfo.SellArm(armId, aInfo, money, ref modMoney))
                            {
                                int detRefund = (int)(((ulong)realPrice * 3uL) / 4uL);
                                aInfo.SellMoney += detRefund;
                                if (isLocalSlot)
                                {
                                    RefreshLocalShopAndQuickItems(armId, false, false);
                                }
                            }
                        }
                        break;
                    }
                    case ExtCmdId.BUY_ATTR_ARM:
                    {
                        if (!WemobaSurrenderAndModeRules.CanHeroTradeInAram(actor))
                        {
                            break;
                        }
                        uint attrArmId = (uint)cs.t1;
                        uint money = (uint)Math.Max(0, aInfo.Money);
                        BattleInfo bInfo = CoreEntry.gameContext != null ? CoreEntry.gameContext.battleInfo : null;
                        if (bInfo != null)
                        {
                            int modMoney = 0;
                            if (WemobaShopAndGems.BuyAttrArm(bInfo, attrArmId, aInfo, money, ref modMoney))
                            {
                                aInfo.ConsumeMoney += modMoney;
                                if (isLocalSlot)
                                {
                                    RefreshLocalShopAndQuickItems(attrArmId, true, true);
                                }
                            }
                        }
                        break;
                    }
                    case ExtCmdId.UPGRADE_SKILL:
                    {
                        int spellId = cs.t1;
                        uint pts = (uint)Math.Max(1, cs.t2);
                        BattleSkillPtSystem spt = CurrentBattle.GetBattleSkillPtSystem();
                        if (spt != null)
                        {
                            spt.UseSkillPoint(aInfo, pts, spellId, isLocalSlot);
                            if (isLocalSlot && FmodMgr.Instance != null)
                            {
                                WemobaLanDetRandom.BeginVisualOnlyScope();
                                try
                                {
                                    FmodMgr.Instance.PlayOneShot("AudioEvent/General/Learn");
                                }
                                finally
                                {
                                    WemobaLanDetRandom.EndVisualOnlyScope();
                                }
                            }
                        }
                        break;
                    }
                    case ExtCmdId.MINIMAP_SIGNAL:
                    {
                        WemobaLanDetRandom.BeginVisualOnlyScope();
                        try
                        {
                            if (!isLocalSlot && WemobaLanSession.CurrentMatchInit != null)
                            {
                                int ts = (WemobaLanSession.CurrentMatchInit.Mode == "1v1") ? 1 :
                                         ((WemobaLanSession.CurrentMatchInit.Mode == "3v3") ? 3 : 5);
                                MatchRosterSlot senderSlot = WemobaLanSession.FindRosterSlot(WemobaLanSession.CurrentMatchInit, slotIndex, ts);
                                if (senderSlot != null && senderSlot.Team == WemobaLanSession.MyTeam)
                                {
                                    MobaMiniMap miniMap = UnityEngine.Object.FindObjectOfType(typeof(MobaMiniMap)) as MobaMiniMap;
                                    if (miniMap != null)
                                    {
                                        float mapSign = (WemobaLanSession.MyTeam == 1) ? 1.0f : -1.0f;
                                        miniMap._AddSignalPoint(cs.t1, cs.t2, cs.t3, mapSign, true);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            WemobaLanDetRandom.EndVisualOnlyScope();
                        }
                        break;
                    }
                    case ExtCmdId.SET_AUTO_AI:
                    {
                        bool enable = (cs.t1 != 0);
                        if (WemobaLanSession.CurrentMatchInit != null)
                        {
                            int ts = (WemobaLanSession.CurrentMatchInit.Mode == "1v1") ? 1 :
                                     ((WemobaLanSession.CurrentMatchInit.Mode == "3v3") ? 3 : 5);
                            MatchRosterSlot rs = WemobaLanSession.FindRosterSlot(WemobaLanSession.CurrentMatchInit, slotIndex, ts);
                            if (rs != null)
                            {
                                rs.AutoAiEnabled = enable;
                            }
                        }
                        actor.SetPVPMobaHostAI(enable);
                        if (enable)
                        {
                            actor.EnableAI(true);
                        }
                        actor.EnableAutoAI(enable);
                        if (!enable && actor.m_AISystem != null)
                        {
                            actor.m_AISystem.SetAIAutoHostMode((Bev_AIAutoHostMode)0);
                        }
                        LanHooks.SyncSingleActorArmAI(CurrentBattle.GetBattleEquipSystem(), actor.ActorId, enable);
                        WemobaSurrenderAndModeRules.OnSlotVoteEligibilityChanged(slotIndex, !enable, (uint)_currFrame, isCatchingUp);
                        break;
                    }
                    case ExtCmdId.CAST_JIAXUE:
                    {
                        if (aInfo != null && !aInfo.IsDead() && aInfo.behavior != null)
                        {
                            Moba.Skill.MobaSkill healSkill = aInfo.behavior.FindMobaSkillById(99901);
                            if (healSkill != null && healSkill.iRestCoolDownFrames <= 0)
                            {
                                aInfo.behavior.SkillJiaXue();
                            }
                        }
                        break;
                    }
                    case ExtCmdId.ADJUST_SKILL_DIR:
                    {
                        LanHooks.ApplyOnlineAdjustSkillDirCommand(actor, cs.t1, cs.t2, cs.t3);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] ExecuteExtendedFrameCommand error: " + ex);
            }
            finally
            {
                WemobaLanSession.IsExecutingFrameCmd = false;
            }
        }

        private static bool IsDeduplicableExtCmd(int cmdId)
        {
            return cmdId == ExtCmdId.BUY_ARM ||
                   cmdId == ExtCmdId.SELL_ARM ||
                   cmdId == ExtCmdId.BUY_ATTR_ARM ||
                   cmdId == ExtCmdId.UPGRADE_SKILL ||
                   cmdId == ExtCmdId.SURRENDER_VOTE;
        }

        private static void DeduplicateDrainedExtCommands(List<comm_sync_struct> batch, int startIndex)
        {
            if (batch == null || (batch.Count - startIndex) <= 1)
            {
                return;
            }
            // Fold SET_AUTO_AI (21): keep only the last entry in this batch
            int lastAutoAiIdx = -1;
            for (int i = startIndex; i < batch.Count; i++)
            {
                if (batch[i].cmd_id == ExtCmdId.SET_AUTO_AI)
                {
                    lastAutoAiIdx = i;
                }
            }
            if (lastAutoAiIdx >= startIndex)
            {
                for (int i = lastAutoAiIdx - 1; i >= startIndex; i--)
                {
                    if (batch[i].cmd_id == ExtCmdId.SET_AUTO_AI)
                    {
                        batch.RemoveAt(i);
                    }
                }
            }
            for (int i = startIndex + 1; i < batch.Count; i++)
            {
                comm_sync_struct cur = batch[i];
                if (!IsDeduplicableExtCmd(cur.cmd_id))
                {
                    continue;
                }
                bool duplicate = false;
                for (int j = startIndex; j < i; j++)
                {
                    comm_sync_struct prev = batch[j];
                    if (prev.cmd_id == cur.cmd_id && prev.t1 == cur.t1)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (duplicate)
                {
                    batch.RemoveAt(i);
                    i--;
                }
            }
        }

        private static void RefreshLocalShopAndQuickItems(uint boughtArmId, bool isBuy, bool isAttrBuy)
        {
            WemobaLanDetRandom.BeginVisualOnlyScope();
            try
            {
                if (!isBuy) WemobaShopAndGems.OnLocalArmSold();
                if (FmodMgr.Instance != null)
                {
                    FmodMgr.Instance.PlayOneShot(isBuy ? "AudioEvent/General/Equipment" : "AudioEvent/General/Good");
                }
                if (isBuy && !isAttrBuy && boughtArmId > 0u)
                {
                    WemobaShopAndGems.OnLocalArmBought(boughtArmId);
                }
                if (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null && CoreEntry.uiMgr.DataRoot.gameHeroInfo != null)
                {
                    MobaGameHeroInfo ghi = CoreEntry.uiMgr.DataRoot.gameHeroInfo;
                    ghi.ForceUpdateQuickItems();
                    if (isBuy && !isAttrBuy && boughtArmId > 0u)
                    {
                        ghi.TriggerBuyArmEfx(boughtArmId);
                        if (ghi.QuickBuyArmPendingList != null)
                        {
                            for (int i = ghi.QuickBuyArmPendingList.Count - 1; i >= 0; i--)
                            {
                                if (ghi.QuickBuyArmPendingList[i].quickBuyArmID == boughtArmId)
                                {
                                    ghi.QuickBuyArmPendingList.RemoveAt(i);
                                }
                            }
                        }
                        LanHooks.BroadcastTyped1("BuyArmSucceed", boughtArmId);
                    }
                }
                GameShopingPanelCtrl shop = UnityEngine.Object.FindObjectOfType(typeof(GameShopingPanelCtrl)) as GameShopingPanelCtrl;
                if (shop != null)
                {
                    shop.UpdateArmListShow();
                    shop.UpdateShopListStatus();
                    BattleActor owner = BattleUitls.GetOwnerControlledActor();
                    if (owner != null && owner.actorInfo != null && shop.moneyText != null)
                    {
                        shop.moneyText.text = owner.actorInfo.Money.ToString();
                    }
                    if (!isAttrBuy)
                    {
                        bool shouldClear = true;
                        if (shop.selHandler != null && boughtArmId != 0u)
                        {
                            uint curShopSel = (shop.selHandler.selShopItem != null) ? shop.selHandler.selShopItem.itemId : 0u;
                            uint curArmSel = (shop.selHandler.selArmItem != null) ? shop.selHandler.selArmItem.itemId : 0u;
                            if (isBuy && curShopSel != 0u && curShopSel != boughtArmId)
                            {
                                shouldClear = false;
                            }
                            else if (!isBuy && curShopSel != 0u)
                            {
                                shouldClear = false;
                            }
                            else if (!isBuy && curArmSel != 0u && curArmSel != boughtArmId)
                            {
                                shouldClear = false;
                            }
                        }
                        if (shouldClear)
                        {
                            LanHooks.ClearShopSelectionAndDetail(shop);
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                WemobaLanDetRandom.EndVisualOnlyScope();
            }
        }
    }
}
