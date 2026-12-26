using System;
using System.Reflection;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 修复 Android 10-16 下 BattleChatSender.LateUpdate() 因 TouchScreenKeyboard.visible 首帧为 false
    /// 瞬间关闭 BattleChat 并导致 chatInputActivated 永不复位变砖的缺陷。
    /// 严格遵守 Unity 4.6.7p3 / Mono 2.0 热更铁律：
    /// - 零 MonoBehaviour 子类（纯 static，由 LanHooks 帧回调驱动 Tick()）
    /// - 零跨模块泛型 TypeSpec/MethodSpec（通过反射闭合并创建委托）
    /// - 零 WemobaPatcher.cs 改动（100% 兼容 v19 热更 ABI）
    /// </summary>
    internal static class WemobaBattleChatGuard
    {
        private static BattleChatPanel _panel;
        private static bool _trackingKeyboard;
        private static bool _everSawKeyboardVisible;
        private static float _keyboardOpenRealtime;
        private static string _lastCachedText = string.Empty;
        private static int _lastTickFrame = -1;

        private static bool _reflectionProbed;
        private static FieldInfo _uiInputKeyboardField;
        private static FieldInfo _uiInputCachedField;
        private static MethodInfo _closedAddListenerChn;
        private static Delegate _selectChnDelegate;
        private static bool _listenerAttached;

        private const float KEYBOARD_SHOW_GRACE_SEC = 1.25f;

        private static void EnsureReflection()
        {
            if (_reflectionProbed) return;
            _reflectionProbed = true;
            try
            {
                _uiInputKeyboardField = typeof(UIInput).GetField(
                    "mKeyboard", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                _uiInputCachedField = typeof(UIInput).GetField(
                    "mCached", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

                MethodInfo[] methods = typeof(Messenger).GetMethods(BindingFlags.Public | BindingFlags.Static);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo mi = methods[i];
                    if (mi.Name != "AddListener" || !mi.IsGenericMethodDefinition || mi.GetGenericArguments().Length != 1)
                    {
                        continue;
                    }
                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length == 2)
                    {
                        _closedAddListenerChn = mi.MakeGenericMethod(new Type[] { typeof(EChatChn) });
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] WemobaBattleChatGuard reflection warning: " + ex.Message);
            }
        }

        internal static void Attach(BattleChatPanel panel)
        {
            if (panel == null) return;
            EnsureReflection();
            _panel = panel;
            if (!_listenerAttached && _closedAddListenerChn != null)
            {
                try
                {
                    ParameterInfo[] ps = _closedAddListenerChn.GetParameters();
                    MethodInfo handlerMi = typeof(WemobaBattleChatGuard).GetMethod(
                        "OnAfterSelectInputChn", BindingFlags.Static | BindingFlags.NonPublic);
                    if (ps.Length == 2 && handlerMi != null)
                    {
                        _selectChnDelegate = Delegate.CreateDelegate(ps[1].ParameterType, null, handlerMi);
                        _closedAddListenerChn.Invoke(null, new object[] { "UI_BATTLECHAT_SELECT_INPUT_CHN", _selectChnDelegate });
                        _listenerAttached = true;
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[WemobaLan] WemobaBattleChatGuard listener attach failed: " + ex.Message);
                }
            }
        }

        internal static void OnPanelShown(BattleChatPanel panel)
        {
            Attach(panel);
            if (_panel == null) return;

            bool showingChnMenu = (_panel.inputChnMenu != null &&
                                   _panel.inputChnMenu.gameObject != null &&
                                   _panel.inputChnMenu.gameObject.activeSelf);

            if (showingChnMenu)
            {
                ResetInputStateCleanly();
            }
            else if (_panel.chatInputActivated)
            {
                ArmKeyboardHijack();
            }
        }

        private static void OnAfterSelectInputChn(EChatChn chn)
        {
            if (_panel == null || _panel.gameObject == null || !_panel.gameObject.activeInHierarchy)
            {
                return;
            }
            if (_panel.chatInputActivated)
            {
                ArmKeyboardHijack();
            }
        }

        private static void ArmKeyboardHijack()
        {
            if (_panel == null || _panel.chatSender == null) return;
            EnsureReflection();

            // ActiveChatInput() has already called chatSender.OnSelectInput(true) and opened mKeyboard.
            // Disable chatSender immediately on the same call stack so BattleChatSender.LateUpdate()
            // cannot kill BattleChat on frame 0 when Android reports TouchScreenKeyboard.visible == false.
            _panel.chatSender.enabled = false;
            _trackingKeyboard = true;
            _everSawKeyboardVisible = TouchScreenKeyboard.visible;
            _keyboardOpenRealtime = Time.realtimeSinceStartup;
            _lastCachedText = _panel.chatSender.value ?? string.Empty;
        }

        private static TouchScreenKeyboard GetUiInputKeyboard()
        {
            if (_uiInputKeyboardField == null) return null;
            try
            {
                return _uiInputKeyboardField.GetValue(null) as TouchScreenKeyboard;
            }
            catch
            {
                return null;
            }
        }

        private static void SetUiInputKeyboard(TouchScreenKeyboard kb)
        {
            if (_uiInputKeyboardField == null) return;
            try
            {
                _uiInputKeyboardField.SetValue(null, kb);
            }
            catch
            {
            }
        }

        internal static string SelectChatText(string sender, string message)
        {
            if (string.IsNullOrEmpty(sender) || string.IsNullOrEmpty(message) ||
                message.StartsWith(sender + "：") || message.StartsWith(sender + ":") ||
                message.StartsWith("[" + sender + "]") || message.StartsWith("【" + sender + "】"))
                return message;
            return sender + "：" + message;
        }

        internal static void HideSelectChatHeads(BattleChatView view)
        {
            if (view == null) return;
            Component[] items = view.gameObject.GetComponentsInChildren(typeof(BattleChatItem), true);
            // Native SetData re-enables the avatar whenever a pooled row is rebound.
            for (int i = 0; i < items.Length; i++)
            {
                BattleChatItem item = items[i] as BattleChatItem;
                if (item != null && item.room && item.headCtrl != null && item.headCtrl.gameObject.activeSelf)
                    item.headCtrl.gameObject.SetActive(false);
            }
        }

        internal static void Tick()
        {
            int frame = Time.frameCount;
            if (frame == _lastTickFrame) return;
            _lastTickFrame = frame;

            if (_panel == null)
            {
                _trackingKeyboard = false;
                return;
            }

            if (_panel.gameObject == null || !_panel.gameObject.activeInHierarchy)
            {
                // Equivalent of OnDisable: clean up any closed/cancelled chat state so reopening never bricks.
                if (_trackingKeyboard)
                {
                    TouchScreenKeyboard danglingKb = GetUiInputKeyboard();
                    if (danglingKb != null)
                    {
                        try { danglingKb.active = false; } catch { }
                        SetUiInputKeyboard(null);
                    }
                    ResetInputStateCleanly();
                }
                else if (_panel.chatInputActivated || (_panel.chatInput != null && _panel.chatInput.activeSelf))
                {
                    ResetInputStateCleanly();
                }
                return;
            }

            if (!_trackingKeyboard || _panel.chatSender == null)
            {
                return;
            }

            if (TouchScreenKeyboard.visible)
            {
                _everSawKeyboardVisible = true;
            }

            TouchScreenKeyboard kb = GetUiInputKeyboard();
            if (kb != null)
            {
                string kbText = kb.text ?? string.Empty;
                if (_lastCachedText != kbText)
                {
                    _lastCachedText = kbText;
                    _panel.chatSender.value = kbText;
                }

                if (kb.done || kb.wasCanceled)
                {
                    bool shouldSubmit = kb.done && !kb.wasCanceled;
                    FinishKeyboardSession(shouldSubmit);
                    return;
                }

                float elapsed = Time.realtimeSinceStartup - _keyboardOpenRealtime;
                if (_everSawKeyboardVisible && !TouchScreenKeyboard.visible && !kb.active && elapsed > KEYBOARD_SHOW_GRACE_SEC)
                {
                    FinishKeyboardSession(false);
                    return;
                }
            }
            else
            {
                float elapsed = Time.realtimeSinceStartup - _keyboardOpenRealtime;
                if ((Application.platform == RuntimePlatform.Android || Application.platform == RuntimePlatform.IPhonePlayer) &&
                    elapsed > KEYBOARD_SHOW_GRACE_SEC)
                {
                    FinishKeyboardSession(false);
                }
            }
        }

        private static void FinishKeyboardSession(bool submit)
        {
            _trackingKeyboard = false;
            BattleChatSender sender = (_panel != null) ? _panel.chatSender : null;

            TouchScreenKeyboard kb = GetUiInputKeyboard();
            if (kb != null)
            {
                try { kb.active = false; } catch { }
                SetUiInputKeyboard(null);
            }

            if (sender != null)
            {
                sender.enabled = true;
                if (submit)
                {
                    try { sender.Submit(); } catch { }
                }
                try
                {
                    if (_uiInputCachedField != null)
                    {
                        _uiInputCachedField.SetValue(sender, string.Empty);
                    }
                    sender.RemoveFocus();
                }
                catch
                {
                }
            }

            ResetInputStateCleanly();

            try
            {
                Messenger.Broadcast("UI_BATTLECHAT_DESELECTINPUT");
            }
            catch
            {
                if (UIManager.Instance != null)
                {
                    UIManager.Instance.DisableInterface("BattleChat");
                }
            }
        }

        private static void ResetInputStateCleanly()
        {
            _trackingKeyboard = false;
            _everSawKeyboardVisible = false;
            if (_panel == null) return;
            _panel.chatInputActivated = false;
            if (_panel.chatSender != null)
            {
                _panel.chatSender.enabled = true;
            }
            if (_panel.chatInput != null && _panel.chatInput.activeSelf)
            {
                _panel.chatInput.SetActive(false);
            }
        }
    }
}
