using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using MAMI_Logic;
using Moba;
using Moba.Move;
using Moba.MeshMap;
using Moba.PullMove;
using Moba.Skill;

namespace WemobaLan
{
    /// <summary>
    /// Stage A [P0-1]: 100% deterministic fixed-point MoveAgent for online LAN/WAN lockstep battles.
    /// Replaces Unity C++ NavMeshAgent (AMAgentByMesh) which ticks on variable render-FPS Time.deltaTime
    /// and freezes completely during multi-step catch-up (late join / reconnect replay).
    ///
    /// - Logic truth: pure 64-bit integer stepping along quantized LogicVector3 corners computed synchronously
    ///   via WemobaAuthNavEngine.FindPathD4 inside logic ticks (15 Hz exact 1/15s step budget with
    ///   integer remainder accumulator -> zero drift over any frame count and identical at 1x or 20x catch-up).
    /// - Visual smoothness: interpolate the last displayed pose to the committed pose over one tick,
    ///   strictly between logic ticks, and snapped back to exact LogicTransform.position before every
    ///   authoritative OnFixedUpdate so render interpolation can NEVER leak into simulation logic.
    /// </summary>
    public sealed class WemobaLanDeterministicMoveAgent : ActorMoveAgent
    {
        public delegate LogicVector3 LogicMovePosFilter(BattleActor actor, LogicVector3 prevPos, LogicVector3 nextPos);

        // Zero-coupling hook point for authoritative logic-frame movement clamping (e.g. Frame-120 fountain gate).
        // Intentionally preserved across ClearRegistry() so bootstrap/LanHooks registration remains active across matches.
        public static LogicMovePosFilter FilterLogicMovePos;

        private const int LOGIC_FPS = 15;
        private const int D4_SCALE = 10000;

