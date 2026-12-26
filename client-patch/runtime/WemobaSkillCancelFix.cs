using System;
using System.Collections.Generic;
using System.Reflection;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// v19-hf2 零 Patcher 纯热更：局内拖动技能「取消施法」双通道修复（动态拖动取消按钮 + 外圈精确半径收紧）
    /// 与宽屏小地图进攻信号锚点自检。
    ///
    /// 核心能力：
    ///   1. 动态「取消施法」按钮（复用原生 PVPBattle/jinzhi 图标 + 程序化抗锯齿圆环底图）：
    ///      - 平时完全隐藏；拖动任意技能（AidSkillRecocgnize 辅助/非辅助、SkillRecognize 拖盘、召唤师技能闪现等）>= 12px 时自动弹出
    ///      - 按 16:9 / 21:9、WemobaSkillMargin (0%~8%) 与五指山/灯笼布局动态定位，避开商店/快捷购买/进攻信号/快捷发言/敌方头像/技能轮盘
    ///      - 无 BoxCollider，采用屏幕坐标欧氏距离 + 18px 容错半径命中检测，永不拦截常规点击
    ///      - 进入热区即刻反馈：红底 + 1.15x 放大 + 文案切为「松手取消」+ 轮盘变红 + 技能红叉 + 隐藏地面指示器
    ///      - On_FingerUpHandler 委托链头部前置拦截，先于原生 OnFingerUp 完整清理并置 GestureIndex = -1，100% 必取消、绝不进 CD
    ///   2. 双通道保留外圈拖出取消，通过真实屏幕像素半径校准 outCoe（约 1.22x 视觉圈半径），并保留预制体原始 aidLightRingLocalPos 偏移
    ///   3. 修复 eDragDisc 快速划出（未 visible）不取消、拖出再拖回不恢复红叉、顶部 16%/边缘 5.5% 安全取消区
    ///   4. 补全原生 AidSkillRecocgnize.FourceRelease() 的 4 处缺口（安全 FOV、轮盘复位蓝、广播取消、关闭浮窗）
    ///   5. 提供 OwnsSkillFinger / OverlapsSkillButton 防止手游普攻拖拽与敌方头像碰撞盒抢占技能手势
    ///
    /// 严守 Unity 4.6.7p3 / Mono 2.0 规范：
    ///   零 MonoBehaviour 子类、零 OnGUI、零跨模块泛型 MethodSpec、零 Delegate.op_Equality、零逻辑层状态污染。
    /// </summary>
    public static class WemobaSkillCancelFix
    {
        private const float RefAspect16x9 = 16f / 9f;
        private const float BaseSwipeTolerance = 20f;
        private const float BaseDirValidRange = 35f;
        private const float VisualRingCancelFactor = 1.22f;

        // ---- 动态取消按钮视觉与命中参数 ----
        private const int CancelBtnSizeNgui = 88;
        private const int CancelBtnPanelDepth = 620;
        private const float CancelHitTolerancePx = 18f;
        private const float DragRevealThresholdPx = 12f;
        private const float CancelHoverScale = 1.15f;

        private static readonly Color ColorRingBlue = new Color(0f, 0.7255f, 1f, 1f);
        private static readonly Color ColorRingRed = new Color(1f, 0.0784f, 0f, 1f);
        private static readonly Color ColorBtnIdleBg = new Color(0.08f, 0.11f, 0.16f, 0.78f);
        private static readonly Color ColorBtnIdleRing = new Color(0.76f, 0.82f, 0.90f, 0.82f);
        private static readonly Color ColorBtnHoverBg = new Color(0.84f, 0.10f, 0.10f, 0.94f);
        private static readonly Color ColorBtnHoverRing = new Color(1f, 0.42f, 0.28f, 1f);
        private static readonly Color ColorIconIdle = new Color(0.92f, 0.95f, 1f, 0.95f);
        private static readonly Color ColorIconHover = new Color(1f, 1f, 1f, 1f);
        private static readonly Color ColorLabelIdle = new Color(0.90f, 0.93f, 0.98f, 0.95f);
        private static readonly Color ColorLabelHover = new Color(1f, 0.95f, 0.65f, 1f);

        private static bool _reflectionChecked;
        private static FieldInfo _fiAidLightRingLocalPos;
        private static FieldInfo _fiDynamicIncreasedOutCore;
        private static FieldInfo _fiCanCancelStartTime;
        private static FieldInfo _fiAidPlaySkill;
        private static FieldInfo _fiAidCacheChild;
        private static FieldInfo _fiAidIsFingerMoved;
        private static FieldInfo _fiAidCacheJoystickTouch;

        private static FieldInfo _fiFingerDownEvent;
        private static FieldInfo _fiFingerUpEvent;
        private static FieldInfo _fiFingerMoveEvent;
        private static FieldInfo _fiFingerStationEvent;
        private static MethodInfo _miHeroHeadCancel;

        private static bool _listenersAttached;
        private static int _lastScreenW;
        private static int _lastScreenH;
        private static int _lastMarginKey = -1;
        private static int _lastConjurePattern = -1;
        private static int _lastUiMode = -1;
        private static int _lastPatchedAidCount = -1;
        private static float _nextPeriodicCheckTime;
        private static bool _forceRefreshPending = true;

        private static AidSkillRecocgnize[] _cachedAids = new AidSkillRecocgnize[0];
        private static SkillRecognize[] _cachedDragRecs = new SkillRecognize[0];
        private static readonly Dictionary<int, Vector2> _origAidRingLocalPos = new Dictionary<int, Vector2>();

        // ---- 动态取消按钮 UI 句柄（纯静态托管，无 MonoBehaviour） ----
        private static GameObject _cancelBtnRoot;
        private static Transform _cancelBtnBody;
        private static UITexture _cancelBtnBg;
        private static UITexture _cancelBtnRing;
        private static UISprite _cancelBtnIconSprite;
        private static UITexture _cancelBtnIconFallback;
        private static UILabel _cancelBtnLabel;

        private static Texture2D _texCircleFill;
        private static Texture2D _texCircleRing;
        private static Texture2D _texFallbackCross;
        private static Font _cachedTtfFont;
        private static UIFont _cachedBitmapFont;

        private static int _activeCancelFinger = -1;
        private static bool _cancelBtnVisible;
        private static bool _cancelBtnHover;

        private static readonly FingerRecognizer.FingerMoveHandler _onMoveDelegate = OnGlobalFingerMove;
        private static readonly FingerRecognizer.FingerUpHandler _onUpDelegate = OnGlobalFingerUp;

        public static void ResetMatchState()
        {
            DetachFingerListeners();
            DestroyCancelButtonUi();
            _cachedAids = new AidSkillRecocgnize[0];
            _cachedDragRecs = new SkillRecognize[0];
            _origAidRingLocalPos.Clear();
            _lastScreenW = 0;
            _lastScreenH = 0;
            _lastMarginKey = -1;
            _lastConjurePattern = -1;
            _lastUiMode = -1;
            _lastPatchedAidCount = -1;
            _nextPeriodicCheckTime = 0f;
            _forceRefreshPending = true;
            _activeCancelFinger = -1;
            _cancelBtnVisible = false;
            _cancelBtnHover = false;
        }

        public static void RequestRefreshAfterHudAnchorUpdate()
        {
            _forceRefreshPending = true;
        }

        /// <summary>
        /// 供普攻长按/拖拽模块检查：同一根手指若正被任意技能按钮持有，普攻逻辑不得抢占。
        /// </summary>
        internal static bool OwnsSkillFinger(int fingerIndex)
        {
            if (fingerIndex < 0) return false;
            for (int i = 0; i < _cachedAids.Length; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid != null && aid.enable && aid.GestureIndex == fingerIndex) return true;
            }
            for (int i = 0; i < _cachedDragRecs.Length; i++)
            {
                SkillRecognize rec = _cachedDragRecs[i];
                if (rec != null && rec.enable && rec.GestureIndex == fingerIndex) return true;
            }
            return false;
        }

        /// <summary>
        /// 供手游敌方头像布局检查：确保头像碰撞盒绝不压住任何技能按钮的点击区域。
        /// </summary>
        internal static bool OverlapsSkillButton(Bounds portraitBounds)
        {
            for (int i = 0; i < _cachedAids.Length; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid == null || !aid.enable || aid.skillItem == null) continue;
                if (SkillItemOverlapsBounds(aid.skillItem, portraitBounds)) return true;
            }
            for (int i = 0; i < _cachedDragRecs.Length; i++)
            {
                SkillRecognize rec = _cachedDragRecs[i];
                if (rec == null || !rec.enable || rec.skillItem == null) continue;
                if (SkillItemOverlapsBounds(rec.skillItem, portraitBounds)) return true;
            }
            return false;
        }

        private static bool SkillItemOverlapsBounds(GameObject skillItem, Bounds portraitBounds)
        {
            if (skillItem == null || !skillItem.activeInHierarchy) return false;
            PlaySkill play = skillItem.GetComponent(typeof(PlaySkill)) as PlaySkill;
            Collider hit = (play != null && play.m_SkillSprite != null) ? play.m_SkillSprite.collider : null;
            if (hit == null) hit = skillItem.collider;
            if (hit == null || !hit.enabled || !hit.gameObject.activeInHierarchy) return false;
            Bounds skill = hit.bounds;
            return portraitBounds.min.x < skill.max.x &&
                   portraitBounds.max.x > skill.min.x &&
                   portraitBounds.min.y < skill.max.y &&
                   portraitBounds.max.y > skill.min.y;
        }

        /// <summary>
        /// 在 LanHooks.OnBattleCameraPreLateUpdate 中每帧调用（轻量节流 + 异常拖放状态兜底清理）。
        /// </summary>
        public static void TickInBattle()
        {
            if (BattleUitls.CurrentBattle == null)
            {
                if (_listenersAttached || _cancelBtnRoot != null)
                {
                    ResetMatchState();
                }
                return;
            }

            EnsureReflection();
            if (!_listenersAttached)
            {
                EnsureFingerListenersOrdered();
            }

            // 兜底：若拖动途中因死亡/切后台/弹窗打断未收到 FingerUp，自动隐藏取消按钮
            if (_cancelBtnVisible && !HasAnyActiveSkillFinger())
            {
                HideCancelButton();
            }

            int sw = Screen.width;
            int sh = Screen.height;
            if (sw <= 0 || sh <= 0) return;

            int marginKey = WemobaSkillMargin.GetRightInsetPermille() * 2 + (WemobaSkillMargin.IsSyncLeftEnabled() ? 1 : 0);
            int conjurePattern = ReadConjurePatternSafe();
            int uiMode = ReadUiModeSafe();
            float now = Time.realtimeSinceStartup;

            bool envChanged = _forceRefreshPending ||
                              sw != _lastScreenW ||
                              sh != _lastScreenH ||
                              marginKey != _lastMarginKey ||
                              conjurePattern != _lastConjurePattern ||
                              uiMode != _lastUiMode;

            if (!envChanged && now < _nextPeriodicCheckTime)
            {
                return;
            }

            _nextPeriodicCheckTime = now + 0.50f;

            // 保持五指山进攻信号按钮紧贴右侧商店下方，永不遮挡快捷购买第 2 格
            WemobaSkillMargin.FixMiniMapSignalAnchorForWideAndMargin();

            if (RefreshSkillRecognizers(sw, sh, conjurePattern, envChanged))
            {
                if (_cancelBtnRoot != null && envChanged)
                {
                    UpdateCancelButtonLayout(sw, sh, uiMode);
                }
                _lastScreenW = sw;
                _lastScreenH = sh;
                _lastMarginKey = marginKey;
                _lastConjurePattern = conjurePattern;
                _lastUiMode = uiMode;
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

            float aspect = (float)sw / (float)sh;
            float ratioScale = (aspect > RefAspect16x9) ? (RefAspect16x9 / aspect) : 1f;
            float targetSwipeTol = Mathf.Max(10f, BaseSwipeTolerance * ratioScale);
            int targetDirValid = Mathf.Max(18, Mathf.RoundToInt(BaseDirValidRange * ratioScale));
            bool isDragDiscMode = (conjurePattern == (int)SystemSetingsConstant.ConjurePatternsType.eDragDisc);

            for (int i = 0; i < aidCount; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid == null) continue;

                // 关闭 0.4s 防取消锁并清零单向膨胀陷阱
                if (aid.CancelTime != 0) aid.CancelTime = 0;
                if (_fiDynamicIncreasedOutCore != null)
                {
                    try { _fiDynamicIncreasedOutCore.SetValue(aid, 0f); } catch { }
                }
                if (_fiCanCancelStartTime != null && !aid.visible)
                {
                    try { _fiCanCancelStartTime.SetValue(aid, 0f); } catch { }
                }

                // 按真实 HUD 像素半径校准外圈取消系数（~1.22x 视觉圈半径，兼容任意 16:9/21:9/平板比例）
                aid.outCoe = ResolveOutCoefficient(aid, ratioScale);
                aid.swipeTolerance = targetSwipeTol;
                aid.dirValidRange = targetDirValid;

                if (conjurePattern >= 0 && aid.GestureIndex < 0)
                {
                    bool wantAidEnable = !isDragDiscMode;
                    if (aid.enable != wantAidEnable)
                    {
                        aid.enable = wantAidEnable;
                        if (!wantAidEnable) aid.visible = false;
                    }
                }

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
                        if (!isDragDiscMode) rec.visible = false;
                    }
                }
            }

            if (countChanged || recalcLightRingPos)
            {
                DeduplicateFingerRecognizerEvents();
                EnsureFingerListenersOrdered();
            }

            return true;
        }

        private static float ResolveOutCoefficient(AidSkillRecocgnize aid, float ratioScale)
        {
            float fallback = Mathf.Clamp(1.18f * ratioScale, 1.01f, 1.35f);
            if (aid == null || aid.aidLightRing == null || aid.ZoneRadius <= 0f)
            {
                return fallback;
            }
            Camera cam = ResolveUiCamera();
            Transform ring = aid.aidLightRing.transform;
            Transform parent = (ring != null) ? ring.parent : null;
            if (cam == null || parent == null)
            {
                return fallback;
            }
            try
            {
                Vector3 start = cam.WorldToScreenPoint(ring.position);
                Vector3 worldEnd = parent.TransformPoint(ring.localPosition + Vector3.right * aid.ZoneRadius);
                Vector3 end = cam.WorldToScreenPoint(worldEnd);
                float pixelRadius = Mathf.Abs(end.x - start.x);
                float virtualRadius = aid.ZoneRadius * Mathf.Max(0.01f, VirtualScreen.xRatio);
                if (pixelRadius < 1f || virtualRadius < 1f) return fallback;
                float coeff = (pixelRadius * VisualRingCancelFactor) / virtualRadius;
                return Mathf.Clamp(coeff, 1.01f, 1.35f);
            }
            catch
            {
                return fallback;
            }
        }

        private static void RecalculateAidLightRingLocalPos(AidSkillRecocgnize aid, int sw, int sh)
        {
            if (aid == null || aid.aidLightRing == null || _fiAidLightRingLocalPos == null) return;
            Camera uiCam = ResolveUiCamera();
            if (uiCam == null) return;
            try
            {
                Transform ringTf = aid.aidLightRing.transform;
                float zr = aid.ZoneRadius;

                int instId = aid.GetInstanceID();
                Vector2 baseLocal;
                if (!_origAidRingLocalPos.TryGetValue(instId, out baseLocal))
                {
                    baseLocal = Vector2.zero;
                    _origAidRingLocalPos[instId] = baseLocal;
                }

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

        // ==================== 全局触摸监听（Move 尾部视觉覆写 / Up 头部必取消拦截） ====================

        private static void OnGlobalFingerMove(FingerEvent e)
        {
            if (e == null || e.Finger == null || BattleUitls.CurrentBattle == null) return;

            int fingerIdx = e.Finger.Index;
            float dragDistPx = (e.Position - e.Finger.StartPosition).magnitude;

            AidSkillRecocgnize activeAid = FindActiveAidForFinger(fingerIdx);
            SkillRecognize activeDrag = (activeAid == null) ? FindActiveDragForFinger(fingerIdx) : null;
            if (activeAid == null && activeDrag == null) return;

            bool shouldReveal = (dragDistPx >= DragRevealThresholdPx) ||
                                (activeAid != null && activeAid.visible) ||
                                (activeDrag != null && activeDrag.visible);
            if (shouldReveal)
            {
                EnsureCancelButtonUi(activeAid, activeDrag);
                ShowCancelButton(fingerIdx);
            }

            bool inCancelBtn = _cancelBtnVisible && IsInCancelButtonHitZone(e.Position);
            if (_cancelBtnVisible)
            {
                SetCancelButtonHoverState(inCancelBtn);
            }

            // 1. AidSkillRecocgnize 通道
            if (activeAid != null)
            {
                PlaySkill ps = GetAidPlaySkill(activeAid);
                if (inCancelBtn)
                {
                    SetAidLightRingColor(activeAid, ColorRingRed);
                    SetLinkLineColor(activeAid.LinkLine, Color.red);
                    if (ps != null) ps.SetAIDForbid(true);
                    try { BattleIndicator.HideAllIndicator(); } catch { }
                    return;
                }

                // 非辅助技能 (!IsSuppotAid) 外圈拖出时也同步红叉提示
                if (!activeAid.visible && activeAid.aidLightRing != null)
                {
                    SkillGestureHandle gh = activeAid.GetHandle() as SkillGestureHandle;
                    if (gh != null && !gh.IsSuppotAid)
                    {
                        bool outerCancel = activeAid.CalcJoystickTouch(e.Position);
                        if (ps != null) ps.SetAIDForbid(outerCancel);
                    }
                }
                return;
            }

            // 2. SkillRecognize (eDragDisc 拖盘模式) 通道：拖出变红，拖回恢复
            if (activeDrag != null)
            {
                bool inSafe = inCancelBtn || IsInDragDiscSafeCancelZone(e.Position);
                bool cancelNow = inSafe || activeDrag.CheckIsOutSide(e.Position);
                if (cancelNow) SetLinkLineColor(activeDrag.LinkLine, Color.red);
                if (activeDrag.skillItem != null)
                {
                    PlaySkill ps = activeDrag.skillItem.GetComponent(typeof(PlaySkill)) as PlaySkill;
                    if (ps != null) ps.SetAIDForbid(cancelNow);
                }
                if (inCancelBtn)
                {
                    try { BattleIndicator.HideAllIndicator(); } catch { }
                }
            }
        }

        private static void OnGlobalFingerUp(FingerEvent e)
        {
            if (e == null || e.Finger == null || BattleUitls.CurrentBattle == null) return;

            int fingerIdx = e.Finger.Index;
            bool inCancelBtn = _cancelBtnVisible && IsInCancelButtonHitZone(e.Position);

            if (_activeCancelFinger == fingerIdx)
            {
                HideCancelButton();
            }

            // 1. 前置拦截 AidSkillRecocgnize（先于原生 OnFingerUp）
            for (int i = 0; i < _cachedAids.Length; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid == null || !aid.enable || aid.GestureIndex != fingerIdx) continue;

                bool outerCancel = false;
                if (!inCancelBtn && aid.aidLightRing != null)
                {
                    try { outerCancel = aid.CalcJoystickTouch(e.Position); } catch { }
                }

                if (inCancelBtn || outerCancel)
                {
                    ForceCancelAidSkill(aid);
                }
                else if (!aid.visible)
                {
                    PlaySkill ps = GetAidPlaySkill(aid);
                    if (ps != null) ps.SetAIDForbid(false);
                }
            }

            // 2. 前置拦截 SkillRecognize (eDragDisc 模式)：快速划出未 visible 也拦截，防止误放
            bool movedEnough = HasMovedEnoughForCancel(e);
            bool inDragSafe = inCancelBtn || (movedEnough && IsInDragDiscSafeCancelZone(e.Position));
            for (int i = 0; i < _cachedDragRecs.Length; i++)
            {
                SkillRecognize rec = _cachedDragRecs[i];
                if (rec == null || !rec.enable || rec.GestureIndex != fingerIdx) continue;

                if (inDragSafe)
                {
                    ForceCancelDragSkill(rec);
                }
            }
        }

        // ==================== 100% 完整清理：补全原生 FourceRelease() 缺口 ====================

        private static void ForceCancelAidSkill(AidSkillRecocgnize aid)
        {
            if (aid == null) return;

            int skillId = aid.SkillID;
            PlaySkill ps = GetAidPlaySkill(aid);

            try
            {
                if (BattleCamera.Instance != null && BattleCamera.Instance.mFoVCtrl != null)
                {
                    BattleCamera.Instance.mFoVCtrl.DefaultFov(0f);
                }
            }
            catch { }

            try
            {
                aid.FourceRelease();
            }
            catch
            {
                aid.GestureIndex = -1;
                aid.visible = false;
                if (aid.aidLightRing != null) aid.aidLightRing.SetActive(false);
                if (aid.LinkLine != null) aid.LinkLine.SetActive(false);
                try
                {
                    if (_fiAidCacheChild != null)
                    {
                        Transform cc = _fiAidCacheChild.GetValue(aid) as Transform;
                        if (cc != null) cc.localPosition = Vector3.zero;
                    }
                    if (_fiAidIsFingerMoved != null) _fiAidIsFingerMoved.SetValue(aid, false);
                    if (_fiAidCacheJoystickTouch != null) _fiAidCacheJoystickTouch.SetValue(aid, Vector2.zero);
                    if (_fiCanCancelStartTime != null) _fiCanCancelStartTime.SetValue(aid, 0f);
                    if (_fiDynamicIncreasedOutCore != null) _fiDynamicIncreasedOutCore.SetValue(aid, 0f);
                }
                catch { }
            }

            aid.GestureIndex = -1;
            aid.visible = false;
            SetAidLightRingColor(aid, ColorRingBlue);

            if (ps != null)
            {
                try { ps.SetAIDForbid(false); } catch { }
                try { ps.CloseSkillTip(); } catch { }
            }

            try { BattleIndicator.HideAllIndicator(); } catch { }
            BroadcastDragUseSkillCancelSafe(skillId);
        }

        private static void ForceCancelDragSkill(SkillRecognize rec)
        {
            if (rec == null) return;
            int skillId = rec.SkillID;
            try
            {
                rec.FourceRelease();
            }
            catch
            {
                rec.GestureIndex = -1;
                rec.visible = false;
                if (rec.LinkLine != null) rec.LinkLine.SetActive(false);
            }
            rec.GestureIndex = -1;
            rec.visible = false;

            if (rec.skillItem != null)
            {
                PlaySkill ps = rec.skillItem.GetComponent(typeof(PlaySkill)) as PlaySkill;
                if (ps != null)
                {
                    try { ps.SetAIDForbid(false); } catch { }
                    try { ps.CloseSkillTip(); } catch { }
                }
            }
            try { BattleIndicator.HideAllIndicator(); } catch { }
            BroadcastDragUseSkillCancelSafe(skillId);
        }

        // ==================== 动态取消按钮构建、布局与命中检测 ====================

        private static void EnsureCancelButtonUi(AidSkillRecocgnize aidHint, SkillRecognize dragHint)
        {
            if (_cancelBtnRoot != null) return;

            Transform parentTf = ResolveHudParent(aidHint, dragHint);
            if (parentTf == null) return;

            int uiLayer = parentTf.gameObject.layer;
            EnsureProceduralTextures();
            HarvestFontFromHierarchy(parentTf.gameObject);
            UIAtlas pvpAtlas = HarvestPvpBattleAtlas(aidHint, dragHint);

            GameObject root = new GameObject("__WemobaCancelCastBtn__");
            root.layer = uiLayer;
            root.transform.parent = parentTf;
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.identity;
            root.transform.localScale = Vector3.one;

            UIPanel panel = root.AddComponent(typeof(UIPanel)) as UIPanel;
            if (panel != null) panel.depth = CancelBtnPanelDepth;

            GameObject body = new GameObject("Body");
            body.layer = uiLayer;
            body.transform.parent = root.transform;
            body.transform.localPosition = Vector3.zero;
            body.transform.localRotation = Quaternion.identity;
            body.transform.localScale = Vector3.one;

            GameObject bgGo = new GameObject("Bg");
            bgGo.layer = uiLayer;
            bgGo.transform.parent = body.transform;
            bgGo.transform.localPosition = Vector3.zero;
            bgGo.transform.localRotation = Quaternion.identity;
            bgGo.transform.localScale = Vector3.one;
            UITexture bgTex = bgGo.AddComponent(typeof(UITexture)) as UITexture;
            if (bgTex != null)
            {
                bgTex.mainTexture = _texCircleFill;
                bgTex.shader = Shader.Find("Unlit/Transparent Colored");
                bgTex.width = CancelBtnSizeNgui;
                bgTex.height = CancelBtnSizeNgui;
                bgTex.color = ColorBtnIdleBg;
                bgTex.depth = 1;
            }

            GameObject ringGo = new GameObject("Ring");
            ringGo.layer = uiLayer;
            ringGo.transform.parent = body.transform;
            ringGo.transform.localPosition = Vector3.zero;
            ringGo.transform.localRotation = Quaternion.identity;
            ringGo.transform.localScale = Vector3.one;
            UITexture ringTex = ringGo.AddComponent(typeof(UITexture)) as UITexture;
            if (ringTex != null)
            {
                ringTex.mainTexture = _texCircleRing;
                ringTex.shader = Shader.Find("Unlit/Transparent Colored");
                ringTex.width = CancelBtnSizeNgui + 4;
                ringTex.height = CancelBtnSizeNgui + 4;
                ringTex.color = ColorBtnIdleRing;
                ringTex.depth = 2;
            }

            UISprite iconSp = null;
            UITexture iconFb = null;
            GameObject iconGo = new GameObject("Icon");
            iconGo.layer = uiLayer;
            iconGo.transform.parent = body.transform;
            iconGo.transform.localPosition = new Vector3(0f, 9f, 0f);
            iconGo.transform.localRotation = Quaternion.identity;
            iconGo.transform.localScale = Vector3.one;

            if (pvpAtlas != null && pvpAtlas.GetSprite("jinzhi") != null)
            {
                iconSp = iconGo.AddComponent(typeof(UISprite)) as UISprite;
                if (iconSp != null)
                {
                    iconSp.atlas = pvpAtlas;
                    iconSp.spriteName = "jinzhi";
                    iconSp.width = 40;
                    iconSp.height = 40;
                    iconSp.color = ColorIconIdle;
                    iconSp.depth = 3;
                }
            }
            else
            {
                iconFb = iconGo.AddComponent(typeof(UITexture)) as UITexture;
                if (iconFb != null)
                {
                    iconFb.mainTexture = _texFallbackCross;
                    iconFb.shader = Shader.Find("Unlit/Transparent Colored");
                    iconFb.width = 34;
                    iconFb.height = 34;
                    iconFb.color = ColorIconIdle;
                    iconFb.depth = 3;
                }
            }

            GameObject lblGo = new GameObject("Label");
            lblGo.layer = uiLayer;
            lblGo.transform.parent = body.transform;
            lblGo.transform.localPosition = new Vector3(0f, -24f, 0f);
            lblGo.transform.localRotation = Quaternion.identity;
            lblGo.transform.localScale = Vector3.one;
            UILabel lbl = lblGo.AddComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                if (_cachedTtfFont != null) lbl.trueTypeFont = _cachedTtfFont;
                else if (_cachedBitmapFont != null) lbl.bitmapFont = _cachedBitmapFont;
                lbl.fontSize = 15;
                lbl.width = 82;
                lbl.height = 22;
                lbl.color = ColorLabelIdle;
                lbl.effectStyle = UILabel.Effect.Outline;
                lbl.effectColor = new Color(0f, 0f, 0f, 0.85f);
                lbl.alignment = NGUIText.Alignment.Center;
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                lbl.text = "取消施法";
                lbl.depth = 4;
            }

            _cancelBtnRoot = root;
            _cancelBtnBody = body.transform;
            _cancelBtnBg = bgTex;
            _cancelBtnRing = ringTex;
            _cancelBtnIconSprite = iconSp;
            _cancelBtnIconFallback = iconFb;
            _cancelBtnLabel = lbl;

            UpdateCancelButtonLayout(Screen.width, Screen.height, ReadUiModeSafe());
            _cancelBtnRoot.SetActive(false);
            _cancelBtnVisible = false;
            _cancelBtnHover = false;
        }

        private static void UpdateCancelButtonLayout(int sw, int sh, int uiMode)
        {
            if (_cancelBtnRoot == null || sw <= 0 || sh <= 0) return;

            float aspect = (float)sw / (float)sh;
            float halfW = 320f * aspect;
            float rightInsetNgui = WemobaSkillMargin.GetBattleRightInsetRatio() * (halfW * 2f);

            bool isDenglong = (uiMode == (int)SystemSetingsConstant.GamePlayUILayout.Denglong);
            float xOffsetFromRight = isDenglong ? 275f : 215f;
            float posY = isDenglong ? 165f : 178f;
            float posX = halfW - rightInsetNgui - xOffsetFromRight;
            if (posX < 90f) posX = 90f;

            _cancelBtnRoot.transform.localPosition = new Vector3(posX, posY, 0f);
        }

        private static void ShowCancelButton(int fingerIdx)
        {
            _activeCancelFinger = fingerIdx;
            if (_cancelBtnRoot == null) return;
            if (!_cancelBtnVisible)
            {
                UpdateCancelButtonLayout(Screen.width, Screen.height, ReadUiModeSafe());
                _cancelBtnRoot.SetActive(true);
                _cancelBtnVisible = true;
                SetCancelButtonHoverState(false);
            }
        }

        private static void HideCancelButton()
        {
            _activeCancelFinger = -1;
            _cancelBtnVisible = false;
            _cancelBtnHover = false;
            if (_cancelBtnRoot != null)
            {
                if (_cancelBtnBody != null) _cancelBtnBody.localScale = Vector3.one;
                _cancelBtnRoot.SetActive(false);
            }
        }

        private static void SetCancelButtonHoverState(bool hover)
        {
            if (_cancelBtnHover == hover && _cancelBtnBody != null) return;
            _cancelBtnHover = hover;
            if (_cancelBtnBody != null)
            {
                _cancelBtnBody.localScale = hover
                    ? new Vector3(CancelHoverScale, CancelHoverScale, 1f)
                    : Vector3.one;
            }
            if (_cancelBtnBg != null) _cancelBtnBg.color = hover ? ColorBtnHoverBg : ColorBtnIdleBg;
            if (_cancelBtnRing != null) _cancelBtnRing.color = hover ? ColorBtnHoverRing : ColorBtnIdleRing;
            if (_cancelBtnIconSprite != null) _cancelBtnIconSprite.color = hover ? ColorIconHover : ColorIconIdle;
            if (_cancelBtnIconFallback != null) _cancelBtnIconFallback.color = hover ? ColorIconHover : ColorIconIdle;
            if (_cancelBtnLabel != null)
            {
                _cancelBtnLabel.text = hover ? "松手取消" : "取消施法";
                _cancelBtnLabel.color = hover ? ColorLabelHover : ColorLabelIdle;
            }
        }

        private static bool IsInCancelButtonHitZone(Vector2 screenPos)
        {
            if (_cancelBtnRoot == null || !_cancelBtnVisible) return false;
            Camera uiCam = ResolveUiCamera();
            if (uiCam == null) return false;
            try
            {
                Vector3 centerScreen = uiCam.WorldToScreenPoint(_cancelBtnRoot.transform.position);
                float visualRadiusPx = ((float)CancelBtnSizeNgui * 0.5f) * ((float)Screen.height / 640f);
                float hitRadiusPx = visualRadiusPx + CancelHitTolerancePx;
                float dx = screenPos.x - centerScreen.x;
                float dy = screenPos.y - centerScreen.y;
                return (dx * dx + dy * dy) <= (hitRadiusPx * hitRadiusPx);
            }
            catch
            {
                return false;
            }
        }

        private static void DestroyCancelButtonUi()
        {
            if (_cancelBtnRoot != null)
            {
                try { UnityEngine.Object.Destroy(_cancelBtnRoot); } catch { }
            }
            _cancelBtnRoot = null;
            _cancelBtnBody = null;
            _cancelBtnBg = null;
            _cancelBtnRing = null;
            _cancelBtnIconSprite = null;
            _cancelBtnIconFallback = null;
            _cancelBtnLabel = null;
        }

        // ==================== 纹理、字体与图集采集 ====================

        private static Transform ResolveHudParent(AidSkillRecocgnize aidHint, SkillRecognize dragHint)
        {
            Transform probe = null;
            if (aidHint != null) probe = aidHint.transform;
            else if (dragHint != null) probe = dragHint.transform;
            else if (_cachedAids.Length > 0 && _cachedAids[0] != null) probe = _cachedAids[0].transform;

            if (probe != null)
            {
                Transform cur = probe;
                while (cur != null)
                {
                    if (cur.GetComponent(typeof(UIRoot)) != null) return cur;
                    cur = cur.parent;
                }
            }
            if (UIManager.Instance != null && UIManager.Instance.uiCamera != null)
            {
                Transform camTf = UIManager.Instance.uiCamera.transform;
                return (camTf.parent != null) ? camTf.parent : camTf;
            }
            return null;
        }

        private static Camera ResolveUiCamera()
        {
            if (UIManager.Instance != null && UIManager.Instance.uiCamera != null && UIManager.Instance.uiCamera.camera != null)
            {
                return UIManager.Instance.uiCamera.camera;
            }
            return UICamera.mainCamera;
        }

        private static UIAtlas HarvestPvpBattleAtlas(AidSkillRecocgnize aidHint, SkillRecognize dragHint)
        {
            if (aidHint != null)
            {
                PlaySkill ps = GetAidPlaySkill(aidHint);
                if (ps != null && ps.fobb != null && ps.fobb.atlas != null) return ps.fobb.atlas;
            }
            if (dragHint != null && dragHint.skillItem != null)
            {
                PlaySkill ps = dragHint.skillItem.GetComponent(typeof(PlaySkill)) as PlaySkill;
                if (ps != null && ps.fobb != null && ps.fobb.atlas != null) return ps.fobb.atlas;
            }
            for (int i = 0; i < _cachedAids.Length; i++)
            {
                PlaySkill ps = GetAidPlaySkill(_cachedAids[i]);
                if (ps != null && ps.fobb != null && ps.fobb.atlas != null) return ps.fobb.atlas;
            }
            return null;
        }

        private static void HarvestFontFromHierarchy(GameObject root)
        {
            if (_cachedTtfFont != null || _cachedBitmapFont != null || root == null) return;
            try
            {
                Component[] labels = root.GetComponentsInChildren(typeof(UILabel), true);
                if (labels == null) return;
                for (int i = 0; i < labels.Length; i++)
                {
                    UILabel l = labels[i] as UILabel;
                    if (l == null) continue;
                    if (l.trueTypeFont != null)
                    {
                        _cachedTtfFont = l.trueTypeFont;
                        return;
                    }
                    if (l.bitmapFont != null && _cachedBitmapFont == null)
                    {
                        _cachedBitmapFont = l.bitmapFont;
                    }
                }
            }
            catch { }
        }

        private static void EnsureProceduralTextures()
        {
            const int size = 96;
            const float center = 47.5f;

            if (_texCircleFill == null)
            {
                _texCircleFill = new Texture2D(size, size, TextureFormat.RGBA32, false);
                Color[] px = new Color[size * size];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float d = Mathf.Sqrt((x - center) * (x - center) + (y - center) * (y - center));
                        float a = Mathf.Clamp01(45.5f - d);
                        px[y * size + x] = new Color(1f, 1f, 1f, a);
                    }
                }
                _texCircleFill.SetPixels(px);
                _texCircleFill.Apply(false, false);
                _texCircleFill.hideFlags = HideFlags.HideAndDontSave;
            }

            if (_texCircleRing == null)
            {
                _texCircleRing = new Texture2D(size, size, TextureFormat.RGBA32, false);
                Color[] px = new Color[size * size];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float d = Mathf.Sqrt((x - center) * (x - center) + (y - center) * (y - center));
                        float a = Mathf.Clamp01(2.2f - Mathf.Abs(d - 44.5f));
                        px[y * size + x] = new Color(1f, 1f, 1f, a);
                    }
                }
                _texCircleRing.SetPixels(px);
                _texCircleRing.Apply(false, false);
                _texCircleRing.hideFlags = HideFlags.HideAndDontSave;
            }

            if (_texFallbackCross == null)
            {
                const int cs = 48;
                const float cc = 23.5f;
                _texFallbackCross = new Texture2D(cs, cs, TextureFormat.RGBA32, false);
                Color[] px = new Color[cs * cs];
                for (int y = 0; y < cs; y++)
                {
                    for (int x = 0; x < cs; x++)
                    {
                        float dx = x - cc;
                        float dy = y - cc;
                        float r = Mathf.Sqrt(dx * dx + dy * dy);
                        float d1 = Mathf.Abs(dx - dy) * 0.70710678f;
                        float d2 = Mathf.Abs(dx + dy) * 0.70710678f;
                        float lineA = (r <= 17f) ? Mathf.Clamp01(3.0f - Mathf.Min(d1, d2)) : 0f;
                        px[y * cs + x] = new Color(1f, 1f, 1f, lineA);
                    }
                }
                _texFallbackCross.SetPixels(px);
                _texFallbackCross.Apply(false, false);
                _texFallbackCross.hideFlags = HideFlags.HideAndDontSave;
            }
        }

        // ==================== 辅助查询与视觉同步 ====================

        private static AidSkillRecocgnize FindActiveAidForFinger(int fingerIdx)
        {
            for (int i = 0; i < _cachedAids.Length; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid != null && aid.enable && aid.GestureIndex == fingerIdx) return aid;
            }
            return null;
        }

        private static SkillRecognize FindActiveDragForFinger(int fingerIdx)
        {
            for (int i = 0; i < _cachedDragRecs.Length; i++)
            {
                SkillRecognize rec = _cachedDragRecs[i];
                if (rec != null && rec.enable && rec.GestureIndex == fingerIdx) return rec;
            }
            return null;
        }

        private static bool HasAnyActiveSkillFinger()
        {
            for (int i = 0; i < _cachedAids.Length; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid != null && aid.enable && aid.GestureIndex >= 0) return true;
            }
            for (int i = 0; i < _cachedDragRecs.Length; i++)
            {
                SkillRecognize rec = _cachedDragRecs[i];
                if (rec != null && rec.enable && rec.GestureIndex >= 0) return true;
            }
            return false;
        }

        private static void SetAidLightRingColor(AidSkillRecocgnize aid, Color color)
        {
            if (aid == null || aid.aidLightRing == null) return;
            try
            {
                UISprite sp = aid.aidLightRing.GetComponent(typeof(UISprite)) as UISprite;
                if (sp != null) sp.color = color;
            }
            catch { }
        }

        private static void SetLinkLineColor(GameObject linkLine, Color color)
        {
            if (linkLine == null || !linkLine.activeSelf) return;
            try
            {
                Transform flare = linkLine.transform.Find("pub/flare 24");
                if (flare != null)
                {
                    MeshRenderer mr = flare.GetComponent(typeof(MeshRenderer)) as MeshRenderer;
                    if (mr != null && mr.material != null) mr.material.color = color;
                }
            }
            catch { }
        }

        private static bool HasMovedEnoughForCancel(FingerEvent e)
        {
            if (e == null || e.Finger == null) return false;
            Vector2 delta = e.Position - e.Finger.StartPosition;
            float threshold = Mathf.Max(12f, (float)Screen.height * 0.018f);
            return delta.sqrMagnitude >= (threshold * threshold);
        }

        private static bool IsInDragDiscSafeCancelZone(Vector2 pos)
        {
            float sw = (float)Screen.width;
            float sh = (float)Screen.height;
            if (sw <= 0f || sh <= 0f) return false;

            float edge = Mathf.Clamp(sh * 0.055f, 28f, 96f);
            if (pos.y >= sh * 0.84f) return true;
            if (pos.x <= edge || pos.x >= sw - edge || pos.y <= edge) return true;
            return false;
        }

        private static void BroadcastDragUseSkillCancelSafe(int skillId)
        {
            try
            {
                if (_miHeroHeadCancel == null)
                {
                    _miHeroHeadCancel = typeof(HeroHeadIconMgr).GetMethod(
                        "OnBattleCtrDragUseSkillCancel",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                }
                if (_miHeroHeadCancel == null) return;

                UnityEngine.Object[] mgrs = UnityEngine.Object.FindObjectsOfType(typeof(HeroHeadIconMgr));
                if (mgrs == null || mgrs.Length == 0) return;

                object[] args = new object[] { skillId };
                for (int i = 0; i < mgrs.Length; i++)
                {
                    HeroHeadIconMgr mgr = mgrs[i] as HeroHeadIconMgr;
                    if (mgr != null && mgr.gameObject.activeInHierarchy)
                    {
                        try { _miHeroHeadCancel.Invoke(mgr, args); } catch { }
                    }
                }
            }
            catch { }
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
                if (data != null) return (int)data.ConjurePatterns;
            }
            catch { }
            return -1;
        }

        private static int ReadUiModeSafe()
        {
            try
            {
                SystemSetingsData data = SystemSetingsDataCache.GetSystemSetingsData();
                if (data != null) return (int)data.UIMode;
            }
            catch { }
            return (int)SystemSetingsConstant.InitUIMode;
        }

        // ==================== 反射与事件链头/尾精准排序（零 Delegate.op_Equality） ====================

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
            _fiAidCacheChild = aidType.GetField("cacheChild", instNonPub);
            _fiAidIsFingerMoved = aidType.GetField("isFingerMoved", instNonPub);
            _fiAidCacheJoystickTouch = aidType.GetField("cacheJoystickTouch", instNonPub);

            BindingFlags statNonPub = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            Type frType = typeof(FingerRecognizer);
            _fiFingerDownEvent = frType.GetField("On_FingerDownHandler", statNonPub);
            _fiFingerUpEvent = frType.GetField("On_FingerUpHandler", statNonPub);
            _fiFingerMoveEvent = frType.GetField("On_FingerMoveHandler", statNonPub);
            _fiFingerStationEvent = frType.GetField("On_FingerStationHandler", statNonPub);
        }

        private static bool SameHandler(Delegate left, Delegate right)
        {
            if (object.ReferenceEquals(left, right)) return true;
            if (object.ReferenceEquals(left, null) || object.ReferenceEquals(right, null)) return false;
            return object.ReferenceEquals(left.Target, right.Target) &&
                   object.Equals(left.Method, right.Method);
        }

        private static void EnsureFingerListenersOrdered()
        {
            EnsureReflection();
            _listenersAttached = true;

            if (_fiFingerUpEvent != null)
            {
                try
                {
                    Delegate existing = _fiFingerUpEvent.GetValue(null) as Delegate;
                    if (object.ReferenceEquals(existing, null))
                    {
                        _fiFingerUpEvent.SetValue(null, _onUpDelegate);
                    }
                    else
                    {
                        Delegate[] list = existing.GetInvocationList();
                        bool alreadyHead = list.Length > 0 && SameHandler(list[0], _onUpDelegate);
                        if (!alreadyHead)
                        {
                            Delegate cleaned = RemoveExactDelegate(existing, _onUpDelegate);
                            Delegate combined = !object.ReferenceEquals(cleaned, null)
                                ? Delegate.Combine(_onUpDelegate, cleaned)
                                : _onUpDelegate;
                            _fiFingerUpEvent.SetValue(null, combined);
                        }
                    }
                }
                catch { }
            }

            if (_fiFingerMoveEvent != null)
            {
                try
                {
                    Delegate existing = _fiFingerMoveEvent.GetValue(null) as Delegate;
                    if (object.ReferenceEquals(existing, null))
                    {
                        _fiFingerMoveEvent.SetValue(null, _onMoveDelegate);
                    }
                    else
                    {
                        Delegate[] list = existing.GetInvocationList();
                        int last = list.Length - 1;
                        bool alreadyTail = last >= 0 && SameHandler(list[last], _onMoveDelegate);
                        if (!alreadyTail)
                        {
                            Delegate cleaned = RemoveExactDelegate(existing, _onMoveDelegate);
                            Delegate combined = !object.ReferenceEquals(cleaned, null)
                                ? Delegate.Combine(cleaned, _onMoveDelegate)
                                : _onMoveDelegate;
                            _fiFingerMoveEvent.SetValue(null, combined);
                        }
                    }
                }
                catch { }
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
            if (object.ReferenceEquals(chain, null)) return null;
            Delegate[] list = chain.GetInvocationList();
            Delegate result = null;
            for (int i = 0; i < list.Length; i++)
            {
                Delegate item = list[i];
                if (SameHandler(item, target)) continue;
                result = object.ReferenceEquals(result, null) ? item : Delegate.Combine(result, item);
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
                if (object.ReferenceEquals(chain, null)) return;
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
                            if (SameHandler(list[j], cur))
                            {
                                dup = true;
                                changed = true;
                                break;
                            }
                        }
                    }
                    if (!dup)
                    {
                        result = object.ReferenceEquals(result, null) ? cur : Delegate.Combine(result, cur);
                    }
                }
                if (changed)
                {
                    fi.SetValue(null, result);
                }
            }
            catch { }
        }
    }
}
