using System;
using System.Reflection;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// v19 零 Patcher 纯热更：局内拖动技能「取消施法」全面修复模块 + 宽屏小地图进攻信号锚点自检。
    /// 修复清单：
    ///   1. 21:9/20:9 宽屏下 VirtualScreen.xRatio 与 NGUI 缩放脱节导致取消半径拉大 31%（按宽高比补偿 outCoe/swipeTolerance/dirValidRange）
    ///   2. 原版 BaseConfig(243)=4000 (0.4s 取消保护锁) 与 _dynamicIncreasedOutCoreDistance 单向膨胀导致快划必误放
    ///   3. WemobaSkillMargin 动态边距 / 分辨率变化后 aidLightRingLocalPos 冻结错位
    ///   4. AidSkillRecocgnize Awake+OnEnable 双重订阅 FingerRecognizer 静态事件去重
    ///   5. NormalSkillRecoginzeHandle (锁定/自释放技能) 拖出取消区时补齐红色禁止图标 (jinzhi) 视觉反馈
    ///   6. eDragDisc 模式：同步全部召唤师/通用技能模式 + 委托链头部前置拦截，提供顶部 12% / 四边 40px 安全取消区
    /// 严守 Unity 4.6.7p3 / Mono 2.0 规范：零 MonoBehaviour、零跨模块泛型 MethodSpec、零 Delegate.op_Equality、零逻辑层污染。
    /// </summary>
    public static class WemobaSkillCancelFix
    {
        private const float RefAspect16x9 = 16f / 9f;
        private const float BaseOutCoe = 1.5f;
        private const float MinOutCoe = 1.12f;
        private const float BaseSwipeTolerance = 20f;
        private const float BaseDirValidRange = 35f;

        private const float DragDiscTopCancelRatio = 0.12f;
        private const float DragDiscEdgeCancelPx = 40f;

        private static bool _reflectionChecked;
        private static FieldInfo _fiAidLightRingLocalPos;
        private static FieldInfo _fiDynamicIncreasedOutCore;
        private static FieldInfo _fiCanCancelStartTime;
        private static FieldInfo _fiAidPlaySkill;

        private static FieldInfo _fiFingerDownEvent;
        private static FieldInfo _fiFingerUpEvent;
        private static FieldInfo _fiFingerMoveEvent;
        private static FieldInfo _fiFingerStationEvent;

        private static bool _listenersAttached;
        private static int _lastScreenW;
        private static int _lastScreenH;
        private static int _lastMarginKey = -1;
        private static int _lastConjurePattern = -1;
        private static int _lastPatchedAidCount = -1;
        private static float _nextPeriodicCheckTime;
        private static bool _forceRefreshPending = true;

        private static AidSkillRecocgnize[] _cachedAids = new AidSkillRecocgnize[0];
        private static SkillRecognize[] _cachedDragRecs = new SkillRecognize[0];

        private static readonly FingerRecognizer.FingerMoveHandler _onMoveDelegate = OnGlobalFingerMove;
        private static readonly FingerRecognizer.FingerUpHandler _onUpDelegate = OnGlobalFingerUp;

        public static void ResetMatchState()
        {
            DetachFingerListeners();
            _cachedAids = new AidSkillRecocgnize[0];
            _cachedDragRecs = new SkillRecognize[0];
            _lastScreenW = 0;
            _lastScreenH = 0;
            _lastMarginKey = -1;
            _lastConjurePattern = -1;
            _lastPatchedAidCount = -1;
            _nextPeriodicCheckTime = 0f;
            _forceRefreshPending = true;
        }

        public static void RequestRefreshAfterHudAnchorUpdate()
        {
            _forceRefreshPending = true;
        }

        /// <summary>
        /// 在 LanHooks.OnBattleCameraPreLateUpdate 中每帧调用（极轻量节流：仅在边距/分辨率/模式变化或每 0.75s 检查新按钮时刷新）。
        /// </summary>
        public static void TickInBattle()
        {
            if (BattleUitls.CurrentBattle == null)
            {
                if (_listenersAttached)
                {
                    ResetMatchState();
                }
                return;
            }

            EnsureReflection();
            EnsureFingerListenersFront();

            int sw = Screen.width;
            int sh = Screen.height;
            if (sw <= 0 || sh <= 0)
            {
                return;
            }

            int marginKey = WemobaSkillMargin.GetRightInsetPermille() * 2 + (WemobaSkillMargin.IsSyncLeftEnabled() ? 1 : 0);
            int conjurePattern = ReadConjurePatternSafe();
            float now = Time.realtimeSinceStartup;

            bool envChanged = _forceRefreshPending ||
                              sw != _lastScreenW ||
                              sh != _lastScreenH ||
                              marginKey != _lastMarginKey ||
                              conjurePattern != _lastConjurePattern;

            if (!envChanged && now < _nextPeriodicCheckTime)
            {
                return;
            }

            _nextPeriodicCheckTime = now + 0.75f;

            // Keep Wuzhishan attack-signal button anchored cleanly to right edge under Shop (never overlapping QuickBuy #2)
            WemobaSkillMargin.FixMiniMapSignalAnchorForWideAndMargin();

            if (RefreshSkillRecognizers(sw, sh, conjurePattern, envChanged))
            {
                _lastScreenW = sw;
                _lastScreenH = sh;
                _lastMarginKey = marginKey;
                _lastConjurePattern = conjurePattern;
                _forceRefreshPending = false;
            }
        }

        private static bool RefreshSkillRecognizers(int sw, int sh, int conjurePattern, bool recalcLightRingPos)
        {
            UnityEngine.Object[] rawAids = null;
            UnityEngine.Object[] rawDrags = null;
            try
            {
                rawAids = UnityEngine.Object.FindObjectsOfType(typeof(AidSkillRecocgnize));
                rawDrags = UnityEngine.Object.FindObjectsOfType(typeof(SkillRecognize));
            }
            catch
            {
                return false;
            }

            int aidCount = (rawAids != null) ? rawAids.Length : 0;
            int dragCount = (rawDrags != null) ? rawDrags.Length : 0;
            if (aidCount == 0 && dragCount == 0)
            {
                return false;
            }

            bool countChanged = (aidCount != _lastPatchedAidCount);
            _lastPatchedAidCount = aidCount;

            if (_cachedAids.Length != aidCount)
            {
                _cachedAids = new AidSkillRecocgnize[aidCount];
            }
            for (int i = 0; i < aidCount; i++)
            {
                _cachedAids[i] = rawAids[i] as AidSkillRecocgnize;
            }

            if (_cachedDragRecs.Length != dragCount)
            {
                _cachedDragRecs = new SkillRecognize[dragCount];
            }
            for (int i = 0; i < dragCount; i++)
            {
                _cachedDragRecs[i] = rawDrags[i] as SkillRecognize;
            }

            // Bug 1: When aspect > 16:9, VirtualScreen.xRatio grows linearly with width/1024 while NGUI stays fixed at manualHeight=640.
            // Compensate outCoe / swipeTolerance / dirValidRange by (16/9)/aspect so physical cancel radius matches 16:9 (~281px).
            float aspect = (float)sw / (float)sh;
            float ratioScale = (aspect > RefAspect16x9) ? (RefAspect16x9 / aspect) : 1f;
            float targetOutCoe = BaseOutCoe * ratioScale;
            if (targetOutCoe < MinOutCoe) targetOutCoe = MinOutCoe;
            if (targetOutCoe > BaseOutCoe) targetOutCoe = BaseOutCoe;

            float targetSwipeTol = Mathf.Max(10f, BaseSwipeTolerance * ratioScale);
            int targetDirValid = Mathf.Max(18, Mathf.RoundToInt(BaseDirValidRange * ratioScale));

            bool isDragDiscMode = (conjurePattern == (int)SystemSetingsConstant.ConjurePatternsType.eDragDisc);

            for (int i = 0; i < aidCount; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid == null) continue;

                // Bug 2: Disable 0.4s anti-cancel lock and one-way _dynamicIncreasedOutCoreDistance inflation trap
                if (aid.CancelTime != 0)
                {
                    aid.CancelTime = 0;
                }
                if (_fiDynamicIncreasedOutCore != null)
                {
                    try { _fiDynamicIncreasedOutCore.SetValue(aid, 0f); } catch { }
                }
                if (_fiCanCancelStartTime != null && !aid.visible)
                {
                    try { _fiCanCancelStartTime.SetValue(aid, 0f); } catch { }
                }

                // Bug 1: Align wide-screen physical cancel distance & drag threshold with 16:9
                aid.outCoe = targetOutCoe;
                aid.swipeTolerance = targetSwipeTol;
                aid.dirValidRange = targetDirValid;

                // Bug 5C: Keep ALL skills (including summoner skills like Flash) synced with ConjurePatterns
                if (conjurePattern >= 0 && aid.GestureIndex < 0)
                {
                    bool wantAidEnable = !isDragDiscMode;
                    if (aid.enable != wantAidEnable)
                    {
                        aid.enable = wantAidEnable;
                        if (!wantAidEnable)
                        {
                            aid.visible = false;
                        }
                    }
                }

                // Bug 3: Recalculate aidLightRingLocalPos when margin/resolution/buttons change (skip while actively dragging)
                if ((recalcLightRingPos || countChanged) && aid.GestureIndex < 0 && !aid.visible)
                {
                    RecalculateAidLightRingLocalPos(aid, sw, sh);
                }
            }

            for (int i = 0; i < dragCount; i++)
            {
                SkillRecognize rec = _cachedDragRecs[i];
                if (rec == null) continue;

                rec.swipeTolerance = Mathf.Max(3f, 5f * ratioScale);
                if (conjurePattern >= 0 && rec.GestureIndex < 0)
                {
                    if (rec.enable != isDragDiscMode)
                    {
                        rec.enable = isDragDiscMode;
                        if (!isDragDiscMode)
                        {
                            rec.visible = false;
                        }
                    }
                }
            }

            // Bug 7: Deduplicate double-subscribed AidSkillRecocgnize listeners on FingerRecognizer
            if (countChanged || recalcLightRingPos)
            {
                DeduplicateFingerRecognizerEvents();
                EnsureFingerListenersFront();
            }

            return true;
        }

        private static void RecalculateAidLightRingLocalPos(AidSkillRecocgnize aid, int sw, int sh)
        {
            if (aid == null || aid.aidLightRing == null || _fiAidLightRingLocalPos == null)
            {
                return;
            }
            if (UIManager.Instance == null || UIManager.Instance.uiCamera == null || UIManager.Instance.uiCamera.camera == null)
            {
                return;
            }
            try
            {
                Camera uiCam = UIManager.Instance.uiCamera.camera;
                Transform ringTf = aid.aidLightRing.transform;
                float zr = aid.ZoneRadius;

                Vector3 baseLocal = Vector3.zero;
                ringTf.localPosition = new Vector3(baseLocal.x + zr, baseLocal.y - zr, 0f);
                Vector3 cornerWorld = ringTf.position;

                Vector3 maxWorld = UIUtils.GetWorldPos(uiCam, new Vector3((float)(sw - 1), (float)(sh - 1), 1f));
                Vector3 minWorld = UIUtils.GetWorldPos(uiCam, Vector3.zero);

                if (cornerWorld.x > maxWorld.x) cornerWorld.x = maxWorld.x;
                if (cornerWorld.y < minWorld.y) cornerWorld.y = minWorld.y;

                ringTf.position = cornerWorld;
                Vector3 clampedCornerLocal = ringTf.localPosition;
                Vector2 finalLocal = new Vector2(clampedCornerLocal.x - zr, clampedCornerLocal.y + zr);

                ringTf.localPosition = new Vector3(finalLocal.x, finalLocal.y, 0f);
                _fiAidLightRingLocalPos.SetValue(aid, finalLocal);
            }
            catch
            {
            }
        }

        private static void OnGlobalFingerMove(FingerEvent e)
        {
            if (e == null || e.Finger == null || BattleUitls.CurrentBattle == null)
            {
                return;
            }
            int fingerIdx = e.Finger.Index;

            // Bug 6: Show red forbid X on NormalSkillRecoginzeHandle (!IsSuppotAid) when dragged out to cancel
            for (int i = 0; i < _cachedAids.Length; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid == null || !aid.enable || aid.GestureIndex != fingerIdx || aid.visible)
                {
                    continue;
                }
                SkillGestureHandle gh = aid.GetHandle() as SkillGestureHandle;
                if (gh == null || gh.IsSuppotAid || aid.aidLightRing == null)
                {
                    continue;
                }
                bool cancelNow = aid.CalcJoystickTouch(e.Position);
                PlaySkill ps = GetAidPlaySkill(aid);
                if (ps != null)
                {
                    ps.SetAIDForbid(cancelNow);
                }
            }

            // Bug 5A: Show red forbid X in eDragDisc mode when dragged into top 12% or 40px edge cancel zone
            if (_lastConjurePattern == (int)SystemSetingsConstant.ConjurePatternsType.eDragDisc)
            {
                bool inSafeCancel = IsInDragDiscSafeCancelZone(e.Position);
                for (int i = 0; i < _cachedDragRecs.Length; i++)
                {
                    SkillRecognize rec = _cachedDragRecs[i];
                    if (rec == null || !rec.enable || !rec.visible || rec.GestureIndex != fingerIdx)
                    {
                        continue;
                    }
                    if (inSafeCancel && rec.skillItem != null)
                    {
                        PlaySkill ps = rec.skillItem.GetComponent(typeof(PlaySkill)) as PlaySkill;
                        if (ps != null)
                        {
                            ps.SetAIDForbid(true);
                        }
                    }
                }
            }
        }

        private static void OnGlobalFingerUp(FingerEvent e)
        {
            if (e == null || e.Finger == null || BattleUitls.CurrentBattle == null)
            {
                return;
            }
            int fingerIdx = e.Finger.Index;

            // Clear any red forbid X we showed on NormalSkillRecoginzeHandle
            for (int i = 0; i < _cachedAids.Length; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid == null || aid.GestureIndex != fingerIdx || aid.visible)
                {
                    continue;
                }
                SkillGestureHandle gh = aid.GetHandle() as SkillGestureHandle;
                if (gh != null && !gh.IsSuppotAid)
                {
                    PlaySkill ps = GetAidPlaySkill(aid);
                    if (ps != null)
                    {
                        ps.SetAIDForbid(false);
                    }
                }
            }

            // Bug 5A/5B: Intercept eDragDisc release inside safe cancel zone BEFORE native SkillRecognize.OnFingerUp
            if (_lastConjurePattern == (int)SystemSetingsConstant.ConjurePatternsType.eDragDisc &&
                IsInDragDiscSafeCancelZone(e.Position))
            {
                for (int i = 0; i < _cachedDragRecs.Length; i++)
                {
                    SkillRecognize rec = _cachedDragRecs[i];
                    if (rec == null || !rec.enable || !rec.visible || rec.GestureIndex != fingerIdx)
                    {
                        continue;
                    }
                    int skillId = rec.SkillID;
                    rec.FourceRelease();
                    BroadcastDragUseSkillCancelSafe(skillId);
                }
            }
        }

        private static bool IsInDragDiscSafeCancelZone(Vector2 pos)
        {
            int sw = Screen.width;
            int sh = Screen.height;
            if (sw <= 0 || sh <= 0) return false;

            float topBandY = (float)sh * (1f - DragDiscTopCancelRatio);
            if (pos.y >= topBandY) return true;
            if (pos.x <= DragDiscEdgeCancelPx || pos.x >= (float)sw - DragDiscEdgeCancelPx) return true;
            if (pos.y <= DragDiscEdgeCancelPx) return true;
            return false;
        }

        private static void BroadcastDragUseSkillCancelSafe(int skillId)
        {
            try
            {
                UnityEngine.Object[] mgrs = UnityEngine.Object.FindObjectsOfType(typeof(HeroHeadIconMgr));
                if (mgrs != null)
                {
                    MethodInfo mi = typeof(HeroHeadIconMgr).GetMethod(
                        "OnBattleCtrDragUseSkillCancel",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (mi != null)
                    {
                        object[] args = new object[] { skillId };
                        for (int i = 0; i < mgrs.Length; i++)
                        {
                            HeroHeadIconMgr mgr = mgrs[i] as HeroHeadIconMgr;
                            if (mgr != null && mgr.gameObject.activeInHierarchy)
                            {
                                try { mi.Invoke(mgr, args); } catch { }
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static PlaySkill GetAidPlaySkill(AidSkillRecocgnize aid)
        {
            if (aid == null) return null;
            if (_fiAidPlaySkill != null)
            {
                try
                {
                    PlaySkill ps = _fiAidPlaySkill.GetValue(aid) as PlaySkill;
                    if (ps != null) return ps;
                }
                catch { }
            }
            if (aid.skillItem != null)
            {
                return aid.skillItem.GetComponent(typeof(PlaySkill)) as PlaySkill;
            }
            return null;
        }

        private static int ReadConjurePatternSafe()
        {
            try
            {
                SystemSetingsData data = SystemSetingsDataCache.GetSystemSetingsData();
                if (data != null)
                {
                    return (int)data.ConjurePatterns;
                }
            }
            catch
            {
            }
            return -1;
        }

        private static void EnsureReflection()
        {
            if (_reflectionChecked) return;
            _reflectionChecked = true;

            BindingFlags instNonPub = BindingFlags.Instance | BindingFlags.NonPublic;
            Type aidType = typeof(AidSkillRecocgnize);
            _fiAidLightRingLocalPos = aidType.GetField("aidLightRingLocalPos", instNonPub);
            _fiDynamicIncreasedOutCore = aidType.GetField("_dynamicIncreasedOutCoreDistance", instNonPub);
            _fiCanCancelStartTime = aidType.GetField("_canCancelStartTime", instNonPub);
            _fiAidPlaySkill = aidType.GetField("playSkill", instNonPub);

            BindingFlags statNonPub = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            Type frType = typeof(FingerRecognizer);
            _fiFingerDownEvent = frType.GetField("On_FingerDownHandler", statNonPub);
            _fiFingerUpEvent = frType.GetField("On_FingerUpHandler", statNonPub);
            _fiFingerMoveEvent = frType.GetField("On_FingerMoveHandler", statNonPub);
            _fiFingerStationEvent = frType.GetField("On_FingerStationHandler", statNonPub);
        }

        private static void EnsureFingerListenersFront()
        {
            EnsureReflection();
            if (!_listenersAttached)
            {
                FingerRecognizer.On_FingerMoveHandler += _onMoveDelegate;
                _listenersAttached = true;
            }
            if (_fiFingerUpEvent != null)
            {
                try
                {
                    Delegate existing = _fiFingerUpEvent.GetValue(null) as Delegate;
                    if (existing == null)
                    {
                        _fiFingerUpEvent.SetValue(null, _onUpDelegate);
                    }
                    else
                    {
                        Delegate[] list = existing.GetInvocationList();
                        if (list.Length > 0 &&
                            object.ReferenceEquals(list[0].Target, _onUpDelegate.Target) &&
                            object.ReferenceEquals(list[0].Method, _onUpDelegate.Method))
                        {
                            return;
                        }
                        Delegate cleaned = RemoveExactDelegate(existing, _onUpDelegate);
                        Delegate combined = (cleaned != null) ? Delegate.Combine(_onUpDelegate, cleaned) : _onUpDelegate;
                        _fiFingerUpEvent.SetValue(null, combined);
                    }
                }
                catch
                {
                }
            }
        }

        private static void DetachFingerListeners()
        {
            if (!_listenersAttached) return;
            _listenersAttached = false;
            try { FingerRecognizer.On_FingerMoveHandler -= _onMoveDelegate; } catch { }
            try { FingerRecognizer.On_FingerUpHandler -= _onUpDelegate; } catch { }
        }

        private static Delegate RemoveExactDelegate(Delegate chain, Delegate target)
        {
            if (chain == null) return null;
            Delegate[] list = chain.GetInvocationList();
            Delegate result = null;
            for (int i = 0; i < list.Length; i++)
            {
                Delegate item = list[i];
                if (object.ReferenceEquals(item.Target, target.Target) &&
                    object.ReferenceEquals(item.Method, target.Method))
                {
                    continue;
                }
                result = (result == null) ? item : Delegate.Combine(result, item);
            }
            return result;
        }

        private static void DeduplicateFingerRecognizerEvents()
        {
            DeduplicateStaticEventField(_fiFingerDownEvent);
            DeduplicateStaticEventField(_fiFingerUpEvent);
            DeduplicateStaticEventField(_fiFingerMoveEvent);
            DeduplicateStaticEventField(_fiFingerStationEvent);
        }

        private static void DeduplicateStaticEventField(FieldInfo fi)
        {
            if (fi == null) return;
            try
            {
                Delegate chain = fi.GetValue(null) as Delegate;
                if (chain == null) return;
                Delegate[] list = chain.GetInvocationList();
                if (list.Length <= 1) return;

                bool changed = false;
                Delegate result = null;
                for (int i = 0; i < list.Length; i++)
                {
                    Delegate cur = list[i];
                    bool dup = false;
                    if (cur.Target is AidSkillRecocgnize)
                    {
                        for (int j = 0; j < i; j++)
                        {
                            if (object.ReferenceEquals(list[j].Target, cur.Target) &&
                                object.ReferenceEquals(list[j].Method, cur.Method))
                            {
                                dup = true;
                                changed = true;
                                break;
                            }
                        }
                    }
                    if (!dup)
                    {
                        result = (result == null) ? cur : Delegate.Combine(result, cur);
                    }
                }
                if (changed)
                {
                    fi.SetValue(null, result);
                }
            }
            catch
            {
            }
        }
    }
}