        private static readonly List<WemobaLanDeterministicMoveAgent> sActiveAgents =
            new List<WemobaLanDeterministicMoveAgent>(128);
        private static readonly Dictionary<int, WemobaLanDeterministicMoveAgent> sAgentByActorId =
            new Dictionary<int, WemobaLanDeterministicMoveAgent>(128);
        private static readonly FieldInfo FiNearMoveFinished =
            typeof(NearMoveNode).GetField("bMoveFinished", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FiNearPullerBeginPos =
            typeof(NearMoveNode).GetField("mPullerBeginPos", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        // Largest validated corridor is bounded by 1145 polygons plus endpoints.
        private static readonly int[] pathX = new int[1152], pathZ = new int[1152];

        private bool _registered;
        private bool _enabled;
        private int _disableRefCount;
        private bool _forcedMoveThisTick;
        private bool _chargeThisTick;
        private int _landedChargeGuid = -1;
        private int _trackGuid = -1, _trackSpeed, _trackMax, _trackAccel, _trackStop;
        private bool _isStopped;

        private bool _hasPendingSpeed;
        private float _pendingSpeed;
        private float _lastSpeed;
        private int _speedD4;
        private int _stepRemainder;

        private bool _hasPendingTarget;
        private LogicVector3 _pendingTargetPos;
        private int _pendingMinDistD4;
        private int _pendingRetryTicks;

        private LogicVector3[] _pathCorners;
        private int _pathCount;
        private int _pathIndex;
        private int _minDistD4;

        private bool _hasLastTarget;
        private bool _stick;
        private int _slideSide;
        private LogicVector3 _contactDir;
        private LogicVector3 _lastRequestedTarget, _plannedTarget;
        private int _plannedFrame;
        private bool _exactPath, _adjustedTail;
        private int _lastRequestedMinDistD4;
        private int _lastDoVersion;
        private bool _hasPathAnchorPos;
        private LogicVector3 _lastPathAnchorPos;

        private LogicVector3 _logicFaceDir;
        private bool _hasLogicFaceDir;

        // Visual-only smooth interpolation state (never read by logic; snapped back before every OnFixedUpdate)
        private LogicVector3 _currLogicPos;
        private bool _hasPreTickLogicPos;
        private LogicVector3 _preTickLogicPos;
        private long _steppedDxD4;
        private long _steppedDzD4;
        private int _lastUnexpDxD4;
        private int _lastUnexpDzD4;
        private Vector3 _visualPos;
        private Vector3 _visualForward;
        private Vector3 _visualStart, _visualTarget;
        private Quaternion _turnStart, _turnTarget;
        private float _visualProgress;
        private bool _visualPending;
        private bool _turnActive;
        private bool _hasVisualState;
        private bool _visualGlideActive;
        private bool _hasSavedVisualYBeforeTick;
        private float _savedVisualYBeforeTick;

        public WemobaLanDeterministicMoveAgent(BattleActor actor)
            : base(actor)
        {
            _enabled = true;
            _isStopped = true;
            _pathCorners = new LogicVector3[16];
            _pathCount = 0;
            _pathIndex = 0;
            _speedD4 = 46410;
            _lastDoVersion = -1;
            _logicFaceDir = LogicVector3.forward;
        }

        public static void ClearRegistry()
        {
            for (int i = 0; i < sActiveAgents.Count; i++)
            {
                WemobaLanDeterministicMoveAgent ag = sActiveAgents[i];
                if (ag != null)
                {
                    ag.ClearPath();
                    ag._registered = false;
                }
            }
            sActiveAgents.Clear();
            sAgentByActorId.Clear();
        }

        internal static bool TryGetActorMoveDiag(
            BattleActor actor,
            out int flags,
            out int speedD4,
            out int rem,
            out int pathIdx,
            out int pathCnt,
            out int targetX,
            out int targetZ,
            out int unexpDx,
            out int unexpDz)
        {
            flags = 0;
            speedD4 = 0;
            rem = 0;
            pathIdx = 0;
            pathCnt = 0;
            targetX = 0;
            targetZ = 0;
            unexpDx = 0;
            unexpDz = 0;
            if (actor == null) return false;
            WemobaLanDeterministicMoveAgent ag;
            if (sAgentByActorId.TryGetValue(actor.ActorId, out ag) && ag != null && ag.mActor == actor)
            {
                int f = 0;
                if (ag._enabled) f |= 1;
                if (ag._isStopped) f |= 2;
                if (ag._hasPendingTarget) f |= 4;
                if (ag._hasLastTarget) f |= 8;
                f |= ((ag._disableRefCount & 0xF) << 4);
                flags = f;
                speedD4 = ag._speedD4;
                rem = ag._stepRemainder;
                pathIdx = ag._pathIndex;
                pathCnt = ag._pathCount;
                if (ag._hasLastTarget)
                {
                    targetX = ag._lastRequestedTarget.x;
                    targetZ = ag._lastRequestedTarget.z;
                }
                unexpDx = ag._lastUnexpDxD4;
                unexpDz = ag._lastUnexpDzD4;
                return true;
            }
            for (int i = 0; i < sActiveAgents.Count; i++)
            {
                ag = sActiveAgents[i];
                if (ag != null && ag.mActor == actor)
                {
                    sAgentByActorId[actor.ActorId] = ag;
                    int f = 0;
                    if (ag._enabled) f |= 1;
                    if (ag._isStopped) f |= 2;
                    if (ag._hasPendingTarget) f |= 4;
                    if (ag._hasLastTarget) f |= 8;
                    f |= ((ag._disableRefCount & 0xF) << 4);
                    flags = f;
                    speedD4 = ag._speedD4;
                    rem = ag._stepRemainder;
                    pathIdx = ag._pathIndex;
                    pathCnt = ag._pathCount;
                    if (ag._hasLastTarget)
                    {
                        targetX = ag._lastRequestedTarget.x;
                        targetZ = ag._lastRequestedTarget.z;
                    }
                    unexpDx = ag._lastUnexpDxD4;
                    unexpDz = ag._lastUnexpDzD4;
                    return true;
                }
            }
            return false;
        }

        internal static void RefreshCaughtUpPositions()
        {
            for (int i = 0; i < sActiveAgents.Count; ++i)
            {
                WemobaLanDeterministicMoveAgent ag = sActiveAgents[i];
                // Disabled agents can have a skill-owned airborne visual Y.
                if (ag.IsEnable() && !ag.mActor.actorInfo.IsDead())
                    ag.SyncVisualBaselineFromLogic();
            }
        }

        public static void SnapAllVisualsToLogicBeforeTick()
        {
            for (int i = sActiveAgents.Count - 1; i >= 0; i--)
            {
                WemobaLanDeterministicMoveAgent ag = sActiveAgents[i];
                if (ag == null || ag.mActor == null)
                {
                    sActiveAgents.RemoveAt(i);
                    continue;
                }
                ag.SnapVisualBeforeTick();
            }
        }

        public static void CommitLogicPositionsAfterTick(bool isCatchingUp)
        {
            for (int i = sActiveAgents.Count - 1; i >= 0; i--)
            {
                WemobaLanDeterministicMoveAgent ag = sActiveAgents[i];
                if (ag == null || ag.mActor == null)
                {
                    sActiveAgents.RemoveAt(i);
                    continue;
                }
                // After all skill writes and the new obstacle snapshot, before
                // visual interpolation. Also runs for stationary/disabled heroes.
                BattleActor actor = ag.mActor;
                if (actor.ActorType == 0 && actor.actorInfo != null && !actor.actorInfo.IsDead() &&
                    LanHooks.ShouldUseAuthoritativeNav())
                {
                    LogicTransform lt = actor.actorInfo.Transform;
                    LogicVector3 pos = lt.position;
                    PullBuffEffect activePull = null;
                    bool flying = (ag._forcedMoveThisTick || actor.mSkillState.bInSkillMove) &&
                                  ag.ResolveSkillMoves();
                    if (!flying && ag._forcedMoveThisTick)
                    {
                        activePull = FindActiveUnobstructedPull(actor);
                        if (activePull != null) flying = true;
                    }
                    bool blocked = !ag._chargeThisTick && ag._forcedMoveThisTick && ag._hasPreTickLogicPos &&
                        LanHooks.Nav.ClipBuildingD4(ag._preTickLogicPos.x, ag._preTickLogicPos.z, ref pos.x, ref pos.z);
                    if (blocked && activePull != null && activePull.mMoveNode != null)
                    {
                        // Bug #27: Building collision during unobstructed pull must end pull immediately
                        // instead of stalling the victim in 5.0s PassiveMove CC against a tower/crystal.
                        activePull.mMoveNode.OnObstacleBlock();
                    }
                    if (!ag._chargeThisTick && (blocked || !flying))
                        pos = LanHooks.ProjectHeroD4(pos);
                    if (pos.x != lt.position.x || pos.z != lt.position.z)
                    {
                        lt.position = pos;
                        // Keep the funnel cursor when rounding a walking corner.
                        // Replanning to that same vertex each tick can pin the hero.
                        if (ag._forcedMoveThisTick || ag._isStopped) ag._hasPathAnchorPos = false;
                    }
                }
                ag.CommitVisualAfterTick(isCatchingUp);
            }
        }

        private bool ResolveSkillMoves()
        {
            bool timed = false, flying = false;
            List<SkillFlow> flows = BattleDriver.Instance.skillFlowMgr.playingFlow;
            for (int i = 0; i < flows.Count; ++i)
            {
                SkillFlow flow = flows[i];
                if (flow.actor != mActor.actorInfo || flow.state != SkillFlowState.Running) continue;
                for (int j = 0; j < flow.runningNode.Count; ++j)
                {
                    SkillNode node = flow.runningNode[j];
                    if (node.bIsEnd || node.CurrState != NodeState.Running) continue;
                    HeroTimeMove dash = node as HeroTimeMove;
                    if (dash != null && dash.mActor.battleActor == mActor)
                    {
                        timed = true;
                        if (dash.logicTransform != mActor.actorInfo.Transform) continue;
                        if (dash.mState == HeroTimeMove.HState.WaitStartRsp &&
                            dash.mReqStart.state == RequestState.Finishing)
                        {
                            SkillMoveResponse rsp = (SkillMoveResponse)dash.mReqStart.response;
                            int range = !dash.isJudgeObstruct && dash.posToVar == "Target" && dash.owner.skill != null
                                ? dash.owner.skill.GetAttackDistance() : 0;
                            rsp.mPoint = LanHooks.SkillLandingD4(dash.posFrom,rsp.mPoint,range,!dash.isJudgeObstruct);
                        }
                        // HState.Fly only. WaitStartRsp and EndWait still protect
                        // the cast from input but must never suspend recovery.
                        if (dash.mState == HeroTimeMove.HState.Fly && dash.timePass < dash.mMovingTime) flying = true;
                    }
                    HeroTrackMove track = node as HeroTrackMove;
                    if (track != null && track.mActor == mActor)
                    {
                        flying = true;
                        if (IsCharge(track)) _chargeThisTick = true;
                    }
                }
            }
            if (!timed) mActor.mSkillState.bInSkillMove = false;
            return flying;
        }

        // Bug #27: Unobstructed PullBuffEffect (e.g. Shark #55 Hook Buff 155010, NearMoveNode mRefObstacle=false)
        // pulls heroes across terrain walls; exempt active pull frames from per-tick ProjectHeroD4 wall bounce.
        internal static bool IsNearMoveFinished(NearMoveNode near)
        {
            return near != null && FiNearMoveFinished != null && (bool)FiNearMoveFinished.GetValue(near);
        }

        internal static bool TryGetNearPullerBeginPos(NearMoveNode near, out Vector3 beginPos)
        {
            beginPos = Vector3.zero;
            if (near == null || FiNearPullerBeginPos == null) return false;
            beginPos = (Vector3)FiNearPullerBeginPos.GetValue(near);
            return true;
        }

        private static PullBuffEffect FindActiveUnobstructedPull(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.behavior == null) return null;
            List<Buff> buffs = actor.actorInfo.behavior.lstBuff;
            if (buffs == null || buffs.Count == 0) return null;
            for (int i = 0; i < buffs.Count; ++i)
            {
                Buff b = buffs[i];
                if (b == null || b.bFinished || b.bIsStoped || b.IsInterrupt || b.lstEffects == null) continue;
                List<BuffEffect> effs = b.lstEffects;
                for (int j = 0; j < effs.Count; ++j)
                {
                    PullBuffEffect pull = effs[j] as PullBuffEffect;
                    if (pull == null || pull.mMoveNode == null || pull.mMoveNode.mRefObstacle) continue;
                    NearMoveNode near = pull.mMoveNode as NearMoveNode;
                    if (near != null && IsNearMoveFinished(near)) continue;
                    return pull;
                }
            }
            return null;
        }

        internal static bool IsCharge(HeroTrackMove node)
        {
            if (node.owner.skill == null) return false;
            int id = node.owner.skillData.iSkillId;
            return id >= 1880101 && id <= 1880104;
        }

        internal static void CommitComboFlash(BattleActor actor, LogicVector3 landing)
        {
            // FlashLanding already swept the second segment. Never clip a single chord
            // from the start of this tick's dash across the corner to the flash endpoint.
            WemobaLanDeterministicMoveAgent agent = sAgentByActorId[actor.ActorId];
            agent._preTickLogicPos = landing;
            agent._hasPreTickLogicPos = true;
            agent._hasPathAnchorPos = false;
            agent._hasVisualState = agent._visualGlideActive = false;
        }

        internal static void LandCharge(HeroTrackMove node)
        {
            if (!IsCharge(node)) return;
            WemobaLanDeterministicMoveAgent ag = sAgentByActorId[node.mActor.ActorId];
            if (ag._landedChargeGuid == node.owner.iGuid) return;
            ag._chargeThisTick = true;
            ag._landedChargeGuid = node.owner.iGuid;
            node.mActor.SetActorPosition(LanHooks.ProjectHeroD4(node.mActor.actorInfo.Transform.position));
        }

        internal static void TickTrackMove(HeroTrackMove node, long delta)
        {
            WemobaLanDeterministicMoveAgent ag = sAgentByActorId[node.mActor.ActorId];
            if (ag._trackGuid != node.owner.iGuid)
            {
                // Quantize the four serialized skill parameters once per cast.
                ag._trackGuid = node.owner.iGuid;
                ag._trackSpeed = DecimalMath.FloatD3ToIntD4(node.mSpeedBegin);
                ag._trackMax = DecimalMath.FloatD3ToIntD4(node.mSpeedMax);
                ag._trackAccel = DecimalMath.FloatD3ToIntD4(node.mSpeedAcc);
                ag._trackStop = DecimalMath.FloatD3ToIntD4(node.mStopDistance);
            }
            ag._trackSpeed = Math.Min(ag._trackMax,ag._trackSpeed+(int)(ag._trackAccel*delta/10000));
            LogicVector3 src = node.mActor.actorInfo.Transform.position;
            LogicVector3 dir = node.mTargetTrans.position-src;
            int distance = (int)ISqrt64(dir.magnitudeSq);
            long remaining = Math.Max(0,distance-ag._trackStop);
            long step = Math.Min(remaining,ag._trackSpeed*delta/10000);
            LogicVector3 next = src;
            if (step > 0)
            {
                next.x += (int)(dir.x*step/distance);
                next.y += (int)(dir.y*step/distance);
                next.z += (int)(dir.z*step/distance);
            }
            if (IsCharge(node))
            {
                ag._chargeThisTick = true;
                ag._steppedDxD4 += next.x-src.x;
                ag._steppedDzD4 += next.z-src.z;
                node.mActor.SetActorPosition(next);
                if (step == remaining)
                {
                    LandCharge(node);
                    node.OnArriveTarget();
                }
                return;
            }
            bool blocked = LanHooks.Nav.ClipBuildingD4(src.x,src.z,ref next.x,ref next.z);
            if (blocked || step == remaining) next = LanHooks.ProjectHeroD4(next);
            node.mActor.SetActorPosition(next);
            // The target-lost branch ends the charge without a remote hit.
            if (blocked) node.OnTargetDead();
            else if (step == remaining) node.OnArriveTarget();
        }

        private void EnsureRegistered()
        {
            if (!_registered)
            {
                _registered = true;
                sActiveAgents.Add(this);
            }
            if (mActor != null)
            {
                sAgentByActorId[mActor.ActorId] = this;
            }
        }

        private void Unregister()
        {
            if (_registered)
            {
                _registered = false;
                sActiveAgents.Remove(this);
            }
            if (mActor != null)
            {
                WemobaLanDeterministicMoveAgent cur;
                if (sAgentByActorId.TryGetValue(mActor.ActorId, out cur) && cur == this)
                {
                    sAgentByActorId.Remove(mActor.ActorId);
                }
            }
        }

        private void DisableNativeNavMeshAgentIfPresent()
        {
            if (mActor == null || mActor.actorInfo == null) return;
            GameObject go = mActor.actorInfo.sceneObj;
            if (go == null) return;
            // Non-generic GetComponent(Type) strictly required by Gate 1c (0 MethodSpec in WemobaLanRuntime.dll)
            NavMeshAgent nativeAgent = go.GetComponent(typeof(NavMeshAgent)) as NavMeshAgent;
            if (nativeAgent != null && nativeAgent.enabled)
            {
                nativeAgent.enabled = false;
            }
        }

        private void ClearPath()
        {
            _pathCount = 0;
            _pathIndex = 0;
            _stick = false;
            _slideSide = 0;
            _contactDir = default(LogicVector3);
            _hasLastTarget = false;
            _hasPathAnchorPos = false;
            _stepRemainder = 0;
        }

        private void ClearVar()
        {
            _disableRefCount = 0;
            _forcedMoveThisTick = false;
            _trackGuid = _landedChargeGuid = -1;
            _hasPendingSpeed = false;
            _lastSpeed = -1f;
            _isStopped = true;
            _hasPendingTarget = false;
            _pendingRetryTicks = 0;
            _visualGlideActive = false;
            _hasSavedVisualYBeforeTick = false;
            ClearPath();
        }

        private void SyncVisualBaselineFromLogic()
        {
            if (mActor != null && mActor.actorInfo != null && mActor.actorInfo.Transform != null)
            {
                LogicVector3 p = mActor.actorInfo.Transform.position;
                _currLogicPos = p;
                _visualPos = p.ToFloat();
                _logicFaceDir = mActor.actorInfo.Transform.faceToD4;
                _hasLogicFaceDir = (_logicFaceDir.x != 0 || _logicFaceDir.z != 0);
                _visualForward = _hasLogicFaceDir ? _logicFaceDir.ToFloat().normalized : Vector3.forward;
                _hasVisualState = true;
                Transform trans = GetActorTransform();
                if (trans != null)
                {
                    trans.position = _visualPos;
                    if (!mActor.isLockMoveDir && _hasLogicFaceDir)
                    {
                        trans.forward = _visualForward;
                    }
                }
            }
            _visualGlideActive = false;
        }

        private Transform GetActorTransform()
        {
            if (mActor == null || mActor.actorInfo == null || mActor.actorInfo.behavior == null)
            {
                return null;
            }
            ActorMovement am = mActor.actorInfo.behavior.actorMovement;
            if (am == null)
            {
                return null;
            }
            return am.GetTrans();
        }

        private void SnapVisualBeforeTick()
        {
            _chargeThisTick = false;
            _forcedMoveThisTick = _disableRefCount > 0;
            _steppedDxD4 = 0L;
            _steppedDzD4 = 0L;
            _hasSavedVisualYBeforeTick = false;
            if (mActor == null || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                _hasPreTickLogicPos = false;
                return;
            }
            LogicTransform lt = mActor.actorInfo.Transform;
            _preTickLogicPos = lt.position;
            _hasPreTickLogicPos = true;
            // IsInvalid also inspects the Unity scene object. Only gate visuals on it.
            if (mActor.IsInvalid || mActor.actorInfo.IsDead())
            {
                return;
            }
            Transform trans = GetActorTransform();
            if (trans != null)
            {
                if (!IsEnable())
                {
                    _savedVisualYBeforeTick = trans.position.y;
                    _hasSavedVisualYBeforeTick = true;
                }
                Vector3 logicFloat = lt.position.ToFloat();
                trans.position = logicFloat;
                if (lt.faceToD4.x != 0 || lt.faceToD4.z != 0)
                {
                    _logicFaceDir = lt.faceToD4;
                    _hasLogicFaceDir = true;
                    Vector3 fwd = lt.faceToD4.ToFloat();
                    if (fwd.sqrMagnitude > 0.0001f)
                    {
                        trans.forward = fwd;
                    }
                }
            }
        }

        private void CommitVisualAfterTick(bool isCatchingUp)
        {
            _lastUnexpDxD4 = 0;
            _lastUnexpDzD4 = 0;
            if (mActor == null || mActor.IsInvalid || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                _visualGlideActive = false;
                _hasSavedVisualYBeforeTick = false;
                return;
            }
            LogicTransform lt = mActor.actorInfo.Transform;
            LogicVector3 baseLogicPos = _hasPreTickLogicPos ? _preTickLogicPos : _currLogicPos;
            LogicVector3 finalPos = lt.position;
            Vector3 finalFloat = finalPos.ToFloat();
            _currLogicPos = finalPos;

            // Sync authoritative facing (including external skill/attack turns) so we never overwrite with stale _logicFaceDir
            if (lt.faceToD4.x != 0 || lt.faceToD4.z != 0)
            {
                _logicFaceDir = lt.faceToD4;
                _hasLogicFaceDir = true;
            }

            bool isDead = mActor.actorInfo.IsDead();
            Transform trans = GetActorTransform();
            // A skill can suspend pathfinding while still moving the actor in XZ.
            // Keep the existing airborne Y owner (e.g. BeatBackState.Update).
            if (!IsEnable() && !isDead && trans != null)
            {
                float startY = baseLogicPos.ToFloat().y;
                float currentY = trans.position.y;
                if (Mathf.Abs(finalFloat.y - startY) <= 0.0005f)
                    finalFloat.y = _hasSavedVisualYBeforeTick && Mathf.Abs(currentY - startY) <= 0.0005f
                        ? _savedVisualYBeforeTick : currentY;
                _visualPos.y = finalFloat.y;
            }
            _hasSavedVisualYBeforeTick = false;

            // Separate external displacement from walking, even when both occur on the same tick.
            long actualDx = (long)finalPos.x - (long)baseLogicPos.x;
            long actualDz = (long)finalPos.z - (long)baseLogicPos.z;
            long unexpDx = actualDx - _steppedDxD4;
            long unexpDz = actualDz - _steppedDzD4;
            _lastUnexpDxD4 = (unexpDx > int.MaxValue) ? int.MaxValue : ((unexpDx < int.MinValue) ? int.MinValue : (int)unexpDx);
            _lastUnexpDzD4 = (unexpDz > int.MaxValue) ? int.MaxValue : ((unexpDz < int.MinValue) ? int.MinValue : (int)unexpDz);
            // Only hard-snap visual position on real teleports/flashes/knockbacks (> 1.50m = 15000 D4);
            // small unit collisions & wall-sliding adjustments glide smoothly via the continuous visual controller.
            bool movedExternally = (unexpDx * unexpDx + unexpDz * unexpDz) > (15000L * 15000L);
            bool snap = !_hasVisualState || isCatchingUp || isDead || !_enabled || movedExternally ||
                        (!_chargeThisTick && (finalFloat - _visualPos).sqrMagnitude > 6.25f);
            Vector3 forward = _hasLogicFaceDir ? _logicFaceDir.ToFloat().normalized : _visualForward;
            if (snap) _visualPos = finalFloat;
            if (snap || mActor.isLockMoveDir || _visualForward == Vector3.zero) _visualForward = forward;

            // Rebase early arrivals on the last displayed pose, never on the
            // temporary logic Transform installed by SnapVisualBeforeTick.
            _visualTarget = finalFloat;
            _visualPending = true;
            _turnActive = !mActor.isLockMoveDir && _hasLogicFaceDir && _visualForward != forward;
            if (_turnActive)
            {
                _turnStart = Quaternion.LookRotation(_visualForward);
                _turnTarget = Quaternion.LookRotation(forward);
            }
            _visualGlideActive = _visualPos != _visualTarget || _turnActive;
            _hasVisualState = true;
            if (trans != null && !isDead)
            {
                trans.position = _visualPos;
                if (!mActor.isLockMoveDir && _hasLogicFaceDir) trans.forward = _visualForward;
            }
        }

        public override void StaticInit()
        {
            EnsureRegistered();
            DisableNativeNavMeshAgentIfPresent();
            _enabled = true;
            _speedD4 = 46410;
            ClearVar();
            _hasPendingSpeed = false;
            SyncVisualBaselineFromLogic();
        }

        public override void ReuseInit()
        {
            EnsureRegistered();
            DisableNativeNavMeshAgentIfPresent();
            _enabled = true;
            _speedD4 = 46410;
            ClearVar();
            _hasPendingSpeed = false;
            SyncVisualBaselineFromLogic();
        }

        public override void Clean()
        {
            ClearVar();
            Unregister();
        }

        public override void OnReset()
        {
            ClearVar();
            _hasPendingSpeed = false;
            SyncVisualBaselineFromLogic();
        }

        public override void OnPreDead()
        {
            AddDisableRefCount();
            _visualGlideActive = false;
        }

        public override void OnDead()
        {
            _isStopped = true;
            ClearPath();
            _visualGlideActive = false;
        }

        public override void OnRespawn()
        {
            bool hadPendingSpeed = _hasPendingSpeed;
            float pendingSpeedVal = _pendingSpeed;
            int prevSpeedD4 = _speedD4;
            EnsureRegistered();
            DisableNativeNavMeshAgentIfPresent();
            _enabled = true;
            if (prevSpeedD4 <= 0)
            {
                _speedD4 = 46410;
            }
            ClearVar();
            _hasPendingSpeed = false;
            if (hadPendingSpeed && pendingSpeedVal >= 0f)
            {
                ApplySpeedFloat(pendingSpeedVal);
            }
            SyncVisualBaselineFromLogic();
            // The next forced move can start on the respawn tick. Its sweep
            // must start here, never at the previous life's death position.
            _preTickLogicPos = mActor.actorInfo.Transform.position;
            _hasPreTickLogicPos = true;
        }

        public override void SetEnable(bool bEnable)
        {
            _enabled = bEnable;
            if (!bEnable)
            {
                ClearVar();
                return;
            }
            _disableRefCount = 0;
            _isStopped = true;
            ClearPath();
            if (_hasPendingSpeed)
            {
                _hasPendingSpeed = false;
                ApplySpeedFloat(_pendingSpeed);
            }
        }

        public override void AddDisableRefCount()
        {
            _forcedMoveThisTick = true;
            if (_disableRefCount < 0)
            {
                _disableRefCount = 0;
            }
            if (_disableRefCount == 0)
            {
                _isStopped = true;
                _hasPendingTarget = false;
                _pendingRetryTicks = 0;
                _visualGlideActive = false;
                ClearPath();
            }
            _disableRefCount++;
        }

        internal static void OnHeroRespawnOrReborn(BattleHero hero)
        {
            if (hero == null || !LanHooks.ShouldUseAuthoritativeNav()) return;
            WemobaLanDeterministicMoveAgent ag;
            if (!sAgentByActorId.TryGetValue(hero.ActorId, out ag) || ag == null) return;
            ag._disableRefCount = 0;
            ag._forcedMoveThisTick = false;
            ag._isStopped = true;
            ag._hasPendingTarget = false;
            ag._pendingRetryTicks = 0;
            ag._visualGlideActive = false;
            ag.ClearPath();
            if (hero.actorInfo != null && hero.actorInfo.Transform != null)
            {
                ag._preTickLogicPos = hero.actorInfo.Transform.position;
                ag._hasPreTickLogicPos = true;
                ag.SyncVisualBaselineFromLogic();
            }
        }

        public override void DecDisableRefCount()
        {
            if (_disableRefCount <= 0)
            {
                _disableRefCount = 0;
                return;
            }
            // BackToBaseEffect brackets the position write with Add/Dec.
            // Capture it here, before SkillFlowMgr retires the flow this tick.
            if (mActor != null && mActor.ActorType == 0 && mActor.actorInfo != null &&
                mActor.actorInfo.Transform != null && LanHooks.ShouldUseAuthoritativeNav())
            {
                LogicVector3 spawn = mActor.actorInfo.m_SpawnPos;
                LogicVector3 pos = mActor.actorInfo.Transform.position;
                if (Math.Abs(pos.x - spawn.x) <= 50 && Math.Abs(pos.z - spawn.z) <= 50)
                {
                    BattleDriver drv = BattleDriver.Instance;
                    List<SkillFlow> flows = (drv != null && drv.skillFlowMgr != null) ? drv.skillFlowMgr.playingFlow : null;
                    if (flows != null)
                    {
                        for (int i = 0; i < flows.Count; ++i)
                        {
                            SkillFlow flow = flows[i];
                            if (flow == null || flow.actor != mActor.actorInfo || flow.state != SkillFlowState.Running) continue;
                            // NEVER touch flow.skillData directly: buff flows have bIsBuff=true and mobaSkill=null,
                            // which causes SkillFlow.get_skillData() to throw NullReferenceException and leak _disableRefCount!
                            SkillInfoCarrier info = flow.skillInfo;
                            if (info == null || info.bIsBuff || info.mobaSkill == null ||
                                info.mobaSkill.skillData == null || info.mobaSkill.skillData.iSkillId != 9990201) continue;
                            pos.x = spawn.x;
                            pos.z = spawn.z;
                            mActor.actorInfo.Transform.position = pos;
                            // Sweep only subsequent displacements from the fountain.
                            // Commit still projects the landing and snaps the visual.
                            _preTickLogicPos = pos;
                            _hasPreTickLogicPos = true;
                            _hasVisualState = _visualGlideActive = false;
                            _isStopped = true;
                            _hasPendingTarget = false;
                            _pendingRetryTicks = 0;
                            ClearPath();
                            break;
                        }
                    }
                }
            }
            _disableRefCount--;
            if (_disableRefCount == 0)
            {
                if (_hasPendingSpeed)
                {
                    _hasPendingSpeed = false;
                    ApplySpeedFloat(_pendingSpeed);
                }
                ClearPath();
            }
        }

        public override bool IsEnable()
        {
            return _enabled && _disableRefCount == 0 && mActor != null && !mActor.IsInvalid;
        }

        public override void SetSpeed(float fSpeed)
        {
            if (!IsEnable())
            {
                _hasPendingSpeed = true;
                _pendingSpeed = fSpeed;
                return;
            }
            _hasPendingSpeed = false;
            if (fSpeed == _lastSpeed)
            {
                return;
            }
            ApplySpeedFloat(fSpeed);
        }

        private void ApplySpeedFloat(float fSpeed)
        {
            _hasPendingSpeed = false;
            _lastSpeed = fSpeed;
            int d4 = (int)Math.Round((double)fSpeed * (double)D4_SCALE);
            if (d4 < 0) d4 = 0;
            _speedD4 = d4;
        }

        private static int ComputeEffectiveStopDistD4(int requestedMinDistD4)
        {
            // RunByPath checks strictly `CalcDistance < 0.5f` (5000 D4) to fire OnPathFinished().
            // Subtract a deterministic clearance so arriving at effMinDistD4 guarantees strict `<`.
            if (requestedMinDistD4 <= 0) return 0;
            if (requestedMinDistD4 > 1500) return requestedMinDistD4 - 800;
            return Math.Max(0, requestedMinDistD4 - 300);
        }

        public override void StopMove()
        {
            _isStopped = true;
            _hasPendingTarget = false;
            _pendingRetryTicks = 0;
            ClearPath();

            // CommitVisualAfterTick owns the stop pose once all skill writes
            // have landed. Never branch on interpolated distance during logic.
            if (WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame) return;

            if (!IsEnable())
            {
                _visualGlideActive = false;
                return;
            }

            if (mActor != null && mActor.actorInfo != null && mActor.actorInfo.Transform != null)
            {
                LogicTransform lt = mActor.actorInfo.Transform;
                _currLogicPos = lt.position;
                Vector3 logicFloat = lt.position.ToFloat();
                bool alive = !mActor.actorInfo.IsDead();
                if (alive && _hasVisualState)
                {
                    float dx = logicFloat.x - _visualPos.x;
                    float dz = logicFloat.z - _visualPos.z;
                    if ((dx * dx + dz * dz) <= 1.0f)
                    {
                        // Finish the displayed segment without snapping the remaining distance.
                        return;
                    }
                }
                _visualGlideActive = false;
                Transform trans = GetActorTransform();
                float keepY = _hasVisualState ? _visualPos.y : ((trans != null) ? trans.position.y : logicFloat.y);
                _visualPos = new Vector3(logicFloat.x, keepY, logicFloat.z);
                _hasVisualState = true;
                if (trans != null)
                {
                    trans.position = new Vector3(logicFloat.x, trans.position.y, logicFloat.z);
                }
            }
            else
            {
                _visualGlideActive = false;
            }
        }

        public override void SetTargetPos(Vector3 targetPos, float fMinDistance)
        {
            LogicVector3 dstLogic = LogicVector3.FromFloat(targetPos);
            int minDistD4 = (int)Math.Round((double)fMinDistance * (double)D4_SCALE);
            if (minDistD4 < 0) minDistD4 = 0;

            if (!TrySetTargetLogic(dstLogic, minDistD4))
            {
                _hasPendingTarget = true;
                _pendingTargetPos = dstLogic;
                _pendingMinDistD4 = minDistD4;
                _pendingRetryTicks = 0;
            }
            else
            {
                _hasPendingTarget = false;
                _pendingRetryTicks = 0;
            }
        }

        private int GetGlobalDoVersion()
        {
            Battle b = BattleUitls.CurrentBattle;
            if (b == null || b.mMeshMap == null) return 0;
            GlobalDOInterface gdo = b.mMeshMap.GetGlobalDOInterface();
            if (gdo == null) return 0;
            return gdo.GetCurrentGlobalDOVersion();
        }

        private bool TrySetTargetLogic(LogicVector3 dstLogic, int minDistD4)
        {
            if (!IsEnable() || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                return false;
            }

            LogicVector3 srcLogic = mActor.actorInfo.Transform.position;
            int doVer = GetGlobalDoVersion();
            int fpsReuse = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : LOGIC_FPS;
            long jumpLimitReuse = ((long)_speedD4 / (long)fpsReuse) * 2L + 500L;
            long anchorDx = _hasPathAnchorPos ? ((long)srcLogic.x - (long)_lastPathAnchorPos.x) : 0L;
            long anchorDz = _hasPathAnchorPos ? ((long)srcLogic.z - (long)_lastPathAnchorPos.z) : 0L;
            bool anchorValid = _hasPathAnchorPos && ((anchorDx * anchorDx + anchorDz * anchorDz) <= jumpLimitReuse * jumpLimitReuse);

            Battle battle = mActor.OwnerBattle;
            int frame = battle == null ? 0 : battle.FrameCount;
            int age = frame - _plannedFrame;
            bool reusable = !_isStopped &&
                _hasLastTarget &&
                anchorValid &&
                _pathCount >= 2 &&
                _pathIndex < _pathCount &&
                _lastDoVersion == doVer &&
                _lastRequestedMinDistD4 == minDistD4;
            if (reusable && !_adjustedTail && _lastRequestedTarget.x == dstLogic.x &&
                _lastRequestedTarget.z == dstLogic.z)
            {
                return true;
            }

            // Already within effective stopping distance of destination?
            int effMinDistD4 = ComputeEffectiveStopDistD4(minDistD4);
            long directDx = (long)dstLogic.x - (long)srcLogic.x;
            long directDz = (long)dstLogic.z - (long)srcLogic.z;
            long directSq = directDx*directDx + directDz*directDz;
            // Only the matching manual RunByPath or RunAttack waypoint represents
            // stick input. A seek, tap or bot must retain normal funnel routing.
            if (mActor.ActorType == 0 && (minDistD4 == 5000 || (minDistD4 == 0 && LanHooks.IsLogicRunAttack(mActor))) &&
                LanHooks.IsHumanControlledOperationActor(mActor))
            {
                CmdMoveForwardParam cmd = mActor.m_AISystem.m_BevTreeInputData.moveForwardParam;
                if (cmd.capture && cmd.opmode == 1 && (cmd.dir.x != 0 || cmd.dir.z != 0))
                {
                    LogicVector3 end = LanHooks.DoMeshAdjust(srcLogic,cmd.targetPos);
                    if (Math.Abs(end.x-dstLogic.x) <= 2 && Math.Abs(end.z-dstLogic.z) <= 2)
                    {
                        EnsureCornerCapacity(2);
                        _pathCorners[0] = srcLogic;
                        _pathCorners[1] = cmd.targetPos;
                        _pathCount = 2;
                        _pathIndex = 1;
                        _minDistD4 = 0;
                        _hasLastTarget = _isStopped = false;
                        _stick = true;
                        return true;
                    }
                }
            }
            if (_stick) ClearPath();
            if (directSq <= (long)effMinDistD4 * (long)effMinDistD4)
            {
                _minDistD4 = effMinDistD4;
                _lastRequestedTarget = dstLogic;
                _lastRequestedMinDistD4 = minDistD4;
                _lastDoVersion = doVer;
                _hasLastTarget = true;
                _pathCount = 0;
                _pathIndex = 0;
                _isStopped = true;
                if (!mActor.isLockMoveDir && (directDx != 0L || directDz != 0L))
                {
                    UpdateLogicFacing(directDx, directDz);
                }
                return true;
            }

            // Shared scratch is consumed synchronously before any actor callback.
            WemobaAuthNavEngine nav = LanHooks.Nav;
            LogicVector3 anchor = reusable && _pathIndex == _pathCount - 1
                ? srcLogic : (reusable ? _pathCorners[_pathCount - 2] : srcLogic);
            int hx, hz, nx, nz, dist;
            // Anchor the dead zone to the last real plan, never to the previous nudge.
            // Never move a partial, clamped or rescued endpoint across its NavMesh boundary.
            if (reusable && battle != null && battle.AccuTimeOn && _exactPath && age >= 0 && age < 2 &&
                dstLogic.y == _plannedTarget.y &&
                System.Math.Abs((long)dstLogic.x - _plannedTarget.x) +
                System.Math.Abs((long)dstLogic.z - _plannedTarget.z) < 1500L &&
                !nav.Raycast2DD4(anchor.x, anchor.z, dstLogic.x, dstLogic.z,
                                  out hx, out hz, out nx, out nz, out dist))
            {
                _pathCorners[_pathCount - 1] = new LogicVector3(dstLogic.x, nav.GroundY, dstLogic.z);
                _lastRequestedTarget = dstLogic;
                _adjustedTail = true;
                return true;
            }

            int sx, sz, poly, count;
            bool partial;
            if (!nav.NearestPointD4(srcLogic.x, srcLogic.z, 60000, out sx, out sz, out poly) ||
                !nav.FindPathD4(sx, sz, dstLogic.x, dstLogic.z, pathX, pathZ, pathX.Length,
                                out count, out partial) || count == 0)
            {
                _pathCount = _pathIndex = 0;
                _isStopped = true;
                return false;
            }
            EnsureCornerCapacity(count + 2);
            _pathCorners[0] = srcLogic;
            _pathCount = 1;
            for (int i = (sx == srcLogic.x && sz == srcLogic.z) ? 1 : 0; i < count; ++i)
                _pathCorners[_pathCount++] = new LogicVector3(pathX[i], nav.GroundY, pathZ[i]);

            // Preserve the short off-mesh bridge for monsters returning to camp.
            if (partial && (mActor.ActorType == 2 || mActor.ActorType == 3))
            {
                long dx = (long)dstLogic.x - pathX[count - 1];
                long dz = (long)dstLogic.z - pathZ[count - 1];
                if (dx * dx + dz * dz <= 30000L * 30000L)
                    _pathCorners[_pathCount++] = new LogicVector3(dstLogic.x, nav.GroundY, dstLogic.z);
            }
            _pathIndex = 1;
            if (_pathCount < 2)
            {
                _isStopped = true;
                return false;
            }

            _minDistD4 = effMinDistD4;
            _lastRequestedTarget = dstLogic;
            _lastRequestedMinDistD4 = minDistD4;
            _lastDoVersion = doVer;
            _plannedFrame = frame;
            _plannedTarget = dstLogic;
            _adjustedTail = false;
            LogicVector3 tail = _pathCorners[_pathCount - 1];
            _exactPath = !partial &&
                tail.x == dstLogic.x && tail.z == dstLogic.z;
            _lastPathAnchorPos = srcLogic;
            _hasPathAnchorPos = true;
            _hasLastTarget = true;
            _isStopped = false;

            if (!mActor.isLockMoveDir && _pathCount >= 2)
            {
                long fdx = (long)_pathCorners[1].x - (long)srcLogic.x;
                long fdz = (long)_pathCorners[1].z - (long)srcLogic.z;
                if (fdx != 0L || fdz != 0L)
                {
                    UpdateLogicFacing(fdx, fdz);
                }
            }

            return true;
        }

        private void EnsureCornerCapacity(int needed)
        {
            if (_pathCorners == null || _pathCorners.Length < needed)
            {
                int cap = (_pathCorners == null || _pathCorners.Length < 16) ? 16 : _pathCorners.Length;
                while (cap < needed) cap *= 2;
                _pathCorners = new LogicVector3[cap];
            }
        }

        private void UpdateLogicFacing(long dx, long dz)
        {
            long len = ISqrt64(dx * dx + dz * dz);
            if (len <= 0L) return;
            _logicFaceDir = new LogicVector3(
                (int)((dx * (long)D4_SCALE) / len),
                0,
                (int)((dz * (long)D4_SCALE) / len)
            );
            _hasLogicFaceDir = true;
            if (mActor != null && mActor.actorInfo != null && mActor.actorInfo.Transform != null)
            {
                mActor.actorInfo.Transform.faceToD4 = _logicFaceDir;
            }
        }

        public override void FrameTickUpdate(int iFrame)
        {
            if (_hasPendingTarget && IsEnable())
            {
                if (TrySetTargetLogic(_pendingTargetPos, _pendingMinDistD4))
                {
                    _hasPendingTarget = false;
                    _pendingRetryTicks = 0;
                }
                else
                {
                    _pendingRetryTicks++;
                    if (_pendingRetryTicks > 15)
                    {
                        _hasPendingTarget = false;
                        _pendingRetryTicks = 0;
                    }
                }
            }

            if (_isStopped || !IsEnable())
            {
                return;
            }
            if (mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                return;
            }

            // A running SeekTarget skips its precondition for up to 200 ms.
            // RunToPositon has no arrival check and its stopping radius is the
            // target's body, not our attack distance. Recheck before consuming a step.
            if (mActor.ActorType == 0 && !_stick && LanHooks.IsHumanControlledOperationActor(mActor))
            {
                AISystem ai = mActor.m_AISystem;
                // On the expiry tick the terminal has already cleared the active
                // node, but its RunToPositon is still live until the next transition.
                BevNode active = ai.m_BevRootNode.GetActiveNode() ?? ai.m_BevRootNode.mo_LastActiveNode;
                if (active is BevActionSeekTarget && mActor.mTomatoMgr.CanAISwitchTarget() &&
                    !mActor.mTomatoMgr.ImpactAiMove() &&
                    !ai.GetAICmdSystem().HasDelayFrameCmd(Bev_Command.BEVCMD_CASTSKILL))
                {
                    bool normal = ai.GetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_NORMALSKILL);
                    ActorAIVisual visual = mActor.AIActorAIVisual;
                    if (!ai.GetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_SEEKTARGET) ||
                        (normal && (mActor.IsCmdMoving() || visual.IsTargetInNormalAttackRange(visual.GetTarget()))))
                    {
                        StopMove();
                        return;
                    }
                }
            }

