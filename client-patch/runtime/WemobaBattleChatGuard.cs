using System;
using System.Reflection;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 修复 Android 10-16 下 BattleChatSender.LateUpdate() 因 TouchScreenKeyboard.visible 首帧为 false
    /// 瞬间关闭 BattleChat 并导致 chatInputActivated 永不复位变砖的缺陷。
    /// 严格遵守 Unity 4.6.7p3 / Mono 2.0 热更铁律：
    /// - 零 MonoBehaviour 子类（纯 static，由 LanHooks 帧回调驱动 Tick()）
    /// - 零跨模块泛型 TypeSpec/MethodSpec（复用原生面板已注册的委托类型）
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

        private static readonly FieldInfo _uiInputKeyboardField = typeof(UIInput).GetField(
            "mKeyboard", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo _uiInputCachedField = typeof(UIInput).GetField(
            "mCached", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static TouchScreenKeyboard _sessionKeyboard;
        private static BattleChatSender _sessionSender;
        private const string SelectChannel = "UI_BATTLECHAT_SELECT_INPUT_CHN";
        private static Delegate _selectChnDelegate;
        private static Delegate _boundListeners;

        private const float KEYBOARD_SHOW_GRACE_SEC = 1.25f;

        internal static bool IsInputActive { get { return _trackingKeyboard; } }

        private static int _screenWidth, _screenHeight;
        private static bool _menuVisible;

        private static void FitChatLayers(BattleChatPanel panel)
        {
            UIRoot root = LanHooks.FindParentUIRoot(panel.transform);
            if (root == null || Screen.height <= 0) return;
            _screenWidth = Screen.width;
            _screenHeight = Screen.height;
            _menuVisible = panel.inputChnMenu != null && panel.inputChnMenu.gameObject.activeSelf;
            int height = root.activeHeight;
            int width = Mathf.CeilToInt(height * (float)_screenWidth / _screenHeight);
            FitLayer(panel.transform.Find("Chat/ChatInput/Sender/bg"), root, width, height);
            FitLayer(panel.transform.Find("MaskPanel/bg/Sprite"), root, width, height);
            Transform bg = panel.transform.Find("Chat/ChnMenu/bg/fullBg");
            if (bg == null) return;
            UIWidget sprite = FitLayer(bg, root, width, height);
            sprite.alpha = 0f;
            // UICamera skips zero-alpha sprites. A plain sibling UIWidget has
            // no geometry and keeps the native close handler at the menu depth.
            Transform hit = bg.parent.Find("ChannelDismiss");
            if (hit == null)
            {
                GameObject go = NGUITools.AddChild(bg.parent.gameObject);
                go.name = "ChannelDismiss";
                go.AddComponent(typeof(UIWidget));
                go.AddComponent(typeof(BoxCollider));
                go.AddComponent(typeof(BattleChatInputBG));
                hit = go.transform;
            }
            FitLayer(hit, root, width, height).depth = sprite.depth;
        }

        private static UIWidget FitLayer(Transform tr, UIRoot root, int width, int height)
        {
            if (tr == null) return null;
            UIWidget layer = (UIWidget)tr.GetComponent(typeof(UIWidget));
            layer.rawPivot = UIWidget.Pivot.Center;
            Vector3 center = tr.parent.InverseTransformPoint(root.transform.position);
            center.z = tr.localPosition.z;
            tr.localPosition = center;
            layer.SetDimensions(width + 4, height + 4);
            if (tr.collider is BoxCollider) NGUITools.UpdateWidgetCollider(tr.gameObject);
            return layer;
        }

        internal static void Attach(BattleChatPanel panel)
        {
            if (panel == null) return;
            if (!object.ReferenceEquals(_panel, panel))
            {
                ResetInputStateCleanly();
                if (_panel != null) _panel.DetachEvent();
                _panel = panel;
            }

            FitChatLayers(panel);
            if (WemobaLanSession.IsOnlineGame || WemobaLanSession.IsOnlineRoom)
                WemobaSpeechToText.Attach(panel.chatSender);

            // Messenger.Cleanup can discard the whole chain between scenes.
            // Preserve the native listeners' order when the panel is already bound.
            Delegate listeners;
            bool panelBound = false;
            if (Messenger.eventTable.TryGetValue(SelectChannel, out listeners))
            {
                Delegate[] handlers = listeners.GetInvocationList();
                for (int i = 0; i < handlers.Length; ++i)
                    if (object.ReferenceEquals(handlers[i].Target, panel)) panelBound = true;
            }
            if (!panelBound)
            {
                panel.AttachEvent();
                listeners = Messenger.eventTable[SelectChannel];
            }
            if (object.ReferenceEquals(_selectChnDelegate, null))
            {
                MethodInfo handler = typeof(WemobaBattleChatGuard).GetMethod(
                    "OnAfterSelectInputChn", BindingFlags.Static | BindingFlags.NonPublic);
                _selectChnDelegate = Delegate.CreateDelegate(listeners.GetType(), null, handler);
            }
            _boundListeners = Delegate.Combine(Delegate.Remove(listeners, _selectChnDelegate), _selectChnDelegate);
            Messenger.eventTable[SelectChannel] = _boundListeners;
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

        internal static void FocusSender(BattleChatSender sender)
        {
            if (_panel == null || _panel.chatSender != sender) return;
            sender.enabled = true;
            sender.OnSelectInput(true);
            ArmKeyboardHijack();
        }

        private static void ArmKeyboardHijack()
        {
            if (_panel == null || _panel.chatSender == null) return;
            _sessionSender = _panel.chatSender;
            _sessionKeyboard = GetUiInputKeyboard();

            // ActiveChatInput() has already called chatSender.OnSelectInput(true) and opened mKeyboard.
            // Disable chatSender immediately on the same call stack so BattleChatSender.LateUpdate()
            // cannot kill BattleChat on frame 0 when Android reports TouchScreenKeyboard.visible == false.
            _panel.chatSender.enabled = false;
            _trackingKeyboard = true;
            WemobaHighRefreshRate.DeferWindowChangesForInput();
            _everSawKeyboardVisible = TouchScreenKeyboard.visible;
            _keyboardOpenRealtime = Time.realtimeSinceStartup;
            _lastCachedText = _panel.chatSender.value ?? string.Empty;
        }

        private static TouchScreenKeyboard GetUiInputKeyboard()
        {
            return (TouchScreenKeyboard)_uiInputKeyboardField.GetValue(null);
        }

        private static void ApplyKeyboardText(UIInput input, string text)
        {
            // Match UIInput.Update: the setter otherwise echoes text back to the
            // Android editor, replacing the IME composing span and cursor.
            _uiInputCachedField.SetValue(input, text);
            input.value = text;
        }

        internal static void SyncSelectedInput(UIInput input)
        {
            if (!input.isSelected) return;
            TouchScreenKeyboard kb = GetUiInputKeyboard();
            if (kb != null && !kb.wasCanceled && (kb.active || kb.done))
                ApplyKeyboardText(input, kb.text ?? string.Empty);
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
            WemobaSpeechToText.Tick();

            Delegate listeners;
            if (_panel == null)
            {
                if (object.ReferenceEquals(_panel, null)) return;
                ResetInputStateCleanly();
                if (Messenger.eventTable.TryGetValue(SelectChannel, out listeners))
                {
                    Messenger.eventTable[SelectChannel] = Delegate.Remove(listeners, _selectChnDelegate);
                    Messenger.OnListenerRemoved(SelectChannel);
                }
                _panel = null;
                _boundListeners = null;
                return;
            }

            if (!_panel.gameObject.activeInHierarchy)
            {
                if (_trackingKeyboard || _panel.chatInputActivated || (_panel.chatInput != null && _panel.chatInput.activeSelf))
                    ResetInputStateCleanly();
                return;
            }

            if (!Messenger.eventTable.TryGetValue(SelectChannel, out listeners) ||
                !object.ReferenceEquals(listeners, _boundListeners))
                Attach(_panel);

            if (_screenWidth != Screen.width || _screenHeight != Screen.height ||
                _menuVisible != (_panel.inputChnMenu != null && _panel.inputChnMenu.gameObject.activeSelf))
                FitChatLayers(_panel);

            if (!_trackingKeyboard || WemobaSpeechToText.ListeningTo(_sessionSender)) return;
            if (_sessionSender == null || !object.ReferenceEquals(UIInput.selection, _sessionSender) ||
                !object.ReferenceEquals(GetUiInputKeyboard(), _sessionKeyboard))
            {
                ResetInputStateCleanly();
                return;
            }

            if (TouchScreenKeyboard.visible)
            {
                _everSawKeyboardVisible = true;
            }

            TouchScreenKeyboard kb = _sessionKeyboard;
            if (kb != null)
            {
                string kbText = kb.text ?? string.Empty;
                if (_lastCachedText != kbText)
                {
                    _lastCachedText = kbText;
                    ApplyKeyboardText(_sessionSender, kbText);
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
                if (elapsed > KEYBOARD_SHOW_GRACE_SEC)
                {
                    FinishKeyboardSession(false);
                }
            }
        }

        private static void FinishKeyboardSession(bool submit)
        {
            ResetInputStateCleanly(submit);
            if (!submit) Messenger.Broadcast("UI_BATTLECHAT_DESELECTINPUT");
        }

        internal static void ResetInputStateCleanly(bool submit = false)
        {
            // UIInput.mKeyboard is shared by all inputs. A new panel or room
            // dialog may already own it when Unity destroys the previous panel.
            if (_sessionKeyboard != null && object.ReferenceEquals(GetUiInputKeyboard(), _sessionKeyboard))
            {
                _sessionKeyboard.active = false;
                _uiInputKeyboardField.SetValue(null, null);
            }
            if (_sessionSender != null)
            {
                _uiInputCachedField.SetValue(_sessionSender, string.Empty);
                if (_sessionSender.isSelected) _sessionSender.RemoveFocus();
            }
            if (object.ReferenceEquals(UIInput.selection, _sessionSender)) UIInput.selection = null;
            _sessionSender = null;
            _sessionKeyboard = null;
            _trackingKeyboard = false;
            _everSawKeyboardVisible = false;
            _lastCachedText = string.Empty;
            _keyboardOpenRealtime = 0f;
            if (_panel == null) return;
            _panel.chatInputActivated = false;
            if (_panel.chatSender != null)
            {
                _panel.chatSender.enabled = true;
                // Submit requires an active, enabled sender. SubmitChat broadcasts
                // DESELECTINPUT itself and may destroy the panel synchronously.
                if (submit) _panel.chatSender.Submit();
            }
            if (_panel != null && _panel.chatInput != null && _panel.chatInput.activeSelf)
            {
                _panel.chatInput.SetActive(false);
            }
        }
    }
}
