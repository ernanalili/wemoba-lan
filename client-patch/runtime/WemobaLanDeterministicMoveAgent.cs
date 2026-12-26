using System;
using System.Collections.Generic;
using UnityEngine;
using MAMI_Logic;
using Moba;
using Moba.Move;
using Moba.MeshMap;

namespace WemobaLan
{
    /// <summary>
    /// Stage A [P0-1]: 100% deterministic fixed-point MoveAgent for online LAN/WAN lockstep battles.
    /// Replaces Unity C++ NavMeshAgent (AMAgentByMesh) which ticks on variable render-FPS Time.deltaTime
    /// and freezes completely during multi-step catch-up (late join / reconnect replay).
    ///
    /// - Logic truth: pure 64-bit integer stepping along quantized LogicVector3 corners computed synchronously
    ///   via static UnityEngine.NavMesh.CalculatePath inside logic ticks (15 Hz exact 1/15s step budget with
    ///   integer remainder accumulator -> zero drift over any frame count and identical at 1x or 20x catch-up).
    /// - Visual smoothness: optional render-frame interpolation between _prevVisualPos and _currVisualPos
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

        // Shared NavMeshPath avoids per-call native allocations; used strictly synchronously on main thread.
        private static NavMeshPath sReusableNavPath;

        private bool _registered;
        private bool _enabled;
        private int _disableRefCount;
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
                    ag._registered = false;
                }
            }
            sActiveAgents.Clear();
            sAgentByActorId.Clear();
            sReusableNavPath = null;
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
                ag.CommitVisualAfterTick(isCatchingUp);
            }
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
            _hasLastTarget = false;
            _hasPathAnchorPos = false;
            _stepRemainder = 0;
        }

        private void ClearVar()
        {
            _disableRefCount = 0;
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
            _steppedDxD4 = 0L;
            _steppedDzD4 = 0L;
            _hasSavedVisualYBeforeTick = false;
            if (mActor == null || mActor.IsInvalid || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                _hasPreTickLogicPos = false;
                return;
            }
            LogicTransform lt = mActor.actorInfo.Transform;
            _preTickLogicPos = lt.position;
            _hasPreTickLogicPos = true;
            if (mActor.actorInfo.IsDead())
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
            bool isEnabled = IsEnable();
            if (!_hasVisualState || isCatchingUp || isDead || !isEnabled)
            {
                Transform tSnap = GetActorTransform();
                if (!isEnabled && !isDead && tSnap != null)
                {
                    float logicStartY = _hasPreTickLogicPos ? _preTickLogicPos.ToFloat().y : finalFloat.y;
                    bool logicChangedY = Mathf.Abs(finalFloat.y - logicStartY) > 0.0005f;
                    bool transChangedY = Mathf.Abs(tSnap.position.y - logicStartY) > 0.0005f;
                    float keepAirborneY = logicChangedY
                        ? finalFloat.y
                        : (transChangedY ? tSnap.position.y : (_hasSavedVisualYBeforeTick ? _savedVisualYBeforeTick : tSnap.position.y));
                    _visualPos = new Vector3(finalFloat.x, keepAirborneY, finalFloat.z);
                    tSnap.position = _visualPos;
                }
                else
                {
                    _visualPos = finalFloat;
                    if (isCatchingUp && tSnap != null)
                    {
                        tSnap.position = finalFloat;
                    }
                }
                _hasSavedVisualYBeforeTick = false;
                if (_hasLogicFaceDir)
                {
                    Vector3 f = _logicFaceDir.ToFloat();
                    if (f.sqrMagnitude > 0.0001f) _visualForward = f.normalized;
                }
                _hasVisualState = true;
                _visualGlideActive = false;
                if (isCatchingUp && tSnap != null)
                {
                    if (!mActor.isLockMoveDir && _visualForward.sqrMagnitude > 0.0001f)
                    {
                        tSnap.forward = _visualForward;
                    }
                }
                return;
            }
            _hasSavedVisualYBeforeTick = false;

            // Detect large 3D jump (blink/teleport/respawn/knockup > 2.5m) -> snap position & forward immediately
            Vector3 diff = finalFloat - _visualPos;
            if (diff.sqrMagnitude > 6.25f)
            {
                _visualPos = finalFloat;
                if (_hasLogicFaceDir)
                {
                    Vector3 fJump = _logicFaceDir.ToFloat();
                    if (fJump.sqrMagnitude > 0.0001f) _visualForward = fJump.normalized;
                }
                _visualGlideActive = false;
                Transform tJump = GetActorTransform();
                if (tJump != null)
                {
                    tJump.position = finalFloat;
                    if (!mActor.isLockMoveDir && _visualForward.sqrMagnitude > 0.0001f)
                    {
                        tJump.forward = _visualForward;
                    }
                }
                return;
            }

            // Compare actual logic displacement against MoveAgent's expected step delta so short-distance external pushes,
            // pulls, or flashes (even on the exact same tick as walking!) terminate stale walk glide immediately.
            long actualDx = (long)finalPos.x - (long)baseLogicPos.x;
            long actualDz = (long)finalPos.z - (long)baseLogicPos.z;
            long unexpDx = actualDx - _steppedDxD4;
            long unexpDz = actualDz - _steppedDzD4;
            _lastUnexpDxD4 = (unexpDx > int.MaxValue) ? int.MaxValue : ((unexpDx < int.MinValue) ? int.MinValue : (int)unexpDx);
            _lastUnexpDzD4 = (unexpDz > int.MaxValue) ? int.MaxValue : ((unexpDz < int.MinValue) ? int.MinValue : (int)unexpDz);
            // Only hard-snap visual position on real teleports/flashes/knockbacks (> 1.50m = 15000 D4);
            // small unit collisions & wall-sliding adjustments glide smoothly via the continuous visual controller.
            bool movedExternally = (unexpDx * unexpDx + unexpDz * unexpDz) > (15000L * 15000L);
            bool stoppedTurned = false;
            if (_isStopped && _hasLogicFaceDir && _visualForward.sqrMagnitude > 0.0001f)
            {
                Vector3 authFwd = _logicFaceDir.ToFloat();
                if (authFwd.sqrMagnitude > 0.0001f && Vector3.Dot(authFwd.normalized, _visualForward) < 0.96f)
                {
                    stoppedTurned = true;
                }
            }
            if (movedExternally || stoppedTurned)
            {
                _visualPos = finalFloat;
                if (_hasLogicFaceDir)
                {
                    Vector3 fAlign = _logicFaceDir.ToFloat();
                    if (fAlign.sqrMagnitude > 0.0001f) _visualForward = fAlign.normalized;
                }
                _visualGlideActive = false;
                Transform tAlign = GetActorTransform();
                if (tAlign != null)
                {
                    tAlign.position = finalFloat;
                    if (!mActor.isLockMoveDir && _visualForward.sqrMagnitude > 0.0001f)
                    {
                        tAlign.forward = _visualForward;
                    }
                }
                return;
            }

            // If we are actively gliding smoothly, immediately restore visual Transform back to _visualPos
            // at the end of OnFixedUpdate so Unity NEVER renders a single frame at the stepped 15Hz snap!
            if (_visualGlideActive)
            {
                Transform trans = GetActorTransform();
                if (trans != null)
                {
                    trans.position = _visualPos;
                    if (!mActor.isLockMoveDir && _visualForward.sqrMagnitude > 0.0001f)
                    {
                        trans.forward = _visualForward;
                    }
                }
            }
            else
            {
                _visualPos = finalFloat;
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

        public override void DecDisableRefCount()
        {
            if (_disableRefCount <= 0)
            {
                _disableRefCount = 0;
                return;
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
                        // Smoothly glide remaining centimeters over 1-2 render frames instead of 5Hz snap jitter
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
            if ((directDx * directDx + directDz * directDz) <= (long)effMinDistD4 * (long)effMinDistD4)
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

            // Anchor the dead zone to the last real plan, never to the previous nudge.
            // Never move a partial, clamped or rescued endpoint across its NavMesh boundary.
            if (reusable && battle != null && battle.AccuTimeOn && _exactPath && age >= 0 && age < 2 &&
                dstLogic.y == _plannedTarget.y &&
                System.Math.Abs((long)dstLogic.x - _plannedTarget.x) +
                System.Math.Abs((long)dstLogic.z - _plannedTarget.z) < 1500L)
            {
                _pathCorners[_pathCount - 1] = dstLogic;
                _lastRequestedTarget = dstLogic;
                _adjustedTail = true;
                return true;
            }

            if (sReusableNavPath == null)
            {
                sReusableNavPath = new NavMeshPath();
            }

            // Guarantee every Vector3 entering NavMesh.CalculatePath / SamplePosition / Raycast is strictly D4-quantized
            LogicVector3 srcNavLogic = srcLogic;
            LogicVector3 dstNavLogic = dstLogic;
            Vector3 rawSrc = srcNavLogic.ToFloat();
            Vector3 rawDst = dstNavLogic.ToFloat();
            Vector3 srcVec = rawSrc;
            Vector3 dstVec = rawDst;

            bool pathOk = NavMesh.CalculatePath(srcVec, dstVec, -1, sReusableNavPath);
            Vector3[] corners = pathOk ? sReusableNavPath.corners : null;
            NavMeshPathStatus resolvedStatus = pathOk ? sReusableNavPath.status : NavMeshPathStatus.PathInvalid;

            if (!pathOk || corners == null || corners.Length < 2 || sReusableNavPath.status != NavMeshPathStatus.PathComplete)
            {
                Battle curBattle = BattleUitls.CurrentBattle;
                MeshMapMgr meshMap = (curBattle != null) ? curBattle.mMeshMap : null;
                if (meshMap != null && meshMap.mMapBaseY != null)
                {
                    // Quantize MapBaseY via LogicVector3 D4 before NavMesh query (Audit #1 [P1-4] & Audit #2 [P2-2])
                    bool hadValidPartial = (pathOk && corners != null && corners.Length >= 2);
                    Vector3 adjSrc = rawSrc;
                    Vector3 adjDst = rawDst;
                    adjSrc.y = meshMap.mMapBaseY.GetBaseYAndAdjust(rawSrc);
                    adjDst.y = meshMap.mMapBaseY.GetBaseYAndAdjust(rawDst);
                    LogicVector3 candSrcLogic = LogicVector3.FromFloat(adjSrc);
                    LogicVector3 candDstLogic = LogicVector3.FromFloat(adjDst);
                    Vector3 candSrcVec = candSrcLogic.ToFloat();
                    Vector3 candDstVec = candDstLogic.ToFloat();
                    bool adjOk = NavMesh.CalculatePath(candSrcVec, candDstVec, -1, sReusableNavPath);
                    Vector3[] adjCorners = adjOk ? sReusableNavPath.corners : null;
                    if (adjOk && adjCorners != null && adjCorners.Length >= 2 &&
                        (!hadValidPartial || sReusableNavPath.status == NavMeshPathStatus.PathComplete || adjCorners.Length >= corners.Length))
                    {
                        srcNavLogic = candSrcLogic;
                        dstNavLogic = candDstLogic;
                        srcVec = candSrcVec;
                        dstVec = candDstVec;
                        pathOk = true;
                        corners = adjCorners;
                        resolvedStatus = sReusableNavPath.status;
                    }
                    else if (!hadValidPartial)
                    {
                        srcNavLogic = candSrcLogic;
                        dstNavLogic = candDstLogic;
                        srcVec = candSrcVec;
                        dstVec = candDstVec;
                        pathOk = adjOk;
                        corners = adjCorners;
                        resolvedStatus = adjOk ? sReusableNavPath.status : NavMeshPathStatus.PathInvalid;
                    }
                }
            }

            if (!pathOk || corners == null || corners.Length < 2)
            {
                NavMeshHit hitDst;
                if (NavMesh.SamplePosition(dstVec, out hitDst, 6.0f, -1))
                {
                    Vector3 snappedDst = LogicVector3.FromFloat(hitDst.position).ToFloat();
                    pathOk = NavMesh.CalculatePath(srcVec, snappedDst, -1, sReusableNavPath);
                    corners = pathOk ? sReusableNavPath.corners : null;
                    resolvedStatus = pathOk ? sReusableNavPath.status : NavMeshPathStatus.PathInvalid;
                }
            }

            bool usedSnappedSrc = false;
            if (!pathOk || corners == null || corners.Length < 2)
            {
                NavMeshHit hitSrc;
                if (NavMesh.SamplePosition(srcVec, out hitSrc, 6.0f, -1))
                {
                    Vector3 snappedSrc = LogicVector3.FromFloat(hitSrc.position).ToFloat();
                    NavMeshHit hitDst2;
                    Vector3 useDst = dstVec;
                    if (NavMesh.SamplePosition(dstVec, out hitDst2, 6.0f, -1))
                    {
                        useDst = LogicVector3.FromFloat(hitDst2.position).ToFloat();
                    }
                    pathOk = NavMesh.CalculatePath(snappedSrc, useDst, -1, sReusableNavPath);
                    corners = pathOk ? sReusableNavPath.corners : null;
                    resolvedStatus = pathOk ? sReusableNavPath.status : NavMeshPathStatus.PathInvalid;
                    usedSnappedSrc = (pathOk && corners != null && corners.Length >= 2);
                }
            }

            if (pathOk && corners != null && corners.Length >= 2)
            {
                // Audit #1 [P1-2]: Only append exact dstLogic for non-monsters when path is PathComplete and
                // unobstructed by NavMesh wall; for jungle monsters returning to off-mesh camp edges, allow <= 3.0m tail.
                LogicVector3 lastCorner = LogicVector3.FromFloat(corners[corners.Length - 1]);
                long tailDx = (long)dstLogic.x - (long)lastCorner.x;
                long tailDz = (long)dstLogic.z - (long)lastCorner.z;
                long tailDistSq = tailDx * tailDx + tailDz * tailDz;
                bool isMonster = (mActor.ActorType == 2 || mActor.ActorType == 3);
                bool appendExactDst = false;
                if (tailDistSq > 100L * 100L)
                {
                    if (isMonster)
                    {
                        appendExactDst = (tailDistSq <= 30000L * 30000L);
                    }
                    else if (tailDistSq <= 12000L * 12000L && resolvedStatus == NavMeshPathStatus.PathComplete)
                    {
                        NavMeshHit tailWall;
                        appendExactDst = !NavMesh.Raycast(lastCorner.ToFloat(), dstVec, out tailWall, -1);
                    }
                }

                LogicVector3 firstCornerLogic = LogicVector3.FromFloat(corners[0]);
                bool prependOffMeshBridge = usedSnappedSrc &&
                    (firstCornerLogic.x != srcLogic.x || firstCornerLogic.z != srcLogic.z);
                int offset = prependOffMeshBridge ? 1 : 0;
                int totalLen = corners.Length + offset + (appendExactDst ? 1 : 0);
                EnsureCornerCapacity(totalLen);
                _pathCorners[0] = srcLogic;
                if (prependOffMeshBridge)
                {
                    for (int i = 0; i < corners.Length; i++)
                    {
                        _pathCorners[i + 1] = LogicVector3.FromFloat(corners[i]);
                    }
                }
                else
                {
                    for (int i = 1; i < corners.Length; i++)
                    {
                        _pathCorners[i] = LogicVector3.FromFloat(corners[i]);
                    }
                }
                if (appendExactDst)
                {
                    _pathCorners[corners.Length + offset] = dstLogic;
                }
                _pathCount = totalLen;
                _pathIndex = 1;
            }
            else
            {
                // Strictly clamp non-monster units on any NavMesh wall hit; for monsters, tolerate 0.6m Y slope
                // with <= 0.15m XZ check in pure D4 integer units so sloped wall-hugging clamps deterministically.
                EnsureCornerCapacity(2);
                _pathCorners[0] = srcLogic;
                LogicVector3 fallbackEnd = dstLogic;
                NavMeshHit rayHit;
                if (NavMesh.Raycast(srcVec, dstVec, out rayHit, -1))
                {
                    LogicVector3 hitLogic = LogicVector3.FromFloat(rayHit.position);
                    long rdx = (long)hitLogic.x - (long)srcLogic.x;
                    long rdz = (long)hitLogic.z - (long)srcLogic.z;
                    bool isMonsterActor = (mActor.ActorType == 2 || mActor.ActorType == 3);
                    if (!isMonsterActor || (rdx * rdx + rdz * rdz) > 2000L * 2000L)
                    {
                        fallbackEnd = hitLogic;
                    }
                    else
                    {
                        NavMeshHit onMeshCheck;
                        if (NavMesh.SamplePosition(srcVec, out onMeshCheck, 0.6f, -1))
                        {
                            LogicVector3 checkLogic = LogicVector3.FromFloat(onMeshCheck.position);
                            long hdx = (long)checkLogic.x - (long)srcNavLogic.x;
                            long hdz = (long)checkLogic.z - (long)srcNavLogic.z;
                            if ((hdx * hdx + hdz * hdz) <= (1500L * 1500L))
                            {
                                fallbackEnd = hitLogic;
                            }
                        }
                    }
                }
                if (fallbackEnd.x == srcLogic.x && fallbackEnd.z == srcLogic.z)
                {
                    NavMeshHit rescueHit;
                    if (NavMesh.SamplePosition(srcVec, out rescueHit, 6.0f, -1))
                    {
                        LogicVector3 rescued = LogicVector3.FromFloat(rescueHit.position);
                        if (rescued.x != srcLogic.x || rescued.z != srcLogic.z)
                        {
                            fallbackEnd = rescued;
                        }
                    }
                }
                _pathCorners[1] = fallbackEnd;
                _pathCount = 2;
                _pathIndex = 1;
            }

            _minDistD4 = effMinDistD4;
            _lastRequestedTarget = dstLogic;
            _lastRequestedMinDistD4 = minDistD4;
            _lastDoVersion = doVer;
            _plannedFrame = frame;
            _plannedTarget = dstLogic;
            _adjustedTail = false;
            LogicVector3 tail = _pathCorners[_pathCount - 1];
            _exactPath = pathOk && resolvedStatus == NavMeshPathStatus.PathComplete &&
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
                if (reachedCorner)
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
                _visualGlideActive = true;
                return;
            }

            _lastPathAnchorPos = curPos;
            _hasPathAnchorPos = true;
            _visualGlideActive = true;

            if (_pathIndex >= _pathCount || (totalRemD4 - budgetD4) <= (long)_minDistD4)
            {
                _isStopped = true;
            }
        }

        public override void Update()
        {
            // Continuous 60/120fps visual smoothing (zero backwards jump, zero 15Hz stutter):
            // _visualPos smoothly chases _currLogicPos at actor's move speed, while SnapVisualBeforeTick()
            // guarantees logic ALWAYS sees exact LogicTransform.position inside OnFixedUpdate.
            if (!_visualGlideActive || !_hasVisualState || mActor == null || mActor.IsInvalid || mActor.actorInfo == null)
            {
                return;
            }
            if (mActor.actorInfo.IsDead())
            {
                _visualGlideActive = false;
                return;
            }
            Transform trans = GetActorTransform();
            if (trans == null)
            {
                return;
            }

            float dt = Time.deltaTime;
            if (dt <= 0f)
            {
                return;
            }
            if (dt > 0.1f) dt = 0.1f;

            Vector3 targetPos = _currLogicPos.ToFloat();
            Vector3 delta = targetPos - _visualPos;
            float distSq = delta.sqrMagnitude;
            if (distSq > 6.25f)
            {
                // Teleport / blink > 2.5m -> snap immediately and restore authoritative forward
                _visualPos = targetPos;
                _visualGlideActive = false;
                trans.position = targetPos;
                if (!mActor.isLockMoveDir && mActor.actorInfo.Transform != null)
                {
                    Vector3 fSnap = mActor.actorInfo.Transform.faceToD4.ToFloat();
                    if (fSnap.sqrMagnitude > 0.0001f)
                    {
                        _visualForward = fSnap.normalized;
                        trans.forward = _visualForward;
                    }
                }
                return;
            }

            if (distSq <= 0.000025f)
            {
                _visualPos = targetPos;
                trans.position = targetPos;
                if (_isStopped)
                {
                    _visualGlideActive = false;
                    if (!mActor.isLockMoveDir && mActor.actorInfo.Transform != null)
                    {
                        Vector3 fStop = mActor.actorInfo.Transform.faceToD4.ToFloat();
                        if (fStop.sqrMagnitude > 0.0001f)
                        {
                            _visualForward = fStop.normalized;
                            trans.forward = _visualForward;
                        }
                    }
                    return;
                }
            }
            else
            {
                float dist = Mathf.Sqrt(distSq);
                float baseSpeed = (_speedD4 > 0) ? ((float)_speedD4 / (float)D4_SCALE) : 4.641f;
                int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : LOGIC_FPS;
                float oneStepDist = baseSpeed / (float)fps;
                if (oneStepDist < 0.05f) oneStepDist = 0.05f;
                // Continuous C0 velocity ramp (eliminates the 1.25x -> 2.13x speed cliff & brake-lurch jitter)
                float chaseSpeed;
                if (_isStopped)
                {
                    chaseSpeed = Mathf.Max(baseSpeed * 1.05f, Mathf.Min(baseSpeed * 1.6f, dist * 12.0f));
                }
                else
                {
                    float ratio = dist / oneStepDist;
                    if (ratio <= 1.05f)
                    {
                        chaseSpeed = (ratio < 0.35f) ? (baseSpeed * 0.92f) : baseSpeed;
                    }
                    else if (ratio <= 2.5f)
                    {
                        float t = (ratio - 1.05f) / 1.45f;
                        chaseSpeed = baseSpeed * (1.0f + 0.55f * t);
                    }
                    else
                    {
                        chaseSpeed = Mathf.Min(baseSpeed * 2.2f, Mathf.Max(baseSpeed * 1.55f, dist * 12.0f));
                    }
                }
                float maxStep = chaseSpeed * dt;
                if (dist <= maxStep)
                {
                    _visualPos = targetPos;
                }
                else
                {
                    _visualPos = _visualPos + (delta * (maxStep / dist));
                }
                trans.position = _visualPos;
            }

            if (!mActor.isLockMoveDir && _hasLogicFaceDir)
            {
                Vector3 targetFwd = _logicFaceDir.ToFloat();
                if (targetFwd.sqrMagnitude > 0.0001f)
                {
                    targetFwd.Normalize();
                    if (_visualForward.sqrMagnitude < 0.0001f)
                    {
                        _visualForward = targetFwd;
                    }
                    else
                    {
                        _visualForward = Vector3.Slerp(_visualForward, targetFwd, Mathf.Clamp01(18.0f * dt));
                        if (_visualForward.sqrMagnitude > 0.0001f)
                        {
                            _visualForward.Normalize();
                        }
                    }
                    trans.forward = _visualForward;
                }
            }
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