            LogicVector3 curPos = mActor.actorInfo.Transform.position;
            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : LOGIC_FPS;
            long jumpThreshD4 = ((long)_speedD4 / (long)fps) * 2L + 500L;
            bool jumpedExternally = false;
            if (_hasLastTarget)
            {
                if (!_hasPathAnchorPos)
                {
                    jumpedExternally = true;
                }
                else
                {
                    long jdx = (long)curPos.x - (long)_lastPathAnchorPos.x;
                    long jdz = (long)curPos.z - (long)_lastPathAnchorPos.z;
                    if ((jdx * jdx + jdz * jdz) > jumpThreshD4 * jumpThreshD4)
                    {
                        jumpedExternally = true;
                    }
                }
            }

            // Re-plan path mid-walk if dynamic obstacle version changed OR actor was externally displaced (flash/pull)
            bool tailExpired = _adjustedTail && mActor.OwnerBattle != null &&
                mActor.OwnerBattle.FrameCount - _plannedFrame >= 2;
            if (_hasLastTarget && (jumpedExternally || tailExpired || _lastDoVersion != GetGlobalDoVersion()))
            {
                _hasPathAnchorPos = false;
                TrySetTargetLogic(_lastRequestedTarget, _lastRequestedMinDistD4);
                curPos = mActor.actorInfo.Transform.position;
            }
            if (_pathCount < 2 || _pathIndex >= _pathCount)
            {
                _isStopped = true;
                return;
            }

