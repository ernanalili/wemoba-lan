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
        private const int LOGIC_FPS = 15;
        private const int D4_SCALE = 10000;
        private const long SNAP_JUMP_DIST_SQ_D4 = 25000L * 25000L; // 2.5m jump -> teleport/blink/respawn snap

        private static readonly List<WemobaLanDeterministicMoveAgent> sActiveAgents =
            new List<WemobaLanDeterministicMoveAgent>(128);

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
        private LogicVector3 _lastRequestedTarget;
        private int _lastRequestedMinDistD4;
        private int _lastDoVersion;
        private bool _inObstructAvoid;

        private LogicVector3 _logicFaceDir;
        private bool _hasLogicFaceDir;

        // Visual-only interpolation state (never read by logic)
        private LogicVector3 _prevVisualPos;
        private LogicVector3 _currVisualPos;
        private float _tickRenderTime;
        private bool _movedByAgentThisTick;
        private bool _visualLerpApplied;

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
            sReusableNavPath = null;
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
            float now = Time.time;
            for (int i = sActiveAgents.Count - 1; i >= 0; i--)
            {
                WemobaLanDeterministicMoveAgent ag = sActiveAgents[i];
                if (ag == null || ag.mActor == null)
                {
                    sActiveAgents.RemoveAt(i);
                    continue;
                }
                ag.CommitVisualAfterTick(now, isCatchingUp);
            }
        }

        private void EnsureRegistered()
        {
            if (!_registered)
            {
                _registered = true;
                sActiveAgents.Add(this);
            }
        }

        private void Unregister()
        {
            if (_registered)
            {
                _registered = false;
                sActiveAgents.Remove(this);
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
            _stepRemainder = 0;
        }

        private void ClearVar()
        {
            _disableRefCount = 0;
            _lastSpeed = 0f;
            _isStopped = true;
            _hasPendingTarget = false;
            _pendingRetryTicks = 0;
            _movedByAgentThisTick = false;
            _visualLerpApplied = false;
            ClearPath();
        }

        private void SyncVisualBaselineFromLogic()
        {
            if (mActor != null && mActor.actorInfo != null && mActor.actorInfo.Transform != null)
            {
                LogicVector3 p = mActor.actorInfo.Transform.position;
                _prevVisualPos = p;
                _currVisualPos = p;
                _logicFaceDir = mActor.actorInfo.Transform.faceToD4;
                _hasLogicFaceDir = (_logicFaceDir.x != 0 || _logicFaceDir.z != 0);
                Transform trans = GetActorTransform();
                if (trans != null)
                {
                    trans.position = p.ToFloat();
                }
            }
            _movedByAgentThisTick = false;
            _visualLerpApplied = false;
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
            _movedByAgentThisTick = false;
            if (!_visualLerpApplied)
            {
                return;
            }
            _visualLerpApplied = false;
            if (mActor == null || mActor.IsInvalid || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                return;
            }
            Transform trans = GetActorTransform();
            if (trans != null)
            {
                trans.position = mActor.actorInfo.Transform.position.ToFloat();
            }
        }

        private void CommitVisualAfterTick(float now, bool isCatchingUp)
        {
            if (mActor == null || mActor.IsInvalid || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                _movedByAgentThisTick = false;
                return;
            }
            LogicVector3 finalPos = mActor.actorInfo.Transform.position;
            if (!_movedByAgentThisTick || isCatchingUp)
            {
                _prevVisualPos = finalPos;
                _currVisualPos = finalPos;
                _tickRenderTime = now;
                if (isCatchingUp)
                {
                    Transform trans = GetActorTransform();
                    if (trans != null)
                    {
                        trans.position = finalPos.ToFloat();
                    }
                }
                return;
            }

            long dx = (long)finalPos.x - (long)_prevVisualPos.x;
            long dz = (long)finalPos.z - (long)_prevVisualPos.z;
            if ((dx * dx + dz * dz) > SNAP_JUMP_DIST_SQ_D4)
            {
                _prevVisualPos = finalPos;
                _currVisualPos = finalPos;
            }
            else
            {
                _currVisualPos = finalPos;
            }
            _tickRenderTime = now;
        }

        public override void StaticInit()
        {
            EnsureRegistered();
            DisableNativeNavMeshAgentIfPresent();
            _enabled = true;
            ClearVar();
            _hasPendingSpeed = false;
            SyncVisualBaselineFromLogic();
        }

        public override void ReuseInit()
        {
            EnsureRegistered();
            DisableNativeNavMeshAgentIfPresent();
            _enabled = true;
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
            SyncVisualBaselineFromLogic();
        }

        public override void OnPreDead()
        {
            AddDisableRefCount();
            _movedByAgentThisTick = false;
            _visualLerpApplied = false;
        }

        public override void OnDead()
        {
            _isStopped = true;
            ClearPath();
            _movedByAgentThisTick = false;
            _visualLerpApplied = false;
        }

        public override void OnRespawn()
        {
            EnsureRegistered();
            DisableNativeNavMeshAgentIfPresent();
            _enabled = true;
            ClearVar();
            _hasPendingSpeed = false;
            SyncVisualBaselineFromLogic();
        }

        public override void SetEnable(bool bEnable)
        {
            _enabled = bEnable;
            ClearVar();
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
            if (fSpeed == _lastSpeed)
            {
                return;
            }
            ApplySpeedFloat(fSpeed);
        }

        private void ApplySpeedFloat(float fSpeed)
        {
            _lastSpeed = fSpeed;
            int d4 = (int)Math.Round((double)fSpeed * (double)D4_SCALE);
            if (d4 < 0) d4 = 0;
            _speedD4 = d4;
        }

        public override void StopMove()
        {
            if (!IsEnable())
            {
                return;
            }
            _isStopped = true;
            _hasPendingTarget = false;
            _pendingRetryTicks = 0;
            ClearPath();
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

        private bool IsActorInMeshLogic(LogicVector3 logicPos)
        {
            Battle b = BattleUitls.CurrentBattle;
            if (b == null || b.mMeshMap == null) return true;
            Vector3 p0 = logicPos.ToFloat();
            Vector3 p1 = p0;
            if (b.mMeshMap.IsPostionCanReachEx(ref p1))
            {
                // Allow small Y delta from MapBaseY; XZ must match within quantization epsilon
                float dx = p1.x - p0.x;
                float dz = p1.z - p0.z;
                return (dx * dx + dz * dz) <= 0.0004f;
            }
            return false;
        }

        private bool TrySetTargetLogic(LogicVector3 dstLogic, int minDistD4)
        {
            if (!IsEnable() || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                return false;
            }

            LogicVector3 srcLogic = mActor.actorInfo.Transform.position;

            // Mirror AMAgentByMesh::_SetTarget off-mesh recovery safely (with re-entrancy guard)
            if (!_inObstructAvoid && !IsActorInMeshLogic(srcLogic))
            {
                _inObstructAvoid = true;
                try
                {
                    if (mActor.mRunBehavior != null)
                    {
                        ObstructInterface obs = mActor.mRunBehavior.GetObstructOp();
                        if (obs != null)
                        {
                            obs.DoObstructAvoid();
                        }
                    }
                    srcLogic = mActor.actorInfo.Transform.position;
                }
                finally
                {
                    _inObstructAvoid = false;
                }
            }

            int doVer = GetGlobalDoVersion();

            // Reuse existing valid path if target, stoppingDistance and dynamic obstacle version are unchanged
            if (!_isStopped &&
                _hasLastTarget &&
                _pathCount >= 2 &&
                _pathIndex < _pathCount &&
                _lastDoVersion == doVer &&
                _lastRequestedMinDistD4 == minDistD4 &&
                _lastRequestedTarget.x == dstLogic.x &&
                _lastRequestedTarget.z == dstLogic.z)
            {
                return true;
            }

            // Already within stopping distance of destination?
            long directDx = (long)dstLogic.x - (long)srcLogic.x;
            long directDz = (long)dstLogic.z - (long)srcLogic.z;
            if ((directDx * directDx + directDz * directDz) <= (long)minDistD4 * (long)minDistD4)
            {
                _minDistD4 = minDistD4;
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

            if (sReusableNavPath == null)
            {
                sReusableNavPath = new NavMeshPath();
            }

            Vector3 srcVec = srcLogic.ToFloat();
            Vector3 dstVec = dstLogic.ToFloat();
            Battle curBattle = BattleUitls.CurrentBattle;
            MeshMapMgr meshMap = (curBattle != null) ? curBattle.mMeshMap : null;
            if (meshMap != null && meshMap.mMapBaseY != null)
            {
                srcVec.y = meshMap.mMapBaseY.GetBaseYAndAdjust(srcVec);
                dstVec.y = meshMap.mMapBaseY.GetBaseYAndAdjust(dstVec);
            }

            bool pathOk = NavMesh.CalculatePath(srcVec, dstVec, -1, sReusableNavPath);
            Vector3[] corners = pathOk ? sReusableNavPath.corners : null;

            if (!pathOk || corners == null || corners.Length < 2)
            {
                NavMeshHit hitDst;
                if (NavMesh.SamplePosition(dstVec, out hitDst, 6.0f, -1))
                {
                    Vector3 snappedDst = LogicVector3.FromFloat(hitDst.position).ToFloat();
                    pathOk = NavMesh.CalculatePath(srcVec, snappedDst, -1, sReusableNavPath);
                    corners = pathOk ? sReusableNavPath.corners : null;
                }
            }

            if (!pathOk || corners == null || corners.Length < 2)
            {
                NavMeshHit hitSrc;
                if (NavMesh.SamplePosition(srcVec, out hitSrc, 4.0f, -1))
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
                }
            }

            if (pathOk && corners != null && corners.Length >= 2)
            {
                EnsureCornerCapacity(corners.Length);
                for (int i = 0; i < corners.Length; i++)
                {
                    _pathCorners[i] = LogicVector3.FromFloat(corners[i]);
                }
                // Keep exact quantized source at index 0
                _pathCorners[0] = srcLogic;
                _pathCount = corners.Length;
                _pathIndex = 1;
            }
            else
            {
                // Deterministic fallback: raycast against NavMesh boundary or straight line
                EnsureCornerCapacity(2);
                _pathCorners[0] = srcLogic;
                NavMeshHit rayHit;
                if (NavMesh.Raycast(srcVec, dstVec, out rayHit, -1))
                {
                    _pathCorners[1] = LogicVector3.FromFloat(rayHit.position);
                }
                else
                {
                    _pathCorners[1] = dstLogic;
                }
                _pathCount = 2;
                _pathIndex = 1;
            }

            _minDistD4 = minDistD4;
            _lastRequestedTarget = dstLogic;
            _lastRequestedMinDistD4 = minDistD4;
            _lastDoVersion = doVer;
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
            if (_hasPendingTarget)
            {
                if (IsEnable())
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
            if (_pathCount < 2 || _pathIndex >= _pathCount)
            {
                _isStopped = true;
                return;
            }

            LogicVector3 curPos = mActor.actorInfo.Transform.position;
            _prevVisualPos = curPos;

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
            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : LOGIC_FPS;
            long numer = (long)_speedD4 + (long)_stepRemainder;
            long budgetD4 = numer / (long)fps;
            _stepRemainder = (int)(numer % (long)fps);

            long maxMoveD4 = totalRemD4 - (long)_minDistD4;
            long moveD4 = (budgetD4 < maxMoveD4) ? budgetD4 : maxMoveD4;

            if (moveD4 <= 0L)
            {
                return;
            }

            long lastDx = 0L;
            long lastDz = 0L;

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

                if (moveD4 >= segLen)
                {
                    curPos = corner;
                    moveD4 -= segLen;
                    _pathIndex++;
                }
                else
                {
                    curPos.x += (int)((dx * moveD4) / segLen);
                    curPos.y += (int)((dy * moveD4) / segLen);
                    curPos.z += (int)((dz * moveD4) / segLen);
                    moveD4 = 0L;
                }
            }

            // Write deterministic logic truth
            mActor.actorInfo.Transform.position = curPos;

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

            _movedByAgentThisTick = true;
            _currVisualPos = curPos;

            if (_pathIndex >= _pathCount || (totalRemD4 - budgetD4) <= (long)_minDistD4)
            {
                _isStopped = true;
            }
        }

        public override void Update()
        {
            // Render-frame visual smoothing ONLY (strictly read-only wrt logic state).
            // SnapAllVisualsToLogicBeforeTick() restores exact LogicTransform.position before next OnFixedUpdate.
            if (!_movedByAgentThisTick || mActor == null || mActor.IsInvalid || mActor.actorInfo == null)
            {
                return;
            }
            if (mActor.actorInfo.IsDead())
            {
                return;
            }
            if (_prevVisualPos.x == _currVisualPos.x &&
                _prevVisualPos.y == _currVisualPos.y &&
                _prevVisualPos.z == _currVisualPos.z)
            {
                return;
            }
            Transform trans = GetActorTransform();
            if (trans == null)
            {
                return;
            }

            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : LOGIC_FPS;
            float alpha = (Time.time - _tickRenderTime) * (float)fps;
            if (alpha < 0f) alpha = 0f;
            if (alpha > 1f) alpha = 1f;

            Vector3 p0 = _prevVisualPos.ToFloat();
            Vector3 p1 = _currVisualPos.ToFloat();
            trans.position = Vector3.Lerp(p0, p1, alpha);
            _visualLerpApplied = true;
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
