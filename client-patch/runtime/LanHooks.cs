using System;
using System.Collections.Generic;
using System.Reflection;
using MAMI;
using MAMI_Logic;
using Moba;
using MOBAProtocol;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Non-generic static trampoline entry points called by Assembly-CSharp.dll (v55-merged chassis).
    /// STRICT ARCHITECTURE RULE: Keep every method public, static, and NON-GENERIC so Mono.Cecil
    /// and mcs emit zero cross-module generic MethodSpec tokens.
    /// </summary>
    public static class LanHooks
    {
        private static bool _vsyncProbed = false;
        private static MethodInfo _setVSyncCountMethod = null;

        private static bool _broadcastScanned = false;
        private static MethodInfo _broadcastGen1 = null;
        private static readonly Dictionary<Type, MethodInfo> _closedBroadcast1Cache = new Dictionary<Type, MethodInfo>();
        private static bool _broadcastSelectTargetProbed = false;
        private static MethodInfo _closedBroadcastSelectTarget = null;
        private static readonly object[] _selectTargetBroadcastArgs = new object[3];

        // ---------------- Zero-MethodSpec Reflection Broadcast Helper ----------------

        public static void BroadcastTyped1(string eventName, object arg1)
        {
            if (string.IsNullOrEmpty(eventName) || arg1 == null) return;
            try
            {
                if (!_broadcastScanned)
                {
                    _broadcastScanned = true;
                    MethodInfo[] methods = typeof(Messenger).GetMethods(BindingFlags.Public | BindingFlags.Static);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo mi = methods[i];
                        if (mi.Name == "Broadcast" && mi.IsGenericMethodDefinition &&
                            mi.GetGenericArguments().Length == 1 && mi.GetParameters().Length == 2)
                        {
                            _broadcastGen1 = mi;
                            break;
                        }
                    }
                }
                if (_broadcastGen1 == null) return;
                Type t = arg1.GetType();
                MethodInfo closed;
                if (!_closedBroadcast1Cache.TryGetValue(t, out closed))
                {
                    closed = _broadcastGen1.MakeGenericMethod(new Type[] { t });
                    _closedBroadcast1Cache[t] = closed;
                }
                if (closed != null)
                {
                    closed.Invoke(null, new object[] { eventName, arg1 });
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] BroadcastTyped1(" + eventName + ") failed: " + ex.Message);
            }
        }

        private static void BroadcastSelectTargetZeroSpec(ActorInfo ownerInfo, ActorInfo targetInfo)
        {
            if (ownerInfo == null)
            {
                return;
            }
            try
            {
                if (!_broadcastSelectTargetProbed)
                {
                    _broadcastSelectTargetProbed = true;
                    MethodInfo[] methods = typeof(Messenger).GetMethods(BindingFlags.Public | BindingFlags.Static);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo mi = methods[i];
                        if (mi.Name == "Broadcast" && mi.IsGenericMethodDefinition &&
                            mi.GetGenericArguments().Length == 2 && mi.GetParameters().Length == 3)
                        {
                            _closedBroadcastSelectTarget = mi.MakeGenericMethod(new Type[] { typeof(ActorInfo), typeof(ActorInfo) });
                            break;
                        }
                    }
                }
                if (_closedBroadcastSelectTarget != null)
                {
                    _selectTargetBroadcastArgs[0] = "SelectTarget";
                    _selectTargetBroadcastArgs[1] = ownerInfo;
                    _selectTargetBroadcastArgs[2] = targetInfo;
                    _closedBroadcastSelectTarget.Invoke(null, _selectTargetBroadcastArgs);
                }
            }
            catch
            {
            }
        }

        // ---------------- Bootstrap, Graphics Quality, 30/60fps & Native Room UI Entry ----------------

        public static int GetPictureToggle()
        {
            return WemobaGraphicsQuality.GetPictureToggle();
        }

        public static void SetPictureToggle(int val)
        {
            WemobaGraphicsQuality.SetPictureToggle(val);
        }

        public static int GetDefaultLodLevel()
        {
            return WemobaGraphicsQuality.GetDefaultLodLevel();
        }

        public static void ApplyGraphicsQuality()
        {
            WemobaGraphicsQuality.ApplyGraphicsQuality(false);
        }

        public static SystemSetingsConstant.FrameRateType GetFrameRateSetting()
        {
            return WemobaGraphicsQuality.GetFrameRateSetting();
        }

        public static void SetFrameRateSetting(SystemSetingsConstant.FrameRateType val)
        {
            WemobaGraphicsQuality.SetFrameRateSetting(val);
        }

        public static string ResolveBattleSceneName(string sceneName)
        {
            return WemobaGraphicsQuality.ResolveBattleSceneName(sceneName);
        }

        public static void OnDeleteHDPackageBlocked()
        {
            // Intentionally no-op: never physically delete local 54MB HDScenes bundle on Low quality switch.
        }

        public static void ApplyFrameRateAndVSync()
        {
            try
            {
                int wantFps = WemobaGraphicsQuality.ResolveTargetFps();
                Application.targetFrameRate = wantFps;
                if (!_vsyncProbed)
                {
                    _vsyncProbed = true;
                    PropertyInfo prop = typeof(QualitySettings).GetProperty("vSyncCount", BindingFlags.Public | BindingFlags.Static);
                    if (prop != null)
                    {
                        _setVSyncCountMethod = prop.GetSetMethod(true);
                    }
                    else
                    {
                        _setVSyncCountMethod = typeof(QualitySettings).GetMethod("set_vSyncCount", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    }
                }
                if (_setVSyncCountMethod != null)
                {
                    _setVSyncCountMethod.Invoke(null, new object[] { 0 });
                }
                WemobaHighRefreshRate.ApplyAndroidDisplayRefreshRate(wantFps, false);
            }
            catch
            {
            }
        }

        private static bool _aiDefaultHardInitialized = false;
        private static bool _graphicsQualityBootApplied = false;
        private static bool _iosLosslessCacheChecked = false;
        private static float _lastCutoutReassertTime = -100f;
        private static int _lastAdaptedScreenW = 0;
        private static int _lastAdaptedScreenH = 0;

        public static void EnsureBootstrap()
        {
            try
            {
                ApplyFrameRateAndVSync();
                if (!_graphicsQualityBootApplied)
                {
                    _graphicsQualityBootApplied = true;
                    WemobaGraphicsQuality.ApplyGraphicsQuality(false);
                }
                WemobaHomeBgSettingsUi.ApplySavedLobbyBgm(false);
                ReassertAndroidFullscreenAndCutout(false);
                if (!_aiDefaultHardInitialized)
                {
                    _aiDefaultHardInitialized = true;
                    AIBattleSetting.SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL2);
                }
                SanitizeLegacyHero38MagicSkinPref();
                EnsureNoviceGuidePlayerPrefsSealed();
                EnsureIosLosslessAssetCacheClearedOnce();
                WemobaLanRoomOverlay.EnsureCreated();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] EnsureBootstrap failed: " + ex);
            }
        }

        private static bool ClearPendingJniException()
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

        private static void ApplyAndroidFullscreenAndCutoutOnUiThread(IntPtr activity, int unusedFps)
        {
            IntPtr versionClass = IntPtr.Zero;
            IntPtr activityClass = IntPtr.Zero;
            IntPtr window = IntPtr.Zero;
            IntPtr windowClass = IntPtr.Zero;
            IntPtr lp = IntPtr.Zero;
            IntPtr lpClass = IntPtr.Zero;
            IntPtr decorView = IntPtr.Zero;
            IntPtr viewClass = IntPtr.Zero;
            IntPtr insetsCtrl = IntPtr.Zero;
            IntPtr insetsClass = IntPtr.Zero;
            try
            {
                int sdkInt = 0;
                versionClass = AndroidJNI.FindClass("android/os/Build$VERSION");
                if (versionClass != IntPtr.Zero && !ClearPendingJniException())
                {
                    IntPtr sdkFid = AndroidJNI.GetStaticFieldID(versionClass, "SDK_INT", "I");
                    if (sdkFid != IntPtr.Zero && !ClearPendingJniException())
                    {
                        sdkInt = AndroidJNI.GetStaticIntField(versionClass, sdkFid);
                        ClearPendingJniException();
                    }
                }

                activityClass = AndroidJNI.FindClass("android/app/Activity");
                if (activityClass == IntPtr.Zero || ClearPendingJniException())
                {
                    return;
                }
                IntPtr getWindowMid = AndroidJNI.GetMethodID(activityClass, "getWindow", "()Landroid/view/Window;");
                if (getWindowMid == IntPtr.Zero || ClearPendingJniException())
                {
                    return;
                }
                window = AndroidJNI.CallObjectMethod(activity, getWindowMid, new jvalue[0]);
                if (window == IntPtr.Zero || ClearPendingJniException())
                {
                    return;
                }

                windowClass = AndroidJNI.FindClass("android/view/Window");
                if (windowClass == IntPtr.Zero || ClearPendingJniException())
                {
                    return;
                }

                if (sdkInt >= 28)
                {
                    IntPtr getAttrsMid = AndroidJNI.GetMethodID(windowClass, "getAttributes", "()Landroid/view/WindowManager$LayoutParams;");
                    IntPtr setAttrsMid = AndroidJNI.GetMethodID(windowClass, "setAttributes", "(Landroid/view/WindowManager$LayoutParams;)V");
                    if (!ClearPendingJniException() && getAttrsMid != IntPtr.Zero && setAttrsMid != IntPtr.Zero)
                    {
                        lp = AndroidJNI.CallObjectMethod(window, getAttrsMid, new jvalue[0]);
                        if (lp != IntPtr.Zero && !ClearPendingJniException())
                        {
                            lpClass = AndroidJNI.FindClass("android/view/WindowManager$LayoutParams");
                            if (lpClass != IntPtr.Zero && !ClearPendingJniException())
                            {
                                IntPtr cutoutFid = AndroidJNI.GetFieldID(lpClass, "layoutInDisplayCutoutMode", "I");
                                if (cutoutFid != IntPtr.Zero && !ClearPendingJniException())
                                {
                                    // API 30+ (Android 11..17): LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS (3); API 28-29: SHORT_EDGES (1)
                                    int cutoutMode = (sdkInt >= 30) ? 3 : 1;
                                    int previous = AndroidJNI.GetIntField(lp, cutoutFid);
                                    if (!ClearPendingJniException() && previous != cutoutMode)
                                    {
                                        AndroidJNI.SetIntField(lp, cutoutFid, cutoutMode);
                                        ClearPendingJniException();
                                        jvalue attrArg = new jvalue();
                                        attrArg.l = lp;
                                        AndroidJNI.CallVoidMethod(window, setAttrsMid, new jvalue[] { attrArg });
                                        ClearPendingJniException();
                                    }
                                }
                            }
                        }
                    }
                }

                if (sdkInt >= 30)
                {
                    IntPtr setFitsMid = AndroidJNI.GetMethodID(windowClass, "setDecorFitsSystemWindows", "(Z)V");
                    if (!ClearPendingJniException() && setFitsMid != IntPtr.Zero)
                    {
                        jvalue fitsArg = new jvalue();
                        fitsArg.z = false;
                        AndroidJNI.CallVoidMethod(window, setFitsMid, new jvalue[] { fitsArg });
                        ClearPendingJniException();
                    }
                }

                if (sdkInt < 30)
                {
                    IntPtr getDecorMid = AndroidJNI.GetMethodID(windowClass, "getDecorView", "()Landroid/view/View;");
                    if (!ClearPendingJniException() && getDecorMid != IntPtr.Zero)
                    {
                        decorView = AndroidJNI.CallObjectMethod(window, getDecorMid, new jvalue[0]);
                        if (decorView != IntPtr.Zero && !ClearPendingJniException())
                        {
                            viewClass = AndroidJNI.FindClass("android/view/View");
                            if (viewClass != IntPtr.Zero && !ClearPendingJniException())
                            {
                                IntPtr setVisMid = AndroidJNI.GetMethodID(viewClass, "setSystemUiVisibility", "(I)V");
                                if (setVisMid != IntPtr.Zero && !ClearPendingJniException())
                                {
                                    jvalue visArg = new jvalue();
                                    visArg.i = 0x1706; // FULLSCREEN|HIDE_NAVIGATION|LAYOUT_STABLE|LAYOUT_HIDE_NAVIGATION|LAYOUT_FULLSCREEN|IMMERSIVE_STICKY
                                    AndroidJNI.CallVoidMethod(decorView, setVisMid, new jvalue[] { visArg });
                                    ClearPendingJniException();
                                }
                            }
                        }
                    }
                }

                if (sdkInt >= 30)
                {
                    IntPtr getInsetsMid = AndroidJNI.GetMethodID(windowClass, "getInsetsController", "()Landroid/view/WindowInsetsController;");
                    if (!ClearPendingJniException() && getInsetsMid != IntPtr.Zero)
                    {
                        insetsCtrl = AndroidJNI.CallObjectMethod(window, getInsetsMid, new jvalue[0]);
                        if (insetsCtrl != IntPtr.Zero && !ClearPendingJniException())
                        {
                            insetsClass = AndroidJNI.FindClass("android/view/WindowInsetsController");
                            if (insetsClass != IntPtr.Zero && !ClearPendingJniException())
                            {
                                IntPtr setBehaviorMid = AndroidJNI.GetMethodID(insetsClass, "setSystemBarsBehavior", "(I)V");
                                if (setBehaviorMid != IntPtr.Zero && !ClearPendingJniException())
                                {
                                    jvalue behArg = new jvalue();
                                    behArg.i = 2; // BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                                    AndroidJNI.CallVoidMethod(insetsCtrl, setBehaviorMid, new jvalue[] { behArg });
                                    ClearPendingJniException();
                                }
                                IntPtr hideMid = AndroidJNI.GetMethodID(insetsClass, "hide", "(I)V");
                                if (hideMid != IntPtr.Zero && !ClearPendingJniException())
                                {
                                    jvalue maskArg = new jvalue();
                                    maskArg.i = 3; // statusBars(1) | navigationBars(2)
                                    AndroidJNI.CallVoidMethod(insetsCtrl, hideMid, new jvalue[] { maskArg });
                                    ClearPendingJniException();
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Intentionally never call UnityEngine.Debug.Log* on Android UI thread (Unity 4.7 thread-safety).
            }
            finally
            {
                if (insetsClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(insetsClass);
                if (insetsCtrl != IntPtr.Zero) AndroidJNI.DeleteLocalRef(insetsCtrl);
                if (viewClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(viewClass);
                if (decorView != IntPtr.Zero) AndroidJNI.DeleteLocalRef(decorView);
                if (lpClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(lpClass);
                if (lp != IntPtr.Zero) AndroidJNI.DeleteLocalRef(lp);
                if (windowClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(windowClass);
                if (window != IntPtr.Zero) AndroidJNI.DeleteLocalRef(window);
                if (activityClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(activityClass);
                if (versionClass != IntPtr.Zero) AndroidJNI.DeleteLocalRef(versionClass);
            }
        }

        public static void ApplyAndroidFullscreenAndCutout()
        {
            ReassertAndroidFullscreenAndCutout(false);
        }

        public static void ReassertAndroidFullscreenAndCutout(bool force)
        {
            if (Application.platform != RuntimePlatform.Android)
            {
                return;
            }
            float now = Time.realtimeSinceStartup;
            // Audit #4 [P0-JNI-1]: Keep 50ms debounce even on force=true to coalesce same-frame
            // OnApplicationPause(false) + OnApplicationFocus(true) bursts.
            float minGap = force ? 0.05f : 1.0f;
            if ((now - _lastCutoutReassertTime) < minGap)
            {
                return;
            }
            _lastCutoutReassertTime = now;
            WemobaHighRefreshRate.PostAndroidUiWork(ApplyAndroidFullscreenAndCutoutOnUiThread, 0);
            WemobaHighRefreshRate.ApplyAndroidDisplayRefreshRate(WemobaGraphicsQuality.ResolveTargetFps(), force);
        }

        private static void RefreshNonBattleFullscreenOnResize()
        {
            int curW = Screen.width;
            int curH = Screen.height;
            if (curW <= 0 || curH <= 0)
            {
                return;
            }
            if (curW == _lastAdaptedScreenW && curH == _lastAdaptedScreenH)
            {
                return;
            }
            _lastAdaptedScreenW = curW;
            _lastAdaptedScreenH = curH;
            ReassertAndroidFullscreenAndCutout(false);

            try
            {
                UnityEngine.Object[] textures = UnityEngine.Object.FindObjectsOfType(typeof(UITexture));
                if (textures != null)
                {
                    for (int i = 0; i < textures.Length; i++)
                    {
                        UITexture tex = textures[i] as UITexture;
                        if (tex != null)
                        {
                            AdaptNonBattleFullScreenWidget(tex);
                        }
                    }
                }

                UnityEngine.Object[] sprites = UnityEngine.Object.FindObjectsOfType(typeof(UISprite));
                if (sprites != null)
                {
                    for (int i = 0; i < sprites.Length; i++)
                    {
                        UISprite sp = sprites[i] as UISprite;
                        if (sp != null)
                        {
                            AdaptNonBattleFullScreenWidget(sp);
                        }
                    }
                }

                UnityEngine.Object[] stretches = UnityEngine.Object.FindObjectsOfType(typeof(UIStretch));
                if (stretches != null)
                {
                    for (int i = 0; i < stretches.Length; i++)
                    {
                        UIStretch st = stretches[i] as UIStretch;
                        if (st != null)
                        {
                            AdaptNonBattleUIStretch(st);
                        }
                    }
                }

                MainEntryCtrl mainEntry = UnityEngine.Object.FindObjectOfType(typeof(MainEntryCtrl)) as MainEntryCtrl;
                if (mainEntry != null)
                {
                    EnsureHomeFestivalFullScreen(mainEntry);
                }

                MoneyBarCtrl moneyBar = UnityEngine.Object.FindObjectOfType(typeof(MoneyBarCtrl)) as MoneyBarCtrl;
                if (moneyBar != null)
                {
                    FixMoneyBarOverflow(moneyBar);
                }

                UnityEngine.Object[] menus = UnityEngine.Object.FindObjectsOfType(typeof(MainMenuCtrl));
                if (menus != null)
                {
                    for (int i = 0; i < menus.Length; i++)
                    {
                        MainMenuCtrl menu = menus[i] as MainMenuCtrl;
                        if (menu != null)
                        {
                            AdaptMainMenuTopBar21x9(menu);
                        }
                    }
                }

                RankMainUICtrl rank = UnityEngine.Object.FindObjectOfType(typeof(RankMainUICtrl)) as RankMainUICtrl;
                if (rank != null)
                {
                    AdaptRankDrawer21x9(rank);
                }

                LoginCtrl login = UnityEngine.Object.FindObjectOfType(typeof(LoginCtrl)) as LoginCtrl;
                if (login != null)
                {
                    ApplyLoginVersionNotice(login);
                }
            }
            catch
            {
            }
        }

                private static void EnsureNoviceGuidePlayerPrefsSealed()
                {
                    try
                    {
                        bool dirty = false;
                        if (!PlayerPrefs.HasKey("BattleChatGuidePopup"))
                        {
                            PlayerPrefs.SetInt("BattleChatGuidePopup", 1);
                            dirty = true;
                        }
                        if (!PlayerPrefs.HasKey("DeathReplayGuidePopup"))
                        {
                            PlayerPrefs.SetInt("DeathReplayGuidePopup", 1);
                            dirty = true;
                        }
                        if (dirty)
                        {
                            PlayerPrefs.Save();
                        }
                    }
                    catch
                    {
                    }
                }

                private static void EnsureIosLosslessAssetCacheClearedOnce()
                {
                    if (_iosLosslessCacheChecked)
                    {
                        return;
                    }
                    try
                    {
                        if (!Caching.ready)
                        {
                            return;
                        }
                        _iosLosslessCacheChecked = true;
                        const string prefKey = "Wemoba_IosLosslessAssets_v2";
                        if (PlayerPrefs.GetInt(prefKey, 0) != 1)
                        {
                            Caching.CleanCache();
                            PlayerPrefs.SetInt(prefKey, 1);
                            PlayerPrefs.Save();
                        }
                    }
                    catch
                    {
                    }
                }

        private static void SanitizeLegacyHero38MagicSkinPref()
        {
            try
            {
                if (PlayerPrefs.GetInt("qmcs.offline.skin.38", 0) == 65500)
                {
                    PlayerPrefs.DeleteKey("qmcs.offline.skin.38");
                    PlayerPrefs.Save();
                }
                MBHeroData hd38 = HeroCache.GetHeroDataByID(38, false);
                if (hd38 != null && hd38.heroSeverData != null && hd38.heroSeverData.dwUsingSkin == 65500u)
                {
                    hd38.heroSeverData.dwUsingSkin = 0u;
                }
            }
            catch
            {
            }
        }

        public static void EnsureOfflineModeClean()
        {
            ClearHoldNormalAttackState();
            ClearOnlineLocalTargetSwitchCaches(true);
            WemobaOfflineCustomRoom.ResetAllState(true);
            WemobaHeroFixes.ResetMatchTransientState();
            WemobaEffectSanitizer.ResetMatchTransientState();
            WemobaSmartAiV2.ResetMatchState();
            WemobaSurrenderAndModeRules.OnBattleReset();
            WemobaPracticeSandbox.ResetOnBattleExit();
            try { LoadingArtwork.EndOfflineAdventure(); } catch { }
            try { GodxModesLocal.Reset(); } catch { }
            try
            {
                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.blueHeroSeekPath = null;
                    CoreEntry.gameContext.redHeroSeekPath = null;
                }
            }
            catch
            {
            }
            try
            {
                GodxRankedLocal.Clear();
            }
            catch
            {
            }
            try
            {
                BattleServerLogicCtrl.Default = false;
                BattleServerLogicCtrl.PVPResult = null;
                BattleServerLogicCtrl.matchType = (MATCH_TYPE)0;
                BattleServerLogicCtrl.iMapID = 0;
                if (WemobaLanSession.IsOnlineRoom ||
                    WemobaLanSession.IsOnlineGame ||
                    WemobaLanSession.MatchEndReported ||
                    WemobaLanSession.LastMatchWinningTeam != 0)
                {
                    WemobaLanSession.RequestLeaveRoom();
                }
            }
            catch
            {
            }
        }

        public static bool OnClickCreateRoom1v1()
        {
            EnsureBootstrap();
            WemobaLanNativeRoomUI.StartCreateRoomFlow("1v1", 1);
            return true;
        }

        public static bool OnClickCreateRoom3v3()
        {
            EnsureBootstrap();
            int map3 = WemobaLanDetRandom.ResolveCanonicalMapId("3v3", 1);
            WemobaLanNativeRoomUI.StartCreateRoomFlow("3v3", map3);
            return true;
        }

        public static bool OnClickCreateRoom5v5Small()
        {
            EnsureBootstrap();
            WemobaLanNativeRoomUI.StartCreateRoomFlow("5v5", 1901);
            return true;
        }

        public static bool OnClickCreateRoom5v5Big()
        {
            EnsureBootstrap();
            WemobaLanNativeRoomUI.StartCreateRoomFlow("5v5", 1902);
            return true;
        }

        public static bool OnClickCreateRoomDld()
        {
            EnsureBootstrap();
            WemobaLanNativeRoomUI.StartCreateRoomFlow("5v5", 1908);
            return true;
        }

        public static bool OnClickCreateRoomClone()
        {
            EnsureBootstrap();
            WemobaLanNativeRoomUI.StartCreateRoomFlow("5v5", 1914);
            return true;
        }

        public static bool OnClickCreateRoomUnlimt()
        {
            EnsureBootstrap();
            WemobaLanNativeRoomUI.StartCreateRoomFlow("5v5", 1913);
            return true;
        }

        public static bool OnClickJoinRoom()
        {
            EnsureBootstrap();
            WemobaLanNativeRoomUI.OpenNativeJoinRoomDialog();
            return true;
        }

                // ---------------- Native Room & In-Battle Chat (FChatMgr + BattleChatChannel + FastChat) ----------------

                public static void OnGamePlayAwake(GamePlay gp)
                {
                    if (gp == null)
                    {
                        return;
                    }
                    try
                    {
                        if (gp.chatBtn != null && gp.chatBtn.gameObject != null)
                        {
                            gp.chatBtn.gameObject.SetActive(true);
                        }
                    }
                    catch
                    {
                    }
                }

                public static void OnBattleChatPanelAwake(BattleChatPanel panel)
                {
                    if (panel == null)
                    {
                        return;
                    }
                    try
                    {
                        if (panel.gameObject != null && !panel.gameObject.activeSelf)
                        {
                            panel.gameObject.SetActive(true);
                        }
                        if (panel.chatSender != null && panel.chatSender.characterLimit < 60)
                        {
                            panel.chatSender.characterLimit = 60;
                        }
                        WemobaBattleChatGuard.Attach(panel);
                    }
                    catch
                    {
                    }
                }

                public static void OnBattleChatSetMask(BattleChatMaskItemCtrl item, bool isMasked)
                {
                    if (item == null || item.m_playerRoleID == 0UL)
                    {
                        return;
                    }
                    WemobaLanSession.OnlineChatMaskedRoleIds[item.m_playerRoleID] = isMasked;
                }

                public static void OnBattleChatPanelShow(BattleChatPanel panel)
                {
                    if (panel == null)
                    {
                        return;
                    }
                    try
                    {
                        if (panel.chatSender != null && panel.chatSender.characterLimit < 60)
                        {
                            panel.chatSender.characterLimit = 60;
                        }
                        if (panel.leftGrid != null && panel.rightGrid != null &&
                            panel.leftGrid.transform != null && panel.rightGrid.transform != null &&
                            panel.leftGrid.transform.childCount == 0 && panel.rightGrid.transform.childCount == 0 &&
                            BattleUitls.CurrentBattle != null)
                        {
                            panel.InitMaskInfo();
                        }
                        WemobaBattleChatGuard.OnPanelShown(panel);
                    }
                    catch
                    {
                    }
                }

                public static int OverrideShowFastChat()
                {
                    if (WemobaLanSession.IsOnlineGame || BattleUitls.CurrentBattle != null)
                    {
                        return 1;
                    }
                    return -1;
                }

                public static bool IsOffline5V5PvcForMiniMapLayout()
                {
                    if (WemobaLanSession.IsOnlineGame)
                    {
                        return false;
                    }
                    return BattleUitls.Is5V5PVCMode();
                }

                public static bool InterceptOnlineDldUIModeChanged(GamePlayDLD dld)
                {
                    if (!WemobaLanSession.IsOnlineGame || dld == null)
                    {
                        return false;
                    }
                    try
                    {
                        FastChat[] ctrls = dld.fastChatCtrls;
                        if (ctrls != null)
                        {
                            for (int i = 0; i < ctrls.Length; i++)
                            {
                                if (ctrls[i] != null)
                                {
                                    ctrls[i].Hide();
                                }
                            }
                            SystemSetingsData sys = SystemSetingsDataCache.GetSystemSetingsData();
                            int uiMode = (sys != null) ? (int)sys.UIMode : 0;
                            if (uiMode == 0 && ctrls.Length > 0 && ctrls[0] != null)
                            {
                                ctrls[0].Show();
                            }
                            else if (uiMode == 1 && ctrls.Length > 1 && ctrls[1] != null)
                            {
                                ctrls[1].Show();
                            }
                        }
                    }
                    catch
                    {
                    }
                    return true;
                }

                public static void EnsureOnlineFastChatBubbleInitialized(UnitHeadInfo head)
                {
                    if (!WemobaLanSession.IsOnlineGame || head == null || head.fastChatBubble != null || head.fastChatPrefab == null)
                    {
                        return;
                    }
                    try
                    {
                        if (head.attachedActor == null || head.attachedActor.battleActor == null || !head.attachedActor.battleActor.IsHero())
                        {
                            return;
                        }
                        if (head.fastChatChild == null)
                        {
                            GameObject dialogRoot = HUDRoot.GetwordDialogRoot();
                            if (dialogRoot == null)
                            {
                                return;
                            }
                            head.fastChatChild = NGUITools.AddChild(dialogRoot, head.fastChatPrefab);
                        }
                        if (head.fastChatChild != null)
                        {
                            head.fastChatBubble = head.fastChatChild.GetComponent(typeof(FastChatBubble)) as FastChatBubble;
                            if (head.fastChatBubble != null)
                            {
                                head.fastChatBubble.Init();
                                head.fastChatTrans = head.fastChatBubble.transform;
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                public static int OverrideUseMatchName(ulong roleId)
                {
                    if (!WemobaLanSession.IsOnlineGame)
                    {
                        return -1;
                    }
                    if (roleId != 0UL &&
                        BattleServerLogicCtrl.matchNameDict != null &&
                        BattleServerLogicCtrl.matchNameDict.ContainsKey(roleId))
                    {
                        return 1;
                    }
                    return 0;
                }

                public static void OnPlayerDataRefreshNickName(PlayerData pd)
                {
                    if (!WemobaLanSession.IsOnlineGame || pd == null || pd.playerRoleID == 0UL)
                    {
                        return;
                    }
                    try
                    {
                        if (BattleServerLogicCtrl.matchNameDict != null)
                        {
                            string nick;
                            if (BattleServerLogicCtrl.matchNameDict.TryGetValue(pd.playerRoleID, out nick) &&
                                !string.IsNullOrEmpty(nick))
                            {
                                pd.NickName = nick;
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                public static bool InterceptSendChatReq(FChatMgr mgr, EChatChn chn, string content)
                {
                    if (!WemobaLanSession.IsOnlineRoom)
                    {
                        return false;
                    }
                    string trimmed = (content ?? string.Empty).Trim();
                    if (trimmed.Length == 0)
                    {
                        WemobaLanNativeRoomUI.ShowToast("聊天内容不能为空");
                        return true;
                    }
                    if (!WemobaLanSession.Socket.IsConnected)
                    {
                        WemobaLanNativeRoomUI.ShowToast("与服务器连接已断开，消息暂未发送");
                        return true;
                    }
                    WemobaLanSession.RequestSendRoomChat(trimmed, "room", 0, WemobaLanSession.SelectedHeroId);
                    try
                    {
                        if (mgr != null)
                        {
                            mgr.LAST_CHAT_CONTENT = trimmed;
                            mgr.CUR_INPUT_CONTENT = string.Empty;
                        }
                        BroadcastTyped1("UI_CHAT_SET_CONTENT", string.Empty);
                    }
                    catch
                    {
                    }
                    return true;
                }

                public static bool InterceptBattleSendChatReq(BattleChatChannel channel, EChatChn chn, string content)
                {
                    if (!WemobaLanSession.IsOnlineGame && !WemobaLanSession.IsOnlineRoom)
                    {
                        if (BattleUitls.CurrentBattle == null)
                        {
                            return false;
                        }
                        string localTrimmed = (content ?? string.Empty).Trim();
                        if (localTrimmed.Length == 0)
                        {
                            WemobaLanNativeRoomUI.ShowToast("聊天内容不能为空");
                            return true;
                        }
                        try
                        {
                            BattleChatChannel bcc = (channel != null)
                                ? channel
                                : ((CoreEntry.gameContext != null) ? CoreEntry.gameContext.BattleChatChannel : null);
                            if (bcc != null)
                            {
                                bcc.Init();
                                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                                BattleChatInfo bInfo = new BattleChatInfo();
                                bInfo.chn = (chn == EChatChn.BattleAll) ? EChatChn.BattleAll : EChatChn.BattleAlly;
                                bInfo.sender.id = (owner != null) ? owner.playerRoleID : WemobaLanNativeRoomUI.GetLocalRoleId();
                                string localNick = WemobaLanSession.ResolveInGamePlayerNickname();
                                bInfo.sender.name = (!string.IsNullOrEmpty(localNick)) ? localNick : "玩家";
                                bInfo.sender.roleName = (owner != null && owner.roleID > 0)
                                    ? (ActorDataBase.GetRoleName(owner.roleID) ?? string.Empty)
                                    : string.Empty;
                                bInfo.text = localTrimmed;
                                bcc.addChatInfo(bInfo, false);
                                bcc.LAST_CHAT_CONTENT = localTrimmed;
                                bcc.CUR_INPUT_CONTENT = string.Empty;
                            }
                        }
                        catch
                        {
                        }
                        return true;
                    }
                    string trimmed = (content ?? string.Empty).Trim();
                    if (trimmed.Length == 0)
                    {
                        WemobaLanNativeRoomUI.ShowToast("聊天内容不能为空");
                        return true;
                    }
                    if (!WemobaLanSession.Socket.IsConnected)
                    {
                        WemobaLanNativeRoomUI.ShowToast("网络重连中，消息暂未发送");
                        return true;
                    }

                    string scope;
                    int heroId;
                    if (WemobaLanSession.IsOnlineGame)
                    {
                        scope = (chn == EChatChn.BattleAll) ? "battle_all" : "battle_team";
                        heroId = WemobaLanSession.ResolveLocalBattleHeroId();
                    }
                    else
                    {
                        scope = "room";
                        heroId = WemobaLanSession.SelectedHeroId;
                    }

                    WemobaLanSession.RequestSendRoomChat(trimmed, scope, 0, heroId);
                    try
                    {
                        if (channel != null)
                        {
                            channel.LAST_CHAT_CONTENT = trimmed;
                            channel.CUR_INPUT_CONTENT = string.Empty;
                        }
                    }
                    catch
                    {
                    }
                    return true;
                }

                private static void ShowFastChatCooldownTip()
                {
                    try
                    {
                        string cdTip = (CoreEntry.dataMgr != null) ? CoreEntry.dataMgr.GetString("1032") : null;
                        if (string.IsNullOrEmpty(cdTip))
                        {
                            cdTip = "发言过于频繁，请稍后再试";
                        }
                        TipsMgr.ShowTransParentTips(
                            cdTip,
                            new Color(0.9960784f, 0.9960784f, 0.9960784f),
                            new Vector3(0f, -180f, 0f),
                            1f,
                            string.Empty);
                    }
                    catch
                    {
                    }
                }

                public static bool InterceptFastChatSendSignal(int id)
                {
                    if (!WemobaLanSession.IsOnlineGame && !WemobaLanSession.IsOnlineRoom)
                    {
                        return false;
                    }

                    if (WemobaLanSession.IsOnlineGame && BattleUitls.CurrentBattle != null)
                    {
                        if (FastChatSender.InBattleFastChatCD())
                        {
                            ShowFastChatCooldownTip();
                            return true;
                        }
                        if (!WemobaLanSession.Socket.IsConnected)
                        {
                            WemobaLanNativeRoomUI.ShowToast("网络重连中，快捷短语暂未发送");
                            return true;
                        }
                        FastChatSender.ResetBattleSendTime();

                        int oldId = 0;
                        int canonicalId = FastChatCommand.GetOldVersionID(id, ref oldId) ? oldId : id;
                        string phrase = FastChatSignalTable.QuerySignalString(canonicalId);
                        if (string.IsNullOrEmpty(phrase))
                        {
                            phrase = FastChatSignalTable.QuerySignalString(id);
                        }
                        if (string.IsNullOrEmpty(phrase))
                        {
                            phrase = FastChatCommand.GetName(id);
                        }
                        if (string.IsNullOrEmpty(phrase))
                        {
                            phrase = FastChatCommand.GetName(canonicalId);
                        }
                        if (string.IsNullOrEmpty(phrase))
                        {
                            return true;
                        }

                        int heroId = WemobaLanSession.ResolveLocalBattleHeroId();
                        WemobaLanSession.RequestSendRoomChat(phrase, "battle_team", canonicalId, heroId);
                        return true;
                    }

                    if (FastChatSender.InRoomFastChatCD())
                    {
                        ShowFastChatCooldownTip();
                        return true;
                    }
                    if (!WemobaLanSession.Socket.IsConnected)
                    {
                        WemobaLanNativeRoomUI.ShowToast("与服务器连接已断开，快捷短语暂未发送");
                        return true;
                    }
                    FastChatSender.ResetRoomSendTime();
                    int roomSigId = (id >= 101) ? id : ((id - 1) + 101);
                    string roomPhrase = FastChatSignalTable.QueryRoomSignalString(roomSigId);
                    if (string.IsNullOrEmpty(roomPhrase))
                    {
                        roomPhrase = FastChatCommand.GetName(id);
                    }
                    if (!string.IsNullOrEmpty(roomPhrase))
                    {
                        WemobaLanSession.RequestSendRoomChat(roomPhrase, "room", roomSigId, WemobaLanSession.SelectedHeroId);
                    }
                    return true;
                }

                private static BattleActor FindBattleActorForChatSlot(int slotIndex, ulong senderRoleId)
                {
                    BattleActor actor = BattleUitls.GetBattleActorByRoleID(senderRoleId);
                    if (actor != null && !actor.IsInvalid)
                    {
                        return actor;
                    }
                    Battle battle = BattleUitls.CurrentBattle;
                    if (battle == null || WemobaLanSession.CurrentMatchInit == null)
                    {
                        return null;
                    }
                    int teamSize = (WemobaLanSession.CurrentMatchInit.Mode == "1v1") ? 1 :
                                   ((WemobaLanSession.CurrentMatchInit.Mode == "3v3") ? 3 : 5);
                    if (slotIndex >= 0 && slotIndex < teamSize)
                    {
                        int compactIdx = -1;
                        int[] blueSlots = WemobaLanSession.OnlineBlueSlots;
                        if (blueSlots != null && blueSlots.Length > 0)
                        {
                            for (int i = 0; i < blueSlots.Length; i++)
                            {
                                if (blueSlots[i] == slotIndex)
                                {
                                    compactIdx = i;
                                    break;
                                }
                            }
                        }
                        else
                        {
                            compactIdx = slotIndex;
                        }
                        if (compactIdx >= 0 && battle.BlueTeam != null && battle.BlueTeam.Members != null && compactIdx < battle.BlueTeam.Members.Count)
                        {
                            return battle.BlueTeam.Members[compactIdx];
                        }
                    }
                    else if (slotIndex >= teamSize && slotIndex < teamSize * 2)
                    {
                        int compactIdx = -1;
                        int[] redSlots = WemobaLanSession.OnlineRedSlots;
                        if (redSlots != null && redSlots.Length > 0)
                        {
                            for (int i = 0; i < redSlots.Length; i++)
                            {
                                if (redSlots[i] == slotIndex)
                                {
                                    compactIdx = i;
                                    break;
                                }
                            }
                        }
                        else
                        {
                            compactIdx = slotIndex - teamSize;
                        }
                        if (compactIdx >= 0 && battle.RedTeam != null && battle.RedTeam.Members != null && compactIdx < battle.RedTeam.Members.Count)
                        {
                            return battle.RedTeam.Members[compactIdx];
                        }
                    }
                    return null;
                }

                public static void OnRoomChatBroadcast(RoomChatBroadcastData chat)
                {
                    if (chat == null || (!WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame) || string.IsNullOrEmpty(chat.Text))
                    {
                        return;
                    }

                    bool isBattleScope = (chat.Scope == "battle_team" || chat.Scope == "battle_all");
                    bool inActiveBattle = WemobaLanSession.IsOnlineGame && BattleUitls.CurrentBattle != null;

                    if (inActiveBattle || isBattleScope)
                    {
                        if (chat.Scope == "battle_team" && chat.Team != WemobaLanSession.MyTeam)
                        {
                            return;
                        }
                        if (!WemobaLanSession.IsOnlineGame)
                        {
                            return;
                        }

                        try
                        {
                            ulong senderRoleId = WemobaLanSession.GetOnlineSlotRoleId(chat.Slot);
                            bool isMasked;
                            if (WemobaLanSession.OnlineChatMaskedRoleIds.TryGetValue(senderRoleId, out isMasked) && isMasked)
                            {
                                return;
                            }

                            string senderName = chat.SenderName;
                            int resolvedHeroId = chat.HeroId;
                            if (WemobaLanSession.CurrentMatchInit != null)
                            {
                                int ts = (WemobaLanSession.CurrentMatchInit.Mode == "1v1") ? 1 :
                                         ((WemobaLanSession.CurrentMatchInit.Mode == "3v3") ? 3 : 5);
                                MatchRosterSlot rs = WemobaLanSession.FindRosterSlot(WemobaLanSession.CurrentMatchInit, chat.Slot, ts);
                                if (rs != null)
                                {
                                    if (string.IsNullOrEmpty(senderName))
                                    {
                                        senderName = rs.Nickname;
                                    }
                                    if (resolvedHeroId <= 0)
                                    {
                                        resolvedHeroId = rs.ResolvedHeroId;
                                    }
                                }
                            }
                            if (string.IsNullOrEmpty(senderName))
                            {
                                senderName = "玩家#" + (chat.Slot + 1);
                            }

                            if (BattleServerLogicCtrl.matchNameDict != null)
                            {
                                BattleServerLogicCtrl.matchNameDict[senderRoleId] = senderName;
                            }

                            BattleActor senderActor = FindBattleActorForChatSlot(chat.Slot, senderRoleId);
                            if (senderActor != null && !senderActor.IsInvalid)
                            {
                                if (senderActor.playerRoleID != senderRoleId)
                                {
                                    senderActor.playerRoleID = senderRoleId;
                                }
                                if (senderActor.roleID > 0)
                                {
                                    resolvedHeroId = senderActor.roleID;
                                }
                            }

                            string heroRoleName = (resolvedHeroId > 0)
                                ? (ActorDataBase.GetRoleName(resolvedHeroId) ?? string.Empty)
                                : string.Empty;

                            BattleChatChannel bcc = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.BattleChatChannel : null;
                            if (bcc != null)
                            {
                                bcc.Init();
                                BattleChatInfo bInfo = new BattleChatInfo();
                                bInfo.chn = (chat.Scope == "battle_all") ? EChatChn.BattleAll : EChatChn.BattleAlly;
                                bInfo.sender.id = senderRoleId;
                                bInfo.sender.name = senderName;
                                bInfo.sender.roleName = heroRoleName;
                                bInfo.text = chat.Text;
                                bcc.addChatInfo(bInfo, false);
                            }

                            if (chat.QuickId > 0 &&
                                chat.Team == WemobaLanSession.MyTeam &&
                                senderActor != null &&
                                !senderActor.IsInvalid &&
                                senderActor.actorInfo != null)
                            {
                                EnsureOnlineFastChatBubbleInitialized(senderActor.actorInfo.headInfo);
                                if (HUDRoot.inst != null)
                                {
                                    HUDRoot.inst.AddPlayerSignal(senderActor.actorInfo, chat.QuickId);
                                }
                                else if (senderActor.actorInfo.headInfo != null)
                                {
                                    senderActor.actorInfo.headInfo.ShowFastChatBubble(chat.QuickId);
                                }

                                MobaMiniMap miniMap = UnityEngine.Object.FindObjectOfType(typeof(MobaMiniMap)) as MobaMiniMap;
                                if (miniMap != null)
                                {
                                    miniMap.AddPlayerSignal(senderActor.actorInfo, chat.QuickId);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.LogWarning("[WemobaLan] OnRoomChatBroadcast (battle) warning: " + ex.Message);
                        }
                        return;
                    }

                    // Pre-battle Room Lobby & 3D Hero Select Chat
                    try
                    {
                        FChatMgr mgr = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.chatMgr : null;
                        if (mgr == null) return;

                        ulong myUid = (mgr.myPlayerId != 0UL) ? mgr.myPlayerId : WemobaLanNativeRoomUI.GetLocalRoleId();
                        bool isMe = (!string.IsNullOrEmpty(chat.SenderId) && chat.SenderId == WemobaLanSession.PlayerId);
                        ulong senderUid = isMe ? myUid : (910000UL + (ulong)(chat.Slot + 1));
                        if (!isMe && senderUid == myUid)
                        {
                            senderUid += 100UL;
                        }
                        string senderName = string.IsNullOrEmpty(chat.SenderName)
                            ? ("玩家#" + (chat.Slot + 1))
                            : chat.SenderName;

                        FChatInfo info = new FChatInfo();
                        info.chn = EChatChn.Team;
                        info.sender = new FChatPlayer(senderUid, senderName);
                        info.text = chat.Text;

                        if (mgr.dicChatPlayer != null)
                        {
                            mgr.dicChatPlayer[senderUid] = senderName;
                        }
                        mgr.addChatInfo(info, false);

                        if (WemobaLanSession.PickingHeroViaNativeUI)
                        {
                            BattleChatChannel bcc = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.BattleChatChannel : null;
                            if (bcc != null)
                            {
                                bcc.Init();
                                BattleChatInfo roomBInfo = new BattleChatInfo();
                                roomBInfo.chn = EChatChn.BattleAlly;
                                roomBInfo.sender.id = senderUid;
                                roomBInfo.sender.name = senderName;
                                // Prefix before BattleChatText measures the wrapped row.
                                roomBInfo.text = WemobaBattleChatGuard.SelectChatText(senderName, chat.Text);
                                bcc.addChatInfo(roomBInfo, false);
                                PVPHeroSelectCtrl panel = WemobaLanNativeRoomUI.ActiveHeroSelectPanel;
                                if (panel != null) WemobaBattleChatGuard.HideSelectChatHeads(panel.chatView);
                            }
                            if (chat.QuickId >= 101 && chat.QuickId <= 109 && FmodMgr.Instance != null)
                            {
                                string snd = FastChatSignalTable.QueryRoomSignalSoundPath(chat.QuickId);
                                if (!string.IsNullOrEmpty(snd))
                                {
                                    FmodMgr.Instance.PlayOneShot(snd);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[WemobaLan] OnRoomChatBroadcast warning: " + ex.Message);
                    }
                }

        // ---------------- Native Join Room Dialog (PVPRoomTipsCtrl) ----------------

        public static void OnRoomTipsShow(PVPRoomTipsCtrl ctrl)
        {
            EnsureBootstrap();
            WemobaLanNativeRoomUI.ConfigureRoomTipsDialog(ctrl);
        }

        public static void OnRoomTipsHide()
        {
            WemobaLanNativeRoomUI.WaitingForCreateSecret = false;
        }

        public static bool OnRoomTipsConfirm(PVPRoomTipsCtrl ctrl)
        {
            EnsureBootstrap();
            return WemobaLanNativeRoomUI.HandleRoomTipsConfirm(ctrl);
        }

        // ---------------- Native Custom Room Panel (PVPTeamPanelCtrl) ----------------

        public static void OnTeamPanelRefresh(PVPTeamPanelCtrl ctrl)
        {
            WemobaLanNativeRoomUI.ApplyTeamPanelLayoutAndTypography(ctrl);
            if (WemobaOfflineCustomRoom.IsActive)
            {
                WemobaOfflineCustomRoom.RefreshTeamPanel(ctrl);
                return;
            }
            if (!WemobaLanSession.IsOnlineRoom) return;
            WemobaLanNativeRoomUI.RefreshTeamPanel(ctrl);
        }

        public static bool OnTeamPanelStartMatch(PVPTeamPanelCtrl ctrl)
        {
            if (WemobaOfflineCustomRoom.IsActive)
            {
                return WemobaOfflineCustomRoom.HandleTeamPanelStartMatch(ctrl);
            }
            if (!WemobaLanSession.IsOnlineRoom) return false;
            return WemobaLanNativeRoomUI.HandleTeamPanelStartMatch(ctrl);
        }

        public static bool OnTeamPanelAuxBtn()
        {
            if (WemobaOfflineCustomRoom.IsActive)
            {
                return WemobaOfflineCustomRoom.HandleTeamPanelAuxBtn();
            }
            if (!WemobaLanSession.IsOnlineRoom) return false;
            return WemobaLanNativeRoomUI.HandleTeamPanelAuxiliaryBtn();
        }

        public static int IsLeaderOverride()
        {
            if (WemobaOfflineCustomRoom.IsActive)
            {
                return 1;
            }
            if (!WemobaLanSession.IsOnlineRoom)
            {
                return -1;
            }
            return WemobaLanSession.IsHost() ? 1 : 0;
        }

        public static bool InterceptSendTeamQuit()
        {
            if (WemobaOfflineCustomRoom.IsActive)
            {
                return WemobaOfflineCustomRoom.InterceptSendTeamQuit();
            }
            if (!WemobaLanSession.IsOnlineRoom)
            {
                return false;
            }
            WemobaLanSession.RequestLeaveRoom();
            WemobaLanNativeRoomUI.ExitRoomToOriginLobby();
            return true;
        }

        public static bool InterceptSendTeamChgPos(byte newPos1)
        {
            if (WemobaOfflineCustomRoom.IsActive)
            {
                return WemobaOfflineCustomRoom.InterceptSendTeamChgPos(newPos1);
            }
            if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.CurrentRoom == null)
            {
                return false;
            }
            int teamSize = (WemobaLanSession.CurrentRoom.Mode == "1v1") ? 1
                : ((WemobaLanSession.CurrentRoom.Mode == "3v3") ? 3 : 5);
            int targetTeam;
            int targetSlot;
            WemobaLanNativeRoomUI.UiPositionToServerTarget((int)newPos1, teamSize, out targetTeam, out targetSlot);
            WemobaLanSession.RequestSwitchSlot(targetTeam, targetSlot);
            return true;
        }

        // ---------------- Native 3D Hero Select (PVPHeroSelectCtrl) ----------------

        public static void OnHeroSelectShow(PVPHeroSelectCtrl ctrl)
        {
            if (WemobaOfflineCustomRoom.IsActive && WemobaOfflineCustomRoom.IsPickingHero)
            {
                WemobaOfflineCustomRoom.OnHeroSelectShown(ctrl);
                return;
            }
            if (!WemobaLanSession.IsOnlineRoom && ctrl != null && ctrl.boxRJ != null)
            {
                ctrl.boxRJ.SetActive(true);
            }
            WemobaLanNativeRoomUI.EnsureHeroSelectBackBtnAboveSkinList(ctrl);
            WemobaLanNativeRoomUI.OnHeroSelectShown(ctrl);
        }

        public static void OnHeroSelectHide(PVPHeroSelectCtrl ctrl)
        {
            WemobaOfflineCustomRoom.OnHeroSelectHidden(ctrl);
            WemobaLanNativeRoomUI.OnHeroSelectHidden(ctrl);
        }

        public static bool OnHeroSelectConfirm(PVPHeroSelectCtrl ctrl)
        {
            if (WemobaOfflineCustomRoom.IsActive && WemobaOfflineCustomRoom.IsPickingHero)
            {
                return WemobaOfflineCustomRoom.HandleHeroSelectConfirm(ctrl);
            }
            return WemobaLanNativeRoomUI.HandleHeroSelectConfirm(ctrl);
        }

        public static bool OnHeroSkinItemUse(HeroSkinItem item)
        {
            return WemobaLanNativeRoomUI.HandleHeroSkinItemUse(item);
        }

        // ---------------- Red-Team HUD Source Fix (red-team-hud-spec Section 4) ----------------

        public static BattleTeamType ResolveLocalBattleTeamType(BattleTeamType fallback)
        {
            if (CoreEntry.gameContext != null)
            {
                // Clear stale OwnerPlayerObjID from any previous match (e.g. Red-team LAN -> Offline/Blue)
                // before BattleCreator creates RedTeam(1..5), so GameUIUtil.isPlayer never paints an enemy green.
                CoreEntry.gameContext.OwnerPlayerObjID = 0;
            }
            if (WemobaLanSession.IsOnlineGame)
            {
                return (WemobaLanSession.MyTeam == 1)
                    ? BattleTeamType.TeamType_Blue
                    : BattleTeamType.TeamType_Red;
            }
            if (WemobaOfflineCustomRoom.IsLaunchingOrInBattle)
            {
                return (WemobaOfflineCustomRoom.PlayerTeam == 1)
                    ? BattleTeamType.TeamType_Blue
                    : BattleTeamType.TeamType_Red;
            }
            return fallback;
        }

        // ---------------- Battle Driver, Creation & Symmetric Wall Mesh Adjust ----------------

        public static BattleDriver CreateBattleDriver()
        {
            DisarmPostBattleExitWatchdog();
            WemobaHomeBgSwitcher.TrimCacheOnBattleEnter();
            WemobaHeroFixes.ResetMatchTransientState();
            WemobaEffectSanitizer.ResetMatchTransientState();
            WemobaSmartAiV2.ResetMatchState();
            WemobaTargetRingOverlay.Reset();
            WemobaSkillCancelFix.ResetMatchState();
            WemobaGraphicsQuality.SetLocalDriverPending(!WemobaLanSession.IsOnlineGame);
            if (WemobaLanSession.IsOnlineGame)
            {
                return new WemobaLanLockstepDriver();
            }
            if (WemobaOfflineCustomRoom.IsInBattle)
            {
                return new WemobaOfflineCustomDriver();
            }
            return new LocalBattleDriver();
        }

        private static uint _lastShopBuyArmId = 0u;
        private static float _lastShopBuyTime = -10f;
        private static float _lastShopSellTime = -10f;
        private static float _lastSkillUpgradeTime = -10f;
        private static int _lastSkillUpgradeId = 0;
        private static float _lastOnlineJiaXueTime = -10f;
        private static int _lastRequestedOnlineLockTargetId = 0;
        private static float _lastRequestedOnlineLockTime = -10f;
        private static int _explicitUserLockedTargetId = 0;
        private static int _localVisualPreviewTargetId = 0;
        private static readonly List<int> _onlineVisitedHeroIds = new List<int>(16);
        private static readonly List<float> _onlineVisitedHeroTimes = new List<float>(16);
        private static readonly List<int> _onlineVisitedDogfaceIds = new List<int>(32);
        private static readonly List<float> _onlineVisitedDogfaceTimes = new List<float>(32);
        private static int _lastHideVisionRefreshFrame = -1;
        private static bool _natureGrowthMethodProbed = false;
        private static MethodInfo _closedGetNatureGrowthMethod = null;
        private static int _cachedNatureGrowthMainlandId = int.MinValue;
        private static PVPNatureGrowthDesc _cachedNatureGrowthDesc = null;
        private static readonly List<BattleActor> _lockCandidateScratch = new List<BattleActor>(32);
        private static readonly List<BattleActor> _lockMinionScratch = new List<BattleActor>(24);
        private static readonly List<BattleActor> _lockBuildingScratch = new List<BattleActor>(12);
        private static List<ActorInfo> _quadRangeScratch = new List<ActorInfo>(48);

        private static void ClearOnlineLocalTargetSwitchCaches(bool resetExplicitLock)
        {
            _onlineVisitedHeroIds.Clear();
            _onlineVisitedHeroTimes.Clear();
            _onlineVisitedDogfaceIds.Clear();
            _onlineVisitedDogfaceTimes.Clear();
            if (resetExplicitLock)
            {
                _explicitUserLockedTargetId = 0;
                _lastRequestedOnlineLockTargetId = 0;
                _lastRequestedOnlineLockTime = -10f;
                _localVisualPreviewTargetId = 0;
                _lastOnlinePickInputTargetId = 0;
                _lastOnlinePickInputTime = -10f;
                _lastThreeBtnTapType = -1;
                _lastThreeBtnTapTime = -10f;
            }
        }

        public static void NotifyOnlineLocalAimCleared(int clearedTargetId, bool ownerDied)
        {
            if (ownerDied)
            {
                ClearOnlineLocalTargetSwitchCaches(true);
                return;
            }
            if (clearedTargetId > 0)
            {
                if (_explicitUserLockedTargetId == clearedTargetId &&
                    !WemobaLanLockstepDriver.HasInFlightExplicitPick(clearedTargetId))
                {
                    _explicitUserLockedTargetId = 0;
                }
                if (_lastRequestedOnlineLockTargetId == clearedTargetId &&
                    !WemobaLanLockstepDriver.HasInFlightExplicitPick(clearedTargetId))
                {
                    _lastRequestedOnlineLockTargetId = 0;
                    _lastRequestedOnlineLockTime = -10f;
                }
                if (_localVisualPreviewTargetId == clearedTargetId &&
                    !WemobaLanLockstepDriver.HasInFlightExplicitPick(clearedTargetId))
                {
                    _localVisualPreviewTargetId = 0;
                }
            }
        }

        // ---------------- v6 P0/P1 Determinism, Async Doors/Obstruct/Arrows & Vision Hooks ----------------

        public struct OnlineDoorObb
        {
            public int CenterX;
            public int CenterZ;
            public int AxisUX;
            public int AxisUZ;
            public int AxisVX;
            public int AxisVZ;
            public int HalfExtU;
            public int HalfExtV;
        }

        private struct OnlineDynamicObstruct
        {
            public bool IsRing;
            public int CenterX;
            public int CenterZ;
            public int InnerR;
            public int OuterR;
            public OnlineDoorObb Obb;
        }

        private sealed class OnlineFlyBackState
        {
            public long ElapsedD4;
            public long FlyFarD4;
            public int LastState;
        }

        private static readonly List<OnlineDoorObb> _onlineFountainDoors = new List<OnlineDoorObb>(8);
        private static readonly List<OnlineDynamicObstruct> _activeOnlineObstructs = new List<OnlineDynamicObstruct>(8);
        private static readonly Dictionary<int, bool> _sanitizedObstructInstanceIds = new Dictionary<int, bool>();
        private static bool _onlineDoorOpened = false;
        private static bool _fountainDoorsScanned = false;
        private static readonly List<Moba.Skill.FlyBackArrow> _activeOnlineFlyBackArrows = new List<Moba.Skill.FlyBackArrow>(8);
        private static readonly Dictionary<Moba.Skill.FlyBackArrow, OnlineFlyBackState> _onlineFlyBackStates = new Dictionary<Moba.Skill.FlyBackArrow, OnlineFlyBackState>();
        private static FingerGestures.Finger _normalFinger;
        private static bool _normalPulseSent;
        private static float _nextHoldNormalAttackTime = 0f;
        private static UpDownLock _holdingNormalPad;
        private static float _lastOnlineAdjustSkillDirMoveTime = -10f;

        public static bool IsOnlineDoorOpened
        {
            get { return _onlineDoorOpened; }
        }

        public static void OnOpenDoorEvent()
        {
            _onlineDoorOpened = true;
        }

        private static bool TryAddOnlineDoorObbFromTransformLocalBox(Transform tr, Vector3 localCenter, Vector3 localHalfSize)
        {
            if (tr == null)
            {
                return false;
            }
            Vector3 wc = tr.TransformPoint(localCenter);
            Vector3 wu = tr.TransformPoint(localCenter + new Vector3(localHalfSize.x, 0f, 0f)) - wc;
            Vector3 wv = tr.TransformPoint(localCenter + new Vector3(0f, 0f, localHalfSize.z)) - wc;

            int cx = (int)Math.Round((double)wc.x * 10000.0);
            int cz = (int)Math.Round((double)wc.z * 10000.0);
            long ux = (long)Math.Round((double)wu.x * 10000.0);
            long uz = (long)Math.Round((double)wu.z * 10000.0);
            long vx = (long)Math.Round((double)wv.x * 10000.0);
            long vz = (long)Math.Round((double)wv.z * 10000.0);

            long lenU = ISqrt64Hooks(ux * ux + uz * uz);
            long lenV = ISqrt64Hooks(vx * vx + vz * vz);
            if (lenU <= 0L && lenV <= 0L)
            {
                return false;
            }

            int axisUX;
            int axisUZ;
            if (lenU > 0L)
            {
                axisUX = (int)((ux * 10000L) / lenU);
                axisUZ = (int)((uz * 10000L) / lenU);
            }
            else
            {
                int rawVX = (int)((vx * 10000L) / lenV);
                int rawVZ = (int)((vz * 10000L) / lenV);
                axisUX = rawVZ;
                axisUZ = -rawVX;
            }
            int axisVX = -axisUZ;
            int axisVZ = axisUX;

            int halfU = (int)lenU;
            long projV = Math.Abs((vx * (long)axisVX + vz * (long)axisVZ) / 10000L);
            int halfV = (int)((projV > lenV) ? projV : lenV);
            if (halfU < 2000) halfU = 2000;
            if (halfV < 2000) halfV = 2000;

            for (int i = 0; i < _onlineFountainDoors.Count; i++)
            {
                OnlineDoorObb ex = _onlineFountainDoors[i];
                if (Math.Abs(ex.CenterX - cx) < 200 && Math.Abs(ex.CenterZ - cz) < 200 &&
                    Math.Abs(ex.HalfExtU - halfU) < 200 && Math.Abs(ex.HalfExtV - halfV) < 200)
                {
                    return true;
                }
            }

            OnlineDoorObb obb;
            obb.CenterX = cx;
            obb.CenterZ = cz;
            obb.AxisUX = axisUX;
            obb.AxisUZ = axisUZ;
            obb.AxisVX = axisVX;
            obb.AxisVZ = axisVZ;
            obb.HalfExtU = halfU;
            obb.HalfExtV = halfV;
            _onlineFountainDoors.Add(obb);
            return true;
        }

        public static void RegisterOnlineFountainDoor(CtrlElement ctrl)
        {
            if (!WemobaLanSession.IsOnlineGame || ctrl == null)
            {
                return;
            }
            if ((int)ctrl.behavior != 1)
            {
                return;
            }
            if (ctrl.eventName != "OpenDoor" || ctrl.target == null)
            {
                return;
            }
            try
            {
                GameObject doorGo = ctrl.target;
                bool recorded = false;
                Component[] obs = doorGo.GetComponentsInChildren(typeof(NavMeshObstacle), true);
                if (obs != null)
                {
                    for (int i = 0; i < obs.Length; i++)
                    {
                        Behaviour ob = obs[i] as Behaviour;
                        if (ob != null)
                        {
                            // Disable C++ async NavMeshObstacle carving immediately; keep visual door mesh until OpenDoor()
                            ob.enabled = false;
                        }
                    }
                }

                Component[] boxCols = doorGo.GetComponentsInChildren(typeof(BoxCollider), true);
                if (boxCols != null)
                {
                    for (int i = 0; i < boxCols.Length; i++)
                    {
                        BoxCollider bc = boxCols[i] as BoxCollider;
                        if (bc == null) continue;
                        if (TryAddOnlineDoorObbFromTransformLocalBox(bc.transform, bc.center, bc.size * 0.5f))
                        {
                            recorded = true;
                        }
                    }
                }

                if (!recorded)
                {
                    Component[] meshFilters = doorGo.GetComponentsInChildren(typeof(MeshFilter), true);
                    if (meshFilters != null)
                    {
                        for (int i = 0; i < meshFilters.Length; i++)
                        {
                            MeshFilter mf = meshFilters[i] as MeshFilter;
                            if (mf == null || mf.sharedMesh == null) continue;
                            Bounds lb = mf.sharedMesh.bounds;
                            if (TryAddOnlineDoorObbFromTransformLocalBox(mf.transform, lb.center, lb.extents))
                            {
                                recorded = true;
                            }
                        }
                    }
                }

                if (!recorded)
                {
                    Component[] cols = doorGo.GetComponentsInChildren(typeof(Collider), true);
                    if (cols != null)
                    {
                        for (int i = 0; i < cols.Length; i++)
                        {
                            Collider c = cols[i] as Collider;
                            if (c == null) continue;
                            Bounds wb = c.bounds;
                            OnlineDoorObb obb;
                            obb.CenterX = (int)Math.Round((double)wb.center.x * 10000.0);
                            obb.CenterZ = (int)Math.Round((double)wb.center.z * 10000.0);
                            obb.AxisUX = 10000;
                            obb.AxisUZ = 0;
                            obb.AxisVX = 0;
                            obb.AxisVZ = 10000;
                            obb.HalfExtU = Math.Max(2000, (int)Math.Round((double)wb.extents.x * 10000.0));
                            obb.HalfExtV = Math.Max(2000, (int)Math.Round((double)wb.extents.z * 10000.0));
                            _onlineFountainDoors.Add(obb);
                            recorded = true;
                        }
                    }
                }

                if (!recorded && obs != null)
                {
                    // Unity 4.7.1f1 stripped UnityEngine.NavMeshObstacle inherits Behaviour with no managed radius/size properties.
                    for (int i = 0; i < obs.Length; i++)
                    {
                        NavMeshObstacle nmo = obs[i] as NavMeshObstacle;
                        if (nmo == null) continue;
                        if (TryAddOnlineDoorObbFromTransformLocalBox(nmo.transform, Vector3.zero, new Vector3(0.5f, 0f, 0.5f)))
                        {
                            recorded = true;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        public static void ScanAndDisableOnlineFountainDoors()
        {
            if (_fountainDoorsScanned || !WemobaLanSession.IsOnlineGame)
            {
                return;
            }
            _fountainDoorsScanned = true;
            // CtrlElement extends System.Object and is hooked directly in CtrlElement::RegisterEvent().
        }

        private static bool SegmentIntersectsObb2D(
            long prevU, long prevV,
            long nextU, long nextV,
            long halfU, long halfV)
        {
            if (Math.Abs(nextU) <= halfU && Math.Abs(nextV) <= halfV)
            {
                return true;
            }
            long minU = (prevU < nextU) ? prevU : nextU;
            long maxU = (prevU > nextU) ? prevU : nextU;
            long minV = (prevV < nextV) ? prevV : nextV;
            long maxV = (prevV > nextV) ? prevV : nextV;
            if (maxU < -halfU || minU > halfU || maxV < -halfV || minV > halfV)
            {
                return false;
            }
            long du = nextU - prevU;
            long dv = nextV - prevV;
            // Liang-Barsky slab intersection in integer rational form [0, 1]
            long t0Num = 0L;
            long t0Den = 1L;
            long t1Num = 1L;
            long t1Den = 1L;

            for (int edge = 0; edge < 4; edge++)
            {
                long p;
                long q;
                if (edge == 0) { p = -du; q = prevU + halfU; }
                else if (edge == 1) { p = du; q = halfU - prevU; }
                else if (edge == 2) { p = -dv; q = prevV + halfV; }
                else { p = dv; q = halfV - prevV; }

                if (p == 0L)
                {
                    if (q < 0L) return false;
                }
                else if (p < 0L)
                {
                    long num = -q;
                    long den = -p;
                    if (num * t0Den > t0Num * den)
                    {
                        t0Num = num;
                        t0Den = den;
                    }
                }
                else
                {
                    long num = q;
                    long den = p;
                    if (num * t1Den < t1Num * den)
                    {
                        t1Num = num;
                        t1Den = den;
                    }
                }
                if (t0Num * t1Den > t1Num * t0Den)
                {
                    return false;
                }
            }
            return true;
        }

        private static LogicVector3 ClampMoveAgainstObb2D(OnlineDoorObb obb, LogicVector3 prevPos, LogicVector3 curNext)
        {
            long halfU = (long)obb.HalfExtU;
            long halfV = (long)obb.HalfExtV;

            long pDx = (long)prevPos.x - (long)obb.CenterX;
            long pDz = (long)prevPos.z - (long)obb.CenterZ;
            long prevU = (pDx * (long)obb.AxisUX + pDz * (long)obb.AxisUZ) / 10000L;
            long prevV = (pDx * (long)obb.AxisVX + pDz * (long)obb.AxisVZ) / 10000L;
            if (Math.Abs(prevU) <= halfU && Math.Abs(prevV) <= halfV)
            {
                return curNext;
            }

            long nDx = (long)curNext.x - (long)obb.CenterX;
            long nDz = (long)curNext.z - (long)obb.CenterZ;
            long nextU = (nDx * (long)obb.AxisUX + nDz * (long)obb.AxisUZ) / 10000L;
            long nextV = (nDx * (long)obb.AxisVX + nDz * (long)obb.AxisVZ) / 10000L;
            if (!SegmentIntersectsObb2D(prevU, prevV, nextU, nextV, halfU, halfV))
            {
                return curNext;
            }

            // Clamp in 2D OBB local space to permit smooth diagonal sliding parallel to angled walls/doors
            bool outsideU = Math.Abs(prevU) > halfU;
            bool outsideV = Math.Abs(prevV) > halfV;
            long clampedU = nextU;
            long clampedV = nextV;
            if (outsideV && !outsideU)
            {
                clampedV = (prevV > 0L) ? (halfV + 10L) : -(halfV + 10L);
            }
            else if (outsideU && !outsideV)
            {
                clampedU = (prevU > 0L) ? (halfU + 10L) : -(halfU + 10L);
            }
            else
            {
                long penU = Math.Abs(prevU) - halfU;
                long penV = Math.Abs(prevV) - halfV;
                if (penV >= penU)
                {
                    clampedV = (prevV > 0L) ? (halfV + 10L) : -(halfV + 10L);
                }
                else
                {
                    clampedU = (prevU > 0L) ? (halfU + 10L) : -(halfU + 10L);
                }
            }

            int wx = obb.CenterX + (int)((clampedU * (long)obb.AxisUX + clampedV * (long)obb.AxisVX) / 10000L);
            int wz = obb.CenterZ + (int)((clampedU * (long)obb.AxisUZ + clampedV * (long)obb.AxisVZ) / 10000L);
            return new LogicVector3(wx, curNext.y, wz);
        }

        private static LogicVector3 ClampMoveAgainstRing2D(OnlineDynamicObstruct ring, LogicVector3 prevPos, LogicVector3 curNext)
        {
            long pDx = (long)prevPos.x - (long)ring.CenterX;
            long pDz = (long)prevPos.z - (long)ring.CenterZ;
            long prevDist = ISqrt64Hooks(pDx * pDx + pDz * pDz);

            long nDx = (long)curNext.x - (long)ring.CenterX;
            long nDz = (long)curNext.z - (long)ring.CenterZ;
            long nextDist = ISqrt64Hooks(nDx * nDx + nDz * nDz);

            long innerR = (long)ring.InnerR;
            long outerR = (long)ring.OuterR;

            if (prevDist <= innerR && nextDist > innerR)
            {
                long targetR = (innerR > 10L) ? (innerR - 10L) : 0L;
                int wx = ring.CenterX + (int)((nDx * targetR) / nextDist);
                int wz = ring.CenterZ + (int)((nDz * targetR) / nextDist);
                return new LogicVector3(wx, curNext.y, wz);
            }
            if (prevDist >= outerR && nextDist < outerR && nextDist > 0L)
            {
                long targetR = outerR + 10L;
                int wx = ring.CenterX + (int)((nDx * targetR) / nextDist);
                int wz = ring.CenterZ + (int)((nDz * targetR) / nextDist);
                return new LogicVector3(wx, curNext.y, wz);
            }
            return curNext;
        }

        public static LogicVector3 ClampOnlineFountainDoorMove(BattleActor actor, LogicVector3 prevPos, LogicVector3 nextPos)
        {
            if (!WemobaLanSession.IsOnlineGame || actor == null || actor.ActorType != 0)
            {
                return nextPos;
            }
            LogicVector3 curNext = nextPos;
            if (!_onlineDoorOpened)
            {
                int doorCount = _onlineFountainDoors.Count;
                for (int i = 0; i < doorCount; i++)
                {
                    curNext = ClampMoveAgainstObb2D(_onlineFountainDoors[i], prevPos, curNext);
                }
            }
            int obsCount = _activeOnlineObstructs.Count;
            for (int i = 0; i < obsCount; i++)
            {
                OnlineDynamicObstruct dynObs = _activeOnlineObstructs[i];
                if (dynObs.IsRing)
                {
                    curNext = ClampMoveAgainstRing2D(dynObs, prevPos, curNext);
                }
                else
                {
                    curNext = ClampMoveAgainstObb2D(dynObs.Obb, prevPos, curNext);
                }
            }
            return curNext;
        }

        // W7 [P0 #95 霜狼酋长 2技能推墙 + 吕布/霜狼大招动态墙]: Pure 64-bit integer Liang-Barsky OBB & Ring raycasts
        private static bool RaycastSegmentObb2D(
            OnlineDoorObb obb,
            LogicVector3 src,
            LogicVector3 dst,
            out long bestTD4)
        {
            bestTD4 = 10000L;
            long halfU = (long)obb.HalfExtU;
            long halfV = (long)obb.HalfExtV;

            long sDx = (long)src.x - (long)obb.CenterX;
            long sDz = (long)src.z - (long)obb.CenterZ;
            long srcU = (sDx * (long)obb.AxisUX + sDz * (long)obb.AxisUZ) / 10000L;
            long srcV = (sDx * (long)obb.AxisVX + sDz * (long)obb.AxisVZ) / 10000L;

            long dDx = (long)dst.x - (long)obb.CenterX;
            long dDz = (long)dst.z - (long)obb.CenterZ;
            long dstU = (dDx * (long)obb.AxisUX + dDz * (long)obb.AxisUZ) / 10000L;
            long dstV = (dDx * (long)obb.AxisVX + dDz * (long)obb.AxisVZ) / 10000L;

            if (Math.Abs(srcU) <= halfU && Math.Abs(srcV) <= halfV)
            {
                return false;
            }

            long du = dstU - srcU;
            long dv = dstV - srcV;
            long t0Num = 0L;
            long t0Den = 1L;
            long t1Num = 1L;
            long t1Den = 1L;

            for (int edge = 0; edge < 4; edge++)
            {
                long p;
                long q;
                if (edge == 0) { p = -du; q = srcU + halfU; }
                else if (edge == 1) { p = du; q = halfU - srcU; }
                else if (edge == 2) { p = -dv; q = srcV + halfV; }
                else { p = dv; q = halfV - srcV; }

                if (p == 0L)
                {
                    if (q < 0L) return false;
                }
                else if (p < 0L)
                {
                    long num = -q;
                    long den = -p;
                    if (num * t0Den > t0Num * den)
                    {
                        t0Num = num;
                        t0Den = den;
                    }
                }
                else
                {
                    long num = q;
                    long den = p;
                    if (num * t1Den < t1Num * den)
                    {
                        t1Num = num;
                        t1Den = den;
                    }
                }
                if (t0Num * t1Den > t1Num * t0Den)
                {
                    return false;
                }
            }

            if (t0Den <= 0L || t0Num < 0L || t0Num > t0Den)
            {
                return false;
            }
            bestTD4 = (t0Num * 10000L) / t0Den;
            return true;
        }

        private static bool RaycastSegmentRing2D(
            OnlineDynamicObstruct ring,
            LogicVector3 src,
            LogicVector3 dst,
            out long bestTD4)
        {
            bestTD4 = 10000L;
            long sx = ((long)src.x - (long)ring.CenterX) / 100L;
            long sz = ((long)src.z - (long)ring.CenterZ) / 100L;
            long dx = ((long)dst.x - (long)src.x) / 100L;
            long dz = ((long)dst.z - (long)src.z) / 100L;
            long a = dx * dx + dz * dz;
            if (a <= 0L) return false;

            long srcR2 = sx * sx + sz * sz;
            long innerR = (long)ring.InnerR / 100L;
            long outerR = (long)ring.OuterR / 100L;

            long targetR;
            bool crossingOutward;
            if (srcR2 <= innerR * innerR)
            {
                targetR = innerR;
                crossingOutward = true;
            }
            else if (srcR2 >= outerR * outerR)
            {
                targetR = outerR;
                crossingOutward = false;
            }
            else
            {
                return false;
            }

            long b = 2L * (sx * dx + sz * dz);
            long c = srcR2 - targetR * targetR;
            long disc = b * b - 4L * a * c;
            if (disc < 0L) return false;

            long sqrtDisc = ISqrt64Hooks(disc);
            long num = crossingOutward ? (-b + sqrtDisc) : (-b - sqrtDisc);
            long den = 2L * a;
            if (den <= 0L || num < 0L || num > den) return false;

            bestTD4 = (num * 10000L) / den;
            return true;
        }

        private static bool RaycastOnlineDynamicObstructs(
            LogicVector3 srcD4,
            LogicVector3 dstD4,
            out LogicVector3 hitD4)
        {
            hitD4 = dstD4;
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            bool anyHit = false;
            long minTD4 = 10001L;

            if (!_onlineDoorOpened)
            {
                int doorCount = _onlineFountainDoors.Count;
                for (int i = 0; i < doorCount; i++)
                {
                    long tD4;
                    if (RaycastSegmentObb2D(_onlineFountainDoors[i], srcD4, dstD4, out tD4) && tD4 < minTD4)
                    {
                        minTD4 = tD4;
                        anyHit = true;
                    }
                }
            }

            int obsCount = _activeOnlineObstructs.Count;
            for (int i = 0; i < obsCount; i++)
            {
                OnlineDynamicObstruct dynObs = _activeOnlineObstructs[i];
                long tD4;
                bool hit = dynObs.IsRing
                    ? RaycastSegmentRing2D(dynObs, srcD4, dstD4, out tD4)
                    : RaycastSegmentObb2D(dynObs.Obb, srcD4, dstD4, out tD4);
                if (hit && tD4 < minTD4)
                {
                    minTD4 = tD4;
                    anyHit = true;
                }
            }

            if (!anyHit) return false;

            long segDx = (long)dstD4.x - (long)srcD4.x;
            long segDy = (long)dstD4.y - (long)srcD4.y;
            long segDz = (long)dstD4.z - (long)srcD4.z;
            long segLen = ISqrt64Hooks(segDx * segDx + segDz * segDz);
            long hitDist = (segLen * minTD4) / 10000L;
            if (hitDist > 1000L) hitDist -= 1000L;
            else hitDist = 0L;

            if (segLen > 0L)
            {
                hitD4 = new LogicVector3(
                    srcD4.x + (int)((segDx * hitDist) / segLen),
                    srcD4.y + (int)((segDy * hitDist) / segLen),
                    srcD4.z + (int)((segDz * hitDist) / segLen)
                );
            }
            else
            {
                hitD4 = srcD4;
            }
            return true;
        }

        public static bool ResolveCanReachPositionEx(Moba.MeshMap.MeshMapMgr meshMap, Vector3 src, ref Vector3 dst)
        {
            LogicVector3 srcD4 = LogicVector3.FromFloat(src);
            LogicVector3 dstD4 = LogicVector3.FromFloat(dst);
            Vector3 qSrc = srcD4.ToFloat();
            Vector3 qDst = dstD4.ToFloat();

            NavMeshHit navHit;
            bool hit = NavMesh.Raycast(qSrc, qDst, out navHit, -1);

            if (!hit && meshMap != null && meshMap.mMapBaseY != null)
            {
                Vector3 adjSrc = qSrc;
                Vector3 adjDst = qDst;
                adjSrc.y = meshMap.mMapBaseY.GetBaseYAndAdjust(qSrc);
                adjDst.y = meshMap.mMapBaseY.GetBaseYAndAdjust(qDst);
                adjSrc = LogicVector3.FromFloat(adjSrc).ToFloat();
                adjDst = LogicVector3.FromFloat(adjDst).ToFloat();
                hit = NavMesh.Raycast(adjSrc, adjDst, out navHit, -1);
                if (!hit)
                {
                    NavMeshHit snapSrc;
                    if (NavMesh.SamplePosition(adjSrc, out snapSrc, 1.0f, -1))
                    {
                        Vector3 sSrc = LogicVector3.FromFloat(snapSrc.position).ToFloat();
                        hit = NavMesh.Raycast(sSrc, adjDst, out navHit, -1);
                    }
                }
            }

            LogicVector3 bestDstD4 = hit ? LogicVector3.FromFloat(navHit.position) : dstD4;

            LogicVector3 dynHitD4;
            if (RaycastOnlineDynamicObstructs(srcD4, bestDstD4, out dynHitD4))
            {
                bestDstD4 = dynHitD4;
                hit = true;
            }

            if (hit)
            {
                dst = bestDstD4.ToFloat();
            }
            return hit;
        }

        public static Vector3 ResolveCanReachPosition(Moba.MeshMap.MeshMapMgr meshMap, Vector3 src, Vector3 dst)
        {
            ResolveCanReachPositionEx(meshMap, src, ref dst);
            return dst;
        }

        public static void OnPreHeroTimeMoveFlyLogicFinished(Moba.Skill.HeroTimeMove node)
        {
            WemobaHeroFixes.OnPreHeroTimeMoveFlyLogicFinished(node);
        }

        public static bool ShouldBlockBevHeroCondStand(Moba.BevNodeInputParam input)
        {
            return WemobaHeroFixes.ShouldBlockBevHeroCondStand(input);
        }

        public static bool HasMovePosCmdBreakingBevActionSkill(Moba.AICmdSystem cmdSys, Moba.Bev_Command cmd, Moba.BevNodeInputParam input)
        {
            return WemobaHeroFixes.HasMovePosCmdBreakingBevActionSkill(cmdSys, cmd, input);
        }

        public static long ScaleBuildingApBonusDmg(MAMI_Logic.DamageCalculator dc, long rawBonus)
        {
            return WemobaHeroFixes.ScaleBuildingApBonusDmg(dc, rawBonus);
        }

        // W2: Pure visual-layer VFX pool & near-clip giant-fog guardrail hooks
        public static void OnPreEffectPlayerPlayPos(Moba.EffectPlayer ep)
        {
            WemobaEffectSanitizer.OnPreEffectPlayerPlayPos(ep);
        }

        public static void OnPostReplayEffect(PoolResItem item, Vector3 pos, GameObject parent)
        {
            WemobaEffectSanitizer.OnPostReplayEffect(item, pos, parent);
        }

        public static void OnPostEffectPlayerRecycle(Moba.EffectPlayer ep)
        {
            WemobaEffectSanitizer.OnPostEffectPlayerRecycle(ep);
        }

        public static void OnPostEffectPlayerLateUpdate(Moba.EffectPlayer ep)
        {
            WemobaEffectSanitizer.OnPostEffectPlayerLateUpdate(ep);
        }

        // A.1: BattleAIGankGroupSystem::CheckGankGroupStatus symmetric local-owner & human-member checks
        public static bool ShouldSkipGankGroupNullLocalOwner(BattleActor localOwner)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            return localOwner == null;
        }

        public static bool ShouldSkipGankGroupMember(BattleActor localOwner, BattleActor member)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return member != null && IsHumanControlledOperationActor(member);
            }
            if (localOwner != null && localOwner == member)
            {
                Battle b = localOwner.OwnerBattle;
                bool isAuto = (b != null && b.IsAutoBattle());
                if (!isAuto && !localOwner.GetPVPMobaHostAI())
                {
                    return true;
                }
            }
            return false;
        }

        // A.2: ActorAIVisual::CheckDistanceActorVisual & ActorAIHeroVisual::GetTargetPosNearsetBattleActor
        public static bool ShouldSkipPassiveAICandidate(BattleActor owner, BattleActor candidate)
        {
            if (candidate == null || !candidate.GetPassiveAI())
            {
                return false;
            }
            if (WemobaLanSession.IsOnlineGame)
            {
                // Human-controlled heroes can hit passive jungle monsters; AI/bots skip them symmetrically on all 10 peers.
                return !IsHumanControlledOperationActor(owner);
            }
            return BattleUitls.GetOwnerControlledActor() != owner;
        }

        // A.3b: BattleObstruct::Update -> FrameTick deterministic notify + disable async C++ NavMeshObstacle carving
        // (v9.6: LvBu Ult 2000 & Frostwolf Ult 2001 prefabs embed 10~16 carving NavMeshObstacle cubes whose
        // async render-frame DetourTileCache carving caused pos desyncs across phones with different FPS!)
        public static bool ShouldSkipBattleObstructRenderNotify()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        private static void DisableObstructNavMeshCarving(BattleObstruct obs)
        {
            if (obs == null || obs.actorInfo == null || obs.actorInfo.sceneObj == null)
            {
                return;
            }
            GameObject go = obs.actorInfo.sceneObj;
            int instId = go.GetInstanceID();
            if (_sanitizedObstructInstanceIds.ContainsKey(instId))
            {
                return;
            }
            try
            {
                Component[] nmos = go.GetComponentsInChildren(typeof(NavMeshObstacle), true);
                if (nmos != null)
                {
                    for (int i = 0; i < nmos.Length; i++)
                    {
                        Behaviour b = nmos[i] as Behaviour;
                        if (b != null)
                        {
                            b.enabled = false;
                        }
                    }
                }
                _sanitizedObstructInstanceIds[instId] = true;
            }
            catch
            {
            }
        }

        private static void CollectTeamActiveBattleObstructs(BattleTeam team)
        {
            if (team == null || team.Members == null)
            {
                return;
            }
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || a.IsInvalid || a.ActorType != 17)
                {
                    continue;
                }
                BattleObstruct obs = a as BattleObstruct;
                if (obs == null || obs.actorInfo == null || obs.actorInfo.IsDead())
                {
                    continue;
                }
                DisableObstructNavMeshCarving(obs);

                LogicTransform lt = obs.actorInfo.Transform;
                if (lt == null)
                {
                    continue;
                }
                LogicVector3 pos = lt.position;
                OnlineDynamicObstruct entry = default(OnlineDynamicObstruct);
                if (obs.roleID == 2000)
                {
                    // LvBu Ult (LvBu_skilla03_state): 16 cubes forming R=5.4m ring wall
                    entry.IsRing = true;
                    entry.CenterX = pos.x;
                    entry.CenterZ = pos.z;
                    entry.InnerR = 46000;
                    entry.OuterR = 62000;
                }
                else
                {
                    // Frostwolf Ult (2001 weijingnvhanzi_skilla03_shiqiang) & generic BattleObstruct:
                    // 10 cubes forming an 8.4m x 2.4m curved wall oriented by pure integer D4 faceToD4
                    long fx = (long)lt.faceToD4.x;
                    long fz = (long)lt.faceToD4.z;
                    long flen = ISqrt64Hooks(fx * fx + fz * fz);
                    int vx;
                    int vz;
                    if (flen > 0L)
                    {
                        vx = (int)((fx * 10000L) / flen);
                        vz = (int)((fz * 10000L) / flen);
                    }
                    else
                    {
                        vx = 0;
                        vz = 10000;
                    }
                    int ux = vz;
                    int uz = -vx;
                    OnlineDoorObb obb;
                    obb.CenterX = pos.x - (int)((5000L * (long)vx) / 10000L);
                    obb.CenterZ = pos.z - (int)((5000L * (long)vz) / 10000L);
                    obb.AxisUX = ux;
                    obb.AxisUZ = uz;
                    obb.AxisVX = vx;
                    obb.AxisVZ = vz;
                    obb.HalfExtU = 42000;
                    obb.HalfExtV = 12000;
                    entry.IsRing = false;
                    entry.Obb = obb;
                }
                _activeOnlineObstructs.Add(entry);
            }
        }

        public static void ScanAndSanitizeActiveBattleObstructs(Battle battle)
        {
            _activeOnlineObstructs.Clear();
            if (!WemobaLanSession.IsOnlineGame || battle == null)
            {
                return;
            }
            CollectTeamActiveBattleObstructs(battle.BlueTeam);
            CollectTeamActiveBattleObstructs(battle.RedTeam);
        }

        public static void OnBattleObstructFrameTick(BattleObstruct obs)
        {
            if (!WemobaLanSession.IsOnlineGame || obs == null)
            {
                return;
            }
            DisableObstructNavMeshCarving(obs);
            if (obs.mNotifyCount < 1)
            {
                obs.mNotifyCount++;
                obs.NotifyDynamicObstructSystem();
            }
        }

        // A.3c / v7 C.1: Pure-LogicVector3 CreateFlyArrow (Back) & FlyBackArrow full state machine (0 mEffectObj dependency)
        public static bool ShouldSkipRenderFrameArrowUpdate()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static void OnCreateFlyArrowFrameTick(Moba.Skill.CreateFlyArrow arrow)
        {
            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            OnCreateFlyArrowFrameTickDelta(arrow, 10000L / (long)fps);
        }

        public static void OnCreateFlyArrowFrameTickDelta(Moba.Skill.CreateFlyArrow arrow, long lLogicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame || arrow == null)
            {
                return;
            }
            if ((int)arrow.mState == 1)
            {
                arrow.mCurrentPos = arrow.mPos;
                return;
            }
            if ((int)arrow.mState != 3)
            {
                return;
            }
            BattleActor backActor = arrow.mBackActor;
            if (backActor == null || backActor.IsInvalid || backActor.actorInfo == null)
            {
                arrow.EnterBackFinish();
                return;
            }
            long effDtD4 = lLogicDeltaTime;
            if (effDtD4 <= 0L)
            {
                int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
                effDtD4 = 10000L / (long)fps;
            }
            LogicVector3 curPos = (arrow.mArrowActor != null && arrow.mArrowActor.mTransform != null)
                ? arrow.mArrowActor.mTransform.position
                : arrow.mPos;
            LogicVector3 targetPos = backActor.actorInfo.Position;
            long dx = (long)targetPos.x - (long)curPos.x;
            long dz = (long)targetPos.z - (long)curPos.z;
            long distD4 = ISqrt64Hooks(dx * dx + dz * dz);
            long stepD4 = (effDtD4 * (long)arrow.mBackSpeed) / 10000L;
            if (stepD4 <= 0L || distD4 < stepD4)
            {
                LogicVector3 finalPos = new LogicVector3(targetPos.x, curPos.y, targetPos.z);
                arrow.mLastPos = curPos;
                arrow.mPos = finalPos;
                arrow.mCurrentPos = finalPos;
                if (arrow.mArrowActor != null && arrow.mArrowActor.mTransform != null)
                {
                    arrow.mArrowActor.mTransform.position = finalPos;
                }
                if (arrow.mEffectObj != null)
                {
                    arrow.mEffectObj.transform.position = finalPos.ToFloat();
                }
                arrow.EnterBackFinish();
                return;
            }

            int nx = curPos.x + (int)((dx * stepD4) / distD4);
            int nz = curPos.z + (int)((dz * stepD4) / distD4);
            LogicVector3 nextPos = new LogicVector3(nx, curPos.y, nz);
            arrow.mLastPos = curPos;
            arrow.mPos = nextPos;
            arrow.mCurrentPos = nextPos;
            if (arrow.mArrowActor != null && arrow.mArrowActor.mTransform != null)
            {
                arrow.mArrowActor.mTransform.position = nextPos;
            }
            if (arrow.mEffectObj != null)
            {
                arrow.mEffectObj.transform.position = nextPos.ToFloat();
            }
        }

        public static void OnFlyBackArrowStart(Moba.Skill.FlyBackArrow arrow)
        {
            if (!WemobaLanSession.IsOnlineGame || arrow == null)
            {
                return;
            }
            if (!_activeOnlineFlyBackArrows.Contains(arrow))
            {
                _activeOnlineFlyBackArrows.Add(arrow);
            }
            OnlineFlyBackState st;
            if (!_onlineFlyBackStates.TryGetValue(arrow, out st) || st == null)
            {
                st = new OnlineFlyBackState();
                _onlineFlyBackStates[arrow] = st;
            }
            st.ElapsedD4 = 0L;
            st.FlyFarD4 = 0L;
            st.LastState = (int)arrow._State;
            if (arrow.mArrowActor != null && arrow.mArrowActor.mTransform != null)
            {
                arrow.mArrowActor.mTransform.position = arrow._Pos;
            }
            if (arrow.mEffectObj != null)
            {
                arrow.mEffectObj.transform.position = arrow._Pos.ToFloat();
            }
        }

        public static void OnFlyBackArrowEndOrReset(Moba.Skill.FlyBackArrow arrow)
        {
            if (arrow == null)
            {
                return;
            }
            _activeOnlineFlyBackArrows.Remove(arrow);
            _onlineFlyBackStates.Remove(arrow);
        }

        private static void TransitionFlyBackArrowToBackStartDeterministic(Moba.Skill.FlyBackArrow a, OnlineFlyBackState st)
        {
            if (a.mFloatingTime > 0 && (int)a._State == 1)
            {
                a._State = (Moba.Skill.FlyBackArrow.FAState)2;
                a._GraphicTime = 0f;
                st.ElapsedD4 = 0L;
                st.LastState = 2;
                return;
            }
            a._State = (Moba.Skill.FlyBackArrow.FAState)4;
            a._GraphicTime = 0f;
            st.ElapsedD4 = 0L;
            st.LastState = 4;
            if (a._IntervalTime > 0 && a.mBackSpeed > 0 && a.mArrowSpeed > 0)
            {
                a._IntervalTime = (int)(((long)a._IntervalTime * (long)a.mArrowSpeed) / (long)a.mBackSpeed);
            }
        }

        private static void TransitionFlyBackArrowFlyFinishDeterministic(Moba.Skill.FlyBackArrow a, OnlineFlyBackState st)
        {
            if (a.bFlyFinished)
            {
                return;
            }
            a.bFlyFinished = true;
            if (a.mOnFinishOut != null)
            {
                a.mOnFinishOut.Go(a, null);
            }
            if (a.mBackActor != null)
            {
                TransitionFlyBackArrowToBackStartDeterministic(a, st);
            }
            else
            {
                a.EnterEndWait();
                st.ElapsedD4 = 0L;
                st.LastState = (int)a._State;
            }
        }

        private static void StepSingleOnlineFlyBackArrow(Moba.Skill.FlyBackArrow a, OnlineFlyBackState st, long dtD4)
        {
            int curState = (int)a._State;
            if (curState != st.LastState)
            {
                st.ElapsedD4 = 0L;
                st.LastState = curState;
            }

            if (curState == 1)
            {
                // 1: Fly
                st.ElapsedD4 += dtD4;
                bool reachedEnd = false;
                long effDtD4 = dtD4;
                if (a.mMaxFlyTime > 0 && st.ElapsedD4 > (long)a.mMaxFlyTime)
                {
                    reachedEnd = true;
                    long overshoot = st.ElapsedD4 - (long)a.mMaxFlyTime;
                    effDtD4 = dtD4 - overshoot;
                    if (effDtD4 < 0L) effDtD4 = 0L;
                }

                long stepDistD4;
                if (a._NowSpeed < a.mArrowSpeed)
                {
                    int nextSpeed = a._NowSpeed + a._AccPerTick;
                    if (nextSpeed > a.mArrowSpeed) nextSpeed = a.mArrowSpeed;
                    long avgSpeed = ((long)a._NowSpeed + (long)nextSpeed) / 2L;
                    stepDistD4 = (avgSpeed * effDtD4) / 10000L;
                    a._NowSpeed = nextSpeed;
                }
                else
                {
                    stepDistD4 = ((long)a.mArrowSpeed * effDtD4) / 10000L;
                }

                if (a.mMaxDist > 0)
                {
                    if (st.FlyFarD4 + stepDistD4 > (long)a.mMaxDist)
                    {
                        stepDistD4 = (long)a.mMaxDist - st.FlyFarD4;
                        if (stepDistD4 < 0L) stepDistD4 = 0L;
                        st.FlyFarD4 = (long)a.mMaxDist;
                        reachedEnd = true;
                    }
                    else
                    {
                        st.FlyFarD4 += stepDistD4;
                    }
                }

                if (stepDistD4 > 0L)
                {
                    int dx = (int)(((long)a._Face.x * stepDistD4) / 10000L);
                    int dy = (int)(((long)a._Face.y * stepDistD4) / 10000L);
                    int dz = (int)(((long)a._Face.z * stepDistD4) / 10000L);
                    a._Pos = new LogicVector3(a._Pos.x + dx, a._Pos.y + dy, a._Pos.z + dz);
                }
                if (a.mArrowActor != null && a.mArrowActor.mTransform != null)
                {
                    a.mArrowActor.mTransform.position = a._Pos;
                }
                if (a.mEffectObj != null)
                {
                    a.mEffectObj.transform.position = a._Pos.ToFloat();
                }
                if (reachedEnd)
                {
                    TransitionFlyBackArrowFlyFinishDeterministic(a, st);
                }
                int stateBeforeHit = (int)a._State;
                a.FindHitTarget(dtD4);
                if ((int)a._State != stateBeforeHit)
                {
                    if (!a.bFlyFinished && ((int)a._State == 2 || (int)a._State == 4))
                    {
                        st.ElapsedD4 = 0L;
                    }
                    else if ((int)a._State != stateBeforeHit)
                    {
                        st.ElapsedD4 = 0L;
                    }
                    st.LastState = (int)a._State;
                }
            }
            else if (curState == 2)
            {
                // 2: Float
                st.ElapsedD4 += dtD4;
                if (st.ElapsedD4 > (long)a.mFloatingTime)
                {
                    TransitionFlyBackArrowToBackStartDeterministic(a, st);
                }
                int stateBeforeHit = (int)a._State;
                a.FindHitTarget(dtD4);
                if ((int)a._State != stateBeforeHit)
                {
                    st.ElapsedD4 = 0L;
                    st.LastState = (int)a._State;
                }
            }
            else if (curState == 4)
            {
                // 4: Back
                BattleActor backActor = a.mBackActor;
                if (backActor == null || backActor.IsInvalid || backActor.actorInfo == null)
                {
                    a.EnterBackFinish();
                    st.ElapsedD4 = 0L;
                    st.LastState = (int)a._State;
                    return;
                }
                LogicVector3 targetPos = backActor.actorInfo.Position;
                LogicVector3 curPos = a._Pos;
                long dx = (long)targetPos.x - (long)curPos.x;
                long dz = (long)targetPos.z - (long)curPos.z;
                long distD4 = ISqrt64Hooks(dx * dx + dz * dz);
                long stepD4 = ((long)a.mBackSpeed * dtD4) / 10000L;
                bool arrived = (stepD4 <= 0L || distD4 < stepD4);
                LogicVector3 nextPos;
                if (arrived)
                {
                    nextPos = targetPos;
                }
                else
                {
                    int nx = curPos.x + (int)((dx * stepD4) / distD4);
                    int nz = curPos.z + (int)((dz * stepD4) / distD4);
                    nextPos = new LogicVector3(nx, curPos.y, nz);
                }
                a._Pos = nextPos;
                if (a.mArrowActor != null && a.mArrowActor.mTransform != null)
                {
                    a.mArrowActor.mTransform.position = nextPos;
                }
                if (a.mEffectObj != null)
                {
                    a.mEffectObj.transform.position = nextPos.ToFloat();
                }
                if (arrived)
                {
                    a.EnterBackFinish();
                    st.ElapsedD4 = 0L;
                    st.LastState = (int)a._State;
                    a.FindHitTarget(dtD4 + (long)a._IntervalTime);
                }
                else
                {
                    a.FindHitTarget(dtD4);
                }
                if ((int)a._State != st.LastState)
                {
                    st.ElapsedD4 = 0L;
                    st.LastState = (int)a._State;
                }
            }
            else if (curState == 5 || curState == 3)
            {
                // 5 (or 3): EndWait
                st.ElapsedD4 += dtD4;
                if (st.ElapsedD4 > (long)a.mEffectDisappearDelay)
                {
                    a.EnterFinished();
                    st.ElapsedD4 = 0L;
                    st.LastState = (int)a._State;
                }
            }
        }

        public static void TickOnlineFlyBackArrows()
        {
            if (!WemobaLanSession.IsOnlineGame || _activeOnlineFlyBackArrows.Count == 0)
            {
                return;
            }
            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            long dtD4 = 10000L / (long)fps;
            for (int i = _activeOnlineFlyBackArrows.Count - 1; i >= 0; i--)
            {
                Moba.Skill.FlyBackArrow a = _activeOnlineFlyBackArrows[i];
                if (a == null || a.bIsEnd || a.owner == null || !a.owner.isVaild || (int)a.owner.state != 1 || (int)a._State == 6)
                {
                    if (a != null) _onlineFlyBackStates.Remove(a);
                    _activeOnlineFlyBackArrows.RemoveAt(i);
                    continue;
                }
                OnlineFlyBackState st;
                if (!_onlineFlyBackStates.TryGetValue(a, out st) || st == null)
                {
                    st = new OnlineFlyBackState();
                    st.LastState = (int)a._State;
                    _onlineFlyBackStates[a] = st;
                }
                StepSingleOnlineFlyBackArrow(a, st, dtD4);
                if (a.bIsEnd || (int)a._State == 6)
                {
                    _onlineFlyBackStates.Remove(a);
                    _activeOnlineFlyBackArrows.RemoveAt(i);
                }
            }
        }

        // B.5: WuDiMgr::Enter & XSpaceMgr::Enter symmetric curAim clear across all 10 heroes
        public static bool InterceptClearAimAllOnline(BattleActor target)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (target == null)
            {
                return true;
            }
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null)
            {
                return true;
            }
            ClearTeamAimForTarget(battle.BlueTeam, target);
            ClearTeamAimForTarget(battle.RedTeam, target);
            return true;
        }

        private static void ClearTeamAimForTarget(BattleTeam team, BattleActor target)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor hero = members[i];
                if (hero != null && hero.ActorType == 0 && hero.curAim == target)
                {
                    BattleActorPicker.SetTarget(hero, null, true);
                    BattleActorPicker.ClearSelectedFlag(hero, target);
                }
            }
        }

        // B.6: BattleActor::WalkActorsByRange fixed Blue -> Red deterministic traversal order
        public static BattleTeam GetWalkRangeFirstTeam(BattleActor self)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                Battle b = (self != null) ? self.OwnerBattle : BattleUitls.CurrentBattle;
                return (b != null) ? b.BlueTeam : null;
            }
            BattleActor local = BattleUitls.GetOwnerControlledActor();
            return (local != null) ? local.Team : null;
        }

        public static BattleTeam GetWalkRangeSecondTeam(BattleActor self)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                Battle b = (self != null) ? self.OwnerBattle : BattleUitls.CurrentBattle;
                return (b != null) ? b.RedTeam : null;
            }
            BattleActor local = BattleUitls.GetOwnerControlledActor();
            if (local == null || local.OwnerBattle == null) return null;
            return local.OwnerBattle.GetOppositeTeam(local.Team);
        }

        // B.7: IsActorSameTeam::OnStart maps "Player" to caster online
        public static BattleActor ResolveIsActorSameTeamPlayer(Moba.Skill.SkillFlow flow)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                if (flow != null && flow.actor != null)
                {
                    return flow.actor.battleActor;
                }
                return null;
            }
            return BattleUitls.GetOwnerControlledActor();
        }

        // B.8: BevHeroCondFollowTarget::ExternalCondition type 0 deterministic nearest alive ally
        public static BattleActor ResolveFollowTargetType0(BattleActor owner)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return BattleUitls.GetOwnerControlledActor();
            }
            if (owner == null || owner.Team == null || owner.Team.Members == null || owner.actorInfo == null)
            {
                return null;
            }
            LogicVector3 myPos = owner.actorInfo.Position;
            BattleActor best = null;
            int bestDist = int.MaxValue;
            List<BattleActor> members = owner.Team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor ally = members[i];
                if (ally == null || ally == owner || ally.IsInvalid || ally.ActorType != 0 || ally.actorInfo == null || ally.actorInfo.IsDead())
                {
                    continue;
                }
                LogicVector3 d = ally.actorInfo.Position - myPos;
                d.y = 0;
                int dist = d.magnitudeD4;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = ally;
                }
            }
            return best;
        }

        // B.9: HideController::GetHideState(BattleTeam) bypass view-dependent 0.5s isFading in online logic
        public static bool ShouldIgnoreHideFadeInLogic(bool isFading)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            return isFading;
        }

        // C.11 + Stage B Offline Custom Red-Team: Guard GodxBotRoster::Result online & remap Red-team offline custom
        public static bool ShouldSkipOfflineBotRosterResult(PvpBattleStatistic stats)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return true;
            }
            return WemobaOfflineCustomRoom.OverrideGodxBotResult(stats);
        }

        public static void ResetOnlineBattleHooksState()
        {
            _lastShopBuyArmId = 0u;
            _lastShopBuyTime = -10f;
            _lastShopSellTime = -10f;
            _lastSkillUpgradeTime = -10f;
            _lastSkillUpgradeId = 0;
            _lastOnlineJiaXueTime = -10f;
            ClearOnlineLocalTargetSwitchCaches(true);
            _lastHideVisionRefreshFrame = -1;
            _cachedNatureGrowthMainlandId = int.MinValue;
            _cachedNatureGrowthDesc = null;
            _lockCandidateScratch.Clear();
            _lockMinionScratch.Clear();
            _lockBuildingScratch.Clear();
            _quadRangeScratch.Clear();
            _actorOwnerTraversalDepth = 0;
            _actorOwnerVisitedScratch.Clear();
            _onlineFountainDoors.Clear();
            _activeOnlineObstructs.Clear();
            _sanitizedObstructInstanceIds.Clear();
            _onlineDoorOpened = false;
            _fountainDoorsScanned = false;
            _onlineGrassZones.Clear();
            _onlineGrassZonesScanned = false;
            _onlineActorGrassRadiusCache.Clear();
            _activeOnlineFlyBackArrows.Clear();
            _onlineFlyBackStates.Clear();
            ClearHoldNormalAttackState();
            _lastOnlineAdjustSkillDirMoveTime = -10f;
            WemobaLanSession.OnlineChatMaskedRoleIds.Clear();
            try
            {
                BattleServerLogicCtrl.PVPResult = null;
            }
            catch
            {
            }
        }

        public static bool IsHumanControlledOperationActor(BattleActor actor)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return BattleUitls.isPlayer(actor);
            }
            return actor != null && !actor.IsInvalid && actor.ActorType == 0 && !WemobaLanSession.ShouldActorUseAutoAI(actor);
        }

        public static bool ShouldApplyMoveMeshAdjust(BattleActor actor)
        {
            return IsHumanControlledOperationActor(actor);
        }

        public static bool GetEffectiveIsSwitchByDist(SkillHandlerMgr mgr)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            return mgr != null && mgr.isSwitchByDist;
        }

        public static void NormalizeOnlinePlayerOperation(PlayerOperation op)
        {
            if (op == null) return;
            if (!WemobaLanSession.IsOnlineGame)
            {
                // OperationMgr re-applies the local auto-cast preference after CmdSkill's
                // prefix has already resolved our target. Don't let MultiSearch replace it.
                if (op.owner != null && op.skill != null && op.skill.IsNormalSkill() &&
                    op.owner.OwnerBattle != null && IsHumanControlledOperationActor(op.owner) &&
                    !IsOfflineNonPvpMode(op.owner.OwnerBattle) && !op.owner.OwnerBattle.IsAutoBattle() &&
                    !BattleUitls.IsArenaMode() && CanBasicAttackSeek(op.owner, op.owner.curAim))
                {
                    op.canSeekTarget = true;
                    op.isAutoCast = false;
                }
                return;
            }
            if (op.owner != null && op.owner.curAim != null &&
                !WemobaLanLockstepDriver.IsValidEnemyAimTarget(op.owner, op.owner.curAim))
            {
                ClearActorAim(op.owner, false, false);
                BattleActorPicker.CanAutoCastForJoyStickUesed = false;
            }
            // Eliminate local touchscreen / UI preference divergence across all 10 phones (Target-Switch D1):
            // - Symmetrically preserve a valid curAim for normal attacks AND compatible targeted/area non-normal skills
            //   within skill range + seek tolerance so casting a skill never hijacks curAim back to another target.
            // - When curAim is null, incompatible with the skill's targetSubType/tower flag, or out of chase range,
            //   allow deterministic AutoCastAim (isAutoCast == true) to select a target identically on all 10 clients.
            bool keepLockedCurAim = false;
            if (op.skill != null && op.owner != null && op.owner.curAim != null &&
                !op.owner.curAim.IsInvalid &&
                WemobaLanLockstepDriver.IsValidEnemyAimTarget(op.owner, op.owner.curAim))
            {
                if (op.skill.IsNormalSkill())
                {
                    keepLockedCurAim = CanBasicAttackSeek(op.owner, op.owner.curAim);
                }
                else if (op.skill.skillData != null)
                {
                    BattleActor aim = op.owner.curAim;
                    bool typeOk = true;
                    if (IsTowerOrBaseType(aim.ActorType) && !op.skill.CanAttackTower())
                    {
                        typeOk = false;
                    }
                    Moba.Skill.MobaSkillData.TargetSubType subType = op.skill.skillData.tartgetSubType;
                    if (subType == Moba.Skill.MobaSkillData.TargetSubType.Hero && !aim.IsHero())
                    {
                        typeOk = false;
                    }
                    else if (subType == Moba.Skill.MobaSkillData.TargetSubType.BatMan && !aim.IsDogface())
                    {
                        typeOk = false;
                    }
                    if (typeOk)
                    {
                        int skDist = op.skill.GetAttackDistance(aim);
                        if (skDist <= 0) skDist = op.skill.skillData.iDist;
                        if (skDist <= 0) skDist = 60000;
                        int findExtra = (op.skill.GetAttackDistance() <= 20000) ? op.MeleeFindParam : op.RangedFindParam;
                        if (findExtra < 30000) findExtra = 30000;
                        int curCenterDist = GetCenterDistanceD4(op.owner, aim);
                        if (curCenterDist <= skDist + findExtra)
                        {
                            keepLockedCurAim = true;
                        }
                    }
                }
            }
            op.canSeekTarget = true;
            op.isAutoCast = !keepLockedCurAim;
            op.isLunPan = true;
            op.isDragSpellMode = false;
            if (op.owner != null && op.skill != null && op.skill.skillData != null)
            {
                WemobaLanDesyncBlackbox.NotifyHookContext(op.owner.ActorId, 5, op.skill.skillData.iSkillId, 0);
            }
        }

        public static void ShowAimTipForOwnerOnly(string tip, Color col, Vector3 pos, float dur, string icon, BattleActor owner)
        {
            if (WemobaLanSession.IsOnlineGame && !BattleUitls.isPlayer(owner))
            {
                return;
            }
            TipsMgr.ShowTransParentTips(tip, col, pos, dur, icon);
        }

        public static bool ShouldSkipNonOwnerBuffPopup25(ActorInfo actorInfo, int type)
        {
            return WemobaLanSession.IsOnlineGame &&
                   type == 25 &&
                   (actorInfo == null || actorInfo.battleActor == null || !BattleUitls.isPlayer(actorInfo.battleActor));
        }

        public static void ShowNoNormalAttDebuffTipForOwnerOnly(string tip, BattleActor actor)
        {
            if (WemobaLanSession.IsOnlineGame && (actor == null || !BattleUitls.isPlayer(actor)))
            {
                return;
            }
            try
            {
                TipsMgr.ShowTransParentTips(
                    tip,
                    new Color(0.99607843f, 0.99607843f, 0.99607843f),
                    new Vector3(0f, -180f, 0f),
                    1.0f,
                    string.Empty);
                if (FmodMgr.Instance != null)
                {
                    FmodMgr.Instance.OneSoundPlay("AudioEvent/General/Warn_4", false);
                }
            }
            catch
            {
            }
        }

        public static bool ShouldBlockOnlineHumanAutoFlag(AISystem ai, Bev_AIAutoControlType flagType, bool bOpen)
        {
            if (!WemobaLanSession.IsOnlineGame || !bOpen || ai == null || ai.m_Owner == null)
            {
                return false;
            }
            BattleActor owner = ai.m_Owner;
            if (owner.ActorType != 0 || WemobaLanSession.ShouldActorUseAutoAI(owner))
            {
                return false;
            }
            int ft = (int)flagType;
            // Permit NORMALSKILL=1 (sustained normal attack), SEEKTARGET=3 (walk into attack range),
            // and CLOSEAUTOSKILL=11 while blocking autonomous skill/path/escape AI flags on human heroes.
            return ft != 1 && ft != 3 && ft != 11;
        }

        public static bool ShouldUseAITargetInBevActionSkill(BattleActor actor)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return WemobaLanSession.ShouldActorUseAutoAI(actor);
            }
            if (BattleUitls.CurrentBattle != null && BattleUitls.CurrentBattle.IsAutoBattle())
            {
                return true;
            }
            return actor == null || !BattleUitls.isPlayer(actor);
        }

        public static bool ShouldRunSetSeekNormalFlags(BattleActor owner)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return IsHumanControlledOperationActor(owner);
            }
            return BattleUitls.GetOwnerControlledActor() == owner;
        }

        public static bool ShouldRunAloneScanerEffect(BattleActor actor)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return BattleUitls.isPlayer(actor);
            }
            return actor != null && !actor.IsInvalid;
        }

        public static bool ShouldSkipOnlineHeroAIFoundation(ActorAIHeroFoundtion aiFound)
        {
            if (aiFound == null || aiFound.m_Owner == null)
            {
                return false;
            }
            if (WemobaLanSession.IsOnlineGame)
            {
                BattleActor owner = aiFound.m_Owner;
                if (owner.ActorType == 0 && !WemobaLanSession.ShouldActorUseAutoAI(owner))
                {
                    return true;
                }
            }
            return WemobaSmartAiV2.InterceptHeroFoundationUpdate(aiFound);
        }

        public static void OnCmdMoveForwardUpdateDownMoved(AISystem ai)
        {
            if (ai == null || !BattleUitls.isPlayer(ai.m_Owner))
            {
                return;
            }
            SkillHandlerMgr mgr = SkillHandlerMgr.Instance;
            if (mgr != null && mgr.isAreaFingerDown)
            {
                mgr.isDownMoved = true;
            }
        }

        private static PVPNatureGrowthDesc GetNatureGrowthDescNoGeneric(int mainlandId)
        {
            mainlandId = ResolveNatureGrowthMainlandId(mainlandId);
            if (mainlandId != 1901)
            {
                return null;
            }
            if (mainlandId == _cachedNatureGrowthMainlandId && _cachedNatureGrowthDesc != null)
            {
                return _cachedNatureGrowthDesc;
            }
            GameDataMgr dm = CoreEntry.dataMgr;
            if (dm == null)
            {
                return null;
            }
            try
            {
                if (!_natureGrowthMethodProbed)
                {
                    _natureGrowthMethodProbed = true;
                    MethodInfo[] methods = typeof(GameDataMgr).GetMethods(BindingFlags.Public | BindingFlags.Instance);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo mi = methods[i];
                        if (mi.Name == "GetGameData" && mi.IsGenericMethodDefinition &&
                            mi.GetGenericArguments().Length == 1)
                        {
                            ParameterInfo[] ps = mi.GetParameters();
                            if (ps.Length == 1 && ps[0].ParameterType == typeof(int))
                            {
                                _closedGetNatureGrowthMethod = mi.MakeGenericMethod(new Type[] { typeof(PVPNatureGrowthDesc) });
                                break;
                            }
                        }
                    }
                }
                if (_closedGetNatureGrowthMethod != null)
                {
                    PVPNatureGrowthDesc desc = _closedGetNatureGrowthMethod.Invoke(dm, new object[] { mainlandId }) as PVPNatureGrowthDesc;
                    if (desc == null && mainlandId != _cachedNatureGrowthMainlandId)
                    {
                        Debug.LogWarning("[WemobaLan] PVPNatureGrowthDesc missing for mainland=" + mainlandId);
                    }
                    _cachedNatureGrowthMainlandId = mainlandId;
                    _cachedNatureGrowthDesc = desc;
                    return desc;
                }
            }
            catch
            {
            }
            if (mainlandId != _cachedNatureGrowthMainlandId)
            {
                _cachedNatureGrowthMainlandId = mainlandId;
                Debug.LogWarning("[WemobaLan] PVPNatureGrowthDesc lookup failed for mainland=" + mainlandId);
            }
            return null;
        }

        public static void PreSyncOnlineBattleTimerElapsedSec(Battle battle, int frameNo)
        {
            if (!WemobaLanSession.IsOnlineGame || battle == null)
            {
                return;
            }
            BattleTimer timer = battle.GetBattleTimer();
            if (timer == null)
            {
                timer = battle.m_BattleTimer;
            }
            if (timer == null || !timer.mStart)
            {
                return;
            }
            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            int frames = (frameNo > 0) ? frameNo : 0;
            int tsec = frames / fps;
            timer._elapsedSec = tsec - (int)timer._startCountDown;
        }

        public static void TickAuthoritativeBattleTimer(Battle battle, int frameNo)
        {
            if (!WemobaLanSession.IsOnlineGame || battle == null)
            {
                return;
            }
            BattleTimer timer = battle.GetBattleTimer();
            if (timer == null)
            {
                timer = battle.m_BattleTimer;
            }
            if (timer == null || !timer.mStart)
            {
                return;
            }

            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            int frames = (frameNo > 0) ? frameNo : 0;
            int tsec = frames / fps;
            int elapsedSec = tsec - (int)timer._startCountDown;
            timer._elapsedSec = elapsedSec;

            if (elapsedSec >= (int)timer._countDown && !timer.gaming)
            {
                timer.GO();
            }
            if (!_fountainDoorsScanned && frameNo >= 0)
            {
                ScanAndDisableOnlineFountainDoors();
            }
            TickOnlineFlyBackArrows();
            if (tsec >= (int)timer._openDoorTime && !timer.openDoor)
            {
                timer.OpenDoor();
                OnOpenDoorEvent();
            }
            else if (timer.openDoor && !_onlineDoorOpened)
            {
                OnOpenDoorEvent();
            }

            if (timer.lasttsec < 0)
            {
                timer.lasttsec = 0;
            }

            if (timer.lasttsec < tsec && battle.RedTeam != null && battle.BlueTeam != null)
            {
                PVPNatureGrowthDesc growthDesc = GetNatureGrowthDescNoGeneric(timer.mainlandID);
                while (timer.lasttsec < tsec)
                {
                    int curSec = timer.lasttsec + 1;
                    int curElapsedSec = curSec - (int)timer._startCountDown;
                    timer._elapsedSec = curElapsedSec;

                    if (curElapsedSec > (int)timer._countDown)
                    {
                        int baseGold = 2;
                        int goldIncr = 0;
                        if (growthDesc != null && growthDesc.astNatureGoldGrowthList != null)
                        {
                            int prevLastTime = 0;
                            int elapsedMs = curElapsedSec * 1000;
                            NatureGrowItem[] items = growthDesc.astNatureGoldGrowthList;
                            for (int k = 0; k < items.Length; k++)
                            {
                                NatureGrowItem gi = items[k];
                                if (gi == null) continue;
                                if (elapsedMs > prevLastTime && elapsedMs <= gi.iLastTime)
                                {
                                    goldIncr = gi.iIncr;
                                    break;
                                }
                                prevLastTime = gi.iLastTime;
                            }
                        }

                        List<BattleActor> redMembers = battle.RedTeam.Members;
                        if (redMembers != null)
                        {
                            for (int i = 0; i < redMembers.Count; i++)
                            {
                                BattleActor ra = redMembers[i];
                                if (ra != null && (ra is BattleHero))
                                {
                                    timer.UpdatePlayerGold(ra, curSec, goldIncr, baseGold);
                                }
                            }
                        }

                        List<BattleActor> blueMembers = battle.BlueTeam.Members;
                        if (blueMembers != null)
                        {
                            for (int i = 0; i < blueMembers.Count; i++)
                            {
                                BattleActor ba = blueMembers[i];
                                if (ba != null && (ba is BattleHero))
                                {
                                    timer.UpdatePlayerGold(ba, curSec, goldIncr, baseGold);
                                }
                            }
                        }

                        battle.UpdateKillingSoundQueue(curSec);
                    }

                    timer.lasttsec = curSec;
                }
                timer._elapsedSec = elapsedSec;
            }

            float logicElapsedSec = (float)frames / (float)fps;
            BattleRatingPointSystem rps = battle.GetBattleRatingPointSystem();
            if (rps != null)
            {
                rps.UpdateBattleTimeSec(logicElapsedSec);
            }
        }

        public static bool InterceptOnlineBattleTimerUpdate(BattleTimer timer)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (timer == null || !timer.mStart)
            {
                return true;
            }

            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            int frames = WemobaLanLockstepDriver.ExecutedAuthoritativeFrames;
            if (frames < 0) frames = 0;
            float logicElapsedSec = (float)frames / (float)fps;
            int tsec = frames / fps;
            int elapsedSec = tsec - (int)timer._startCountDown;
            timer._elapsedSec = elapsedSec;

            if (elapsedSec >= 0 && elapsedSec < (int)timer._countDown)
            {
                int remain = (int)timer._countDown - elapsedSec;
                if (remain > 0)
                {
                    timer.Countdown(remain);
                }
            }
            else if (elapsedSec >= (int)timer._countDown)
            {
                if (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null && CoreEntry.uiMgr.DataRoot.gamePlayData != null)
                {
                    CoreEntry.uiMgr.DataRoot.gamePlayData.UpdateBattleStartCountdown(0);
                }
            }

            if (!timer.playVoice)
            {
                timer.PlayStartVoice();
            }

            if (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null)
            {
                UIDataRoot dr = CoreEntry.uiMgr.DataRoot;
                if (dr.gamePlayData != null)
                {
                    dr.gamePlayData.UpdateBattleTimeSec(logicElapsedSec);
                    dr.gamePlayData.UpdateFrame(logicElapsedSec);
                }
                if (dr.gameHeroInfo != null)
                {
                    dr.gameHeroInfo.UpdateSuperSoliderTip();
                }
            }
            return true;
        }

        public static BattleActor.TargetSelectType ConvertActorTypeToTargetSelectType(int aType)
        {
            // Strictly separate Heroes (0, 11=Clone, 12=SummonHero) from Monsters/Bosses/Minions/Buildings:
            // prevents 3=Boss/Dragon from ever polluting Hero-Lock ('切敌').
            switch (aType)
            {
                case 0:
                case 11:
                case 12:
                    return BattleActor.TargetSelectType.TST_HERO;
                case 1:
                case 2:
                case 3:
                case 4:
                case 5:
                case 6:
                case 13:
                case 16:
                    return BattleActor.TargetSelectType.TST_DOG_FACE;
                default:
                    return BattleActor.TargetSelectType.TST_ALL;
            }
        }

        private static bool IsOfflineNonPvpMode(Battle battle)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (BattleUitls.IsPVEMode())
            {
                return true;
            }
            if (battle != null && (battle.IsPveMobaMode() || battle.IsGuideMode() || battle.IsPVEHDMode()))
            {
                return true;
            }
            return false;
        }

        public static int AllocateActorId(BattleActorManager manager)
        {
            int id = manager.mNextActorId;
            do
            {
                id = id == int.MaxValue ? 1 : id + 1;
                if (id >= 1000 && id <= 1039) id = 1040;
            }
            while (manager.mBattleActors.ContainsKey(id));
            manager.mNextActorId = id;
            return id;
        }

        private static string DescribeActor(BattleActor actor)
        {
            return actor.ActorType + "/" + (actor.actorInfo != null ? actor.actorInfo.iRole : -1) +
                "/" + (actor.Team != null ? (int)actor.Team.m_TeamType : -1);
        }

        public static void CheckActorRegistration(BattleActorManager manager, BattleActor actor)
        {
            if (actor == null) return;
            BattleActor old = manager.GetActorById(actor.ActorId);
            if (old != null && !object.ReferenceEquals(old, actor))
                Debug.LogError("[LAN] duplicate actor frame=" + WemobaLanLockstepDriver.ExecutedAuthoritativeFrames +
                    " id=" + actor.ActorId + " old(type/role/team)=" + DescribeActor(old) + " new=" + DescribeActor(actor));
        }

        public static void UnregisterMatchingActor(BattleActorManager manager, BattleActor actor)
        {
            if (actor == null || manager == null || !object.ReferenceEquals(manager.GetActorById(actor.ActorId), actor)) return;
            _onlineActorGrassRadiusCache.Remove(actor.ActorId);
            manager.UnregisterActor(actor.ActorId);
        }

        public static void RepairSkillFormula(SkillDesc row)
        {
            WemobaDataOverlay.RepairSkillFormula(row);
        }

        public static bool RejectMismatchedAttackHit(MAMI_Logic.BuffEffect effect, ActorEventArgs args)
        {
            if (effect.effectDesc == null || effect.effectDesc.bTrigger != (byte)MobaResDBMeta.BuffEffectTriggerType.BETT_AtkHit) return false;
            int required = effect.effectDesc.iTriggerParam1;
            return required >= 100000 && (args == null || args.mobaSkill == null ||
                args.mobaSkill.skillData == null || args.mobaSkill.skillData.iSkillId != required);
        }

        public static int RollLocalTrigger(RandSeq rand, int min, int max, MAMI_Logic.BuffEffect effect)
        {
            int id = effect.ownerBuff != null ? effect.ownerBuff.buffId : 0;
            if ((id != 158200 && id != 158201) || min != 0 || max != 10000 ||
                effect.effectDesc == null || effect.effectDesc.iIntParam4 != 3000)
                return rand.NextRange(min, max);

            // Exactly 9828 of 32760 accepted values pass the existing < 3000 check.
            // Only these two buffs retry the eight excess outcomes of the 15-bit generator.
            int draw;
            do { draw = rand.Next(); } while (draw >= 32760);
            return (draw % 10) * 1000;
        }

        public static bool IgnoreWindupJitter(AISystem ai, BattleInput input)
        {
            if (!WemobaLanSession.IsOnlineGame || input == null || input.cmdId != 2 ||
                ai.m_Owner == null || !ai.m_Owner.IsCmdMoving() || !ai.HasSkillStart()) return false;
            BattleInputArgs_MoveForward move = input.args as BattleInputArgs_MoveForward;
            if (move == null || move.mode != 1) return false;
            long x = (long)move.screenDir.x - ai.m_lastScreenDir.x;
            long z = (long)move.screenDir.z - ai.m_lastScreenDir.z;
            // HasSkillStart guards only normal windup. Keep real turns and MoveEnd immediate.
            return x >= -800 && x <= 800 && z >= -800 && z <= 800 && x*x + z*z <= 640000L;
        }

        public static void OnAcceptedCast(AISystem ai, CmdCastSkillParam cast)
        {
            if (cast != null && cast.mobaSkill != null)
                WemobaLanLockstepDriver.NoteAcceptedInput(ai.m_Owner, false);
        }

        public static void OnAcceptedMove(AISystem ai)
        {
            WemobaLanLockstepDriver.NoteAcceptedInput(ai.m_Owner, true);
        }

        public static void RejectLocalPick(BattleActor owner, int id)
        {
            if (id <= 0) return;
            WemobaLanLockstepDriver.CancelLocalPick(id);
            bool preview = _localVisualPreviewTargetId == id;
            if (_lastOnlinePickInputTargetId == id) _lastOnlinePickInputTargetId = 0;
            if (preview && owner != null && !owner.IsInvalid)
            {
                BattleActor aim = owner.curAim;
                ApplyLocalTargetVisualPreviewOnly(owner,
                    WemobaLanLockstepDriver.IsValidEnemyAimTarget(owner, aim) ? aim.actorInfo : null);
                _localVisualPreviewTargetId = 0;
            }
            NotifyOnlineLocalAimCleared(id, false);
        }

        public static bool ShouldRejectPickTarget(BattleActor controlActor, BattleActor targetActor)
        {
            if (controlActor == null || targetActor == null || controlActor.IsInvalid || targetActor.IsInvalid)
            {
                return true;
            }
            if (IsOfflineNonPvpMode(controlActor.OwnerBattle))
            {
                return false;
            }
            bool reject = !WemobaLanLockstepDriver.CanPick(controlActor, targetActor);
            if (reject && WemobaLanSession.IsOnlineGame && BattleUitls.isPlayer(controlActor))
                RejectLocalPick(controlActor, targetActor.ActorId);
            return reject;
        }

        public static bool ShouldRejectSetTarget(BattleActor controlActor, ActorInfo targetInfo)
        {
            // Always allow targetInfo == null so curAim & target halo can be cleared cleanly!
            if (targetInfo == null)
            {
                if (WemobaLanSession.IsOnlineGame && controlActor != null && BattleUitls.isPlayer(controlActor) &&
                    !WemobaLanLockstepDriver.HasInFlightExplicitPick(_localVisualPreviewTargetId))
                {
                    _localVisualPreviewTargetId = 0;
                }
                return false;
            }
            BattleActor target = targetInfo.battleActor;
            if (target == null || target.IsInvalid)
            {
                return true;
            }
            if (targetInfo.IsDead() || (targetInfo.attrib != null && targetInfo.attrib.bIsDead))
            {
                return true;
            }
            if (controlActor != null && !controlActor.IsInvalid)
            {
                if (target.ActorId == controlActor.ActorId)
                {
                    return true;
                }
                if (controlActor.Team != null && target.Team != null &&
                    controlActor.Team.m_TeamType == target.Team.m_TeamType)
                {
                    return true;
                }
                // RC-3: When controlActor is taunted/charmed (!CanAISwitchTarget()), native BattleActorPicker::SetTarget
                // calls AIActorAIVisual.LockTarget (silently ignored) then dereferences GetTarget().actorInfo (NRE if null,
                // or silent hijack back to stale target). Reject non-null SetTarget symmetrically on all clients.
                if (controlActor.mTomatoMgr != null && !controlActor.mTomatoMgr.CanAISwitchTarget())
                {
                    if (WemobaLanSession.IsOnlineGame &&
                        BattleUitls.isPlayer(controlActor) &&
                        _localVisualPreviewTargetId == target.ActorId)
                    {
                        ActorInfo authAimInfo = (controlActor.curAim != null && !controlActor.curAim.IsInvalid)
                            ? controlActor.curAim.actorInfo
                            : null;
                        ApplyLocalTargetVisualPreviewOnly(controlActor, authAimInfo);
                    }
                    return true;
                }
                if (WemobaLanSession.IsOnlineGame)
                {
                    WemobaLanDesyncBlackbox.NotifyHookContext(controlActor.ActorId, 4, target.ActorId, 0);
                    if (BattleUitls.isPlayer(controlActor))
                    {
                        if (_localVisualPreviewTargetId == target.ActorId)
                        {
                            _localVisualPreviewTargetId = 0;
                        }
                        else if (_localVisualPreviewTargetId > 0 &&
                                 !WemobaLanLockstepDriver.HasInFlightExplicitPick(_localVisualPreviewTargetId))
                        {
                            Battle battle = (controlActor.OwnerBattle != null) ? controlActor.OwnerBattle : BattleUitls.CurrentBattle;
                            BattleActor prevPreview = FindBattleActorByIdInBattle(battle, _localVisualPreviewTargetId);
                            if (prevPreview != null && prevPreview != target && prevPreview.actorInfo != null)
                            {
                                try { BattleActorPicker.HighLightTarget(prevPreview.actorInfo, false); } catch { }
                            }
                            _localVisualPreviewTargetId = 0;
                        }
                    }
                }
            }
            return false;
        }

        private static int GetCenterDistanceD4(BattleActor a, BattleActor b)
        {
            if (a == null || b == null || a.actorInfo == null || b.actorInfo == null ||
                a.actorInfo.Transform == null || b.actorInfo.Transform == null)
            {
                return int.MaxValue;
            }
            LogicVector3 delta = a.actorInfo.Transform.position - b.actorInfo.Transform.position;
            return delta.magnitudeD4;
        }

        private static int GetEdgeDistanceD4(BattleActor self, BattleActor target)
        {
            int centerDist = GetCenterDistanceD4(self, target);
            if (centerDist == int.MaxValue) return int.MaxValue;
            int r = (target != null && target.radius > 0u && target.radius < 200000u) ? (int)target.radius : 0;
            int edge = centerDist - r;
            return (edge > 0) ? edge : 0;
        }

        private static int GetActorCurrentHp(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.attrib == null)
            {
                return int.MaxValue;
            }
            int hp = actor.actorInfo.attrib.GetAttrValue((AttrType)1);
            return (hp > 0) ? hp : int.MaxValue;
        }

        private static int GetActorHpPercentD4(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.attrib == null)
            {
                return int.MaxValue;
            }
            int hp = actor.actorInfo.attrib.GetAttrValue((AttrType)1);
            int maxHp = actor.actorInfo.attrib.GetAttrValue((AttrType)0);
            if (hp <= 0) return int.MaxValue;
            if (maxHp <= 0) return hp;
            return (int)(((long)hp * 10000L) / (long)maxHp);
        }

        private static int GetNormalAttackRangeD4(BattleActor actor)
        {
            try
            {
                if (actor != null && actor.actorInfo != null && actor.actorInfo.behavior != null)
                {
                    List<Moba.Skill.MobaSkill> skills = actor.actorInfo.behavior.mobaSkills;
                    if (skills != null && skills.Count > 0 && skills[0] != null && skills[0].skillData != null)
                    {
                        int dist = skills[0].skillData.iDist;
                        if (dist > 0)
                        {
                            return dist;
                        }
                    }
                }
            }
            catch
            {
            }
            return 60000;
        }

        public static void OnPostResetTargetList(BattleActor controlActor, int area)
        {
            if (controlActor == null || controlActor.IsInvalid || controlActor.mTargetList == null || controlActor.Team == null)
            {
                return;
            }
            Battle battle = controlActor.OwnerBattle;
            if (IsOfflineNonPvpMode(battle))
            {
                return;
            }
            try
            {
                // 1. Purge any residual dead / self / same-team ally entries
                for (int i = controlActor.mTargetList.Count - 1; i >= 0; i--)
                {
                    BattleActor.TargetInfo ti = controlActor.mTargetList[i];
                    BattleActor ba = (ti != null && ti.mActorInfo != null) ? ti.mActorInfo.battleActor : null;
                    if (!WemobaLanLockstepDriver.IsValidEnemyAimTarget(controlActor, ba))
                    {
                        controlActor.mTargetList.RemoveAt(i);
                    }
                }

                // 2. Ensure alive selectable enemy Defense Towers (5) & Crystal Base (6 / 4) within area
                //    are always registered for Blue/Red teams (skip neutral WhiteTeam)!
                if (battle == null) return;
                BattleTeamType selfTeamType = controlActor.Team.m_TeamType;
                BattleTeam enemyTeam = null;
                if (selfTeamType == BattleTeamType.TeamType_Blue)
                {
                    enemyTeam = battle.RedTeam;
                }
                else if (selfTeamType == BattleTeamType.TeamType_Red)
                {
                    enemyTeam = battle.BlueTeam;
                }
                if (enemyTeam == null || enemyTeam.Members == null) return;

                List<BattleActor> enemyMembers = enemyTeam.Members;
                for (int i = 0; i < enemyMembers.Count; i++)
                {
                    BattleActor eb = enemyMembers[i];
                    if (eb == null) continue;
                    int at = eb.ActorType;
                    if (at != 5 && at != 6 && at != 4) continue;
                    if (!WemobaLanLockstepDriver.IsValidEnemyAimTarget(controlActor, eb)) continue;
                    if (GetEdgeDistanceD4(controlActor, eb) <= area)
                    {
                        BattleActorPicker.AddToTargetList(controlActor, eb.actorInfo);
                    }
                }
            }
            catch
            {
            }
        }

        private static bool IsHeroCandidateType(int aType)
        {
            return aType == 0 || aType == 11 || aType == 12;
        }

        private static bool IsTowerOrBaseType(int aType)
        {
            return aType == 5 || aType == 6 || aType == 4;
        }

        private static bool IsMinionOrMonsterType(int aType)
        {
            return aType == 1 || aType == 2 || aType == 3 || aType == 13 || aType == 16;
        }

        private static void AddUniqueCandidate(List<BattleActor> list, BattleActor actor)
        {
            if (actor == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].ActorId == actor.ActorId)
                {
                    return;
                }
            }
            list.Add(actor);
        }

        private static void ApplyLocalTargetVisualPreviewOnly(BattleActor myActor, ActorInfo targetInfo)
        {
            // STRICT DETERMINISM RULE: Pure local UI visual preview ONLY.
            // NEVER read/write mTargetList or write curAim / LastSelAim / AIActorAIVisual!
            if (!WemobaLanSession.IsOnlineGame || myActor == null || myActor.IsInvalid || myActor.actorInfo == null)
            {
                return;
            }
            if (!BattleUitls.isPlayer(myActor))
            {
                return;
            }
            try
            {
                BattleActor nextTarget = (targetInfo != null) ? targetInfo.battleActor : null;
                bool hasValidNext = (nextTarget != null && !nextTarget.IsInvalid);
                int nextTargetId = hasValidNext ? nextTarget.ActorId : 0;

                BattleActor authLastSel = myActor.LastSelAim;
                if (authLastSel != null && (!hasValidNext || authLastSel != nextTarget) && authLastSel.actorInfo != null)
                {
                    BattleActorPicker.HighLightTarget(authLastSel.actorInfo, false);
                }

                if (_localVisualPreviewTargetId > 0 && _localVisualPreviewTargetId != nextTargetId)
                {
                    Battle battle = (myActor.OwnerBattle != null) ? myActor.OwnerBattle : BattleUitls.CurrentBattle;
                    BattleActor prevPreview = FindBattleActorByIdInBattle(battle, _localVisualPreviewTargetId);
                    if (prevPreview != null && prevPreview != authLastSel && prevPreview.actorInfo != null)
                    {
                        BattleActorPicker.HighLightTarget(prevPreview.actorInfo, false);
                    }
                }

                _localVisualPreviewTargetId = nextTargetId;

                if (hasValidNext)
                {
                    BattleIndicator.HaloType haloType =
                        (myActor.Team != null && myActor.Team.IsActorInTeam(targetInfo))
                            ? BattleIndicator.HaloType.HT_FRIEND
                            : BattleIndicator.HaloType.HT_ENEMY;
                    BattleIndicator.InitHalo(targetInfo, haloType);
                    BattleActorPicker.HighLightTarget(targetInfo, true);
                    if (BattleActor.IsHeroActorType(nextTarget.ActorType))
                    {
                        BattleIndicator.ShowHeroIndication(nextTarget);
                    }
                    else
                    {
                        BattleIndicator.HideHeroIndication();
                    }
                }
                else
                {
                    BattleIndicator.HideHeroIndication();
                }

                BroadcastSelectTargetZeroSpec(myActor.actorInfo, hasValidNext ? targetInfo : null);
            }
            catch
            {
            }
        }

        private static void SortCandidatesOriginalRule(List<BattleActor> list, BattleActor self, int attackRangeD4, bool byDist)
        {
            // Target-Switch D9: Two-segment deterministic insertion sort aligned with BattleActorPicker::MultiSearch:
            //   1. In attack range (edgeDist <= attackRangeD4) comes before out-of-attack-range.
            //   2. Inside attack range:
            //        !byDist (HP priority)       -> (hpPctD4 ASC, curHp ASC, edgeDist ASC, ActorId ASC)
            //         byDist (Distance priority) -> (edgeDist ASC, hpPctD4 ASC, ActorId ASC)
            //   3. Outside attack range: ALWAYS (edgeDist ASC, hpPctD4 ASC, ActorId ASC) regardless of byDist.
            for (int i = 1; i < list.Count; i++)
            {
                BattleActor key = list[i];
                int keyDist = GetEdgeDistanceD4(self, key);
                bool keyInAtk = (keyDist <= attackRangeD4);
                int keyHpPct = GetActorHpPercentD4(key);
                int keyHp = GetActorCurrentHp(key);

                int j = i - 1;
                while (j >= 0)
                {
                    BattleActor cur = list[j];
                    int curDist = GetEdgeDistanceD4(self, cur);
                    bool curInAtk = (curDist <= attackRangeD4);
                    int curHpPct = GetActorHpPercentD4(cur);
                    int curHp = GetActorCurrentHp(cur);

                    bool keyBetter;
                    if (keyInAtk != curInAtk)
                    {
                        keyBetter = keyInAtk;
                    }
                    else if (keyInAtk && !byDist)
                    {
                        if (keyHpPct != curHpPct)
                        {
                            keyBetter = (keyHpPct < curHpPct);
                        }
                        else if (keyHp != curHp)
                        {
                            keyBetter = (keyHp < curHp);
                        }
                        else if (keyDist != curDist)
                        {
                            keyBetter = (keyDist < curDist);
                        }
                        else
                        {
                            keyBetter = (key.ActorId < cur.ActorId);
                        }
                    }
                    else
                    {
                        if (keyDist != curDist)
                        {
                            keyBetter = (keyDist < curDist);
                        }
                        else if (keyHpPct != curHpPct)
                        {
                            keyBetter = (keyHpPct < curHpPct);
                        }
                        else
                        {
                            keyBetter = (key.ActorId < cur.ActorId);
                        }
                    }

                    if (!keyBetter) break;
                    list[j + 1] = cur;
                    j--;
                }
                list[j + 1] = key;
            }
        }

        private static bool ContainsCandidateActorId(List<BattleActor> list, int actorId)
        {
            if (actorId <= 0 || list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                BattleActor a = list[i];
                if (a != null && a.ActorId == actorId)
                {
                    return true;
                }
            }
            return false;
        }

        private static void RecordVisitedTargetId(List<int> visitedIds, List<float> visitedTimes, int actorId, float now)
        {
            if (actorId <= 0) return;
            for (int i = 0; i < visitedIds.Count; i++)
            {
                if (visitedIds[i] == actorId)
                {
                    visitedTimes[i] = now;
                    return;
                }
            }
            visitedIds.Add(actorId);
            visitedTimes.Add(now);
        }

        private static bool IsTargetIdVisited(List<int> visitedIds, int actorId)
        {
            for (int i = 0; i < visitedIds.Count; i++)
            {
                if (visitedIds[i] == actorId)
                {
                    return true;
                }
            }
            return false;
        }

        private static BattleActor PickNextUnvisitedTarget(
            List<BattleActor> ordered,
            List<int> visitedIds,
            List<float> visitedTimes,
            int currentAnchorId)
        {
            if (ordered == null || ordered.Count == 0)
            {
                visitedIds.Clear();
                visitedTimes.Clear();
                return null;
            }

            float now = Time.realtimeSinceStartup;
            if (ordered.Count == 1)
            {
                visitedIds.Clear();
                visitedTimes.Clear();
                BattleActor only = ordered[0];
                if (only != null)
                {
                    RecordVisitedTargetId(visitedIds, visitedTimes, only.ActorId, now);
                }
                return only;
            }

            // 1. Prune entries no longer in ordered or expired after 7.0s (matching TargetInfo::get_bIsUsed 7000ms timeout)
            for (int i = visitedIds.Count - 1; i >= 0; i--)
            {
                int vid = visitedIds[i];
                float vtime = visitedTimes[i];
                bool expired = (vid != currentAnchorId) && ((now - vtime > 7.0f) || (now < vtime));
                if (expired || !ContainsCandidateActorId(ordered, vid))
                {
                    visitedIds.RemoveAt(i);
                    visitedTimes.RemoveAt(i);
                }
            }

            // 2. Ensure currentAnchorId (if present in ordered) is marked visited so first tap always advances to next target
            if (currentAnchorId > 0 && ContainsCandidateActorId(ordered, currentAnchorId))
            {
                RecordVisitedTargetId(visitedIds, visitedTimes, currentAnchorId, now);
            }

            // 3. Pick first unvisited candidate in ordered
            for (int i = 0; i < ordered.Count; i++)
            {
                BattleActor cand = ordered[i];
                if (cand != null && !IsTargetIdVisited(visitedIds, cand.ActorId))
                {
                    RecordVisitedTargetId(visitedIds, visitedTimes, cand.ActorId, now);
                    return cand;
                }
            }

            // 4. All candidates in ordered have been visited: reset for a new full cycle (skipping currentAnchorId on wrap when Count > 1)
            visitedIds.Clear();
            visitedTimes.Clear();
            BattleActor nextCycleChosen = ordered[0];
            if (currentAnchorId > 0 && nextCycleChosen != null && nextCycleChosen.ActorId == currentAnchorId)
            {
                RecordVisitedTargetId(visitedIds, visitedTimes, currentAnchorId, now);
                nextCycleChosen = ordered[1];
            }
            if (nextCycleChosen != null)
            {
                RecordVisitedTargetId(visitedIds, visitedTimes, nextCycleChosen.ActorId, now);
            }
            return nextCycleChosen;
        }

        private static float _lastOnlinePickInputTime = -10f;
        private static int _lastOnlinePickInputTargetId = 0;
        private static float _lastThreeBtnTapTime = -10f;
        private static int _lastThreeBtnTapType = -1;

        private static int ResolveCurrentLocalSwitchAnchorId(BattleActor myActor)
        {
            int anchorId = (myActor != null && myActor.curAim != null && !myActor.curAim.IsInvalid)
                ? myActor.curAim.ActorId
                : 0;
            if (_lastRequestedOnlineLockTargetId > 0)
            {
                float dt = Time.realtimeSinceStartup - _lastRequestedOnlineLockTime;
                if (dt >= 0f &&
                    (dt < 0.12f ||
                     (dt < 1.2f && WemobaLanLockstepDriver.HasInFlightExplicitPick(_lastRequestedOnlineLockTargetId))))
                {
                    anchorId = _lastRequestedOnlineLockTargetId;
                }
            }
            return anchorId;
        }

        private static Moba.Skill.MobaSkill GetBasicAttack(BattleActor owner)
        {
            if (owner == null || owner.behavior == null) return null;
            int id = owner.behavior.GetNormalSkillID();
            if (id <= 0) return null;
            Moba.Skill.MobaSkill skill = owner.behavior.FindSkillById(id);
            if (skill == null || skill.skillData == null ||
                skill.skillData.skillPhase == null || skill.skillData.skillPhase.Count == 0 ||
                !skill.IsNormalSkill())
            {
                return null;
            }
            return skill;
        }

        private const int BasicSeekCapD4 = 105000;

        private static bool BasicTargetEligible(BattleActor owner, BattleActor target)
        {
            if (!WemobaLanLockstepDriver.CanPick(owner, target)) return false;
            int type = target.ActorType;
            return IsHeroCandidateType(type) || IsMinionOrMonsterType(type) || IsTowerOrBaseType(type);
        }

        internal static bool CanBasicAttackNow(BattleActor owner, BattleActor target)
        {
            if (!BasicTargetEligible(owner, target)) return false;
            Moba.Skill.MobaSkill normal = GetBasicAttack(owner);
            return normal != null && GetCenterDistanceD4(owner, target) < normal.GetAttackDistance(target);
        }

        private static int BasicSeekRangeD4(Moba.Skill.MobaSkill normal, int atkDist)
        {
            if (atkDist <= 0) return 0;
            // GetAttackDistance(target) already includes target.radius. Never add it twice.
            int range = atkDist + (normal.GetAttackDistance() <= 20000 ? 65000 : 40000);
            if (range > BasicSeekCapD4) range = BasicSeekCapD4;
            return range < atkDist ? atkDist : range;
        }

        internal static bool CanBasicAttackSeek(BattleActor owner, BattleActor target)
        {
            if (!BasicTargetEligible(owner, target)) return false;
            Moba.Skill.MobaSkill normal = GetBasicAttack(owner);
            if (normal == null) return false;
            int range = BasicSeekRangeD4(normal, normal.GetAttackDistance(target));
            if (range <= 0) return false;
            // A directed attack on a lane unit (including pooled cannon/upgraded
            // soldiers) gets the full leash. Passive acquisition uses the shorter range.
            if (target.ActorType == (int)BattleActorType.BattleActorTypeDogface && range < BasicSeekCapD4)
                range = BasicSeekCapD4;
            return GetCenterDistanceD4(owner, target) <= range;
        }

        private static void FindNearestBasicInTeam(BattleActor owner, BattleTeam team, Moba.Skill.MobaSkill normal,
            ref BattleActor best, ref int bestDistance, ref bool bestInRange)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor candidate = team.Members[i];
                if (!BasicTargetEligible(owner, candidate)) continue;
                int distance = GetCenterDistanceD4(owner, candidate);
                int atkDist = normal.GetAttackDistance(candidate);
                bool inRange = distance < atkDist;
                if (!inRange && (bestInRange || atkDist <= 0 || distance > BasicSeekRangeD4(normal, atkDist))) continue;
                if (best == null || (inRange && !bestInRange) || distance < bestDistance ||
                    (distance == bestDistance && candidate.ActorId < best.ActorId))
                {
                    bestInRange = inRange;
                    best = candidate;
                    bestDistance = distance;
                }
            }
        }

        private static BattleActor FindNearestBasicTarget(BattleActor owner)
        {
            if (!WemobaLanLockstepDriver.CanUnlock(owner) || owner.OwnerBattle == null || owner.Team == null)
            {
                return null;
            }
            Battle battle = owner.OwnerBattle;
            BattleActor best = null;
            int distance = int.MaxValue;
            Moba.Skill.MobaSkill normal = GetBasicAttack(owner);
            if (normal == null) return null;
            bool inRange = false;
            FindNearestBasicInTeam(owner, battle.GetOppositeTeam(owner.Team), normal, ref best, ref distance, ref inRange);
            FindNearestBasicInTeam(owner, battle.WhiteTeam, normal, ref best, ref distance, ref inRange);
            return best;
        }

        private static BattleActor ResolveBasicAttackTarget(BattleActor owner)
        {
            if (!WemobaLanLockstepDriver.CanUnlock(owner)) return null;
            if (CanBasicAttackSeek(owner, owner.curAim)) return owner.curAim;
            return FindNearestBasicTarget(owner);
        }

        private static void QueueLocalUnlock(BattleDriver driver, BattleActor owner, int playerId)
        {
            if (driver == null || driver.CurrentInputCollection == null ||
                !WemobaLanLockstepDriver.CanUnlock(owner) ||
                WemobaLanLockstepDriver.UnlockInFlight)
            {
                return;
            }
            BattleInputArgs_Pick args = new BattleInputArgs_Pick();
            args.Init(0);
            BattleInput input = new BattleInput();
            input.Init(7, driver.GetCurrentFrame(), playerId, args);
            driver.CurrentInputCollection.Append(input);
            driver.ControllerFramTick();
        }

        public static bool InterceptOnlineCreatePickInput(Mediator mediator, int actorId)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (mediator == null || actorId < 0 || WemobaLanSession.MatchEndReported)
            {
                return true;
            }
            BattleDriver drv = BattleDriver.Instance;
            Battle battle = (drv != null) ? drv.CurrentBattle : null;
            if (drv == null || battle == null || battle.PlayerManager == null || drv.CurrentInputCollection == null)
            {
                return true;
            }

            int myPid = WemobaLanSession.MySlot + 1;
            Moba.BattlePlayer bp = battle.PlayerManager.GetPlayerById(myPid);
            BattleActor myActor = (bp != null) ? bp.GetControlledActor() : null;
            if (myActor == null || myActor.IsInvalid || myActor.actorInfo == null || myActor.actorInfo.IsDead())
            {
                return true;
            }

            if (actorId == 0)
            {
                QueueLocalUnlock(drv, myActor, myPid);
                return true;
            }

            BattleActor target = FindBattleActorByIdInBattle(battle, actorId);
            if (target == null || target.actorInfo == null ||
                !WemobaLanLockstepDriver.CanPick(myActor, target))
            {
                RejectLocalPick(myActor, actorId);
                return true;
            }

            float nowPick = Time.realtimeSinceStartup;
            // Only convert immediate second tap into a normal attack if the target is within the bounded chase range.
            bool isSecondTapSameTarget = (_lastOnlinePickInputTargetId == actorId &&
                                          nowPick - _lastOnlinePickInputTime >= 0.015f &&
                                          nowPick - _lastOnlinePickInputTime <= 0.35f &&
                (myActor.m_BuffCtrlEffect == null || !myActor.m_BuffCtrlEffect.IsNoNormalAttInDebuff()) &&
                CanBasicAttackSeek(myActor, target) &&
                (object.ReferenceEquals(myActor.curAim, target) ||
                 WemobaLanLockstepDriver.HasInFlightExplicitPick(actorId)));
            _lastOnlinePickInputTargetId = actorId;
            _lastOnlinePickInputTime = nowPick;

            _explicitUserLockedTargetId = actorId;
            _lastRequestedOnlineLockTargetId = actorId;
            _lastRequestedOnlineLockTime = nowPick;
            ApplyLocalTargetVisualPreviewOnly(myActor, target.actorInfo);

            int curFrame = drv.GetCurrentFrame();
            if (!isSecondTapSameTarget)
            {
                BattleInputArgs_Pick pickArgs = new BattleInputArgs_Pick();
                pickArgs.Init(actorId);
                BattleInput pickInput = new BattleInput();
                pickInput.Init(7, curFrame, myPid, pickArgs);
                drv.CurrentInputCollection.Append(pickInput);
            }
            else
            {
                int normalSkillId = (myActor.behavior != null) ? myActor.behavior.GetNormalSkillID() : 0;
                if (normalSkillId > 0)
                {
                    BattleInput skillInput = mediator.CreateSkillInput(
                        normalSkillId,
                        false,
                        LogicVector3.Zero(),
                        LogicVector3.Zero(),
                        curFrame);
                    if (skillInput != null)
                    {
                        drv.CurrentInputCollection.Append(skillInput);
                    }
                }
            }
            drv.ControllerFramTick();
            return true;
        }

        public static bool InterceptOnlineCreateLockInput(Mediator mediator, BattleInputArgs_Lock.LockType lockType)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                if (lockType != BattleInputArgs_Lock.LockType.LockAny)
                {
                    return false;
                }
                Battle offBattle = BattleUitls.CurrentBattle;
                if (offBattle == null || IsOfflineNonPvpMode(offBattle) ||
                    BattleUitls.IsArenaMode() || offBattle.IsAutoBattle())
                {
                    return false;
                }
                BattleActor offActor = BattleUitls.GetOwnerControlledActor();
                if (!WemobaLanLockstepDriver.CanUnlock(offActor)) return true;
                if (offActor.m_BuffCtrlEffect != null && offActor.m_BuffCtrlEffect.IsNoNormalAttInDebuff()) return true;

                BattleActor offNext = ResolveBasicAttackTarget(offActor);
                if (offNext == null)
                {
                    if (WemobaLanLockstepDriver.IsRetainableAim(offActor, offActor.curAim))
                        StopBasicAttackIntent(offActor);
                    else
                        ClearActorAim(offActor, false, true);
                    return true;
                }
                if (!object.ReferenceEquals(offActor.curAim, offNext))
                {
                    BattleActorPicker.SetTarget(offActor, offNext.actorInfo, true);
                }
                if (!object.ReferenceEquals(offActor.curAim, offNext)) return true;
                return false;
            }
            if (mediator == null || WemobaLanSession.MatchEndReported)
            {
                return true;
            }
            BattleDriver drv = BattleDriver.Instance;
            Battle battle = (drv != null) ? drv.CurrentBattle : null;
            if (drv == null || battle == null || battle.PlayerManager == null || drv.CurrentInputCollection == null)
            {
                return true;
            }

            int myPid = WemobaLanSession.MySlot + 1;
            Moba.BattlePlayer bp = battle.PlayerManager.GetPlayerById(myPid);
            BattleActor myActor = (bp != null) ? bp.GetControlledActor() : null;
            if (myActor == null || myActor.IsInvalid || myActor.actorInfo == null || myActor.actorInfo.IsDead())
            {
                ClearOnlineLocalTargetSwitchCaches(true);
                return true;
            }

            if (myActor.mTomatoMgr != null && !myActor.mTomatoMgr.CanAISwitchTarget()) return true;
            bool blockedAttack = myActor.m_BuffCtrlEffect != null && myActor.m_BuffCtrlEffect.IsNoNormalAttInDebuff();
            // LockAny also synthesizes a Pick outside the driver's auto-pick path.
            if (lockType == BattleInputArgs_Lock.LockType.LockAny && WemobaLanLockstepDriver.UnlockInFlight) return true;
            if (lockType == BattleInputArgs_Lock.LockType.LockAny && blockedAttack)
            {
                try
                {
                    TipsMgr.ShowTransParentTips(
                        "无法普通攻击",
                        new Color(0.99607843f, 0.99607843f, 0.99607843f),
                        new Vector3(0f, -180f, 0f),
                        1.0f,
                        string.Empty);
                    if (FmodMgr.Instance != null)
                    {
                        FmodMgr.Instance.OneSoundPlay("AudioEvent/General/Warn_4", false);
                    }
                }
                catch
                {
                }
                return true;
            }

            int visRange = BattleActorPicker.visualRange;
            if (visRange < 110000) visRange = 110000;
            int atkRange = GetNormalAttackRangeD4(myActor);
            int whiteLimit = (BattleActorPicker.whiteDis > 0) ? Mathf.Min(visRange, BattleActorPicker.whiteDis) : visRange;
            bool byDist = (SkillHandlerMgr.Instance != null && SkillHandlerMgr.Instance.isSwitchByDist);
            BattleTeamType myTeamType = (myActor.Team != null) ? myActor.Team.m_TeamType : BattleTeamType.TeamType_Blue;
            BattleTeam enemyTeam = (myTeamType == BattleTeamType.TeamType_Blue) ? battle.RedTeam : battle.BlueTeam;

            _lockCandidateScratch.Clear();
            _lockMinionScratch.Clear();
            _lockBuildingScratch.Clear();
            _quadRangeScratch.Clear();

            // Gather nearby enemy & neutral units from MapQuadTreeMgr + full enemyTeam.Members (incl. Heroes, Towers & Base)
            MapQuadTreeMgr quad = battle.GetMapQuadTreeMgr();
            if (quad != null && myActor.actorInfo.Transform != null)
            {
                quad.GetRangeActors(ref _quadRangeScratch, myActor.actorInfo.Transform.position, visRange, myTeamType, 2);
            }

            int lt = (int)lockType;
            BattleActor chosen = null;
            bool preserveRecentPendingLock = false;
            bool isThreeBtnStyle = (SkillHandlerMgr.Instance != null &&
                                    SkillHandlerMgr.Instance.isBtnSwitch &&
                                    SkillHandlerMgr.Instance.btnSwitchStyle == 1);
            int atkRangeTolGlobal = atkRange + 5000;

            if (lt == 1)
            {
                // LockHero (1): Clear dogface visited table; collect all alive selectable ENEMY HEROES within visRange
                _onlineVisitedDogfaceIds.Clear();
                _onlineVisitedDogfaceTimes.Clear();

                if (enemyTeam != null && enemyTeam.Members != null)
                {
                    List<BattleActor> em = enemyTeam.Members;
                    for (int i = 0; i < em.Count; i++)
                    {
                        BattleActor cand = em[i];
                        if (cand != null && IsHeroCandidateType(cand.ActorType) &&
                            WemobaLanLockstepDriver.IsValidEnemyAimTarget(myActor, cand) &&
                            GetEdgeDistanceD4(myActor, cand) <= visRange)
                        {
                            AddUniqueCandidate(_lockCandidateScratch, cand);
                        }
                    }
                }
                for (int i = 0; i < _quadRangeScratch.Count; i++)
                {
                    ActorInfo ai = _quadRangeScratch[i];
                    BattleActor cand = (ai != null) ? ai.battleActor : null;
                    if (cand != null && IsHeroCandidateType(cand.ActorType) &&
                        WemobaLanLockstepDriver.IsValidEnemyAimTarget(myActor, cand) &&
                        GetEdgeDistanceD4(myActor, cand) <= visRange)
                    {
                        AddUniqueCandidate(_lockCandidateScratch, cand);
                    }
                }
                SortCandidatesOriginalRule(_lockCandidateScratch, myActor, atkRange, byDist);
                int anchorHeroId = ResolveCurrentLocalSwitchAnchorId(myActor);
                float nowTap1 = Time.realtimeSinceStartup;
                // Bugfix #2A: Only reuse anchor on rapid 3-btn taps when <=1 candidate exists; >=2 candidates ALWAYS cycle
                bool keepRapidThreeBtnHero = isThreeBtnStyle &&
                    _lockCandidateScratch.Count <= 1 &&
                    _lastThreeBtnTapType == 1 && (nowTap1 - _lastThreeBtnTapTime) <= 0.55f &&
                    anchorHeroId > 0;
                if (keepRapidThreeBtnHero)
                {
                    BattleActor anchorHero = FindBattleActorByIdInBattle(battle, anchorHeroId);
                    if (anchorHero != null && IsHeroCandidateType(anchorHero.ActorType) &&
                        WemobaLanLockstepDriver.IsValidEnemyAimTarget(myActor, anchorHero) &&
                        GetEdgeDistanceD4(myActor, anchorHero) <= atkRangeTolGlobal)
                    {
                        chosen = anchorHero;
                    }
                }
                if (chosen == null)
                {
                    chosen = PickNextUnvisitedTarget(
                        _lockCandidateScratch,
                        _onlineVisitedHeroIds,
                        _onlineVisitedHeroTimes,
                        anchorHeroId);
                }
                if (isThreeBtnStyle)
                {
                    _lastThreeBtnTapType = 1;
                    _lastThreeBtnTapTime = nowTap1;
                }
            }
            else if (lt == 2)
            {
                // LockDogFace (2) [Target-Switch D3]: Stratify Minions/Monsters vs Towers/Base into 4 clean tiers
                // so standing next to a tower never hijacks last-hitting onto a full-HP tower:
                //   Tier 1: In-attack-range Minions/Monsters -> Tier 2: In-attack-range Towers/Base
                //   Tier 3: Out-of-range Minions/Monsters    -> Tier 4: Out-of-range Towers/Base
                _onlineVisitedHeroIds.Clear();
                _onlineVisitedHeroTimes.Clear();

                if (enemyTeam != null && enemyTeam.Members != null)
                {
                    List<BattleActor> em = enemyTeam.Members;
                    for (int i = 0; i < em.Count; i++)
                    {
                        BattleActor cand = em[i];
                        if (cand == null || !WemobaLanLockstepDriver.IsValidEnemyAimTarget(myActor, cand)) continue;
                        if (GetEdgeDistanceD4(myActor, cand) > visRange) continue;
                        if (IsTowerOrBaseType(cand.ActorType))
                        {
                            AddUniqueCandidate(_lockBuildingScratch, cand);
                        }
                        else if (IsMinionOrMonsterType(cand.ActorType))
                        {
                            AddUniqueCandidate(_lockMinionScratch, cand);
                        }
                    }
                }
                for (int i = 0; i < _quadRangeScratch.Count; i++)
                {
                    ActorInfo ai = _quadRangeScratch[i];
                    BattleActor cand = (ai != null) ? ai.battleActor : null;
                    if (cand == null || !WemobaLanLockstepDriver.IsValidEnemyAimTarget(myActor, cand)) continue;
                    bool isNeutral = (cand.Team != null && cand.Team.m_TeamType == BattleTeamType.TeamType_White);
                    int maxR = isNeutral ? whiteLimit : visRange;
                    if (GetEdgeDistanceD4(myActor, cand) > maxR) continue;
                    if (IsTowerOrBaseType(cand.ActorType))
                    {
                        AddUniqueCandidate(_lockBuildingScratch, cand);
                    }
                    else if (IsMinionOrMonsterType(cand.ActorType))
                    {
                        AddUniqueCandidate(_lockMinionScratch, cand);
                    }
                }
                if (battle.WhiteTeam != null && battle.WhiteTeam.Members != null)
                {
                    List<BattleActor> wm = battle.WhiteTeam.Members;
                    for (int i = 0; i < wm.Count; i++)
                    {
                        BattleActor cand = wm[i];
                        if (cand == null || !WemobaLanLockstepDriver.IsValidEnemyAimTarget(myActor, cand)) continue;
                        if (GetEdgeDistanceD4(myActor, cand) > whiteLimit) continue;
                        if (IsMinionOrMonsterType(cand.ActorType))
                        {
                            AddUniqueCandidate(_lockMinionScratch, cand);
                        }
                    }
                }

                SortCandidatesOriginalRule(_lockMinionScratch, myActor, atkRange, byDist);
                SortCandidatesOriginalRule(_lockBuildingScratch, myActor, atkRange, byDist);

                // Assemble 4-tier ordered pool into _lockCandidateScratch
                for (int i = 0; i < _lockMinionScratch.Count; i++)
                {
                    if (GetEdgeDistanceD4(myActor, _lockMinionScratch[i]) <= atkRangeTolGlobal)
                        AddUniqueCandidate(_lockCandidateScratch, _lockMinionScratch[i]);
                }
                for (int i = 0; i < _lockBuildingScratch.Count; i++)
                {
                    if (GetEdgeDistanceD4(myActor, _lockBuildingScratch[i]) <= atkRangeTolGlobal)
                        AddUniqueCandidate(_lockCandidateScratch, _lockBuildingScratch[i]);
                }
                for (int i = 0; i < _lockMinionScratch.Count; i++)
                {
                    if (GetEdgeDistanceD4(myActor, _lockMinionScratch[i]) > atkRangeTolGlobal)
                        AddUniqueCandidate(_lockCandidateScratch, _lockMinionScratch[i]);
                }
                for (int i = 0; i < _lockBuildingScratch.Count; i++)
                {
                    if (GetEdgeDistanceD4(myActor, _lockBuildingScratch[i]) > atkRangeTolGlobal)
                        AddUniqueCandidate(_lockCandidateScratch, _lockBuildingScratch[i]);
                }

                int anchorDfId = ResolveCurrentLocalSwitchAnchorId(myActor);
                float nowTap2 = Time.realtimeSinceStartup;
                // Bugfix #2A: Only reuse anchor on rapid 3-btn taps when <=1 candidate exists; >=2 candidates ALWAYS cycle
                bool keepRapidThreeBtnDf = isThreeBtnStyle &&
                    _lockCandidateScratch.Count <= 1 &&
                    _lastThreeBtnTapType == 2 && (nowTap2 - _lastThreeBtnTapTime) <= 0.55f &&
                    anchorDfId > 0;
                if (keepRapidThreeBtnDf)
                {
                    BattleActor anchorDf = FindBattleActorByIdInBattle(battle, anchorDfId);
                    if (anchorDf != null &&
                        (IsMinionOrMonsterType(anchorDf.ActorType) || IsTowerOrBaseType(anchorDf.ActorType)) &&
                        WemobaLanLockstepDriver.IsValidEnemyAimTarget(myActor, anchorDf) &&
                        GetEdgeDistanceD4(myActor, anchorDf) <= atkRangeTolGlobal)
                    {
                        chosen = anchorDf;
                    }
                }
                if (chosen == null)
                {
                    chosen = PickNextUnvisitedTarget(
                        _lockCandidateScratch,
                        _onlineVisitedDogfaceIds,
                        _onlineVisitedDogfaceTimes,
                        anchorDfId);
                }
                if (isThreeBtnStyle)
                {
                    _lastThreeBtnTapType = 2;
                    _lastThreeBtnTapTime = nowTap2;
                }
            }
            else if (lt == 0)
            {
                BattleActor pending = null;
                if (_lastRequestedOnlineLockTargetId > 0 &&
                    WemobaLanLockstepDriver.HasInFlightExplicitPick(_lastRequestedOnlineLockTargetId))
                {
                    pending = FindBattleActorByIdInBattle(battle, _lastRequestedOnlineLockTargetId);
                }

                if (CanBasicAttackSeek(myActor, pending))
                {
                    chosen = pending;
                    preserveRecentPendingLock = true;
                }
                else
                {
                    chosen = ResolveBasicAttackTarget(myActor);
                    preserveRecentPendingLock = false;
                }

                // A failed attack search is not a Pick(0). Invalid aims are retired
                // symmetrically by the driver, while distant observation locks survive.
                if (chosen == null) return true;

                if (_explicitUserLockedTargetId > 0 && _explicitUserLockedTargetId != chosen.ActorId)
                {
                    _explicitUserLockedTargetId = 0;
                }
            }

            int curFrame = drv.GetCurrentFrame();
            if (chosen != null && !WemobaLanLockstepDriver.CanPick(myActor, chosen))
            {
                RejectLocalPick(myActor, chosen.ActorId);
                return true;
            }
            bool hasLockedTarget = preserveRecentPendingLock;
            if (!preserveRecentPendingLock)
            {
                if (chosen != null)
                {
                    hasLockedTarget = true;
                    if (lt == 1 || lt == 2)
                    {
                        _explicitUserLockedTargetId = chosen.ActorId;
                        ApplyLocalTargetVisualPreviewOnly(myActor, chosen.actorInfo);
                    }
                    else if (lt == 0 && chosen != myActor.curAim)
                    {
                        if (_explicitUserLockedTargetId > 0 && _explicitUserLockedTargetId != chosen.ActorId)
                        {
                            _explicitUserLockedTargetId = 0;
                        }
                        ApplyLocalTargetVisualPreviewOnly(myActor, chosen.actorInfo);
                    }
                    if (lt != 0 || chosen != myActor.curAim ||
                        (_lastRequestedOnlineLockTargetId > 0 &&
                         _lastRequestedOnlineLockTargetId != chosen.ActorId &&
                         WemobaLanLockstepDriver.HasInFlightExplicitPick(_lastRequestedOnlineLockTargetId)))
                    {
                        _lastRequestedOnlineLockTargetId = chosen.ActorId;
                        _lastRequestedOnlineLockTime = Time.realtimeSinceStartup;

                        BattleInputArgs_Pick pickArgs = new BattleInputArgs_Pick();
                        pickArgs.Init(chosen.ActorId);
                        BattleInput pickInput = new BattleInput();
                        pickInput.Init(7, curFrame, myPid, pickArgs);
                        drv.CurrentInputCollection.Append(pickInput);
                    }
                }
                else if (lt == 1 || lt == 2)
                {
                    // No selectable target of the requested category in range: show owner-only hint without empty air-swing
                    try
                    {
                        string noTargetMsg = (CoreEntry.dataMgr != null) ? CoreEntry.dataMgr.GetString("1016") : null;
                        if (string.IsNullOrEmpty(noTargetMsg))
                        {
                            noTargetMsg = (lt == 1) ? "附近没有可攻击的敌方英雄" : "附近没有可攻击的小兵或防御塔";
                        }
                        TipsMgr.ShowTransParentTips(
                            noTargetMsg,
                            new Color(0.99607843f, 0.99607843f, 0.99607843f),
                            new Vector3(0f, -180f, 0f),
                            1.0f,
                            string.Empty);
                    }
                    catch
                    {
                    }
                    return true;
                }
            }

            // Match official BattleInputHander::HandleLock:
            //   - LockAny (0)     : main Attack button -> casts Normal Attack
            //   - 3-Button Mode (SkillHandlerMgr.isBtnSwitch && btnSwitchStyle == 1): tapping Hero (1) or
            //     Minion/Tower (2) locks target AND immediately swings Normal Attack (push tower in 1 tap!)
            //   - 1-Button Switch Mode: LockHero (1) / LockDogFace (2) switches/locks target without forced swing
            bool threeBtnInstantAttack =
                (lt == 1 || lt == 2) &&
                hasLockedTarget &&
                SkillHandlerMgr.Instance != null &&
                SkillHandlerMgr.Instance.isBtnSwitch &&
                SkillHandlerMgr.Instance.btnSwitchStyle == 1;
            if (!blockedAttack && (lt == 0 || threeBtnInstantAttack) && CanBasicAttackSeek(myActor, chosen))
            {
                int normalSkillId = (myActor.behavior != null) ? myActor.behavior.GetNormalSkillID() : 0;
                if (normalSkillId > 0)
                {
                    BattleInput skillInput = mediator.CreateSkillInput(
                        normalSkillId,
                        false,
                        LogicVector3.Zero(),
                        LogicVector3.Zero(),
                        curFrame);
                    if (skillInput != null)
                    {
                        drv.CurrentInputCollection.Append(skillInput);
                    }
                }
            }

            drv.ControllerFramTick();
            return true;
        }

        private static BattleActor FindBattleActorByIdInTeam(BattleTeam team, int actorId)
        {
            if (team == null || team.Members == null || actorId <= 0)
            {
                return null;
            }
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a != null && !a.IsInvalid && a.ActorId == actorId)
                {
                    return a;
                }
            }
            return null;
        }

        private static BattleActor FindBattleActorByIdInBattle(Battle battle, int actorId)
        {
            if (battle == null || actorId <= 0)
            {
                return null;
            }
            if (WemobaLanSession.IsOnlineGame)
                return battle.ActorManager != null ? battle.ActorManager.GetActorById(actorId) : null;
            BattleActor found = FindBattleActorByIdInTeam(battle.BlueTeam, actorId);
            if (found != null) return found;
            found = FindBattleActorByIdInTeam(battle.RedTeam, actorId);
            if (found != null) return found;
            found = FindBattleActorByIdInTeam(battle.WhiteTeam, actorId);
            if (found != null) return found;
            if (battle.ActorManager != null)
            {
                BattleActor fromMgr = battle.ActorManager.GetActorById(actorId);
                if (fromMgr != null && !fromMgr.IsInvalid)
                {
                    return fromMgr;
                }
            }
            return null;
        }

        public static void OnPvpBattleTestInitParams(PvpBattleTest test)
        {
            if (!WemobaLanSession.IsOnlineGame || test == null || CoreEntry.gameContext == null)
            {
                return;
            }
            test.bcparams = CoreEntry.gameContext.bcparams;
        }

        public static bool IsOnlineMatch()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static void EnsureBattleEffectPoolCaps()
        {
            WemobaGraphicsQuality.EnsureEffectPoolCaps();
        }

        public static void FlushOnlineDriverInputs()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return;
            }
            BattleDriver drv = BattleDriver.Instance;
            if (drv is WemobaLanLockstepDriver)
            {
                drv.ControllerFramTick();
            }
        }

        public static void OnBattleInit(Battle battle)
        {
            _isHoldingAllyAvatar = false;
            _holdingAllyInfo = null;
            _hasSavedCameraMoveMode = false;
            _savedCameraMoveMode = BattleCamera.eCameraMoveMode.StapMoveMode;
            _origUiLocalPositions.Clear();
            _origUiStretchRelSizes.Clear();
            WemobaTargetRingOverlay.Reset();
            WemobaSkillCancelFix.ResetMatchState();
            WemobaShopAndGems.ResetInBattlePreOrder();
            WemobaSurrenderAndModeRules.OnBattleReset();
            WemobaSurrenderAndModeRules.ApplyAramInitialGoldIfNeeded(battle);
            ResetOnlineBattleHooksState();
            EnsureBattleEffectPoolCaps();
            WemobaBattleRenderGuard.ResetMatch();
            try { WemobaHomeThemeDrawer.CloseDrawerIfOpen(); }
            catch (Exception ex) { CameraModuleError(9, "drawer", ex); }
            WemobaGraphicsQuality.SelectBattleScene(battle);
            WemobaGraphicsQuality.ApplyGraphicsQuality(true);
            EnsureWideBattleCameraViewRange();
            WemobaBattlePrewarmer.RunPrewarmUnderLoading(battle);

            if (!WemobaLanSession.IsOnlineGame)
            {
                WemobaLanSession.MatchEndReported = false;
                WemobaLanSession.LastMatchWinningTeam = 0;
                WemobaLanSession.LastMatchEndReason = "";
                try
                {
                    BattleServerLogicCtrl.PVPResult = null;
                }
                catch
                {
                }
            }
            else if (battle != null && WemobaLanSession.CurrentMatchInit != null)
            {
                Battle.m_OpenRedTeamLogic = true;
                Battle.m_OpenBlueTeamLogic = true;
                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.isGroupBattleActor = true;
                }
                uint seed = WemobaLanSession.CurrentMatchInit.RandomSeed;
                if (seed == 0u) seed = 1u;
                if (battle.m_BattleRand != null)
                {
                    battle.m_BattleRand.BeginRandom((long)seed);
                }
                WemobaLanDetRandom.SeedAll(seed);
                EnsureOnlineGrassZonesScanned();
            }
        }

        public static bool OnSendCmdMoveEnd(Battle battle)
        {
            if (!WemobaLanSession.IsOnlineGame || battle == null)
            {
                return false;
            }
            BattleDriver drv = BattleDriver.Instance;
            if (drv == null || drv.CurrentInputCollection == null)
            {
                return true;
            }
            int myPid = WemobaLanSession.MySlot + 1;
            BattleInputArgs_MoveEnd args = new BattleInputArgs_MoveEnd();
            BattleInput input = new BattleInput();
            input.Init(3, drv.GetCurrentFrame(), myPid, args);
            drv.CurrentInputCollection.Append(input);
            return true;
        }

        public static int IsLocalHeroOverride(int teamTypeInt, BattleHero hero, int position)
        {
            if (WemobaOfflineCustomRoom.IsLaunchingOrInBattle)
            {
                if (hero == null || hero.IsInvalid || position < 0) return 0;
                int myTeamType = (WemobaOfflineCustomRoom.PlayerTeam == 1)
                    ? (int)BattleTeamType.TeamType_Blue
                    : (int)BattleTeamType.TeamType_Red;
                return (teamTypeInt == myTeamType && position == 0) ? 1 : 0;
            }
            if (!WemobaLanSession.IsOnlineGame || WemobaLanSession.CurrentMatchInit == null)
            {
                return -1;
            }
            if (hero == null || hero.IsInvalid || position < 0)
            {
                return 0;
            }
            int teamSize = (WemobaLanSession.CurrentMatchInit.Mode == "1v1") ? 1 :
                           ((WemobaLanSession.CurrentMatchInit.Mode == "3v3") ? 3 : 5);
            int actualSlot = -1;
            if (teamTypeInt == (int)BattleTeamType.TeamType_Blue)
            {
                int[] blueSlots = WemobaLanSession.OnlineBlueSlots;
                if (blueSlots != null && blueSlots.Length > 0)
                {
                    if (position < blueSlots.Length)
                    {
                        actualSlot = blueSlots[position];
                    }
                }
                else if (position < teamSize)
                {
                    actualSlot = position;
                }
            }
            else if (teamTypeInt == (int)BattleTeamType.TeamType_Red)
            {
                int[] redSlots = WemobaLanSession.OnlineRedSlots;
                if (redSlots != null && redSlots.Length > 0)
                {
                    if (position < redSlots.Length)
                    {
                        actualSlot = redSlots[position];
                    }
                }
                else if (position < teamSize)
                {
                    actualSlot = teamSize + position;
                }
            }

            if (actualSlot >= 0 && actualSlot == WemobaLanSession.MySlot)
            {
                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.OwnerPlayerObjID = hero.ActorId;
                    CoreEntry.gameContext.battleTeamType = (teamTypeInt == (int)BattleTeamType.TeamType_Blue)
                        ? BattleTeamType.TeamType_Blue
                        : BattleTeamType.TeamType_Red;
                }
                return 1;
            }
            return 0;
        }

        // ---------------- Defense Tower AI Safeguard & Anti-Spam Tower Tip Filter ----------------

        public static void EnsureTowerAiReady(BattleTower tower)
        {
            if (tower == null || tower.IsInvalid)
            {
                return;
            }
            try
            {
                if (tower.m_InitAIID <= 0)
                {
                    tower.m_InitAIID = 3001;
                }
                if (tower.m_AISystem == null)
                {
                    tower.m_AISystem = new AISystem(tower);
                    tower.m_AISystem.OnInit();
                }
                if (tower.m_AISystem.m_BevRootNode == null)
                {
                    tower.m_AISystem.CreateAIByID(tower.m_InitAIID);
                }
                tower.m_AISystem.m_bEnableAI = true;
                tower.m_AISystem.m_bGuideEnableAI = true;
                tower.m_AISystem.m_bOpenVisual = true;
                tower.EnableAI(true);
                tower.EnableAutoAI(true);

                // Bugfix: Blue_tower_pre uniquely ships an enabled Unity NavMeshAgent component that
                // binds to moba4's tighter obstacle hole and shoves/displaces Blue outer tower 2548 off its pedestal!
                if (tower.actorInfo != null && tower.actorInfo.sceneObj != null)
                {
                    Component[] navAgents = tower.actorInfo.sceneObj.GetComponentsInChildren(typeof(UnityEngine.NavMeshAgent), true);
                    if (navAgents != null)
                    {
                        for (int i = 0; i < navAgents.Length; i++)
                        {
                            UnityEngine.NavMeshAgent ag = navAgents[i] as UnityEngine.NavMeshAgent;
                            if (ag != null && ag.enabled)
                            {
                                ag.enabled = false;
                            }
                        }
                    }
                    if (tower.actorInfo.Transform != null)
                    {
                        tower.actorInfo.sceneObj.transform.position = tower.actorInfo.Transform.position.ToFloat();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] EnsureTowerAiReady warning: " + ex.Message);
            }
        }

                public static bool ShouldBlockNoviceGuideInterface(string uiName)
                {
                    if (string.IsNullOrEmpty(uiName))
                    {
                        return false;
                    }
                    switch (uiName)
                    {
                        case "WelcomeNewPlayer":
                        case "XiaoShiMeiGuide":
                        case "SysBattleChatGuide":
                        case "BattleGuide":
                        case "Guid_graduation":
                        case "Guid_pve_award":
                        case "Chapter36GuidePanel":
                        case "PVP5v5MaxOpenTips":
                        case "PVPQualifyingOpentips":
                        case "NewTaskTips":
                        case "PVPUnlockTalentSkillTips":
                        case "SysPVPRepeaterGuider":
                        case "SysPVPRepeaterGuiderStep2":
                        case "SysPVPRepeaterGuiderStatics":
                        case "SysPVPHeroGuideStep1":
                        case "SysPVPHeroGuideStep2":
                        case "SysPVEGuiderStep1":
                        case "SysPVEGuiderStep2":
                        case "SysPVEGuiderStep3":
                        case "SysHeroListGuider":
                        case "SysHeroInfoGuider":
                        case "SysEquipmentGuider":
                        case "SysHeroCallGuider":
                        case "SysPVPSchoolGuiderStep1":
                        case "SysPVPSchoolGuiderStep2":
                        case "SysSettingGuider":
                        case "SysPVPForceGuiderStep1":
                        case "SysPVPForceGuiderStep2":
                        case "SysPVPForceGuiderStep3":
                        case "SysTalentSkillGuideStep1":
                        case "SysTalentSkillGuideStep2":
                        case "SysTaskGuideStep1":
                        case "SysTaskGuideStep2":
                        case "SysPVPAdwanceGuiderStep1":
                        case "SysPVPAdwanceGuiderStep2":
                        case "SysPVPAdwanceGuiderStep3":
                        case "SysAsynArenaGuideStep1":
                        case "SysAsynArenaGuideStep2":
                        case "SysPVPStoneGuideStep1":
                        case "SysPVPStoneGuideStep2":
                        case "SysPVPStoneGuideStep3":
                        case "SysPVPStoneGuideStep4":
                            return true;
                        default:
                            return false;
                    }
                }

                public static bool ShouldBlockTowerTipText(string txt)
                {
                    if (string.IsNullOrEmpty(txt))
                    {
                        return false;
                    }
                    // Strictly preserve open-source anti-resale notice, tower/base-destroyed, dragon, kill & multi-kill, surrender & AFK notices
                    if (txt.IndexOf("开源免费") >= 0 ||
                        txt.IndexOf("倒卖") >= 0 ||
                        txt.IndexOf("摧毁") >= 0 ||
                        txt.IndexOf("攻破") >= 0 ||
                        txt.IndexOf("击破") >= 0 ||
                        txt.IndexOf("击毁") >= 0 ||
                        txt.IndexOf("黑天魔王") >= 0 ||
                        txt.IndexOf("加入战场") >= 0 ||
                        txt.IndexOf("大龙") >= 0 ||
                        txt.IndexOf("小龙") >= 0 ||
                        txt.IndexOf("巨龙") >= 0 ||
                        txt.IndexOf("击败") >= 0 ||
                        txt.IndexOf("击杀") >= 0 ||
                        txt.IndexOf("第一滴血") >= 0 ||
                        txt.IndexOf("双杀") >= 0 ||
                        txt.IndexOf("三杀") >= 0 ||
                        txt.IndexOf("四杀") >= 0 ||
                        txt.IndexOf("五杀") >= 0 ||
                        txt.IndexOf("超神") >= 0 ||
                        txt.IndexOf("团灭") >= 0 ||
                        txt.IndexOf("投降") >= 0 ||
                        txt.IndexOf("托管") >= 0)
                    {
                        return false;
                    }
                    bool hasBuildingSubject =
                        txt.IndexOf("防御塔") >= 0 ||
                        txt.IndexOf("水晶") >= 0 ||
                        txt.IndexOf("基地") >= 0 ||
                        txt.IndexOf("大本营") >= 0;
                    if (hasBuildingSubject)
                    {
                        if (txt.IndexOf("正在被攻击") >= 0 ||
                            txt.IndexOf("正在攻击") >= 0 ||
                            txt.IndexOf("受到攻击") >= 0 ||
                            txt.IndexOf("遭受攻击") >= 0 ||
                            txt.IndexOf("承受伤害") >= 0 ||
                            txt.IndexOf("小兵") >= 0 ||
                            txt.IndexOf("攻击提示") >= 0 ||
                            txt.IndexOf("提示") >= 0 ||
                            txt.IndexOf("提升") >= 0 ||
                            txt.IndexOf("小心") >= 0 ||
                            txt.IndexOf("离开") >= 0 ||
                            txt.IndexOf("撤离") >= 0 ||
                            txt.IndexOf("锁定") >= 0 ||
                            txt.IndexOf("攻击范围") >= 0 ||
                            txt.IndexOf("警戒") >= 0 ||
                            txt.IndexOf("伤害递增") >= 0 ||
                            txt.IndexOf("连续攻击") >= 0 ||
                            txt.IndexOf("保护") >= 0)
                        {
                            return true;
                        }
                    }
                    if (txt.IndexOf("推荐装备") >= 0 ||
                        txt.IndexOf("购买装备") >= 0 ||
                        txt.IndexOf("点击购买") >= 0 ||
                        txt.IndexOf("快捷购买") >= 0 ||
                        txt.IndexOf("点击加点") >= 0 ||
                        txt.IndexOf("升级技能") >= 0 ||
                        txt.IndexOf("学习技能") >= 0 ||
                        txt.IndexOf("技能加点") >= 0 ||
                        txt.IndexOf("生命值过低") >= 0 ||
                        txt.IndexOf("血量过低") >= 0 ||
                        txt.IndexOf("点击回城") >= 0 ||
                        txt.IndexOf("回城恢复") >= 0 ||
                        txt.IndexOf("新手引导") >= 0 ||
                        txt.IndexOf("新手教学") >= 0)
                    {
                        return true;
                    }
                    return false;
                }

                public static bool ShouldBlockGuideTowerDialog(string content, string title)
                {
                    return true;
                }

                public static bool ShouldBlockGuideTowerDialogParam(BattleGuideUI.ShowDialogParam param)
                {
                    return true;
                }

        public static bool ShouldIgnoreJoystickMoveEnd(EasyJoyStickHandle handle)
        {
            BattleDriver drv = BattleDriver.Instance;
            Battle battle = (drv != null) ? drv.CurrentBattle : null;
            bool invalid = (drv == null ||
                            battle == null ||
                            battle.PlayerManager == null ||
                            drv.CurrentInputCollection == null ||
                            V.M == null ||
                            drv.m_bBattleIsFinished ||
                            drv.m_bWillEndBattle ||
                            WemobaLanSession.MatchEndReported ||
                            battle.CheckRunningComplete());
            if (invalid)
            {
                if (handle != null)
                {
                    handle.isMoving = false;
                }
                try
                {
                    BattleActorPicker.IsJoystickInUse = false;
                }
                catch
                {
                }
                return true;
            }
            return false;
        }

        // ---------------- Left Teammate Avatar Hold-to-Peek Camera (Offline & Online) ----------------

        private static bool _isHoldingAllyAvatar = false;
        private static AllyHeroInfo _holdingAllyInfo = null;
        private static bool _hasSavedCameraMoveMode = false;
        private static BattleCamera.eCameraMoveMode _savedCameraMoveMode = BattleCamera.eCameraMoveMode.StapMoveMode;

        public static void ResetBattleCameraToSelf(BattleCamera cam)
        {
            _isHoldingAllyAvatar = false;
            _holdingAllyInfo = null;

            if (cam == null)
            {
                cam = BattleCamera.Instance;
            }
            if (cam == null)
            {
                return;
            }
            try
            {
                cam.LookTarget(null);
                if (_hasSavedCameraMoveMode)
                {
                    cam.cameraMoveMode = _savedCameraMoveMode;
                    _hasSavedCameraMoveMode = false;
                }
                cam.Reset();
            }
            catch
            {
            }
        }

        public static bool InterceptAllyHeroOnPress(AllyHeroInfo info, bool pressed)
        {
            AllyHeroInfo.CanPressFollow = true;
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null || owner.IsInvalid || owner.OwnerBattle == null || owner.OwnerBattle.CheckRunningComplete())
            {
                ResetBattleCameraToSelf(BattleCamera.Instance);
                return true;
            }
            BattleCamera cam = BattleCamera.Instance;
            if (cam == null)
            {
                return true;
            }

            if (pressed)
            {
                BattleActor ally = null;
                if (info != null && info.actorInfoRef != null && info.actorInfoRef.IsAlive)
                {
                    ActorInfo ai = info.actorInfoRef.Target as ActorInfo;
                    if (ai != null && ai.battleActor != null && !ai.battleActor.IsInvalid)
                    {
                        ally = ai.battleActor;
                    }
                }

                if (ally == null)
                {
                    return true;
                }

                _isHoldingAllyAvatar = true;
                _holdingAllyInfo = info;

                if (!_hasSavedCameraMoveMode)
                {
                    _savedCameraMoveMode = cam.cameraMoveMode;
                    _hasSavedCameraMoveMode = true;
                }

                // Write backing field cameraMoveMode directly so set_CameraMoveMode never hits lockCameraMode or calls Reset()!
                cam.LookTarget(ally);
                cam.cameraMoveMode = BattleCamera.eCameraMoveMode.EasyJoysticMoveMode;
                cam.lastOffset = Vector3.zero;
                cam.transToTarget = false;
                cam.isFrozen = false;

                if (ally.actorInfo != null && ally.actorInfo.sceneObj != null)
                {
                    Vector3 pos = ally.GetActorGroundPosition();
                    cam.m_bufferedPosition = pos;
                    cam.SetRealPosition(pos);
                }
            }
            else
            {
                // Release immediately returns camera to self (eliminates accidental <0.30s lock-in)
                if (_holdingAllyInfo == null || _holdingAllyInfo == info)
                {
                    ResetBattleCameraToSelf(cam);
                }
            }
            return true;
        }

        public static void SnapCameraToSelfOnLocalMove()
        {
            // While holding an ally portrait to peek, let left joystick keep moving without interrupting camera!
            if (_isHoldingAllyAvatar)
            {
                return;
            }
            BattleCamera cam = BattleCamera.Instance;
            if (cam != null && cam._targetActor != null)
            {
                ResetBattleCameraToSelf(cam);
            }
        }

        private static BattleActor ResolveLocalOverlayTarget()
        {
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null || battle.CheckRunningComplete()) return null;
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null || owner.IsInvalid) return null;

            if (WemobaLanSession.IsOnlineGame &&
                _localVisualPreviewTargetId > 0 &&
                WemobaLanLockstepDriver.HasInFlightExplicitPick(_localVisualPreviewTargetId))
            {
                BattleActor preview = FindBattleActorByIdInBattle(battle, _localVisualPreviewTargetId);
                if (preview != null && !preview.IsInvalid && preview.actorInfo != null && !preview.actorInfo.IsDead())
                {
                    return preview;
                }
            }

            return owner.curAim;
        }

        private static void EnsureWideBattleCameraViewRange()
        {
            EnsureBattleEffectPoolCaps();
            if (WemobaLanSession.IsOnlineGame)
            {
                BattleCamera.cameraVisiableCtrlEnable = false;
            }
            bool isWide = (Screen.height > 0 && Screen.width > 0 && ((float)Screen.width / (float)Screen.height) > 1.85f);
            if (!WemobaLanSession.IsOnlineGame && !isWide)
            {
                return;
            }
            if (BattleCamera.viewRange < 85f)
            {
                BattleCamera.viewRange = 85f;
            }
            int expectedLogicLen = (int)(BattleCamera.viewRange * 10000f);
            if (BattleCamera.viewRangeLogicLen != expectedLogicLen)
            {
                BattleCamera.viewRangeLogicLen = expectedLogicLen;
            }
        }

        private static readonly float[] _nextCameraError = new float[10];

        private static void CameraModuleError(int index, string module, Exception ex)
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextCameraError[index]) return;
            _nextCameraError[index] = now + 10f;
            Debug.LogWarning("[WemobaCamera] " + module + " " + ex.Message);
        }

        public static void OnBattleCameraPreLateUpdate(BattleCamera cam)
        {
            try { WemobaBattleRenderGuard.Tick(cam); }
            catch (Exception ex) { CameraModuleError(0, "render", ex); }
            try { WemobaGraphicsQuality.TickBattleVisuals(); }
            catch (Exception ex) { CameraModuleError(1, "quality", ex); }
            try { WemobaWildRiftTargeting.Tick(); }
            catch (Exception ex) { CameraModuleError(2, "target", ex); }
            try { TickHoldNormalAttack(); }
            catch (Exception ex) { CameraModuleError(3, "attack", ex); }
            try { WemobaSkillCancelFix.TickInBattle(); }
            catch (Exception ex) { CameraModuleError(4, "cancel", ex); }
            try { WemobaBattleChatGuard.Tick(); }
            catch (Exception ex) { CameraModuleError(5, "chat", ex); }
            try { WemobaTargetRingOverlay.Tick(ResolveLocalOverlayTarget()); }
            catch (Exception ex) { CameraModuleError(6, "ring", ex); }
            if (cam == null) return;
            try { EnsureWideBattleCameraViewRange(); }
            catch (Exception ex) { CameraModuleError(7, "view", ex); }
            try { TickCameraFollow(cam); }
            catch (Exception ex) { CameraModuleError(8, "follow", ex); }
        }

        private static void TickCameraFollow(BattleCamera cam)
        {
            // Replay Pass-2 Camera Patrol: periodically cycle camera across alive heroes to stress render-culling determinism
            if (WemobaLanSession.IsReplayMode && WemobaLanSession.ActiveReplayCtrl != null &&
                WemobaLanSession.ActiveReplayCtrl.CameraPatrolFrames > 0 &&
                BattleUitls.CurrentBattle != null && !BattleUitls.CurrentBattle.CheckRunningComplete())
            {
                int patrolPeriod = WemobaLanSession.ActiveReplayCtrl.CameraPatrolFrames;
                int patrolIdx = (int)((WemobaLanLockstepDriver.ExecutedAuthoritativeFrames / (long)patrolPeriod) % 10L);
                BattleActor patrolTarget = FindReplayHeroBySlotIndex(BattleUitls.CurrentBattle, patrolIdx);
                if (patrolTarget != null && !patrolTarget.IsInvalid)
                {
                    cam.LookTarget(patrolTarget);
                    cam.cameraMoveMode = BattleCamera.eCameraMoveMode.EasyJoysticMoveMode;
                    cam.isFrozen = false;
                    cam.transToTarget = false;
                    return;
                }
            }

            if (cam._targetActor == null)
            {
                _isHoldingAllyAvatar = false;
                _holdingAllyInfo = null;
                return;
            }
            if (BattleUitls.CurrentBattle == null || BattleUitls.CurrentBattle.CheckRunningComplete() || cam._targetActor.IsInvalid)
            {
                ResetBattleCameraToSelf(cam);
                return;
            }
            if (_isHoldingAllyAvatar)
            {
                bool anyPointerDown = (Input.touchCount > 0) || Input.GetMouseButton(0);
                bool avatarAlive = (_holdingAllyInfo != null && _holdingAllyInfo.gameObject != null && _holdingAllyInfo.gameObject.activeInHierarchy);
                if (!anyPointerDown || !avatarAlive)
                {
                    ResetBattleCameraToSelf(cam);
                    return;
                }
            }
            if (!_hasSavedCameraMoveMode)
            {
                _savedCameraMoveMode = cam.cameraMoveMode;
                _hasSavedCameraMoveMode = true;
            }
            cam.cameraMoveMode = BattleCamera.eCameraMoveMode.EasyJoysticMoveMode;
            cam.isFrozen = false;
            cam.transToTarget = false;
        }

        // ---------------- Online Overhead Nickname & Loading Cards ----------------

        public static void OnUnitHeadUpdateName(UnitHeadInfo head)
        {
            if (!WemobaLanSession.IsOnlineGame || head == null || head.levelInfo == null || head.attachedActor == null)
            {
                return;
            }
            BattleActor actor = head.attachedActor.battleActor;
            if (actor == null) return;
            if (actor.ActorType != 0)
            {
                actor = actor.GetStatisticsActor();
                if (actor == null) return;
            }
            MatchRosterSlot rs = WemobaLanSession.GetSlotForActor(actor);
            if (rs != null && !string.IsNullOrEmpty(rs.Nickname))
            {
                head.levelInfo.SetPlayerName(rs.Nickname);
                if (CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null && CoreEntry.gameContext.battleInfo.showPlayerName)
                {
                    head.levelInfo.EnablePlayerName();
                }
                else
                {
                    head.levelInfo.DisablePlayerName();
                }
            }
        }

        public static void OnPvcLoadingInit(PVCLoadingCtrl ctrl)
        {
            if (WemobaOfflineCustomRoom.IsInBattle)
            {
                WemobaOfflineCustomRoom.OnPvcLoadingInit(ctrl);
                return;
            }
            if (!WemobaLanSession.IsOnlineGame || ctrl == null || WemobaLanSession.CurrentMatchInit == null)
            {
                return;
            }
            try
            {
                MatchInitData init = WemobaLanSession.CurrentMatchInit;
                int teamSize = (init.Mode == "1v1") ? 1 : ((init.Mode == "3v3") ? 3 : 5);
                if (init.Mode != "1v1")
                {
                    if (ctrl.pvc1 != null) ctrl.pvc1.SetActive(false);
                    if (ctrl.pvc3 != null) ctrl.pvc3.SetActive(true);
                }
                else
                {
                    if (ctrl.pvc1 != null) ctrl.pvc1.SetActive(true);
                    if (ctrl.pvc3 != null) ctrl.pvc3.SetActive(false);
                }

                int[] blueSlots = WemobaLanSession.OnlineBlueSlots;
                int[] redSlots = WemobaLanSession.OnlineRedSlots;
                ApplyOnlineLoadingSide(ctrl.myTeam, init, blueSlots, 0, teamSize);
                ApplyOnlineLoadingSide(ctrl.enemyTeam, init, redSlots, teamSize, teamSize);

                if (init.Mode == "1v1" && ctrl.pvc1 != null)
                {
                    Component[] pvc1Cards = ctrl.pvc1.GetComponentsInChildren(typeof(PVCPlayerItem), true);
                    if (pvc1Cards != null && pvc1Cards.Length > 0)
                    {
                        PVCPlayerItem blueCard = pvc1Cards[0] as PVCPlayerItem;
                        if (blueCard != null)
                        {
                            int bSlot = (blueSlots != null && blueSlots.Length > 0) ? blueSlots[0] : 0;
                            ApplyOnlineLoadingCard(blueCard, init, bSlot, teamSize);
                        }
                        if (pvc1Cards.Length > 1)
                        {
                            PVCPlayerItem redCard = pvc1Cards[1] as PVCPlayerItem;
                            if (redCard != null)
                            {
                                int rSlot = (redSlots != null && redSlots.Length > 0) ? redSlots[0] : teamSize;
                                ApplyOnlineLoadingCard(redCard, init, rSlot, teamSize);
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static void ApplyOnlineLoadingCard(PVCPlayerItem card, MatchInitData init, int slot, int teamSize)
        {
            if (card == null || init == null) return;
            MatchRosterSlot rs = WemobaLanSession.FindRosterSlot(init, slot, teamSize);
            if (rs == null) return;

            card.isme = (slot == WemobaLanSession.MySlot);
            if (card.playerNameTxt != null && !string.IsNullOrEmpty(rs.Nickname))
            {
                card.playerNameTxt.text = (slot == WemobaLanSession.MySlot)
                    ? ("[ffcc33]" + rs.Nickname + "[-]")
                    : rs.Nickname;
            }
            if (rs.ResolvedSkinId > 0)
            {
                if (card.heroNameTxt != null)
                {
                    HeroSkinDesc desc = HeroSkinMgr.GetSkinDesc(rs.ResolvedSkinId);
                    if (desc != null && desc.szName != null)
                    {
                        string rawName = GameDataMgr.GetDBString(desc.szName);
                        if (!string.IsNullOrEmpty(rawName))
                        {
                            card.heroNameTxt.text = HeroSkinMgr.GetSkinHorizonName(rawName);
                        }
                    }
                }
                card.ShowSkinLogo(rs.ResolvedSkinId);
                string midTex = HeroSkinMgr.GetSkinMiddleTextureName(rs.ResolvedHeroId, rs.ResolvedSkinId.ToString());
                LoadingArtwork.ApplyPvc(card, rs.ResolvedHeroId, rs.ResolvedSkinId, midTex, card.OnLoadFinish);
            }
            else
            {
                card.ShowSkinLogo(0);
                if (card.heroNameTxt != null && rs.ResolvedHeroId > 0)
                {
                    string defaultRoleName = ActorDataBase.GetRoleName(rs.ResolvedHeroId);
                    if (!string.IsNullOrEmpty(defaultRoleName))
                    {
                        card.heroNameTxt.text = defaultRoleName;
                    }
                }
                if (rs.ResolvedHeroId > 0)
                {
                    string defaultMidTex = HeroSkinMgr.GetSkinMiddleTextureName(rs.ResolvedHeroId, "0");
                    LoadingArtwork.ApplyPvc(card, rs.ResolvedHeroId, 0, defaultMidTex, card.OnLoadFinish);
                }
            }
        }

        private static void ApplyOnlineLoadingSide(List<PVCPlayerItem> items, MatchInitData init, int[] sideSlots, int slotBase, int teamSize)
        {
            if (items == null) return;
            int limit = (sideSlots != null && sideSlots.Length > 0) ? sideSlots.Length : teamSize;
            for (int i = 0; i < items.Count && i < limit; i++)
            {
                PVCPlayerItem card = items[i];
                if (card == null) continue;
                int slot = (sideSlots != null && i < sideSlots.Length) ? sideSlots[i] : (slotBase + i);
                ApplyOnlineLoadingCard(card, init, slot, teamSize);
            }
        }

        // ---------------- Symmetric AI & Respawn Protection ----------------

        public static bool OnReadyPhaseLeave(Battle battle)
        {
            if (!WemobaLanSession.IsOnlineGame || battle == null)
            {
                return false;
            }
            if (battle.RedTeam != null)
            {
                battle.RedTeam.EnableAllHeroAI(true);
                ApplyTeamAutoAIFlags(battle.RedTeam);
            }
            if (battle.BlueTeam != null)
            {
                battle.BlueTeam.EnableAllHeroAI(true);
                ApplyTeamAutoAIFlags(battle.BlueTeam);
            }
            return true;
        }

        private static void ApplyTeamAutoAIFlags(BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; i++)
            {
                BattleActor actor = team.Members[i];
                if (actor != null)
                {
                    bool useAuto = WemobaLanSession.ShouldActorUseAutoAI(actor);
                    actor.EnableAutoAI(useAuto);
                    actor.SetPVPMobaHostAI(useAuto);
                }
            }
        }

        private static void EnableTeamHeroesAISymmetrically(BattleTeam team)
        {
            if (team == null || team.Members == null)
            {
                return;
            }
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleHero h = members[i] as BattleHero;
                if (h != null && !h.IsInvalid)
                {
                    h.EnableAI(true);
                }
            }
        }

        public static bool InterceptOnlineOnTimeOpenAI(Moba.PvcMobaPhase_Running phase, Battle battle)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (phase == null || battle == null)
            {
                return true;
            }
            if (!phase.m_bAIOpenFinish)
            {
                EnableTeamHeroesAISymmetrically(battle.BlueTeam);
                EnableTeamHeroesAISymmetrically(battle.RedTeam);
                phase.m_bAIOpenFinish = true;
            }
            return true;
        }

        public static bool OnRunningTimeOpenAI(PvcMobaPhase_Running phase, Battle battle)
        {
            return InterceptOnlineOnTimeOpenAI(phase, battle);
        }

        public static void OnActorRespawnAI(BattleActor actor)
        {
            if (!WemobaLanSession.IsOnlineGame || actor == null)
            {
                return;
            }
            if (BattleUitls.isPlayer(actor))
            {
                ClearOnlineLocalTargetSwitchCaches(true);
            }
            if (actor.ActorType == 0)
            {
                bool useAuto = WemobaLanSession.ShouldActorUseAutoAI(actor);
                actor.EnableAI(true);
                actor.EnableAutoAI(useAuto);
                actor.SetPVPMobaHostAI(useAuto);
            }
        }

        private static void MeasureTeamSettlementMetrics(
            BattleTeam team,
            out bool hasAliveBase,
            out long aliveBaseHp,
            out int aliveTowers,
            out int heroKills)
        {
            hasAliveBase = false;
            aliveBaseHp = 0L;
            aliveTowers = 0;
            heroKills = 0;
            if (team == null || team.Members == null)
            {
                return;
            }
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null) continue;
                int at = a.ActorType;
                ActorInfo ai = a.actorInfo;
                if (at == 0)
                {
                    if (ai != null && ai.RoleData != null && ai.RoleData.KillHeroNum > 0u)
                    {
                        heroKills += (int)ai.RoleData.KillHeroNum;
                    }
                    continue;
                }
                if (a.IsInvalid || ai == null || ai.IsDead())
                {
                    continue;
                }
                if (ai.attrib != null && ai.attrib.bIsDead)
                {
                    continue;
                }
                int hp = (ai.attrib != null) ? ai.attrib.GetAttrValue((AttrType)1) : 1;
                if (hp <= 0)
                {
                    continue;
                }
                if (at == 6 || at == 4)
                {
                    hasAliveBase = true;
                    aliveBaseHp += (long)hp;
                }
                else if (at == 5)
                {
                    aliveTowers++;
                }
            }
        }

        private static int ResolveObjectiveWinningTeamFallback(Battle battle)
        {
            if (battle != null)
            {
                bool blueBaseAlive;
                long blueBaseHp;
                int blueTowers;
                int blueKills;
                MeasureTeamSettlementMetrics(
                    battle.BlueTeam,
                    out blueBaseAlive,
                    out blueBaseHp,
                    out blueTowers,
                    out blueKills);

                bool redBaseAlive;
                long redBaseHp;
                int redTowers;
                int redKills;
                MeasureTeamSettlementMetrics(
                    battle.RedTeam,
                    out redBaseAlive,
                    out redBaseHp,
                    out redTowers,
                    out redKills);

                if (blueBaseAlive != redBaseAlive)
                {
                    return blueBaseAlive ? 1 : 2;
                }
                if (blueBaseHp != redBaseHp)
                {
                    return (blueBaseHp > redBaseHp) ? 1 : 2;
                }
                if (blueTowers != redTowers)
                {
                    return (blueTowers > redTowers) ? 1 : 2;
                }
                if (blueKills != redKills)
                {
                    return (blueKills > redKills) ? 1 : 2;
                }
            }
            return 1;
        }

        public static void OnBattleComplete(Battle battle)
        {
            WemobaShopAndGems.ResetInBattlePreOrder();
            ClearHoldNormalAttackState();
            ClearOnlineLocalTargetSwitchCaches(true);
            _isHoldingAllyAvatar = false;
            _holdingAllyInfo = null;
            _hasSavedCameraMoveMode = false;
            _savedCameraMoveMode = BattleCamera.eCameraMoveMode.StapMoveMode;
            _origUiLocalPositions.Clear();
            _origUiStretchRelSizes.Clear();
            WemobaTargetRingOverlay.Reset();
            WemobaSkillCancelFix.ResetMatchState();
            try
            {
                if (UIManager.Instance != null)
                {
                    UIManager.Instance.DisableInterface("Surrender", null, false);
                    UIManager.Instance.DisableInterface("pvpSetUp", null, false);
                }
                PVCMobaBattle pvcB = battle as PVCMobaBattle;
                if (pvcB != null && pvcB.actorSummonerSkills != null)
                {
                    pvcB.actorSummonerSkills.Clear();
                }
            }
            catch
            {
            }
            if (!WemobaLanSession.IsOnlineGame)
            {
                return;
            }
            int winTeam = 0;
            bool isSurrEnd = false;
            try
            {
                if (battle != null)
                {
                    BattleResult res = battle.GetBattleResult();
                    if (res != null)
                    {
                        // ROOT-4 fix: BattleResultType is absolute (1 = RedWin -> team 2, 2 = BlueWin -> team 1),
                        // NEVER relative to local WemobaLanSession.MyTeam!
                        int rt = (int)res.ResultType;
                        if (rt == 1)
                        {
                            winTeam = 2;
                        }
                        else if (rt == 2)
                        {
                            winTeam = 1;
                        }
                        isSurrEnd = (res.BattleWinType == BattleWinType.SURRENDER);
                    }
                }
            }
            catch
            {
            }

            WemobaLanSession.ReportEndMatch(winTeam, isSurrEnd ? "SURRENDER" : "BASE_DESTROYED");
            if (WemobaLanSession.IsOnlineGame && !WemobaLanSession.IsReplayMode)
            {
                RecordCompletedOnlineMatchToCareer(winTeam);
            }
        }

        public static bool IsResultFrameOpenOrLoading()
        {
            try
            {
                if (UIManager.Instance != null && UIManager.Instance._interface != null)
                {
                    UIInterface rf;
                    if (UIManager.Instance._interface.TryGetValue("ResultFrame", out rf) && rf != null && !rf.Destroyed)
                    {
                        if (rf.bIsLoadWaiting || (rf.go != null && rf.go.activeInHierarchy))
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        public static BattleResult PrepareAuthoritativeBattleResultAndStats(Battle battle, int winningTeam, bool isSurrender)
        {
            BattleResult res = null;
            try
            {
                if (battle != null)
                {
                    res = battle.GetBattleResult();
                }
                if (res == null && CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
                {
                    res = CoreEntry.gameContext.battleInfo.battleResult;
                }
                if (res == null && BattleServerLogicCtrl.PVPResult != null)
                {
                    res = BattleServerLogicCtrl.PVPResult;
                }
            }
            catch
            {
            }
            if (res == null)
            {
                res = new BattleResult();
            }

            int effectiveWinTeam = winningTeam;
            if (effectiveWinTeam != 1 && effectiveWinTeam != 2)
            {
                int existingRt = (int)res.ResultType;
                if (existingRt == 2) effectiveWinTeam = 1;
                else if (existingRt == 1) effectiveWinTeam = 2;
                else effectiveWinTeam = ResolveObjectiveWinningTeamFallback(battle);
            }

            // BattleResultType: 2 = BlueWin (winningTeam == 1), 1 = RedWin (winningTeam == 2)
            res.ResultType = (effectiveWinTeam == 1) ? (BattleResultType)2 : (BattleResultType)1;
            if (WemobaLanSession.IsOnlineGame || WemobaLanSession.MatchEndReported || (int)res.BattleWinType == 0)
            {
                res.BattleWinType = isSurrender ? (BattleWinType)10 : (BattleWinType)3;
            }

            try
            {
                if (battle != null && battle.mResultEvaluator != null)
                {
                    battle.mResultEvaluator.m_result = res;
                }
                if (CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
                {
                    CoreEntry.gameContext.battleInfo.battleResult = res;
                }
                BattleServerLogicCtrl.PVPResult = res;
            }
            catch
            {
            }

            // Ensure full 10-player PVC statistics (KDA, MVP, equipment, gold) are populated BEFORE ResultFrame opens!
            try
            {
                BattleInfo bInfo = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
                if (battle != null && bInfo != null && bInfo.GetPVCBattleStatistic() == null)
                {
                    PVCMobaBattle pvcBattle = battle as PVCMobaBattle;
                    if (pvcBattle != null)
                    {
                        if (pvcBattle.mBlueTeamHeros != null && pvcBattle.mBlueTeamHeros.Count == 0 &&
                            battle.BlueTeam != null && battle.BlueTeam.Members != null)
                        {
                            for (int i = 0; i < battle.BlueTeam.Members.Count; i++)
                            {
                                BattleActor ba = battle.BlueTeam.Members[i];
                                if (ba != null && ba.ActorType == 0) pvcBattle.mBlueTeamHeros.Add(ba);
                            }
                        }
                        if (pvcBattle.mRedTeamHeros != null && pvcBattle.mRedTeamHeros.Count == 0 &&
                            battle.RedTeam != null && battle.RedTeam.Members != null)
                        {
                            for (int i = 0; i < battle.RedTeam.Members.Count; i++)
                            {
                                BattleActor ra = battle.RedTeam.Members[i];
                                if (ra != null && ra.ActorType == 0) pvcBattle.mRedTeamHeros.Add(ra);
                            }
                        }
                    }

                    // Ensure online slot RoleIDs and names are aligned before stats generation
                    if (WemobaLanSession.IsOnlineGame && BattleServerLogicCtrl.matchNameDict != null)
                    {
                        string[] names = WemobaLanSession.OnlineSlotNames;
                        int maxNameSlots = (names != null && names.Length > 10) ? names.Length : 10;
                        for (int s = 0; s < maxNameSlots; s++)
                        {
                            ulong rid = WemobaLanSession.GetOnlineSlotRoleId(s);
                            if (rid != 0UL && names != null && s < names.Length && !string.IsNullOrEmpty(names[s]))
                            {
                                BattleServerLogicCtrl.matchNameDict[rid] = names[s];
                            }
                        }
                    }

                    BattlePvcMobaResultEvaluator pvcEval = battle.mResultEvaluator as BattlePvcMobaResultEvaluator;
                    if (pvcEval != null)
                    {
                        pvcEval.m_result = res;
                        BattleActor heroSoul = null;
                        pvcEval.CalcKDA();
                        pvcEval.SetMVP(ref heroSoul);
                        pvcEval.SetPVCBattleStatistic(heroSoul);
                    }

                    MOBAProtocol.PvpBattleStatistic stat = bInfo.GetPVCBattleStatistic();
                    if (stat != null && stat.astCampStatistic != null)
                    {
                        int teamSize = (WemobaLanSession.OnlineTeamSize > 0) ? WemobaLanSession.OnlineTeamSize : 5;
                        if (WemobaLanSession.CurrentMatchInit != null)
                        {
                            string mode = WemobaLanSession.CurrentMatchInit.Mode;
                            if (mode == "1v1") teamSize = 1;
                            else if (mode == "3v3") teamSize = 3;
                            else if (mode == "5v5") teamSize = 5;
                        }
                        ulong localRid = WemobaLanNativeRoomUI.GetLocalRoleId();
                        ulong myRoleId = (localRid != 0UL)
                            ? localRid
                            : WemobaLanSession.GetOnlineSlotRoleId(WemobaLanSession.MySlot);

                        for (int c = 0; c < stat.astCampStatistic.Length; c++)
                        {
                            MOBAProtocol.PvpCampStatistic camp = stat.astCampStatistic[c];
                            if (camp == null || camp.astPlayerStatistic == null) continue;
                            if (camp.iCampID != 1 && camp.iCampID != 2) continue;
                            int teamBase = (camp.iCampID == 1) ? 0 : teamSize;
                            int[] sideSlots = (camp.iCampID == 1)
                                ? WemobaLanSession.OnlineBlueSlots
                                : WemobaLanSession.OnlineRedSlots;
                            List<BattleActor> campHeroes = null;
                            if (pvcBattle != null)
                            {
                                campHeroes = (camp.iCampID == 1) ? pvcBattle.mBlueTeamHeros : pvcBattle.mRedTeamHeros;
                            }

                            for (int p = 0; p < camp.astPlayerStatistic.Length; p++)
                            {
                                MOBAProtocol.PvpPlayerStatistic ps = camp.astPlayerStatistic[p];
                                if (ps == null) continue;
                                if (WemobaLanSession.IsOnlineGame)
                                {
                                    int slotIdx = (sideSlots != null && p < sideSlots.Length)
                                        ? sideSlots[p]
                                        : (teamBase + p);
                                    if (slotIdx == WemobaLanSession.MySlot && myRoleId != 0UL)
                                    {
                                        ps.ullRoleID = myRoleId;
                                    }
                                    else
                                    {
                                        ulong slotRid = WemobaLanSession.GetOnlineSlotRoleId(slotIdx);
                                        if (slotRid == myRoleId) slotRid = 910000UL + (ulong)(slotIdx + 100);
                                        ps.ullRoleID = (slotRid != 0UL) ? slotRid : (910000UL + (ulong)(slotIdx + 1));
                                    }
                                }

                                // P2-SETTLE-2: Overwrite 32-bit damage stats in StatisticData2 to fix ushort 65535 truncation
                                BattleActor heroActor = (campHeroes != null && p < campHeroes.Count) ? campHeroes[p] : null;
                                if (heroActor != null && heroActor.actorInfo != null &&
                                    ps.StatisticData2 != null && ps.StatisticData2.Length > 22)
                                {
                                    ps.StatisticData2[11] = (int)heroActor.actorInfo.Damage;
                                    ps.StatisticData2[12] = (int)heroActor.actorInfo.BeDamaged;
                                    ps.StatisticData2[21] = (int)heroActor.actorInfo.DamageToHero;
                                    ps.StatisticData2[22] = (int)heroActor.actorInfo.BeDamagedToHero;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] PrepareAuthoritativeBattleResultAndStats stats warning: " + ex.Message);
            }

            return res;
        }

        public static BattleResult EnsureValidBattleResult(BattleResult battleResult)
        {
            if (!WemobaLanSession.IsOnlineGame && !WemobaLanSession.MatchEndReported)
            {
                if (battleResult != null)
                {
                    return battleResult;
                }
            }
            if ((WemobaLanSession.IsOnlineGame || WemobaLanSession.MatchEndReported) &&
                (WemobaLanSession.LastMatchWinningTeam == 1 || WemobaLanSession.LastMatchWinningTeam == 2))
            {
                return PrepareAuthoritativeBattleResultAndStats(
                    BattleUitls.CurrentBattle,
                    WemobaLanSession.LastMatchWinningTeam,
                    WemobaLanSession.LastMatchEndReason == "SURRENDER");
            }
            if (battleResult != null && (int)battleResult.ResultType != 0)
            {
                return battleResult;
            }
            try
            {
                if (CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null &&
                    CoreEntry.gameContext.battleInfo.battleResult != null &&
                    (int)CoreEntry.gameContext.battleInfo.battleResult.ResultType != 0)
                {
                    return CoreEntry.gameContext.battleInfo.battleResult;
                }
                if ((WemobaLanSession.IsOnlineGame || WemobaLanSession.MatchEndReported) &&
                    BattleServerLogicCtrl.PVPResult != null &&
                    (int)BattleServerLogicCtrl.PVPResult.ResultType != 0)
                {
                    return BattleServerLogicCtrl.PVPResult;
                }
                Battle curBattle = BattleUitls.CurrentBattle;
                if (curBattle != null)
                {
                    BattleResult curRes = curBattle.GetBattleResult();
                    if (curRes != null && (int)curRes.ResultType != 0)
                    {
                        return curRes;
                    }
                }
            }
            catch
            {
            }
            int wt = WemobaLanSession.LastMatchWinningTeam;
            bool isSurr = (WemobaLanSession.LastMatchEndReason == "SURRENDER");
            return PrepareAuthoritativeBattleResultAndStats(BattleUitls.CurrentBattle, wt, isSurr);
        }

        public static object EnsureValidResultFrameParam(object param)
        {
            try
            {
                if (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null && CoreEntry.uiMgr.DataRoot.ResultData != null)
                {
                    ResultData rd = CoreEntry.uiMgr.DataRoot.ResultData;
                    if (rd.RedTeamStatisticSortedList != null) rd.RedTeamStatisticSortedList.Clear();
                    if (rd.BlueTeamStatisticSortedList != null) rd.BlueTeamStatisticSortedList.Clear();
                    if (rd.teamLineIndices != null) rd.teamLineIndices.Clear();
                }
                BattleInfo bi = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
                if (!WemobaLanSession.IsOnlineGame && bi != null && bi.GetPVCBattleStatistic() == null && BattleUitls.CurrentBattle != null)
                {
                    BattleResult curBr = (param as BattleResult) ?? BattleUitls.CurrentBattle.GetBattleResult();
                    int wtLocal = (curBr != null && curBr.ResultType == BattleResultType.RedWin) ? 2 : 1;
                    bool surrLocal = (curBr != null && curBr.BattleWinType == BattleWinType.SURRENDER);
                    PrepareAuthoritativeBattleResultAndStats(BattleUitls.CurrentBattle, wtLocal, surrLocal);
                }
            }
            catch
            {
            }
            if ((WemobaLanSession.IsOnlineGame || WemobaLanSession.MatchEndReported) &&
                (WemobaLanSession.LastMatchWinningTeam == 1 || WemobaLanSession.LastMatchWinningTeam == 2))
            {
                return PrepareAuthoritativeBattleResultAndStats(
                    BattleUitls.CurrentBattle,
                    WemobaLanSession.LastMatchWinningTeam,
                    WemobaLanSession.LastMatchEndReason == "SURRENDER");
            }
            BattleResult br = param as BattleResult;
            if (br != null && (int)br.ResultType != 0)
            {
                return br;
            }
            if (!WemobaLanSession.IsOnlineGame && !WemobaLanSession.MatchEndReported && param != null)
            {
                return param;
            }
            return EnsureValidBattleResult(br);
        }

        public static bool GuardShowBattleResultFrame(BattleResultEfx efx)
        {
            if (efx == null) return false;
            if (efx.m_bResultFrameShow) return true;
            efx.m_bResultFrameShow = true;
            try
            {
                if (WemobaLanSession.IsOnlineGame || WemobaLanSession.MatchEndReported)
                {
                    PrepareAuthoritativeBattleResultAndStats(
                        BattleUitls.CurrentBattle,
                        WemobaLanSession.LastMatchWinningTeam,
                        WemobaLanSession.LastMatchEndReason == "SURRENDER");
                }
                if (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null && CoreEntry.uiMgr.DataRoot.ResultData != null)
                {
                    ResultData rd = CoreEntry.uiMgr.DataRoot.ResultData;
                    if (rd.RedTeamStatisticSortedList != null) rd.RedTeamStatisticSortedList.Clear();
                    if (rd.BlueTeamStatisticSortedList != null) rd.BlueTeamStatisticSortedList.Clear();
                    if (rd.teamLineIndices != null) rd.teamLineIndices.Clear();
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool _offlineSurrender;
        private static bool _menuLoadRecoverySent;
        private static bool _menuFinishRecoverySent;
        private static bool _postBattleExitArmed = false;
        private static float _postBattleExitArmedAt = -100f;
        private static bool _postBattleChangeSceneFallbackSent = false;
        private static float _mainmenuLoadingStuckSince = -1f;

        public static bool IsPostBattleExitArmed()
        {
            return _postBattleExitArmed;
        }

        public static void ArmPostBattleExitWatchdog(bool changeSceneAlreadyTriggered)
        {
            WemobaLanRoomOverlay.EnsureCreated();
            _postBattleExitArmed = true;
            _menuLoadRecoverySent = false;
            _menuFinishRecoverySent = false;
            _postBattleExitArmedAt = Time.realtimeSinceStartup;
            _postBattleChangeSceneFallbackSent = changeSceneAlreadyTriggered;
            _mainmenuLoadingStuckSince = -1f;
        }

        public static void DisarmPostBattleExitWatchdog()
        {
            _offlineSurrender = false;
            _postBattleExitArmed = false;
            _postBattleChangeSceneFallbackSent = false;
            _mainmenuLoadingStuckSince = -1f;
        }

        public static bool GuardResultClickContinue(ResultFrameCtrl ctrl)
        {
            if (ctrl == null) return false;
            if (ctrl.m_bReadyExit) return true;
            if (!WemobaLanSession.IsOnlineGame)
            {
                BattleServerLogicCtrl.finishPvpBattleRes = null;
                if (MobaGameType.gameType != GameType.SINGLE)
                {
                    MobaGameType.gameType = GameType.SINGLE;
                }
            }
            if (_offlineSurrender && !WemobaLanSession.IsOnlineGame)
            {
                // Do not put up a persistent poster and then depend on ResultFrame.Update
                // surviving UI teardown. BeginLoadScene owns the one return poster.
                if (!_postBattleExitArmed)
                {
                    ArmPostBattleExitWatchdog(false);
                    WemobaPracticeSandbox.OnSurrenderOrMatchEnding();
                    HudInput.EnableGestureHandleUI(GestureHandle.GestureHandleType.GestureHandle_UpDownLock);
                    HudInput.EnableAllGestureHandle();
                }
                return true;
            }
            // Fast-track legacy 90-frame GameType.SINGLE wait (6..15s frozen Loading screen on low-FPS 5v5)
            // down to 2 render frames so "Loading" paints cleanly and immediately starts ChangeScene("mainmenu").
            if (MobaGameType.gameType == GameType.SINGLE)
            {
                if (ctrl.m_FrameIndex < 88)
                {
                    ctrl.m_FrameIndex = 88;
                }
                ArmPostBattleExitWatchdog(false);
            }
            return false;
        }

        private static void TickOfflineSurrenderExit(string sceneName, float now)
        {
            TransAction ta = CoreEntry.transActionMgr;
            if (ta == null) return;
            if (Application.isLoadingLevel)
            {
                _postBattleChangeSceneFallbackSent = true;
                return;
            }
            if (sceneName != "mainmenu")
            {
                if (now < _postBattleExitArmedAt) return;
                if (!_postBattleChangeSceneFallbackSent)
                {
                    _postBattleChangeSceneFallbackSent = true;
                    _postBattleExitArmedAt = now;
                    Time.timeScale = 1f;
                    WemobaGraphicsQuality.SetLocalDriverPending(false);
                    if (CoreEntry.gameContext != null && CoreEntry.gameContext.pvpLoginLogic != null)
                        CoreEntry.gameContext.pvpLoginLogic.RoomStep = RoomStepType.ROOM_STEP_MATCHEND;
                    ta.ChangeScene(SceneType.Mainmenu, "mainmenu", false, true,
                        SceneUtilsType.MenuGotoPVP, null, (int)BattleServerLogicCtrl.pvpModeTypeForJumpEntry);
                }
                else if (!_menuLoadRecoverySent && now - _postBattleExitArmedAt >= 5f)
                {
                    // ChangeScene can throw during cleanup, before starting its coroutine.
                    // Never run cleanup twice or race an outstanding async operation.
                    _menuLoadRecoverySent = true;
                    Debug.LogWarning("[WemobaLan] Offline surrender: resuming interrupted menu load");
                    if (BattleDriver.Instance != null && BattleDriver.Instance.CurrentBattle != null)
                    {
                        try { BattleDriver.Instance.TerminateBattle(); }
                        catch (Exception ex) { Debug.LogWarning(ex.ToString()); }
                    }
                    try { UIEntryMgr.Instance.ExitAll(); }
                    catch (Exception ex) { Debug.LogWarning(ex.ToString()); }
                    Application.LoadLevelAsync("mainmenu");
                }
                return;
            }

            UIManager ui = UIManager.Instance;
            if (ui == null || ui._interface == null || UIEntryMgr.Instance == null) return;
            UIInterface poster;
            bool visible = ui._interface.TryGetValue("Loading", out poster) && poster != null &&
                !poster.Destroyed && poster.go != null && poster.go.activeInHierarchy;
            if (ta.currentSceneType == SceneType.Mainmenu && !visible &&
                UIEntryMgr.Instance.CurrentEntryLogic != null && !UICamera.ProhibitUI)
            {
                DisarmPostBattleExitWatchdog();
                return;
            }
            if (_mainmenuLoadingStuckSince < 0f) _mainmenuLoadingStuckSince = now;
            if (now - _mainmenuLoadingStuckSince < 5f) return;
            // PreLoadRes advances only on OnHide. Resume the original menu entry
            // once if that callback was lost after the physical level loaded.
            if (ta.currentSceneType != SceneType.Mainmenu && !_menuFinishRecoverySent)
            {
                _menuFinishRecoverySent = true;
                _mainmenuLoadingStuckSince = now - 4f;
                MethodInfo finish = typeof(TransAction).GetMethod("EndLoadMenuScene",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (finish != null)
                {
                    finish.Invoke(ta, new object[] { SceneType.Mainmenu, "mainmenu" });
                    return;
                }
            }
            if (UICamera.ProhibitUI) UIShowMgr.Instance.Clear();
            ui.EnableInterface("UIBG", null, null, false);
            if (ta.currentSceneType != SceneType.Mainmenu || UIEntryMgr.Instance.CurrentEntryLogic == null)
                UIEntryMgr.Instance.Entry(UIEntryFun.START_ENTRY, null);
            ta.currentSceneType = SceneType.Mainmenu;
            ta.currentSceneName = "mainmenu";
            ui.DisableInterface("Loading", null, false);
            if (visible && poster.go != null && poster.go.activeInHierarchy) ui.DestroyInterface("Loading");
            UICamera.ProhibitUI = false;
            DisarmPostBattleExitWatchdog();
        }

        public static void TickPostBattleExitWatchdog()
        {
            if (!_postBattleExitArmed) return;
            try
            {
                string sceneName = Application.loadedLevelName ?? string.Empty;
                if (sceneName == "MobaEntry" || sceneName == "Login")
                {
                    DisarmPostBattleExitWatchdog();
                    return;
                }

                float now = Time.realtimeSinceStartup;

                if (_offlineSurrender && !WemobaLanSession.IsOnlineGame)
                {
                    TickOfflineSurrenderExit(sceneName, now);
                    return;
                }
                // Stage 1: If ResultFrameCtrl::Update() failed to start ChangeScene("mainmenu") within 2.0s wall-clock
                // after ClickContinue (e.g., ResultFrame disabled/destroyed or low-FPS stall), trigger it directly.
                if (_postBattleExitArmed && sceneName != "mainmenu")
                {
                    float elapsed = now - _postBattleExitArmedAt;
                    if (!_postBattleChangeSceneFallbackSent && elapsed >= 2.0f && !Application.isLoadingLevel)
                    {
                        _postBattleChangeSceneFallbackSent = true;
                        Debug.LogWarning("[WemobaLan] ResultFrame exit watchdog triggered ChangeScene(mainmenu) fallback after " + elapsed.ToString("F1") + "s");
                        if (CoreEntry.transActionMgr != null)
                        {
                            CoreEntry.transActionMgr.ChangeScene(
                                SceneType.Mainmenu,
                                "mainmenu",
                                false,
                                true,
                                SceneUtilsType.MenuGotoPVP,
                                null,
                                (int)BattleServerLogicCtrl.pvpModeTypeForJumpEntry);
                        }
                    }
                    else if (elapsed >= 25.0f)
                    {
                        DisarmPostBattleExitWatchdog();
                    }
                    return;
                }

                // Stage 2: Once mainmenu scene is loaded, ensure progress-bar-less "Loading" panel never hangs forever.
                if (sceneName == "mainmenu")
                {
                    UIManager uiMgr = UIManager.Instance;
                    UIInterface loadingUi = null;
                    bool loadingActive = false;
                    if (uiMgr != null && uiMgr._interface != null &&
                        uiMgr._interface.TryGetValue("Loading", out loadingUi) &&
                        loadingUi != null && !loadingUi.Destroyed &&
                        loadingUi.go != null && loadingUi.go.activeInHierarchy)
                    {
                        loadingActive = true;
                    }

                    if (!loadingActive)
                    {
                        if (_postBattleExitArmed || _mainmenuLoadingStuckSince >= 0f)
                        {
                            DisarmPostBattleExitWatchdog();
                        }
                        return;
                    }

                    // Do not interfere if a battle load is actively starting.
                    if (TransAction.IsLoading)
                    {
                        _mainmenuLoadingStuckSince = -1f;
                        return;
                    }

                    if (_mainmenuLoadingStuckSince < 0f)
                    {
                        _mainmenuLoadingStuckSince = now;
                        return;
                    }

                    if (now - _mainmenuLoadingStuckSince >= 4.5f)
                    {
                        Debug.LogWarning("[WemobaLan] Stuck Loading panel in mainmenu recovered by watchdog.");
                        DisarmPostBattleExitWatchdog();
                        try
                        {
                            uiMgr.EnableInterface("UIBG", null, null, false);
                        }
                        catch
                        {
                        }
                        try
                        {
                            uiMgr.DisableInterface("Loading", null, false);
                        }
                        catch
                        {
                        }
                        try
                        {
                            if (loadingUi != null && loadingUi.go != null)
                            {
                                UnityEngine.Object.DestroyImmediate(loadingUi.go);
                                loadingUi.go = null;
                                loadingUi.bIsLoadWaiting = false;
                            }
                        }
                        catch
                        {
                        }
                        UICamera.ProhibitUI = false;
                        if (CoreEntry.transActionMgr != null)
                        {
                            CoreEntry.transActionMgr.currentSceneType = SceneType.Mainmenu;
                            CoreEntry.transActionMgr.currentSceneName = "mainmenu";
                        }
                        if (UIEntryMgr.Instance != null && UIEntryMgr.Instance.CurrentEntryLogic == null)
                        {
                            UIEntryMgr.Instance.Entry(UIEntryFun.START_ENTRY, null);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] Post-battle exit: " + ex);
            }
        }

        // ---------------- Auto-Buy & Auto-Skill-Point Filtering ----------------

        public static bool InterceptOnlineEquipSystemRun(BattleEquipSystem equipSys)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (equipSys == null)
            {
                return true;
            }
            // Match BattleEquipSystem::Run() without calling EnableAllActorArmAI(true, 0u) on human heroes,
            // preventing the instant 165-gold auto-buy-boots bug on slots 1..9!
            equipSys.m_bRunning = true;
            Battle battle = BattleUitls.CurrentBattle;
            if (battle != null && equipSys.aiArmShopServerDict != null)
            {
                EnableOnlyAiArmAIOnTeam(equipSys, battle.BlueTeam);
                EnableOnlyAiArmAIOnTeam(equipSys, battle.RedTeam);
            }
            return true;
        }

        private static void EnableOnlyAiArmAIOnTeam(BattleEquipSystem equipSys, BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; i++)
            {
                BattleActor actor = team.Members[i];
                if (actor == null) continue;
                AIPVPArm armAi;
                if (equipSys.aiArmShopServerDict.TryGetValue(actor.ActorId, out armAi) && armAi != null)
                {
                    if (WemobaLanSession.ShouldActorUseAutoAI(actor))
                    {
                        armAi.Enable(0u);
                    }
                    else
                    {
                        armAi.Disable();
                    }
                }
            }
        }

        public static void FilterEquipArmAI(BattleEquipSystem equipSys)
        {
            if (equipSys == null || equipSys.aiArmShopServerDict == null)
            {
                return;
            }
            if (WemobaOfflineCustomRoom.IsInBattle && !WemobaLanSession.IsOnlineGame)
            {
                Battle bOff = BattleUitls.CurrentBattle;
                if (bOff != null)
                {
                    bool isRedHuman = (WemobaOfflineCustomRoom.PlayerTeam == 2);
                    if (bOff.BlueTeam != null && bOff.BlueTeam.Members != null && bOff.BlueTeam.Members.Count > 0)
                    {
                        BattleActor blue0 = bOff.BlueTeam.Members[0];
                        if (blue0 != null)
                        {
                            SyncSingleActorArmAI(equipSys, blue0.ActorId, isRedHuman);
                        }
                    }
                    if (bOff.RedTeam != null && bOff.RedTeam.Members != null && bOff.RedTeam.Members.Count > 0)
                    {
                        BattleActor red0 = bOff.RedTeam.Members[0];
                        if (red0 != null)
                        {
                            SyncSingleActorArmAI(equipSys, red0.ActorId, !isRedHuman);
                        }
                    }
                }
                return;
            }
            if (!WemobaLanSession.IsOnlineGame)
            {
                BattleActor localOwner = BattleUitls.GetOwnerControlledActor();
                if (localOwner != null)
                {
                    SyncSingleActorArmAI(equipSys, localOwner.ActorId, false);
                }
                return;
            }
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null) return;

            DisableHumanArmAIOnTeam(equipSys, battle.BlueTeam);
            DisableHumanArmAIOnTeam(equipSys, battle.RedTeam);
        }

        private static void DisableHumanArmAIOnTeam(BattleEquipSystem equipSys, BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; i++)
            {
                BattleActor actor = team.Members[i];
                if (actor != null && !WemobaLanSession.ShouldActorUseAutoAI(actor))
                {
                    AIPVPArm armAi;
                    if (equipSys.aiArmShopServerDict.TryGetValue(actor.ActorId, out armAi) && armAi != null)
                    {
                        armAi.Disable();
                    }
                }
            }
        }

        public static void SyncSingleActorArmAI(BattleEquipSystem equipSys, int actorId, bool enable)
        {
            if (equipSys == null || equipSys.aiArmShopServerDict == null) return;
            AIPVPArm armAi;
            if (equipSys.aiArmShopServerDict.TryGetValue(actorId, out armAi) && armAi != null)
            {
                if (enable) armAi.Enable(0u);
                else armAi.Disable();
            }
        }

        public static bool ShouldBlockAISkillPoint(ActorInfo actorInfo)
        {
            if (!WemobaLanSession.IsOnlineGame || actorInfo == null || actorInfo.battleActor == null)
            {
                return false;
            }
            return !WemobaLanSession.ShouldActorUseAutoAI(actorInfo.battleActor);
        }

                // ---------------- Side-Channel Lockstep Interceptors (16..21) ----------------

                private static void ShowShopSysTipByKey(string key, string fallbackText)
                {
                    try
                    {
                        string msg = (CoreEntry.dataMgr != null) ? CoreEntry.dataMgr.GetString(key) : null;
                        if (string.IsNullOrEmpty(msg))
                        {
                            msg = fallbackText;
                        }
                        if (!string.IsNullOrEmpty(msg))
                        {
                            TipsMgr.ShowSysTips(msg, null, string.Empty, 1.5f);
                        }
                    }
                    catch
                    {
                    }
                }

                private static void ShowShopCenterBlockedTip(string key, string fallbackText)
                {
                    try
                    {
                        string msg = (CoreEntry.dataMgr != null) ? CoreEntry.dataMgr.GetString(key) : null;
                        if (string.IsNullOrEmpty(msg))
                        {
                            msg = fallbackText;
                        }
                        if (!string.IsNullOrEmpty(msg))
                        {
                            TipsMgr.ShowTransParentTips(
                                msg,
                                new Color(0.99607843f, 0.99607843f, 0.99607843f),
                                new Vector3(0f, -180f, 0f),
                                1.0f,
                                string.Empty
                            );
                        }
                    }
                    catch
                    {
                    }
                }

                private static bool CanTradeInCurrentOnlineBattle()
                {
                    if (BattleUitls.IsRANDOMPVP())
                    {
                        bool canTrade = WemobaSurrenderAndModeRules.CanHeroTradeInAram(BattleUitls.GetOwnerControlledActor());
                        if (!canTrade)
                        {
                            BattleTips.bubbleColorText("大乱斗离开基地后需阵亡才可购买装备", BattleTips.ColorTextBG.Blue);
                        }
                        return canTrade;
                    }
                    return true;
                }

                public static bool InterceptClearSelArmItem(GameShopingPanelCtrl.ShopingSelectItemHandler handler)
                {
                    if (handler == null)
                    {
                        return true;
                    }
                    try
                    {
                        if (handler.lstSelArmItem != null)
                        {
                            handler.lstSelArmItem.OnDeSel();
                            if (handler.deselArmItemFunc != null)
                            {
                                handler.deselArmItemFunc(handler.lstSelArmItem);
                            }
                            handler.lstSelArmItem = null;
                        }
                        handler.selArmItem = null;
                        handler.selectArmItemPos = -1;
                    }
                    catch
                    {
                    }
                    return true;
                }

                public static bool InterceptClearSelShopItem(GameShopingPanelCtrl.ShopingSelectItemHandler handler)
                {
                    if (handler == null)
                    {
                        return true;
                    }
                    try
                    {
                        if (handler.lstSelShopItem != null)
                        {
                            handler.lstSelShopItem.OnDesel();
                            if (handler.deselShopItemFunc != null)
                            {
                                handler.deselShopItemFunc(handler.lstSelShopItem);
                            }
                            handler.lstSelShopItem = null;
                        }
                        handler.selShopItem = null;
                        handler.selectShopingItemPos = -1;
                    }
                    catch
                    {
                    }
                    return true;
                }

                public static int OverrideArmQuality(int origQuality, uint armId)
                {
                    // Bugfix #3B: Boots 1411 / 5411 / 6411 (重甲战靴-统帅) misconfigured as quality 2 instead of 3
                    if (armId == 1411u || armId == 5411u || armId == 6411u)
                    {
                        return 3;
                    }
                    return origQuality;
                }

                public static void ClearShopSelectionAndDetail(GameShopingPanelCtrl shop)
                {
                    if (shop == null)
                    {
                        return;
                    }
                    try
                    {
                        if (shop.selHandler != null)
                        {
                            shop.selHandler.ClearAllSelItem();
                            shop.selHandler.lstSelShopItem = null;
                            shop.selHandler.selShopItem = null;
                            shop.selHandler.selectShopingItemPos = -1;
                        }
                        shop.opType = (GameShopingPanelCtrl.OpType)0;
                        shop.ClearArmDetail();
                        shop.DisableLines();
                    }
                    catch
                    {
                    }
                }

                public static void OnPreDoubleClickShopItem(GameShopingPanelCtrl shop, ShopingItem item)
                {
                    if (shop == null || shop.selHandler == null || item == null)
                    {
                        return;
                    }
                    try
                    {
                        if (shop.selHandler.selShopItem == null || shop.selHandler.selShopItem != item)
                        {
                            shop.selHandler.lstSelShopItem = null;
                        }
                        shop.selHandler.SelectShopingPos(item.Pos, item);
                    }
                    catch
                    {
                    }
                }

                private static bool IsOnlineShopBuyDebounced(uint itemId)
                {
                    float now = Time.realtimeSinceStartup;
                    float dt = now - _lastShopBuyTime;
                    // P1-4: 250ms same-item debounce + 120ms rapid-tap guard under network latency
                    if (dt >= 0f && ((itemId == _lastShopBuyArmId && dt < 0.25f) || dt < 0.12f))
                    {
                        return true;
                    }
                    _lastShopBuyArmId = itemId;
                    _lastShopBuyTime = now;
                    return false;
                }

                public static bool InterceptQuickBuyArm(uint armId)
                {
                    if (!WemobaLanSession.IsOnlineGame)
                    {
                        if (WemobaSurrenderAndModeRules.IsAramMode() &&
                            !WemobaSurrenderAndModeRules.CanHeroTradeInAram(BattleUitls.GetOwnerControlledActor()))
                        {
                            ShowShopCenterBlockedTip("1612", "离开泉水后阵亡才可购买装备");
                            return true;
                        }
                        return false;
                    }
                    if (WemobaLanSession.IsExecutingFrameCmd)
                    {
                        return false;
                    }
                    if (armId == 0u) return true;
                    if (!CanTradeInCurrentOnlineBattle())
                    {
                        ShowShopCenterBlockedTip("1612", "当前状态无法购买装备");
                        return true;
                    }
                    BattleActor owner = BattleUitls.GetOwnerControlledActor();
                    BattleInfo bInfo = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
                    if (owner == null || owner.actorInfo == null || bInfo == null)
                    {
                        return true;
                    }
                    int objId = (owner.actorInfo.behavior != null) ? owner.actorInfo.behavior.objID : owner.ActorId;
                    if (objId == 0) return true;
                    uint money = (uint)Math.Max(0, owner.actorInfo.Money);
                    uint realPrice = bInfo.GetItemRealPrice(objId, armId);
                    if (realPrice > money)
                    {
                        return true;
                    }
                    if (!bInfo.HasAnyMaterial(objId, armId) && bInfo.GetAllArmCount(objId) >= 6)
                    {
                        return true;
                    }
                    if (IsOnlineShopBuyDebounced(armId))
                    {
                        return true;
                    }
                    WemobaLanSession.QueueExtCommand(ExtCmdId.BUY_ARM, (int)armId, 0, 0);
                    return true;
                }

                public static bool InterceptShopBuy(GameShopingPanelCtrl shop)
                {
                    if (!WemobaLanSession.IsOnlineGame)
                    {
                        if (WemobaSurrenderAndModeRules.IsAramMode() &&
                            !WemobaSurrenderAndModeRules.CanHeroTradeInAram(BattleUitls.GetOwnerControlledActor()))
                        {
                            ShowShopCenterBlockedTip("1612", "离开泉水后阵亡才可购买装备");
                            return true;
                        }
                        return false;
                    }
                    if (WemobaLanSession.IsExecutingFrameCmd)
                    {
                        return false;
                    }
                    if (shop == null || shop.selHandler == null) return true;
                    if (!CanTradeInCurrentOnlineBattle())
                    {
                        return true;
                    }
                    if (!shop.CanBuyWare())
                    {
                        ShowShopCenterBlockedTip("1612", "当前状态无法购买装备");
                        return true;
                    }
                    uint armId = shop.selHandler.GetSelShopItemId();
                    if (armId == 0u) return true;

                    int playerObjId = shop.getPlayerObjID();
                    BattleInfo bInfo = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
                    if (playerObjId == 0 || bInfo == null)
                    {
                        return true;
                    }
                    uint realPrice = bInfo.GetItemRealPrice(playerObjId, armId);
                    uint money = shop.getPlayerMoney();
                    if (realPrice > money)
                    {
                        ShowShopSysTipByKey("1091", "金币不足");
                        return true;
                    }
                    if (!bInfo.HasAnyMaterial(playerObjId, armId) && bInfo.GetAllArmCount(playerObjId) >= 6)
                    {
                        TipsMgr.ShowSysTips("装备栏已满", null, string.Empty, 1.5f);
                        return true;
                    }
                    if (IsOnlineShopBuyDebounced(armId))
                    {
                        return true;
                    }
                    WemobaLanSession.QueueExtCommand(ExtCmdId.BUY_ARM, (int)armId, 0, 0);
                    return true;
                }

                public static bool InterceptShopSell(GameShopingPanelCtrl shop)
                {
                    if (!WemobaLanSession.IsOnlineGame)
                    {
                        if (WemobaSurrenderAndModeRules.IsAramMode() &&
                            !WemobaSurrenderAndModeRules.CanHeroTradeInAram(BattleUitls.GetOwnerControlledActor()))
                        {
                            ShowShopCenterBlockedTip("1617", "离开泉水后阵亡才可出售装备");
                            return true;
                        }
                        return false;
                    }
                    if (WemobaLanSession.IsExecutingFrameCmd)
                    {
                        return false;
                    }
                    if (shop == null || shop.selHandler == null) return true;
                    if (!CanTradeInCurrentOnlineBattle())
                    {
                        return true;
                    }
                    if (!shop.CanBuyWare())
                    {
                        ShowShopCenterBlockedTip("1617", "当前状态无法出售装备");
                        return true;
                    }
                    uint armId = shop.selHandler.GetSelArmItemId();
                    if (armId == 0u) return true;
                    float now = Time.realtimeSinceStartup;
                    if (now - _lastShopSellTime >= 0f && now - _lastShopSellTime < 0.18f)
                    {
                        return true;
                    }
                    _lastShopSellTime = now;
                    _lastShopBuyArmId = 0u;
                    _lastShopBuyTime = -10f;
                    WemobaLanSession.QueueExtCommand(ExtCmdId.SELL_ARM, (int)armId, 0, 0);
                    ClearShopSelectionAndDetail(shop);
                    return true;
                }

                public static bool InterceptShopBuyAttr(GameShopingPanelCtrl shop)
                {
                    if (!WemobaLanSession.IsOnlineGame)
                    {
                        if (WemobaSurrenderAndModeRules.IsAramMode() &&
                            !WemobaSurrenderAndModeRules.CanHeroTradeInAram(BattleUitls.GetOwnerControlledActor()))
                        {
                            ShowShopCenterBlockedTip("1612", "离开泉水后阵亡才可购买属性");
                            return true;
                        }
                        return false;
                    }
                    if (WemobaLanSession.IsExecutingFrameCmd)
                    {
                        return false;
                    }
                    if (shop == null || shop.selHandler == null) return true;
                    if (!CanTradeInCurrentOnlineBattle())
                    {
                        return true;
                    }
                    if (!shop.CanBuyWare())
                    {
                        ShowShopCenterBlockedTip("1612", "当前状态无法购买属性");
                        return true;
                    }
                    int pos = shop.selHandler.GetSelectShopingPos();
                    if (shop.attrList == null || pos < 0 || pos >= shop.attrList.Length || shop.attrList[pos] == null)
                    {
                        return true;
                    }
                    int playerObjId = shop.getPlayerObjID();
                    BattleInfo bInfo = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
                    if (playerObjId == 0 || bInfo == null)
                    {
                        return true;
                    }
                    AttrType attrType = shop.attrList[pos].Type;
                    uint nextAttrId = bInfo.GetNextAttrArmID(playerObjId, attrType);
                    if (nextAttrId == 0u)
                    {
                        return true;
                    }
                    uint nextPrice = bInfo.GetNextAttrArmPrice(playerObjId, attrType);
                    if (nextPrice > shop.getPlayerMoney())
                    {
                        ShowShopSysTipByKey("1091", "金币不足");
                        return true;
                    }
                    if (IsOnlineShopBuyDebounced(nextAttrId))
                    {
                        return true;
                    }
                    WemobaLanSession.QueueExtCommand(ExtCmdId.BUY_ATTR_ARM, (int)nextAttrId, 0, 0);
                    return true;
                }

        public static bool InterceptSkillUpgrade(PlaySkill playSkill)
        {
            if (!WemobaLanSession.IsOnlineGame || WemobaLanSession.IsExecutingFrameCmd)
            {
                return false;
            }
            if (WemobaLanSession.MatchEndReported || playSkill == null || playSkill.m_SkillParam == null)
            {
                return true;
            }
            int skillId = playSkill.m_SkillParam.iSkillId;
            if (skillId <= 0 || !playSkill.HasLevelUpPoint())
            {
                return true;
            }
            int availPoints = 0;
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner != null && owner.actorInfo != null && owner.actorInfo.RoleData != null)
            {
                availPoints = (int)owner.actorInfo.RoleData.SpellPoint;
            }
            float now = Time.realtimeSinceStartup;
            bool allowDifferentSkillMultiPoint = (availPoints >= 2 && skillId != _lastSkillUpgradeId);
            if (!allowDifferentSkillMultiPoint && now - _lastSkillUpgradeTime >= 0f && now - _lastSkillUpgradeTime < 0.18f)
            {
                return true;
            }
            _lastSkillUpgradeTime = now;
            _lastSkillUpgradeId = skillId;
            WemobaLanSession.QueueExtCommand(ExtCmdId.UPGRADE_SKILL, skillId, 1, 0);
            return true;
        }

        public static bool InterceptMiniMapSignal(int signalType, int xD4, int zD4)
        {
            if (!WemobaLanSession.IsOnlineGame || WemobaLanSession.IsExecutingFrameCmd)
            {
                return false;
            }
            WemobaLanSession.QueueExtCommand(ExtCmdId.MINIMAP_SIGNAL, signalType, xD4, zD4);
            return true;
        }

        // ---------------- Deterministic Random Trampolines ----------------

        public static System.Random CreateDetRandom()
        {
            return WemobaLanDetRandom.CreateDetRandom();
        }

        public static int DetRangeInt(int min, int max)
        {
            return WemobaLanDetRandom.DetRangeInt(min, max);
        }

        // ---------------- Global Non-Battle 21:9 Widescreen Adaptation + In-Battle 1.8% Right Limit (Red Line Preserved) ----------------

        private static readonly Dictionary<int, Vector3> _origUiLocalPositions = new Dictionary<int, Vector3>();
        private static readonly Dictionary<int, Vector2> _origUiStretchRelSizes = new Dictionary<int, Vector2>();

        public static float OverrideGetSafeInsetRatio()
        {
            int w = Screen.width;
            int h = Screen.height;
            if (h <= 0 || w <= 0)
            {
                return 0f;
            }
            float aspect = (float)w / (float)h;
            if (Moba.BattleUitls.CurrentBattle != null)
            {
                return WemobaSkillMargin.GetBattleLeftInsetRatio(aspect);
            }
            if (aspect <= 1.85f)
            {
                return 0f;
            }
            // Non-battle pages use symmetric 2.4% per-side safe margin for rounded corners / punch-holes
            return 0.024f;
        }

        private static Vector3 GetOrCacheOrigLocalPosition(Transform tr)
        {
            int id = tr.GetInstanceID();
            Vector3 orig;
            if (!_origUiLocalPositions.TryGetValue(id, out orig))
            {
                orig = tr.localPosition;
                _origUiLocalPositions[id] = orig;
            }
            return orig;
        }

        private static void ApplyLocalPositionOffsetX(Transform tr, float deltaX)
        {
            if (tr == null) return;
            Vector3 orig = GetOrCacheOrigLocalPosition(tr);
            Vector3 cur = tr.localPosition;
            float targetX = orig.x + deltaX;
            if (Mathf.Abs(cur.x - targetX) > 0.01f)
            {
                tr.localPosition = new Vector3(targetX, cur.y, orig.z);
            }
        }

        private static float ComputeNonBattleEdgeDelta(Transform tr)
        {
            if (Moba.BattleUitls.CurrentBattle != null || Screen.height <= 0 || Screen.width <= 0)
            {
                return 0f;
            }
            float aspect = (float)Screen.width / (float)Screen.height;
            float inset = WidescreenSafe55.GetSafeInsetRatio();
            if (aspect <= 1.85f || inset <= 0f)
            {
                return 0f;
            }
            UIRoot root = FindParentUIRoot(tr);
            int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
            float fullW = (float)activeH * aspect;
            float halfSafeW = fullW * (0.5f - inset);
            float baseHalfW = (float)activeH * (568f / 640f);
            float delta = halfSafeW - baseHalfW;
            return (delta > 4f) ? delta : 0f;
        }

        private static bool HasMoneyBarAncestor(Transform tr)
        {
            Transform cur = (tr != null) ? tr.parent : null;
            while (cur != null)
            {
                if (cur.GetComponent(typeof(MoneyBarCtrl)) != null)
                {
                    return true;
                }
                cur = cur.parent;
            }
            return false;
        }

        private static bool HasLightspeedLogoAncestor(Transform tr)
        {
            Transform cur = tr;
            while (cur != null)
            {
                string n = cur.name;
                if (!string.IsNullOrEmpty(n) &&
                    (n.IndexOf("lightspeed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     n.IndexOf("LogoUI", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }
                cur = cur.parent;
            }
            return false;
        }

        private static bool IsFullScreenBgOrMaskName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("bg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("mask", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("black", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("blur", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsInsideHomeActivityBg(Transform tr)
        {
            while (tr != null)
            {
                string n = tr.name;
                if (!string.IsNullOrEmpty(n) && n.StartsWith("UI_BG_", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                tr = tr.parent;
            }
            return false;
        }

        public static void AdaptNonBattleFullScreenWidget(UIWidget widget)
        {
            if (widget == null || Moba.BattleUitls.CurrentBattle != null)
            {
                return;
            }
            if (widget.transform != null && IsInsideHomeActivityBg(widget.transform))
            {
                return;
            }
            if (Screen.height <= 0 || Screen.width <= 0)
            {
                return;
            }
            float aspect = (float)Screen.width / (float)Screen.height;
            if (aspect <= 1.85f)
            {
                return;
            }
            try
            {
                UITexture tex = widget as UITexture;
                UISprite sp = (tex == null) ? (widget as UISprite) : null;
                if (tex == null && sp == null)
                {
                    return;
                }

                int w = widget.width;
                int h = widget.height;
                if (tex != null)
                {
                    if (w < 1000 || w > 1600 || h < 576 || h > 1300)
                    {
                        return;
                    }
                }
                else
                {
                    if (w < 1120 || w > 1600 || h < 620 || h > 1100)
                    {
                        return;
                    }
                }

                GameObject go = widget.gameObject;
                Transform tr = widget.transform;
                if (go == null || tr == null)
                {
                    return;
                }
                if (go.GetComponent(typeof(UIStretch)) != null || IsInsideScrollOrLayoutContainer(tr))
                {
                    return;
                }
                if (sp != null)
                {
                    if (HasLightspeedLogoAncestor(tr))
                    {
                        return;
                    }
                    if (widget.depth > 2 && !IsFullScreenBgOrMaskName(go.name))
                    {
                        return;
                    }
                }

                UIRoot root = widget.root;
                if (root == null)
                {
                    root = FindParentUIRoot(tr);
                }
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
                if (root != null && root.transform != null)
                {
                    Vector3 ls = tr.localScale;
                    if (ls.x > 1.15f && (float)w * ls.x >= (float)activeH * aspect)
                    {
                        return;
                    }
                    Vector3 rootPos = root.transform.InverseTransformPoint(tr.position);
                    Vector2 piv = widget.pivotOffset;
                    float centerX = rootPos.x + (0.5f - piv.x) * (float)w;
                    float centerY = rootPos.y + (0.5f - piv.y) * (float)h;
                    if (Mathf.Abs(centerX) > 80f || Mathf.Abs(centerY) > 120f)
                    {
                        return;
                    }
                }

                int targetW = Mathf.CeilToInt((float)activeH * aspect) + 8;
                int targetH = activeH + 8;
                if (w >= targetW && h >= targetH)
                {
                    return;
                }

                if (tex != null)
                {
                    int newW = Mathf.Max(w, targetW);
                    int scaledH = Mathf.CeilToInt((float)h * ((float)newW / (float)w));
                    int newH = Mathf.Max(h, Mathf.Max(targetH, scaledH));
                    widget.width = newW;
                    widget.height = newH;
                }
                else
                {
                    widget.width = Mathf.Max(w, targetW);
                    if (h < targetH)
                    {
                        widget.height = targetH;
                    }
                }

                // Do NOT expand BoxCollider on non-battle background/mask/blur widgets:
                // keeping visual 21:9 full-bleed scaling without enlarging passive colliders prevents
                // swallowing clicks on home screen buttons (matches 10:07 working behavior).
            }
            catch
            {
            }
        }

        public static void AdaptNonBattleUIStretch(UIStretch stretch)
        {
            if (stretch == null)
            {
                return;
            }
            try
            {
                int id = stretch.GetInstanceID();
                Vector2 origRel;
                bool hadCached = _origUiStretchRelSizes.TryGetValue(id, out origRel);

                if (Moba.BattleUitls.CurrentBattle != null || Screen.height <= 0 || Screen.width <= 0)
                {
                    if (hadCached && Mathf.Abs(stretch.relativeSize.x - origRel.x) > 0.001f)
                    {
                        stretch.relativeSize = origRel;
                    }
                    return;
                }

                if (stretch.style != UIStretch.Style.BasedOnHeight)
                {
                    return;
                }

                if (!hadCached)
                {
                    if (stretch.relativeSize.x < 1.70f || stretch.relativeSize.y < 0.95f)
                    {
                        return;
                    }
                    origRel = stretch.relativeSize;
                    _origUiStretchRelSizes[id] = origRel;
                }

                float aspect = (float)Screen.width / (float)Screen.height;
                float wantX = (aspect > 1.85f) ? Mathf.Max(origRel.x, aspect + 0.04f) : origRel.x;
                if (Mathf.Abs(stretch.relativeSize.x - wantX) > 0.001f)
                {
                    stretch.relativeSize = new Vector2(wantX, origRel.y);
                }
            }
            catch
            {
            }
        }

        public static void AdaptRankDrawer21x9(RankMainUICtrl rank)
        {
            if (rank == null || rank.transform == null || Moba.BattleUitls.CurrentBattle != null)
            {
                return;
            }
            try
            {
                float edgeDelta = ComputeNonBattleEdgeDelta(rank.transform);
                ApplyLocalPositionOffsetX(rank.transform, -edgeDelta);
            }
            catch
            {
            }
        }

        public static void AdaptMainMenuTopBar21x9(MainMenuCtrl menu)
        {
            if (menu == null || menu.gameObject == null || menu.RoleHead == null || menu.transform == null || Moba.BattleUitls.CurrentBattle != null)
            {
                return;
            }
            if (HasMoneyBarAncestor(menu.transform))
            {
                return;
            }
            try
            {
                Component[] widgets = menu.gameObject.GetComponentsInChildren(typeof(UIWidget), true);
                if (widgets != null)
                {
                    for (int i = 0; i < widgets.Length; i++)
                    {
                        UIWidget w = widgets[i] as UIWidget;
                        if (w != null && w.transform != null)
                        {
                            Vector3 rel = menu.transform.InverseTransformPoint(w.transform.position);
                            if (rel.y < -100f)
                            {
                                return;
                            }
                        }
                    }
                }
                float edgeDelta = ComputeNonBattleEdgeDelta(menu.transform);
                ApplyLocalPositionOffsetX(menu.transform, -edgeDelta);
            }
            catch
            {
            }
        }

        private static void AdaptMoneyBar21x9(MoneyBarCtrl ctrl)
        {
            if (ctrl == null || ctrl.transform == null || Moba.BattleUitls.CurrentBattle != null)
            {
                return;
            }
            try
            {
                float edgeDelta = ComputeNonBattleEdgeDelta(ctrl.transform);
                if (ctrl.Back != null)
                {
                    ApplyLocalPositionOffsetX(ctrl.Back.transform, -edgeDelta);
                }
                if (ctrl.LabelTitle != null)
                {
                    ApplyLocalPositionOffsetX(ctrl.LabelTitle.transform, -edgeDelta);
                }
                if (ctrl.RoleHeadCtrl != null)
                {
                    ApplyLocalPositionOffsetX(ctrl.RoleHeadCtrl.transform, -edgeDelta);
                }

                if (ctrl.Main != null && ctrl.Main.transform != null)
                {
                    Transform mainTr = ctrl.Main.transform;
                    Transform titleTr = (ctrl.LabelTitle != null) ? ctrl.LabelTitle.transform : null;
                    Transform headTr = (ctrl.RoleHeadCtrl != null) ? ctrl.RoleHeadCtrl.transform : null;
                    int childCount = mainTr.childCount;
                    for (int i = 0; i < childCount; i++)
                    {
                        Transform child = mainTr.GetChild(i);
                        if (child == null || child == titleTr || child == headTr)
                        {
                            continue;
                        }
                        ApplyLocalPositionOffsetX(child, edgeDelta);
                    }
                }

                if (ctrl.Bg != null && ctrl.Bg.transform != null && ctrl.ChangeLenth > ctrl.InitLenth)
                {
                    GetOrCacheOrigLocalPosition(ctrl.Bg.transform);
                    if (ctrl.Bg.width >= ctrl.ChangeLenth)
                    {
                        int extraW = Mathf.RoundToInt(2f * edgeDelta);
                        int targetW = ctrl.ChangeLenth + extraW;
                        if (ctrl.Bg.width != targetW)
                        {
                            ctrl.Bg.width = targetW;
                        }
                        float px = ctrl.Bg.pivotOffset.x;
                        ApplyLocalPositionOffsetX(ctrl.Bg.transform, -(1f - px) * (float)extraW);
                    }
                    else
                    {
                        ApplyLocalPositionOffsetX(ctrl.Bg.transform, 0f);
                    }
                }
            }
            catch
            {
            }
        }

        // ---------------- In-Battle Customizable Skill Side-Margin (0% ~ 8%, <=160px cap) ----------------

        public static float AdjustBattleRightViewport(Camera cam, float origRight)
        {
            if (cam == null || !cam.orthographic) return origRight;
            if (Moba.BattleUitls.CurrentBattle != null)
            {
                float r = WemobaSkillMargin.GetBattleRightInsetRatio();
                if (r > 0f || WemobaSkillMargin.HasCustomUserMargin())
                {
                    return 1f - r;
                }
            }
            return origRight;
        }

        public static void AdjustBattleAnchorUnclippedPanel(UIAnchor anchor, float halfScale)
        {
            if (anchor == null || Moba.BattleUitls.CurrentBattle == null)
            {
                return;
            }
            if (anchor.side == UIAnchor.Side.Right ||
                anchor.side == UIAnchor.Side.TopRight ||
                anchor.side == UIAnchor.Side.BottomRight)
            {
                float r = WemobaSkillMargin.GetBattleRightInsetRatio();
                if (r > 0f || WemobaSkillMargin.HasCustomUserMargin())
                {
                    anchor.mRect.xMax = (float)Screen.width * (1f - 2f * r) * halfScale;
                }
            }
        }

        public static void AdjustBattleAnchorCameraPixelRect(UIAnchor anchor)
        {
            if (anchor == null || anchor.uiCamera == null || Moba.BattleUitls.CurrentBattle == null)
            {
                return;
            }
            if (anchor.side == UIAnchor.Side.Right ||
                anchor.side == UIAnchor.Side.TopRight ||
                anchor.side == UIAnchor.Side.BottomRight)
            {
                float r = WemobaSkillMargin.GetBattleRightInsetRatio();
                if (r > 0f || WemobaSkillMargin.HasCustomUserMargin())
                {
                    Rect raw = anchor.uiCamera.pixelRect;
                    anchor.mRect.xMax = raw.xMax - raw.width * r;
                }
            }
        }

        public static void OnPvpSettingsInit(PVPSetingsCtrl ctrl)
        {
            WemobaSkillMargin.AttachToPvpSettings(ctrl);
            // Hide any legacy in-battle FPS bar; FPS selection lives strictly in Lobby SystemSetingsCtrl.
            WemobaHighRefreshRate.AttachToPvpSettings(ctrl);
        }

        public static float ComputeCameraSmoothLerpFactor(float origPercent)
        {
            return WemobaHighRefreshRate.ComputeCameraSmoothLerpFactor(origPercent);
        }

        public static string ResolveSkinMiddleTextureName(string orig, int heroId, string skinId)
        {
            return WemobaHiddenSkinsAndAudio.ResolveSkinMiddleTextureName(orig, heroId, skinId);
        }

        public static string ResolveSkinBigTextureName(string orig, int heroId, string skinId)
        {
            return WemobaHiddenSkinsAndAudio.ResolveSkinBigTextureName(orig, heroId, skinId);
        }

        // ---------------- Top MoneyBar 21:9 Edge Expansion & Gold / Diamond / Stamina Overflow Shrink Guard ----------------

        public static void FixMoneyBarOverflow(MoneyBarCtrl ctrl)
        {
            if (ctrl == null) return;
            AdaptMoneyBar21x9(ctrl);
            ConfigureTopBarCurrencyLabel(ctrl.mGoldTxtLb, ctrl.goldAddBtn);
            ConfigureTopBarCurrencyLabel(ctrl.mDiamondTxtLb, ctrl.diamondAddBtn);
            ConfigureTopBarCurrencyLabel(ctrl.OtherMoneyNum, ctrl.OtherAddBtn);
            if (ctrl.energyClip != null)
            {
                try
                {
                    Component[] ecs = ctrl.energyClip.GetComponentsInChildren(typeof(EnergyCtrl), true);
                    if (ecs != null)
                    {
                        for (int i = 0; i < ecs.Length; i++)
                        {
                            EnergyCtrl ec = ecs[i] as EnergyCtrl;
                            if (ec != null)
                            {
                                FixEnergyCtrlOverflow(ec);
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }

        public static void FixEnergyCtrlOverflow(EnergyCtrl ec)
        {
            if (ec == null) return;
            ConfigureTopBarCurrencyLabel(ec.EnergyNumLb, ec.mEnergyAddObj);
        }

        private static void ConfigureTopBarCurrencyLabel(UILabel lb, GameObject addBtn)
        {
            if (lb == null) return;
            try
            {
                int maxW = 96;
                float px = lb.pivotOffset.x;
                if (addBtn != null && lb.transform != null && addBtn.transform != null && px < 0.9f)
                {
                    Vector3 addLocal = lb.transform.InverseTransformPoint(addBtn.transform.position);
                    float btnHalf = 22f;
                    UIWidget btnWidget = addBtn.GetComponent(typeof(UIWidget)) as UIWidget;
                    if (btnWidget != null && btnWidget.width > 0)
                    {
                        btnHalf = btnWidget.width * 0.5f + 4f;
                    }
                    float availRight = addLocal.x - btnHalf;
                    if (availRight > 28f)
                    {
                        int computed = Mathf.FloorToInt(availRight / Mathf.Max(0.25f, 1f - px));
                        maxW = Mathf.Clamp(computed, 64, 124);
                    }
                }

                bool changed = false;
                if (lb.maxLineCount != 1)
                {
                    lb.maxLineCount = 1;
                    changed = true;
                }
                if (lb.overflowMethod != UILabel.Overflow.ShrinkContent)
                {
                    lb.overflowMethod = UILabel.Overflow.ShrinkContent;
                    lb.width = maxW;
                    changed = true;
                }
                else if (lb.width > maxW || lb.width < 56)
                {
                    lb.width = maxW;
                    changed = true;
                }
                if (changed)
                {
                    lb.MarkAsChanged();
                }
            }
            catch
            {
            }
        }

        // ---------------- Arena Attacking Player Self-Chosen Skin & Defending Bot Non-Default Skin ----------------

        public static int PickArenaBotSkin(int heroId)
        {
            return WemobaLanDetRandom.PickRandomNonDefaultBotSkin(heroId);
        }

        public static int ResolveArenaLineupSkin(int heroId, bool usePlayerSkins)
        {
            if (usePlayerSkins)
            {
                return HeroSkinMgr.GetUseSkinId(heroId);
            }
            return PickArenaBotSkin(heroId);
        }

        public static MBHeroData CloneArenaHeroDataWithSkin(MBHeroData baseHero, HeroDataCS req)
        {
            if (req == null) return baseHero;
            try
            {
                if (baseHero == null)
                {
                    baseHero = HeroCache.GetHeroDataByID((int)req.wID, true);
                    baseHero = LoadingArtwork.GetAdventureHeroData(baseHero);
                }
                HeroDataCS copy = new HeroDataCS();
                if (baseHero != null && baseHero.heroSeverData != null)
                {
                    HeroDataCS src = baseHero.heroSeverData;
                    HeroCache.CopyHeroDataOne(ref src, ref copy);
                }
                else
                {
                    copy.wID = req.wID;
                    if (copy.stAttrData != null)
                    {
                        copy.stAttrData.wLevel = 1;
                        HeroDescCompress cfg = HeroCache.GetHeroConfigByID((int)req.wID);
                        if (cfg != null)
                        {
                            copy.stAttrData.bStar = cfg.bDefaultStar;
                        }
                    }
                }
                copy.wID = req.wID;
                copy.dwUsingSkin = req.dwUsingSkin;
                return MBHeroData.CreateHeroDataBySeverData(copy);
            }
            catch
            {
                return baseHero;
            }
        }

        // ---------------- Official Winter Festival Home Theme & 21:9 Full-Bleed Adaptation ----------------

        public static string ResolveSavedHomeBgKey(string fallbackKey)
        {
            return WemobaHomeBgSwitcher.ResolveSavedBgKey(fallbackKey);
        }

        private static UIRoot FindParentUIRoot(Transform tr)
        {
            while (tr != null)
            {
                UIRoot r = tr.GetComponent(typeof(UIRoot)) as UIRoot;
                if (r != null)
                {
                    return r;
                }
                tr = tr.parent;
            }
            return null;
        }

        private static void EnsureFullBleed21x9Texture(UITexture tex, int activeHeight)
        {
            if (tex == null || tex.transform == null || tex.width <= 0 || tex.height <= 0)
            {
                return;
            }
            if (Screen.height <= 0 || Screen.width <= 0 || activeHeight <= 0)
            {
                return;
            }
            float fullW = (float)activeHeight * ((float)Screen.width / (float)Screen.height) + 8f;
            float fullH = (float)activeHeight + 8f;
            float cover = Mathf.Clamp(Mathf.Max(fullW / (float)tex.width, fullH / (float)tex.height), 1.0f, 1.85f);
            Vector3 ls = tex.transform.localScale;
            if (Mathf.Abs(ls.x - cover) > 0.005f || Mathf.Abs(ls.y - cover) > 0.005f)
            {
                tex.transform.localScale = new Vector3(cover, cover, 1.0f);
            }
        }

        // ---------------- Clean Built-In Loading Artwork (Replace 7-Day Promo Ad) ----------------

        private static readonly string[] CleanLoadingBgPaths = new string[]
        {
            "UITexture/LoadingTexture001",
            "UITexture/LoadingTexture002",
            "UITexture/LoadingTexture003",
            "UITexture/LoadingTexture004",
            "UITexture/UpdateLoadingTexture001"
        };

        private static Texture _cachedDefaultLoadingBg = null;
        private static int _lastLoadingBgIndex = -1;

        public static void OnLoadingCtrlAwake(LoadingCtrl ctrl)
        {
            if (ctrl == null || ctrl.m_bgTex == null)
            {
                return;
            }
            try
            {
                if (_cachedDefaultLoadingBg == null && ctrl.m_bgTex.mainTexture != null)
                {
                    _cachedDefaultLoadingBg = ctrl.m_bgTex.mainTexture;
                }
            }
            catch
            {
            }
        }

        public static void OnLoadingCtrlOnShow(LoadingCtrl ctrl)
        {
            if (ctrl == null)
            {
                return;
            }
            try
            {
                // Also cover a native leave path that bypassed ResultFrame.ClickContinue.
                if (_offlineSurrender && !_postBattleExitArmed && !WemobaLanSession.IsOnlineGame &&
                    ctrl.data != null && !ctrl.data.showProgress)
                {
                    // A native leave panel may still fire ChangeScene in its next Update.
                    ArmPostBattleExitWatchdog(BattleDriver.Instance == null);
                    _postBattleExitArmedAt += 2f;
                }
                // Disable the offline 7-day new-account promo ad timer & xinshou_loading02->03 swap chain
                ctrl.m_xinShouBgTimer = 0f;
                ctrl.m_xinShouBgTextureName = string.Empty;

                if (ctrl.m_bgTex == null)
                {
                    return;
                }

                bool hasDefault = (_cachedDefaultLoadingBg != null);
                int poolCount = CleanLoadingBgPaths.Length + (hasDefault ? 1 : 0);
                int idx = 0;
                if (poolCount > 1)
                {
                    int picked = UnityEngine.Random.Range(0, poolCount);
                    if (picked == _lastLoadingBgIndex)
                    {
                        picked = (picked + 1) % poolCount;
                    }
                    idx = picked;
                }
                _lastLoadingBgIndex = idx;

                Texture chosen = null;
                if (hasDefault && idx == CleanLoadingBgPaths.Length)
                {
                    chosen = _cachedDefaultLoadingBg;
                }
                else
                {
                    chosen = Resources.Load(CleanLoadingBgPaths[idx % CleanLoadingBgPaths.Length]) as Texture;
                }
                if (chosen == null)
                {
                    chosen = Resources.Load(CleanLoadingBgPaths[0]) as Texture;
                }
                if (chosen != null)
                {
                    ctrl.m_bgTex.mainTexture = chosen;
                }

                UIRoot root = FindParentUIRoot(ctrl.transform);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
                EnsureFullBleed21x9Texture(ctrl.m_bgTex, activeH);
            }
            catch
            {
            }
        }

        private static bool IsInsideScrollOrLayoutContainer(Transform tr)
        {
            while (tr != null)
            {
                if (tr.GetComponent(typeof(UIScrollView)) != null ||
                    tr.GetComponent(typeof(UIGrid)) != null ||
                    tr.GetComponent(typeof(UITable)) != null)
                {
                    return true;
                }
                tr = tr.parent;
            }
            return false;
        }

        public static void EnsureFullBleedLoadingChildren(Component ctrl)
        {
            if (ctrl == null || ctrl.transform == null)
            {
                return;
            }
            try
            {
                UIRoot root = FindParentUIRoot(ctrl.transform);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
                Component[] comps = ctrl.gameObject.GetComponentsInChildren(typeof(UITexture), true);
                if (comps == null)
                {
                    return;
                }
                for (int i = 0; i < comps.Length; i++)
                {
                    UITexture tex = comps[i] as UITexture;
                    if (tex == null || tex.transform == null)
                    {
                        continue;
                    }
                    if (tex.width < 960 || tex.width > 2048 || tex.height < 480 || tex.height > 1200)
                    {
                        continue;
                    }
                    if (IsInsideScrollOrLayoutContainer(tex.transform))
                    {
                        continue;
                    }
                    EnsureFullBleed21x9Texture(tex, activeH);
                }
            }
            catch
            {
            }
        }

        public static void EnsureHomeFestivalFullScreen(MainEntryCtrl ctrl)
        {
            if (ctrl == null)
            {
                return;
            }
            try
            {
                WemobaHomeBgSettingsUi.ApplySavedLobbyBgm(true);
                bool winterFxOn = WemobaHomeBgSwitcher.IsWinterFestivalFxEnabled();
                if (ctrl.festivalObj != null && ctrl.festivalObj.activeSelf != winterFxOn)
                {
                    ctrl.festivalObj.SetActive(winterFxOn);
                }
                if (ctrl.effectObjs != null)
                {
                    for (int i = 0; i < ctrl.effectObjs.Length; i++)
                    {
                        if (ctrl.effectObjs[i] != null && ctrl.effectObjs[i].activeSelf != winterFxOn)
                        {
                            ctrl.effectObjs[i].SetActive(winterFxOn);
                        }
                    }
                }

                if (ctrl.activityObj != null)
                {
                    WemobaHomeBgSwitcher.ApplyHomeBgAdaptiveScale(ctrl, ctrl.activityObj);
                }
            }
            catch
            {
            }
        }

        // ---------------- Gem System Precision Fix (M1 Lv9 Hidden / M2 Online Custom Lv5 Sync) ----------------

        public static void ClampPlayerGemPagesToMaxLv5()
        {
            WemobaShopAndGems.ClampPlayerGemPagesToMaxLv5();
        }

        public static byte SelectOnlineStonePage(byte playerPage, ActorInfo info)
        {
            return WemobaShopAndGems.SelectOnlineStonePage(playerPage, info);
        }

        public static PreciousStoneDesc FindVersusStone(uint id)
        {
            return WemobaShopAndGems.FindVersusStone(id);
        }

        public static StoneScheme ReadVersusStoneScheme(byte page, int heroId, string[] presets)
        {
            return WemobaShopAndGems.ReadVersusStoneScheme(page, heroId, presets);
        }

        public static bool InterceptSendUseStoneScheme(int schemeId)
        {
            return WemobaShopAndGems.InterceptSendUseStoneScheme(schemeId);
        }

        public static void OnStoneSchemeUsed()
        {
            WemobaShopAndGems.OnStoneSchemeUsed();
        }

        // ---------------- Offline Arena Full Growth Restoration (P0-2) & Online Summoner Skills (P1-2) ----------------

        public static void OnPrepareOfflineArena()
        {
            try
            {
                Growth35.Prepare();
            }
            catch
            {
            }
        }

        public static void ApplyArenaTeamFullGrowth(BattleTeam team, Battle battle)
        {
            if (WemobaLanSession.IsOnlineGame || team == null || team.Members == null)
            {
                return;
            }
            try
            {
                Growth35.Prepare();
                for (int i = 0; i < team.Members.Count; i++)
                {
                    BattleActor actor = team.Members[i];
                    if (actor == null || actor.ActorType != 0 || actor.actorInfo == null || actor.actorInfo.RoleData == null)
                    {
                        continue;
                    }

                    uint savedSkin = 0u;
                    if (actor.actorInfo.RoleData.myHeroDataCS != null)
                    {
                        savedSkin = actor.actorInfo.RoleData.myHeroDataCS.dwUsingSkin;
                    }

                    Growth35.Apply(actor);

                    if (savedSkin > 0u && actor.actorInfo.RoleData.myHeroDataCS != null)
                    {
                        actor.actorInfo.RoleData.myHeroDataCS.dwUsingSkin = savedSkin;
                    }

                    if (battle != null)
                    {
                        LocalArena18.FullSkills(battle, actor);
                    }

                    if (actor.actorInfo.headInfo != null)
                    {
                        actor.actorInfo.headInfo.InitBloodDisp();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] ApplyArenaTeamFullGrowth warning: " + ex.Message);
            }
        }

        public static void OnArenaCreatedRefresh(Battle battle)
        {
            if (WemobaLanSession.IsOnlineGame || battle == null)
            {
                return;
            }
            try
            {
                RefreshTeamHeadBlood(battle.BlueTeam);
                RefreshTeamHeadBlood(battle.RedTeam);
            }
            catch
            {
            }
        }

        private static void RefreshTeamHeadBlood(BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; i++)
            {
                BattleActor actor = team.Members[i];
                if (actor != null && actor.ActorType == 0 && actor.actorInfo != null && actor.actorInfo.headInfo != null)
                {
                    actor.actorInfo.headInfo.InitBloodDisp();
                }
            }
        }

        public static int OverrideIsOpenTalentSkillSystem()
        {
            if (!WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame)
            {
                return -1;
            }
            if (BattleUitls.IsLeagueMode() || BattleUitls.Is1V1Mode() || BattleUitls.Is3V3Mode())
            {
                return 0;
            }
            return 1;
        }

        // ---------------- Official Smart Hard AI & Zero Online AI Desync (Strictly Scoped to Hero ActorType == 0) ----------------

        public static void OnRankedStartBattle()
        {
            if (GodxRankedLocal.ranked)
            {
                AIBattleSetting.SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL3);
            }
        }

        public static void FixHiddenToggleAiDifficulty(PVPHeroSelectCtrl ctrl)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return;
            }
            if (GodxRankedLocal.ranked)
            {
                AIBattleSetting.SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL3);
                return;
            }
            if (ctrl != null && ctrl.ToggleNormal != null && ctrl.ToggleNormal.gameObject != null && !ctrl.ToggleNormal.gameObject.activeInHierarchy)
            {
                AIBattleSetting.SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL3);
            }
        }

        public static int OverrideGetAIMode(BattleActor actor, int modeInt)
        {
            // STRICT GUARD: Only apply Smart Hero AI (#24) to Hero actors (ActorType == 0)!
            // Never alter Defense Towers (ActorType == 5), Bases (ActorType == 6), Creeps, or Monsters!
            if (actor == null || actor.ActorType != 0)
            {
                return -1;
            }
            if (modeInt < 0 || modeInt >= 9)
            {
                return -1;
            }
            if (WemobaLanSession.IsOnlineGame)
            {
                return 24;
            }
            if (!IsOfflineNonPvpMode(actor.OwnerBattle) &&
                (int)AIBattleSetting.GetBevAI_LVL() != 0 &&
                !BattleUitls.IsPlayer(actor))
            {
                return 24;
            }
            return -1;
        }

        public static bool ShouldUseMySideNonHeroRatio(ActorInfo info)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return true;
            }
            return info != null &&
                   info.battleActor != null &&
                   info.battleActor.Team != null &&
                   CoreEntry.gameContext != null &&
                   info.battleActor.Team.m_TeamType == CoreEntry.gameContext.battleTeamType;
        }

        public static int OverrideOnlineAiStatRatio(int origRatio)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return 10000;
            }
            return origRatio;
        }

        public static bool InterceptOnlineInitModifyAttribute(BattlePvcMobaRecordSystem sys, BattleActor actor)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            // Let non-hero actors (Defense Towers ActorType == 5, Bases ActorType == 6, Creeps, Monsters)
            // execute original symmetric InitModifyAttribute undisturbed!
            if (actor == null || actor.ActorType != 0)
            {
                return false;
            }
            try
            {
                if (actor.actorInfo != null)
                {
                    actor.actorInfo.AILVLRatio = 10000;
                    if (actor.actorInfo.attrib != null)
                    {
                        actor.actorInfo.attrib.SetAttrBase((AttrType)0x44, 10000);
                        actor.actorInfo.attrib.SetAttrBase((AttrType)0x45, 10000);
                    }
                }
                AIBattleConfig cfg = actor.GetAIBattleConfig();
                if (cfg != null)
                {
                    cfg.LoadAiConfig(24);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] InterceptOnlineInitModifyAttribute warning: " + ex.Message);
            }
            return true;
        }

        public static int OverrideAIVisualSeekMode(ActorAIVisual visual)
        {
            // STRICT GUARD: Only override seek mode to BEV_VISSEEKTARGET_HP (1) for Hero actors (ActorType == 0)!
            // Defense Towers (ActorType == 5) MUST keep their native tower target priority (minions / tower-aggro rules)!
            if (visual == null || visual.m_Owner == null || visual.m_Owner.ActorType != 0)
            {
                return -1;
            }
            if (WemobaLanSession.IsOnlineGame || (int)AIBattleSetting.GetBevAI_LVL() != 0)
            {
                return 1; // BEV_VISSEEKTARGET_HP (focus low-HP targets in teamfights)
            }
            return -1;
        }

        public static int OverrideOnlineAutoBigSkillToggle()
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return 0; // false across all clients -> Auto-AI uses hero skills normally with 0 Desync
            }
            return -1;
        }

        public static int TuneGrindBloodMpMin(int origMpMin)
        {
            if (WemobaLanSession.IsOnlineGame || (int)AIBattleSetting.GetBevAI_LVL() != 0)
            {
                return (origMpMin > 3500) ? 3500 : origMpMin;
            }
            return origMpMin;
        }

        public static int TuneGankDurationMs(int origDura)
        {
            if (WemobaLanSession.IsOnlineGame || (int)AIBattleSetting.GetBevAI_LVL() != 0)
            {
                return (origDura < 9000) ? 9000 : origDura;
            }
            return origDura;
        }

        // ---------------- Native Open-Source & Anti-Resale / Anti-Traffic-Diversion Notice ----------------

        private const string FullOpenSourceNoticeText =
            "【开源免费 · 倒卖死妈 · 引流死妈】\n" +
            "本版本完全开源免费，仅供玩家怀旧交流与技术学习，绝不收取任何费用，也无需任何关注、进群、扫码或转发引流！\n" +
            "凡是在闲鱼、拼多多、淘宝、抖音、B站、公众号、QQ/微信群等渠道倒卖收费、变相引流割韭菜的，倒卖死妈，引流死妈！\n" +
            "花钱买的请立刻举报退款，遇到强制关注/付费进群请直接拉黑举报！";

        private const string ShortOpenSourceNoticeText =
            "【开源免费声明】本版本完全免费开源，不收费不引流，倒卖死妈、引流死妈！花钱买的请立刻举报退款！";

        private static bool _noticeScheduledThisLaunch = false;
        private static bool _noticeShownThisLaunch = false;
        private static float _pendingColdStartNoticeTime = 0f;
        private static int _nudgedLoginVersionLabelId = 0;

        public static void ApplyLoginVersionNotice(LoginCtrl ctrl)
        {
            if (ctrl == null)
            {
                return;
            }
            try
            {
                UIRoot root = FindParentUIRoot(ctrl.transform);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
                EnsureFullBleed21x9Texture(ctrl.m_FestivalBg, activeH);
                EnsureFullBleed21x9Texture(ctrl.m_DefaultBg, activeH);
            }
            catch
            {
            }

            if (ctrl.m_version == null)
            {
                return;
            }
            try
            {
                UILabel lb = ctrl.m_version;
                string cur = lb.text ?? string.Empty;

                UIRoot root = FindParentUIRoot(lb.transform);

                float aspect = (Screen.height > 0 && Screen.width > 0)
                    ? ((float)Screen.width / (float)Screen.height)
                    : (16f / 9f);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
                float halfW = (float)activeH * aspect * 0.5f;
                const float safeMargin = 20f;

                float availW = 540f;
                if (root != null && lb.transform != null)
                {
                    Vector3 rootPt = root.transform.InverseTransformPoint(lb.transform.position);
                    float px = lb.pivotOffset.x;
                    float py = lb.pivotOffset.y;

                    if (rootPt.x > 80f)
                    {
                        // Right-side version label (e.g. top-right 1.21.1.0): ALWAYS force right pivot & right alignment
                        // so multi-line notice expands leftward instead of clipping past the right edge of 16:9 / 21:9 screens!
                        if (px < 0.75f)
                        {
                            lb.pivot = (py > 0.75f)
                                ? UIWidget.Pivot.TopRight
                                : ((py < 0.25f) ? UIWidget.Pivot.BottomRight : UIWidget.Pivot.Right);
                        }
                        lb.alignment = NGUIText.Alignment.Right;

                        // Keep right edge strictly inside screen bounds with safe margin
                        float maxRightX = halfW - safeMargin;
                        if (rootPt.x > maxRightX && lb.transform.parent != null)
                        {
                            Vector3 targetWorld = root.transform.TransformPoint(new Vector3(maxRightX, rootPt.y, rootPt.z));
                            lb.transform.localPosition = lb.transform.parent.InverseTransformPoint(targetWorld);
                            rootPt = root.transform.InverseTransformPoint(lb.transform.position);
                        }

                        // Leave room from the right anchor inward while capping width so it never overlaps top-center Logo/buttons
                        availW = Mathf.Min(620f, Mathf.Max(320f, (rootPt.x + halfW) - safeMargin * 2f));
                    }
                    else if (px < 0.25f)
                    {
                        availW = Mathf.Max(320f, (halfW - rootPt.x) - safeMargin);
                    }
                    else if (px > 0.75f)
                    {
                        availW = Mathf.Max(320f, (halfW + rootPt.x) - safeMargin);
                    }
                    else
                    {
                        availW = Mathf.Max(320f, 2f * (Mathf.Min(halfW - rootPt.x, halfW + rootPt.x) - safeMargin));
                    }

                    int lbId = lb.GetInstanceID();
                    if (_nudgedLoginVersionLabelId != lbId && rootPt.y < -305f && lb.pivotOffset.y >= 0.4f)
                    {
                        _nudgedLoginVersionLabelId = lbId;
                        Vector3 lp = lb.transform.localPosition;
                        lp.y += 16f;
                        lb.transform.localPosition = lp;
                    }
                }

                int targetW = Mathf.Clamp(Mathf.FloorToInt(availW), 320, 620);
                lb.maxLineCount = 0;
                lb.overflowMethod = UILabel.Overflow.ShrinkContent;
                lb.width = targetW;
                if (lb.height < 72)
                {
                    lb.height = 72;
                }

                if (cur.IndexOf("开源免费声明") < 0)
                {
                    string trimmed = cur.Trim();
                    lb.text = (trimmed.Length == 0)
                        ? ShortOpenSourceNoticeText
                        : (trimmed + "\n" + ShortOpenSourceNoticeText);
                }
                lb.MarkAsChanged();
            }
            catch
            {
            }
        }

                private const string OpenSourceNoticeKeyword = "开源免费声明";
                private const string LegacyOfficialWelcomeKeyword = "召唤师联盟温馨提示";
                private const string ColoredLobbyChatNoticeText = "[ffcc33]" + ShortOpenSourceNoticeText + "[-]";
                private const ulong FakeWorldBotUidMin = 700000000UL;
                private const ulong FakeWorldBotUidMax = 710000000UL;

                private static float _nextLobbyChatGuardCheckTime = 0f;
                private static FChatInfo _cachedCanonicalOpenSourceChatInfo = null;

                private static uint GetCurrentUnixSecondsUtc()
                {
                    try
                    {
                        DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                        double sec = (DateTime.UtcNow - epoch).TotalSeconds;
                        if (sec > 0.0 && sec < 4102444800.0)
                        {
                            return (uint)sec;
                        }
                    }
                    catch
                    {
                    }
                    return 0u;
                }

                private static bool IsLocalHumanWorldSender(FChatMgr mgr, FChatPlayer sender)
                {
                    if (sender == null)
                    {
                        return false;
                    }
                    if (sender.id >= FakeWorldBotUidMin && sender.id < FakeWorldBotUidMax)
                    {
                        return false;
                    }
                    ulong myUid = 0UL;
                    try
                    {
                        if (mgr != null)
                        {
                            myUid = mgr.myPlayerId;
                        }
                        if (myUid == 0UL)
                        {
                            myUid = RoleInfoCache.playerID;
                        }
                    }
                    catch
                    {
                    }
                    if (myUid != 0UL)
                    {
                        return sender.id == myUid;
                    }
                    try
                    {
                        RoleBaseCS pb = RoleInfoCache.playerBase;
                        if (pb != null && pb.szName != null)
                        {
                            string myName = GameDataMgr.GetDBString(pb.szName);
                            if (!string.IsNullOrEmpty(myName) && string.Equals(sender.name, myName, StringComparison.Ordinal))
                            {
                                return true;
                            }
                        }
                    }
                    catch
                    {
                    }
                    return false;
                }

                public static bool ShouldBlockLobbyWorldBotChat(FChatMgr mgr, FChatInfo info)
                {
                    if (info == null)
                    {
                        return true;
                    }
                    // Strictly preserve online room chat (EChatChn.Team == 2), private, system, league, and battle channels
                    if (info.chn != EChatChn.World && info.chn != EChatChn.All)
                    {
                        return false;
                    }
                    return !IsLocalHumanWorldSender(mgr, info.sender);
                }

                private static FChatInfo CreateCanonicalOpenSourceChatInfo()
                {
                    FChatInfo notice = new FChatInfo();
                    notice.chn = EChatChn.System;
                    notice.text = WemobaLanNativeRoomUI.HotfixOutdated
                        ? WemobaLanNativeRoomUI.HotfixHint + "\n" + ColoredLobbyChatNoticeText
                        : ColoredLobbyChatNoticeText;
                    notice.sender = new FChatPlayer(ulong.MaxValue, "系统消息");
                    notice.time = GetCurrentUnixSecondsUtc();
                    return notice;
                }

                private static bool SanitizeAndPinNoticeInRecord(FChatMgr mgr, FChatRecord rec, FChatInfo sharedNotice)
                {
                    if (rec == null || rec.chats == null)
                    {
                        return false;
                    }
                    bool changed = false;
                    int keptNoticeIdx = -1;

                    for (int i = 0; i < rec.chats.Count; i++)
                    {
                        FChatInfo item = rec.chats[i];
                        if (item == null)
                        {
                            rec.chats.RemoveAt(i--);
                            changed = true;
                            continue;
                        }

                        string txt = item.text ?? string.Empty;
                        if (item.chn == EChatChn.System && txt.IndexOf(OpenSourceNoticeKeyword, StringComparison.Ordinal) >= 0)
                        {
                            if (keptNoticeIdx < 0)
                            {
                                keptNoticeIdx = i;
                                if (WemobaLanNativeRoomUI.HotfixOutdated && txt.IndexOf(WemobaLanNativeRoomUI.HotfixHint, StringComparison.Ordinal) < 0)
                                {
                                    item.text = WemobaLanNativeRoomUI.HotfixHint + "\n" + txt;
                                    changed = true;
                                }
                            }
                            else
                            {
                                rec.chats.RemoveAt(i--);
                                changed = true;
                            }
                            continue;
                        }

                        if (item.chn == EChatChn.System && txt.IndexOf(LegacyOfficialWelcomeKeyword, StringComparison.Ordinal) >= 0)
                        {
                            rec.chats.RemoveAt(i--);
                            changed = true;
                            continue;
                        }

                        if ((item.chn == EChatChn.World || item.chn == EChatChn.All) && !IsLocalHumanWorldSender(mgr, item.sender))
                        {
                            rec.chats.RemoveAt(i--);
                            changed = true;
                            continue;
                        }
                    }

                    if (rec.max < 60)
                    {
                        rec.max = 60;
                    }

                    if (keptNoticeIdx < 0)
                    {
                        FChatInfo toInsert = (sharedNotice != null) ? sharedNotice : CreateCanonicalOpenSourceChatInfo();
                        rec.chats.Insert(0, toInsert);
                        changed = true;
                    }
                    else if (keptNoticeIdx > 0)
                    {
                        FChatInfo existing = rec.chats[keptNoticeIdx];
                        rec.chats.RemoveAt(keptNoticeIdx);
                        rec.chats.Insert(0, existing);
                        changed = true;
                    }

                    if (changed)
                    {
                        rec.overCnt = 0;
                        rec.unreadCnt = 0;
                        rec.countWhenBind = rec.chats.Count;
                    }
                    return changed;
                }

                public static void EnsureCleanLobbyWorldChatNotice(FChatMgr mgr)
                {
                    try
                    {
                        if (mgr == null)
                        {
                            mgr = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.chatMgr : null;
                        }
                        if (mgr == null || mgr.dicChatRecord == null)
                        {
                            return;
                        }

                        if (!WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame && !mgr.isOpenChatPanel && mgr.curShowChn == EChatChn.Team)
                        {
                            mgr.curShowChn = EChatChn.All;
                        }
                        if (_cachedCanonicalOpenSourceChatInfo == null)
                        {
                            _cachedCanonicalOpenSourceChatInfo = CreateCanonicalOpenSourceChatInfo();
                        }
                        FChatInfo sharedNotice = _cachedCanonicalOpenSourceChatInfo;
                        bool changedAll = SanitizeAndPinNoticeInRecord(mgr, mgr.getOrCreateChatRecord(EChatChn.All), sharedNotice);
                        bool changedWorld = SanitizeAndPinNoticeInRecord(mgr, mgr.getOrCreateChatRecord(EChatChn.World), sharedNotice);
                        bool changedSys = SanitizeAndPinNoticeInRecord(mgr, mgr.getOrCreateChatRecord(EChatChn.System), sharedNotice);

                        if (changedAll || changedWorld || changedSys)
                        {
                            BroadcastTyped1("UI_CHAT_RECEIV_NEW_CHAT", EChatChn.System);
                            if (changedWorld)
                            {
                                BroadcastTyped1("UI_CHAT_RECEIV_NEW_CHAT", EChatChn.World);
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                public static void OnChatMiniPanelEnable(FChatMiniPanel miniPanel)
                {
                    EnsureCleanLobbyWorldChatNotice(null);
                }

                public static void OnChatPanelShowPre(FChatPanel panel)
                {
                    EnsureCleanLobbyWorldChatNotice(null);
                }

                public static void ShowColdStartOpenSourceNotice()
                {
                    EnsureBootstrap();
                    EnsureCleanLobbyWorldChatNotice(null);
                    if (_noticeShownThisLaunch || _noticeScheduledThisLaunch)
                    {
                        return;
                    }
                    if (WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame)
                    {
                        return;
                    }
                    _noticeScheduledThisLaunch = true;
                    _pendingColdStartNoticeTime = Time.realtimeSinceStartup + 1.2f;
                }

                public static void TickPendingColdStartNotice()
                {
                    float now = Time.realtimeSinceStartup;
                    if (BattleUitls.CurrentBattle == null)
                    {
                        RefreshNonBattleFullscreenOnResize();
                        if (now >= _nextLobbyChatGuardCheckTime)
                        {
                            _nextLobbyChatGuardCheckTime = now + 5.0f;
                            EnsureCleanLobbyWorldChatNotice(null);
                        }
                    }

                    if (_noticeShownThisLaunch || _pendingColdStartNoticeTime <= 0f)
                    {
                        return;
                    }
                    if (now < _pendingColdStartNoticeTime)
                    {
                        return;
                    }
                    if (WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame || BattleUitls.CurrentBattle != null)
                    {
                        return;
                    }

                    _noticeShownThisLaunch = true;
                    _pendingColdStartNoticeTime = 0f;

                    try
                    {
                        if (UICamera.ProhibitUI)
                        {
                            UICamera.ProhibitUI = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[WemobaLan] Reset UICamera.ProhibitUI failed: " + ex.Message);
                    }

                    try
                    {
                        if (UIManager.Instance != null && UIManager.Instance._interface != null)
                        {
                            UIInterface mbIf;
                            if (UIManager.Instance._interface.TryGetValue("MessageBox", out mbIf) && mbIf != null)
                            {
                                mbIf.Destroyed = false;
                                if (mbIf.go == null)
                                {
                                    mbIf.bIsLoadWaiting = false;
                                }
                            }
                        }
                        MessageBox.Clear();
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[WemobaLan] MessageBox reset/clear failed: " + ex.Message);
                    }

                    try
                    {
                        MessageBox.Show(
                            FullOpenSourceNoticeText,
                            0,
                            null,
                            null,
                            MESSAGEBOXTYPE.Single,
                            "确定",
                            string.Empty,
                            null,
                            "开源免费声明",
                            false,
                            true);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[WemobaLan] MessageBox.Show open-source notice failed: " + ex.Message);
                    }

                    EnsureCleanLobbyWorldChatNotice(null);
                }

        public static void EnsureOpenSourceNoticeMessageBoxLayout(MessageBox box)
        {
            if (box == null || box.plainTextLb == null)
            {
                return;
            }
            try
            {
                string txt = box.plainTextLb.text;
                if (string.IsNullOrEmpty(txt) || txt.IndexOf("倒卖死妈") < 0)
                {
                    return;
                }
                if (box.plainTextLb.maxLineCount != 0)
                {
                    box.plainTextLb.maxLineCount = 0;
                }
                if (box.plainTextLb.overflowMethod == UILabel.Overflow.ClampContent)
                {
                    box.plainTextLb.overflowMethod = UILabel.Overflow.ShrinkContent;
                }
                box.plainTextLb.MarkAsChanged();
            }
            catch
            {
            }
        }

        // =========================================================================
        // Stage A [P0-1 .. P0-5 + Fountain Target HUD Isolation]
        // =========================================================================

        public static Moba.Move.ActorMoveAgent TryCreateOnlineDeterministicMoveAgent(BattleActor actor)
        {
            if (!WemobaLanSession.IsOnlineGame || actor == null)
            {
                return null;
            }
            try
            {
                if (Moba.Move.MoveCtrl.Inst != null && Moba.Move.MoveCtrl.Inst.IsActorNeedNavMesh(actor))
                {
                    return new WemobaLanDeterministicMoveAgent(actor);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] TryCreateOnlineDeterministicMoveAgent error: " + ex.Message);
            }
            return null;
        }

        public static bool ShouldBlockOnlineNavMeshAgentEnable()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static Vector3 GetBattleActorPosition(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null)
            {
                return Vector3.zero;
            }
            if (WemobaLanSession.IsOnlineGame && WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame)
            {
                LogicTransform lt = actor.actorInfo.Transform;
                if (lt != null)
                {
                    return lt.position.ToFloat();
                }
                return actor.actorInfo.Position.ToFloat();
            }
            if (actor.actorInfo.behavior != null && actor.actorInfo.behavior.actorMovement != null)
            {
                Transform t = actor.actorInfo.behavior.actorMovement.GetTrans();
                if (t != null)
                {
                    return t.position;
                }
            }
            if (WemobaLanSession.IsOnlineGame && actor.actorInfo.Transform != null)
            {
                return actor.actorInfo.Transform.position.ToFloat();
            }
            return actor.actorInfo.Position.ToFloat();
        }

        private static long ISqrt64Hooks(long n)
        {
            if (n <= 0L) return 0L;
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

        public static bool InterceptOnlineLockMoveDirFrameUpdate(Moba.Skill.LockMoveDir node, long lLogicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame || node == null)
            {
                return false;
            }
            node.passTime += lLogicDeltaTime;
            if (node.passTime > (long)node.mTime)
            {
                node.SetFinished();
                return true;
            }
            if (!node.handle.IsVaild() || !node.target.IsVaild())
            {
                return true;
            }
            BattleActor actor = node.handle.battleActor;
            BattleActor targetActor = node.target.battleActor;
            if (actor == null || targetActor == null ||
                actor.actorInfo == null || targetActor.actorInfo == null ||
                actor.actorInfo.Transform == null || targetActor.actorInfo.Transform == null)
            {
                return true;
            }
            LogicVector3 p0 = actor.actorInfo.Transform.position;
            LogicVector3 p1 = targetActor.actorInfo.Transform.position;
            long dx = (long)p1.x - (long)p0.x;
            long dz = (long)p1.z - (long)p0.z;
            if (dx != 0L || dz != 0L)
            {
                long len = ISqrt64Hooks(dx * dx + dz * dz);
                if (len > 0L)
                {
                    LogicVector3 face = new LogicVector3(
                        (int)((dx * 10000L) / len),
                        0,
                        (int)((dz * 10000L) / len)
                    );
                    actor.actorInfo.Transform.faceToD4 = face;
                    if (actor.actorInfo.behavior != null && actor.actorInfo.behavior.actorMovement != null)
                    {
                        Transform tr = actor.actorInfo.behavior.actorMovement.GetTrans();
                        if (tr != null)
                        {
                            Vector3 fwd = face.ToFloat();
                            if (fwd.sqrMagnitude > 0.0001f)
                            {
                                tr.forward = fwd;
                            }
                        }
                    }
                }
            }
            return true;
        }

        public static void DispatchSkillJiaXue(ActorBehavior behavior)
        {
            if (behavior == null)
            {
                return;
            }
            if (!WemobaLanSession.IsOnlineGame)
            {
                behavior.SkillJiaXue();
                return;
            }
            BattleActor actor = (behavior.actorInfo != null) ? behavior.actorInfo.battleActor : null;
            if (WemobaLanSession.IsExecutingFrameCmd ||
                (WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame && actor != null && WemobaLanSession.ShouldActorUseAutoAI(actor)))
            {
                behavior.SkillJiaXue();
                return;
            }
            if (WemobaLanSession.MatchEndReported ||
                actor == null ||
                actor.IsInvalid ||
                !BattleUitls.isPlayer(actor) ||
                behavior.actorInfo == null ||
                behavior.actorInfo.IsDead())
            {
                return;
            }
            Moba.Skill.MobaSkill healSkill = behavior.FindMobaSkillById(99901);
            if (healSkill == null || healSkill.iRestCoolDownFrames > 0)
            {
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (now - _lastOnlineJiaXueTime >= 0f && now - _lastOnlineJiaXueTime < 0.25f)
            {
                return;
            }
            _lastOnlineJiaXueTime = now;
            WemobaLanSession.QueueExtCommand(ExtCmdId.CAST_JIAXUE, 99901, 0, 0);
            FlushOnlineDriverInputs();
        }

        public static float GetOnlineDeterministicBattleTimeSeconds()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return Time.time;
            }
            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            // Audit #4 [P1-SYNC-4]: Base offset +1000.0f prevents early-match (0..20s) collisions with 0f uninitialized timestamps
            return 1000.0f + ((float)WemobaLanLockstepDriver.ExecutedAuthoritativeFrames / (float)fps);
        }

        private static bool IsSkillNodeVisualOnly(Moba.Skill.SkillNode n)
        {
            if (n == null) return true;
            string tname = n.GetType().Name;
            if (string.IsNullOrEmpty(tname)) return false;
            // Exact presentation/UI/pass-through SkillNode whitelist (never fuzzy-match "Effect" so HurtNode/AddBuffExNode/BuffEffect stay excluded!)
            switch (tname)
            {
                case "SetJoystickParamNode":
                case "BattleDialogNode":
                case "BattlePauseNode":
                case "ShowImageGuideNode":
                case "DelayNode":
                case "EndNode":
                case "BlackFlash":
                case "SkillUIVisiable":
                case "UIInteractiveNode":
                case "UIInteractiveSliderSkillNode":
                case "SetTopHPShowNode":
                case "HideBloodProgress":
                case "PlayAnimation":
                case "PlayAnim":
                case "SpellProgress":
                case "EffectOnActorNode":
                case "EffectOnActorNodeExtend":
                case "EffectOnActorAndRetain":
                case "EffectOnPostionNode":
                case "EffectFlyNode":
                case "EffectRandomPlay":
                case "SkillEffectWithPos":
                case "SpeedEffect":
                case "CreateDirEff":
                case "CreateMoveEff":
                    return true;
            }
            return (tname.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0) ||
                   (tname.IndexOf("Shake", StringComparison.OrdinalIgnoreCase) >= 0) ||
                   (tname.IndexOf("Sound", StringComparison.OrdinalIgnoreCase) >= 0) ||
                   (tname.IndexOf("Audio", StringComparison.OrdinalIgnoreCase) >= 0) ||
                   (tname.IndexOf("Voice", StringComparison.OrdinalIgnoreCase) >= 0) ||
                   (tname.IndexOf("Tip", StringComparison.OrdinalIgnoreCase) >= 0) ||
                   (tname.IndexOf("Screen", StringComparison.OrdinalIgnoreCase) >= 0) ||
                   (tname.IndexOf("Vibrate", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static readonly Dictionary<Type, FieldInfo[]> _skillNodeOutPointFieldsCache = new Dictionary<Type, FieldInfo[]>();
        private static readonly List<Moba.Skill.SkillNode> _actorOwnerVisitedScratch = new List<Moba.Skill.SkillNode>(32);
        private static int _actorOwnerTraversalDepth = 0;

        private static FieldInfo[] GetSkillNodeOutPointFields(Type nodeType)
        {
            if (nodeType == null)
            {
                return null;
            }
            FieldInfo[] cached;
            if (_skillNodeOutPointFieldsCache.TryGetValue(nodeType, out cached))
            {
                return cached;
            }
            List<FieldInfo> found = new List<FieldInfo>(4);
            Type cur = nodeType;
            while (cur != null && cur != typeof(object))
            {
                FieldInfo[] fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (fields != null)
                {
                    for (int i = 0; i < fields.Length; i++)
                    {
                        FieldInfo fi = fields[i];
                        if (fi != null && fi.FieldType == typeof(Moba.Skill.NodeOutPoint))
                        {
                            found.Add(fi);
                        }
                    }
                }
                cur = cur.BaseType;
            }
            cached = found.ToArray();
            _skillNodeOutPointFieldsCache[nodeType] = cached;
            return cached;
        }

        private static bool IsNodeOutPointVisualOnlyRecursive(
            Moba.Skill.NodeOutPoint outPt,
            List<Moba.Skill.SkillNode> visited,
            int depth)
        {
            if (outPt == null || outPt.outConnections == null || outPt.outConnections.Count == 0)
            {
                return true;
            }
            if (depth >= 16)
            {
                return false;
            }
            for (int i = 0; i < outPt.outConnections.Count; i++)
            {
                Moba.Skill.SkillNodeConnection conn = outPt.outConnections[i];
                Moba.Skill.SkillNode next = (conn != null) ? conn.nextNodeTemplate : null;
                if (next == null)
                {
                    continue;
                }
                if (!IsSkillNodeVisualOnly(next))
                {
                    return false;
                }
                bool alreadyVisited = false;
                for (int v = 0; v < visited.Count; v++)
                {
                    if (object.ReferenceEquals(visited[v], next))
                    {
                        alreadyVisited = true;
                        break;
                    }
                }
                if (alreadyVisited)
                {
                    continue;
                }
                visited.Add(next);
                FieldInfo[] outFields = GetSkillNodeOutPointFields(next.GetType());
                if (outFields != null)
                {
                    for (int f = 0; f < outFields.Length; f++)
                    {
                        Moba.Skill.NodeOutPoint childOut = null;
                        try
                        {
                            childOut = outFields[f].GetValue(next) as Moba.Skill.NodeOutPoint;
                        }
                        catch
                        {
                            childOut = null;
                        }
                        if (childOut != null && !IsNodeOutPointVisualOnlyRecursive(childOut, visited, depth + 1))
                        {
                            return false;
                        }
                    }
                }
            }
            return true;
        }

        private static bool IsNodeOutPointVisualOnly(Moba.Skill.NodeOutPoint outPt)
        {
            if (outPt == null || outPt.outConnections == null || outPt.outConnections.Count == 0)
            {
                return true;
            }
            bool useShared = (_actorOwnerTraversalDepth == 0);
            List<Moba.Skill.SkillNode> visited;
            if (useShared)
            {
                visited = _actorOwnerVisitedScratch;
                visited.Clear();
            }
            else
            {
                visited = new List<Moba.Skill.SkillNode>(16);
            }
            _actorOwnerTraversalDepth++;
            try
            {
                return IsNodeOutPointVisualOnlyRecursive(outPt, visited, 0);
            }
            finally
            {
                _actorOwnerTraversalDepth--;
                if (useShared)
                {
                    visited.Clear();
                }
            }
        }

        public static bool EvaluateActorIsOwnerSymmetrically(Moba.Skill.ActorIsOwner node)
        {
            if (node == null || node.mActor == null)
            {
                return false;
            }
            BattleActor actor = node.mActor.battleActor;
            if (!WemobaLanSession.IsOnlineGame)
            {
                return BattleUitls.isPlayer(actor);
            }
            // If both outgoing subgraphs only trigger local presentation (camera shake/audio/UI/VFX), preserve local identity.
            // Otherwise evaluate symmetrically across all clients (including Bot/Auto-AI/Clone actors) so gameplay skill-flow never diverges!
            if (IsNodeOutPointVisualOnly(node.mOnYesOut) && IsNodeOutPointVisualOnly(node.mOnNoOut))
            {
                return BattleUitls.isPlayer(actor);
            }
            return actor != null && !actor.IsInvalid;
        }

        public static void HandleOnlineHideControllerSendAI(HideController hc)
        {
            if (!WemobaLanSession.IsOnlineGame || hc == null || !hc.sendAI)
            {
                return;
            }
            hc.sendAI = false;
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null)
            {
                return;
            }
            int curFrame = WemobaLanLockstepDriver.ExecutedAuthoritativeFrames;
            bool alreadyRefreshedThisFrame = (curFrame >= 0 && _lastHideVisionRefreshFrame == curFrame);
            if (!alreadyRefreshedThisFrame)
            {
                _lastHideVisionRefreshFrame = curFrame;
            }
            BattleActor changedOwner = (hc.owner != null && !hc.owner.IsInvalid) ? hc.owner : null;
            if (alreadyRefreshedThisFrame && changedOwner == null)
            {
                return;
            }
            RefreshTeamVisionsDeterministically(battle.BlueTeam, changedOwner, alreadyRefreshedThisFrame);
            RefreshTeamVisionsDeterministically(battle.RedTeam, changedOwner, alreadyRefreshedThisFrame);
            RefreshTeamVisionsDeterministically(battle.WhiteTeam, changedOwner, alreadyRefreshedThisFrame);
        }

        private static void RefreshTeamVisionsDeterministically(BattleTeam team, BattleActor changedOwner, bool onlyNearOrTargetingOwner)
        {
            if (team == null || team.Members == null)
            {
                return;
            }
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || a.IsInvalid || a.actorInfo == null || a.actorInfo.IsDead() || a.AIActorAIVisual == null)
                {
                    continue;
                }
                if (onlyNearOrTargetingOwner && changedOwner != null)
                {
                    if (a == changedOwner)
                    {
                        continue;
                    }
                    bool targetingChanged = (a.AIActorAIVisual.GetTarget() == changedOwner) || (a.curAim == changedOwner);
                    if (!targetingChanged)
                    {
                        int maxVis = a.AIActorAIVisual.m_VisualRangeMax;
                        if (maxVis < a.AIActorAIVisual.m_VisualRange) maxVis = a.AIActorAIVisual.m_VisualRange;
                        if (maxVis < 160000) maxVis = 160000;
                        if (GetCenterDistanceD4(a, changedOwner) > maxVis)
                        {
                            continue;
                        }
                    }
                }
                a.AIActorAIVisual.UpdateVision();
            }
        }

        public static bool ShouldSkipNonLocalSetTargetVisual(BattleActor controlActor)
        {
            return WemobaLanSession.IsOnlineGame && controlActor != null && !BattleUitls.isPlayer(controlActor);
        }

        public static bool InterceptOnlineRemoteSetTarget(BattleActor controlActor, ActorInfo targetActor, bool bLock)
        {
            if (!WemobaLanSession.IsOnlineGame || controlActor == null)
            {
                return false;
            }
            if (BattleUitls.isPlayer(controlActor))
            {
                // Local controlled hero runs full native SetTarget (halo + highlight + top target HUD)
                return false;
            }

            // Remote human or bot: update ONLY deterministic logic fields (curAim / LastSelAim / LockTarget),
            // without polluting local static ClickSelectedActor, ground red ring halo, highlight, or SelectTarget HUD!
            if (targetActor != null && BattleUitls.IsArenaMode())
            {
                return true;
            }
            if (targetActor != null && targetActor.battleActor == null)
            {
                return true;
            }
            if (controlActor.actorInfo != null && controlActor.actorInfo.IsDead() && targetActor != null)
            {
                return true;
            }
            if (targetActor != null)
            {
                if (ShouldRejectSetTarget(controlActor, targetActor))
                {
                    return true;
                }
                BattleActor targetBa = targetActor.battleActor;
                if (targetBa == null || !targetBa.CanBeSelect(controlActor))
                {
                    return true;
                }
                if (targetBa.BuffCtrl != null && targetBa.BuffCtrl.IsInStory())
                {
                    return true;
                }
                if (bLock && controlActor.AIActorAIVisual != null)
                {
                    controlActor.AIActorAIVisual.LockTarget(targetBa, (AILockTargetType)3, (AITargetInputType)1);
                    BattleActor locked = controlActor.AIActorAIVisual.GetTarget();
                    if (locked != null)
                    {
                        targetActor = locked.actorInfo;
                    }
                }
            }

            BattleActor nextAim = (targetActor != null) ? targetActor.battleActor : null;
            if (controlActor.curAim != nextAim)
            {
                controlActor.curAim = nextAim;
                controlActor.LastSelAim = nextAim;
            }
            return true;
        }

        public static bool ShouldIgnoreNonLocalSelectTarget(ActorInfo controlActorInfo)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (controlActorInfo == null || controlActorInfo.battleActor == null)
            {
                return true;
            }
            return !BattleUitls.isPlayer(controlActorInfo.battleActor);
        }

        // =========================================================================
        // Stage B [Batch H1 + H4]: Deterministic Hero Skill / Buff / Skin Fixes
        // =========================================================================

        public static void OnPostAddNewBuffOneShot(AddNewBuffOneShotLocal effect, ActorInfo target)
        {
            WemobaHeroFixes.OnPostAddNewBuffOneShot(effect, target);
        }

        public static bool IsSkillCasterDisabledBeforeTrigger(Moba.Skill.MobaSkill skill)
        {
            return WemobaHeroFixes.IsSkillCasterDisabledBeforeTrigger(skill);
        }

        public static bool ShouldAbortSkillAfterCastingTrigger(Moba.Skill.MobaSkill skill, SkillInfoCarrier carrier)
        {
            return WemobaHeroFixes.ShouldAbortSkillAfterCastingTrigger(skill, carrier);
        }

        public static bool ShouldAbortSkillAfterCastingTriggerV2(Moba.Skill.MobaSkill skill, SkillInfoCarrier carrier, bool wasDisabledBefore)
        {
            bool abort = WemobaHeroFixes.ShouldAbortSkillAfterCastingTriggerV2(skill, carrier, wasDisabledBefore);
            // Direct and any-time casts bypass the BEV command queue.
            if (!abort && skill != null && skill.owner != null && skill.skillData != null &&
                (skill.IsDirectCast() || skill.IsHpSkill() || skill.CanCastAnyTime()))
                WemobaLanLockstepDriver.NoteAcceptedInput(skill.owner.battleActor, false);
            return abort;
        }

        public static string ResolveValidSkinBuffActionPath(string replacedPath, string defaultPath)
        {
            return WemobaHeroFixes.ResolveValidSkinBuffActionPath(replacedPath, defaultPath);
        }

        public static void OnPostLoadSkillDataPhases(Moba.Skill.MobaSkillData data)
        {
            WemobaHeroFixes.ApplySkillDataHotfixes(data);
        }

        // =========================================================================
        // Stage A Live-Probe Fix (Frame 915 pos/hp desync):
        // Move PullBuffEffect (all 6 PullMove knockback/pull/push/dash nodes) and
        // HeroTrackMove from render Update(Time.deltaTime) into logic FrameTick!
        // =========================================================================

        public static bool InterceptOnlinePullBuffUpdate(PullBuffEffect effect)
        {
            return WemobaLanSession.IsOnlineGame || WemobaHeroFixes.IsWallPush(effect);
        }

        public static void OnOnlinePullBuffFrameTick(PullBuffEffect effect, int iFrame)
        {
            if (effect == null || effect.mMoveNode == null || iFrame <= 0) return;
            if (WemobaHeroFixes.IsWallPush(effect)) { WemobaHeroFixes.TickWallPush(effect); return; }
            if (!WemobaLanSession.IsOnlineGame) return;

            if (effect.ownerBuff != null && (effect.ownerBuff.bFinished || effect.ownerBuff.bIsStoped))
            {
                return;
            }
            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            float dt = (float)iFrame / (float)fps;
            if (dt > 0f)
            {
                effect.mMoveNode.Update(dt);
            }
        }

        public static bool InterceptOnlineHeroTrackMoveGraphicUpdate(Moba.Skill.HeroTrackMove node)
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static void OnOnlineHeroTrackMoveFrameUpdate(Moba.Skill.HeroTrackMove node, long lLogicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame || node == null || node.mActor == null || node.mActor.IsInvalid)
            {
                return;
            }
            float dt = (float)lLogicDeltaTime / 10000.0f;
            if (dt <= 0f)
            {
                int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
                dt = 1.0f / (float)fps;
            }
            if (node.CheckTargetLive())
            {
                node.DoMoveUpdate(dt);
                node.DoSyncPosition(dt);
            }
            else
            {
                node.OnTargetDead();
            }
        }

        // Pick(0) is a wire command. Every peer, including classic controls, must replay it.
        public static bool TryHandleOnlinePickUnlock(Battle battle, BattleInput input)
        {
            BattleInputArgs_Pick pick = input != null ? input.args as BattleInputArgs_Pick : null;
            if (pick == null) return false;
            Moba.BattlePlayer player = battle != null && battle.PlayerManager != null ?
                battle.PlayerManager.GetPlayerById(input.playerID) : null;
            BattleActor hero = player != null ? player.GetControlledActor() : null;
            if (pick.actorID != 0)
            {
                // Pick by itself must never inherit a chase from the previous enemy.
                // A following explicit normal command will arm pursuit again.
                if (hero != null && hero.ActorType == 0 && IsHumanControlledOperationActor(hero) &&
                    battle.ActorManager != null && hero.m_AISystem != null &&
                    hero.m_AISystem.GetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_NORMALSKILL) &&
                    (WemobaLanSession.IsOnlineGame ? WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame :
                     (!IsOfflineNonPvpMode(battle) && !battle.IsAutoBattle() && !BattleUitls.IsArenaMode())))
                {
                    BattleActor selected = battle.ActorManager.GetActorById(pick.actorID);
                    if (!object.ReferenceEquals(selected, hero.curAim) && !CanBasicAttackNow(hero, selected))
                        StopBasicAttackIntent(hero);
                }
                return false;
            }
            if (!WemobaLanLockstepDriver.CanUnlock(hero)) return true;
            if (hero.m_AISystem != null)
            {
                hero.m_AISystem.SetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_NORMALSKILL, false);
                hero.m_AISystem.SetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_SEEKTARGET, false);
            }
            ClearActorAim(hero, false, true);
            if (object.ReferenceEquals(hero, BattleUitls.GetOwnerControlledActor()) &&
                !WemobaLanLockstepDriver.HasInFlightExplicitPick(_localVisualPreviewTargetId))
            {
                ApplyLocalTargetVisualPreviewOnly(hero, null);
                ClearOnlineLocalTargetSwitchCaches(true);
            }
            return true;
        }

        public static int OverridePortraitVisibility() { return WemobaWildRiftTargeting.Enabled ? 1 : -1; }
        public static void LayoutPortraits(EnemyListCtrl list) { WemobaWildRiftTargeting.Layout(list); }
        public static void DetachPortraits(EnemyListCtrl list) { WemobaWildRiftTargeting.Detach(list); }
        public static bool SkipDuplicatePortrait(EnemyListCtrl list, ActorInfo info)
        {
            return WemobaWildRiftTargeting.Enabled && WemobaWildRiftTargeting.Skip(list, info);
        }

        public static bool InterceptOnlineEnemyItemSelect(Moba.EnemyItem item)
        {
            bool portraits = WemobaWildRiftTargeting.Enabled;
            if (!portraits && !WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if ((WemobaLanSession.IsOnlineGame && WemobaLanSession.MatchEndReported) ||
                item == null || item.blood == null || item.actorInfo == null || item.actorInfo.battleActor == null)
            {
                return true;
            }
            BattleActor target = item.actorInfo.battleActor;
            if (target.IsInvalid || !item.CanbeSelect())
            {
                return true;
            }
            BattleActor myActor = BattleUitls.GetOwnerControlledActor();
            if (myActor == null || myActor.IsInvalid || myActor.actorInfo == null || myActor.actorInfo.IsDead() ||
                !WemobaLanLockstepDriver.CanPick(myActor, target))
            {
                return true;
            }
            if (V.M == null)
            {
                return true;
            }
            _lastOnlinePickInputTargetId = 0;
            bool pendingSame = _localVisualPreviewTargetId == target.ActorId &&
                               WemobaLanLockstepDriver.HasInFlightExplicitPick(target.ActorId);
            bool confirmedSame = object.ReferenceEquals(myActor.curAim, target) &&
                                 !WemobaLanLockstepDriver.HasInFlightExplicitPick(_localVisualPreviewTargetId);
            bool unlock = portraits && (pendingSame || confirmedSame);
            if (unlock)
            {
                if (WemobaLanSession.IsOnlineGame)
                {
                    QueueLocalUnlock(BattleDriver.Instance, myActor, WemobaLanSession.MySlot + 1);
                    ApplyLocalTargetVisualPreviewOnly(myActor, null);
                    ClearOnlineLocalTargetSwitchCaches(true);
                }
                else
                {
                    ClearActorAim(myActor, false, true);
                }
            }
            else
            {
                V.M.CreatePickInput(target.ActorId);
            }
            return true;
        }

        private static ActorInfo ResolveEnemyItemActiveTargetInfo(BattleActor owner)
        {
            if (WemobaLanSession.IsOnlineGame && WemobaLanLockstepDriver.UnlockInFlight)
            {
                return null;
            }
            if (owner == null || owner.IsInvalid || owner.actorInfo == null || owner.actorInfo.IsDead())
            {
                return null;
            }
            if (WemobaLanSession.IsOnlineGame &&
                _localVisualPreviewTargetId > 0 &&
                WemobaLanLockstepDriver.HasInFlightExplicitPick(_localVisualPreviewTargetId))
            {
                Battle battle = (owner.OwnerBattle != null) ? owner.OwnerBattle : BattleUitls.CurrentBattle;
                BattleActor preview = FindBattleActorByIdInBattle(battle, _localVisualPreviewTargetId);
                if (preview != null && !preview.IsInvalid && preview.actorInfo != null && !preview.actorInfo.IsDead())
                {
                    return preview.actorInfo;
                }
            }
            if (owner.curAim != null && !owner.curAim.IsInvalid && owner.curAim.actorInfo != null && !owner.curAim.actorInfo.IsDead())
            {
                return owner.curAim.actorInfo;
            }
            return null;
        }

        private static readonly Camera[] _uiCameras = new Camera[32];

        internal static Camera UiCameraForLayer(int layer)
        {
            Camera cam = _uiCameras[layer];
            if (cam == null || !cam.enabled || !cam.gameObject.activeInHierarchy || (cam.cullingMask & (1 << layer)) == 0)
                _uiCameras[layer] = cam = NGUITools.FindCameraForLayer(layer);
            return cam;
        }

        public static void OnPreEnemyItemLateUpdate(Moba.EnemyItem item)
        {
            if (item == null || item.actorInfo == null)
            {
                return;
            }
            try
            {
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                ActorInfo activeInfo = ResolveEnemyItemActiveTargetInfo(owner);
                bool shouldSelect = (activeInfo != null && item.actorInfo == activeInfo);
                if (WemobaWildRiftTargeting.Enabled)
                {
                    if (shouldSelect && !item.CanbeSelect())
                    {
                        activeInfo = null;
                        shouldSelect = false;
                    }
                    // Keep root scale at 1.0 so portrait BoxCollider never shifts/expands on select; use highlight child only.
                    if (item.transform.localScale != Vector3.one) item.transform.localScale = Vector3.one;
                    if (item.highlight != null && item.highlight.enabled != shouldSelect) item.highlight.enabled = shouldSelect;
                }
                if (item.bSelected != shouldSelect)
                {
                    bool canSafelyCallNative =
                        item.actorInfo.behavior == null ||
                        (item.actorInfo.behavior.actorMovement != null &&
                         item.actorInfo.behavior.actorMovement.ActorEff != null);
                    if (canSafelyCallNative)
                    {
                        item.TargetChanged(activeInfo);
                    }
                    else
                    {
                        // Safe fallback when ActorEff/actorMovement is temporarily null during respawn/reborn/morph:
                        // update selection visuals without throwing NRE before RefreshStatus()!
                        item.targetSpineTrans = null;
                        item.bSelected = shouldSelect;
                        if (item.highlight != null && item.highlight.enabled != shouldSelect) item.highlight.enabled = shouldSelect;
                        if (item.Mode == 0)
                        {
                            if (item.dir != null) item.dir.enabled = shouldSelect;
                            if (item.icon != null && !item.icon.enabled && shouldSelect) item.icon.enabled = true;
                            if (item.line != null) item.line.enabled = shouldSelect;
                        }
                    }
                }
            }
            catch
            {
                // Never allow visual sync to abort EnemyItem.LateUpdate() before RefreshStatus()!
            }
        }

        public static bool InterceptEnemyItemUpdateLinkTarget(Moba.EnemyItem item)
        {
            if (item == null)
            {
                return true;
            }
            if (item.Mode != 0)
            {
                return true;
            }
            if (WemobaWildRiftTargeting.Enabled && !item.CanbeSelect())
            {
                item.DisableLinkTarget();
                return true;
            }
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            ActorInfo activeInfo = ResolveEnemyItemActiveTargetInfo(owner);
            BattleActor itemTarget = (item.actorInfo != null) ? item.actorInfo.battleActor : null;

            bool lost = (owner == null || owner.IsInvalid || activeInfo == null ||
                         itemTarget == null || itemTarget.IsInvalid ||
                         item.actorInfo != activeInfo ||
                         itemTarget.actorInfo == null || itemTarget.actorInfo.IsDead());
            if (!lost && itemTarget.m_HideController != null &&
                itemTarget.m_HideController.GetHideState(owner) == HiddinState.Hiddin)
            {
                lost = true;
            }
            if (lost)
            {
                item.DisableLinkTarget();
                return true;
            }

            item.EnableLinkTarget();

            Transform anchor = item.targetSpineTrans;
            bool fallbackToRoot = false;
            if (anchor == null)
            {
                if (item.actorInfo.behavior != null &&
                    item.actorInfo.behavior.actorMovement != null &&
                    item.actorInfo.behavior.actorMovement.ActorEff != null)
                {
                    anchor = item.actorInfo.behavior.actorMovement.ActorEff.GetAnchor("e_spine[pos]");
                }
                if (anchor != null)
                {
                    item.targetSpineTrans = anchor;
                }
                else if (item.actorInfo.sceneObj != null)
                {
                    anchor = item.actorInfo.sceneObj.transform;
                    fallbackToRoot = true;
                }
            }

            Camera mainCam = WemobaEffectSanitizer.FrameBattleCamera();
            Camera uiCam = UiCameraForLayer(item.gameObject.layer);
            if (uiCam == null) uiCam = UICamera.currentCamera;
            if (uiCam == null) uiCam = UICamera.mainCamera;

            if (mainCam == null || uiCam == null || anchor == null || item.cachedTransform == null)
            {
                return true;
            }

            Vector3 worldPos = fallbackToRoot ? (anchor.position + new Vector3(0f, 1.0f, 0f)) : anchor.position;
            Vector3 vp = mainCam.WorldToViewportPoint(worldPos);
            if (vp.z <= 0.01f)
            {
                item.DisableLinkTarget();
                return true;
            }

            Vector3 endPos = uiCam.ViewportToScreenPoint(vp);
            Vector3 startPos = uiCam.WorldToScreenPoint(item.cachedTransform.position);
            Vector3 toDir = endPos - startPos;
            toDir.z = 0f;
            float mag = toDir.magnitude;
            if (mag <= 45f)
            {
                if (item.line != null && item.line.enabled)
                {
                    item.line.enabled = false;
                }
                return true;
            }

            if (item.line != null)
            {
                if (!item.line.enabled)
                {
                    item.line.enabled = true;
                }
                Rect uv = item.line.uvRect;
                uv.width = mag * (1f / 12f);
                item.line.uvRect = uv;
                float rootScale = (UIKeepScale.RootScale > 0.05f)
                    ? UIKeepScale.RootScale
                    : ((Screen.height > 0) ? (720f / (float)Screen.height) : 1f);
                int dimW = Mathf.RoundToInt((mag - 45f) * rootScale);
                if (dimW < 4) dimW = 4;
                item.line.SetDimensions(dimW, item.line.height);
            }
            if (item.dir != null)
            {
                toDir.Normalize();
                item.dir.cachedTransform.localRotation = Quaternion.FromToRotation(Vector3.up, toDir);
            }
            return true;
        }

        // ---------------- Pure Integer CORDIC Trig & v7 Determinism / Steering / Hold-Attack Hooks ----------------

        private static readonly int[] CordicAtanDegD4 = new int[]
        {
            450000, 265651, 140362, 71250, 35763, 17899, 8952, 4476,
            2238, 1119, 560, 280, 140, 70, 35, 17
        };

        private static int CordicAtan2DegD4(long y, long x)
        {
            if (x == 0L && y == 0L) return 0;
            long cx = x << 10;
            long cy = y << 10;
            int angle = 0;
            if (cx < 0L)
            {
                if (cy >= 0L)
                {
                    long nx = cy;
                    cy = -cx;
                    cx = nx;
                    angle = 900000;
                }
                else
                {
                    long nx = -cy;
                    cy = cx;
                    cx = nx;
                    angle = -900000;
                }
            }
            for (int i = 0; i < 16; i++)
            {
                long dx = cy >> i;
                long dy = cx >> i;
                if (cy >= 0L)
                {
                    cx += dx;
                    cy -= dy;
                    angle += CordicAtanDegD4[i];
                }
                else
                {
                    cx -= dx;
                    cy += dy;
                    angle -= CordicAtanDegD4[i];
                }
            }
            return angle;
        }

        private static void CordicSinCosD4(int angleDegD4, out int sinD4, out int cosD4)
        {
            int a = angleDegD4 % 3600000;
            if (a > 1800000) a -= 3600000;
            else if (a < -1800000) a += 3600000;

            int sign = 1;
            if (a > 900000)
            {
                a = 1800000 - a;
                sign = -1;
            }
            else if (a < -900000)
            {
                a = -1800000 - a;
                sign = -1;
            }

            long cx = 607253L; // (1 / 1.646760258) * 1,000,000
            long cy = 0L;
            int z = a;
            for (int i = 0; i < 16; i++)
            {
                long dx = cy >> i;
                long dy = cx >> i;
                if (z >= 0)
                {
                    cx -= dx;
                    cy += dy;
                    z -= CordicAtanDegD4[i];
                }
                else
                {
                    cx += dx;
                    cy -= dy;
                    z += CordicAtanDegD4[i];
                }
            }
            cosD4 = (int)(((cx * (long)sign) + (cx * (long)sign >= 0L ? 50L : -50L)) / 100L);
            sinD4 = (int)((cy + (cy >= 0L ? 50L : -50L)) / 100L);
        }

        public static uint GetOnlineDeterministicServerTimeUInt()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return MAMI.ServerTime.CurrentTime;
            }
            int fps = (DecimalMath.iFramesPerSecond > 0) ? DecimalMath.iFramesPerSecond : 15;
            int frames = WemobaLanLockstepDriver.ExecutedAuthoritativeFrames;
            if (frames < 0) frames = 0;
            return 1000u + (uint)(frames / fps);
        }

        public static bool ShouldUseSymmetricHpSkillThreshold()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static bool ShouldForceSymmetricStoneAttr(ActorInfo actorInfo)
        {
            return WemobaLanSession.IsOnlineGame &&
                   actorInfo != null &&
                   actorInfo.battleActor != null &&
                   actorInfo.battleActor.ActorType == 0;
        }

        public static bool ShouldBypassLocalAimTargetUsedCheck()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static bool ShouldForceSymmetricActorSetTarget()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static bool ShouldSkipOnlineRockerGraphicUpdate()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static void OnOnlineRockerProcessFrameUpdate(Moba.Skill.RockerProcess rp, long lLogicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame || rp == null || rp.mActor == null || rp.mActor.IsInvalid)
            {
                return;
            }
            ActorInfo ai = rp.mActor.actorInfo;
            if (ai == null || ai.Transform == null)
            {
                return;
            }

            bool isTurning = rp.bTurning;
            Vector3 rawTarget = rp.mTargetPos;
            if (rp.mCmdProxy != null)
            {
                if (rp.mCmdProxy.mLocal != null && rp.mCmdProxy.mLocal.bTurning)
                {
                    isTurning = true;
                    rawTarget = rp.mCmdProxy.mLocal.mTargetPos;
                }
                else if (rp.mCmdProxy.mSelf != null && rp.mCmdProxy.mSelf.bTurning)
                {
                    isTurning = true;
                    rawTarget = rp.mCmdProxy.mSelf.mTargetPos;
                }
            }
            if (!isTurning)
            {
                return;
            }

            LogicVector3 p0 = ai.Transform.position;
            LogicVector3 p1 = LogicVector3.FromFloat(rawTarget);
            long dx = (long)p1.x - (long)p0.x;
            long dz = (long)p1.z - (long)p0.z;
            if (dx == 0L && dz == 0L)
            {
                return;
            }
            long wantLen = ISqrt64Hooks(dx * dx + dz * dz);
            if (wantLen <= 0L)
            {
                return;
            }
            int wantX = (int)((dx * 10000L) / wantLen);
            int wantZ = (int)((dz * 10000L) / wantLen);

            long effDtD4 = (lLogicDeltaTime > 0L) ? lLogicDeltaTime : 666L;
            long turnRateD4 = (long)DecimalMath.FloatD3ToIntD4(rp.mTurnSpeed);
            long tD4 = (turnRateD4 * effDtD4) / 10000L;

            LogicVector3 curFace = ai.Transform.faceToD4;
            long curLen = ISqrt64Hooks((long)curFace.x * (long)curFace.x + (long)curFace.z * (long)curFace.z);
            LogicVector3 nextFace;
            if (curLen <= 0L || turnRateD4 <= 0L || tD4 >= 10000L)
            {
                nextFace = new LogicVector3(wantX, 0, wantZ);
            }
            else
            {
                int curAng = CordicAtan2DegD4((long)curFace.x, (long)curFace.z);
                int wantAng = CordicAtan2DegD4((long)wantX, (long)wantZ);
                int deltaAng = wantAng - curAng;
                while (deltaAng > 1800000) deltaAng -= 3600000;
                while (deltaAng < -1800000) deltaAng += 3600000;
                int stepAng = (int)(((long)deltaAng * tD4) / 10000L);
                int newAng = curAng + stepAng;
                int fx;
                int fz;
                CordicSinCosD4(newAng, out fx, out fz);
                long nLen = ISqrt64Hooks((long)fx * (long)fx + (long)fz * (long)fz);
                if (nLen > 0L)
                {
                    nextFace = new LogicVector3((int)(((long)fx * 10000L) / nLen), 0, (int)(((long)fz * 10000L) / nLen));
                }
                else
                {
                    nextFace = new LogicVector3(wantX, 0, wantZ);
                }
            }

            ai.Transform.faceToD4 = nextFace;
            if (ai.behavior != null && ai.behavior.actorMovement != null)
            {
                Transform tr = ai.behavior.actorMovement.GetTrans();
                if (tr != null)
                {
                    Vector3 fwd = nextFace.ToFloat();
                    if (fwd.sqrMagnitude > 0.0001f)
                    {
                        tr.forward = fwd;
                    }
                }
            }
        }

        private static bool IsActorCastingNonNormalSkill(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.behavior == null)
            {
                return false;
            }
            List<Moba.Skill.MobaSkill> skills = actor.actorInfo.behavior.mobaSkills;
            if (skills == null)
            {
                return false;
            }
            for (int i = 0; i < skills.Count; i++)
            {
                Moba.Skill.MobaSkill sk = skills[i];
                if (sk != null && !sk.IsNormalSkill() && sk.IsPlaying())
                {
                    return true;
                }
            }
            return false;
        }

        public static void ClearHoldNormalAttackState()
        {
            if (WemobaWildRiftTargeting.Cancel() && _holdingNormalPad != null)
            {
                _holdingNormalPad.GestureIndex = -1;
                if (V.M != null) V.M.HideNormalRadias();
            }
            _normalFinger = null;
            _normalPulseSent = false;
            _nextHoldNormalAttackTime = 0f;
            _holdingNormalPad = null;
        }

        private static bool IsUiInterfaceActiveInHierarchy(UIManager uiMgr, string name)
        {
            if (uiMgr == null || string.IsNullOrEmpty(name))
            {
                return false;
            }
            GameObject go = uiMgr.GetInterface(name);
            return go != null && go.activeInHierarchy;
        }

        private static bool IsBattleModalWindowOpenForHoldAttack()
        {
            if (UICamera.inputHasFocus)
            {
                return true;
            }
            if (CoreEntry.gameContext != null &&
                CoreEntry.gameContext.chatMgr != null &&
                CoreEntry.gameContext.chatMgr.isOpenChatPanel)
            {
                return true;
            }
            UIManager uiMgr = UIManager.Instance;
            if (uiMgr == null)
            {
                return false;
            }
            return IsUiInterfaceActiveInHierarchy(uiMgr, "ShopingamePanel") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "TZShopPanel") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "ShopPanelDialog") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "ShopBuyTip") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "ShopSellPanel") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "BattleChat") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "ChatPanel") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "pvpSetUp") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "SystemSetting") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "JoystickSettings") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "FastChatSetting") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "KillDamageStatics") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "Surrender") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "TuoguanVote") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "MessageBox") ||
                   IsUiInterfaceActiveInHierarchy(uiMgr, "ResultFrame");
        }

        // Called only on the native main attack pad path (not the two selector buttons).
        public static void BeginNormalFinger(UpDownLock pad, FingerEvent e)
        {
            if (e == null || e.Finger == null || pad == null || pad.area == null) return;
            if (WemobaSkillCancelFix.OwnsSkillFinger(e.Finger.Index))
            {
                pad.GestureIndex = -1;
                return;
            }
            if (_normalFinger != null && _normalFinger.IsDown)
            {
                pad.GestureIndex = _normalFinger.Index;
                return;
            }
            ClearHoldNormalAttackState();
            _normalFinger = e.Finger;
            _holdingNormalPad = pad;
            WemobaWildRiftTargeting.Begin(e.Finger);
            // Snappier initial hold window in Wild Rift drag mode; keep 125ms in classic mode for native up/down swipe.
            _nextHoldNormalAttackTime = Time.realtimeSinceStartup + (WemobaWildRiftTargeting.Tracking ? 0.090f : 0.125f);
        }

        private static void CommitDraggedTarget(BattleActor owner, BattleActor target)
        {
            if (owner == null || target == null || V.M == null) return;
            bool attack = CanBasicAttackNow(owner, target) &&
                          !IsActorCastingNonNormalSkill(owner) &&
                          (owner.m_BuffCtrlEffect == null || !owner.m_BuffCtrlEffect.IsNoNormalAttInDebuff());

            if (!WemobaLanSession.IsOnlineGame)
            {
                if (!attack && !object.ReferenceEquals(owner.curAim, target) && !IsActorCastingNonNormalSkill(owner))
                    StopBasicAttackIntent(owner);
                BattleActorPicker.SetTarget(owner, target.actorInfo, true);
                if (attack && object.ReferenceEquals(owner.curAim, target))
                {
                    V.M.CreateLockInput(BattleInputArgs_Lock.LockType.LockAny);
                }
                return;
            }

            BattleDriver driver = BattleDriver.Instance;
            if (driver == null || driver.CurrentInputCollection == null || WemobaLanSession.MatchEndReported) return;

            int pid = WemobaLanSession.MySlot + 1;
            int frame = driver.GetCurrentFrame();
            float now = Time.realtimeSinceStartup;

            _explicitUserLockedTargetId = target.ActorId;
            _lastRequestedOnlineLockTargetId = target.ActorId;
            _lastRequestedOnlineLockTime = now;
            ApplyLocalTargetVisualPreviewOnly(owner, target.actorInfo);

            BattleInputArgs_Pick args = new BattleInputArgs_Pick();
            args.Init(target.ActorId);
            BattleInput pick = new BattleInput();
            pick.Init(7, frame, pid, args);
            driver.CurrentInputCollection.Append(pick);

            if (attack && owner.behavior != null)
            {
                int normalId = owner.behavior.GetNormalSkillID();
                if (normalId > 0)
                {
                    BattleInput normal = V.M.CreateSkillInput(normalId, false, LogicVector3.Zero(), LogicVector3.Zero(), frame);
                    if (normal != null) driver.CurrentInputCollection.Append(normal);
                }
            }
            driver.ControllerFramTick();
        }

        public static bool FinishAttackDrag(UpDownLock pad, FingerEvent e)
        {
            if (!WemobaWildRiftTargeting.Tracking || e == null || e.Finger == null ||
                _normalFinger == null || e.Finger.Index != _normalFinger.Index || pad != _holdingNormalPad) return false;
            try
            {
                if (WemobaSkillCancelFix.OwnsSkillFinger(e.Finger.Index)) return true;
                Battle battle = BattleUitls.CurrentBattle;
                if (!pad.enable || !pad.visible || pad.area == null || !pad.area.activeInHierarchy ||
                    V.M == null || V.M.IsDisableLock() || IsBattleModalWindowOpenForHoldAttack() ||
                    battle == null || battle.CheckRunningComplete() || !WemobaWildRiftTargeting.Enabled ||
                    (WemobaLanSession.IsOnlineGame && WemobaLanSession.MatchEndReported)) return true;
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (!WemobaLanLockstepDriver.CanUnlock(owner)) return true;
                if (!WemobaWildRiftTargeting.Aim(e.Position, false))
                {
                    if (!_normalPulseSent) V.M.UpdownLock(UpDownLock.InteractionType.None);
                }
                else if (!WemobaWildRiftTargeting.Cancelled)
                {
                    BattleActor target = WemobaWildRiftTargeting.Candidate;
                    if (target != null && WemobaLanLockstepDriver.CanPick(owner, target))
                    {
                        _lastOnlinePickInputTargetId = 0;
                        CommitDraggedTarget(owner, target);
                    }
                }
                return true;
            }
            finally { ClearHoldNormalAttackState(); }
        }

        public static void EndNormalFinger(FingerEvent e)
        {
            if (_normalFinger != null && e != null && e.Finger != null && e.Finger.Index == _normalFinger.Index)
                ClearHoldNormalAttackState();
        }

        public static void ReleaseNormalFinger(Mediator mediator, UpDownLock.InteractionType type, FingerEvent e)
        {
            if (_normalFinger == null || e == null || e.Finger == null || e.Finger.Index != _normalFinger.Index) return;
            bool repeated = type == UpDownLock.InteractionType.None && _normalPulseSent;
            ClearHoldNormalAttackState();
            if (!repeated && !IsBattleModalWindowOpenForHoldAttack()) mediator.UpdownLock(type);
        }

        public static void TickHoldNormalAttack()
        {
            if (_normalFinger == null) return;
            if (WemobaSkillCancelFix.OwnsSkillFinger(_normalFinger.Index))
            {
                ClearHoldNormalAttackState();
                return;
            }
            Battle battle = BattleUitls.CurrentBattle;
            BattleActor actor = BattleUitls.GetOwnerControlledActor();
            if (!_normalFinger.IsDown || _holdingNormalPad == null || !_holdingNormalPad.enable || !_holdingNormalPad.visible ||
                _holdingNormalPad.area == null || !_holdingNormalPad.area.activeInHierarchy ||
                IsBattleModalWindowOpenForHoldAttack() || battle == null || battle.CheckRunningComplete() ||
                (WemobaLanSession.IsOnlineGame && WemobaLanSession.MatchEndReported) || V.M == null || V.M.IsDisableLock() ||
                actor == null || actor.IsInvalid || actor.actorInfo == null || actor.actorInfo.IsDead())
            {
                ClearHoldNormalAttackState();
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (WemobaWildRiftTargeting.Tracking && WemobaWildRiftTargeting.Aim(_normalFinger.Position, true)) return;
            if (WemobaWildRiftTargeting.Dragging || WemobaLanLockstepDriver.UnlockInFlight) return;
            if (now < _nextHoldNormalAttackTime || actor.behavior == null || IsActorCastingNonNormalSkill(actor)) return;
            if (!WemobaWildRiftTargeting.Tracking && !_normalPulseSent && SkillHandlerMgr.Instance != null && !SkillHandlerMgr.Instance.isAutoCast &&
                (!SkillHandlerMgr.Instance.isBtnSwitch || SkillHandlerMgr.Instance.btnSwitchStyle == 1) &&
                Math.Abs(_normalFinger.Position.y - _normalFinger.StartPosition.y) >= Math.Max(10f, _holdingNormalPad.swipeTolerance))
                return;
            if (actor.mTomatoMgr != null && !actor.mTomatoMgr.CanAISwitchTarget()) return;
            if (actor.m_BuffCtrlEffect != null && actor.m_BuffCtrlEffect.IsNoNormalAttInDebuff()) return;
            Moba.Skill.MobaSkill normal = actor.behavior.FindSkillById(actor.behavior.GetNormalSkillID());
            if (normal == null || normal.IsPlaying() || normal.iRestCoolDownFrames > 1) return;
            _nextHoldNormalAttackTime = now + 0.070f;
            _normalPulseSent = true;
            V.M.CreateLockInput(BattleInputArgs_Lock.LockType.LockAny);
        }

        public static bool InterceptOnlineAdjustSkillDirMove(SkillHandlerArg arg)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (WemobaLanSession.MatchEndReported || arg == null || arg.extraArg == 1)
            {
                return true;
            }
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null || owner.IsInvalid)
            {
                return true;
            }
            float now = Time.realtimeSinceStartup;
            if (now >= _lastOnlineAdjustSkillDirMoveTime && (now - _lastOnlineAdjustSkillDirMoveTime) < 0.06f)
            {
                return true;
            }
            _lastOnlineAdjustSkillDirMoveTime = now;
            LogicVector3 posD4 = LogicVector3.FromFloat(arg.worldPos);
            WemobaLanSession.QueueExtCommand(ExtCmdId.ADJUST_SKILL_DIR, posD4.x, posD4.z, 1);
            return true;
        }

        public static bool InterceptOnlineAdjustSkillDirPressUp(SkillHandlerArg arg)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            _lastOnlineAdjustSkillDirMoveTime = -10f;
            if (WemobaLanSession.MatchEndReported)
            {
                return true;
            }
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null || owner.IsInvalid)
            {
                return true;
            }
            LogicVector3 posD4 = (arg != null) ? LogicVector3.FromFloat(arg.worldPos) : LogicVector3.zero;
            WemobaLanSession.QueueExtCommand(ExtCmdId.ADJUST_SKILL_DIR, posD4.x, posD4.z, 0);
            return true;
        }

        public static void ApplyOnlineAdjustSkillDirCommand(BattleActor actor, int posXD4, int posZD4, int moveType)
        {
            if (actor == null || actor.IsInvalid || actor.mSkillMsg == null)
            {
                return;
            }
            Moba.Skill.SkillMsgMgr.MsgParamEasyJock param = new Moba.Skill.SkillMsgMgr.MsgParamEasyJock();
            param.mType = (moveType != 0) ? 1 : 0;
            param.JockType = 1;
            param.param1 = 0;
            param.mTargetPos = new LogicVector3(posXD4, 0, posZD4).ToFloat();
            actor.mSkillMsg.TriggerMessage("EasyJockMessage", param);
        }

        public static bool InterceptNonLocalSetJoystickParamNode(Moba.Skill.SetJoystickParamNode node, Moba.Skill.SkillFlow flow)
        {
            if (!WemobaLanSession.IsOnlineGame || node == null)
            {
                return false;
            }
            BattleActor caster = (flow != null && flow.actor != null) ? flow.actor.battleActor : null;
            if (caster != null && BattleUitls.isPlayer(caster))
            {
                return false;
            }
            try
            {
                node.SetFinished();
                if (node.output != null)
                {
                    node.output.Go(node, null);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] InterceptNonLocalSetJoystickParamNode warning: " + ex.Message);
            }
            return true;
        }

        // v7.1 Root Fix: Room 165641 Frame 960 BattleHero::GetRecoverTime() -> GetPVCRecoverTime() team-asymmetric respawn duration
        // Vanilla PVCMobaBattle runs with IsOnlineBattle()==false, routing BattleHero::GetRecoverTime() to GetPVCRecoverTime(),
        // which checks `if (CoreEntry.gameContext.battleTeamType != this.Team.m_TeamType) goto IL_0233;` and skips BaseConfig(153/154/155)
        // (6.0s = 90 frames on 1913 lv=1) for non-local-team heroes, leaving them on raw default 12.5s = 188 frames!
        // Route online GetRecoverTime() to 100% team-symmetric GetPVPRecoverTime() with 15Hz authoritative ElapsedSec pre-synced.
        public static long TryGetOnlineHeroRecoverTime(BattleHero hero)
        {
            if (!WemobaLanSession.IsOnlineGame || hero == null)
            {
                return -1L;
            }
            Battle battle = hero.OwnerBattle;
            if (battle != null)
            {
                PreSyncOnlineBattleTimerElapsedSec(battle, WemobaLanLockstepDriver.ExecutedAuthoritativeFrames);
            }
            long dur = hero.GetPVPRecoverTime();
            return (dur >= 0L) ? dur : 0L;
        }

        public static float GetOnlineDeterministicRealtimeSeconds()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return Time.realtimeSinceStartup;
            }
            return GetOnlineDeterministicBattleTimeSeconds();
        }

        private static void StopBasicAttackIntent(BattleActor owner)
        {
            if (owner == null || owner.m_AISystem == null) return;
            AISystem ai = owner.m_AISystem;
            AICmdSystem commands = ai.GetAICmdSystem();
            CmdCastSkillParam cast = ai.GetBevCmdCastSkillParam();
            bool normalCommand = cast != null && cast.mobaSkill != null && cast.mobaSkill.IsNormalSkill();
            bool activeOtherSkill = commands != null && cast != null && cast.mobaSkill != null &&
                                    !cast.mobaSkill.IsNormalSkill() &&
                                    (commands.HasCurFrameCmd(Bev_Command.BEVCMD_CASTSKILL) ||
                                     commands.HasDelayFrameCmd(Bev_Command.BEVCMD_CASTSKILL));
            ai.SetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_NORMALSKILL, false);
            if (!activeOtherSkill)
            {
                ai.SetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_SEEKTARGET, false);
            }
            if (normalCommand && commands != null)
            {
                commands.RemoveCurCmd(Bev_Command.BEVCMD_CASTSKILL);
                commands.RemoveDelayCmd(Bev_Command.BEVCMD_CASTSKILL);
            }
        }

        private static void ResetOneLifeReference(BattleActor owner, BattleActor changed)
        {
            if (owner == null || changed == null || owner.IsInvalid || owner.ActorType != 0) return;
            ActorAIVisual visual = owner.AIActorAIVisual;
            if (object.ReferenceEquals(owner, changed))
            {
                ClearActorAim(owner, true, true);
                return;
            }
            if (object.ReferenceEquals(owner.curAim, changed) ||
                (owner.curAim == null &&
                 (object.ReferenceEquals(owner.LastSelAim, changed) ||
                  (visual != null && object.ReferenceEquals(visual.GetTarget(), changed)))))
            {
                ClearActorAim(owner, false, true);
                return;
            }
            if (object.ReferenceEquals(owner.LastSelAim, changed))
            {
                owner.LastSelAim = owner.curAim;
            }
            if (visual != null && object.ReferenceEquals(visual.m_LastCmdTarget, changed))
            {
                visual.m_LastCmdTarget = null;
                visual.m_bTrigLockCmdTarget = false;
            }
        }

        private static void ResetAimForLifeChange(BattleActor changed)
        {
            if (changed == null || changed.OwnerBattle == null) return;
            Battle battle = changed.OwnerBattle;
            if (!WemobaLanSession.IsOnlineGame && (IsOfflineNonPvpMode(battle) || BattleUitls.IsArenaMode()))
            {
                return;
            }
            if (WemobaLanSession.IsOnlineGame && !WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame)
            {
                return;
            }

            if (WemobaLanSession.IsOnlineGame)
            {
                WemobaLanLockstepDriver.MarkLifeBoundary(changed.ActorId);
                ClearTeamAimOnActorDead(battle.BlueTeam, changed);
                ClearTeamAimOnActorDead(battle.RedTeam, changed);
            }
            else
            {
                BattleActor local = BattleUitls.GetOwnerControlledActor();
                if (local != null && !local.IsInvalid)
                {
                    ResetOneLifeReference(local, changed);
                }
            }

            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (object.ReferenceEquals(owner, changed))
            {
                ClearHoldNormalAttackState();
                WemobaLanLockstepDriver.CancelLocalPick(0);
                ClearOnlineLocalTargetSwitchCaches(true);
            }
            else if (owner != null &&
                     (_explicitUserLockedTargetId == changed.ActorId ||
                      _lastRequestedOnlineLockTargetId == changed.ActorId ||
                      _localVisualPreviewTargetId == changed.ActorId))
            {
                RejectLocalPick(owner, changed.ActorId);
            }
        }

        public static bool OnOnlineActorSetDeadClearAllAims(ActorBehavior behavior)
        {
            BattleActor deadActor = (behavior != null && behavior.actorInfo != null) ? behavior.actorInfo.battleActor : null;
            if (deadActor == null)
            {
                return WemobaLanSession.IsOnlineGame;
            }
            if (!WemobaLanSession.IsOnlineGame &&
                (IsOfflineNonPvpMode(deadActor.OwnerBattle) || BattleUitls.IsArenaMode()))
            {
                return false;
            }
            ResetAimForLifeChange(deadActor);
            return true;
        }

        private static void ClearTeamAimOnActorDead(BattleTeam team, BattleActor dead)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; i++)
            {
                ResetOneLifeReference(team.Members[i], dead);
            }
        }

        public static void ClearActorAim(BattleActor hero, bool ownerDead, bool resetAll)
        {
            if (hero == null || hero.IsInvalid || hero.actorInfo == null) return;
            bool human = hero.ActorType == 0 && IsHumanControlledOperationActor(hero);
            bool canSwitch = hero.mTomatoMgr == null || hero.mTomatoMgr.CanAISwitchTarget();
            if (human && (ownerDead || canSwitch))
            {
                StopBasicAttackIntent(hero);
            }

            ActorAIVisual visual = hero.AIActorAIVisual;
            BattleActor old = hero.curAim ?? hero.LastSelAim;
            bool local = object.ReferenceEquals(hero, BattleUitls.GetOwnerControlledActor());
            if (ownerDead && local && _localVisualPreviewTargetId > 0) ApplyLocalTargetVisualPreviewOnly(hero, null);
            if (old != null)
            {
                try { BattleActorPicker.SetTarget(hero, null, false); }
                catch (Exception ex) { Debug.LogWarning("[LAN] clear target UI: " + ex.Message); }
                if (!resetAll)
                {
                    for (int i = 0; i < hero.mTargetList.Count; i++)
                    {
                        BattleActor.TargetInfo item = hero.mTargetList[i];
                        if (item != null && item.mActorInfo != null && object.ReferenceEquals(item.mActorInfo.battleActor, old))
                            item.bIsUsed = false;
                    }
                }
            }
            if (resetAll) BattleActorPicker.ResetAllUsed(hero);
            hero.curAim = null;
            hero.LastSelAim = null;
            if (visual != null)
            {
                if (ownerDead || canSwitch)
                {
                    visual.UnLockTarget();
                    visual.m_LastCmdTarget = null;
                    visual.m_bTrigLockCmdTarget = false;
                    visual.OnCheckTargetChange();
                    visual.m_LastCmdTarget = null;
                    visual.m_bTrigLockCmdTarget = false;
                }
                else if (old != null && object.ReferenceEquals(visual.m_LastCmdTarget, old))
                {
                    visual.m_LastCmdTarget = null;
                    visual.m_bTrigLockCmdTarget = false;
                }
            }
            if (!local) return;
            if (ownerDead)
            {
                ClearHoldNormalAttackState();
                WemobaLanLockstepDriver.CancelLocalPick(0);
                ClearOnlineLocalTargetSwitchCaches(true);
            }
            else if (old != null && !(resetAll && WemobaLanLockstepDriver.HasInFlightExplicitPick(old.ActorId)))
                RejectLocalPick(hero, old.ActorId);
        }

        private struct OnlineGrassZone
        {
            public int TriggerId;
            public int ShapeType; // 0 = 2D OBB, 1 = 2D Circle, 2 = 2D Horizontal Capsule
            public int CenterX;
            public int CenterZ;
            public int AxisUX;
            public int AxisUZ;
            public int AxisVX;
            public int AxisVZ;
            public int HalfExtU;
            public int HalfExtV;
            public int RadiusD4;
            public int SegAX;
            public int SegAZ;
            public int SegBX;
            public int SegBZ;
        }

        private static readonly List<OnlineGrassZone> _onlineGrassZones = new List<OnlineGrassZone>(128);
        private static bool _onlineGrassZonesScanned = false;
        private static readonly Dictionary<int, int> _onlineActorGrassRadiusCache = new Dictionary<int, int>(64);

        private static int CompareOnlineGrassZone(OnlineGrassZone a, OnlineGrassZone b)
        {
            if (a.TriggerId != b.TriggerId) return (a.TriggerId < b.TriggerId) ? -1 : 1;
            if (a.CenterX != b.CenterX) return (a.CenterX < b.CenterX) ? -1 : 1;
            if (a.CenterZ != b.CenterZ) return (a.CenterZ < b.CenterZ) ? -1 : 1;
            if (a.ShapeType != b.ShapeType) return (a.ShapeType < b.ShapeType) ? -1 : 1;
            if (a.HalfExtU != b.HalfExtU) return (a.HalfExtU < b.HalfExtU) ? -1 : 1;
            if (a.HalfExtV != b.HalfExtV) return (a.HalfExtV < b.HalfExtV) ? -1 : 1;
            if (a.RadiusD4 != b.RadiusD4) return (a.RadiusD4 < b.RadiusD4) ? -1 : 1;
            return 0;
        }

        private static void InsertOnlineGrassZoneSortedUnique(OnlineGrassZone zone)
        {
            for (int i = 0; i < _onlineGrassZones.Count; i++)
            {
                OnlineGrassZone ex = _onlineGrassZones[i];
                if (ex.TriggerId == zone.TriggerId &&
                    ex.ShapeType == zone.ShapeType &&
                    Math.Abs(ex.CenterX - zone.CenterX) <= 20 &&
                    Math.Abs(ex.CenterZ - zone.CenterZ) <= 20 &&
                    Math.Abs(ex.HalfExtU - zone.HalfExtU) <= 20 &&
                    Math.Abs(ex.HalfExtV - zone.HalfExtV) <= 20 &&
                    Math.Abs(ex.RadiusD4 - zone.RadiusD4) <= 20)
                {
                    return;
                }
            }
            int insertIdx = _onlineGrassZones.Count;
            for (int i = 0; i < _onlineGrassZones.Count; i++)
            {
                if (CompareOnlineGrassZone(zone, _onlineGrassZones[i]) < 0)
                {
                    insertIdx = i;
                    break;
                }
            }
            _onlineGrassZones.Insert(insertIdx, zone);
        }

        private static void TryAddOnlineGrassZoneFromCollider(int triggerId, Collider col)
        {
            if (col == null || triggerId <= 0 || triggerId >= 64)
            {
                return;
            }
            Transform tr = col.transform;
            if (tr == null)
            {
                return;
            }

            BoxCollider bc = col as BoxCollider;
            if (bc != null)
            {
                Vector3 localCenter = bc.center;
                Vector3 localHalf = bc.size * 0.5f;
                Vector3 wc = tr.TransformPoint(localCenter);
                Vector3 wu = tr.TransformPoint(localCenter + new Vector3(localHalf.x, 0f, 0f)) - wc;
                Vector3 wv = tr.TransformPoint(localCenter + new Vector3(0f, 0f, localHalf.z)) - wc;

                int cx = (int)Math.Round((double)wc.x * 10000.0);
                int cz = (int)Math.Round((double)wc.z * 10000.0);
                long ux = (long)Math.Round((double)wu.x * 10000.0);
                long uz = (long)Math.Round((double)wu.z * 10000.0);
                long vx = (long)Math.Round((double)wv.x * 10000.0);
                long vz = (long)Math.Round((double)wv.z * 10000.0);

                long lenU = ISqrt64Hooks(ux * ux + uz * uz);
                long lenV = ISqrt64Hooks(vx * vx + vz * vz);
                if (lenU <= 0L && lenV <= 0L)
                {
                    return;
                }
                int axisUX;
                int axisUZ;
                if (lenU > 0L)
                {
                    axisUX = (int)((ux * 10000L) / lenU);
                    axisUZ = (int)((uz * 10000L) / lenU);
                }
                else
                {
                    int rawVX = (int)((vx * 10000L) / lenV);
                    int rawVZ = (int)((vz * 10000L) / lenV);
                    axisUX = rawVZ;
                    axisUZ = -rawVX;
                }
                int axisVX = -axisUZ;
                int axisVZ = axisUX;

                int halfU = (int)lenU;
                long projV = Math.Abs((vx * (long)axisVX + vz * (long)axisVZ) / 10000L);
                int halfV = (int)((projV > lenV) ? projV : lenV);
                if (halfU < 100) halfU = 100;
                if (halfV < 100) halfV = 100;

                OnlineGrassZone z = default(OnlineGrassZone);
                z.TriggerId = triggerId;
                z.ShapeType = 0;
                z.CenterX = cx;
                z.CenterZ = cz;
                z.AxisUX = axisUX;
                z.AxisUZ = axisUZ;
                z.AxisVX = axisVX;
                z.AxisVZ = axisVZ;
                z.HalfExtU = halfU;
                z.HalfExtV = halfV;
                InsertOnlineGrassZoneSortedUnique(z);
                return;
            }

            if ((col is SphereCollider) || (col is CapsuleCollider))
            {
                Bounds b = col.bounds;
                float ex = Mathf.Abs(b.extents.x);
                float ez = Mathf.Abs(b.extents.z);
                int cx = (int)Math.Round((double)b.center.x * 10000.0);
                int cz = (int)Math.Round((double)b.center.z * 10000.0);
                if ((col is SphereCollider) || Mathf.Abs(ex - ez) <= 0.05f)
                {
                    int radD4 = (int)Math.Round((double)((ex >= ez) ? ex : ez) * 10000.0);
                    if (radD4 <= 0) return;
                    OnlineGrassZone z = default(OnlineGrassZone);
                    z.TriggerId = triggerId;
                    z.ShapeType = 1;
                    z.CenterX = cx;
                    z.CenterZ = cz;
                    z.RadiusD4 = radD4;
                    InsertOnlineGrassZoneSortedUnique(z);
                    return;
                }
                float minExt = (ex < ez) ? ex : ez;
                float maxExt = (ex >= ez) ? ex : ez;
                int capRadD4 = (int)Math.Round((double)minExt * 10000.0);
                int halfSegD4 = (int)Math.Round((double)(maxExt - minExt) * 10000.0);
                if (capRadD4 <= 0) return;
                OnlineGrassZone zc = default(OnlineGrassZone);
                zc.TriggerId = triggerId;
                zc.ShapeType = 2;
                zc.CenterX = cx;
                zc.CenterZ = cz;
                zc.RadiusD4 = capRadD4;
                if (ex >= ez)
                {
                    zc.SegAX = cx - halfSegD4;
                    zc.SegAZ = cz;
                    zc.SegBX = cx + halfSegD4;
                    zc.SegBZ = cz;
                }
                else
                {
                    zc.SegAX = cx;
                    zc.SegAZ = cz - halfSegD4;
                    zc.SegBX = cx;
                    zc.SegBZ = cz + halfSegD4;
                }
                InsertOnlineGrassZoneSortedUnique(zc);
            }
        }

        public static void RegisterOnlineGrassTrigger(GrassTriggerObj trigger)
        {
            if (trigger == null || trigger.mTriggerId <= 0 || trigger.mTriggerId >= 64)
            {
                return;
            }
            try
            {
                Component[] cols = trigger.GetComponents(typeof(Collider));
                if (cols != null && cols.Length > 0)
                {
                    for (int i = 0; i < cols.Length; i++)
                    {
                        Collider c = cols[i] as Collider;
                        if (c != null)
                        {
                            TryAddOnlineGrassZoneFromCollider(trigger.mTriggerId, c);
                        }
                    }
                }
                else
                {
                    Collider single = trigger.GetComponent(typeof(Collider)) as Collider;
                    if (single != null)
                    {
                        TryAddOnlineGrassZoneFromCollider(trigger.mTriggerId, single);
                    }
                }
            }
            catch
            {
            }
        }

        public static void EnsureOnlineGrassZonesScanned()
        {
            if (_onlineGrassZonesScanned)
            {
                return;
            }
            try
            {
                UnityEngine.Object[] objs = UnityEngine.Object.FindObjectsOfType(typeof(GrassTriggerObj));
                if (objs != null && objs.Length > 0)
                {
                    for (int i = 0; i < objs.Length; i++)
                    {
                        GrassTriggerObj gt = objs[i] as GrassTriggerObj;
                        if (gt != null)
                        {
                            RegisterOnlineGrassTrigger(gt);
                        }
                    }
                    if (_onlineGrassZones.Count > 0)
                    {
                        _onlineGrassZonesScanned = true;
                    }
                }
            }
            catch
            {
            }
        }

        private static int ResolveOnlineActorGrassTriggerRadiusD4(BattleActor actor)
        {
            if (actor == null || actor.IsInvalid || actor.actorInfo == null || actor.IsBuilding())
            {
                return -1;
            }
            int actorId = actor.ActorId;
            int cached;
            if (actorId > 0 && _onlineActorGrassRadiusCache.TryGetValue(actorId, out cached))
            {
                return cached;
            }

            ActorInfo ai = actor.actorInfo;
            ActorMovement move = (actor.behavior != null) ? actor.behavior.actorMovement : null;
            if (move != null && move.IsEmptyObject())
            {
                if (actorId > 0) _onlineActorGrassRadiusCache[actorId] = -1;
                return -1;
            }

            Collider col = (move != null) ? move.mCollider : null;
            if (col == null && ai.sceneObj != null)
            {
                col = ai.sceneObj.GetComponent(typeof(Collider)) as Collider;
            }
            if (col == null)
            {
                if (ai.sceneObj != null && actorId > 0)
                {
                    _onlineActorGrassRadiusCache[actorId] = -1;
                }
                return -1;
            }

            float rawRadius = 0f;
            BoxCollider bc = col as BoxCollider;
            if (bc != null)
            {
                rawRadius = 0.5f * Mathf.Max(Mathf.Abs(bc.size.x), Mathf.Abs(bc.size.z));
            }
            else
            {
                Bounds cb = col.bounds;
                Transform ctr = col.transform;
                Vector3 ls = (ctr != null) ? ctr.lossyScale : Vector3.one;
                float sx = Mathf.Abs(ls.x);
                float sz = Mathf.Abs(ls.z);
                float rx = (sx > 1e-4f) ? (Mathf.Abs(cb.extents.x) / sx) : Mathf.Abs(cb.extents.x);
                float rz = (sz > 1e-4f) ? (Mathf.Abs(cb.extents.z) / sz) : Mathf.Abs(cb.extents.z);
                rawRadius = 0.5f * (rx + rz);
            }

            int roleId = ai.iRole;
            if (Battle.IsCopy(roleId))
            {
                roleId = Battle.GetCopySrcRoleId(roleId);
            }
            int scaleD4 = 10000;
            try
            {
                int cfgScale = ActorDataBase.GetRoleModelScale(roleId);
                if (cfgScale > 0)
                {
                    scaleD4 = cfgScale;
                }
            }
            catch
            {
            }

            long rawD4 = (long)Math.Round((double)rawRadius * 1000.0) * 10L;
            int radiusD4 = (int)((rawD4 * (long)scaleD4) / 10000L);
            if (radiusD4 < 0) radiusD4 = 0;
            if (actorId > 0)
            {
                _onlineActorGrassRadiusCache[actorId] = radiusD4;
            }
            return radiusD4;
        }

        private static bool DoesActorHitOnlineGrassZone(OnlineGrassZone z, int px, int pz, int actorRadiusD4)
        {
            long rActor = (long)actorRadiusD4;
            if (z.ShapeType == 1)
            {
                long dx = (long)px - (long)z.CenterX;
                long dz = (long)pz - (long)z.CenterZ;
                long sumR = (long)z.RadiusD4 + rActor;
                return (dx * dx + dz * dz) <= (sumR * sumR);
            }
            if (z.ShapeType == 2)
            {
                long abx = (long)z.SegBX - (long)z.SegAX;
                long abz = (long)z.SegBZ - (long)z.SegAZ;
                long apx = (long)px - (long)z.SegAX;
                long apz = (long)pz - (long)z.SegAZ;
                long abLenSq = abx * abx + abz * abz;
                long closestX;
                long closestZ;
                if (abLenSq <= 0L)
                {
                    closestX = (long)z.SegAX;
                    closestZ = (long)z.SegAZ;
                }
                else
                {
                    long dot = apx * abx + apz * abz;
                    if (dot <= 0L)
                    {
                        closestX = (long)z.SegAX;
                        closestZ = (long)z.SegAZ;
                    }
                    else if (dot >= abLenSq)
                    {
                        closestX = (long)z.SegBX;
                        closestZ = (long)z.SegBZ;
                    }
                    else
                    {
                        // Keep pure 64-bit integer projection without float or overflow (coords ~ 5e6 D4 -> abLenSq ~ 1e12)
                        long tD4 = (dot * 10000L) / abLenSq;
                        closestX = (long)z.SegAX + (abx * tD4) / 10000L;
                        closestZ = (long)z.SegAZ + (abz * tD4) / 10000L;
                    }
                }
                long cdx = (long)px - closestX;
                long cdz = (long)pz - closestZ;
                long sumR = (long)z.RadiusD4 + rActor;
                return (cdx * cdx + cdz * cdz) <= (sumR * sumR);
            }

            // ShapeType == 0: 2D OBB in D4
            long rdx = (long)px - (long)z.CenterX;
            long rdz = (long)pz - (long)z.CenterZ;
            long localU = Math.Abs((rdx * (long)z.AxisUX + rdz * (long)z.AxisUZ) / 10000L);
            long localV = Math.Abs((rdx * (long)z.AxisVX + rdz * (long)z.AxisVZ) / 10000L);
            long overU = localU - (long)z.HalfExtU;
            if (overU < 0L) overU = 0L;
            long overV = localV - (long)z.HalfExtV;
            if (overV < 0L) overV = 0L;
            return (overU * overU + overV * overV) <= (rActor * rActor);
        }

        public static int TryGetOnlineActorGrassId(Moba.Grass.ActorGrassInfo info)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return -1;
            }
            if (info == null || info.mActor == null || info.mActor.IsInvalid || info.mActor.actorInfo == null)
            {
                return 0;
            }
            if (!_onlineGrassZonesScanned)
            {
                EnsureOnlineGrassZonesScanned();
            }
            if (_onlineGrassZones.Count == 0)
            {
                return 0;
            }
            int actorRadiusD4 = ResolveOnlineActorGrassTriggerRadiusD4(info.mActor);
            if (actorRadiusD4 < 0)
            {
                return 0;
            }
            LogicTransform lt = info.mActor.actorInfo.Transform;
            LogicVector3 pos = (lt != null) ? lt.position : info.mActor.actorInfo.Position;
            int px = pos.x;
            int pz = pos.z;
            for (int i = 0; i < _onlineGrassZones.Count; i++)
            {
                OnlineGrassZone z = _onlineGrassZones[i];
                if (DoesActorHitOnlineGrassZone(z, px, pz, actorRadiusD4))
                {
                    return z.TriggerId;
                }
            }
            return 0;
        }

        // --- Item 2: Seal HideController::updateView Unilateral curAim / mTargetList Mutation ---
        public static void OnHideControllerUpdateViewSetTarget(BattleActor controlActor, ActorInfo targetActor, bool needAiTarget)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return;
            }
            BattleActorPicker.SetTarget(controlActor, targetActor, needAiTarget);
        }

        public static void OnHideControllerUpdateViewClearSelectedFlag(BattleActor controlActor, BattleActor actor)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return;
            }
            BattleActorPicker.ClearSelectedFlag(controlActor, actor);
        }

        // --- Item 3: Seal BattlePvcMobaRecordSystem::GetFightMode() Local Level/Achievement/Mainland Leak ---
        // Maps every online mode deterministically to its canonical FightDistributeDesc wFightMode (1..14).
        // Mode 0 does NOT exist in FightDistributeDesc — returning 0 caused GetTowerHPRatio/GetHomeHPRatio/
        // GetDogfaceHPRatio to return 0 and wiped Tower/Base/Minion HP & ATK on all non-1913 maps!
        public static int TryGetOnlineFightMode()
        {
            bool isOnline = WemobaLanSession.IsOnlineGame;
            bool isOfflinePvp = !isOnline &&
                MobaGameType.gameType == GameType.SINGLE &&
                !BattleUitls.IsPVEMode();
            if (!isOnline && !isOfflinePvp)
            {
                return -1;
            }
            MatchInitData init = isOnline ? WemobaLanSession.CurrentMatchInit : null;
            int mapId = (init != null && init.MapId > 0) ? init.MapId : BattleServerLogicCtrl.iMapID;

            if (BattleUitls.IsUNLIMITED() || mapId == 1913)
            {
                return 13; // 5v5 无限火力 (twrHP=200%, homHP=200%, dogHP=100%, identical to v9.3)
            }
            if (BattleUitls.IsCloneMode() || mapId == 1914)
            {
                return 12; // 5v5 克隆大作战 (official PVP FightDistributeDesc, all ratios 100%)
            }
            if (BattleUitls.IsRANDOMPVP() || mapId == 1908)
            {
                return 10; // 5v5 大乱斗 (official PVP FightDistributeDesc, all ratios 100%)
            }
            if (mapId == 1902)
            {
                return 9;  // 5v5 超神峡谷·大 (official PVP FightDistributeDesc, all ratios 100%)
            }
            if (mapId == 1901)
            {
                return 7;  // 5v5 超神峡谷·小 (official PVP FightDistributeDesc, all ratios 100%)
            }
            string mode = (init != null && init.Mode != null) ? init.Mode : "";
            if (mode == "1v1" ||
                MobaGameType.mainLandType == MainlandPlayType.EN_MAINLAND_PLAY_TYPE_PVP_1V1 ||
                MobaGameType.mainLandType == MainlandPlayType.EN_MAINLAND_PLAY_TYPE_PVP_1V1_PVC)
            {
                return 4;  // 1v1 PVP (official FightDistributeDesc, all ratios 100%)
            }
            if (mode == "3v3" || BattleUitls.Is3V3Mode())
            {
                return 6;  // 3v3 PVP (official FightDistributeDesc, all ratios 100%)
            }
            return 2;      // Guaranteed valid fallback (5v5 PVC, all ratios 100%, never 0)
        }

        // W8-B: Official 5v5 PVP rules (5.0s recall, 15.0m exp share radius, 0 PVC exp inflation)
        public static bool IsOfficial5v5RuleActive()
        {
            if (BattleUitls.IsPVEMode() || GodxModesLocal.ChallengeActive())
            {
                return false;
            }
            if (BattleUitls.IsRANDOMPVP() || BattleUitls.Is1V1Mode() || BattleUitls.Is3V3Mode() || BattleUitls.IsArenaMode())
            {
                return false;
            }
            bool isOnline = WemobaLanSession.IsOnlineGame;
            MatchInitData init = isOnline ? WemobaLanSession.CurrentMatchInit : null;
            int mapId = (init != null && init.MapId > 0) ? init.MapId : BattleServerLogicCtrl.iMapID;
            if (mapId == 1908)
            {
                return false;
            }
            if (mapId == 1901 || mapId == 1902 || mapId == 1913 || mapId == 1914)
            {
                return true;
            }
            if (MobaGameType.mainLandType == MainlandPlayType.EN_MAINLAND_PLAY_TYPE_PVP_MOBA_5V5)
            {
                return true;
            }
            return false;
        }

        public static bool InterceptSnIf5v5OnStart(Moba.Skill.SNIf5v5 node, Moba.Skill.SkillFlow owner)
        {
            if (node == null || owner == null) return false;
            // Exact equivalent of SkillNode.OnStart(owner) (SkillNode.cs:134-140)
            node.bIsEnd = false;
            node.CurrState = Moba.Skill.NodeState.Running;
            node.owner = owner;
            node.request = null;
            if (IsOfficial5v5RuleActive())
            {
                node.onYes.Go(node);
            }
            else
            {
                node.onNo.Go(node);
            }
            node.SetFinished();
            return true;
        }

        public static int ResolveBiologyExpShareRange(int origRange)
        {
            return IsOfficial5v5RuleActive() ? 150000 : origRange;
        }

        // The LAN driver uses PVC simulation even for network matches.
        public static int OverridePvpVisualRange()
        {
            if (!WemobaLanSession.IsOnlineGame && (MobaGameType.gameType != GameType.SINGLE ||
                !(BattleUitls.CurrentBattle is PVCMobaBattle))) return -1;
            MatchInitData init = WemobaLanSession.IsOnlineGame ? WemobaLanSession.CurrentMatchInit : null;
            if (init != null && (init.Mode == "1v1" || init.Mode == "3v3")) return 230000;
            if (init != null && init.Mode == "5v5") return 250000;
            return BattleUitls.Is1V1Mode() || BattleUitls.Is3V3Mode() ? 230000 : 250000;
        }

        internal static int ScaleKillBounty(int gold, int factor)
        {
            if (gold <= 0) return 0;
            long value = (long)gold * factor / 10000L;
            return value < 1L ? 1 : value > int.MaxValue ? int.MaxValue : (int)value;
        }

        public static int AdjustKillBounty(int gold, BattleRecordSystem record, ActorInfo victim)
        {
            return record is BattlePvcMobaRecordSystem ?
                ScaleKillBounty(gold, record.GetATMLikeAttenuationFactor(victim)) : gold;
        }

        // Bonus gold has its own ledger entry. Only the popup depends on the viewer.
        public static void CreditKillBonus(BattleRecordSystem record, ActorInfo killer, ActorInfo victim, int bonus)
        {
            if (!(record is BattlePvcMobaRecordSystem))
            {
                victim.popupGold += bonus; // Preserve the guide's original display.
                return;
            }
            if (bonus <= 0) return;
            record.AddGold(killer, bonus);
            BattleActor viewer = BattleUitls.GetOwnerControlledActor();
            if (viewer != null && object.ReferenceEquals(killer, viewer.actorInfo)) victim.popupGold += bonus;
        }

        public static void CreditShutdown(BattleRecordSystem record, ActorInfo killer, ActorInfo victim, BaseConfig reward)
        {
            if (reward != null) CreditKillBonus(record, killer, victim, reward.iValue);
        }

        private static int AverageHeroLevel(BattleTeam team)
        {
            if (team == null || team.Members == null) return 0;
            int sum = 0, count = 0;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor hero = team.Members[i];
                // Dead heroes still count. Ignore summons and uninitialized slots.
                if (hero == null || hero.IsInvalid || hero.ActorType != 0 || hero.actorInfo == null ||
                    hero.actorInfo.RoleData == null || hero.actorInfo.RoleData.Level == 0) continue;
                sum += hero.actorInfo.RoleData.Level;
                ++count;
            }
            return count == 0 ? 0 : sum / count;
        }

        internal static uint ScaleCatchUpExp(uint exp, FightDistributeDesc row, int gap)
        {
            if (row == null || row.ExpLevelAddition == null || gap <= 0 || gap > row.ExpLevelAddition.Length) return exp;
            int bonus = row.ExpLevelAddition[gap - 1];
            if (bonus <= 0) return exp;
            long result = (long)exp * (10000L + bonus) / 10000L;
            return result > uint.MaxValue ? uint.MaxValue : (uint)result;
        }

        // Called after sharing, once per recipient. Never scale buildings or timed grants.
        public static uint CatchUpCombatExp(uint exp, BattleRecordSystem record, ActorInfo from, ActorInfo to)
        {
            if (exp == 0 || !(record is BattlePvcMobaRecordSystem) || from == null || from.battleActor == null ||
                from.battleActor.ActorType < 0 || from.battleActor.ActorType > 3 || to == null || to.RoleData == null ||
                to.RoleData.Level >= 10 || to.battleActor == null || to.battleActor.ActorType != 0 ||
                to.battleActor.Team == null || record.mBattle == null) return exp;
            FightDistributeDesc row = record.GetFightDistribute(record.GetFightMode());
            int avg = AverageHeroLevel(record.mBattle.GetOppositeTeam(to.battleActor.Team));
            return ScaleCatchUpExp(exp, row, avg - to.RoleData.Level);
        }

        // Interpret iTime as section start. Only one section can pay at a boundary.
        internal static int TimedCatchUpAmount(FightDistributeDesc row, int seconds)
        {
            if (row == null || row.astExpUpgradeList == null || seconds <= 0) return 0;
            int count = Math.Min(row.iExpUpgradeSectionNum, row.astExpUpgradeList.Length);
            for (int i = count - 1; i >= 0; --i)
            {
                ExpUpgardeInfo section = row.astExpUpgradeList[i];
                if (section == null || seconds < section.iTime) continue;
                return section.iInterval > 0 && section.iValue > 0 &&
                    (seconds - section.iTime) % section.iInterval == 0 ? section.iValue : 0;
            }
            return 0;
        }

        private static void PayTimedCatchUp(BattleRecordSystem record, BattleTeam team, int opponentLevel, uint amount)
        {
            if (team == null || team.Members == null || opponentLevel <= 1) return;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor hero = team.Members[i];
                if (hero == null || hero.IsInvalid || hero.ActorType != 0 || hero.actorInfo == null) continue;
                ActorInfo to = hero.actorInfo;
                if (to.RoleData != null && to.RoleData.Level > 0 && to.RoleData.Level < opponentLevel &&
                    to.RoleData.Level < 10) record.AddExp(to, amount);
            }
        }

        public static void TickPvpCatchUp(BattleRecordSystem record, ref int lastSecond)
        {
            Battle battle = record.mBattle;
            if (battle == null || battle.CheckRunningComplete()) return;
            int fps = DecimalMath.iFramesPerSecond > 0 ? DecimalMath.iFramesPerSecond : 15;
            int frame = WemobaLanSession.IsOnlineGame ? WemobaLanLockstepDriver.ExecutedAuthoritativeFrames : battle.FrameCount;
            int seconds = frame / fps;
            if (seconds <= lastSecond) return;
            lastSecond = seconds;
            int grant = TimedCatchUpAmount(record.GetFightDistribute(record.GetFightMode()), seconds);
            if (grant <= 0) return;
            // Snapshot both averages before either team can level up.
            int red = AverageHeroLevel(battle.RedTeam);
            int blue = AverageHeroLevel(battle.BlueTeam);
            PayTimedCatchUp(record, battle.RedTeam, blue, (uint)grant);
            PayTimedCatchUp(record, battle.BlueTeam, red, (uint)grant);
        }

        public static bool InterceptCheckLevelUp(Moba.BattleRecordSystem recSys, ActorInfo to)
        {
            if (to == null || to.RoleData == null) return false;
            if (BattleUitls.IsOnlineBattle()) return false;
            while (to.RoleData.Level < 10)
            {
                uint needExp = ActorDataBase.GetHeroLevelUpNeedExp(to.RoleData.Level);
                if (needExp == 0u || to.RoleData.Exp < needExp)
                {
                    break;
                }
                to.RoleData.Exp -= needExp;
                to.LevelUp(1);
            }
            return true;
        }

        public static int OverrideBattleExpIncreaseRatio(int mode, int orig)
        {
            return WemobaSurrenderAndModeRules.OverrideExpIncreaseRatio(mode, orig);
        }

        public static int OverrideBattleExpAssignFactor(int heroCount, int orig)
        {
            return WemobaSurrenderAndModeRules.OverrideExpAssignFactor(heroCount, orig);
        }

        public static void PostProcessPvpGroupSpawnDesc(MobaResDBMeta.GroupSpawnDesc desc, string mapName)
        {
            WemobaSurrenderAndModeRules.NormalizeAramGroupSpawnPaths(desc, mapName);
        }

        // --- Item 4: Fixed Deterministic BattleActorPicker.outViewRange Online ---
        public static int TryGetOnlineOutViewRange()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return -1;
            }
            return 260000;
        }

        // --- Item 6: CreateFlyArrow::OnGraphicUpateFly & VarCtrlFlyEffectNode::OnGraphicUpate ---
        public static void SyncOnlineFlyArrowCurrentPos(Moba.Skill.CreateFlyArrow arrow)
        {
            if (WemobaLanSession.IsOnlineGame && arrow != null)
            {
                arrow.mCurrentPos = arrow.mPos;
            }
        }

        public static bool InterceptOnlineCreateFlyArrowGraphicUpdateFly(Moba.Skill.CreateFlyArrow arrow, float fGraphicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (arrow == null || arrow.mEffectObj == null || arrow.mArrowActor == null)
            {
                return true;
            }
            if (arrow.mNowSpeed == arrow.mArrowSpeed)
            {
                arrow.mGraphicTime += DecimalMath.FloatD3ToIntD4(fGraphicDeltaTime);
                long dist = arrow.mArrowSpeed * arrow.mGraphicTime / 10000L + arrow.mAccDistance;
                LogicVector3 offset = default(LogicVector3);
                offset.x = (int)((long)arrow.mFace.x * dist / 10000L);
                offset.y = (int)((long)arrow.mFace.y * dist / 10000L);
                offset.z = (int)((long)arrow.mFace.z * dist / 10000L);
                LogicVector3 visualPos = arrow.mArrowActor.mStart + offset;
                arrow.mEffectObj.transform.position = visualPos.ToFloat();
            }
            return true;
        }

        public static void OnVarCtrlFlyEffectGraphicMarkPos(Moba.Skill.VarCtrlFlyEffectNode node)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return;
            }
            if (node != null)
            {
                node.MarkCurrentPos();
            }
        }

        // --- Item 7: SpeedEffect Render Port GraphicEnd -> 15Hz logicReach ---
        public static void OnSpeedEffectGraphicEndGo(Moba.Skill.NodeOutPoint graphicEndPort, Moba.Skill.SkillNode self, Moba.Skill.SkillVarDomain localDomain)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return;
            }
            if (graphicEndPort != null)
            {
                graphicEndPort.Go(self, localDomain);
            }
        }

        public static void OnSpeedEffectLogicReachGo(Moba.Skill.NodeOutPoint logicReachPort, Moba.Skill.SkillNode self, Moba.Skill.SkillVarDomain localDomain)
        {
            if (logicReachPort != null)
            {
                logicReachPort.Go(self, localDomain);
            }
            if (WemobaLanSession.IsOnlineGame)
            {
                Moba.Skill.SpeedEffect se = self as Moba.Skill.SpeedEffect;
                if (se != null && se.GraphicEnd != null)
                {
                    se.GraphicEnd.Go(se, localDomain);
                }
            }
        }

        // --- Item 8: ColliderCheckNode 15Hz Logic Sweep & Authoritative LogicTransform Position ---
        public static void OnOnlineColliderCheckFrameUpdate(Moba.Skill.ColliderCheckNode node, long lLogicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame || node == null)
            {
                return;
            }
            node.OnCheckUpdate((float)lLogicDeltaTime / 10000f);
        }

        public static Vector3 GetColliderCheckActorPosition(BattleActor actor)
        {
            if (actor == null)
            {
                return Vector3.zero;
            }
            if (WemobaLanSession.IsOnlineGame && actor.actorInfo != null)
            {
                LogicTransform lt = actor.actorInfo.Transform;
                if (lt != null)
                {
                    return lt.position.ToFloat();
                }
                return actor.actorInfo.Position.ToFloat();
            }
            return actor.GetActorPosition();
        }

        // --- Item 9: HeroTimeMove::FlyStateGraphicUpdate & MoveP2PNode::OnGraphicUpate (logicTransform == null) ---
        public static bool InterceptOnlineHeroTimeMoveFlyGraphicUpdate(Moba.Skill.HeroTimeMove node, float fDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (node != null && node.graphicTransform != null)
            {
                node.fTimePass += fDeltaTime;
                float denom = DecimalMath.IntD4ToFloatD3((int)node.mMovingTime);
                long num = (denom > 1e-6f) ? DecimalMath.FloatD3ToIntD4(node.fTimePass / denom) : 10000L;
                node.graphicTransform.position = node.GetPos(num).ToFloat();
            }
            return true;
        }

        public static bool InterceptOnlineHeroTimeMoveFlyFrameUpdate(Moba.Skill.HeroTimeMove node, long lLogicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame || node == null || node.logicTransform != null)
            {
                return false;
            }
            node.timePass += lLogicDeltaTime;
            long denom = (node.mMovingTime > 0L) ? node.mMovingTime : 1000L;
            long num = node.timePass * 10000L / denom;
            if (num >= 10000L)
            {
                if (node.graphicTransform != null)
                {
                    node.graphicTransform.position = node.GetPos(10000L).ToFloat();
                }
                node.FlyLogicFinished();
            }
            return true;
        }

        public static bool InterceptOnlineMoveP2PGraphicUpdate(Moba.Skill.MoveP2PNode node, float fDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (node != null && node.graphicTransform != null)
            {
                node.fTimePass += fDeltaTime;
                float denom = DecimalMath.IntD4ToFloatD3((int)node.movingTimeLen);
                long num = (denom > 1e-6f) ? DecimalMath.FloatD3ToIntD4(node.fTimePass / denom) : 10000L;
                node.graphicTransform.position = node.GetPos(num).ToFloat();
            }
            return true;
        }

        public static bool InterceptOnlineMoveP2PFrameUpdate(Moba.Skill.MoveP2PNode node, long lLogicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame || node == null || node.logicTransform != null)
            {
                return false;
            }
            node.timePass += lLogicDeltaTime;
            long denom = (node.movingTimeLen > 0L) ? node.movingTimeLen : 1000L;
            long num = node.timePass * 10000L / denom;
            if (num >= 10000L)
            {
                if (node.graphicTransform != null)
                {
                    node.graphicTransform.position = node.GetPos(10000L).ToFloat();
                }
                if (node.output != null)
                {
                    node.output.Go(node, node.localDomain);
                }
                node.SetFinished();
            }
            return true;
        }

        // --- Item 10: EffectRandomPlay::RandomCircle & OnFrameUpdate Authoritative LogicTransform ---
        public static LogicVector3 EvalEffectRandomPlayRandomCircle(int radius)
        {
            LogicVector3 result = default(LogicVector3);
            if (!WemobaLanSession.IsOnlineGame)
            {
                int numOrig = NGUITools.RandomRange(0, radius * 2);
                int xOrig = numOrig - radius;
                int maxZOrig = (int)Mathf.Sqrt((float)((long)radius * (long)radius - (long)xOrig * (long)xOrig));
                int zOrig = NGUITools.RandomRange(0, maxZOrig * 2) - maxZOrig;
                result.x = xOrig;
                result.y = 0;
                result.z = zOrig;
                return result;
            }
            if (radius <= 0)
            {
                return result;
            }
            Battle battle = (BattleDriver.Instance != null) ? BattleDriver.Instance.CurrentBattle : BattleUitls.CurrentBattle;
            RandSeq rand = (battle != null) ? battle.Rand : null;
            int spanX = radius * 2 + 1;
            int num = (rand != null) ? rand.NextRange(0, spanX) : radius;
            int x = num - radius;
            long remSq = (long)radius * (long)radius - (long)x * (long)x;
            int maxZ = (remSq > 0L) ? (int)ISqrt64Hooks(remSq) : 0;
            int z = 0;
            if (maxZ > 0)
            {
                int spanZ = maxZ * 2 + 1;
                z = ((rand != null) ? rand.NextRange(0, spanZ) : maxZ) - maxZ;
            }
            result.x = x;
            result.y = 0;
            result.z = z;
            return result;
        }

        public static bool InterceptOnlineEffectRandomPlayFrameUpdate(Moba.Skill.EffectRandomPlay node, long lLogicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (node == null)
            {
                return true;
            }
            node.passTime += lLogicDeltaTime;
            LogicTransform firstLt = node.GetFirstLogicTrans();
            LogicVector3 baseLogicPos = (firstLt != null)
                ? firstLt.position
                : ((node.owner != null && node.owner.actor != null) ? node.owner.actor.Position : default(LogicVector3));

            if (string.IsNullOrEmpty(node.mEffectPath))
            {
                for (int idx = node.randomVoList.Count - 1; idx >= 0; idx--)
                {
                    Moba.Skill.EffectRandomPlay.randomVo vo = node.randomVoList[idx];
                    if (node.passTime - (long)vo.time >= 0L)
                    {
                        if (!string.IsNullOrEmpty(node.outPosVarName) && node.owner != null && node.outPos != null)
                        {
                            Moba.Skill.SkillVarDomain dom = node.owner.RequestNewDomain(node.GetDomain());
                            LogicTransform lt = new LogicTransform();
                            lt.position = baseLogicPos + vo.dtPosition;
                            dom.SetVar(node.outPosVarName, Moba.Skill.SkillVar.New().Construct(lt));
                            node.outPos.Go(node, dom);
                        }
                        node.randomVoList.RemoveAt(idx);
                    }
                }
            }
            else
            {
                for (int i = 0; i < node.randomVoList.Count; i++)
                {
                    Moba.Skill.EffectRandomPlay.randomVo vo = node.randomVoList[i];
                    long elapsed = node.passTime - (long)vo.time;
                    if (elapsed >= (long)node.unitTime)
                    {
                        if (vo.effect != null)
                        {
                            ResPoolForNc.Resycle(vo.effect);
                            vo.effect = null;
                        }
                    }
                    else if (elapsed >= 0L && !vo.hasStart)
                    {
                        vo.hasStart = true;
                        Moba.Skill.POS_ROT_INFO firstPosRot = node.GetFirstPosRot();
                        firstPosRot.pos += vo.dtPosition.ToFloat();
                        firstPosRot.rot.eulerAngles = vo.eulerAngles;
                        if (V.M != null && V.M.IsVisible(firstPosRot.pos))
                        {
                            Moba.Skill.SkillVar firstPosVar = node.GetFirstPosVar();
                            float playSpd = (node.owner != null) ? node.owner.PlaySpeedFloat : 1f;
                            ActorEffectCtrl effCtrl = (firstPosVar != null) ? firstPosVar.GetActorEffectCtrl() : null;
                            vo.effect = ResPoolForNc.MobaTryFetchForActor(
                                node.mEffectPath,
                                firstPosRot.pos,
                                firstPosRot.rot,
                                playSpd,
                                firstPosRot.parent,
                                effCtrl,
                                1f);
                        }
                        else
                        {
                            vo.effect = null;
                        }
                        if (!string.IsNullOrEmpty(node.outPosVarName) && node.owner != null && node.outPos != null)
                        {
                            Moba.Skill.SkillVarDomain dom = node.owner.RequestNewDomain(node.GetDomain());
                            LogicTransform lt = new LogicTransform();
                            lt.position = baseLogicPos + vo.dtPosition;
                            dom.SetVar(node.outPosVarName, Moba.Skill.SkillVar.New().Construct(lt));
                            node.outPos.Go(node, dom);
                        }
                    }
                }
            }
            if (node.passTime >= (long)node.TotalEffectTime)
            {
                node.SetFinished();
            }
            return true;
        }

        // --- Item 11: Remaining 5 Position / MapBaseY / PathMgr / UpdateHeroPos / MyEnterStory / 1913-1914 Closures ---
        public static LogicVector3 GetBattleActorLogicPosition(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null)
            {
                return LogicVector3.Zero();
            }
            if (WemobaLanSession.IsOnlineGame && WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame)
            {
                LogicTransform lt = actor.actorInfo.Transform;
                if (lt != null)
                {
                    return lt.position;
                }
                return actor.actorInfo.Position;
            }
            if (actor.behavior == null || actor.behavior.actorMovement == null)
            {
                return (actor.actorInfo.Transform != null) ? actor.actorInfo.Transform.position : LogicVector3.Zero();
            }
            Transform tr = actor.behavior.actorMovement.GetTrans();
            if (tr != null)
            {
                return LogicVector3.FromFloat(tr.position);
            }
            return (actor.actorInfo.Transform != null) ? actor.actorInfo.Transform.position : LogicVector3.Zero();
        }

        public static float GetMapBaseYAndAdjust(Moba.MeshMap.MapBaseY self, Vector3 pos)
        {
            if (self == null)
            {
                return pos.y;
            }
            if (!WemobaLanSession.IsOnlineGame)
            {
                if (self.bHasBaseY)
                {
                    return self.baseY;
                }
                self.CalcBaseY(pos);
                return self.baseY;
            }
            LogicVector3 qLv = LogicVector3.FromFloat(pos);
            Vector3 qPos = new Vector3(DecimalMath.IntD4ToFloatD3(qLv.x), 0f, DecimalMath.IntD4ToFloatD3(qLv.z));
            NavMeshHit hit;
            if (NavMesh.SamplePosition(qPos, out hit, 1000f, -1))
            {
                float qY = DecimalMath.IntD4ToFloatD3(DecimalMath.FloatD3ToIntD4(hit.position.y));
                if (WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame)
                {
                    self.baseY = qY;
                    self.bHasBaseY = true;
                }
                return qY;
            }
            return self.baseY;
        }

        public static bool InterceptOnlinePathMgrSetPath(Moba.Move.PathMgr mgr, List<LogicVector3> pathList)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (mgr == null || pathList == null)
            {
                return true;
            }
            mgr.CleanPath();
            Battle curBattle = BattleUitls.CurrentBattle;
            for (int i = 0; i < pathList.Count; i++)
            {
                Vector3 pos = pathList[i].ToFloat();
                if (curBattle != null && curBattle.mMeshMap != null)
                {
                    curBattle.mMeshMap.GetPositionAround(ref pos, 5f);
                }
                pos = LogicVector3.FromFloat(pos).ToFloat();
                mgr.mPointList.Add(pos);
            }
            Vector3 actorPos = (mgr.mActor != null) ? mgr.mActor.GetActorPosition() : Vector3.zero;
            actorPos = LogicVector3.FromFloat(actorPos).ToFloat();
            mgr.mStartIndex = mgr.FindNearestPointIndex(actorPos);
            if (mgr.mStartIndex < pathList.Count - 1)
            {
                mgr.mStartIndex++;
            }
            mgr.mLastNearNestPointIndex = mgr.mStartIndex;
            return true;
        }

        public static uint GetEffectiveUpdateHeroPos5v5Count(PvpAchievementInfoCS info)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return 2000u;
            }
            return (info != null) ? info.dw5V5Count : 0u;
        }

        public static int TryGetOnlineMainlandIdByGameType(int gtype, int mtype, int mapid)
        {
            if (gtype == 11)
            {
                if (mapid == 1914 || mtype == 8)
                {
                    return 1914;
                }
                if (mapid == 1913 || mtype == 9)
                {
                    return 1913;
                }
                if (mapid == 1908 || mtype == 7)
                {
                    return 1908;
                }
            }
            return -1;
        }

        public static int TryGetOnlineFriendMonsterPathId(BattleTeamType teamType)
        {
            int mid = ChapterDataCache.CurMainlandID;
            if (mid <= 0)
            {
                mid = BattleServerLogicCtrl.iMapID;
            }
            if (mid == 1901 || mid == 1902 || mid == 1913 || mid == 1914)
            {
                if (teamType == BattleTeamType.TeamType_Red)
                {
                    return 2;
                }
                if (teamType == BattleTeamType.TeamType_Blue)
                {
                    return 5;
                }
            }
            return int.MinValue;
        }

        public static void OnAfterAIMapPathSystemInitMapPathId(AIMapPathSystem sys)
        {
            if (sys == null)
            {
                return;
            }
            int mid = ChapterDataCache.CurMainlandID;
            if (mid <= 0)
            {
                mid = BattleServerLogicCtrl.iMapID;
            }
            if (mid == 1913 || mid == 1914)
            {
                sys.iPathCnt = 3;
                if (sys.RedTeamPathList != null && sys.RedTeamPathList.Length >= 3)
                {
                    sys.RedTeamPathList[0] = 3;
                    sys.RedTeamPathList[1] = 2;
                    sys.RedTeamPathList[2] = 4;
                }
                if (sys.BlueTeamPathList != null && sys.BlueTeamPathList.Length >= 3)
                {
                    sys.BlueTeamPathList[0] = 6;
                    sys.BlueTeamPathList[1] = 5;
                    sys.BlueTeamPathList[2] = 1;
                }
            }
            else if (mid == 1908)
            {
                sys.iPathCnt = 1;
                if (sys.RedTeamPathList != null && sys.RedTeamPathList.Length >= 1)
                {
                    sys.RedTeamPathList[0] = 8;
                }
                if (sys.BlueTeamPathList != null && sys.BlueTeamPathList.Length >= 1)
                {
                    sys.BlueTeamPathList[0] = 7;
                }
            }
        }

        // =========================================================================
        // v8.1 Root Fix (Room 407360 single-client splits at F=1680/2205/2220/2295):
        // Pure read-only BattleIndicator preview & visual-only UpdateHalo online
        // =========================================================================

        private static BattleActor ScanBestReadOnlyEnemyInList(
            BattleActor owner,
            List<BattleActor> candidates,
            int maxDistD4,
            bool heroesOnly,
            bool dogsOrMonstersOnly,
            bool preferLowestHp,
            BattleActor curBest,
            ref int curBestMetric,
            ref int curBestDistD4)
        {
            if (candidates == null || owner == null || owner.actorInfo == null || owner.actorInfo.Transform == null)
            {
                return curBest;
            }
            for (int i = 0; i < candidates.Count; i++)
            {
                BattleActor a = candidates[i];
                if (!WemobaLanLockstepDriver.IsValidEnemyAimTarget(owner, a))
                {
                    continue;
                }
                if (heroesOnly && !a.IsHero())
                {
                    continue;
                }
                if (dogsOrMonstersOnly && a.IsHero())
                {
                    continue;
                }
                if (a.actorInfo == null || a.actorInfo.Transform == null)
                {
                    continue;
                }
                int distD4 = (a.actorInfo.Transform.position - owner.actorInfo.Transform.position).magnitudeD4;
                if (maxDistD4 > 0 && distD4 > maxDistD4)
                {
                    continue;
                }
                int metric = preferLowestHp ? GetActorCurrentHp(a) : distD4;
                if (curBest == null || metric < curBestMetric || (metric == curBestMetric && distD4 < curBestDistD4))
                {
                    curBest = a;
                    curBestMetric = metric;
                    curBestDistD4 = distD4;
                }
            }
            return curBest;
        }

        public static BattleActor GetNearEnemyForIndicator(BattleActor player, bool resetList)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return BattleActorPicker.GetNearEnemy(player, resetList);
            }
            if (player == null || player.IsInvalid || player.Team == null)
            {
                return null;
            }
            Battle battle = (player.OwnerBattle != null) ? player.OwnerBattle : BattleUitls.CurrentBattle;
            if (battle == null)
            {
                return null;
            }
            BattleTeam enemyTeam = (player.Team.m_TeamType == BattleTeamType.TeamType_Blue) ? battle.RedTeam : battle.BlueTeam;
            int maxDistD4 = BattleActorPicker.visualRange;
            int bestMetric = int.MaxValue;
            int bestDist = int.MaxValue;
            BattleActor best = null;
            if (enemyTeam != null)
            {
                best = ScanBestReadOnlyEnemyInList(player, enemyTeam.Members, maxDistD4, false, false, false, best, ref bestMetric, ref bestDist);
            }
            if (battle.WhiteTeam != null)
            {
                best = ScanBestReadOnlyEnemyInList(player, battle.WhiteTeam.Members, maxDistD4, false, false, false, best, ref bestMetric, ref bestDist);
            }
            return best;
        }

        public static int TryOnlineShowDirLightRing(BattleActor player, Moba.Skill.MobaSkill skill, ref Vector3 _dir, ref int _dis)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return -1;
            }
            if (player == null || player.IsInvalid || player.actorInfo == null || player.actorInfo.Transform == null)
            {
                return 0;
            }
            _dir = player.actorInfo.Transform.faceToD4.ToFloat();
            if (skill == null || skill.skillData == null)
            {
                return 0;
            }
            // Pure read-only skill castability check: NEVER mutate player.currOperation.skill or player.mTargetList!
            if (skill.IsPassive() || skill.IsPlaying() || !skill.CanCast())
            {
                return 0;
            }
            if (skill.mConsume != null && !skill.mConsume.IsEnough())
            {
                return 0;
            }

            BattleActor search = null;
            Moba.Skill.MobaSkillData.TargetSubType subType = skill.skillData.tartgetSubType;
            int maxDistD4 = skill.GetAttackDistance() + 30000;
            if (maxDistD4 <= 0 || maxDistD4 > BattleActorPicker.visualRange)
            {
                maxDistD4 = BattleActorPicker.visualRange;
            }

            BattleActor curAim = player.curAim;
            if (curAim != null && WemobaLanLockstepDriver.IsValidEnemyAimTarget(player, curAim) &&
                curAim.actorInfo != null && curAim.actorInfo.Transform != null)
            {
                bool subTypeOk = true;
                if (subType == Moba.Skill.MobaSkillData.TargetSubType.Hero && !curAim.IsHero()) subTypeOk = false;
                if (subType == Moba.Skill.MobaSkillData.TargetSubType.BatMan && curAim.IsHero()) subTypeOk = false;
                int curDist = (curAim.actorInfo.Transform.position - player.actorInfo.Transform.position).magnitudeD4;
                if (subTypeOk && curDist <= maxDistD4)
                {
                    search = curAim;
                }
            }

            if (search == null && player.Team != null)
            {
                Battle battle = (player.OwnerBattle != null) ? player.OwnerBattle : BattleUitls.CurrentBattle;
                if (battle != null)
                {
                    BattleTeam enemyTeam = (player.Team.m_TeamType == BattleTeamType.TeamType_Blue) ? battle.RedTeam : battle.BlueTeam;
                    // Target-Switch D9: Online authoritative MultiSearch uses HP% priority (GetEffectiveIsSwitchByDist==false)
                    bool preferLowestHp = true;
                    int bestMetric = int.MaxValue;
                    int bestDist = int.MaxValue;
                    if (subType != Moba.Skill.MobaSkillData.TargetSubType.BatMan &&
                        subType != Moba.Skill.MobaSkillData.TargetSubType.Boss &&
                        enemyTeam != null)
                    {
                        search = ScanBestReadOnlyEnemyInList(player, enemyTeam.Members, maxDistD4, true, false, preferLowestHp, null, ref bestMetric, ref bestDist);
                    }
                    if (search == null && subType != Moba.Skill.MobaSkillData.TargetSubType.Hero)
                    {
                        bestMetric = int.MaxValue;
                        bestDist = int.MaxValue;
                        if (enemyTeam != null)
                        {
                            search = ScanBestReadOnlyEnemyInList(player, enemyTeam.Members, maxDistD4, false, true, preferLowestHp, search, ref bestMetric, ref bestDist);
                        }
                        if (battle.WhiteTeam != null)
                        {
                            search = ScanBestReadOnlyEnemyInList(player, battle.WhiteTeam.Members, maxDistD4, false, true, preferLowestHp, search, ref bestMetric, ref bestDist);
                        }
                    }
                }
            }

            if (search == null || search.actorInfo == null || search.actorInfo.battleActor == null || search.actorInfo.Transform == null)
            {
                return 0;
            }
            if (skill.skillData.iIsIgnoreAreaTarget == 0)
            {
                LogicVector3 delta = search.actorInfo.Transform.position - player.actorInfo.Transform.position;
                _dis = delta.magnitudeD4;
                delta.NormalizeD4();
                _dir = delta.ToFloat();
            }
            return 1;
        }

        public static bool InterceptOnlineUpdateHalo()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null || owner.IsInvalid || owner.actorInfo == null)
            {
                return true;
            }
            bool isDead = owner.actorInfo.IsDead();
            if (!isDead && owner.actorInfo.behavior != null &&
                owner.actorInfo.behavior.logicMovement != null &&
                owner.actorInfo.behavior.logicMovement.state != null &&
                owner.actorInfo.behavior.logicMovement.state.stateId == ActorStateId.Dead)
            {
                isDead = true;
            }
            if (isDead)
            {
                if (BattleIndicator.mHeroHalo != null && BattleIndicator.mHeroHalo.activeSelf)
                {
                    BattleIndicator.mHeroHalo.SetActive(false);
                }
                if (BattleIndicator.mFriendHalo != null && BattleIndicator.mFriendHalo.activeSelf)
                {
                    BattleIndicator.mFriendHalo.SetActive(false);
                }
                if (BattleIndicator.mTargetHalo != null && BattleIndicator.mTargetHalo.activeSelf)
                {
                    BattleIndicator.mTargetHalo.SetActive(false);
                }
                if (BattleIndicator.mTargetHeroHalo != null)
                {
                    BattleIndicator.mTargetHeroHalo.SetActive(false);
                }
                BattleIndicator.HideAllIndicator();
                return true;
            }
            if (owner.IsCurAimUnavailable())
            {
                // Target-Switch D7: Do NOT extinguish local preview halo on the next render frame while explicit Pick is in flight!
                bool hasPendingPreview = _localVisualPreviewTargetId > 0 &&
                    WemobaLanLockstepDriver.HasInFlightExplicitPick(_localVisualPreviewTargetId);
                if (!hasPendingPreview)
                {
                    if (BattleIndicator.mFriendHalo != null && BattleIndicator.mFriendHalo.activeSelf)
                    {
                        BattleIndicator.mFriendHalo.SetActive(false);
                    }
                    if (BattleIndicator.mTargetHalo != null && BattleIndicator.mTargetHalo.activeSelf)
                    {
                        BattleIndicator.mTargetHalo.SetActive(false);
                    }
                    if (BattleIndicator.mTargetHeroHalo != null)
                    {
                        BattleIndicator.mTargetHeroHalo.SetActive(false);
                    }
                    BattleIndicator.HideHeroIndication();
                }
            }
            return true;
        }

        // =========================================================================
        // v9 Ultimate Determinism Seals + Dead-Slow Fix + Super-Creep Hooks
        // =========================================================================

        private static BattleActor FindReplayHeroBySlotIndex(Battle battle, int idx)
        {
            if (battle == null) return null;
            int seen = 0;
            if (battle.BlueTeam != null && battle.BlueTeam.Members != null)
            {
                List<BattleActor> bm = battle.BlueTeam.Members;
                for (int i = 0; i < bm.Count; i++)
                {
                    BattleActor a = bm[i];
                    if (a != null && a.ActorType == 0)
                    {
                        if (seen == idx) return a;
                        seen++;
                    }
                }
            }
            if (battle.RedTeam != null && battle.RedTeam.Members != null)
            {
                List<BattleActor> rm = battle.RedTeam.Members;
                for (int i = 0; i < rm.Count; i++)
                {
                    BattleActor a = rm[i];
                    if (a != null && a.ActorType == 0)
                    {
                        if (seen == idx) return a;
                        seen++;
                    }
                }
            }
            return null;
        }

        // v9-A1: Seal BattleActor::GetActorGroundPosition() from reading render-interpolated Transform & float GetPositionAround
        // ONLY inside the 15Hz authoritative logic frame (MobaSkill::CastSkill etc.); outside logic frames (BattleCamera 60fps follow),
        // fall through to smooth 60fps visual position so walking camera never jitters at 15Hz!
        public static bool TryGetOnlineActorGroundPosition(BattleActor actor, out Vector3 result)
        {
            if (WemobaLanSession.IsOnlineGame &&
                WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame &&
                actor != null && actor.actorInfo != null && actor.actorInfo.Transform != null)
            {
                LogicVector3 lp = actor.actorInfo.Transform.position;
                result = lp.ToFloat();
                return true;
            }
            result = Vector3.zero;
            return false;
        }

        // v9-P0-1: BeatBackState::Update() visual-only knockup height (NEVER write LogicTransform.position in render Update!)
        public static bool InterceptOnlineBeatBackUpdate(BeatBackState state)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (state == null || state.owner == null || state.owner.OwnerActor == null)
            {
                return true;
            }
            float dt = Time.deltaTime;
            if (dt < 0f) dt = 0f;
            if (dt > 0.1f) dt = 0.1f;
            state.fElasped += dt;
            float fTime = (state.fTime > 0.001f) ? state.fTime : 0.001f;
            float ratio = state.fElasped / fTime;
            float h = 0f;
            if (ratio < 0.45f)
            {
                h = state.fHeight * ratio / 0.45f;
            }
            else if (ratio <= 0.55f)
            {
                h = state.fHeight;
            }
            else if (ratio < 1.0f)
            {
                h = state.fHeight * (1.0f - ratio) / 0.45f;
            }
            if (state.fElasped > state.fTime)
            {
                h = 0f;
                state.FinishState();
            }
            BattleActor actor = state.owner.OwnerActor;
            actor.mActorYOffset = h;
            Transform tr = state.owner.GetTrans();
            if (tr != null && actor.actorInfo != null && actor.actorInfo.Transform != null)
            {
                Vector3 basePos = tr.position;
                float baseY = actor.actorInfo.Transform.position.ToFloat().y;
                tr.position = new Vector3(basePos.x, baseY + h, basePos.z);
            }
            return true;
        }

        public static bool InterceptOnlineBeatBackOnExit(BeatBackState state)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (state != null && state.owner != null && state.owner.OwnerActor != null)
            {
                BattleActor actor = state.owner.OwnerActor;
                actor.mActorYOffset = 0f;
                Transform tr = state.owner.GetTrans();
                if (tr != null && actor.actorInfo != null && actor.actorInfo.Transform != null)
                {
                    Vector3 cur = tr.position;
                    tr.position = new Vector3(cur.x, actor.actorInfo.Transform.position.ToFloat().y, cur.z);
                }
            }
            return true;
        }

        // v9-P0-2: SkillFlowMgr::GraphicUpdate() NEVER kills authoritative SkillFlows on render-frame exception!
        public static bool InterceptOnlineSkillFlowGraphicUpdate(Moba.Skill.SkillFlowMgr mgr, float fDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (mgr == null || mgr.playingFlow == null)
            {
                return true;
            }
            List<Moba.Skill.SkillFlow> list = mgr.playingFlow;
            for (int i = 0; i < list.Count; i++)
            {
                Moba.Skill.SkillFlow flow = list[i];
                if (flow == null) continue;
                try
                {
                    mgr.SF_GraphicUpdate(flow, fDeltaTime);
                }
                catch
                {
                    // Swallow visual-only render exception without ForceFinished() on authoritative SkillFlow!
                }
            }
            return true;
        }

        // v9-P0-3: EffectOnActorNode / EffectOnActorNodeExtend symmetric lifecycle online (never early SetFinished on missing bone)
        public static bool ShouldPreventOnlineEffectEarlyFinish()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        // v9-P1-4: CameraTweenFollow::OnStart() symmetric immediate SetFinished on ALL 10 clients online
        public static bool InterceptOnlineCameraTweenFollowStart(Moba.Skill.CameraTweenFollow node, Moba.Skill.SkillFlow ownerFlow)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (node == null) return true;
            node.owner = ownerFlow;
            node.SetFinished();
            if (node.mOnOut != null)
            {
                node.mOnOut.Go(node);
            }
            return true;
        }

        // v9-P1-6: ReboundEffect::OnGraphicUpate() visual only; fire GraphicEnd deterministically inside SetArrive()
        public static bool InterceptOnlineReboundEffectGraphicUpdate(Moba.Skill.ReboundEffect node, float fDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (node == null) return true;
            if (node.graphicEnd)
            {
                if (node.mEffectObj != null)
                {
                    ResPoolForNc.Resycle(node.mEffectObj);
                    node.mEffectObj = null;
                }
                return true;
            }
            if (node.mEffectObj == null)
            {
                return true;
            }
            Moba.Skill.POS_ROT_INFO toInfo = node.GetUnityToPosRot();
            Vector3 pos = toInfo.pos;
            Vector3 vec = pos - node.unityLastPos;
            if ((double)vec.magnitude <= 1E-08)
            {
                return true;
            }
            Transform tr = node.mEffectObj.transform;
            Quaternion rot = Quaternion.LookRotation(vec.normalized);
            Vector3 nextPos = node.unityLastPos + rot * Vector3.forward * node.speedFloat * fDeltaTime;
            Vector3 rem = pos - nextPos;
            Vector3 orig = pos - node.unityLastPos;
            tr.position = nextPos;
            float dot = Vector3.Dot(rem.normalized, orig.normalized);
            if ((double)dot >= 0.001)
            {
                tr.rotation = rot;
                node.unityLastPos = nextPos;
            }
            return true;
        }

        public static void OnOnlineReboundEffectLogicArrive(Moba.Skill.ReboundEffect node)
        {
            if (!WemobaLanSession.IsOnlineGame || node == null)
            {
                return;
            }
            if (node.reboundCntLeft < 0 && node.GraphicEnd != null)
            {
                node.GraphicEnd.Go(node);
            }
        }

        // v9-A2-1: Deterministic sorted Dictionary traversal for ActorAIEventSystem::OnFixedUpdate
        private static readonly List<Moba.ActorAIEvent> _sortedAiEventsScratch = new List<Moba.ActorAIEvent>(8);

        public static bool InterceptOnlineActorAIEventFixedUpdate(Moba.ActorAIEventSystem sys)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (sys == null || sys.m_CurEventList == null || sys.m_CurEventList.Count <= 0)
            {
                return true;
            }
            sys.m_DeleteList.Clear();
            _sortedAiEventsScratch.Clear();
            foreach (Moba.ActorAIEvent k in sys.m_CurEventList.Keys)
            {
                _sortedAiEventsScratch.Add(k);
            }
            for (int i = 1; i < _sortedAiEventsScratch.Count; i++)
            {
                Moba.ActorAIEvent key = _sortedAiEventsScratch[i];
                int j = i - 1;
                while (j >= 0 && (int)_sortedAiEventsScratch[j] > (int)key)
                {
                    _sortedAiEventsScratch[j + 1] = _sortedAiEventsScratch[j];
                    j--;
                }
                _sortedAiEventsScratch[j + 1] = key;
            }
            for (int i = 0; i < _sortedAiEventsScratch.Count; i++)
            {
                Moba.ActorAIEvent ev = _sortedAiEventsScratch[i];
                if (ev == Moba.ActorAIEvent.EVENT_NOTICESERVER_PVE_OFF_BATTLE_EXT)
                {
                    Moba.ActorEventMsg msg;
                    if (sys.m_CurEventList.TryGetValue(ev, out msg) && sys.DoPveOffBattleExt(msg))
                    {
                        sys.m_DeleteList.Add(ev);
                    }
                }
                else if (ev == Moba.ActorAIEvent.EVENT_KILLHERO_CHANGETARGET)
                {
                    Moba.ActorEventMsg msg;
                    if (sys.m_CurEventList.TryGetValue(ev, out msg) && sys.DoKillHeroChangeTarget(msg))
                    {
                        sys.m_DeleteList.Add(ev);
                        break;
                    }
                }
            }
            for (int i = 0; i < sys.m_DeleteList.Count; i++)
            {
                sys.m_CurEventList.Remove(sys.m_DeleteList[i]);
            }
            return true;
        }

        // v9-A2-2: Deterministic sorted Dictionary traversal for RangeHitInterval::OnFrameUpdate
        private static readonly List<ActorInfo> _sortedRangeHitKeysScratch = new List<ActorInfo>(32);

        public static bool InterceptOnlineRangeHitIntervalFrameUpdate(Moba.Skill.RangeHitInterval node, long lLogicDeltaTime)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (node == null) return true;
            node.timePassed += (int)lLogicDeltaTime;
            if (node.timePassed >= node.timeLen)
            {
                node.SetFinished();
                return true;
            }
            if (node.mobaTeam == null || node.owner == null)
            {
                return true;
            }
            int num = node.interval;
            node.owner.FindTargetCircle(ref node.hitSet, node.hitPos, node.mobaTeam, node.phaseHit.iRange);
            if (node.collideTimeMap.Count > 0)
            {
                _sortedRangeHitKeysScratch.Clear();
                foreach (ActorInfo k in node.collideTimeMap.Keys)
                {
                    if (k != null) _sortedRangeHitKeysScratch.Add(k);
                }
                for (int i = 1; i < _sortedRangeHitKeysScratch.Count; i++)
                {
                    ActorInfo key = _sortedRangeHitKeysScratch[i];
                    int keyId = (key.battleActor != null) ? key.battleActor.ActorId : 0;
                    int j = i - 1;
                    while (j >= 0)
                    {
                        int curId = (_sortedRangeHitKeysScratch[j].battleActor != null) ? _sortedRangeHitKeysScratch[j].battleActor.ActorId : 0;
                        if (curId <= keyId) break;
                        _sortedRangeHitKeysScratch[j + 1] = _sortedRangeHitKeysScratch[j];
                        j--;
                    }
                    _sortedRangeHitKeysScratch[j + 1] = key;
                }
                node.collideTimeMapSnap.Clear();
                for (int i = 0; i < _sortedRangeHitKeysScratch.Count; i++)
                {
                    ActorInfo k = _sortedRangeHitKeysScratch[i];
                    int val;
                    if (node.collideTimeMap.TryGetValue(k, out val) && val < num)
                    {
                        val += (int)lLogicDeltaTime;
                        node.collideTimeMapSnap[k] = val;
                    }
                }
                node.collideTimeMap.Clear();
                for (int i = 0; i < _sortedRangeHitKeysScratch.Count; i++)
                {
                    ActorInfo k = _sortedRangeHitKeysScratch[i];
                    int val;
                    if (node.collideTimeMapSnap.TryGetValue(k, out val))
                    {
                        node.collideTimeMap[k] = val;
                    }
                }
                node.collideTimeMapSnap.Clear();
            }
            if (node.hitSet != null)
            {
                for (int i = 1; i < node.hitSet.Count; i++)
                {
                    ActorInfo key = node.hitSet[i];
                    int keyId = (key != null && key.battleActor != null) ? key.battleActor.ActorId : int.MaxValue;
                    int j = i - 1;
                    while (j >= 0)
                    {
                        ActorInfo cur = node.hitSet[j];
                        int curId = (cur != null && cur.battleActor != null) ? cur.battleActor.ActorId : int.MaxValue;
                        if (curId <= keyId) break;
                        node.hitSet[j + 1] = cur;
                        j--;
                    }
                    node.hitSet[j + 1] = key;
                }
                for (int i = 0; i < node.hitSet.Count; i++)
                {
                    ActorInfo item = node.hitSet[i];
                    if (item == null) continue;
                    int val;
                    if (node.collideTimeMap.TryGetValue(item, out val))
                    {
                        while (num > 0 && val >= num)
                        {
                            val -= num;
                            node.TriggerHit(item.battleActor);
                            node.hit = true;
                        }
                        node.collideTimeMap[item] = val;
                    }
                    else
                    {
                        node.collideTimeMap.Add(item, 0);
                        node.TriggerHit(item.battleActor);
                        node.hit = true;
                    }
                }
            }
            return true;
        }

        // v9-A2-3 + Super-Creep Hook: Deterministic sorted Dictionary traversal for PVCSpawnMgr::OnFixedUpdate
        private static readonly List<int> _sortedSpawnGroupKeysScratch = new List<int>(64);

        public static bool InterceptOnlinePVCSpawnFixedUpdate(Moba.PVCSpawnMgr mgr)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (mgr == null || mgr.m_Battle == null || mgr.m_CurGourpList == null)
            {
                return true;
            }
            int accuTime = mgr.m_Battle.AccuTime;
            _sortedSpawnGroupKeysScratch.Clear();
            foreach (int k in mgr.m_CurGourpList.Keys)
            {
                _sortedSpawnGroupKeysScratch.Add(k);
            }
            for (int i = 1; i < _sortedSpawnGroupKeysScratch.Count; i++)
            {
                int key = _sortedSpawnGroupKeysScratch[i];
                int j = i - 1;
                while (j >= 0 && _sortedSpawnGroupKeysScratch[j] > key)
                {
                    _sortedSpawnGroupKeysScratch[j + 1] = _sortedSpawnGroupKeysScratch[j];
                    j--;
                }
                _sortedSpawnGroupKeysScratch[j + 1] = key;
            }
            for (int i = 0; i < _sortedSpawnGroupKeysScratch.Count; i++)
            {
                int gKey = _sortedSpawnGroupKeysScratch[i];
                Moba.PVCSpawnMgr.SpawnGroupInfo value;
                if (!mgr.m_CurGourpList.TryGetValue(gKey, out value) || value == null) continue;
                if (!value.hasBirth)
                {
                    if (accuTime >= value.birthTime && CoreEntry.gameContext.isGroupBattleActor)
                    {
                        value.hasBirth = true;
                        value.lastRefreshTime = accuTime;
                        mgr.SpawnGroupBattleActor(value, value.groupSpawnOne, gKey);
                    }
                    continue;
                }
                if (mgr.isDebugMode)
                {
                    break;
                }
                if (value.refreshType == 1)
                {
                    if (accuTime - value.lastRefreshTime >= value.refreshInterval && value.refreshInterval > 0)
                    {
                        value.lastRefreshTime = accuTime;
                        mgr.SpawnGroupBattleActor(value, value.groupSpawnOne, gKey);
                    }
                }
                else if (value.refreshType == 2 && value.curLiveCnt <= 0 &&
                         accuTime - value.lastRefreshTime >= value.refreshInterval && value.refreshInterval > 0)
                {
                    mgr.SpawnGroupBattleActor(value, value.groupSpawnOne, gKey);
                }
            }
            return true;
        }

        // v9-B1: Only clear local SkillHandlerMgr.Instance.isDownMoved when the local controlled hero finishes QianYao
        public static void OnActorQianYaoClearDownMovedGuarded(BattleActor actor)
        {
            if (SkillHandlerMgr.Instance == null) return;
            if (!WemobaLanSession.IsOnlineGame || BattleUitls.isPlayer(actor))
            {
                SkillHandlerMgr.Instance.isDownMoved = false;
            }
        }

        // v9-B3: Online PickSrceen - route 3D model taps through CreatePickInput/CreateLockInput and block direct click-move bypass
        public static bool InterceptOnlinePickScreen(Vector2 postion)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (WemobaLanSession.MatchEndReported || WemobaLanSession.IsReplayMode ||
                BattleCamera.Instance == null || BattleCamera.Instance.camera == null || V.M == null)
            {
                return true;
            }
            BattleActor picked = BattleActorPicker.PickCharacter(BattleCamera.Instance.camera, postion);
            if (picked != null)
            {
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (owner != null && !owner.IsInvalid && owner.curAim == picked)
                {
                    V.M.CreateLockInput(BattleInputArgs_Lock.LockType.LockAny);
                }
                else
                {
                    V.M.CreatePickInput(picked.ActorId);
                }
            }
            return true;
        }

        // v9 Dead-Slow Root Fix (Online + Offline): Protect iDieRemove == 1 (dieClean == false) buffs in ChangeAttrEffect::OnDie
        public static bool ShouldSkipDieKeepChangeAttrOnDie(MAMI_Logic.ChangeAttrEffect eff)
        {
            return eff != null && eff.ownerBuff != null && !eff.ownerBuff.dieClean;
        }

        // v9 Reborn Boots Fix (Online + Offline): Restore unique equipment passive buffs on in-place BattleHero::Reborn()
        public static void OnHeroRebornRestoreArmBuffs(BattleHero hero)
        {
            if (hero != null)
            {
                ResetAimForLifeChange(hero);
            }
            if (hero != null && hero.mArmMgr != null)
            {
                try
                {
                    hero.mArmMgr.OnRespawn();
                }
                catch
                {
                }
            }
        }

        // v9 Super-Creep Hooks (Online + Offline symmetric deterministic 5v5 high-tower -> super-minion spawning)
        public static void OnBuildingOrTowerDeadForSuperCreep(BattleActor deadActor)
        {
            if (deadActor == null) return;
            Battle battle = (deadActor.OwnerBattle != null) ? deadActor.OwnerBattle : BattleUitls.CurrentBattle;
            WemobaSuperCreepSystem.OnBuildingOrTowerDead(battle, deadActor);
        }

        public static void OnAfterPVCSpawnGroup(
            Moba.PVCSpawnMgr mgr,
            Moba.PVCSpawnMgr.SpawnGroupInfo groupInfo,
            MobaResDBMeta.GroupSpawnOne groupSpawnOne,
            int groupIndex)
        {
            if (mgr == null || mgr.m_Battle == null) return;
            WemobaSuperCreepSystem.OnAfterSpawnCreepGroup(mgr, mgr.m_Battle, groupInfo, groupSpawnOne, groupIndex);
        }

        // v9-B2 + v9.3: Return pure logic position ONLY inside 15Hz authoritative logic ticks; during 60fps UI skill-drag
        // (BattleIndicator::ShowCircSpecialAreaLightRing), use smooth 60fps sceneObjTransform.position so the ring never stutters.
        public static Vector3 GetActorInfoPositionFloat(ActorInfo info)
        {
            if (info == null) return Vector3.zero;
            if (WemobaLanSession.IsOnlineGame &&
                WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame &&
                info.Transform != null)
            {
                return info.Transform.position.ToFloat();
            }
            if (info.sceneObjTransform != null)
            {
                return info.sceneObjTransform.position;
            }
            return (info.Transform != null) ? info.Transform.position.ToFloat() : Vector3.zero;
        }

        // v9-P1-5: Symmetric BevActionFollowTarget::UpdatePosition online (never reads local GetControlPlayer().GetActorList())
        public static bool InterceptOnlineBevActionFollowTargetUpdatePosition(Moba.BevActionFollowTarget node, Moba.BevNodeInputParam input)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            if (node == null || input == null) return true;
            BattleActor owner = input.owner;
            BattleActor target = (input.followTargetParam != null) ? input.followTargetParam.target : null;
            if (owner == null || target == null || target.actorInfo == null || target.actorInfo.IsDead())
            {
                node.m_RunningStatus = Moba.BevRunningStatus.k_BRS_Finish;
                return true;
            }
            int num = (int)(target.radius * 4u);
            LogicVector3 faceToD = target.actorInfo.Transform.faceToD4;
            faceToD.y = 0;
            faceToD.NormalizeD4();
            LogicVector3 logicVector;
            LogicVector3 logicVector2;
            if (node.m_Bev_HeroFollowType == Moba.Bev_HeroFollowType.BEVFOLLOW_FRONT)
            {
                logicVector = faceToD * (num / 10000);
                logicVector2 = faceToD * ((int)(target.radius * 2u) / 10000);
            }
            else
            {
                logicVector = faceToD * (-num / 10000);
                logicVector2 = faceToD * ((int)target.radius / 10000);
                logicVector2 *= 3;
                logicVector2 /= 2;
            }
            node.m_TargetPos = target.actorInfo.Position + logicVector + logicVector2;
            node.m_PathNodes.Clear();
            node.m_PathNodes.Add(node.m_TargetPos);
            if (owner.behavior != null && owner.behavior.logicMovement != null)
            {
                owner.behavior.logicMovement.MoveByPath(node.m_PathNodes, node.OnLeaveFinished);
            }
            return true;
        }

        // v9-P2-9: Symmetric DamageCalculator::CalcHitValue online (ignore local-only attakPowerMulti branch)
        public static bool IsPlayerForDamageMultiplier(BattleActor actor)
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            return BattleUitls.IsPlayer(actor);
        }

        // ==================== Stage B [Batch H2 + H3 Hero Fixes Thin Bridges] ====================

        public static void OnPostSNAttackLogicEnterDamage(Moba.Skill.SNAttack node)
        {
            WemobaHeroFixes.OnPostSNAttackLogicEnterDamage(node);
        }

        public static void OnPreSetDirTransformStart(Moba.Skill.SetDirTransform node)
        {
            WemobaHeroFixes.OnPreSetDirTransformStart(node);
        }

        public static void OnPreHeroTimeMoveStart(Moba.Skill.HeroTimeMove node)
        {
            WemobaHeroFixes.OnPreHeroTimeMoveStart(node);
        }

        public static void OnPostGetPositionRoleToward(Moba.Skill.GetPositionRoleToward node, LogicTransform targetTrans, LogicTransform outTrans)
        {
            WemobaHeroFixes.OnPostGetPositionRoleToward(node, targetTrans, outTrans);
        }

        public static LogicVector3 ResolveTeleportTurnDir(LogicVector3 defaultDirD, Moba.Skill.TeleportNode node)
        {
            return WemobaHeroFixes.ResolveTeleportTurnDir(defaultDirD, node);
        }

        public static void OnPreTransparentStart(Moba.Skill.Transparent node)
        {
            WemobaHeroFixes.OnPreTransparentStart(node);
        }

        public static bool TryCalcDeterministicFormulaHurt(Moba.Skill.DoHurtEffect effect, out long finalDmg)
        {
            return WemobaHeroFixes.TryCalcDeterministicFormulaHurt(effect, out finalDmg);
        }

        // ==================== Stage B [Offline Custom Room Plan B Thin Bridges] ====================

        public static void OnPvpSystemRefresh(PVPSystemCtrl ctrl)
        {
            WemobaOfflineCustomRoom.OnPvpSystemRefresh(ctrl);
        }

        public static bool OnClickOfflineCustom1v1()
        {
            EnsureBootstrap();
            return WemobaOfflineCustomRoom.EnterFromLobby(1, 0);
        }

        public static bool OnClickOfflineCustom3v3()
        {
            EnsureBootstrap();
            return WemobaOfflineCustomRoom.EnterFromLobby(3, 1);
        }

        public static bool OnClickOfflineCustom5v5Small()
        {
            EnsureBootstrap();
            return WemobaOfflineCustomRoom.EnterFromLobby(1901, 2);
        }

        public static bool OnClickOfflineCustom5v5Big()
        {
            EnsureBootstrap();
            return WemobaOfflineCustomRoom.EnterFromLobby(1902, 3);
        }

        public static bool OnClickOfflineCustomDld()
        {
            EnsureBootstrap();
            return WemobaOfflineCustomRoom.EnterFromLobby(1908, 5);
        }

        public static bool OnClickOfflineCustomClone()
        {
            EnsureBootstrap();
            return WemobaOfflineCustomRoom.EnterFromLobby(1914, 6);
        }

        public static bool OnClickOfflineCustomUnlimt()
        {
            EnsureBootstrap();
            return WemobaOfflineCustomRoom.EnterFromLobby(1913, 7);
        }

        public static bool InterceptPlayerItemClose(PVPPlayerItem item)
        {
            return WemobaOfflineCustomRoom.InterceptPlayerItemClose(item);
        }

        public static int OverrideBattleUitlsIsPlayer(BattleActor actor)
        {
            if (!WemobaOfflineCustomRoom.IsInBattle && !WemobaLanSession.IsOnlineGame)
            {
                return -1;
            }
            if (actor == null || CoreEntry.gameContext == null)
            {
                return 0;
            }
            if (actor.ActorType != 0) return 0;
            int ownerObjId = CoreEntry.gameContext.OwnerPlayerObjID;
            if (ownerObjId > 0)
            {
                BattleActor controlled = BattleUitls.GetOwnerControlledActor();
                return actor.ActorId == ownerObjId && (controlled == null ||
                    object.ReferenceEquals(controlled, actor)) ? 1 : 0;
            }
            // During BattleCreator.CreateBattleTeam -> BattleActor.InitEnd(), OwnerPlayerObjID is still 0
            // (cleared by ResolveLocalBattleTeamType before spawn, populated later in Driver.Start()).
            // Resolve offline custom room human hero directly by team + hero index 0 so InitArmShop never
            // attaches AIPVPArm to the human player on either Blue (PlayerTeam==1) or Red (PlayerTeam==2).
            if (WemobaOfflineCustomRoom.IsInBattle && !WemobaLanSession.IsOnlineGame)
            {
                BattleTeam team = actor.Team;
                if (team == null)
                {
                    return 0;
                }
                BattleTeamType targetTeam = (WemobaOfflineCustomRoom.PlayerTeam == 2)
                    ? BattleTeamType.TeamType_Red
                    : BattleTeamType.TeamType_Blue;
                return (team.m_TeamType == targetTeam && team.QueryHeroIndex(actor.ActorId) == 0) ? 1 : 0;
            }
            return 0;
        }

        public static int OverrideGodxBotActorSlot(BattleActor actor)
        {
            return WemobaOfflineCustomRoom.OverrideGodxBotActorSlot(actor);
        }

        // ==================== Stage B [Smart Hard AI v2 Thin Bridges] ====================

        public static bool InterceptHeroUpdateVision(Moba.ActorAIHeroVisual visual)
        {
            return WemobaSmartAiV2.InterceptHeroUpdateVision(visual);
        }

        public static int OverrideCheckUnderTowerEscape(BattleActor actor)
        {
            return WemobaSmartAiV2.OverrideCheckUnderTowerEscape(actor);
        }

        public static int OverrideHeroCondEscape(Moba.BevNodeInputParam input)
        {
            return WemobaSmartAiV2.OverrideHeroCondEscape(input);
        }

        public static int OverrideHeroCondTp(Moba.BevNodeInputParam input)
        {
            return WemobaSmartAiV2.OverrideHeroCondTp(input);
        }

        public static int OverrideCommonCondMp(Moba.BevCommonCondMp cond, Moba.BevNodeInputParam input)
        {
            return WemobaSmartAiV2.OverrideCommonCondMp(cond, input);
        }

        public static int OverrideHeroCondGank(Moba.BevHeroCondGank cond, Moba.BevNodeInputParam input)
        {
            return WemobaSmartAiV2.OverrideHeroCondGank(cond, input);
        }

        public static int OverrideHeroCondSkill(Moba.BevHeroCondSkill cond, Moba.BevNodeInputParam input)
        {
            return WemobaSmartAiV2.OverrideHeroCondSkill(cond, input);
        }

        public static int OverrideHeroCondNormalSkill(Moba.BevNodeInputParam input)
        {
            return WemobaSmartAiV2.OverrideHeroCondNormalSkill(input);
        }

        public static bool InterceptChangePvcSeekPathID(Moba.AIMapPathSystem pathSys, BattleActor actor)
        {
            return WemobaSmartAiV2.InterceptChangePvcSeekPathID(pathSys, actor);
        }

        public static int OverrideGetLowLevelSkillID(ActorInfo actorInfo)
        {
            return WemobaSmartAiV2.OverrideGetLowLevelSkillID(actorInfo);
        }

        // Runtime Resource Override: TDR binary tables (GameDataMgr::OnTableLoadFinished)
        public static byte[] OverrideTdrTableBytes(string tableName, byte[] origBytes)
        {
            return WemobaDataOverlay.ResolveTdrBytes(tableName, origBytes);
        }

        // Runtime Resource Override: SkillFlow XMLs (SkillFlowTemplate::ParseTemplatePath / ParseByTextAsset)
        public static string OverrideSkillFlowXml(string origXml, string path)
        {
            return WemobaDataOverlay.ResolveSkillFlowXml(origXml, path);
        }

        // Runtime Resource Override: AI Behavior Tree XMLs (BevTreeSerializer::LoadXml)
        public static string OverrideBevTreeXml(string origXml, int bevId)
        {
            return WemobaDataOverlay.ResolveBevTreeXml(origXml, bevId);
        }

        // Runtime Resource Override: PVP & PVE Spawner binaries (GameDataMgr / MobaPveConfigSerializer)
        public static byte[] OverridePvpSpawnerBytes(byte[] origBytes, string mapName, int id)
        {
            return WemobaDataOverlay.ResolvePvpSpawnerBytes(origBytes, mapName, id);
        }

        public static byte[] OverridePveSpawnerBytes(byte[] origBytes, int id)
        {
            return WemobaDataOverlay.ResolvePveSpawnerBytes(origBytes, id);
        }

        // ==================== Bugfix Batch 2026-12-25 (#5 Clown CommCD & #6 Garen RunAttack Summoner) ====================

        public static void OnBeforePlaySkillFlow(Moba.Skill.MobaSkill skill)
        {
            WemobaHeroFixes.OnBeforeParseAndPlaySkillFlow(skill);
        }

        public static bool ShouldAllowSelfCantCastSkill(Moba.Skill.MobaSkillData data)
        {
            return WemobaHeroFixes.ShouldAllowSelfCantCastSkill(data);
        }

        public static bool TryConsumeRunAttackSummonerCmd(Moba.AISystem ai, Moba.BattleInput input)
        {
            if (WemobaHeroFixes.TryConsumeRunAttackSummonerCmd(ai, input))
            {
                return true;
            }
            if (ai == null || input == null || input.cmdId != 4)
            {
                return false;
            }
            BattleActor owner = ai.m_Owner;
            if (owner == null || owner.IsInvalid || owner.actorInfo == null ||
                owner.behavior == null || owner.OwnerBattle == null || owner.ActorType != 0)
            {
                return false;
            }
            if (!IsHumanControlledOperationActor(owner)) return false;
            if (!WemobaLanSession.IsOnlineGame &&
                (IsOfflineNonPvpMode(owner.OwnerBattle) || owner.OwnerBattle.IsAutoBattle() || BattleUitls.IsArenaMode()))
            {
                return false;
            }
            if (WemobaLanSession.IsOnlineGame && !WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame)
            {
                return false;
            }
            BattleInputArgs_PlaySkill args = input.args as BattleInputArgs_PlaySkill;
            if (args == null) return false;
            Moba.Skill.MobaSkill skill = owner.behavior.FindSkillById(args.skillID);
            if (skill == null || !skill.IsNormalSkill()) return false;

            if (!WemobaLanLockstepDriver.CanUnlock(owner)) return true;
            if (owner.mAutoCtrl == null || !owner.mAutoCtrl.IsAICanUICmd() || !ai.IsEnableCmd()) return true;
            if (owner.m_BuffCtrlEffect != null && owner.m_BuffCtrlEffect.IsNoNormalAttInDebuff()) return true;

            BattleActor next = ResolveBasicAttackTarget(owner);
            if (next == null)
            {
                if (WemobaLanLockstepDriver.IsRetainableAim(owner, owner.curAim))
                    StopBasicAttackIntent(owner);
                else
                    ClearActorAim(owner, false, true);
                return true;
            }
            if (!object.ReferenceEquals(owner.curAim, next))
            {
                BattleActorPicker.SetTarget(owner, next.actorInfo, true);
            }
            return !object.ReferenceEquals(owner.curAim, next) || !CanBasicAttackSeek(owner, next);
        }

        // ==================== M4: Shop Compose Links Fix, Recipe Tree Text & In-Battle Pre-Order ====================

        public static bool InterceptDrawComItemLinks(Moba.GameShopingPanelCtrl shop, Moba.ShopingItem item)
        {
            return WemobaShopAndGems.InterceptDrawComItemLinks(shop, item);
        }

        public static void OnPostInitArmDetail(Moba.GameShopingPanelCtrl shop, uint armId)
        {
            WemobaShopAndGems.OnPostInitArmDetail(shop, armId);
        }

        public static void OnPostClearArmDetail(Moba.GameShopingPanelCtrl shop)
        {
            WemobaShopAndGems.OnPostClearArmDetail(shop);
        }

        public static List<MobaResDBMeta.PVPShopRecommendDesc> ApplyPreOrderToCustomRecommendList(List<MobaResDBMeta.PVPShopRecommendDesc> list)
        {
            return WemobaShopAndGems.ApplyPreOrderToCustomRecommendList(list);
        }

        public static void OnShopListStatusUpdated(Moba.GameShopingPanelCtrl shop)
        {
            WemobaShopAndGems.OnShopListStatusUpdated(shop);
        }

        public static void BeginShopRecommendPageScope()
        {
            WemobaShopAndGems.BeginShopRecommendPageScope();
        }

        public static void EndShopRecommendPageScope()
        {
            WemobaShopAndGems.EndShopRecommendPageScope();
        }

        public static void OnPostPopulateQuickItems(Moba.ArmRecommendRule rule, int playerId)
        {
            WemobaShopAndGems.OnPostPopulateQuickItems(rule, playerId);
        }

        public static void OnLocalArmBought(uint armId)
        {
            WemobaShopAndGems.OnLocalArmBought(armId);
        }

        // ==================== v12: LineEffect P0, NavMesh Seal, Surrender Plan 1, ARAM 1908, Map Modes & #102 ====================

        public static bool HandleLineEffectMissingVisual(Moba.Skill.LineEffect node)
        {
            if (node == null || node.mBeginPoint == null || node.mEndPoint == null)
            {
                return false;
            }
            node.mState = Moba.Skill.LineEffect.LEState.GrowEffect;
            node.mNowTime = 0;
            node.mNowScale = 0f;
            node.mGrowNowTime = 0f;
            node.mGrowMaxTime = (float)node.mEffectGrowTime * 1f / 10000f;
            return true;
        }

        public static bool ShouldSkipOnlineNavMeshObstructAvoid()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static bool InterceptSurrenderInit(SurrenderAI ai)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            WemobaSurrenderAndModeRules.OnOnlineSurrenderInit(ai);
            return true;
        }

        public static bool InterceptSurrenderButtonClick()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                WemobaPracticeSandbox.OnSurrenderOrMatchEnding();
                if (MobaGameType.gameType != GameType.SINGLE)
                {
                    MobaGameType.gameType = GameType.SINGLE;
                }
                return false;
            }
            WemobaSurrenderAndModeRules.HandleOnlineSurrenderButtonClick();
            return true;
        }

        public static bool InterceptSurrenderConfirmYes()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                WemobaPracticeSandbox.OnSurrenderOrMatchEnding();
                return false;
            }
            WemobaSurrenderAndModeRules.HandleOnlineSurrenderVoteClick(1);
            return true;
        }

        public static bool InterceptSurrenderConfirmNo()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return false;
            }
            WemobaSurrenderAndModeRules.HandleOnlineSurrenderVoteClick(2);
            return true;
        }

        public static bool InterceptSurrenderAiTick()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static int ResolveInitialHeroLevel(int defaultLevel)
        {
            return WemobaSurrenderAndModeRules.ResolveInitialHeroLevel(defaultLevel);
        }

        public static void OnHeroRespawnOrReborn(Moba.BattleHero hero)
        {
            if (hero != null)
            {
                ResetAimForLifeChange(hero);
                WemobaSurrenderAndModeRules.OnHeroRespawnOrReborn(hero.ActorId);
            }
        }

        public static bool OverrideAramCanBuyArm(Moba.AIPVPArm aiArm, bool origResult)
        {
            if (!BattleUitls.IsRANDOMPVP())
            {
                return origResult;
            }
            if (aiArm == null || aiArm.mActorInfo == null)
            {
                return origResult;
            }
            if (!origResult &&
                aiArm.mActorType == Moba.AIActorType.Tuoguan &&
                aiArm.mRequestBuyItems != null &&
                aiArm.mRequestBuyItems.Count > 0)
            {
                return false;
            }
            BattleActor actor = aiArm.mActorInfo.battleActor;
            if (actor == null && BattleUitls.CurrentBattle != null && BattleUitls.CurrentBattle.ActorManager != null)
            {
                actor = BattleUitls.CurrentBattle.ActorManager.GetActorById(aiArm.GetObjID());
            }
            return WemobaSurrenderAndModeRules.CanHeroTradeInAram(actor);
        }

        public static bool OverrideIs5V5BigMap(bool origResult)
        {
            if (!BattleUitls.Is5v5Mode())
            {
                return false;
            }
            int mid = ChapterDataCache.CurMainlandID;
            if (mid == 1902 || mid == 1913 || mid == 1914)
            {
                return true;
            }
            return origResult;
        }

        public static int RemapMapAdjustStageId(int mapId)
        {
            return (mapId == 1914) ? 1902 : mapId;
        }

        public static int ResolveNatureGrowthMainlandId(int mainlandId)
        {
            return (mainlandId == 1902 || mainlandId == 1903 || mainlandId == 1914) ? 1901 : mainlandId;
        }

        public static int ResolveCloneMainlandIdForTables(int mainlandId)
        {
            return (mainlandId == 1914) ? 1902 : mainlandId;
        }

        public static bool ShouldForceSymmetricNonPlayerOnline()
        {
            return WemobaLanSession.IsOnlineGame;
        }

        public static bool ResolveOnlineInitArmShopPlayerFlag(bool origPlayer)
        {
            return WemobaLanSession.IsOnlineGame ? false : origPlayer;
        }

        public static uint ResolveInitialSpellPoints(ActorInfo actorInfo)
        {
            if (actorInfo != null && actorInfo.RoleData != null && actorInfo.RoleData.Level > 1)
            {
                return (uint)actorInfo.RoleData.Level;
            }
            return 1u;
        }

        public static void OnAfterBattleStageTeamsCreated(Moba.BattleCreator creator)
        {
            if (creator != null && creator.mSavedBattle != null)
            {
                WemobaSurrenderAndModeRules.ApplyAramInitialGoldIfNeeded(creator.mSavedBattle);
            }
        }

        public static void OnOfflineBattleFrameTick()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                WemobaSurrenderAndModeRules.TickOfflineFrame();
            }
        }

        public static void PrepareMap1SymmetricHeroPaths(Moba.BattleCreator creator)
        {
            if (creator == null || creator.mSavedBattle == null)
            {
                return;
            }
            if (creator.mSavedBattle.IsPveMobaMode())
            {
                WemobaSingleplayerCampaign.PopulatePveMobaBirthPositions(creator.mSavedBattle, creator.mSavedBattle.Stage);
                return;
            }
            if (creator.mSavedBattle.IsPVC55Mode())
            {
                return;
            }
            if (CoreEntry.gameContext == null ||
                CoreEntry.gameContext.redHeroSeekPath != null ||
                CoreEntry.gameContext.blueHeroSeekPath != null)
            {
                return;
            }
            if (MobaGameType.gameType != GameType.SINGLE)
            {
                return;
            }
            int mid = ChapterDataCache.CurMainlandID;
            if (mid == 1 || mid == 2 || mid == 3 || mid == 1900 || BattleServerLogicCtrl.iMapID == 1)
            {
                CoreEntry.gameContext.blueHeroSeekPath = new int[] { 1, 2, 1, 2, 1 };
                CoreEntry.gameContext.redHeroSeekPath = new int[] { 3, 4, 3, 4, 3 };
            }
        }

        public static bool InitSpellPointWithCount(Moba.BattleSkillPtSystem sys, ActorInfo actorInfo, uint spellPoint, bool player)
        {
            if (sys == null || actorInfo == null)
            {
                return false;
            }
            uint pts = (spellPoint > 0u) ? spellPoint : 1u;
            sys.AddSpellPoint(actorInfo, pts, player);
            if (!player)
            {
                for (uint i = 0u; i < pts; i++)
                {
                    sys.AIUseSkillPoint(actorInfo, 1u);
                }
            }
            return true;
        }

        public static bool SellArmDeterministicInt(BattleInfo battleInfo, BattleActor owner, uint armId)
        {
            if (battleInfo == null || owner == null || owner.actorInfo == null || armId == 0u)
            {
                return false;
            }
            int objId = (owner.actorInfo.behavior != null) ? owner.actorInfo.behavior.objID : owner.ActorId;
            uint realPrice = battleInfo.GetItemRealPrice(objId, armId);
            uint curMoney = (uint)Math.Max(0, owner.actorInfo.Money);
            int ignoredMoney = 0;
            if (!battleInfo.SellArm(armId, owner.actorInfo, curMoney, ref ignoredMoney))
            {
                return false;
            }
            int refund = (int)(((ulong)realPrice * 3uL) / 4uL);
            if (refund > 0)
            {
                owner.actorInfo.SellMoney += refund;
            }
            return true;
        }

        public static bool InterceptNotifySceneEffect()
        {
            WemobaGraphicsQuality.SafeNotifySceneEffect();
            return true;
        }

        public static void OnPictureTogglePromptIntercept()
        {
            WemobaGraphicsQuality.OnPictureTogglePromptIntercept();
        }

        private static void RecordCompletedOnlineMatchToCareer(int winTeam)
        {
            try
            {
                BattleInfo bi = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
                PvpBattleStatistic stat = (bi != null) ? bi.GetPVCBattleStatistic() : null;
                BattleActor me = BattleUitls.GetOwnerControlledActor();
                bool isWin = (winTeam > 0 && winTeam == WemobaLanSession.MyTeam);
                int durSec = (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null && CoreEntry.uiMgr.DataRoot.gamePlayData != null)
                    ? (int)CoreEntry.uiMgr.DataRoot.gamePlayData.BattleTimeSec : 0;
                if (stat != null)
                {
                    WemobaCareerAndReplay.RecordCompletedMatch(stat, isWin, BattleServerLogicCtrl.iMapID, (int)BattleServerLogicCtrl.matchType, durSec);
                }
                if (me != null && me.actorInfo != null && me.actorInfo.RoleData != null)
                {
                    int maxMulti = 1;
                    if (me.actorInfo.FiveKill > 0) maxMulti = 5;
                    else if (me.actorInfo.FourKill > 0) maxMulti = 4;
                    else if (me.actorInfo.TripleKill > 0) maxMulti = 3;
                    else if (me.actorInfo.DoubleKill > 0) maxMulti = 2;
                    WemobaCareerAndReplay.AccumulateCareerAchievements(
                        isWin, me.actorInfo.MVP,
                        (int)me.actorInfo.RoleData.KillHeroNum,
                        (int)me.actorInfo.RoleData.DeathNum,
                        (int)me.actorInfo.RoleData.AssistNum,
                        maxMulti, me.actorInfo.GodLikeNum > 0);
                }
            }
            catch
            {
            }
        }

        // ==================== Stage C [Pkg 3: SmartAiV3 & Singleplayer Full Suite] ====================

        public static bool InterceptGankGroupFixedUpdate(Moba.BattleAIGankGroupSystem sys)
        {
            return WemobaAiMacroAndBuild.InterceptGankGroupFixedUpdate(sys);
        }

        public static int OverrideSpecificSkillGroup(Moba.BevCondSpecificSkillGroup cond, Moba.BevNodeInputParam input)
        {
            return WemobaAiSkillAndSummoner.OverrideSpecificSkillGroup(cond, input);
        }

        public static void OnBotPreAutoBuy(Moba.AIPVPArm aiArm)
        {
            WemobaAiMacroAndBuild.OnBotPreAutoBuy(aiArm);
        }

        public static void OnPostBattleHeroInit(Moba.BattleHero hero)
        {
            WemobaAiSkillAndSummoner.EnsureBotSummonerSkills(hero);
            WemobaOfflineCustomRoom.ApplyBossRaidMultiplierIfEnabled(hero);
        }

        public static bool ShouldSkipLocalDriverUpdate()
        {
            return WemobaPracticeSandbox.ShouldSkipLocalDriverUpdate()
                || WemobaPveSandbox.ShouldSkipLocalDriverUpdate();
        }

        public static void OnLocalDriverTick()
        {
            WemobaPracticeSandbox.OnLocalDriverTick();
            WemobaPveSandbox.OnLocalDriverTick();
            WemobaSingleplayerCampaign.TickOfflineAllyAfkHandicap();
        }

        public static void OnLocalDriverDeInit()
        {
            WemobaGraphicsQuality.SetLocalDriverPending(false);
            WemobaPracticeSandbox.ResetOnBattleExit();
            WemobaPveSandbox.OnBattleExit();
            WemobaSingleplayerCampaign.ResetOfflineAllyAfkMatchState();
            try
            {
                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.blueHeroSeekPath = null;
                    CoreEntry.gameContext.redHeroSeekPath = null;
                }
            }
            catch
            {
            }
        }

        public static void OnGamePlayAwakeSandbox(GamePlay gp)
        {
            WemobaPracticeSandbox.OnGamePlayAwake(gp);
        }

        public static void OnGamePlayUpdate()
        {
            WemobaPracticeSandbox.TickUi();
            WemobaPveSandbox.OnGamePlayUpdate();
        }

        public static void OnMainEntryShowPkg3(MainEntryCtrl ctrl)
        {
            WemobaSingleplayerCampaign.SanitizeBotNamePool();
            WemobaSingleplayerCampaign.CleanMainEntryDeadButtons(ctrl);
            WemobaHomeThemeDrawer.AttachToMainEntry(ctrl);
        }

        public static void OnQualifyingShowPkg3(QualifyingSystemCtrl ctrl)
        {
            WemobaSingleplayerCampaign.CleanQualifyingDeadButtons(ctrl);
        }

        public static void OnChallengePanelShow(ChallengePanelCtrl ctrl)
        {
            WemobaSingleplayerCampaign.OnChallengePanelShow(ctrl);
        }

        public static void OnSystemSettingsShow(SystemSetingsCtrl ctrl)
        {
            WemobaHomeThemeDrawer.CloseDrawerIfOpen();
            WemobaHomeBgSettingsUi.AttachToSystemSettings(ctrl);
            WemobaHighRefreshRate.AttachToSystemSettings(ctrl);
            WemobaGraphicsQuality.SyncSystemSettingsToggles(ctrl);
        }

        public static bool InterceptSectionSaodang(SectionInfoCtrl ctrl)
        {
            return WemobaSingleplayerCampaign.InterceptSectionSaodang(ctrl, 1);
        }

        public static bool InterceptSectionSaodangTen(SectionInfoCtrl ctrl)
        {
            return WemobaSingleplayerCampaign.InterceptSectionSaodang(ctrl, 10);
        }

        public static void OnPveMobaBeginBattle(Moba.PVEMobaBattle battle)
        {
            WemobaSingleplayerCampaign.OnPveMobaBeginBattle(battle);
        }

        public static void OnPveMobaFixedUpdate(Moba.PVEMobaBattle battle)
        {
            WemobaSingleplayerCampaign.OnPveMobaFixedUpdate(battle);
        }

        public static void OnPveMobaDeInit(Moba.PVEMobaBattle battle)
        {
            WemobaSingleplayerCampaign.OnPveMobaDeInit(battle);
        }

        public static bool InterceptSendGetRecordData()
        {
            return WemobaCareerAndReplay.InterceptSendGetRecordData();
        }

        public static bool InterceptSendSaveRecordData(int recordIdx, bool save)
        {
            return WemobaCareerAndReplay.InterceptSendSaveRecordData(recordIdx, save);
        }

        public static void OnPostRoleInfoUpdate(PVPRoleInfoCtrl ctrl)
        {
            if (RoleInfoCache.PvpAchievementInfo != null)
            {
                WemobaCareerAndReplay.HydrateRoleAchievementInfo(RoleInfoCache.PvpAchievementInfo);
            }
        }

        public static void OnPostQualifyingSetRankInfo()
        {
            if (RoleInfoCache.PvpAchievementInfo != null)
            {
                WemobaCareerAndReplay.HydrateRoleAchievementInfo(RoleInfoCache.PvpAchievementInfo);
            }
        }

        public static void OnPostRankedLocalLoad(PvpAchievementInfoCS info)
        {
            if (info != null)
            {
                WemobaCareerAndReplay.HydrateRoleAchievementInfo(info);
            }
        }

        public static bool InterceptOpenNewLearn()
        {
            return WemobaSingleplayerCampaign.InterceptSchoolEntryClick();
        }

        public static void OnLocalMiniMapSignal(int signalId, int posX_D4, int posZ_D4)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            BattleActor player = BattleUitls.GetOwnerControlledActor();
            if (player == null || player.Team == null) return;
            WemobaAiMacroAndBuild.NotifyTeamSignal((int)player.Team.m_TeamType, player.ActorId, signalId, posX_D4, posZ_D4);
        }

        public static void OnLocalFastChatSignal(int signalId)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            BattleActor player = BattleUitls.GetOwnerControlledActor();
            if (player == null || player.Team == null || player.actorInfo == null) return;
            LogicVector3 p = player.actorInfo.Position;
            WemobaAiMacroAndBuild.NotifyTeamSignal((int)player.Team.m_TeamType, player.ActorId, signalId, p.x, p.z);
        }

        private static GameType _savedOfflineGameType = GameType.SINGLE;

        public static void OnPrePvcBattleFinished()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                WemobaPracticeSandbox.CleanupBeforeSettlement();
                _savedOfflineGameType = MobaGameType.gameType;
                PVCMobaBattle pvc = BattleUitls.CurrentBattle as PVCMobaBattle;
                BattleResult result = pvc == null ? null : pvc.GetBattleResult();
                _offlineSurrender = _savedOfflineGameType == GameType.SINGLE && result != null &&
                    result.BattleWinType == BattleWinType.SURRENDER;
                if (_offlineSurrender)
                {
                    // Even a full local 5v5 must never switch to PVP and await CSFinishPvpBattleRes.
                    BattleServerLogicCtrl.Default = false;
                    BattleServerLogicCtrl.finishPvpBattleRes = null;
                    WemobaLanRoomOverlay.EnsureCreated();
                }
                if (BattleServerLogicCtrl.Default &&
                    (BattleServerLogicCtrl.defaultPlayers == null || BattleServerLogicCtrl.defaultPlayers.Count < 10))
                {
                    BattleServerLogicCtrl.Default = false;
                }
            }
        }

        public static void OnPostPvcBattleFinished(Moba.BattlePvcMobaResultEvaluator eval)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                if (_savedOfflineGameType == GameType.SINGLE && MobaGameType.gameType != GameType.SINGLE)
                {
                    MobaGameType.gameType = GameType.SINGLE;
                }
                BattleServerLogicCtrl.finishPvpBattleRes = null;
            }
            if (WemobaLanSession.IsOnlineGame || eval == null) return;
            if (WemobaPracticeSandbox.IsSandboxSession || WemobaPracticeSandbox.HasUsedCheatThisMatch) return;
            try
            {
                BattleInfo bi = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
                PvpBattleStatistic stat = (bi != null) ? bi.GetPVCBattleStatistic() : null;
                BattleActor me = BattleUitls.GetOwnerControlledActor();
                bool isWin = false;
                if (eval.Result != null && me != null && me.Team != null)
                {
                    if (me.Team.m_TeamType == BattleTeamType.TeamType_Blue)
                        isWin = (eval.Result.ResultType == BattleResultType.BlueWin);
                    else
                        isWin = (eval.Result.ResultType == BattleResultType.RedWin);
                }
                int durSec = (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null && CoreEntry.uiMgr.DataRoot.gamePlayData != null)
                    ? (int)CoreEntry.uiMgr.DataRoot.gamePlayData.BattleTimeSec : 0;
                if (stat != null)
                {
                    WemobaCareerAndReplay.RecordCompletedMatch(stat, isWin, BattleServerLogicCtrl.iMapID, (int)BattleServerLogicCtrl.matchType, durSec);
                }
                if (me != null && me.actorInfo != null && me.actorInfo.RoleData != null)
                {
                    int maxMulti = 1;
                    if (me.actorInfo.FiveKill > 0) maxMulti = 5;
                    else if (me.actorInfo.FourKill > 0) maxMulti = 4;
                    else if (me.actorInfo.TripleKill > 0) maxMulti = 3;
                    else if (me.actorInfo.DoubleKill > 0) maxMulti = 2;
                    WemobaCareerAndReplay.AccumulateCareerAchievements(
                        isWin, me.actorInfo.MVP,
                        (int)me.actorInfo.RoleData.KillHeroNum,
                        (int)me.actorInfo.RoleData.DeathNum,
                        (int)me.actorInfo.RoleData.AssistNum,
                        maxMulti, me.actorInfo.GodLikeNum > 0);
                }
            }
            catch
            {
            }
        }

        public static void OnPostTickAdventureSettlement(Moba.Battle battle)
        {
            if (battle == null || CoreEntry.gameContext == null || CoreEntry.gameContext.battleInfo == null) return;
            if (WemobaSingleplayerCampaign.CheckProtectFriendlyDefeat(battle))
            {
                return;
            }
            MOBAProtocol.CSMainlandFinishRes res = CoreEntry.gameContext.battleInfo.mainlandFinishRes;
            if (res != null && res.bStar > 0)
            {
                int starMask = WemobaSingleplayerCampaign.ResolveAdventureStarMask(battle, (int)res.wMainlandID);
                if (starMask > (int)res.bStar)
                {
                    res.bStar = (byte)starMask;
                }
            }
        }

        public static void OnPostRestoreAdventureProgress()
        {
            WemobaSingleplayerCampaign.ApplySavedStarsOnRestore();
        }

        public static bool ShouldBlockPvcSpawnMinion(int actorType)
        {
            return actorType == 1 && !WemobaLanSession.IsOnlineGame && WemobaPracticeSandbox.ShouldBlockMinionSpawn();
        }

        public static int ResolvePveMobaMonsterHeroId(int actorType, int resId)
        {
            if (actorType == 0 && resId >= 1000)
            {
                return WemobaSingleplayerCampaign.ResolvePveMobaHeroRoleId(resId);
            }
            return resId;
        }

        public static bool OverrideSavedMatchListFull(bool origResult)
        {
            return WemobaCareerAndReplay.IsSavedMatchListFull();
        }

        public static string OverrideResMapDictXml(string origXml)
        {
            string ov;
            if (WemobaDataOverlay.TryGetMapDictXmlOverride(out ov) && !string.IsNullOrEmpty(ov))
            {
                return ov;
            }
            return origXml;
        }

        public static void OnPostRestoreLocalBuilds(DefineEquipMgr mgr)
        {
            WemobaShopAndGems.EnsureExtraHeroLocalBuildsRestored(mgr);
        }

        // ==================== Batch 6-Bug Fixes: Jungle LOS, Tower Escape Recovery, Clown Puppet, Challenge Jump ====================

        public static bool HasWallObstructBetween(BattleActor a, BattleActor b)
        {
            if (a == null || b == null || a.actorInfo == null || b.actorInfo == null ||
                a.OwnerBattle == null || a.OwnerBattle.mMeshMap == null)
            {
                return false;
            }
            try
            {
                return a.OwnerBattle.mMeshMap.HasObstructBetween(
                    a.actorInfo.Position.ToFloat(),
                    b.actorInfo.Position.ToFloat());
            }
            catch
            {
                return false;
            }
        }

        public static int OverrideHeroCondSeekTarget(Moba.BevHeroCondSeekTarget cond, Moba.BevNodeInputParam input)
        {
            BattleActor owner = (input != null) ? input.owner : null;
            if (owner != null && !owner.IsInvalid && owner.actorInfo != null &&
                owner.ActorType == 0 && owner.OwnerBattle != null &&
                owner.m_AISystem != null && owner.AIActorAIVisual != null &&
                IsHumanControlledOperationActor(owner))
            {
                bool eligible = WemobaLanSession.IsOnlineGame
                    ? WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame
                    : (!IsOfflineNonPvpMode(owner.OwnerBattle) &&
                       !owner.OwnerBattle.IsAutoBattle() &&
                       !BattleUitls.IsArenaMode());

                if (eligible &&
                    (owner.mTomatoMgr == null ||
                     (owner.mTomatoMgr.CanAISwitchTarget() && !owner.mTomatoMgr.ImpactAiMove())))
                {
                    AISystem ai = owner.m_AISystem;
                    AICmdSystem commands = ai.GetAICmdSystem();
                    CmdCastSkillParam cast = input.cmdCastSkillParam;
                    bool hasCast = commands != null &&
                                   (commands.HasCurFrameCmd(Bev_Command.BEVCMD_CASTSKILL) ||
                                    commands.HasDelayFrameCmd(Bev_Command.BEVCMD_CASTSKILL));
                    bool nonNormal = hasCast && cast != null && cast.mobaSkill != null && !cast.mobaSkill.IsNormalSkill();
                    bool basic = ai.GetAutoFlag(Bev_AIAutoControlType.BEV_AUTO_NORMALSKILL) ||
                                 (hasCast && cast != null && cast.mobaSkill != null && cast.mobaSkill.IsNormalSkill());
                    if (basic && !nonNormal)
                    {
                        if (owner.IsCmdMoving() || (commands != null &&
                            (commands.HasCurFrameCmd(Bev_Command.BEVCMD_MOVEPOS) ||
                             commands.HasDelayFrameCmd(Bev_Command.BEVCMD_MOVEPOS)))) return 0;
                        if (!CanBasicAttackSeek(owner, owner.AIActorAIVisual.GetTarget()))
                        {
                            StopBasicAttackIntent(owner);
                            return 0;
                        }
                        return -1;
                    }
                }
            }
            return WemobaSmartAiV2.OverrideHeroCondSeekTarget(cond, input);
        }

        public static void OnBevActionEscapeExecute(Moba.BevActionEscape node, Moba.BevNodeInputParam input)
        {
            WemobaSmartAiV2.TickEscapeStallRecovery(node, input);
        }

        public static void OnSyncSummonFrameTick(Moba.BattleSyncSummon summon)
        {
            WemobaHeroFixes.EnforceSyncSummonLeash(summon);
        }

        public static void EnforceCheckSummonDistFrameTick(MAMI_Logic.CheckSummonDistLocal check)
        {
            WemobaHeroFixes.EnforceCheckSummonDistFrameTick(check);
        }

        public static void EnforceCheckSummonDistOnExit(MAMI_Logic.CheckSummonDistLocal check)
        {
            WemobaHeroFixes.EnforceCheckSummonDistOnExit(check);
        }

        public static void OnPostGodxRestoreChallenge()
        {
            WemobaSingleplayerCampaign.RestoreChallengeProgressOffline();
        }

        public static int OverrideGodxStartChallenge(PVEHeroSelecetCtrl ctrl)
        {
            return WemobaSingleplayerCampaign.OverrideGodxStartChallenge(ctrl);
        }

        public static bool InterceptGodxFinishChallenge()
        {
            return WemobaSingleplayerCampaign.InterceptGodxFinishChallenge();
        }

        public static void OnPostGodxReset()
        {
            WemobaSingleplayerCampaign.OnGodxResetChallenge();
            WemobaSingleplayerCampaign.ResetOfflineReviveState();
            WemobaPveSandbox.ResetAllConfig();
        }

        public static int OverrideChallengeJumpStartDestID()
        {
            return WemobaSingleplayerCampaign.ResolveOfflineChallengeJumpDestId();
        }

        public static int OverrideChallengeJumpGetScore()
        {
            return WemobaSingleplayerCampaign.ResolveOfflineChallengeJumpScore();
        }

        public static int OverrideChallengeJumpStartDestGroup()
        {
            return WemobaSingleplayerCampaign.ResolveOfflineChallengeJumpGroup();
        }

        public static int OverrideChallengeJumpStartDestSubGroup()
        {
            return WemobaSingleplayerCampaign.ResolveOfflineChallengeJumpSubGroup();
        }

        public static void OnPostPveHeroSelectUpdateToolPanel(PVEHeroSelecetCtrl ctrl)
        {
            WemobaSingleplayerCampaign.OnPostPveHeroSelectUpdateToolPanel(ctrl);
            WemobaPveSandbox.OnPveHeroSelectUpdateTool(ctrl);
        }

        public static bool InterceptPveToolItemOnBuy(PVEToolItemCtrl ctrl, GameObject go)
        {
            return WemobaSingleplayerCampaign.InterceptPveToolItemOnBuy(ctrl, go);
        }

        public static bool InterceptBacktMatchRes(ulong roomId, string url)
        {
            return WemobaSingleplayerCampaign.TryConsumeOfflineChallengeJump();
        }

        // ==================== v16: Drag-Cast Protection & First-Match Cold-Start Prewarm ====================

        public static bool ShouldDeferBevActionMovingMovePath(Moba.BevActionMoving moving, Moba.BevNodeInputParam input)
        {
            return WemobaHeroFixes.ShouldDeferBevActionMovingMovePath(moving, input);
        }

        public static bool ShouldSkipBevActionMovingChangeDir(Moba.BevNodeInputParam input)
        {
            return WemobaHeroFixes.ShouldSkipBevActionMovingChangeDir(input);
        }

        public static void OnPostAISystemCmdSkillClearMovePos(Moba.AISystem ai, Moba.BattleInput input)
        {
            WemobaHeroFixes.OnPostAISystemCmdSkillClearMovePos(ai, input);
        }

        public static void OnTransActionBeforeFinishBattleAll(Battle loadingBattle)
        {
            WemobaBattlePrewarmer.RunPrewarmUnderLoading(loadingBattle);
        }

        public static bool ShouldSkipPostLoadingBattleGC(MAMI.TransAction ta)
        {
            // DoLoadBattleRes already ran Resources.UnloadUnusedAssets() + GC.Collect() under Loading;
            // skip the redundant STW on the exact reveal frame in Battle scenes.
            return ta != null && ta.currentSceneType == SceneType.Battle;
        }

        // ==================== W4-1 / W4-2 / W4-3: 1.14.0 Backports, Offline PVE Revive & Challenge Sandbox ====================

        public static bool InterceptGodxNextChallenge(bool unused)
        {
            return WemobaSingleplayerCampaign.InterceptGodxNextChallenge(unused);
        }

        public static void OnAfterLoadTdrFinish(GameDataMgr dm)
        {
            WemobaDataOverlay.InjectBackportedTdrRows(dm);
        }

        public static void OnPostBindAdventurePlayer(Moba.Battle battle)
        {
            WemobaSingleplayerCampaign.OnPostBindAdventurePlayer(battle);
        }

        public static bool InterceptOfflineAllDeadSettlement(Moba.Battle battle)
        {
            return WemobaSingleplayerCampaign.InterceptOfflineAllDeadSettlement(battle);
        }

        public static void OnPostPveHeroDead(Moba.BattleActor owner)
        {
            WemobaSingleplayerCampaign.OnPostPveHeroDead(owner);
        }

        public static bool InterceptOfflinePveReviveRequest(int type, int objId)
        {
            return WemobaSingleplayerCampaign.InterceptOfflinePveReviveRequest(type, objId);
        }

        public static bool InterceptOfflinePveCancelReviveReq()
        {
            return WemobaSingleplayerCampaign.InterceptOfflinePveCancelReviveReq();
        }

        public static void OnGamePlayPveAwake(GamePlayPVE gp)
        {
            WemobaPveSandbox.OnGamePlayPveAwake(gp);
        }

        public static bool AllowPveCloneDuplicate(bool hashSetAdded)
        {
            if (hashSetAdded) return true;
            return WemobaPveSandbox.IsOfflinePveSelectScene();
        }

        public static bool InterceptGamePlayPvePlayerPostInit(GamePlayPVE gp, MAMI_Logic.ActorInfo actorInfo)
        {
            return WemobaPveSandbox.InterceptGamePlayPvePlayerPostInit(gp, actorInfo);
        }

        public static void OnPostGamePlayPveHeroChange(GamePlayPVE gp, Moba.BattlePlayer player)
        {
            WemobaPveSandbox.OnPostGamePlayPveHeroChange(gp, player);
        }

        public static void OnPostMobaGamePlayDataHeroChange(MAMI.MobaGamePlayData data, Moba.BattlePlayer player)
        {
            WemobaPveSandbox.OnPostMobaGamePlayDataHeroChange(data, player);
        }
    }
}