            if (!_hasVisualState)
            {
                _visualPos = curPos.ToFloat();
                _hasVisualState = true;
            }

            // Compute total remaining polyline XZ length in D4 units (pure integer)
            long totalRemD4 = 0L;
            LogicVector3 segStart = curPos;
            for (int i = _pathIndex; i < _pathCount; i++)
            {
                LogicVector3 segEnd = _pathCorners[i];
                long sdx = (long)segEnd.x - (long)segStart.x;
                long sdz = (long)segEnd.z - (long)segStart.z;
                totalRemD4 += ISqrt64(sdx * sdx + sdz * sdz);
                segStart = segEnd;
            }

            if (totalRemD4 <= (long)_minDistD4)
            {
                if (_stick) ClearPath();
                _isStopped = true;
                return;
            }

            // Exact 1/15s step budget with remainder accumulation (0 drift)
            long numer = (long)_speedD4 + (long)_stepRemainder;
            long budgetD4 = numer / (long)fps;
            _stepRemainder = (int)(numer % (long)fps);

            long maxMoveD4 = totalRemD4 - (long)_minDistD4;
            long moveD4 = (budgetD4 < maxMoveD4) ? budgetD4 : maxMoveD4;

            if (moveD4 <= 0L)
            {
                return;
            }

            LogicVector3 preStepPos = curPos;
            long lastDx = 0L;
            long lastDz = 0L;
            LogicMovePosFilter posFilter = FilterLogicMovePos;
            bool clampedByFilter = false;

