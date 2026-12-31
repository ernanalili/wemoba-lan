using System.Collections.Generic;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaFlashIntent
    {
        internal struct Frozen
        {
            internal bool Manual;
            internal LogicVector3 Direction;
        }

        private struct Facing
        {
            internal int Guid, Until;
            internal LogicVector3 CastFacing;
        }

        // Input-only facing history never participates in execution of remote commands.
        private static readonly Dictionary<int, Facing> Faces = new Dictionary<int, Facing>();
        private static readonly Dictionary<int, LogicVector3> Casts = new Dictionary<int, LogicVector3>();
        internal static bool Replaying;
        private static int pressedFinger = -1, pressedActor;
        private static bool releasing;
        private static Frozen tap;
        private static LogicVector3 wheel;

        internal static void ReadWheel(AidSkillRecocgnize rec, FingerEvent e)
        {
            Vector2 center = MAMI.UIManager.Instance.uiCamera.camera.WorldToScreenPoint(rec.aidLightRing.transform.position);
            Vector2 axis = e.Position - center;
            axis.x /= VirtualScreen.xRatio;
            axis.y /= VirtualScreen.yRatio;
            wheel = LogicVector3.FromFloat(BattleCamera.Instance.ChangeScreenDirToWorld(axis.normalized));
        }

        internal static void Press(int finger)
        {
            BattleActor actor = BattleUitls.GetOwnerControlledActor();
            if (actor == null || actor.IsInvalid) return;
            pressedFinger = finger;
            pressedActor = actor.ActorId;
            tap = Capture(actor, false, LogicVector3.Zero());
        }

        internal static void Lift(int finger)
        {
            wheel = LogicVector3.Zero();
            releasing = pressedFinger == finger;
        }

        internal static AidSkillRecocgnize ReleasingWheel;

        internal static void EndLift()
        {
            ReleasingWheel = null;
            wheel = LogicVector3.Zero();
            if (releasing) pressedFinger = -1;
            releasing = false;
        }

        internal static Frozen Resolve(BattleActor actor, BattleInputArgs_PlaySkill args)
        {
            if (releasing && args.bManual && (wheel.x != 0 || wheel.z != 0))
                return Capture(actor, true, wheel);
            if (releasing && actor.ActorId == pressedActor &&
                (!args.bManual || (args.dir.x == 0 && args.dir.z == 0))) return tap;
            return Capture(actor, args.bManual, args.dir);
        }

        internal static void Clear(int id)
        {
            if (pressedActor == id)
            {
                pressedFinger = -1;
                EndLift();
            }
            Faces.Remove(id);
            Casts.Remove(id);
        }

        internal static void Reset()
        {
            ReleasingWheel = null;
            pressedFinger = -1;
            releasing = false;
            wheel = LogicVector3.Zero();
            Faces.Clear();
            Casts.Clear();
            Replaying = false;
        }

        internal static void StartMove(SkillFlow flow)
        {
            if (flow.skill == null || WemobaFlashPolicy.Tier(flow.skillData.iSkillId) != WemobaFlashPolicy.C) return;
            BattleActor actor = flow.actor.battleActor;
            Faces[actor.ActorId] = new Facing { Guid = flow.iGuid, Until = int.MaxValue,
                CastFacing = actor.actorInfo.Transform.faceToD4 };
        }

        internal static void EndMove(HeroTimeMove node)
        {
            BattleActor actor = node.owner.actor.battleActor;
            Facing face;
            if (!Faces.TryGetValue(actor.ActorId, out face) || face.Guid != node.owner.iGuid) return;
            face.Until = actor.OwnerBattle.FrameCount + 3;
            Faces[actor.ActorId] = face;
        }

        internal static bool Drag(FingerEvent e, float threshold)
        {
            Vector2 d = e.Position - e.Finger.StartPosition;
            d.x /= VirtualScreen.xRatio;
            d.y /= VirtualScreen.yRatio;
            return d.sqrMagnitude > threshold * threshold;
        }

        internal static Frozen Capture(BattleActor actor, bool manual, LogicVector3 dir)
        {
            manual = manual && (dir.x != 0 || dir.z != 0);
            if (!manual)
            {
                Facing face;
                dir = Faces.TryGetValue(actor.ActorId, out face) && actor.OwnerBattle.FrameCount < face.Until
                    ? face.CastFacing : actor.actorInfo.Transform.faceToD4;
                if (BattleActorPicker.IsJoystickInUse && HudInput.inst != null && HudInput.inst.easyJoystick != null)
                {
                    Vector2 axis = HudInput.inst.easyJoystick.JoystickAxis;
                    if (axis.sqrMagnitude > 0f)
                        dir = LogicVector3.FromFloat(BattleCamera.Instance.ChangeScreenDirToWorld(axis.normalized));
                }
            }
            dir = LanHooks.HorizontalOffsetD4(dir,10000);
            return new Frozen { Manual = manual, Direction = dir };
        }

        // A dragged hook is a direction. Preserve its vector when the flash
        // changes the origin. Tap targeting is left to the native picker.
        internal static LogicVector3 RebaseHook(LogicVector3 target, LogicVector3 origin, LogicVector3 landing)
        {
            target.x += landing.x-origin.x;
            target.z += landing.z-origin.z;
            return target;
        }

        internal static void Commit(BattleActor actor, LogicVector3 dir)
        {
            Casts[actor.ActorId] = dir;
        }

        internal static LogicVector3 Direction(BattleActor actor)
        {
            return Casts[actor.ActorId];
        }
    }

    public static partial class LanHooks
    {

        public static void FreezeFlashInput(BattleInput input)
        {
            BattleInputArgs_PlaySkill args = (BattleInputArgs_PlaySkill)input.args;
            // The aid recognizer calls CreateSkillInput synchronously before clearing GestureIndex.
            // Carry intent in the unused local Y component until encoding or offline CmdPre.
            AidSkillRecocgnize wheel = WemobaFlashIntent.ReleasingWheel;
            if (args.bManual && args.skillID != FlashId && wheel != null &&
                wheel.GestureIndex >= 0 && wheel.SkillID == args.skillID)
                args.dir.y = LanProtocol.WheelDrag;
            if (args.skillID != FlashId || WemobaFlashIntent.Replaying) return;
            BattleActor actor = BattleUitls.GetOwnerControlledActor();
            if (actor == null || actor.IsInvalid) return;
            WemobaFlashIntent.Frozen frozen = WemobaFlashIntent.Resolve(actor, args);
            args.bManual = frozen.Manual;
            args.dir = frozen.Direction;
        }

        public static void OnAidLift(AidSkillRecocgnize rec, FingerEvent e)
        {
            if (rec != null && e != null && e.Finger != null && rec.GestureIndex == e.Finger.Index)
            {
                WemobaFlashIntent.ReleasingWheel = rec;
                if (rec.SkillID == WemobaHeroFixes.SmiteId)
                {
                    rec.visible = WemobaFlashIntent.Drag(e, rec.swipeTolerance);
                    if (rec.visible) WemobaSkillCancelFix.BeginSmiteDrag(rec);
                }
                WemobaSkillCancelFix.EnforceTapSkillOutCoe(rec);
                if (rec.SkillID == FlashId)
                {
                    rec.visible = WemobaFlashIntent.Drag(e, rec.dirValidRange);
                    if (rec.visible) WemobaFlashIntent.ReadWheel(rec, e);
                }
            }
        }

        public static bool IsSkillDrag(SkillRecognize rec, FingerEvent e)
        {
            bool drag = WemobaFlashIntent.Drag(e, rec.swipeTolerance);
            // The native tap handler skips OnFingerMove, so this runs only at lift for Smite.
            if (drag && rec.SkillID == WemobaHeroFixes.SmiteId) WemobaSkillCancelFix.BeginSmiteDrag(rec);
            return drag;
        }
    }
}
