using System;
using System.Reflection;
using System.Collections.Generic;
using Moba.Skill;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Task G1 (v18): Production-grade 90 FPS / 120 FPS High Refresh Rate Support.
    /// - Keeps 60 FPS as default (PrefHighFpsCapKey = 0 -> delegates to WemobaGraphicsQuality).
    /// - Supports real-time 60 / 90 / 120 FPS switching in both Lobby Settings (SystemSetingsCtrl)
    ///   and In-Battle Settings (PVPSetingsCtrl) with PlayerPrefs persistence.
    /// - Negotiates Android high refresh rate via raw JNI on the UI thread:
    ///     * API 23+: WindowManager.LayoutParams.preferredDisplayModeId + preferredRefreshRate
    ///     * API 21-22: WindowManager.LayoutParams.preferredRefreshRate fallback
    ///     * API 30 / 31+: Surface.setFrameRate(float, int[, int]) on Unity SurfaceView
    /// - Provides frame-rate-independent BattleCamera smoothing factor so 90/120 FPS matches 60 FPS feel.
    /// - Strictly Unity 4.6.7p3 / Mono 2.0 compliant:
    ///     * Zero new MonoBehaviour subclasses, zero OnGUI, zero generic MethodSpec, zero Delegate.op_Equality,
    ///       zero Debug.Log* calls on Android UI thread, zero JNI local reference leaks.
    /// </summary>
    public static class WemobaHighRefreshRate
    {
        private struct ArrowPose
        {
            internal int Flow;
            internal Vector3 Start, Target, Position;
            internal float Progress;
        }

        // Swap only the live arrows between render frames. Never retain a pooled
        // effect transform, and never feed a displayed position back to a node.
        private static Dictionary<ItemArrowActor, ArrowPose> previousArrows = new Dictionary<ItemArrowActor, ArrowPose>();
        private static Dictionary<ItemArrowActor, ArrowPose> currentArrows = new Dictionary<ItemArrowActor, ArrowPose>();
        private static readonly List<LineEffect> lines = new List<LineEffect>();

        internal static void ResetArrows()
        {
            previousArrows.Clear();
            currentArrows.Clear();
            lines.Clear();
        }

        internal static void RenderArrows(SkillFlowMgr mgr, bool behind)
        {
            if (mgr == null) return;
            float advance = behind ? 1f : Mathf.Clamp01(Time.deltaTime * 15f);
            for (int i = 0; i < mgr.playingFlow.Count; ++i)
            {
                SkillFlow flow = mgr.playingFlow[i];
                if (flow.state != SkillFlowState.Running) continue;
                for (int j = 0; j < flow.runningNode.Count; ++j)
                {
                    SkillNode node = flow.runningNode[j];
                    if (node.bIsEnd || node.CurrState != NodeState.Running) continue;
                    LineEffect line = node as LineEffect;
                    if (line != null && line.mEndPoint is LineEffect.ArrowPoint)
                        lines.Add(line);
                    CreateFlyArrow fly = node as CreateFlyArrow;
                    FlyBackArrow back = node as FlyBackArrow;
                    if (fly == null && back == null) continue;
                    ItemArrowActor arrow = fly != null ? fly.mArrowActor : back.mArrowActor;
                    if (arrow == null) continue;
                    GameObject effect = fly != null ? fly.mEffectObj : back.mEffectObj;
                    Vector3 target = (fly != null ? fly.mPos : back._Pos).ToFloat();
                    ArrowPose pose;
                    if (!previousArrows.TryGetValue(arrow, out pose) || pose.Flow != flow.iGuid)
                    {
                        Vector3 start = arrow.mStart.ToFloat();
                        pose = new ArrowPose { Flow = flow.iGuid, Start = start, Position = start, Target = start, Progress = 1f };
                    }
                    if (target != pose.Target)
                    {
                        pose.Start = pose.Position;
                        pose.Target = target;
                        // A new sample overtook the previous render segment.
                        pose.Progress = pose.Progress + advance < 1f ? 1f : 0f;
                    }
                    pose.Progress = Mathf.Clamp01(pose.Progress + advance);
                    pose.Position = Vector3.Lerp(pose.Start, pose.Target, pose.Progress);
                    currentArrows[arrow] = pose;
                    if (effect != null) effect.transform.position = pose.Position;
                }
            }
            // SyncLineEffect reads the logical ArrowPoint. Stop overriding it as
            // soon as HD_ChangeDest switches the endpoint to a victim's bone.
            for (int i = 0; i < lines.Count; ++i)
            {
                LineEffect line = lines[i];
                ArrowPose pose;
                if (line.mEffectTrans == null ||
                    !currentArrows.TryGetValue(((LineEffect.ArrowPoint)line.mEndPoint).mArrow, out pose)) continue;
                if (line.mUseNewChainCtrl)
                {
                    for (int j = 0; j < line.mChains.Length; ++j) line.mChains[j].endPos = pose.Position;
                }
                else if (line.mGrowNowTime >= line.mGrowMaxTime && line.mLength > 0f)
                {
                    Vector3 dir = pose.Position - line.mEffectTrans.position;
                    line.mEffectTrans.localScale = new Vector3(1f, 1f, dir.magnitude / line.mLength);
                    if (dir.sqrMagnitude > .000001f) line.mEffectTrans.rotation = Quaternion.LookRotation(dir);
                }
            }
            lines.Clear();
            Dictionary<ItemArrowActor, ArrowPose> scratch = previousArrows;
            previousArrows = currentArrows;
            currentArrows = scratch;
            currentArrows.Clear();
        }

        private const string PrefHighFpsCapKey = "Wemoba_HighFpsCap_v1";

        private static bool _loaded = false;
        private static int _highFpsCap = 0; // 0 = follow native FrameRate setting (default 60), 90, 120

        // Android JNI state (written/read safely; float/int reads are atomic)
        private static volatile float _detectedMaxRefreshHz = 0f;
        // Submission is not proof of physical refresh. API 30+ needs both votes.
        private static volatile int _submittedFps = -1;
        private static volatile int _lastRequestedFps = -1;
        private static int _refreshRetries;
        private static float _lastApplyRealtime = -999f;
        private static float _nextDisplayCheck;
        private static bool _reapplyAfterTransition;

        private static MethodInfo _closedGetStaticAndroidObj = null;
        private static readonly jvalue[] NoArgs = new jvalue[0];

        internal delegate void AndroidUiWork(IntPtr activity, int targetFps);

        // Run may execute inline before Call returns. Only the winner owns the reference.
        private sealed class AndroidUiTask
        {
            private IntPtr activityGlobalRef;
            private readonly AndroidUiWork work;
            private readonly int targetFps;

            public AndroidUiTask(IntPtr activity, AndroidUiWork action, int fps)
            {
                work = action;
                targetFps = fps;
                activityGlobalRef = AndroidJNI.NewGlobalRef(activity);
            }

            public bool HasActivity { get { return activityGlobalRef != IntPtr.Zero; } }

            private IntPtr TakeActivity()
            {
                lock (this)
                {
                    IntPtr result = activityGlobalRef;
                    activityGlobalRef = IntPtr.Zero;
                    return result;
                }
            }

            public void Cancel()
            {
                IntPtr act = TakeActivity();
                if (act != IntPtr.Zero) AndroidJNI.DeleteGlobalRef(act);
            }

            public void Run()
            {
                IntPtr act = TakeActivity();
                if (act == IntPtr.Zero) return;
                // A queued task can outlive the focus state at dispatch.
                try { if (!WindowChangesDeferred) work(act, targetFps); }
                finally { AndroidJNI.DeleteGlobalRef(act); }
            }
        }

        // UI widgets & cached NGUI assets
        private static Texture2D _whiteTex = null;
        private static Font _cachedTtfFont = null;
        private static UIFont _cachedUiFont = null;
        private static SystemSetingsCtrl _lastSystemSettingsCtrl = null;
        private static UILabel _pvpHighFpsLabel = null;

        private static int SanitizeHighFpsCap(int val)
        {
            if (val == 90 || val == 120)
            {
                return val;
            }
            return 0;
        }

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                int raw = PlayerPrefs.GetInt(PrefHighFpsCapKey, 0);
                _highFpsCap = SanitizeHighFpsCap(raw);
            }
            catch
            {
                _highFpsCap = 0;
            }
        }

        /// <summary>
        /// Returns 90 or 120 when high refresh rate override is active; otherwise 0 (follow native 20..60 setting).
        /// </summary>
        public static int GetHighFpsCap()
        {
            EnsureLoaded();
            return _highFpsCap;
        }

        /// <summary>
        /// Returns the maximum display refresh rate detected from Android Display.getSupportedModes() / getRefreshRate(),
        /// or 0f if not yet queried or running on non-Android platforms.
        /// </summary>
        public static float GetDetectedMaxDisplayRefreshRate()
        {
            return _detectedMaxRefreshHz;
        }

        public static void SetHighFpsCap(int cap)
        {
            EnsureLoaded();
            int clean = SanitizeHighFpsCap(cap);
            _highFpsCap = clean;
            try
            {
                PlayerPrefs.SetInt(PrefHighFpsCapKey, clean);
                PlayerPrefs.Save();
            }
            catch
            {
            }

            LanHooks.ApplyDisplaySettings(true);
            RefreshAllLabels();
        }

        /// <summary>
        /// Called by WemobaGraphicsQuality.SetFrameRateSetting when the player explicitly selects
        /// a native 20/30/40/50/60 FPS toggle so the 90/120 override does not shadow their choice.
        /// </summary>
        public static void ClearHighFpsOverrideSilently()
        {
            EnsureLoaded();
            if (_highFpsCap != 0)
            {
                _highFpsCap = 0;
                try
                {
                    PlayerPrefs.SetInt(PrefHighFpsCapKey, 0);
                }
                catch
                {
                }
            }
            RefreshAllLabels();
        }

        /// <summary>
        /// Cycles high refresh rate mode: 60 (or <=60) -> 90 -> 120 -> 60.
        /// </summary>
        public static void CycleHighFpsMode()
        {
            EnsureLoaded();
            if (_highFpsCap == 0)
            {
                SetHighFpsCap(90);
            }
            else if (_highFpsCap == 90)
            {
                SetHighFpsCap(120);
            }
            else
            {
                // Returning from 120 -> 60: clear override and ensure native setting is 60fps
                // so the cycle is consistently 60 -> 90 -> 120 -> 60.
                _highFpsCap = 0;
                try
                {
                    PlayerPrefs.SetInt(PrefHighFpsCapKey, 0);
                    PlayerPrefs.Save();
                }
                catch
                {
                }
                if (WemobaGraphicsQuality.GetFrameRateSetting() != SystemSetingsConstant.FrameRateType.eFrame60)
                {
                    WemobaGraphicsQuality.SetFrameRateSetting(SystemSetingsConstant.FrameRateType.eFrame60);
                }
                else
                {
                    LanHooks.ApplyDisplaySettings(true);
                }
                RefreshAllLabels();
            }
        }

        // ==================== Frame-Rate-Independent Camera Smoothing ====================

        /// <summary>
        /// Converts a 60fps-calibrated per-frame Lerp factor (BattleCamera.UpdateBufferedPos)
        /// into a frame-rate-independent factor: 1 - (1 - origPercent)^(dt * 60).
        /// Preserves identical exponential camera tracking speed at 60 / 90 / 120 FPS.
        /// </summary>
        public static float ComputeCameraSmoothLerpFactor(float origPercent)
        {
            if (origPercent <= 0f || origPercent >= 1f)
            {
                return origPercent;
            }
            float dt = Time.deltaTime;
            if (dt <= 0f)
            {
                return origPercent;
            }
            if (dt > 0.25f)
            {
                dt = 0.25f;
            }
            float adjusted = 1f - Mathf.Pow(1f - origPercent, dt * 60f);
            if (adjusted < 0f) return 0f;
            if (adjusted > 1f) return 1f;
            return adjusted;
        }

        // ==================== Android JNI High Refresh Rate Negotiation ====================

        // Only the Unity thread reads NGUI/keyboard state. JNI tasks read the
        // published flag and still release their activity reference when skipped.
        internal static volatile bool WindowChangesDeferred;

        private static bool AndroidInputActive()
        {
            return Application.platform == RuntimePlatform.Android &&
                (WemobaBattleChatGuard.IsInputActive || UICamera.inputHasFocus || TouchScreenKeyboard.visible);
        }

        internal static bool DeferWindowChangesForInput()
        {
            // Keep focus/resume callbacks from consuming the debounce interval
            // between deselection and the first tick that can replay both requests.
            if (!WindowChangesDeferred && AndroidInputActive()) WindowChangesDeferred = true;
            return WindowChangesDeferred;
        }

        private const string HeroLoaded = "UI_AwardHeroMgr_HeroLoaded";
        private static Delegate _modelListeners;
        private static UIHeroModelCtrl _dragModel;
        private static GameObject _dragHero;
        private static UnityEngine.Object[] _previews;
        private static GameObject[] _checkedHeroes;
        private static UIPanel[] _panels = new UIPanel[0];
        private static UICamera.MouseOrTouch _pointer;
        private static float _lastX, _extremeX;
        private static int _direction, _reversals;

        private static void BindHeroPreviews()
        {
            _previews = UnityEngine.Object.FindObjectsOfType(typeof(UIHeroModelCtrl));
            _checkedHeroes = new GameObject[_previews.Length];
            for (int i = 0; i < _previews.Length; ++i)
            {
                UIHeroModelCtrl model = (UIHeroModelCtrl)_previews[i];
                CheckPreview(model, i);
                if (model.rect == null) continue;
                UIEventListener listener = UIEventListener.Get(model.rect.gameObject);
                if (listener.onPress == null || !object.ReferenceEquals(listener.onPress.Target, model) ||
                    listener.onClick == null || !object.ReferenceEquals(listener.onClick.Target, model)) continue;
                model.CancelInvoke("HeroRadian");
                listener.onPress = PressHero;
            }
        }

        private static void CheckPreview(UIHeroModelCtrl model, int index)
        {
            if (model == null || model.heroSkin != 10731 || model.m_Hero == null ||
                model.m_Animation == null || _checkedHeroes[index] == model.m_Hero) return;
            WemobaHiddenSkinsAndAudio.RepairQueenPreview(model);
            _checkedHeroes[index] = model.m_Hero;
        }

        private static void EndHeroDrag()
        {
            _pointer = null;
            _dragModel = null;
            _dragHero = null;
            _direction = _reversals = 0;
        }

        private static void PressHero(GameObject go, bool down)
        {
            UICamera.MouseOrTouch touch = UICamera.currentTouch;
            if (!down)
            {
                if (_pointer == touch)
                {
                    RotateHero();
                    EndHeroDrag();
                }
                return;
            }
            if (touch == null || _pointer != null) return;
            UIEventListener.VoidDelegate click = UIEventListener.Get(go).onClick;
            UIHeroModelCtrl model = click == null ? null : click.Target as UIHeroModelCtrl;
            if (model == null || model.heroBody == null || model.m_Hero == null) return;
            _dragHero = model.m_Hero;
            _dragModel = model;
            _pointer = touch;
            _lastX = _extremeX = touch.pos.x;
            _direction = _reversals = 0;
        }

        private static void RotateHero()
        {
            if (_pointer == null) return;
            if (_dragModel == null || _dragHero == null || _dragModel.m_Hero != _dragHero ||
                _dragModel.rect == null || _dragModel.heroBody == null ||
                !_dragModel.gameObject.activeInHierarchy || _pointer.pressed != _dragModel.rect.gameObject)
            {
                EndHeroDrag();
                return;
            }
            float x = _pointer.pos.x;
            if (x == _lastX) return;
            _dragModel.heroBody.transform.Rotate(Vector3.up, (_lastX - x) * 0.5f);
            _lastX = x;

            // Count turns only after moving 8 px away from the last extremum.
            float travel = x - _extremeX;
            if (travel * _direction <= 0f)
            {
                if (Mathf.Abs(travel) < 8f) return;
                if (_direction != 0 && ++_reversals > 5)
                {
                    _reversals = 0;
                    _dragModel.ShowHerostun();
                }
                _direction = travel > 0f ? 1 : -1;
            }
            _extremeX = x;
        }

        private static void TickHeroPreviews()
        {
            // Both sync and async loaders broadcast this event. Messenger.Cleanup clears it on scene changes.
            Delegate listeners;
            if (!Messenger.eventTable.TryGetValue(HeroLoaded, out listeners) ||
                !object.ReferenceEquals(listeners, _modelListeners))
            {
                Messenger.RemoveListener(HeroLoaded, BindHeroPreviews);
                Messenger.AddListener(HeroLoaded, BindHeroPreviews);
                _modelListeners = Messenger.eventTable[HeroLoaded];
                _previews = null;
            }
            // LoadHero yields with the new instance inactive before ChangeAct and its delayed broadcast.
            // Discover new UI panels on activation, then compare only the tracked model references.
            if (BattleUitls.CurrentBattle == null)
            {
                int count = UIPanel.list.size;
                bool changed = _previews == null || _panels.Length != count;
                if (_panels.Length != count) _panels = new UIPanel[count];
                for (int i = 0; i < count; ++i)
                {
                    UIPanel panel = UIPanel.list.buffer[i];
                    if (!object.ReferenceEquals(_panels[i], panel)) changed = true;
                    _panels[i] = panel;
                }
                if (changed) BindHeroPreviews();
            }
            if (_previews != null)
                for (int i = 0; i < _previews.Length; ++i) CheckPreview((UIHeroModelCtrl)_previews[i], i);
            RotateHero();
        }

        private sealed class ScrollMomentum
        {
            internal readonly UIScrollView View;
            internal float BaseMomentum, LastApplied;

            internal ScrollMomentum(UIScrollView view)
            {
                View = view;
                BaseMomentum = LastApplied = view.momentumAmount;
            }
        }

        private static readonly System.Collections.ArrayList Scrolls = new System.Collections.ArrayList();
        private static float _scrollFps;

        private static void TrackScroll(UIScrollView view)
        {
            if (view == null) return;
            for (int i = 0; i < Scrolls.Count; ++i)
                if (object.ReferenceEquals(((ScrollMomentum)Scrolls[i]).View, view)) return;
            Scrolls.Add(new ScrollMomentum(view));
        }

        private static void TickScrollMomentum()
        {
            float dt = RealTime.deltaTime;
            if (_scrollFps == 0f) _scrollFps = Mathf.Clamp(WemobaGraphicsQuality.ResolveTargetFps(), 30f, 144f);
            else if (dt > 0f)
                _scrollFps = Mathf.Lerp(_scrollFps, Mathf.Clamp(1f / dt, 30f, 144f), 0.08f);
            float scale = _scrollFps <= 31f ? 1f : 30f / _scrollFps;

            PVPTeamPanelCtrl room = WemobaLanNativeRoomUI.ActiveTeamPanel;
            if (room != null && room.friendScrollView != null) TrackScroll(room.friendScrollView.ScrollView);
            bool down = Input.GetMouseButtonDown(0);
            for (int i = 0, count = Input.touchCount; !down && i < count; ++i)
                down = Input.GetTouch(i).phase == TouchPhase.Began;
            if (down)
            {
                GameObject hit = UICamera.hoveredObject;
                for (Transform t = hit == null ? null : hit.transform; t != null; t = t.parent)
                {
                    UIDragScrollView drag = t.GetComponent(typeof(UIDragScrollView)) as UIDragScrollView;
                    UIScrollView view = drag != null && drag.scrollView != null ? drag.scrollView :
                        t.GetComponent(typeof(UIScrollView)) as UIScrollView;
                    if (view == null) continue;
                    TrackScroll(view);
                    break;
                }
                // UICamera may update after this overlay, or hover a different finger.
                for (int i = 0; i < UIScrollView.list.size; ++i)
                    TrackScroll(UIScrollView.list.buffer[i]);
            }

            for (int i = Scrolls.Count - 1; i >= 0; --i)
            {
                ScrollMomentum entry = (ScrollMomentum)Scrolls[i];
                UIScrollView view = entry.View;
                if (view == null) { Scrolls.RemoveAt(i); continue; }
                if (!view.enabled || !view.gameObject.activeInHierarchy) continue;
                float current = view.momentumAmount;
                // Dynamic lists can supply their own tuning after the view was registered.
                if (current != entry.LastApplied) entry.BaseMomentum = entry.LastApplied = current;
                float target = entry.BaseMomentum * scale;
                if (current != target && (!view.isDragging || Mathf.Abs(current - target) > 0.25f))
                    view.momentumAmount = entry.LastApplied = target;
            }
        }

        internal static void TickDisplaySettings()
        {
            TickScrollMomentum();
            TickHeroPreviews();
            if (WindowChangesDeferred)
            {
                if (AndroidInputActive()) return;
                WindowChangesDeferred = false;
                LanHooks.ApplyDisplaySettings(true);
                LanHooks.ReassertAndroidFullscreenAndCutout(true);
                return;
            }
            if (DeferWindowChangesForInput()) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextDisplayCheck) return;
            int target = WemobaGraphicsQuality.ResolveTargetFps();
            // RefreshRateCtrl.Awake writes 60 independently of ApplySetting.
            bool changed = Application.targetFrameRate != target;
            if (changed) Application.targetFrameRate = target;
            // The old Surface can still be valid at focus/scene notification.
            ApplyAndroidDisplayRefreshRate(target, changed || _reapplyAfterTransition);
            _reapplyAfterTransition = false;
            _nextDisplayCheck = now + 1f;
        }

        public static void ApplyAndroidDisplayRefreshRate(int targetFps, bool force)
        {
            if (Application.platform != RuntimePlatform.Android) return;
            if (DeferWindowChangesForInput()) return;
            // ResolveTargetFps also handles the independent replay override.
            // A zero vote releases both our previous window and Surface requests.
            if (targetFps != 60 && targetFps != 90 && targetFps != 120)
            {
                if (_lastRequestedFps < 0 || (_lastRequestedFps == 0 && _submittedFps == 0)) return;
                targetFps = 0;
            }

            float now = Time.realtimeSinceStartup;
            if (force && targetFps != 0)
            {
                _reapplyAfterTransition = true;
                _nextDisplayCheck = now + 0.5f;
            }
            if (targetFps == _lastRequestedFps)
            {
                if (!force && (_submittedFps == targetFps || _refreshRetries >= 3)) return;
                if (now - _lastApplyRealtime < (force ? 0.05f : 3f * (1 << _refreshRetries))) return;
            }
            _refreshRetries = force || targetFps != _lastRequestedFps ? 0 : _refreshRetries + 1;
            _lastRequestedFps = targetFps;
            _lastApplyRealtime = now;
            _submittedFps = -1;
            PostAndroidUiWork(ApplyAndroidDisplayRefreshRateOnUiThread, targetFps);
        }

        internal static bool PostAndroidUiWork(AndroidUiWork work, int targetFps)
        {
            AndroidUiTask task = null;
            AndroidJavaClass unityPlayer = null;
            AndroidJavaObject activity = null;
            try
            {
                if (_closedGetStaticAndroidObj == null)
                {
                    MethodInfo getStatic = typeof(AndroidJavaObject).GetMethod("GetStatic", new Type[] { typeof(string) });
                    if (getStatic == null || !getStatic.IsGenericMethodDefinition)
                    {
                        return false;
                    }
                    _closedGetStaticAndroidObj = getStatic.MakeGenericMethod(new Type[] { typeof(AndroidJavaObject) });
                }

                unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                activity = _closedGetStaticAndroidObj.Invoke(unityPlayer, new object[] { "currentActivity" }) as AndroidJavaObject;
                if (activity == null) return false;
                IntPtr rawAct = activity.GetRawObject();
                if (rawAct == IntPtr.Zero) return false;
                task = new AndroidUiTask(rawAct, work, targetFps);
                if (!task.HasActivity || ClearPendingJniException()) return false;
                activity.Call("runOnUiThread", new object[] { new AndroidJavaRunnable(task.Run) });
                if (ClearPendingJniException()) return false;
                task = null; // Runnable now owns the reference.
                return true;
            }
            catch
            {
                ClearPendingJniException();
                return false;
            }
            finally
            {
                if (task != null)
                {
                    ClearPendingJniException();
                    task.Cancel();
                }
                if (activity != null)
                {
                    try { activity.Dispose(); } catch { }
                }
                if (unityPlayer != null)
                {
                    try { unityPlayer.Dispose(); } catch { }
                }
            }
        }

        private static bool ClearPendingJniException()
        {
            try
            {
                IntPtr ex = AndroidJNI.ExceptionOccurred();
                if (ex != IntPtr.Zero)
                {
                    AndroidJNI.ExceptionClear();
                    AndroidJNI.DeleteLocalRef(ex);
                    return true;
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        // Shared with the startup/fullscreen callback, which runs even at 20–60 fps.
        internal static bool SetShortEdges(IntPtr lpClass, IntPtr lp, ref bool changed)
        {
            const int shortEdges = 1;
            IntPtr mode = AndroidJNI.GetFieldID(lpClass, "layoutInDisplayCutoutMode", "I");
            if (ClearPendingJniException() || mode == IntPtr.Zero) return false;
            int current = AndroidJNI.GetIntField(lp, mode);
            if (ClearPendingJniException()) return false;
            if (current == shortEdges) return true;
            AndroidJNI.SetIntField(lp, mode, shortEdges);
            if (ClearPendingJniException()) return false;
            changed = true;
            return true;
        }

        /// <summary>
        /// Runs on the Android UI thread via Activity.runOnUiThread.
        /// NEVER call UnityEngine.Debug.Log* or touch Unity scene objects here.
        /// Every single local IntPtr is released via AndroidJNI.DeleteLocalRef in finally blocks.
        /// </summary>
        private static void ApplyAndroidDisplayRefreshRateOnUiThread(IntPtr act, int wantFps)
        {
            if (wantFps != _lastRequestedFps) return;
            IntPtr versionClass = IntPtr.Zero;
            IntPtr activityClass = IntPtr.Zero;
            IntPtr window = IntPtr.Zero;
            IntPtr windowClass = IntPtr.Zero;
            IntPtr lp = IntPtr.Zero;
            IntPtr lpClass = IntPtr.Zero;
            IntPtr wm = IntPtr.Zero;
            IntPtr wmClass = IntPtr.Zero;
            IntPtr display = IntPtr.Zero;
            IntPtr displayClass = IntPtr.Zero;
            IntPtr curMode = IntPtr.Zero;
            IntPtr modeClass = IntPtr.Zero;
            IntPtr modesArr = IntPtr.Zero;
            IntPtr decorView = IntPtr.Zero;
            IntPtr surfaceView = IntPtr.Zero;
            IntPtr surfaceViewClass = IntPtr.Zero;
            IntPtr viewGroupClass = IntPtr.Zero;
            IntPtr holder = IntPtr.Zero;
            IntPtr holderClass = IntPtr.Zero;
            IntPtr surface = IntPtr.Zero;
            IntPtr surfaceClass = IntPtr.Zero;

            try
            {
                // 1. Read Build.VERSION.SDK_INT
                versionClass = AndroidJNI.FindClass("android/os/Build$VERSION");
                if (versionClass == IntPtr.Zero)
                {
                    ClearPendingJniException();
                    return;
                }
                IntPtr fidSdkInt = AndroidJNI.GetStaticFieldID(versionClass, "SDK_INT", "I");
                if (fidSdkInt == IntPtr.Zero)
                {
                    ClearPendingJniException();
                    return;
                }
                int sdkInt = AndroidJNI.GetStaticIntField(versionClass, fidSdkInt);
                if (sdkInt < 21)
                {
                    return;
                }

                // 2. Get Activity Window, LayoutParams, WindowManager, Display
                activityClass = AndroidJNI.GetObjectClass(act);
                if (activityClass == IntPtr.Zero)
                {
                    ClearPendingJniException();
                    return;
                }

                IntPtr midGetWindow = AndroidJNI.GetMethodID(activityClass, "getWindow", "()Landroid/view/Window;");
                if (midGetWindow == IntPtr.Zero)
                {
                    ClearPendingJniException();
                    return;
                }
                window = AndroidJNI.CallObjectMethod(act, midGetWindow, NoArgs);
                ClearPendingJniException();
                if (window == IntPtr.Zero)
                {
                    return;
                }

                windowClass = AndroidJNI.GetObjectClass(window);
                if (windowClass == IntPtr.Zero)
                {
                    ClearPendingJniException();
                    return;
                }

                IntPtr midGetAttributes = AndroidJNI.GetMethodID(windowClass, "getAttributes", "()Landroid/view/WindowManager$LayoutParams;");
                IntPtr midSetAttributes = AndroidJNI.GetMethodID(windowClass, "setAttributes", "(Landroid/view/WindowManager$LayoutParams;)V");
                if (midGetAttributes != IntPtr.Zero && midSetAttributes != IntPtr.Zero)
                {
                    lp = AndroidJNI.CallObjectMethod(window, midGetAttributes, NoArgs);
                    ClearPendingJniException();
                }

                IntPtr midGetWm = AndroidJNI.GetMethodID(activityClass, "getWindowManager", "()Landroid/view/WindowManager;");
                if (midGetWm != IntPtr.Zero)
                {
                    wm = AndroidJNI.CallObjectMethod(act, midGetWm, NoArgs);
                    ClearPendingJniException();
                }

                if (wm != IntPtr.Zero)
                {
                    wmClass = AndroidJNI.GetObjectClass(wm);
                    if (wmClass != IntPtr.Zero)
                    {
                        IntPtr midGetDefaultDisplay = AndroidJNI.GetMethodID(wmClass, "getDefaultDisplay", "()Landroid/view/Display;");
                        if (midGetDefaultDisplay != IntPtr.Zero)
                        {
                            display = AndroidJNI.CallObjectMethod(wm, midGetDefaultDisplay, NoArgs);
                            ClearPendingJniException();
                        }
                    }
                }

                bool windowSubmitted = false;
                bool surfaceSubmitted = sdkInt < 30;
                // 3. Display.Mode selection (API 23+) & preferredRefreshRate fallback (API 21+)
                if (lp != IntPtr.Zero && midSetAttributes != IntPtr.Zero)
                {
                    lpClass = AndroidJNI.GetObjectClass(lp);
                    if (lpClass != IntPtr.Zero)
                    {
                        int bestModeId = 0;
                        float bestRate = (float)wantFps;
                        float maxHz = 0f;

                        if (wantFps > 0 && display != IntPtr.Zero)
                        {
                            displayClass = AndroidJNI.GetObjectClass(display);
                            if (displayClass != IntPtr.Zero)
                            {
                                // getRefreshRate alone describes the active mode, never the maximum.
                                if (sdkInt >= 23)
                                {
                                    IntPtr midGetMode = AndroidJNI.GetMethodID(displayClass, "getMode", "()Landroid/view/Display$Mode;");
                                    IntPtr midGetSupportedModes = AndroidJNI.GetMethodID(displayClass, "getSupportedModes", "()[Landroid/view/Display$Mode;");
                                    modeClass = AndroidJNI.FindClass("android/view/Display$Mode");
                                    ClearPendingJniException();

                                    if (midGetMode != IntPtr.Zero && midGetSupportedModes != IntPtr.Zero && modeClass != IntPtr.Zero)
                                    {
                                        IntPtr midGetW = AndroidJNI.GetMethodID(modeClass, "getPhysicalWidth", "()I");
                                        IntPtr midGetH = AndroidJNI.GetMethodID(modeClass, "getPhysicalHeight", "()I");
                                        IntPtr midGetRate = AndroidJNI.GetMethodID(modeClass, "getRefreshRate", "()F");
                                        IntPtr midGetModeId = AndroidJNI.GetMethodID(modeClass, "getModeId", "()I");
                                        ClearPendingJniException();

                                        if (midGetW != IntPtr.Zero && midGetH != IntPtr.Zero && midGetRate != IntPtr.Zero && midGetModeId != IntPtr.Zero)
                                        {
                                            int curW = 0;
                                            int curH = 0;
                                            curMode = AndroidJNI.CallObjectMethod(display, midGetMode, NoArgs);
                                            ClearPendingJniException();
                                            if (curMode != IntPtr.Zero)
                                            {
                                                curW = AndroidJNI.CallIntMethod(curMode, midGetW, NoArgs);
                                                curH = AndroidJNI.CallIntMethod(curMode, midGetH, NoArgs);
                                                    ClearPendingJniException();
                                                }

                                            modesArr = AndroidJNI.CallObjectMethod(display, midGetSupportedModes, NoArgs);
                                            ClearPendingJniException();
                                            if (modesArr != IntPtr.Zero)
                                            {
                                                int count = AndroidJNI.GetArrayLength(modesArr);
                                                int bestGeId = 0;
                                                float bestGeRate = 9999f;
                                                int highestId = 0;
                                                float highestRate = 0f;

                                                for (int i = 0; i < count; i++)
                                                {
                                                    IntPtr mObj = AndroidJNI.GetObjectArrayElement(modesArr, i);
                                                    if (mObj == IntPtr.Zero) continue;
                                                    try
                                                    {
                                                        int mw = AndroidJNI.CallIntMethod(mObj, midGetW, NoArgs);
                                                        int mh = AndroidJNI.CallIntMethod(mObj, midGetH, NoArgs);
                                                        float mr = AndroidJNI.CallFloatMethod(mObj, midGetRate, NoArgs);
                                                        int mid = AndroidJNI.CallIntMethod(mObj, midGetModeId, NoArgs);
                                                        ClearPendingJniException();

                                                        bool sameRes = curW > 0 && curH > 0 && mw == curW && mh == curH;
                                                        if (!sameRes) continue;

                                                        if (mr > maxHz) maxHz = mr;
                                                        if (mr > highestRate)
                                                        {
                                                            highestRate = mr;
                                                            highestId = mid;
                                                        }
                                                        if (mr >= ((float)wantFps - 0.5f) && mr < bestGeRate)
                                                        {
                                                            bestGeRate = mr;
                                                            bestGeId = mid;
                                                        }
                                                    }
                                                    finally
                                                    {
                                                        AndroidJNI.DeleteLocalRef(mObj);
                                                    }
                                                }

                                                if (bestGeId != 0)
                                                {
                                                    bestModeId = bestGeId;
                                                    bestRate = bestGeRate;
                                                }
                                                // A filtered LTPO mode list can expose only 60 Hz.
                                                // Leave the mode unconstrained and retain the high rate vote.
                                                else if (highestRate > 60.5f)
                                                {
                                                    bestModeId = highestId;
                                                    bestRate = highestRate;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (wantFps > 0) _detectedMaxRefreshHz = maxHz;

                        if (WindowChangesDeferred) return;
                        bool lpChanged = false;
                        bool ok = sdkInt < 28 || SetShortEdges(lpClass, lp, ref lpChanged);
                        if (sdkInt >= 23)
                        {
                            IntPtr modeId = AndroidJNI.GetFieldID(lpClass, "preferredDisplayModeId", "I");
                            if (ClearPendingJniException() || modeId == IntPtr.Zero) ok = false;
                            else
                            {
                                int current = AndroidJNI.GetIntField(lp, modeId);
                                if (ClearPendingJniException()) ok = false;
                                else if (current != bestModeId)
                                {
                                    AndroidJNI.SetIntField(lp, modeId, bestModeId);
                                    if (ClearPendingJniException()) ok = false;
                                    else lpChanged = true;
                                }
                            }
                        }
                        IntPtr rate = AndroidJNI.GetFieldID(lpClass, "preferredRefreshRate", "F");
                        if (ClearPendingJniException() || rate == IntPtr.Zero) ok = false;
                        else
                        {
                            float current = AndroidJNI.GetFloatField(lp, rate);
                            if (ClearPendingJniException()) ok = false;
                            else if (Math.Abs(current - bestRate) > 0.01f)
                            {
                                AndroidJNI.SetFloatField(lp, rate, bestRate);
                                if (ClearPendingJniException()) ok = false;
                                else lpChanged = true;
                            }
                        }
                        if (lpChanged)
                        {
                            jvalue[] setAttrArgs = new jvalue[1];
                            setAttrArgs[0].l = lp;
                            AndroidJNI.CallVoidMethod(window, midSetAttributes, setAttrArgs);
                            if (ClearPendingJniException()) ok = false;
                        }
                        windowSubmitted = ok;
                    }
                }

                if (WindowChangesDeferred) return;
                // 4. API 30 / 31+ Surface.setFrameRate on Unity's SurfaceView
                if (sdkInt >= 30)
                {
                    IntPtr midGetDecorView = AndroidJNI.GetMethodID(windowClass, "getDecorView", "()Landroid/view/View;");
                    ClearPendingJniException();
                    if (midGetDecorView != IntPtr.Zero)
                    {
                        decorView = AndroidJNI.CallObjectMethod(window, midGetDecorView, NoArgs);
                        ClearPendingJniException();
                    }

                    if (decorView != IntPtr.Zero)
                    {
                        surfaceViewClass = AndroidJNI.FindClass("android/view/SurfaceView");
                        viewGroupClass = AndroidJNI.FindClass("android/view/ViewGroup");
                        ClearPendingJniException();

                        if (surfaceViewClass != IntPtr.Zero && viewGroupClass != IntPtr.Zero)
                        {
                            IntPtr midGetChildCount = AndroidJNI.GetMethodID(viewGroupClass, "getChildCount", "()I");
                            IntPtr midGetChildAt = AndroidJNI.GetMethodID(viewGroupClass, "getChildAt", "(I)Landroid/view/View;");
                            ClearPendingJniException();

                            if (midGetChildCount != IntPtr.Zero && midGetChildAt != IntPtr.Zero)
                            {
                                surfaceView = FindFirstSurfaceView(
                                    decorView, surfaceViewClass, viewGroupClass,
                                    midGetChildCount, midGetChildAt, 0);
                            }
                        }
                    }

                    if (surfaceView != IntPtr.Zero)
                    {
                        IntPtr midGetHolder = AndroidJNI.GetMethodID(surfaceViewClass, "getHolder", "()Landroid/view/SurfaceHolder;");
                        ClearPendingJniException();
                        if (midGetHolder != IntPtr.Zero)
                        {
                            holder = AndroidJNI.CallObjectMethod(surfaceView, midGetHolder, NoArgs);
                            ClearPendingJniException();
                        }
                    }

                    if (holder != IntPtr.Zero)
                    {
                        holderClass = AndroidJNI.GetObjectClass(holder);
                        if (holderClass != IntPtr.Zero)
                        {
                            IntPtr midGetSurface = AndroidJNI.GetMethodID(holderClass, "getSurface", "()Landroid/view/Surface;");
                            ClearPendingJniException();
                            if (midGetSurface != IntPtr.Zero)
                            {
                                surface = AndroidJNI.CallObjectMethod(holder, midGetSurface, NoArgs);
                                ClearPendingJniException();
                            }
                        }
                    }

                    if (surface != IntPtr.Zero)
                    {
                        surfaceClass = AndroidJNI.GetObjectClass(surface);
                        if (surfaceClass != IntPtr.Zero)
                        {
                            IntPtr midIsValid = AndroidJNI.GetMethodID(surfaceClass, "isValid", "()Z");
                            if (ClearPendingJniException() || midIsValid == IntPtr.Zero) return;
                            bool valid = AndroidJNI.CallBooleanMethod(surface, midIsValid, NoArgs);
                            if (ClearPendingJniException() || !valid) return;

                            // Games use DEFAULT compatibility (0) for variable frame rates.
                            // API 31 permits non-seamless changes for LTPO panels.
                            bool strategy = sdkInt >= 31;
                            IntPtr setRate = AndroidJNI.GetMethodID(surfaceClass, "setFrameRate", strategy ? "(FII)V" : "(FI)V");
                            if (ClearPendingJniException() || setRate == IntPtr.Zero) return;
                            jvalue[] args = new jvalue[strategy ? 3 : 2];
                            // Keep the content vote at 90 even when bestGeRate is 120.
                            args[0].f = (float)wantFps;
                            args[1].i = 0;
                            if (strategy) args[2].i = 1; // CHANGE_FRAME_RATE_ALWAYS
                            AndroidJNI.CallVoidMethod(surface, setRate, args);
                            surfaceSubmitted = !ClearPendingJniException();
                        }
                    }
                }
                if (windowSubmitted && surfaceSubmitted && wantFps == _lastRequestedFps)
                    _submittedFps = wantFps;
            }
            catch
            {
                ClearPendingJniException();
            }
            finally
            {
                if (surfaceClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(surfaceClass);
                if (surface != IntPtr.Zero) AndroidJNI.DeleteLocalRef(surface);
                if (holderClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(holderClass);
                if (holder != IntPtr.Zero) AndroidJNI.DeleteLocalRef(holder);
                if (surfaceView != IntPtr.Zero && surfaceView != decorView) AndroidJNI.DeleteLocalRef(surfaceView);
                if (viewGroupClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(viewGroupClass);
                if (surfaceViewClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(surfaceViewClass);
                if (decorView != IntPtr.Zero) AndroidJNI.DeleteLocalRef(decorView);
                if (modesArr != IntPtr.Zero) AndroidJNI.DeleteLocalRef(modesArr);
                if (modeClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(modeClass);
                if (curMode != IntPtr.Zero) AndroidJNI.DeleteLocalRef(curMode);
                if (displayClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(displayClass);
                if (display != IntPtr.Zero) AndroidJNI.DeleteLocalRef(display);
                if (wmClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(wmClass);
                if (wm != IntPtr.Zero) AndroidJNI.DeleteLocalRef(wm);
                if (lpClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(lpClass);
                if (lp != IntPtr.Zero) AndroidJNI.DeleteLocalRef(lp);
                if (windowClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(windowClass);
                if (window != IntPtr.Zero) AndroidJNI.DeleteLocalRef(window);
                if (activityClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(activityClass);
                if (versionClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(versionClass);
            }
        }

        private static IntPtr FindFirstSurfaceView(
            IntPtr view, IntPtr surfaceViewClass, IntPtr viewGroupClass,
            IntPtr midGetChildCount, IntPtr midGetChildAt, int depth)
        {
            if (view == IntPtr.Zero || depth > 16)
            {
                return IntPtr.Zero;
            }
            if (AndroidJNI.IsInstanceOf(view, surfaceViewClass))
            {
                return view;
            }
            if (!AndroidJNI.IsInstanceOf(view, viewGroupClass))
            {
                return IntPtr.Zero;
            }

            int childCount = AndroidJNI.CallIntMethod(view, midGetChildCount, NoArgs);
            ClearPendingJniException();
            jvalue[] idxArg = new jvalue[1];

            for (int i = 0; i < childCount; i++)
            {
                idxArg[0].i = i;
                IntPtr child = AndroidJNI.CallObjectMethod(view, midGetChildAt, idxArg);
                ClearPendingJniException();
                if (child == IntPtr.Zero) continue;

                if (AndroidJNI.IsInstanceOf(child, surfaceViewClass))
                {
                    // Caller owns and releases this local ref.
                    return child;
                }

                IntPtr found = IntPtr.Zero;
                try
                {
                    found = FindFirstSurfaceView(
                        child, surfaceViewClass, viewGroupClass,
                        midGetChildCount, midGetChildAt, depth + 1);
                }
                finally
                {
                    // Release intermediate child ref (never delete if found == child).
                    if (found != child)
                    {
                        AndroidJNI.DeleteLocalRef(child);
                    }
                }

                if (found != IntPtr.Zero)
                {
                    return found;
                }
            }

            return IntPtr.Zero;
        }

        // ==================== Lobby Settings UI (SystemSetingsCtrl) ====================

        public static void AttachToSystemSettings(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null) return;
            EnsureLoaded();
            _lastSystemSettingsCtrl = ctrl;
            try
            {
                if (ctrl.m_FrameRateToggleList != null)
                {
                    for (int i = 0; i < ctrl.m_FrameRateToggleList.Count; i++)
                    {
                        UIToggle t = ctrl.m_FrameRateToggleList[i];
                        if (t == null || t.gameObject == null) continue;

                        string nodeName = t.name;
                        float posX;
                        if (nodeName == "7") posX = -85f;
                        else if (nodeName == "2") posX = 55f;
                        else if (nodeName == "5") posX = 195f;
                        else if (nodeName == "3") posX = 335f;
                        else if (nodeName == "4") posX = 475f;
                        else continue;

                        t.gameObject.SetActive(true);
                        t.transform.localPosition = new Vector3(posX, 31f, 0f);

                        Component[] lblComps = t.gameObject.GetComponentsInChildren(typeof(UILabel), true);
                        if (lblComps != null)
                        {
                            for (int j = 0; j < lblComps.Length; j++)
                            {
                                UILabel lbl = lblComps[j] as UILabel;
                                if (lbl == null) continue;
                                if (lbl.transform.localPosition.x > 0f)
                                {
                                    lbl.gameObject.SetActive(false);
                                }
                                else
                                {
                                    if (nodeName == "3")
                                    {
                                        lbl.text = "90";
                                        lbl.width = 52;
                                        lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                                    }
                                    else if (nodeName == "4")
                                    {
                                        lbl.text = "120";
                                        lbl.width = 56;
                                        lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                                    }
                                }
                            }
                        }

                        BoxCollider col = t.gameObject.GetComponent(typeof(BoxCollider)) as BoxCollider;
                        if (col != null)
                        {
                            col.size = new Vector3(115f, 56f, 2f);
                            col.center = new Vector3(-22f, 0f, 0f);
                        }

                        if (nodeName == "3")
                        {
                            UIEventListener ev = UIEventListener.Get(t.gameObject);
                            if (ev != null) ev.onClick = new UIEventListener.VoidDelegate(OnSelectFrame90Clicked);
                        }
                        else if (nodeName == "4")
                        {
                            UIEventListener ev = UIEventListener.Get(t.gameObject);
                            if (ev != null) ev.onClick = new UIEventListener.VoidDelegate(OnSelectFrame120Clicked);
                        }
                    }
                }
                SyncSystemSettingsFrameToggles(ctrl);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHighRefreshRate] AttachToSystemSettings failed: " + ex.Message);
            }
        }

        public static void SyncSystemSettingsFrameToggles(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null || ctrl.m_FrameRateToggleList == null) return;
            EnsureLoaded();

            string targetName;
            if (_highFpsCap == 90)
            {
                targetName = "3";
            }
            else if (_highFpsCap == 120)
            {
                targetName = "4";
            }
            else
            {
                targetName = ((int)WemobaGraphicsQuality.GetFrameRateSetting()).ToString();
                if (targetName != "7" && targetName != "2" && targetName != "5")
                {
                    targetName = "5";
                }
            }

            for (int i = 0; i < ctrl.m_FrameRateToggleList.Count; i++)
            {
                UIToggle t = ctrl.m_FrameRateToggleList[i];
                if (t == null) continue;
                if (t.name != targetName)
                {
                    t.value = false;
                }
            }
            for (int i = 0; i < ctrl.m_FrameRateToggleList.Count; i++)
            {
                UIToggle t = ctrl.m_FrameRateToggleList[i];
                if (t == null) continue;
                if (t.name == targetName)
                {
                    t.value = true;
                }
            }
        }

        // ==================== In-Battle Settings UI (PVPSetingsCtrl) ====================

        public static void AttachToPvpSettings(PVPSetingsCtrl ctrl)
        {
            // FPS changing is intentionally lobby-only (SystemSetingsCtrl) to avoid mid-match display/surface instability.
            if (ctrl == null || ctrl.gameObject == null) return;
            try
            {
                Transform existing = ctrl.transform.Find("__WemobaHighFpsBar__");
                if (existing != null)
                {
                    existing.gameObject.SetActive(false);
                }
                _pvpHighFpsLabel = null;
            }
            catch
            {
            }
        }

        private static void ShowFpsSwitchToast(int effFps)
        {
            float maxHz = _detectedMaxRefreshHz;
            if (maxHz >= 30f)
            {
                ShowToast("目标帧率已设为 " + effFps + " FPS（当前分辨率最高 " + Mathf.RoundToInt(maxHz) + "Hz）");
            }
            else
            {
                ShowToast("目标帧率已设为 " + effFps + " FPS");
            }
        }

        private static void OnSelectFrame90Clicked(GameObject go)
        {
            SetHighFpsCap(90);
            ShowFpsSwitchToast(WemobaGraphicsQuality.ResolveTargetFps());
        }

        private static void OnSelectFrame120Clicked(GameObject go)
        {
            SetHighFpsCap(120);
            ShowFpsSwitchToast(WemobaGraphicsQuality.ResolveTargetFps());
        }

        private static void OnCycleHighFpsClicked(GameObject go)
        {
            CycleHighFpsMode();
            ShowFpsSwitchToast(WemobaGraphicsQuality.ResolveTargetFps());
        }

        private static string FormatPvpLabel()
        {
            EnsureLoaded();
            int effFps = (_highFpsCap == 90 || _highFpsCap == 120)
                ? _highFpsCap
                : WemobaGraphicsQuality.ResolveTargetFps();
            return "帧率:" + effFps;
        }

        public static void RefreshAllLabels()
        {
            if (_pvpHighFpsLabel != null)
            {
                _pvpHighFpsLabel.text = FormatPvpLabel();
            }
            if (_lastSystemSettingsCtrl != null &&
                _lastSystemSettingsCtrl.gameObject != null &&
                _lastSystemSettingsCtrl.gameObject.activeInHierarchy)
            {
                SyncSystemSettingsFrameToggles(_lastSystemSettingsCtrl);
            }
        }

        private static UILabel CreateButton(
            GameObject parent, string name, string text, float x, float y,
            int w, int h, Color bgColor, Color borderColor, int depth, int layer,
            UIEventListener.VoidDelegate onClick)
        {
            GameObject btn = new GameObject(name);
            btn.layer = layer;
            btn.transform.parent = parent.transform;
            btn.transform.localPosition = new Vector3(x, y, 0f);
            btn.transform.localRotation = Quaternion.identity;
            btn.transform.localScale = Vector3.one;

            CreateSolidRect(btn, "Border", w + 2, h + 2, borderColor, depth, layer);
            CreateSolidRect(btn, "Bg", w, h, bgColor, depth + 1, layer);

            BoxCollider col = btn.AddComponent(typeof(BoxCollider)) as BoxCollider;
            if (col != null)
            {
                col.size = new Vector3((float)w, (float)h, 2f);
                col.center = Vector3.zero;
            }

            UIEventListener ev = UIEventListener.Get(btn);
            if (ev != null) ev.onClick = onClick;

            GameObject lblObj = new GameObject("Label");
            lblObj.layer = layer;
            lblObj.transform.parent = btn.transform;
            lblObj.transform.localPosition = Vector3.zero;
            lblObj.transform.localRotation = Quaternion.identity;
            lblObj.transform.localScale = Vector3.one;

            UILabel lbl = lblObj.AddComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                if (_cachedTtfFont != null) lbl.trueTypeFont = _cachedTtfFont;
                else if (_cachedUiFont != null) lbl.bitmapFont = _cachedUiFont;
                lbl.fontSize = 17;
                lbl.width = w - 6;
                lbl.height = h - 4;
                lbl.color = Color.white;
                lbl.text = text;
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                lbl.alignment = NGUIText.Alignment.Center;
                lbl.depth = depth + 2;
            }
            return lbl;
        }

        private static void CreateSolidRect(GameObject parent, string name, int w, int h, Color c, int depth, int layer)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent.transform;
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UITexture tex = go.AddComponent(typeof(UITexture)) as UITexture;
            if (tex != null)
            {
                tex.mainTexture = _whiteTex;
                tex.shader = Shader.Find("Unlit/Transparent Colored");
                tex.width = w;
                tex.height = h;
                tex.color = c;
                tex.depth = depth;
            }
        }

        private static void EnsureWhiteTex()
        {
            if (_whiteTex != null) return;
            _whiteTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            _whiteTex.SetPixels(new Color[] { Color.white, Color.white, Color.white, Color.white });
            _whiteTex.Apply(false, false);
            _whiteTex.hideFlags = HideFlags.HideAndDontSave;
        }

        private static void HarvestFont(GameObject root)
        {
            if (_cachedTtfFont != null || _cachedUiFont != null || root == null) return;
            try
            {
                Component[] comps = root.GetComponentsInChildren(typeof(UILabel), true);
                if (comps != null)
                {
                    for (int i = 0; i < comps.Length; i++)
                    {
                        UILabel l = comps[i] as UILabel;
                        if (l == null) continue;
                        if (l.trueTypeFont != null) { _cachedTtfFont = l.trueTypeFont; return; }
                        if (l.bitmapFont != null && _cachedUiFont == null) _cachedUiFont = l.bitmapFont;
                    }
                }
            }
            catch
            {
            }
        }

        private static void ShowToast(string msg)
        {
            try
            {
                TipsMgr.ShowTransParentTips(msg, Color.white, new Vector3(0f, 160f, 0f), 1.6f, string.Empty);
            }
            catch
            {
            }
        }
    }
}