            while (moveD4 > 0L && _pathIndex < _pathCount)
            {
                LogicVector3 corner = _pathCorners[_pathIndex];
                long dx = (long)corner.x - (long)curPos.x;
                long dy = (long)corner.y - (long)curPos.y;
                long dz = (long)corner.z - (long)curPos.z;
                long segLen = ISqrt64(dx * dx + dz * dz);

                if (segLen <= 0L)
                {
                    curPos.y = corner.y;
                    _pathIndex++;
                    continue;
                }

                lastDx = dx;
                lastDz = dz;

                LogicVector3 segBasePos = curPos;
                LogicVector3 nextSegPos = curPos;
                bool reachedCorner = (moveD4 >= segLen);
                if (_stick)
                {
                    CmdMoveForwardParam cmd = mActor.m_AISystem.m_BevTreeInputData.moveForwardParam;
                    if (!cmd.capture || cmd.opmode != 1 || dx*cmd.dir.x+dz*cmd.dir.z <= 0)
                    {
                        StopMove();
                        return;
                    }
                    nextSegPos = LanHooks.AdjustStickD4(segBasePos,cmd.dir,moveD4,ref _slideSide,ref _contactDir);
                    lastDx = nextSegPos.x-segBasePos.x;
                    lastDz = nextSegPos.z-segBasePos.z;
                    if (lastDx == 0 && lastDz == 0) return;
                }
                else if (reachedCorner)
                {
                    nextSegPos = corner;
                }
                else
                {
                    nextSegPos.x += (int)((dx * moveD4) / segLen);
                    nextSegPos.y += (int)((dy * moveD4) / segLen);
                    nextSegPos.z += (int)((dz * moveD4) / segLen);
                }

                if (posFilter != null)
                {
                    LogicVector3 filteredSegPos = posFilter(mActor, segBasePos, nextSegPos);
                    if (filteredSegPos.x != nextSegPos.x || filteredSegPos.z != nextSegPos.z)
                    {
                        curPos = filteredSegPos;
                        clampedByFilter = true;
                        moveD4 = 0L;
                        break;
                    }
                }

                curPos = nextSegPos;
                if (reachedCorner)
                {
                    moveD4 -= segLen;
                    _pathIndex++;
                }
                else
                {
                    moveD4 = 0L;
                }
            }

