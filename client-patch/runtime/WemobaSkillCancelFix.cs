using System;
using System.Reflection;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    // Native recognizers own aim, drag distance and outer cancellation.
    // This overlay only intercepts a release inside the visible cancel circle.
    public static class WemobaSkillCancelFix
    {
        // ---- 动态取消按钮视觉与命中参数 ----
        private const string PrefCancelModeKey = "Wemoba_SkillCancelMode_v1";
        internal const int CancelModeZoneOnly = 0;
        internal const int CancelModeOuterOnly = 1;
        internal const int CancelModeBoth = 2;

        private const int CancelBtnSizeNgui = 84;
        private const int CancelBtnPanelDepth = 4500;
        private const float CancelHitTolerancePx = 21f;
        private const float DragRevealThresholdPx = 12f;
        private const float CancelHoverScale = 1.045f;
        private const float NativeDefaultOutCoe = 1.5f;
        private const float DisableOuterOutCoe = 100f;
        private const int FastSwipeGraceMs = 2800; // 0.28s in BaseConfig 1/10000s units

        private static int _cancelMode = -1;

        internal static int CancelMode
        {
            get
            {
                if (_cancelMode < 0)
                {
                    int raw = PlayerPrefs.GetInt(PrefCancelModeKey, CancelModeBoth);
                    _cancelMode = (raw >= 0 && raw <= 2) ? raw : CancelModeBoth;
                }
                return _cancelMode;
            }
        }

        internal static bool ZoneCancelEnabled { get { return CancelMode != CancelModeOuterOnly; } }
        internal static bool OuterCancelEnabled { get { return CancelMode != CancelModeZoneOnly; } }

        internal static string ModeShortLabel
        {
            get
            {
                int m = CancelMode;
                if (m == CancelModeZoneOnly) return "取消:指定区";
                if (m == CancelModeOuterOnly) return "取消:拖出范围";
                return "取消:双模式";
            }
        }

        internal static string ModeLongLabel
        {
            get
            {
                int m = CancelMode;
                if (m == CancelModeZoneOnly) return "取消施法：仅拖至指定取消区（防连招误取消）";
                if (m == CancelModeOuterOnly) return "取消施法：仅原版拖出施法范围";
                return "取消施法：双模式（指定取消区 + 拖出范围）";
            }
        }

        internal static void SetCancelMode(int mode)
        {
            int next = (mode >= 0 && mode <= 2) ? mode : CancelModeBoth;
            _cancelMode = next;
            PlayerPrefs.SetInt(PrefCancelModeKey, next);
            PlayerPrefs.Save();
            ApplyCancelModeToRecognizers();
            if (!ZoneCancelEnabled && _cancelBtnVisible) HideCancelButton();
            WemobaSkillMargin.RefreshAllLabels();
            WemobaHomeBgSettingsUi.RefreshCancelModeLabel();
            string tip = next == CancelModeZoneOnly
                ? "取消施法：指定区域取消（拖至取消区取消，防连招误取消）"
                : (next == CancelModeOuterOnly
                    ? "取消施法：拖出范围取消（原版滑出施法范围取消）"
                    : "取消施法：双模式（指定区域 + 拖出范围均可取消）");
            try { TipsMgr.ShowTransParentTips(tip, Color.white, new Vector3(0f, 160f, 0f), 1.8f, string.Empty); }
            catch { }
        }

        internal static void CycleCancelMode(GameObject go)
        {
            SetCancelMode((CancelMode + 1) % 3);
        }

        internal static float GetNativeOutCoe()
        {
            // BaseConfig(242) == 15000 (1.5f) in official table; avoid generic GetGameData<T> MethodSpec.
            return NativeDefaultOutCoe;
        }

        internal static bool IsAidDragSupported(AidSkillRecocgnize aid)
        {
            if (aid == null) return false;
            SkillGestureHandle h = aid.GetHandle() as SkillGestureHandle;
            return h != null && (h.IsSuppotAid || aid.SkillID == WemobaHeroFixes.SmiteId);
        }

        internal static void EnforceTapSkillOutCoe(AidSkillRecocgnize aid)
        {
            if (aid == null) return;
            if (aid.SkillID == WemobaHeroFixes.SmiteId)
                aid.outCoe = aid.visible && OuterCancelEnabled ? GetNativeOutCoe() : DisableOuterOutCoe;
            else if (!IsAidDragSupported(aid))
                aid.outCoe = DisableOuterOutCoe;
        }

        private static void ApplyCancelModeToRecognizers()
        {
            bool outer = OuterCancelEnabled;
            float targetOutCoe = outer ? GetNativeOutCoe() : DisableOuterOutCoe;
            for (int i = 0; i < _cachedAids.Length; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid == null) continue;
                // Bug #28: Non-draggable tap skills (TargetType.Enemy / Nothing, e.g. #90 印生花)
                // still run AidSkillRecocgnize.CalcJoystickTouch on OnFingerUp; keep outCoe=100f so
                // shifted aidLightRing / thumb jitter never sets isOnSide=true and silently drops the cast.
                if (!IsAidDragSupported(aid))
                {
                    aid.outCoe = DisableOuterOutCoe;
                    continue;
                }
                aid.outCoe = targetOutCoe;
                if (outer) aid.CancelTime = FastSwipeGraceMs;
            }
        }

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
        private static FieldInfo _fiAidPlaySkill;
        private static FieldInfo _fiAidCacheChild;
        private static FieldInfo _fiAidIsFingerMoved;
        private static FieldInfo _fiAidCacheJoystickTouch;
        private static FieldInfo _fiAidCanCancelStartTime;
        private static FieldInfo _fiAidDynamicOutDist;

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
        private static float _nextPeriodicCheckTime;
        private static bool _forceRefreshPending = true;

        private static AidSkillRecocgnize[] _cachedAids = new AidSkillRecocgnize[0];
        private static SkillRecognize[] _cachedDragRecs = new SkillRecognize[0];
        private static int _lastCancelledFinger = -1;

        internal static AidSkillRecocgnize[] GetCachedAids() { return _cachedAids; }
        internal static SkillRecognize[] GetCachedDragRecs() { return _cachedDragRecs; }
        internal static bool WasLastFingerCancelled(int index) { return index >= 0 && index == _lastCancelledFinger; }

        // ---- 动态取消按钮 UI 句柄（纯静态托管，无 MonoBehaviour） ----
        private static GameObject _cancelBtnRoot;
        internal static GameObject CancelRoot
        {
            get
            {
                // Bind before the first drag, including when the editor opens immediately.
                if (_cancelBtnRoot == null)
                    EnsureCancelButtonUi(_cachedAids.Length > 0 ? _cachedAids[0] : null,
                        _cachedDragRecs.Length > 0 ? _cachedDragRecs[0] : null);
                return _cancelBtnRoot;
            }
        }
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

        private static FieldInfo _forbidField;
        private static PlaySkill _hoverSkill;
        private static UISprite _hoverRing;
        private static Material _hoverLine;
        private static Color _savedRingColor, _savedLineColor;
        private static bool _savedForbid;

        private static readonly FingerRecognizer.FingerMoveHandler _beforeMove = RestoreBeforeNative;
        private static readonly FingerRecognizer.FingerStationHandler _beforeStation = RestoreBeforeNative;
        private static readonly FingerRecognizer.FingerStationHandler _afterStation = OnStation;
        private static readonly FingerRecognizer.FingerMoveHandler _onMoveDelegate = OnGlobalFingerMove;
        private static readonly FingerRecognizer.FingerDownHandler _beforeDown = WemobaInputBuffer.OnPreFingerDown;
        private static readonly FingerRecognizer.FingerDownHandler _afterDown = WemobaInputBuffer.OnPostFingerDown;
        private static readonly FingerRecognizer.FingerUpHandler _onUpDelegate = OnGlobalFingerUp;
        private static readonly FingerRecognizer.FingerUpHandler _afterUp = WemobaInputBuffer.OnPostFingerUp;

        // Swipe handlers publish discrete rotations and offsets. SkillIndicateFolow
        // only translates them in LateUpdate. Never smooth SkillHandlerMgr.areaOffset,
        // ms_ArrowDir, joystickTouch or the final finger-up sample.
        private struct IndicatorPose
        {
            internal GameObject Ring;
            internal SkillIndicateFolow Follow;
            internal Quaternion Rotation, TargetRotation;
            internal Vector3 Offset, TargetOffset;
        }

        private static readonly IndicatorPose[] indicators = new IndicatorPose[5];
        private static int indicatorFrame = -1;

        private static void RenderIndicator(int index, GameObject ring, Transform actor, float blend)
        {
            if (ring == null || !ring.activeInHierarchy || actor == null)
            {
                indicators[index] = default(IndicatorPose);
                return;
            }
            IndicatorPose pose = indicators[index];
            Transform visual = ring.transform;
            bool first = pose.Ring != ring;
            if (first)
            {
                pose.Ring = ring;
                pose.Follow = ring.GetComponent(typeof(SkillIndicateFolow)) as SkillIndicateFolow;
                pose.Rotation = pose.TargetRotation = visual.rotation;
            }
            if (pose.Follow != null && !pose.Follow.IsShow)
            {
                indicators[index] = default(IndicatorPose);
                return;
            }
            if (index != 3)
            {
                Quaternion sample = visual.rotation;
                if (sample != pose.Rotation) pose.TargetRotation = sample;
                pose.Rotation = Quaternion.Slerp(pose.Rotation, pose.TargetRotation, blend);
                visual.rotation = pose.Rotation;
            }
            if (index >= 3 && pose.Follow != null)
            {
                Vector3 sample = pose.Follow.offset;
                if (first) pose.Offset = pose.TargetOffset = sample;
                else if (sample != pose.Offset) pose.TargetOffset = sample;
                pose.Offset = Vector3.Lerp(pose.Offset, pose.TargetOffset, blend);
                // Only SkillIndicateFolow.LateUpdate reads this presentation offset.
                pose.Follow.offset = pose.Offset;
            }
            visual.position = actor.position + (pose.Follow == null ? Vector3.zero : pose.Follow.offset);
            indicators[index] = pose;
        }

        private static void RenderIndicators()
        {
            if (indicatorFrame == Time.frameCount) return;
            indicatorFrame = Time.frameCount;
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            Transform actor = owner == null || owner.actorInfo == null || owner.actorInfo.IsDead()
                ? null : owner.actorInfo.sceneObjTransform;
            // A 12 ms time constant fills gaps between touch events at 60/90/120 Hz.
            float dt = Time.unscaledDeltaTime;
            float blend = dt / (.012f + dt);
            RenderIndicator(0, BattleIndicator.arrowSpecialDirLightRing, actor, blend);
            RenderIndicator(1, BattleIndicator.fanSpecialDirLightRing, actor, blend);
            RenderIndicator(2, BattleIndicator.rectangleLightRing1, actor, blend);
            RenderIndicator(3, BattleIndicator.circSpecialAreaLightRing, actor, blend);
            RenderIndicator(4, BattleIndicator.vrRectAreaLightRing, actor, blend);
        }

        public static void ResetMatchState()
        {
            Array.Clear(indicators, 0, indicators.Length);
            indicatorFrame = -1;
            EndSmiteDrag();
            WemobaRespawnInputFix.Reset();
            RestoreHover();
            DetachFingerListeners();
            DestroyCancelButtonUi();
            _cachedAids = new AidSkillRecocgnize[0];
            _cachedDragRecs = new SkillRecognize[0];
            _lastScreenW = 0;
            _lastScreenH = 0;
            _lastMarginKey = -1;
            _lastConjurePattern = -1;
            _lastUiMode = -1;
            _nextPeriodicCheckTime = 0f;
            _forceRefreshPending = true;
            _activeCancelFinger = -1;
            _lastCancelledFinger = -1;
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

            RenderIndicators();
            EnsureReflection();
            if (!_listenersAttached)
            {
                EnsureFingerListenersOrdered();
            }

            // 兜底：若拖动途中因死亡/切后台/弹窗打断未收到 FingerUp，自动隐藏取消按钮
            if (_cancelBtnVisible && !OwnsSkillFinger(_activeCancelFinger))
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

            if (sw != _lastScreenW || sh != _lastScreenH)
                WemobaBattleRenderGuard.RequestCheck("resize");
            _nextPeriodicCheckTime = now + 2f;

            // 保持五指山进攻信号按钮紧贴右侧商店下方，永不遮挡快捷购买第 2 格
            WemobaSkillMargin.FixMiniMapSignalAnchorForWideAndMargin(envChanged);

            // Commit the environment even if the HUD is still loading. Retry on the
            // periodic tick instead of scanning the entire scene every render frame.
            if (envChanged || NeedsRecognizerRefresh()) RefreshSkillRecognizers();
            EnsureFingerListenersOrdered();
            if (_cancelBtnRoot != null && envChanged) UpdateCancelButtonLayout(sw, sh, uiMode);
            _lastScreenW = sw;
            _lastScreenH = sh;
            _lastMarginKey = marginKey;
            _lastConjurePattern = conjurePattern;
            _lastUiMode = uiMode;
            _forceRefreshPending = false;
        }

        private static bool NeedsRecognizerRefresh()
        {
            if (_cachedAids.Length == 0 || _cachedDragRecs.Length == 0) return true;
            for (int i = 0; i < _cachedAids.Length; i++)
                if (_cachedAids[i] == null) return true;
            for (int i = 0; i < _cachedDragRecs.Length; i++)
                if (_cachedDragRecs[i] == null) return true;
            return false;
        }

        private static void RefreshSkillRecognizers()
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
                return;
            }

            int aidCount = (rawAids != null) ? rawAids.Length : 0;
            int dragCount = (rawDrags != null) ? rawDrags.Length : 0;
            if (aidCount == 0 && dragCount == 0)
            {
                return;
            }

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

            ApplyCancelModeToRecognizers();
        }

        // Fix native AidSkillRecocgnize fast-swipe bug (#30): OnFingerDown leaves _canCancelStartTime == 0f,
        // so frame-1 OnFingerStation / quick OnFingerUp computes (realtimeSinceStartup - 0) > CancelTime and
        // cancels immediately on fast online combo swipes! Stamp _canCancelStartTime before native CalcJoystickTouch.
        private static void EnsureFastSwipeGraceInitialized(int fingerIdx)
        {
            if (_fiAidCanCancelStartTime == null || fingerIdx < 0) return;
            AidSkillRecocgnize aid = FindActiveAidForFinger(fingerIdx);
            if (aid == null) return;
            try
            {
                float start = (float)_fiAidCanCancelStartTime.GetValue(aid);
                if (start <= 0f)
                {
                    _fiAidCanCancelStartTime.SetValue(aid, Time.realtimeSinceStartup);
                    if (_fiAidDynamicOutDist != null) _fiAidDynamicOutDist.SetValue(aid, 0f);
                }
            }
            catch { }
        }

        // Undo only our overlay BEFORE native movement. Native code then recomputes
        // its own red cross, line, ring and indicator for the new finger position.
        private static void RestoreBeforeNative(FingerEvent e)
        {
            if (e != null && e.Finger != null)
            {
                EnsureFastSwipeGraceInitialized(e.Finger.Index);
                if (e.Finger.Index == _activeCancelFinger)
                    RestoreHover();
            }
        }

        private static void RestoreHover()
        {
            // A destroyed FX material must not interrupt the native event chain.
            try { if (_hoverRing != null) _hoverRing.color = _savedRingColor; } catch { }
            try { if (_hoverLine != null) _hoverLine.color = _savedLineColor; } catch { }
            try { if (_hoverSkill != null) _hoverSkill.SetAIDForbid(_savedForbid); } catch { }
            _hoverRing = null;
            _hoverLine = null;
            _hoverSkill = null;
        }

        private static void OnStation(FingerEvent e)
        {
            if (_cancelBtnHover) OnGlobalFingerMove(e);
        }

        private static void OnGlobalFingerMove(FingerEvent e)
        {
            if (e == null || e.Finger == null || BattleUitls.CurrentBattle == null) return;

            int fingerIdx = e.Finger.Index;
            if (_cancelBtnVisible && fingerIdx != _activeCancelFinger) return;
            float dragDistPx = (e.Position - e.Finger.StartPosition).magnitude;

            AidSkillRecocgnize activeAid = FindActiveAidForFinger(fingerIdx);
            SkillRecognize activeDrag = (activeAid == null) ? FindActiveDragForFinger(fingerIdx) : null;
            if (activeAid == null && activeDrag == null)
            {
                if (WemobaInputBuffer.PendingSmiteZone(fingerIdx) && dragDistPx >= DragRevealThresholdPx)
                {
                    ShowCancelButton(fingerIdx);
                    SetCancelButtonHoverState(IsInCancelButtonHitZone(e.Position));
                }
                return;
            }
            if (activeAid != null && !IsAidDragSupported(activeAid)) return;

            if (!ZoneCancelEnabled)
            {
                if (_cancelBtnVisible) HideCancelButton();
                return;
            }

            bool shouldReveal = (dragDistPx >= DragRevealThresholdPx) ||
                                (activeAid != null && activeAid.visible) ||
                                (activeDrag != null && activeDrag.visible);
            if (shouldReveal)
            {
                EnsureCancelButtonUi(activeAid, activeDrag);
                ShowCancelButton(fingerIdx);
            }

            if (!_cancelBtnVisible) return;
            bool inside = IsInCancelButtonHitZone(e.Position);
            SetCancelButtonHoverState(inside);
            if (!inside) return;

            PlaySkill ps = activeAid != null ? GetAidPlaySkill(activeAid) :
                (activeDrag.skillItem == null ? null : activeDrag.skillItem.GetComponent(typeof(PlaySkill)) as PlaySkill);
            if (ps != null && _forbidField != null)
            {
                try
                {
                    _savedForbid = (bool)_forbidField.GetValue(ps);
                    _hoverSkill = ps;
                    ps.SetAIDForbid(true);
                }
                catch { }
            }
            if (activeAid != null && activeAid.aidLightRing != null)
            {
                _hoverRing = activeAid.aidLightRing.GetComponent(typeof(UISprite)) as UISprite;
                if (_hoverRing != null)
                {
                    _savedRingColor = _hoverRing.color;
                    _hoverRing.color = ColorRingRed;
                }
            }
            GameObject line = activeAid != null ? activeAid.LinkLine : activeDrag.LinkLine;
            if (line != null && line.activeSelf)
            {
                Transform flare = line.transform.Find("pub/flare 24");
                MeshRenderer mr = flare == null ? null : flare.GetComponent(typeof(MeshRenderer)) as MeshRenderer;
                _hoverLine = mr == null ? null : mr.material;
                if (_hoverLine != null)
                {
                    _savedLineColor = _hoverLine.color;
                    _hoverLine.color = Color.red;
                }
            }
            try { BattleIndicator.HideAllIndicator(); } catch { }
        }

        // NormalSkillRecoginzeHandle drops manual releases. Borrow the native position
        // sender for this release only, after the recognizer has accepted the finger.
        private static readonly SkillHandler SmitePosition = new CircSkillSpecialAreaHandle(WemobaHeroFixes.SmiteId);
        private static SkillGestureHandle _smiteGesture;
        private static SkillHandler _smiteOriginal;

        internal static void BeginSmiteDrag(SkillFingerGestureBaseUI rec)
        {
            _smiteGesture = (SkillGestureHandle)rec.GetHandle();
            _smiteOriginal = _smiteGesture.Handler;
            _smiteGesture.Handler = SmitePosition;
        }

        internal static void EndSmiteDrag()
        {
            if (_smiteGesture == null) return;
            if (_smiteGesture.Handler == SmitePosition) _smiteGesture.Handler = _smiteOriginal;
            _smiteGesture = null;
            _smiteOriginal = null;
        }

        private static void OnGlobalFingerUp(FingerEvent e)
        {
            _lastCancelledFinger = -1;
            if (e != null && e.Finger != null)
                EnsureFastSwipeGraceInitialized(e.Finger.Index);
            WemobaInputBuffer.OnPreFingerUp(e);
            if (e == null || e.Finger == null || !_cancelBtnVisible ||
                e.Finger.Index != _activeCancelFinger) return;

            int fingerIdx = e.Finger.Index;
            bool inside = IsInCancelButtonHitZone(e.Position);
            HideCancelButton();
            if (!inside || BattleUitls.CurrentBattle == null) return;
            _lastCancelledFinger = fingerIdx;

            for (int i = 0; i < _cachedAids.Length; i++)
            {
                AidSkillRecocgnize aid = _cachedAids[i];
                if (aid != null && aid.enable && aid.GestureIndex == fingerIdx) ForceCancelAidSkill(aid);
            }
            for (int i = 0; i < _cachedDragRecs.Length; i++)
            {
                SkillRecognize rec = _cachedDragRecs[i];
                if (rec != null && rec.enable && rec.GestureIndex == fingerIdx) ForceCancelDragSkill(rec);
            }
        }

        internal static void CancelEditorGestures()
        {
            HideCancelButton();
            for (int i = 0; i < _cachedAids.Length; ++i)
                if (_cachedAids[i] != null && _cachedAids[i].GestureIndex >= 0)
                    ForceCancelAidSkill(_cachedAids[i]);
            for (int i = 0; i < _cachedDragRecs.Length; ++i)
                if (_cachedDragRecs[i] != null && _cachedDragRecs[i].GestureIndex >= 0)
                    ForceCancelDragSkill(_cachedDragRecs[i]);
        }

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
            iconGo.transform.localPosition = new Vector3(0f, 10f, 0f);
            iconGo.transform.localRotation = Quaternion.identity;
            iconGo.transform.localScale = Vector3.one;

            if (pvpAtlas != null && pvpAtlas.GetSprite("jinzhi") != null)
            {
                iconSp = iconGo.AddComponent(typeof(UISprite)) as UISprite;
                if (iconSp != null)
                {
                    iconSp.atlas = pvpAtlas;
                    iconSp.spriteName = "jinzhi";
                    iconSp.width = 34;
                    iconSp.height = 34;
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
            lblGo.transform.localPosition = new Vector3(0f, -17f, 0f);
            lblGo.transform.localRotation = Quaternion.identity;
            lblGo.transform.localScale = Vector3.one;
            UILabel lbl = lblGo.AddComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                if (_cachedTtfFont != null) lbl.trueTypeFont = _cachedTtfFont;
                else if (_cachedBitmapFont != null) lbl.bitmapFont = _cachedBitmapFont;
                lbl.fontSize = 14;
                lbl.width = 66;
                lbl.height = 18;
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

            // Wuzhishan shop R-50, quick-buy R-130. Stay on the physical
            // signal column even when the skill margin shifts the HUD inward.
            // Denglong reserves the outer column for portraits, shop at R-131.
            Camera cam = ResolveUiCamera();
            Transform root = _cancelBtnRoot.transform;
            if (cam == null) return;
            if (WemobaCustomHudLayout.PlaceCancel(root)) return;
            float scale;
            root.position = cam.ScreenToWorldPoint(CancelButtonCenter(cam, root, sw, sh, uiMode, out scale));
        }

        private static Vector3 CancelButtonCenter(Camera cam, Transform root, int sw, int sh, int uiMode, out float scale)
        {
            bool lantern = uiMode == (int)SystemSetingsConstant.GamePlayUILayout.Denglong;
            Vector3 center = cam.WorldToScreenPoint(root.position);
            Vector3 edge = cam.WorldToScreenPoint(root.TransformPoint(Vector3.right * 100f));
            scale = Mathf.Abs(edge.x - center.x) / 100f;
            if (scale <= 0f) scale = sh / 640f;
            float right = lantern ? 128f * scale + sw * WemobaSkillMargin.GetBattleRightInsetRatio() : 48f * scale;
            float top = (lantern ? 202f : 144f) * scale;
            return new Vector3(sw - right, sh - top, center.z);
        }

        // A rejected press never owns a native gesture, so its cancel circle may not exist yet.
        internal static void PrepareRejectedZone(AidSkillRecocgnize aid, SkillRecognize direct)
        {
            EnsureCancelButtonUi(aid, direct);
            if (!_cancelBtnVisible) UpdateCancelButtonLayout(Screen.width, Screen.height, ReadUiModeSafe());
        }

        internal static bool IsRejectedReleaseInCancelZone(int finger, Vector2 position)
        {
            return finger == _activeCancelFinger && IsInCancelButtonHitZone(position);
        }

        internal static bool InRejectedZone(Vector2 position)
        {
            return IsInCancelButtonHitZone(position, true);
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
            RestoreHover();
            SetCancelButtonHoverState(false);
            _activeCancelFinger = -1;
            _cancelBtnVisible = false;
            if (_cancelBtnRoot != null) _cancelBtnRoot.SetActive(false);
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

        private static bool IsInCancelButtonHitZone(Vector2 screenPos, bool rejected = false)
        {
            if (_cancelBtnRoot == null || (!rejected && !_cancelBtnVisible)) return false;
            Camera uiCam = ResolveUiCamera();
            if (uiCam == null) return false;
            try
            {
                Vector3 centerScreen = uiCam.WorldToScreenPoint(_cancelBtnRoot.transform.position);
                Vector3 edge = uiCam.WorldToScreenPoint(_cancelBtnRoot.transform.TransformPoint(
                    Vector3.right * (CancelBtnSizeNgui * 0.5f)));
                float visualRadiusPx = Mathf.Abs(edge.x - centerScreen.x);
                float hitRadiusPx = visualRadiusPx + CancelHitTolerancePx * visualRadiusPx / (CancelBtnSizeNgui * 0.5f);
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

        internal static bool OwnsFlashFinger(int finger)
        {
            AidSkillRecocgnize aid = FindActiveAidForFinger(finger);
            if (aid != null) return aid.SkillID == LanHooks.FlashId;
            SkillRecognize drag = FindActiveDragForFinger(finger);
            return drag != null && drag.SkillID == LanHooks.FlashId;
        }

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

        internal static int ReadUiModeSafe()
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

            BindingFlags instanceFields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _forbidField = typeof(PlaySkill).GetField("m_bAIDForbid", instanceFields);
            Type aidType = typeof(AidSkillRecocgnize);
            _fiAidPlaySkill = aidType.GetField("playSkill", instanceFields);
            _fiAidCacheChild = aidType.GetField("cacheChild", instanceFields);
            _fiAidIsFingerMoved = aidType.GetField("isFingerMoved", instanceFields);
            _fiAidCacheJoystickTouch = aidType.GetField("cacheJoystickTouch", instanceFields);
            _fiAidCanCancelStartTime = aidType.GetField("_canCancelStartTime", instanceFields);
            _fiAidDynamicOutDist = aidType.GetField("_dynamicIncreasedOutCoreDistance", instanceFields);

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

        private static readonly Delegate[] _checkedChains = new Delegate[4];

        private static void EnsureFingerListenersOrdered()
        {
            EnsureReflection();
            _listenersAttached = true;
            CheckChain(0, _fiFingerDownEvent, _beforeDown, _afterDown);
            CheckChain(1, _fiFingerUpEvent, _onUpDelegate, _afterUp);
            CheckChain(2, _fiFingerMoveEvent, _beforeMove, _onMoveDelegate);
            CheckChain(3, _fiFingerStationEvent, _beforeStation, _afterStation);
        }

        // Combine ordering and deduplication in one pass. Cache the final immutable
        // delegate, since Awake/OnEnable may change it without changing HUD layout.
        private static void CheckChain(int index, FieldInfo field, Delegate first, Delegate last)
        {
            if (field == null) return;
            try
            {
                Delegate chain = field.GetValue(null) as Delegate;
                if (!object.ReferenceEquals(chain, null) && object.ReferenceEquals(chain, _checkedChains[index])) return;
                Delegate result = first;
                if (!object.ReferenceEquals(chain, null))
                {
                    Delegate[] list = chain.GetInvocationList();
                    for (int i = 0; i < list.Length; i++)
                    {
                        Delegate cur = list[i];
                        if (SameHandler(cur, first) || SameHandler(cur, last)) continue;
                        bool duplicate = false;
                        if (cur.Target is AidSkillRecocgnize)
                        {
                            for (int j = 0; j < i; j++)
                                if (SameHandler(cur, list[j])) { duplicate = true; break; }
                        }
                        if (!duplicate) result = Delegate.Combine(result, cur);
                    }
                }
                result = Delegate.Combine(result, last);
                if (!object.ReferenceEquals(chain, result)) field.SetValue(null, result);
                _checkedChains[index] = result;
            }
            catch { }
        }

        private static void DetachFingerListeners()
        {
            if (!_listenersAttached) return;
            _listenersAttached = false;
            Array.Clear(_checkedChains, 0, _checkedChains.Length);
            FingerRecognizer.On_FingerDownHandler -= _beforeDown;
            FingerRecognizer.On_FingerDownHandler -= _afterDown;
            FingerRecognizer.On_FingerUpHandler -= _afterUp;
            try { FingerRecognizer.On_FingerMoveHandler -= _beforeMove; } catch { }
            try { FingerRecognizer.On_FingerStationHandler -= _beforeStation; } catch { }
            try { FingerRecognizer.On_FingerStationHandler -= _afterStation; } catch { }
            try { FingerRecognizer.On_FingerMoveHandler -= _onMoveDelegate; } catch { }
            try { FingerRecognizer.On_FingerUpHandler -= _onUpDelegate; } catch { }
        }

    }
}
