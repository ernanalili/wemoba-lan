using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Local input fix for post-death joystick recapture.
    /// DieFrame disables EasyJoystick and HideEasyJoy clears GestureIndex=-1. If a player keeps
    /// holding or pre-places their thumb on the joystick before respawn, FingerDownDetector never
    /// fires another edge-triggered OnFingerDown after CloseDieFrame re-enables gestures.
    /// Tracks only that pending thumb across death and delegates straight to native OnFingerDown.
    /// </summary>
    public static class WemobaRespawnInputFix
    {
        private static int _pendingFinger = -1;

        public static void Reset()
        {
            _pendingFinger = -1;
        }

        public static void OnHideEasyJoy(EasyJoystick joy)
        {
            if (joy != null && joy.GestureIndex >= 0)
            {
                _pendingFinger = joy.GestureIndex;
            }
        }

        public static void OnFingerDown(EasyJoystick joy, FingerEvent fingerEvent)
        {
            if (joy == null || fingerEvent == null || fingerEvent.Finger == null) return;
            int idx = fingerEvent.Finger.Index;
            if (joy.enable)
            {
                if (idx == _pendingFinger) _pendingFinger = -1;
                return;
            }
            if (DieFrameCtrl.Instance == null || BattleActorPicker.HideDisplayEasyJoyStick) return;
            if (fingerEvent.Position == Vector2.zero) return;
            if (WemobaSkillCancelFix.OwnsSkillFinger(idx)) return;
            if (FingerGestureBaseUI.IsHovered(fingerEvent.Position, null)) return;
            _pendingFinger = idx;
        }

        public static void OnFingerUp(FingerEvent fingerEvent)
        {
            if (fingerEvent != null && fingerEvent.Finger != null &&
                fingerEvent.Finger.Index == _pendingFinger)
            {
                _pendingFinger = -1;
            }
        }

        public static bool ShouldRecapture(EasyJoystick joy, FingerEvent fingerEvent)
        {
            if (_pendingFinger < 0 || joy == null || !joy.enable || joy.GestureIndex >= 0) return false;
            if (BattleActorPicker.HideDisplayEasyJoyStick) return false;
            if (fingerEvent == null || fingerEvent.Finger == null || !fingerEvent.Finger.IsDown) return false;
            if (fingerEvent.Finger.Index != _pendingFinger || fingerEvent.Position == Vector2.zero) return false;
            if (WemobaSkillCancelFix.OwnsSkillFinger(_pendingFinger))
            {
                _pendingFinger = -1;
                return false;
            }
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (owner == null || owner.IsInvalid || owner.actorInfo == null || owner.actorInfo.IsDead())
                return false;
            if (FingerGestureBaseUI.IsHovered(fingerEvent.Position, null)) return false;
            _pendingFinger = -1;
            return true;
        }
    }
}