            // Write deterministic logic truth
            mActor.actorInfo.Transform.position = curPos;
            _steppedDxD4 += (long)curPos.x - (long)preStepPos.x;
            _steppedDzD4 += (long)curPos.z - (long)preStepPos.z;

            if (!mActor.isLockMoveDir && (lastDx != 0L || lastDz != 0L))
            {
                UpdateLogicFacing(lastDx, lastDz);
            }

            // Keep Unity Transform immediately in sync during OnFixedUpdate so any downstream
            // logic/AI/skill reading Transform.position inside this tick sees exact LogicTransform.position
            ActorMovement am = (mActor.actorInfo.behavior != null) ? mActor.actorInfo.behavior.actorMovement : null;
            if (am != null)
            {
                Transform trans = am.GetTrans();
                if (trans != null)
                {
                    trans.position = curPos.ToFloat();
                    if (!mActor.isLockMoveDir && _hasLogicFaceDir)
                    {
                        Vector3 fwd = _logicFaceDir.ToFloat();
                        if (fwd.sqrMagnitude > 0.0001f)
                        {
                            trans.forward = fwd;
                        }
                    }
                }
                am.Moveing();
            }

            _currLogicPos = curPos;

            if (clampedByFilter)
            {
                if (curPos.x == preStepPos.x && curPos.z == preStepPos.z)
                {
                    _visualGlideActive = false;
                    _isStopped = true;
                    ClearPath();
                    return;
                }
                _lastPathAnchorPos = curPos;
                _hasPathAnchorPos = true;
                return;
            }

