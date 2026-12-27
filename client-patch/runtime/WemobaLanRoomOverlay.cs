using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Headless background network poller &amp; lifecycle host.
    /// Pure official native NGUI only: zero legacy immediate-mode HUD,
    /// zero custom floating windows, zero top status bar, and zero AI toggle button.
    /// </summary>
    public sealed class WemobaLanRoomOverlay : MonoBehaviour
    {
        public static WemobaLanRoomOverlay Instance;
        private static float _lastResumeHandledTime = -10f;
        private static float _lastPingHudTickTime = -10f;
        private static PingDelay _sanitizedPingDelayInstance = null;
        private static int _lastPingDisplayedValue = -999;

        public static void EnsureAttached()
        {
            EnsureCreated();
        }

        public static void EnsureCreated()
        {
            if (Instance != null) return;
            GameObject go = new GameObject("__WemobaLanRuntime__");
            UnityEngine.Object.DontDestroyOnLoad(go);
            Instance = (WemobaLanRoomOverlay)go.AddComponent(typeof(WemobaLanRoomOverlay));
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                UnityEngine.Object.Destroy(gameObject);
                return;
            }
            Instance = this;
            UnityEngine.Object.DontDestroyOnLoad(gameObject);
            WemobaLanSession.LoadPrefsIfNeeded();
        }

        private void Update()
        {
            LanHooks.TickPostBattleExitWatchdog();
            // During active online battles, WemobaLanLockstepDriver.OnUpdate() polls once per render frame
            // before stepping logic, avoiding redundant lock contention on WemobaLanSocket._sync.
            if (!WemobaLanSession.IsOnlineGame || Moba.BattleDriver.Instance == null)
            {
                WemobaLanSession.PollNetwork();
            }
            WemobaLanNativeRoomUI.Tick();
            WemobaOfflineCustomRoom.Tick();
            LanHooks.TickPendingColdStartNotice();
            LanHooks.TickHoldNormalAttack();
            TickNativeInBattlePingHud();
            WemobaBattleRenderGuard.ReleaseRetired();
        }

        // ShowPackStat dereferences six labels unconditionally. Suspend its timer only.
        private static readonly System.Reflection.FieldInfo StatInterval = typeof(PingDelay).GetField(
            "statInterval", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static PingDelay _mutedStats;
        private static object _oldInterval;

        private static void MuteStats(PingDelay pd)
        {
            if (StatInterval == null || object.ReferenceEquals(pd, _mutedStats)) return;
            if (_mutedStats != null) StatInterval.SetValue(_mutedStats, _oldInterval);
            _mutedStats = null;
            if (pd == null || pd.statPanel == null || pd.statPanel.activeInHierarchy) return;
            _oldInterval = StatInterval.GetValue(pd);
            StatInterval.SetValue(pd, float.MaxValue);
            _mutedStats = pd;
        }

        private static void TickNativeInBattlePingHud()
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                MuteStats(null);
                if (_sanitizedPingDelayInstance != null)
                {
                    _sanitizedPingDelayInstance = null;
                    _lastPingDisplayedValue = -999;
                }
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (now - _lastPingHudTickTime < 0.5f)
            {
                return;
            }
            _lastPingHudTickTime = now;

            PingDelay pd = PingDelay.Instance;
            if (pd == null)
            {
                return;
            }

            try
            {
                MuteStats(pd.statPanel != null && !pd.statPanel.activeInHierarchy ? pd : null);
                if (pd.delayPanel != null && !pd.delayPanel.activeSelf)
                {
                    pd.delayPanel.SetActive(true);
                }

                if (pd.delayTime != null && pd.delayTime.gameObject != null && !pd.delayTime.gameObject.activeSelf)
                {
                    pd.delayTime.gameObject.SetActive(true);
                }

                if (pd.delaySprite != null && pd.delaySprite.gameObject != null)
                {
                    if (!pd.delaySprite.gameObject.activeSelf)
                    {
                        pd.delaySprite.gameObject.SetActive(true);
                    }
                    if (_sanitizedPingDelayInstance != pd)
                    {
                        Collider col = pd.delaySprite.gameObject.GetComponent(typeof(Collider)) as Collider;
                        if (col != null)
                        {
                            col.enabled = false;
                        }
                        UIEventListener listener = UIEventListener.Get(pd.delaySprite.gameObject);
                        if (listener != null)
                        {
                            listener.onClick = null;
                        }
                        _sanitizedPingDelayInstance = pd;
                        _lastPingDisplayedValue = -999;
                    }
                }
                else if (_sanitizedPingDelayInstance != pd)
                {
                    _sanitizedPingDelayInstance = pd;
                    _lastPingDisplayedValue = -999;
                }

                WemobaLanSocket sock = WemobaLanSession.Socket;
                bool connected = (sock != null && sock.IsConnected);
                int displayMs;
                Color tint;
                if (!connected)
                {
                    displayMs = -1;
                    tint = Color.grey;
                }
                else
                {
                    int rawRtt = sock.RttMs;
                    displayMs = (rawRtt <= 0) ? 1 : ((rawRtt > 4000) ? 4000 : rawRtt);
                    if (displayMs < 150)
                    {
                        tint = Color.green;
                    }
                    else if (displayMs < 250)
                    {
                        tint = Color.yellow;
                    }
                    else if (displayMs < 1000)
                    {
                        tint = Color.red;
                    }
                    else
                    {
                        tint = Color.grey;
                    }
                }

                if (displayMs != _lastPingDisplayedValue)
                {
                    _lastPingDisplayedValue = displayMs;
                    if (pd.delayTime != null)
                    {
                        pd.delayTime.text = connected ? displayMs.ToString() + "ms" : "重连中";
                        pd.delayTime.color = tint;
                    }
                    if (pd.delaySprite != null)
                    {
                        pd.delaySprite.color = tint;
                    }
                }
            }
            catch
            {
            }
        }

        private void OnApplicationPause(bool paused)
        {
            WemobaLanSession.Socket.SetBackgroundPaused(paused);
            if (!paused)
            {
                WemobaBattleRenderGuard.RequestCheck("resume");
                LanHooks.ApplyFrameRateAndVSync();
                LanHooks.ReassertAndroidFullscreenAndCutout(true);
                HandleResumeFromBackground();
            }
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (hasFocus)
            {
                WemobaBattleRenderGuard.RequestCheck("focus");
                LanHooks.ApplyFrameRateAndVSync();
                WemobaLanSession.Socket.SetBackgroundPaused(false);
                LanHooks.ReassertAndroidFullscreenAndCutout(true);
                HandleResumeFromBackground();
            }
        }

        private static void HandleResumeFromBackground()
        {
            WemobaLanSession.Socket.SetBackgroundPaused(false);
            float now = Time.realtimeSinceStartup;
            if (now - _lastResumeHandledTime < 0.5f)
            {
                return;
            }
            _lastResumeHandledTime = now;
            if (!WemobaLanSession.Socket.IsConnected)
            {
                if (WemobaLanSession.IsOnlineGame && !WemobaLanSession.MatchEndReported)
                {
                    WemobaLanSession.TriggerForegroundReconnect();
                }
                return;
            }
            if (WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame)
            {
                WemobaLanSession.Socket.OnResumeFromBackground();
            }
            if (WemobaLanSession.IsOnlineGame && !WemobaLanSession.MatchEndReported)
            {
                if (WemobaLanSession.HighestReceivedFrame > WemobaLanSession.LastExecutedFrame + 2u)
                {
                    WemobaLanSession.SendReplayReq(WemobaLanSession.LastExecutedFrame + 1u, 0);
                }
            }
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                WemobaLanSession.Socket.Disconnect();
                Instance = null;
            }
        }
    }
}
