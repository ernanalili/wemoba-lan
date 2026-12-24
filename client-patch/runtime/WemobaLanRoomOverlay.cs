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
            WemobaLanSession.PollNetwork();
            WemobaLanNativeRoomUI.Tick();
            LanHooks.TickPendingColdStartNotice();
            LanHooks.TickHoldNormalAttack();
        }

        private void OnApplicationPause(bool paused)
        {
            WemobaLanSession.Socket.SetBackgroundPaused(paused);
            if (!paused)
            {
                LanHooks.ReassertAndroidFullscreenAndCutout(true);
                HandleResumeFromBackground();
            }
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (hasFocus)
            {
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
