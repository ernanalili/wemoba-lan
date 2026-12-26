using System;
using System.Reflection;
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
        private const string PrefHighFpsCapKey = "Wemoba_HighFpsCap_v1";

        private static bool _loaded = false;
        private static int _highFpsCap = 0; // 0 = follow native FrameRate setting (default 60), 90, 120

        // Android JNI state (written/read safely; float/int reads are atomic)
        private static float _detectedMaxRefreshHz = 0f;
        private static int _lastAppliedFps = -1;
        private static float _lastApplyRealtime = -999f;
        private static int _pendingTargetFps = 60;

        private static MethodInfo _closedGetStaticAndroidObj = null;
        private static IntPtr _cachedActivityGlobalRef = IntPtr.Zero;

        // UI widgets & cached NGUI assets
        private static Texture2D _whiteTex = null;
        private static Font _cachedTtfFont = null;
        private static UIFont _cachedUiFont = null;
        private static UILabel _sysHighFpsLabel = null;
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

            LanHooks.ApplyFrameRateAndVSync();
            ApplyAndroidDisplayRefreshRate(WemobaGraphicsQuality.ResolveTargetFps(), true);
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
                    LanHooks.ApplyFrameRateAndVSync();
                }
                ApplyAndroidDisplayRefreshRate(WemobaGraphicsQuality.ResolveTargetFps(), true);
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

        /// <summary>
        /// Requests Android display refresh rate & Surface.setFrameRate negotiation on the UI thread.
        /// Throttled to at most once every 3.0s when targetFps is unchanged (50ms debounce on force/change).
        /// Completely safe no-op on non-Android platforms or older Android SDKs.
        /// </summary>
        public static void ApplyAndroidDisplayRefreshRate(int targetFps, bool force)
        {
            if (Application.platform != RuntimePlatform.Android)
            {
                return;
            }

            if (targetFps < 20) targetFps = 20;
            if (targetFps > 120) targetFps = 120;

            float now = Time.realtimeSinceStartup;
            if (targetFps == _lastAppliedFps)
            {
                float minGap = force ? 0.05f : 3.0f;
                if ((now - _lastApplyRealtime) < minGap)
                {
                    return;
                }
            }
            _lastApplyRealtime = now;
            _lastAppliedFps = targetFps;
            _pendingTargetFps = targetFps;

            AndroidJavaClass unityPlayer = null;
            AndroidJavaObject activity = null;
            try
            {
                if (_closedGetStaticAndroidObj == null)
                {
                    MethodInfo getStatic = typeof(AndroidJavaObject).GetMethod("GetStatic", new Type[] { typeof(string) });
                    if (getStatic == null || !getStatic.IsGenericMethodDefinition)
                    {
                        return;
                    }
                    _closedGetStaticAndroidObj = getStatic.MakeGenericMethod(new Type[] { typeof(AndroidJavaObject) });
                }

                unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                activity = _closedGetStaticAndroidObj.Invoke(unityPlayer, new object[] { "currentActivity" }) as AndroidJavaObject;
                if (activity != null)
                {
                    IntPtr rawAct = activity.GetRawObject();
                    if (rawAct != IntPtr.Zero)
                    {
                        if (_cachedActivityGlobalRef == IntPtr.Zero)
                        {
                            _cachedActivityGlobalRef = AndroidJNI.NewGlobalRef(rawAct);
                        }
                        else if (!AndroidJNI.IsSameObject(_cachedActivityGlobalRef, rawAct))
                        {
                            _cachedActivityGlobalRef = AndroidJNI.NewGlobalRef(rawAct);
                        }
                        activity.Call("runOnUiThread", new object[] { new AndroidJavaRunnable(ApplyAndroidDisplayRefreshRateOnUiThread) });
                    }
                }
            }
            catch
            {
                ClearPendingJniException();
            }
            finally
            {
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

        private static void ClearPendingJniException()
        {
            try
            {
                IntPtr ex = AndroidJNI.ExceptionOccurred();
                if (ex != IntPtr.Zero)
                {
                    AndroidJNI.ExceptionClear();
                    AndroidJNI.DeleteLocalRef(ex);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Runs on the Android UI thread via Activity.runOnUiThread.
        /// NEVER call UnityEngine.Debug.Log* or touch Unity scene objects here.
        /// Every single local IntPtr is released via AndroidJNI.DeleteLocalRef in finally blocks.
        /// </summary>
        private static void ApplyAndroidDisplayRefreshRateOnUiThread()
        {
            IntPtr act = _cachedActivityGlobalRef;
            if (act == IntPtr.Zero)
            {
                return;
            }

            int wantFps = _pendingTargetFps;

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
                window = AndroidJNI.CallObjectMethod(act, midGetWindow, new jvalue[0]);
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
                    lp = AndroidJNI.CallObjectMethod(window, midGetAttributes, new jvalue[0]);
                    ClearPendingJniException();
                }

                IntPtr midGetWm = AndroidJNI.GetMethodID(activityClass, "getWindowManager", "()Landroid/view/WindowManager;");
                if (midGetWm != IntPtr.Zero)
                {
                    wm = AndroidJNI.CallObjectMethod(act, midGetWm, new jvalue[0]);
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
                            display = AndroidJNI.CallObjectMethod(wm, midGetDefaultDisplay, new jvalue[0]);
                            ClearPendingJniException();
                        }
                    }
                }

                // 3. Display.Mode selection (API 23+) & preferredRefreshRate fallback (API 21+)
                if (lp != IntPtr.Zero && midSetAttributes != IntPtr.Zero)
                {
                    lpClass = AndroidJNI.GetObjectClass(lp);
                    if (lpClass != IntPtr.Zero)
                    {
                        int bestModeId = 0;
                        float bestRate = (float)wantFps;
                        float maxHz = 0f;

                        if (display != IntPtr.Zero)
                        {
                            displayClass = AndroidJNI.GetObjectClass(display);
                            if (displayClass != IntPtr.Zero)
                            {
                                IntPtr midGetRefreshRate = AndroidJNI.GetMethodID(displayClass, "getRefreshRate", "()F");
                                if (midGetRefreshRate != IntPtr.Zero)
                                {
                                    float curHz = AndroidJNI.CallFloatMethod(display, midGetRefreshRate, new jvalue[0]);
                                    ClearPendingJniException();
                                    if (curHz > maxHz) maxHz = curHz;
                                }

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
                                            curMode = AndroidJNI.CallObjectMethod(display, midGetMode, new jvalue[0]);
                                            ClearPendingJniException();
                                            if (curMode != IntPtr.Zero)
                                            {
                                                curW = AndroidJNI.CallIntMethod(curMode, midGetW, new jvalue[0]);
                                                curH = AndroidJNI.CallIntMethod(curMode, midGetH, new jvalue[0]);
                                                float cmRate = AndroidJNI.CallFloatMethod(curMode, midGetRate, new jvalue[0]);
                                                ClearPendingJniException();
                                                if (cmRate > maxHz) maxHz = cmRate;
                                            }

                                            modesArr = AndroidJNI.CallObjectMethod(display, midGetSupportedModes, new jvalue[0]);
                                            ClearPendingJniException();
                                            if (modesArr != IntPtr.Zero)
                                            {
                                                int count = AndroidJNI.GetArrayLength(modesArr);
                                                int bestGeId = 0;
                                                float bestGeRate = 9999f;
                                                int highestId = 0;
                                                float highestRate = 0f;
                                                int bestLeId = 0;
                                                float bestLeRate = 0f;

                                                for (int i = 0; i < count; i++)
                                                {
                                                    IntPtr mObj = AndroidJNI.GetObjectArrayElement(modesArr, i);
                                                    if (mObj == IntPtr.Zero) continue;
                                                    try
                                                    {
                                                        int mw = AndroidJNI.CallIntMethod(mObj, midGetW, new jvalue[0]);
                                                        int mh = AndroidJNI.CallIntMethod(mObj, midGetH, new jvalue[0]);
                                                        float mr = AndroidJNI.CallFloatMethod(mObj, midGetRate, new jvalue[0]);
                                                        int mid = AndroidJNI.CallIntMethod(mObj, midGetModeId, new jvalue[0]);
                                                        ClearPendingJniException();

                                                        bool sameRes = (curW <= 0 || curH <= 0) || (mw == curW && mh == curH);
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
                                                        if (mr <= ((float)wantFps + 0.5f) && mr > bestLeRate)
                                                        {
                                                            bestLeRate = mr;
                                                            bestLeId = mid;
                                                        }
                                                    }
                                                    finally
                                                    {
                                                        AndroidJNI.DeleteLocalRef(mObj);
                                                    }
                                                }

                                                if (wantFps <= 60)
                                                {
                                                    if (bestLeId != 0)
                                                    {
                                                        bestModeId = bestLeId;
                                                        bestRate = bestLeRate;
                                                    }
                                                    else
                                                    {
                                                        bestModeId = 0;
                                                        bestRate = (float)wantFps;
                                                    }
                                                }
                                                else
                                                {
                                                    if (bestGeId != 0)
                                                    {
                                                        bestModeId = bestGeId;
                                                        bestRate = bestGeRate;
                                                    }
                                                    else if (highestId != 0)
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
                        }

                        if (maxHz > 0f)
                        {
                            _detectedMaxRefreshHz = maxHz;
                        }

                        bool lpChanged = false;
                        if (sdkInt >= 23)
                        {
                            IntPtr fidPrefMode = AndroidJNI.GetFieldID(lpClass, "preferredDisplayModeId", "I");
                            ClearPendingJniException();
                            if (fidPrefMode != IntPtr.Zero)
                            {
                                AndroidJNI.SetIntField(lp, fidPrefMode, bestModeId);
                                ClearPendingJniException();
                                lpChanged = true;
                            }
                        }

                        IntPtr fidPrefRate = AndroidJNI.GetFieldID(lpClass, "preferredRefreshRate", "F");
                        ClearPendingJniException();
                        if (fidPrefRate != IntPtr.Zero)
                        {
                            AndroidJNI.SetFloatField(lp, fidPrefRate, bestRate);
                            ClearPendingJniException();
                            lpChanged = true;
                        }

                        if (lpChanged)
                        {
                            jvalue[] setAttrArgs = new jvalue[1];
                            setAttrArgs[0].l = lp;
                            AndroidJNI.CallVoidMethod(window, midSetAttributes, setAttrArgs);
                            ClearPendingJniException();
                        }
                    }
                }

                // 4. API 30 / 31+ Surface.setFrameRate on Unity's SurfaceView
                if (sdkInt >= 30)
                {
                    IntPtr midGetDecorView = AndroidJNI.GetMethodID(windowClass, "getDecorView", "()Landroid/view/View;");
                    ClearPendingJniException();
                    if (midGetDecorView != IntPtr.Zero)
                    {
                        decorView = AndroidJNI.CallObjectMethod(window, midGetDecorView, new jvalue[0]);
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
                            holder = AndroidJNI.CallObjectMethod(surfaceView, midGetHolder, new jvalue[0]);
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
                                surface = AndroidJNI.CallObjectMethod(holder, midGetSurface, new jvalue[0]);
                                ClearPendingJniException();
                            }
                        }
                    }

                    if (surface != IntPtr.Zero)
                    {
                        surfaceClass = AndroidJNI.GetObjectClass(surface);
                        if (surfaceClass != IntPtr.Zero)
                        {
                            bool valid = true;
                            IntPtr midIsValid = AndroidJNI.GetMethodID(surfaceClass, "isValid", "()Z");
                            ClearPendingJniException();
                            if (midIsValid != IntPtr.Zero)
                            {
                                valid = AndroidJNI.CallBooleanMethod(surface, midIsValid, new jvalue[0]);
                                ClearPendingJniException();
                            }

                            if (valid)
                            {
                                // FRAME_RATE_COMPATIBILITY_FIXED_SOURCE = 1, CHANGE_FRAME_RATE_ALWAYS = 1
                                if (sdkInt >= 31)
                                {
                                    IntPtr midSetFrameRate31 = AndroidJNI.GetMethodID(surfaceClass, "setFrameRate", "(FII)V");
                                    ClearPendingJniException();
                                    if (midSetFrameRate31 != IntPtr.Zero)
                                    {
                                        jvalue[] args31 = new jvalue[3];
                                        args31[0].f = (float)wantFps;
                                        args31[1].i = 1;
                                        args31[2].i = 1;
                                        AndroidJNI.CallVoidMethod(surface, midSetFrameRate31, args31);
                                        ClearPendingJniException();
                                    }
                                }
                                else
                                {
                                    IntPtr midSetFrameRate30 = AndroidJNI.GetMethodID(surfaceClass, "setFrameRate", "(FI)V");
                                    ClearPendingJniException();
                                    if (midSetFrameRate30 != IntPtr.Zero)
                                    {
                                        jvalue[] args30 = new jvalue[2];
                                        args30[0].f = (float)wantFps;
                                        args30[1].i = 1;
                                        AndroidJNI.CallVoidMethod(surface, midSetFrameRate30, args30);
                                        ClearPendingJniException();
                                    }
                                }
                            }
                        }
                    }
                }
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

            int childCount = AndroidJNI.CallIntMethod(view, midGetChildCount, new jvalue[0]);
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
            try
            {
                // Repurpose unused "服务条款" button (m_TermsOfServiceButton, OtherSet/GameObject/03).
                // Fallback to m_UserAgreement (OtherSet/GameObject/01) if null.
                UIButton btn = ctrl.m_TermsOfServiceButton;
                if (btn == null)
                {
                    btn = ctrl.m_UserAgreement;
                }
                if (btn != null && btn.gameObject != null)
                {
                    btn.gameObject.SetActive(true);
                    if (btn.onClick != null) btn.onClick.Clear();
                    UIEventListener ev = UIEventListener.Get(btn.gameObject);
                    if (ev != null) ev.onClick = new UIEventListener.VoidDelegate(OnCycleHighFpsClicked);

                    UILabel lbl = btn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                    _sysHighFpsLabel = lbl;
                    if (lbl != null)
                    {
                        lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                    }
                }
                RefreshAllLabels();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHighRefreshRate] AttachToSystemSettings failed: " + ex.Message);
            }
        }

        // ==================== In-Battle Settings UI (PVPSetingsCtrl) ====================

        public static void AttachToPvpSettings(PVPSetingsCtrl ctrl)
        {
            if (ctrl == null || ctrl.gameObject == null) return;
            EnsureLoaded();
            try
            {
                Transform existing = ctrl.transform.Find("__WemobaHighFpsBar__");
                if (existing != null)
                {
                    existing.gameObject.SetActive(true);
                    RefreshAllLabels();
                    return;
                }

                EnsureWhiteTex();
                HarvestFont(ctrl.gameObject);

                int uiLayer = ctrl.gameObject.layer;
                int basePanelDepth = 0;
                UIPanel parentPanel = ctrl.gameObject.GetComponent(typeof(UIPanel)) as UIPanel;
                if (parentPanel != null)
                {
                    basePanelDepth = parentPanel.depth;
                }

                // Clean top-left button symmetric to __WemobaSkillMarginBar__ (+310, +223),
                // well clear of centered "设置" title (shezi X:[-77..+77], Y:+223) and biaoti (Y:+108).
                GameObject root = new GameObject("__WemobaHighFpsBar__");
                root.layer = uiLayer;
                root.transform.parent = ctrl.transform;
                root.transform.localPosition = new Vector3(-260f, 223f, 0f);
                root.transform.localRotation = Quaternion.identity;
                root.transform.localScale = Vector3.one;

                UIPanel barPanel = root.AddComponent(typeof(UIPanel)) as UIPanel;
                if (barPanel != null)
                {
                    barPanel.depth = basePanelDepth + 60;
                }

                Color borderGold = new Color(0.84f, 0.67f, 0.28f, 0.90f);
                Color btnBg = new Color(0.12f, 0.18f, 0.28f, 0.94f);

                _pvpHighFpsLabel = CreateButton(
                    root, "BtnHighFpsCycle", FormatPvpLabel(), 0f, 0f,
                    132, 34, btnBg, borderGold, 10, uiLayer,
                    new UIEventListener.VoidDelegate(OnCycleHighFpsClicked));

                RefreshAllLabels();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHighRefreshRate] AttachToPvpSettings failed: " + ex.Message);
            }
        }

        private static void OnCycleHighFpsClicked(GameObject go)
        {
            CycleHighFpsMode();
            int effFps = WemobaGraphicsQuality.ResolveTargetFps();
            float maxHz = _detectedMaxRefreshHz;
            if (maxHz >= 30f)
            {
                ShowToast("已切换至 " + effFps + " 帧（屏幕最高 " + Mathf.RoundToInt(maxHz) + "Hz）");
            }
            else
            {
                ShowToast("已切换至 " + effFps + " 帧（已实时生效）");
            }
        }

        private static string FormatSysLabel()
        {
            EnsureLoaded();
            int effFps = (_highFpsCap == 90 || _highFpsCap == 120)
                ? _highFpsCap
                : WemobaGraphicsQuality.ResolveTargetFps();
            return "高刷:" + effFps + "帧";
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
            if (_sysHighFpsLabel != null)
            {
                _sysHighFpsLabel.text = FormatSysLabel();
            }
            if (_pvpHighFpsLabel != null)
            {
                _pvpHighFpsLabel.text = FormatPvpLabel();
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
