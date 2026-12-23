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

        private LogicVector3 _logicFaceDir;
        private bool _hasLogicFaceDir;

        // Visual-only smooth interpolation state (never read by logic; snapped back before every OnFixedUpdate)
        private LogicVector3 _currLogicPos;
        private Vector3 _visualPos;
        private Vector3 _visualForward;
        private bool _hasVisualState;
        private bool _visualGlideActive;
        private bool _visualOverrideApplied;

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
            _visualGlideActive = false;
            _visualOverrideApplied = false;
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
                }
            }
            _visualGlideActive = false;
            _visualOverrideApplied = false;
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
            if (!_visualOverrideApplied)
            {
                return;
            }
            _visualOverrideApplied = false;
            if (mActor == null || mActor.IsInvalid || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                return;
            }
            Transform trans = GetActorTransform();
            if (trans != null)
            {
                trans.position = mActor.actorInfo.Transform.position.ToFloat();
                if (!mActor.isLockMoveDir && _hasLogicFaceDir)
                {
                    Vector3 fwd = _logicFaceDir.ToFloat();
                    if (fwd.sqrMagnitude > 0.0001f)
                    {
                        trans.forward = fwd;
                    }
                }
            }
        }

        private void CommitVisualAfterTick(bool isCatchingUp)
        {
            if (mActor == null || mActor.IsInvalid || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                _visualGlideActive = false;
                _visualOverrideApplied = false;
                return;
            }
            LogicVector3 finalPos = mActor.actorInfo.Transform.position;
            Vector3 finalFloat = finalPos.ToFloat();
            _currLogicPos = finalPos;

            if (!_hasVisualState || isCatchingUp || mActor.actorInfo.IsDead())
            {
                _visualPos = finalFloat;
                if (_hasLogicFaceDir)
                {
                    Vector3 f = _logicFaceDir.ToFloat();
                    if (f.sqrMagnitude > 0.0001f) _visualForward = f.normalized;
                }
                _hasVisualState = true;
                _visualGlideActive = false;
                _visualOverrideApplied = false;
                Transform tSnap = GetActorTransform();
                if (tSnap != null)
                {
                    tSnap.position = finalFloat;
                }
                return;
            }

            // Detect large jump (blink/teleport/respawn > 2.5m) -> snap immediately instead of sliding across map
            Vector3 diff = finalFloat - _visualPos;
            float distSqXZ = diff.x * diff.x + diff.z * diff.z;
            if (distSqXZ > 6.25f)
            {
                _visualPos = finalFloat;
                _visualGlideActive = false;
                _visualOverrideApplied = false;
                Transform tJump = GetActorTransform();
                if (tJump != null)
                {
                    tJump.position = finalFloat;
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
                    _visualOverrideApplied = true;
                }
            }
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
            _visualGlideActive = false;
            _visualOverrideApplied = false;
        }

        public override void OnDead()
        {
            _isStopped = true;
            ClearPath();
            _visualGlideActive = false;
            _visualOverrideApplied = false;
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

        private bool TrySetTargetLogic(LogicVector3 dstLogic, int minDistD4)
        {
            if (!IsEnable() || mActor.actorInfo == null || mActor.actorInfo.Transform == null)
            {
                return false;
            }

            LogicVector3 srcLogic = mActor.actorInfo.Transform.position;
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

            Vector3 rawSrc = srcLogic.ToFloat();
            Vector3 rawDst = dstLogic.ToFloat();
            Vector3 srcVec = rawSrc;
            Vector3 dstVec = rawDst;

            bool pathOk = NavMesh.CalculatePath(srcVec, dstVec, -1, sReusableNavPath);
            Vector3[] corners = pathOk ? sReusableNavPath.corners : null;

            if (!pathOk || corners == null || corners.Length < 2)
            {
                Battle curBattle = BattleUitls.CurrentBattle;
                MeshMapMgr meshMap = (curBattle != null) ? curBattle.mMeshMap : null;
                if (meshMap != null && meshMap.mMapBaseY != null)
                {
                    srcVec.y = meshMap.mMapBaseY.GetBaseYAndAdjust(rawSrc);
                    dstVec.y = meshMap.mMapBaseY.GetBaseYAndAdjust(rawDst);
                    pathOk = NavMesh.CalculatePath(srcVec, dstVec, -1, sReusableNavPath);
                    corners = pathOk ? sReusableNavPath.corners : null;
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
                }
            }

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
                }
            }

            if (pathOk && corners != null && corners.Length >= 2)
            {
                // If CalculatePath ended slightly short of an off-mesh spawn/waypoint (e.g. jungle monster camp edge),
                // append exact dstLogic so RunByPath::CheckAndSetNextPoint (< 0.5m) completes cleanly instead of walking in place!
                LogicVector3 lastCorner = LogicVector3.FromFloat(corners[corners.Length - 1]);
                long tailDx = (long)dstLogic.x - (long)lastCorner.x;
                long tailDz = (long)dstLogic.z - (long)lastCorner.z;
                long tailDistSq = tailDx * tailDx + tailDz * tailDz;
                bool isMonster = (mActor.ActorType == 2 || mActor.ActorType == 3);
                bool appendExactDst = (tailDistSq > 100L * 100L) &&
                                      (isMonster ? (tailDistSq <= 30000L * 30000L) : (tailDistSq <= 12000L * 12000L));

                int totalLen = corners.Length + (appendExactDst ? 1 : 0);
                EnsureCornerCapacity(totalLen);
                for (int i = 0; i < corners.Length; i++)
                {
                    _pathCorners[i] = LogicVector3.FromFloat(corners[i]);
                }
                _pathCorners[0] = srcLogic;
                if (appendExactDst)
                {
                    _pathCorners[corners.Length] = dstLogic;
                }
                _pathCount = totalLen;
                _pathIndex = 1;
            }
            else
            {
                // Deterministic fallback: only clamp to Raycast hit if hit actually moves at least 0.2m forward;
                // never trap an edge-spawned monster/hero at [srcLogic, srcLogic]!
                EnsureCornerCapacity(2);
                _pathCorners[0] = srcLogic;
                LogicVector3 fallbackEnd = dstLogic;
                NavMeshHit rayHit;
                if (NavMesh.Raycast(srcVec, dstVec, out rayHit, -1))
                {
                    Vector3 rd = rayHit.position - srcVec;
                    if ((rd.x * rd.x + rd.z * rd.z) > 0.04f)
                    {
                        fallbackEnd = LogicVector3.FromFloat(rayHit.position);
                    }
                }
                _pathCorners[1] = fallbackEnd;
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

            _visualGlideActive = true;
            _currLogicPos = curPos;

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
                // Teleport / blink > 2.5m -> snap immediately
                _visualPos = targetPos;
                _visualGlideActive = false;
                trans.position = targetPos;
                _visualOverrideApplied = false;
                return;
            }

            if (distSq <= 0.000025f)
            {
                _visualPos = targetPos;
                trans.position = targetPos;
                if (_isStopped)
                {
                    _visualGlideActive = false;
                    _visualOverrideApplied = false;
                    return;
                }
            }
            else
            {
                float dist = Mathf.Sqrt(distSq);
                float baseSpeed = (_speedD4 > 0) ? ((float)_speedD4 / (float)D4_SCALE) : 4.641f;
                // Smoothly match move speed while gently closing lag gap (16Hz spring) without overshoot
                float chaseSpeed = Mathf.Max(baseSpeed * 1.15f, dist * 16.0f);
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
            _visualOverrideApplied = true;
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