            _lastPathAnchorPos = curPos;
            _hasPathAnchorPos = true;

            if (_pathIndex >= _pathCount || (totalRemD4 - budgetD4) <= (long)_minDistD4)
            {
                if (_stick) ClearPath();
                _isStopped = true;
            }
        }

        public override void Update()
        {
            if (!_visualGlideActive || mActor == null || mActor.IsInvalid) return;
            if (mActor.actorInfo.IsDead())
            {
                _visualGlideActive = false;
                return;
            }
            Transform trans = GetActorTransform();
            if (trans == null) return;

            // RunDriver.Update runs once per render frame, after lockstep. A short
            // slide and a full walk step occupy the same interval (6/8 frames at
            // 90/120 Hz). Scaled delta also follows replay speed and pause.
            // Multiple ticks may publish targets before this render. Start just
            // one glide to the final pose, without charging a preceding long stall.
            float delta = Time.deltaTime;
            if (_visualPending)
            {
                _visualPending = false;
                _visualStart = _visualPos;
                _visualProgress = 0f;
                delta = Mathf.Min(delta, Time.timeScale * WemobaLanLockstepDriver.VisualFrameSec);
            }
            _visualProgress = Mathf.Clamp01(_visualProgress + delta * WemobaLanLockstepDriver.VisualStepHz);
            _visualPos = Vector3.Lerp(_visualStart, _visualTarget, _visualProgress);
            if (_disableRefCount > 0) _visualPos.y = trans.position.y;
            trans.position = _visualPos;
            if (_turnActive && !mActor.isLockMoveDir)
            {
                Quaternion rotation = Quaternion.Slerp(_turnStart, _turnTarget, _visualProgress);
                _visualForward = rotation * Vector3.forward;
                trans.rotation = rotation;
            }
            if (_visualProgress >= 1f) _visualGlideActive = false;
        }

