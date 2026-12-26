using System;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 大厅【系统设置】（SystemSetingsCtrl）首页背景切换、冬季飘雪/红福开关与大厅主题 BGM 切换 UI 挂接器。
    /// 专属复用三个已停服闲置按钮，与现有设置项零冲突：
    /// - ctrl.m_OfficialButton       -> 10 套官方动态首页背景 + 随机轮播循环切换
    /// - ctrl.m_PlatformActiveButton -> 冬季飘雪与底栏红福积雪装饰实时开关
    /// - ctrl.m_PrivacyButton        -> 4 套官方实测有声大厅/登录主题 BGM 实时切换（经典/春节/圣诞/一周年）
    /// 严格遵守 Unity 4.6.7p3 / Mono 2.0 工程铁律（零 MonoBehaviour、零 OnGUI、零泛型 MethodSpec、零 Delegate.op_Equality）。
    /// </summary>
    public static class WemobaHomeBgSettingsUi
    {
        private const string PrefBgmThemeKey = "wemoba_lobby_bgm_theme_v1";

        private static readonly string[] BgmShortNames = new string[]
        {
            "经典原版",
            "春节节日",
            "圣诞主题",
            "一周年"
        };

        private static readonly string[] BgmInterfacePaths = new string[]
        {
            "AudioEvent/Music/Interface",
            "AudioEvent/Music/Interface_festival",
            "AudioEvent/Music/Interface_christmas",
            "AudioEvent/Music/Interface_birthday"
        };

        private static readonly string[] BgmLoginPaths = new string[]
        {
            "AudioEvent/Music/Login",
            "AudioEvent/Music/Login_festival",
            "AudioEvent/Music/Login_christmas",
            "AudioEvent/Music/Login_birthday"
        };

        private static bool _bgmLoaded = false;
        private static int _bgmThemeIdx = 0;

        private static UILabel _bgBtnLabel;
        private static UILabel _winterFxBtnLabel;
        private static UILabel _bgmBtnLabel;

        private static void EnsureBgmLoaded()
        {
            if (_bgmLoaded) return;
            _bgmLoaded = true;
            try
            {
                int raw = PlayerPrefs.GetInt(PrefBgmThemeKey, 0);
                _bgmThemeIdx = (raw >= 0 && raw < BgmInterfacePaths.Length) ? raw : 0;
            }
            catch
            {
                _bgmThemeIdx = 0;
            }
        }

        public static int GetSavedBgmTheme()
        {
            EnsureBgmLoaded();
            return _bgmThemeIdx;
        }

        public static void ApplySavedLobbyBgm(bool playNowIfInLobby)
        {
            EnsureBgmLoaded();
            try
            {
                string uiBgm = BgmInterfacePaths[_bgmThemeIdx];
                string loginBgm = BgmLoginPaths[_bgmThemeIdx];
                AudioDef.PATH_BGM_UI_BMG = uiBgm;
                AudioDef.PATH_BGM_MUSIC_LOGIN = loginBgm;

                if (playNowIfInLobby && BattleUitls.CurrentBattle == null && CoreEntry.bgmMgr != null)
                {
                    CoreEntry.bgmMgr.PlayBGM(uiBgm);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] ApplySavedLobbyBgm failed: " + ex.Message);
            }
        }

        public static void AttachToSystemSettings(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null)
            {
                return;
            }

            try
            {
                // 1. Repurpose dead Tencent Official website button -> 10-bg + Rotate cycle
                UIButton bgBtn = ctrl.m_OfficialButton;
                if (bgBtn != null && bgBtn.gameObject != null)
                {
                    bgBtn.gameObject.SetActive(true);
                    if (bgBtn.onClick != null)
                    {
                        bgBtn.onClick.Clear();
                    }
                    UIEventListener ev = UIEventListener.Get(bgBtn.gameObject);
                    if (ev != null)
                    {
                        ev.onClick = new UIEventListener.VoidDelegate(OnCycleHomeBgClicked);
                    }
                    UILabel lbl = bgBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                    _bgBtnLabel = lbl;
                    if (lbl != null)
                    {
                        lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                    }
                }

                // 2. Repurpose hidden PlatformActive button -> Winter Snow & Red-Fu FX toggle
                //    Note: SystemSetingsCtrl.InitBaseInfoButton() unconditionally sets m_PlatformActiveButton inactive.
                UIButton fxBtn = ctrl.m_PlatformActiveButton;
                if (fxBtn != null && fxBtn.gameObject != null)
                {
                    fxBtn.gameObject.SetActive(true);
                    if (fxBtn.onClick != null)
                    {
                        fxBtn.onClick.Clear();
                    }
                    UIEventListener ev = UIEventListener.Get(fxBtn.gameObject);
                    if (ev != null)
                    {
                        ev.onClick = new UIEventListener.VoidDelegate(OnToggleWinterFxClicked);
                    }
                    UILabel lbl = ctrl.m_PlatformActiveLabel;
                    if (lbl == null)
                    {
                        lbl = fxBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                    }
                    _winterFxBtnLabel = lbl;
                    if (lbl != null)
                    {
                        lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                    }
                }

                // 3. Repurpose dead Privacy button -> 4-theme Official Lobby/Login BGM switcher
                UIButton bgmBtn = ctrl.m_PrivacyButton;
                if (bgmBtn != null && bgmBtn.gameObject != null)
                {
                    bgmBtn.gameObject.SetActive(true);
                    if (bgmBtn.onClick != null)
                    {
                        bgmBtn.onClick.Clear();
                    }
                    UIEventListener ev = UIEventListener.Get(bgmBtn.gameObject);
                    if (ev != null)
                    {
                        ev.onClick = new UIEventListener.VoidDelegate(OnCycleLobbyBgmClicked);
                    }
                    UILabel lbl = bgmBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                    _bgmBtnLabel = lbl;
                    if (lbl != null)
                    {
                        lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                    }
                }

                RefreshLabels();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] AttachToSystemSettings failed: " + ex.Message);
            }
        }

        private static void OnCycleHomeBgClicked(GameObject go)
        {
            try
            {
                int curMode = WemobaHomeBgSwitcher.GetSavedMode();
                int count = WemobaHomeBgSwitcher.BgCount;
                int nextMode;
                if (curMode == WemobaHomeBgSwitcher.ModeRotateAll)
                {
                    nextMode = 0;
                }
                else if (curMode >= 0 && curMode < count - 1)
                {
                    nextMode = curMode + 1;
                }
                else
                {
                    nextMode = WemobaHomeBgSwitcher.ModeRotateAll;
                }

                WemobaHomeBgSwitcher.SetSavedMode(nextMode);

                string targetBgKey = (nextMode == WemobaHomeBgSwitcher.ModeRotateAll)
                    ? WemobaHomeBgSwitcher.AdvanceAndPickRotateBgKey()
                    : WemobaHomeBgSwitcher.GetBgKeyByIndex(nextMode);

                bool liveSwapped = WemobaHomeBgSwitcher.ApplyHomeBgLive(targetBgKey);
                RefreshLabels();

                string fullName = WemobaHomeBgSwitcher.GetBgFullNameByKey(targetBgKey);
                string tip;
                if (nextMode == WemobaHomeBgSwitcher.ModeRotateAll)
                {
                    tip = liveSwapped
                        ? ("首页背景：随机轮播（当前：" + fullName + "，每次启动自动切换）")
                        : ("首页背景：随机轮播（下次返回首页/重启生效）");
                }
                else
                {
                    tip = liveSwapped
                        ? ("首页背景：" + fullName + "（已实时生效）")
                        : ("首页背景：" + fullName + "（返回首页生效）");
                }
                ShowToast(tip);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] OnCycleHomeBgClicked failed: " + ex.Message);
            }
        }

        private static void OnToggleWinterFxClicked(GameObject go)
        {
            try
            {
                bool nextEnabled = !WemobaHomeBgSwitcher.IsWinterFestivalFxEnabled();
                bool liveApplied = WemobaHomeBgSwitcher.SetWinterFestivalFxEnabled(nextEnabled);
                RefreshLabels();

                string suffix = liveApplied ? "（已实时生效）" : "（返回首页生效）";
                string tip = nextEnabled
                    ? ("冬季飘雪与红福装饰：已开启" + suffix)
                    : ("冬季飘雪与红福装饰：已关闭" + suffix);
                ShowToast(tip);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] OnToggleWinterFxClicked failed: " + ex.Message);
            }
        }

        private static void OnCycleLobbyBgmClicked(GameObject go)
        {
            try
            {
                EnsureBgmLoaded();
                _bgmThemeIdx = (_bgmThemeIdx + 1) % BgmInterfacePaths.Length;
                try
                {
                    PlayerPrefs.SetInt(PrefBgmThemeKey, _bgmThemeIdx);
                    PlayerPrefs.Save();
                }
                catch
                {
                }
                ApplySavedLobbyBgm(true);
                RefreshLabels();
                ShowToast("大厅主题音乐：" + BgmShortNames[_bgmThemeIdx] + "（已实时切换）");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBgSettingsUi] OnCycleLobbyBgmClicked failed: " + ex.Message);
            }
        }

        private static void RefreshLabels()
        {
            if (_bgBtnLabel != null)
            {
                int mode = WemobaHomeBgSwitcher.GetSavedMode();
                _bgBtnLabel.text = "背景:" + WemobaHomeBgSwitcher.GetBgShortNameByIndex(mode);
            }
            if (_winterFxBtnLabel != null)
            {
                bool fxOn = WemobaHomeBgSwitcher.IsWinterFestivalFxEnabled();
                _winterFxBtnLabel.text = fxOn ? "飘雪红福:开" : "飘雪红福:关";
            }
            if (_bgmBtnLabel != null)
            {
                int bgmIdx = GetSavedBgmTheme();
                _bgmBtnLabel.text = "音乐:" + BgmShortNames[bgmIdx];
            }
        }

        private static void ShowToast(string msg)
        {
            try
            {
                TipsMgr.ShowTransParentTips(msg, Color.white, new Vector3(0f, 160f, 0f), 1.8f, string.Empty);
            }
            catch
            {
            }
        }
    }
}
