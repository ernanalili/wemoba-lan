using System;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaCameraSwipe
    {
        private const string Pref = "WemobaCameraSwipeSpeedV1";
        private static int _speed = Mathf.Clamp(Mathf.RoundToInt(PlayerPrefs.GetInt(Pref, 150) / 10f) * 10, 50, 300);
        private static UIProgressExtend _home, _battle;
        private static UILabel _homeLabel, _battleLabel;
        private static float _saveAt;
        private static UICamera.MouseOrTouch _touch;
        private static int _touchId;
        private static Vector2 _pressPos;
        private static float _pressTime;
        private static Vector3 _origin;
        private static BattleCamera _drag;
        private static ScreenSwipeHandle _swipe;
        private static bool _inBattle;

        private static Delegate RemoveNative(Delegate chain, GamePlay gp, string name)
        {
            if (chain == null) return null;
            Delegate[] listeners = chain.GetInvocationList();
            for (int i = 0; i < listeners.Length; i++)
                if (ReferenceEquals(listeners[i].Target, gp) && listeners[i].Method.Name == name)
                    chain = Delegate.Remove(chain, listeners[i]);
            return chain;
        }

        internal static void Bind(GamePlay gp)
        {
            if (gp.cameraTouch == null) return;
            UIEventListener input = UIEventListener.Get(gp.cameraTouch);
            input.onPress = (UIEventListener.BoolDelegate)RemoveNative(input.onPress, gp, "OnPressCameraTouch");
            input.onDrag = (UIEventListener.VectorDelegate)RemoveNative(input.onDrag, gp, "OnDragCameraTouch");
            input.onPress -= Press;
            input.onDrag -= Drag;
            input.onPress += Press;
            input.onDrag += Drag;
        }

        private static bool CanDrag()
        {
            if (!_inBattle || WemobaCustomHudLayout.Editing || BattleCamera.Instance == null) return false;
            BattleActor actor = BattleUitls.GetOwnerControlledActor();
            return actor == null || !actor.actorInfo.IsDead();
        }

        private static void Press(GameObject go, bool down)
        {
            if (!down)
            {
                if (_touch != null && UICamera.currentTouchID == _touchId) Release();
                return;
            }
            if (_touch != null || UICamera.currentTouch == null || !CanDrag()) return;
            _touch = UICamera.currentTouch;
            _touchId = UICamera.currentTouchID;
            _pressPos = _touch.pos;
            _pressTime = Time.realtimeSinceStartup;
            BattleActorPicker.PickSrceen(_pressPos);
        }

        private static void Drag(GameObject go, Vector2 delta)
        {
            if (_touch != null && _touchId == UICamera.currentTouchID && CanDrag()) Move();
        }

        private static void Move()
        {
            Vector2 dir = _touch.pos - _pressPos;
            if (_drag == null)
            {
                if (Time.realtimeSinceStartup - _pressTime < 0.06f || dir.sqrMagnitude < 64f ||
                    BattleCamera.dragCamera || BattleCamera.Instance.Transcache == null) return;
                _drag = BattleCamera.Instance;
                _origin = _drag.Transcache.position;
                _drag.SaveCameraMoveMode();
                _drag.SaveCameraMode();
                _drag.CameraMoveMode = BattleCamera.eCameraMoveMode.StapMoveMode;
                _drag.CameraMode = BattleCamera.eCameraMode.FreeMode;
                _drag.LockCameraMode();
                BattleCamera.dragCamera = true;
            }
            Vector3 offset = _drag.ChangeScreenDirToWorld(dir) * (0.05f * (_speed / 100f));
            if (offset.sqrMagnitude > 18f * 18f) offset = offset.normalized * 18f;
            _drag.OnMoveCamera(_origin + offset);
        }

        private static void Release()
        {
            _touch = null;
            // DieFrameCtrl may already have restored our modes and saved its own.
            if (ReferenceEquals(_drag, null) || !BattleCamera.dragCamera)
            {
                _drag = null;
                return;
            }
            if (_drag != null)
            {
                _drag.UnlockCameraMode();
                _drag.RestoreCameraMode();
                _drag.RestoreCameraMoveMode();
                if (_drag.Transcache != null) _drag.Reset();
            }
            BattleCamera.dragCamera = false;
            _drag = null;
        }

        internal static void BeginBattle()
        {
            _inBattle = true;
        }

        internal static void Tick()
        {
            if (!_inBattle) return;
            if (_touch != null)
            {
                if (_touch.pressed == null || !_touch.pressed.activeInHierarchy || !CanDrag()) Release();
                else if (_drag == null) Move(); // A quick swipe may already be stationary at 60 ms.
            }
            // ScreenSwipe registers in Start, after GamePlay.Awake. Keep native finger filtering.
            ScreenSwipeHandle handle = HudInput.GetGestureHandleByType(
                GestureHandle.GestureHandleType.GestureHandle_ScreenSwipt) as ScreenSwipeHandle;
            if (handle == _swipe) return;
            ScreenSwipe.On_ScreenSwipt -= Swipe;
            _swipe = handle;
            if (handle == null) return;
            handle.UnListen();
            ScreenSwipe.On_ScreenSwipt += Swipe;
        }

        private static void Swipe(Vector2 pos, Vector2 delta, float dt, float speed)
        {
            BattleCamera cam = BattleCamera.Instance;
            if (cam == null || WemobaCustomHudLayout.Editing || _drag != null) return;
            // delta already measures displacement per event. Preserve native raycast and 60 Hz gain.
            cam.OnMoveCamera(pos, cam.ChangeScreenDirToWorld(delta), 1f / 60f, speed * (_speed / 100f));
        }

        internal static void EndBattle()
        {
            _inBattle = false;
            Release();
            ScreenSwipe.On_ScreenSwipt -= Swipe;
            if (_swipe != null && _swipe.ui != null) _swipe.Listen();
            _swipe = null;
        }

        internal static UIProgressExtend Attach(GameObject parent, UIProgressExtend template, float x, float y, bool home)
        {
            UILabel title;
            UIProgressExtend progress = CloneSlider(parent, template, "WemobaCameraSwipe", x, y, 26, out title);
            if (home) { _home = progress; _homeLabel = title; }
            else { _battle = progress; _battleLabel = title; }
            Refresh();
            EventDelegate.Add(progress.onChange, Changed);
            return progress;
        }

        internal static UIProgressExtend CloneSlider(GameObject parent, UIProgressExtend template,
            string name, float x, float y, int steps, out UILabel title)
        {
            GameObject go = NGUITools.AddChild(parent, template.gameObject);
            go.name = name;
            go.transform.localPosition = new Vector3(x, y, 0f);
            UIProgressExtend progress = (UIProgressExtend)go.GetComponent(typeof(UIProgressExtend));
            progress.onChange.Clear();
            progress.m_Slider.onChange.Clear();
            progress.m_Slider.numberOfSteps = steps;
            progress.m_OnceScale = 1f / (steps - 1);
            Component[] buttons = go.GetComponentsInChildren(typeof(UIButton), true);
            for (int i = 0; i < buttons.Length; i++) ((UIButton)buttons[i]).onClick.Clear();
            // Only bar/bg and bar/thumb belong to the horizontal slider.
            Component[] drags = progress.m_Slider.gameObject.GetComponentsInChildren(typeof(UIDragScrollView), true);
            for (int i = 0; i < drags.Length; i++) ((UIDragScrollView)drags[i]).enabled = false;
            // Both prefabs have two "Label" children. Only the music title has a help icon.
            title = null;
            Component[] labels = go.GetComponentsInChildren(typeof(UILabel), true);
            for (int i = 0; i < labels.Length; i++)
            {
                UILabel label = (UILabel)labels[i];
                Transform help = label.transform.Find("Sprite");
                if (help == null) label.gameObject.SetActive(false);
                else
                {
                    help.gameObject.SetActive(false);
                    title = label;
                }
            }
            title.transform.localScale = Vector3.one;
            title.rawPivot = UIWidget.Pivot.Center;
            title.overflowMethod = UILabel.Overflow.ShrinkContent;
            title.transform.localPosition = new Vector3(0f, 46f, 0f);
            title.SetDimensions(320, 34);
            title.fontSize = 22;
            title.alignment = NGUIText.Alignment.Center;
            go.SetActive(true);
            return progress;
        }

        private static void Changed()
        {
            int value = 50 + Mathf.RoundToInt(UIProgressExtend.current.value * 25f) * 10;
            if (value == _speed) return;
            _speed = value;
            PlayerPrefs.SetInt(Pref, value);
            _saveAt = Time.realtimeSinceStartup + 0.4f;
            Refresh();
        }

        internal static void FlushPreference()
        {
            if (_saveAt <= 0f || Time.realtimeSinceStartup < _saveAt) return;
            PlayerPrefs.Save();
            _saveAt = 0f;
        }

        private static void Refresh()
        {
            float value = (_speed - 50) / 250f;
            string multiplier = (_speed / 100) + "." + (_speed / 10 % 10) + "×";
            if (_home != null)
            {
                _home.value = value;
                _homeLabel.text = "视角滑动速度 " + multiplier;
            }
            if (_battle != null)
            {
                _battle.value = value;
                _battleLabel.text = "视角滑动 " + multiplier;
            }
        }
    }
}