        public override bool GetCurrentMovePath(ref Vector3[] corners, ref int count)
        {
            if (!IsEnable() || _isStopped || _pathCount < 2 || _pathIndex >= _pathCount)
            {
                return false;
            }
            if (corners == null || corners.Length < 2)
            {
                return false;
            }
            int remaining = (_pathCount - _pathIndex) + 1;
            if (remaining < 2)
            {
                return false;
            }
            int writeCount = (remaining > corners.Length) ? corners.Length : remaining;
            corners[0] = (mActor != null && mActor.actorInfo != null && mActor.actorInfo.Transform != null)
                ? mActor.actorInfo.Transform.position.ToFloat()
                : _pathCorners[0].ToFloat();
            for (int i = 1; i < writeCount; i++)
            {
                corners[i] = _pathCorners[_pathIndex + i - 1].ToFloat();
            }
            count = writeCount;
            return true;
        }

        private static long ISqrt64(long n)
        {
            if (n <= 0L) return 0L;
            // Exact integer floor(sqrt(n)) via binary search / bit-by-bit algorithm (100% platform-independent)
            long res = 0L;
            long bit = 1L << 62;
            while (bit > n)
            {
                bit >>= 2;
            }
            while (bit != 0L)
            {
                if (n >= res + bit)
                {
                    n -= res + bit;
                    res = (res >> 1) + bit;
                }
                else
                {
                    res >>= 1;
                }
                bit >>= 2;
            }
            return res;
        }
    }
}
